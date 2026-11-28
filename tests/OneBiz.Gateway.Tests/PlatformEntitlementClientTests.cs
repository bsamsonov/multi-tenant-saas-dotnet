using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OneBiz.Contracts;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.Proxy;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Yarp.ReverseProxy.Transforms;

namespace OneBiz.Gateway.Tests;

public sealed class PlatformEntitlementClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SuccessfulResponsesAreCachedPerTenantAndCatalogIsShared()
    {
        using var handler = new PlatformHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        using var provider = CreateProvider();
        var client = CreateClient(http, provider);

        var first = await client.GetAsync("bakery-a", "alice-token", Ct);
        var second = await client.GetAsync("bakery-a", "bob-token", Ct);
        var other = await client.GetAsync("bakery-b", "alice-token", Ct);
        var plans = await client.GetPlansAsync("alice-token", Ct);
        var cachedPlans = await client.GetPlansAsync("bob-token", Ct);

        Assert.Equal("bakery-a", first.Tenant);
        Assert.Equal("free", second.PlanCode);
        Assert.True(first.Modules.SetEquals(["crm", "commerce"]));
        Assert.Equal("bakery-b", other.Tenant);
        var plan = Assert.Single(plans);
        var cachedPlan = Assert.Single(cachedPlans);
        Assert.Equal(plan.Code, cachedPlan.Code);
        Assert.Equal(plan.SortOrder, cachedPlan.SortOrder);
        Assert.Equal(plan.Modules, cachedPlan.Modules);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(["alice-token", "alice-token", "alice-token"], handler.Tokens);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task HttpFailuresAreNotCached(HttpStatusCode failure)
    {
        using var handler = new PlatformHandler { Failure = failure };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        using var provider = CreateProvider();
        var client = CreateClient(http, provider);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("bakery-a", "token", Ct).AsTask());
        handler.Failure = null;
        var entitlements = await client.GetAsync("bakery-a", "token", Ct);

        Assert.Equal(2, handler.Calls);
        Assert.Contains("crm", entitlements.Modules);
    }

    [Fact]
    public async Task CatalogFailuresAreNotCached()
    {
        using var handler = new PlatformHandler { Failure = HttpStatusCode.Unauthorized };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        using var provider = CreateProvider();
        var client = CreateClient(http, provider);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetPlansAsync("token", Ct).AsTask());
        handler.Failure = null;
        Assert.NotEmpty(await client.GetPlansAsync("token", Ct));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task EntitlementsAndCatalogRoundTripThroughDistributedCache()
    {
        var shared = new SharedCache();
        using var handler = new PlatformHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        using var firstNode = CreateProvider(shared);
        using var secondNode = CreateProvider(shared);
        var first = CreateClient(http, firstNode);
        var second = CreateClient(http, secondNode);

        await first.GetAsync("bakery-a", "token", Ct);
        await first.GetPlansAsync("token", Ct);
        // HybridCache may complete callers before its background L2 writes finish.
        await shared.WritesCompleted.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var entitlements = await second.GetAsync("bakery-a", "token", Ct);
        var plans = await second.GetPlansAsync("token", Ct);

        Assert.Equal("free", entitlements.PlanCode);
        Assert.True(entitlements.Modules.SetEquals(["crm", "commerce"]));
        Assert.Equal("growth", Assert.Single(plans).Code);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("""{"organization":"bakery-a"}""", true)]
    [InlineData("""{"organization":["bakery-a","bakery-b"]}""", true)]
    [InlineData("""{"organization":{"bakery-a":{"id":"org-id"}}}""", true)]
    [InlineData("""{"organization":["bakery-b"]}""", false)]
    [InlineData("""{"organization":[{"bakery-a":{"id":"org-id"}}]}""", false)]
    [InlineData("""{"organization":{"bakery-b":{"id":"bakery-a"}}}""", false)]
    [InlineData("{}", false)]
    [InlineData(null, false)]
    public async Task WarmCacheRequiresMembershipInTheCurrentToken(string? payload, bool allowed)
    {
        var session = new EntitlementTestSession();
        Assert.IsType<ClaimsIdentity>(session.User.Identity).AddClaim(new Claim(TenantClaims.Organization, "bakery-a"));
        using var provider = CreateProvider(session: session);
        using var handler = new PlatformHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        var client = CreateClient(http, provider);
        var initialToken = EntitlementTestSession.CreateAccessToken("""{"organization":["bakery-a"]}""");
        await client.GetAsync("bakery-a", initialToken, Ct);
        session.Properties.UpdateTokenValue("access_token",
            payload is null ? "unreadable" : EntitlementTestSession.CreateAccessToken(payload));
        var context = session.CreateContext(provider);
        var requirement = new ModuleEntitlementRequirement("crm");
        var authorization = new AuthorizationHandlerContext([requirement], session.User, context);

        await new ModuleEntitlementHandler(client).HandleAsync(authorization);

        Assert.Equal(allowed, authorization.HasSucceeded);
        Assert.Equal(!allowed, authorization.HasFailed);
        Assert.Equal(1, handler.Calls);
        if (!allowed)
        {
            await new ModuleAuthorizationResultHandler().HandleAsync(
                _ => throw new InvalidOperationException("Denied endpoint must not run."), context,
                new AuthorizationPolicyBuilder().AddRequirements(requirement).Build(),
                PolicyAuthorizationResult.Forbid(AuthorizationFailure.Failed(authorization.FailureReasons)));
            Assert.Equal(403, context.Response.StatusCode);
            Assert.StartsWith("application/problem+json", context.Response.ContentType, StringComparison.Ordinal);
            context.Response.Body.Position = 0;
            using var json = await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: Ct);
            Assert.Equal("Forbidden", json.RootElement.GetProperty("title").GetString());
            Assert.False(json.RootElement.TryGetProperty("upgradeTo", out _));
        }
    }

    [Theory]
    [InlineData("POST", "/api/platform/subscription", 200, true)]
    [InlineData("POST", "/api/platform/subscription", 204, true)]
    [InlineData("POST", "/api/platform/subscription/", 200, true)]
    [InlineData("POST", "/api/platform/subscription", 409, false)]
    [InlineData("POST", "/api/platform/subscription", 500, false)]
    [InlineData("GET", "/api/platform/subscription", 200, false)]
    [InlineData("POST", "/api/platform/tenant", 200, false)]
    public async Task OnlySuccessfulPlanChangesInvalidateTheSelectedTenant(
        string method, string path, int status, bool invalidates)
    {
        var session = new EntitlementTestSession();
        using var provider = CreateProvider(session: session);
        using var handler = new PlatformHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        var client = CreateClient(http, provider);
        await client.GetAsync("bakery-a", "token", Ct);
        await client.GetAsync("bakery-b", "token", Ct);
        handler.Modules = ["crm", "commerce", "website"];
        var context = session.CreateContext(provider);
        context.RequestAborted = new CancellationToken(canceled: true);
        context.Request.Method = method;
        context.Request.Path = new PathString(path);
        using var response = new HttpResponseMessage((HttpStatusCode)status);

        await PlatformProxy.InvalidateEntitlementsAsync(new ResponseTransformContext
        {
            HttpContext = context,
            ProxyResponse = response,
        });
        var selected = await client.GetAsync("bakery-a", "token", Ct);
        var other = await client.GetAsync("bakery-b", "token", Ct);

        Assert.Equal(invalidates, selected.Modules.Contains("website"));
        Assert.DoesNotContain("website", other.Modules);
        Assert.Equal(invalidates ? 3 : 2, handler.Calls);
    }

    [Fact]
    public async Task InFlightLookupCannotRestoreTheOldPlanAfterInvalidation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = new SharedCache(expectedWrites: 1);
        var session = new EntitlementTestSession();
        using var firstNode = CreateProvider(shared);
        using var secondNode = CreateProvider(shared, session);
        using var handler = new PlatformHandler
        {
            BeforeFirstResponse = async ct =>
            {
                started.SetResult();
                await release.Task.WaitAsync(ct);
            },
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        var client = CreateClient(http, firstNode);
        var pending = client.GetAsync("bakery-a", "token", Ct).AsTask();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            handler.PlanCode = "growth";
            var context = session.CreateContext(secondNode);
            context.Request.Method = "POST";
            context.Request.Path = "/api/platform/subscription";
            using var response = new HttpResponseMessage(HttpStatusCode.NoContent);

            await PlatformProxy.InvalidateEntitlementsAsync(new ResponseTransformContext
            {
                HttpContext = context,
                ProxyResponse = response,
            });
        }
        finally
        {
            release.SetResult();
        }

        Assert.Equal("free", (await pending).PlanCode);
        // The generation already changed. Wait for the old factory's background L2 write.
        await shared.WritesCompleted.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("growth", (await client.GetAsync("bakery-a", "token", Ct)).PlanCode);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task SubscriptionEventEvictsTheOldEntryAndRedeliveryKeepsTheGeneration()
    {
        const string tenant = "bakery-a";
        const string initialKey = "entitlements:0:bakery-a";
        var shared = new SharedCache(expectedWrites: 1);
        using var firstNode = CreateProvider(shared);
        using var secondNode = CreateProvider(shared);
        using var handler = new PlatformHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        var client = CreateClient(http, firstNode);
        var cache = secondNode.GetRequiredService<HybridCache>();
        var generations = secondNode.GetRequiredService<IEntitlementGenerations>();
        var change = new SubscriptionChanged(Guid.CreateVersion7(), Guid.CreateVersion7(), DateTimeOffset.UtcNow,
            new SubscriptionChangedPayload(tenant, "growth", "free", Guid.CreateVersion7()));

        Assert.Equal("free", (await client.GetAsync(tenant, "token", Ct)).PlanCode);
        await shared.WritesCompleted.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.NotNull(await shared.GetAsync(initialKey, Ct));
        handler.PlanCode = "growth";

        await SubscriptionChangedHandler.Handle(change, cache, generations, Ct);
        Assert.Equal(change.EventId.ToString("N"), await generations.GetAsync(tenant, Ct));
        Assert.Null(await shared.GetAsync(initialKey, Ct));
        Assert.Equal("growth", (await client.GetAsync(tenant, "token", Ct)).PlanCode);

        await SubscriptionChangedHandler.Handle(change, cache, generations, Ct);
        Assert.Equal(change.EventId.ToString("N"), await generations.GetAsync(tenant, Ct));
        Assert.Equal("growth", (await client.GetAsync(tenant, "token", Ct)).PlanCode);
        Assert.Equal(2, handler.Calls);

        var next = change with { EventId = Guid.CreateVersion7(), Payload = change.Payload with { PlanCode = "pro" } };
        await SubscriptionChangedHandler.Handle(next, cache, generations, Ct);
        await SubscriptionChangedHandler.Handle(change, cache, generations, Ct);
        Assert.Equal(next.EventId.ToString("N"), await generations.GetAsync(tenant, Ct));
    }

    [Fact]
    public async Task PlainJsonSubscriptionEventDispatchesToTheGatewayHandler()
    {
        const string tenant = "bakery-a";
        const string initialKey = "entitlements:0:bakery-a";
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["ConnectionStrings:rabbitmq"] = "amqp://guest:guest@localhost";
        builder.AddEntitlementMessaging();
        builder.Services.DisableAllExternalWolverineTransports();
        builder.Services.AddHybridCache();
        builder.Services.AddSingleton<IEntitlementGenerations, TestGenerations>();

        await using var app = builder.Build();
        await app.StartAsync(Ct);
        var cache = app.Services.GetRequiredService<HybridCache>();
        await cache.SetAsync(initialKey, "free", cancellationToken: Ct);

        var runtime = app.Services.GetRequiredService<IWolverineRuntime>();
        var endpoint = runtime.Endpoints.EndpointFor(new Uri("rabbitmq://queue/gateway.entitlements"));
        Assert.NotNull(endpoint);
        var envelope = new Envelope
        {
            Data = Encoding.UTF8.GetBytes("""
                {"event_id":"018ed123-4567-789a-8bcd-ef0123456789","tenant_id":"018ed123-4567-789a-8bcd-ef012345678a",
                 "type":"subscription.changed","occurred_at":"2026-11-28T12:00:00Z",
                 "payload":{"tenant_slug":"bakery-a","plan_code":"growth","previous_plan_code":"free",
                            "subscription_id":"018ed123-4567-789a-8bcd-ef012345678b"}}
                """),
        };
        new RabbitMqEnvelopeMapper(endpoint, runtime).MapIncomingToEnvelope(envelope,
            new BasicProperties { Type = "subscription.changed", ContentType = "application/json" });
        await runtime.Pipeline.TryDeserializeEnvelope(envelope);
        var message = Assert.IsType<SubscriptionChanged>(envelope.Message);
        Assert.Equal(new SubscriptionChanged(
            Guid.Parse("018ed123-4567-789a-8bcd-ef0123456789"), Guid.Parse("018ed123-4567-789a-8bcd-ef012345678a"),
            new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
            new SubscriptionChangedPayload(tenant, "growth", "free", Guid.Parse("018ed123-4567-789a-8bcd-ef012345678b"))),
            message);

        var tracked = await app.Services.TrackActivity().ExecuteAndWaitAsync(context => context.InvokeAsync(message, Ct));

        Assert.Equal(message, tracked.Executed.SingleMessage<SubscriptionChanged>());
        var generations = app.Services.GetRequiredService<IEntitlementGenerations>();
        Assert.Equal(message.EventId.ToString("N"), await generations.GetAsync(tenant, Ct));
        Assert.Equal("fresh", await cache.GetOrCreateAsync(initialKey, _ => ValueTask.FromResult("fresh"), cancellationToken: Ct));
    }

    [Fact]
    public void CacheDurationsHaveTheDocumentedDefaults()
    {
        var options = new EntitlementOptions();

        Assert.Equal(TimeSpan.FromMinutes(5), options.Expiration);
        Assert.Equal(TimeSpan.FromSeconds(30), options.LocalExpiration);
        Assert.Equal(TimeSpan.FromDays(1), options.GenerationRetention);
        Assert.Equal(TimeSpan.FromMinutes(10), options.PlanExpiration);
    }

    [Theory]
    [InlineData("Expiration")]
    [InlineData("LocalExpiration")]
    public void GenerationRetentionMustExceedBothCacheDurations(string duration)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { [$"Entitlements:{duration}"] = "1.00:00:00" }).Build();
        using var provider = new ServiceCollection().AddModuleEntitlements(configuration).BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<EntitlementOptions>>().Value);
    }

    [Fact]
    public async Task CommerceStoreRoundTripsThroughDistributedCache()
    {
        var shared = new SharedCache(expectedWrites: 1);
        using var handler = new PlatformHandler
        {
            Commerce = new { url = "http://medusa-bakery-a", publishableKey = "pk_bakery_a" },
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        using var firstNode = CreateProvider(shared);
        using var secondNode = CreateProvider(shared);
        var first = CreateClient(http, firstNode);
        var second = CreateClient(http, secondNode);

        var loaded = await first.GetAsync("bakery-a", "token", Ct);
        await shared.WritesCompleted.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var fromCache = await second.GetAsync("bakery-a", "token", Ct);

        Assert.Equal(new Uri("http://medusa-bakery-a"), loaded.Commerce?.Url);
        Assert.Equal("pk_bakery_a", loaded.Commerce?.PublishableKey);
        Assert.Equal(loaded.Commerce, fromCache.Commerce);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(null, "pk_valid")]
    [InlineData("", "pk_valid")]
    [InlineData("/relative/store", "pk_valid")]
    [InlineData("ftp://medusa-bakery-a", "pk_valid")]
    [InlineData("http://medusa-bakery-a", null)]
    [InlineData("http://medusa-bakery-a", "")]
    [InlineData("http://medusa-bakery-a", "   ")]
    public async Task InvalidCommerceSnapshotFailsClosedAndIsNotCached(string? url, string? publishableKey)
    {
        using var handler = new PlatformHandler
        {
            Commerce = new { url, publishableKey },
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://platform.test") };
        using var provider = CreateProvider();
        var client = CreateClient(http, provider);

        await Assert.ThrowsAsync<JsonException>(() => client.GetAsync("bakery-a", "token", Ct).AsTask());

        handler.Commerce = null;
        var recovered = await client.GetAsync("bakery-a", "token", Ct);
        Assert.Null(recovered.Commerce);
        Assert.Equal(2, handler.Calls);
    }

    private static PlatformEntitlementClient CreateClient(HttpClient http, IServiceProvider provider) =>
        new(http, provider.GetRequiredService<HybridCache>(), provider.GetRequiredService<IEntitlementGenerations>(),
            Options.Create(new EntitlementOptions()));

    private static ServiceProvider CreateProvider(SharedCache? shared = null, EntitlementTestSession? session = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHybridCache();
        services.AddSingleton<IDistributedCache>(shared is null
            ? new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()))
            : shared);
        services.AddSingleton<IEntitlementGenerations>(shared?.Generations ?? new TestGenerations());

        session?.Register(services);
        return services.BuildServiceProvider();
    }

    private sealed class PlatformHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public List<string?> Tokens { get; } = [];

        public HttpStatusCode? Failure { get; set; }

        public string PlanCode { get; set; } = "free";

        public string[] Modules { get; set; } = ["crm", "commerce"];

        public object? Commerce { get; set; }

        public Func<CancellationToken, Task>? BeforeFirstResponse { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Tokens.Add(request.Headers.Authorization?.Parameter);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            if (Failure is { } failure)
            {
                return new HttpResponseMessage(failure);
            }

            var content = request.RequestUri!.AbsolutePath == "/api/plans"
                ? JsonContent.Create(new[] { new EntitlementPlan("growth", 2, ["website"]) })
                : JsonContent.Create(new
                {
                    slug = Assert.Single(request.Headers.GetValues("X-Tenant-Id")),
                    plan = new { code = PlanCode, modules = Modules },
                    commerce = Commerce,
                });
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            if (Calls == 1 && BeforeFirstResponse is not null)
            {
                await BeforeFirstResponse(cancellationToken);
            }

            return response;
        }
    }

    /// <summary>Exercises HybridCache L2 serialization without needing a Redis server or network sockets.</summary>
    private sealed class SharedCache(int expectedWrites = 2) : IDistributedCache
    {
        private readonly MemoryDistributedCache _cache = new(Options.Create(new MemoryDistributedCacheOptions()));
        private readonly TaskCompletionSource _writesCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;

        public Task WritesCompleted => _writesCompleted.Task;

        public TestGenerations Generations { get; } = new();

        public byte[]? Get(string key) => _cache.Get(key);
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => _cache.GetAsync(key, token);
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _cache.Set(key, value, options);
        public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            await _cache.SetAsync(key, value, options, token);
            if (Interlocked.Increment(ref _writes) == expectedWrites)
            {
                _writesCompleted.TrySetResult();
            }
        }
        public void Refresh(string key) => _cache.Refresh(key);
        public Task RefreshAsync(string key, CancellationToken token = default) => _cache.RefreshAsync(key, token);
        public void Remove(string key) => _cache.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default) => _cache.RemoveAsync(key, token);
    }

    private sealed class TestGenerations : IEntitlementGenerations
    {
        private readonly Dictionary<string, string> _current = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Tenant, Guid EventId), string?> _applied = [];

        public ValueTask<string?> GetAsync(string tenant, CancellationToken cancellationToken) =>
            ValueTask.FromResult(_current.GetValueOrDefault(tenant));

        public ValueTask<string?> AdvanceAsync(string tenant, Guid? eventId, CancellationToken cancellationToken)
        {
            var previous = _current.GetValueOrDefault(tenant);
            if (eventId is { } id)
            {
                if (_applied.TryGetValue((tenant, id), out var obsolete))
                {
                    return ValueTask.FromResult(obsolete);
                }

                _applied.Add((tenant, id), previous);
            }

            _current[tenant] = (eventId ?? Guid.NewGuid()).ToString("N");
            return ValueTask.FromResult(previous);
        }
    }
}
