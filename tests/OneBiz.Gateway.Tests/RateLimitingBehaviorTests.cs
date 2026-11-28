using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.Proxy;
using OneBiz.Gateway.RateLimiting;
using Wolverine;
using Yarp.ReverseProxy.Forwarder;

namespace OneBiz.Gateway.Tests;

public sealed class RateLimitingBehaviorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TenantBudgetIsSharedAcrossRoutesAndUsersAndPlanChangesSwitchBuckets()
    {
        var builder = CreateBuilder();
        await using var app = builder.Build();
        app.UseRouting();
        app.Use((http, next) =>
        {
            // Test-only session feature: production derives these values from server-side authentication.
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", http.Request.Query["user"].ToString())], "test"));
            http.Features.Set<ITenantPlanFeature>(new TenantPlanFeature(
                http.Request.Query["tenant"].ToString(), http.Request.Query["plan"].ToString()));
            return next(http);
        });
        app.UseRateLimiter();
        var authorizationCalls = 0;
        app.Use((http, next) =>
        {
            Interlocked.Increment(ref authorizationCalls);
            return next(http);
        });
        app.MapGet("/api/platform/{**rest}", () => TypedResults.Ok()).RequireRateLimiting(TenantPlanRateLimiterPolicy.Name);
        app.MapGet("/apps/{**rest}", () => TypedResults.Ok()).RequireRateLimiting(TenantPlanRateLimiterPolicy.Name);
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();

        using var first = await client.GetAsync("/api/platform/tenant?tenant=bakery-a&plan=free&user=alice", Ct);
        using var second = await client.GetAsync("/apps/crm?tenant=bakery-a&plan=free&user=bob", Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        using var denied = await client.GetAsync("/apps/crm?tenant=bakery-a&plan=free&user=alice", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
        Assert.Equal("application/problem+json", denied.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(denied.Headers.RetryAfter?.Delta);
        Assert.True(denied.Headers.RetryAfter.Delta > TimeSpan.Zero);
        using var problem = await JsonDocument.ParseAsync(await denied.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal(429, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("https://onebiz.dev/problems/rate-limited", problem.RootElement.GetProperty("type").GetString());
        Assert.Equal("Too many requests", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal("free", problem.RootElement.GetProperty("plan").GetString());
        Assert.Equal(2, problem.RootElement.GetProperty("limit").GetInt32());
        Assert.Equal(2, authorizationCalls);

        using var otherTenant = await client.GetAsync("/api/platform/tenant?tenant=bakery-b&plan=free&user=alice", Ct);
        Assert.Equal(HttpStatusCode.OK, otherTenant.StatusCode);

        for (var i = 0; i < 3; i++)
        {
            using var upgraded = await client.GetAsync("/apps/crm?tenant=bakery-a&plan=growth&user=alice", Ct);
            Assert.Equal(HttpStatusCode.OK, upgraded.StatusCode);
        }

        using var upgradedDenied = await client.GetAsync("/apps/crm?tenant=bakery-a&plan=growth&user=alice", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, upgradedDenied.StatusCode);
        using var downgraded = await client.GetAsync("/apps/crm?tenant=bakery-a&plan=free&user=alice", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, downgraded.StatusCode);
        using var backToGrowth = await client.GetAsync("/apps/crm?tenant=bakery-a&plan=growth&user=alice", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, backToGrowth.StatusCode);
        Assert.Equal(6, authorizationCalls);
    }

    [Fact]
    public async Task MissingCsrfHeaderRejectsBeforePlanLookupAndLeavesTheTenantBucketUntouched()
    {
        var session = new EntitlementTestSession(accessToken: EntitlementTestSession.CreateAccessToken(
            """{"organization":["bakery-a"]}"""));
        var source = new FreeEntitlementSource();
        await using var factory = new WebApplicationFactory<Program>();
        await using var gateway = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
            builder.UseSetting("Oidc:Authority", "https://identity.test");
            builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
            builder.UseSetting("RateLimits:Free", "1");
            builder.ConfigureTestServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.RemoveAll<IDistributedCache>();
                services.AddDistributedMemoryCache();
                session.Register(services);
                services.AddSingleton<IEntitlementSource>(source);
            });
        });
        using var client = gateway.CreateClient();

        using var rejected = await client.GetAsync("/api/platform/tenant", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("Missing X-CSRF header.", await rejected.Content.ReadAsStringAsync(Ct));
        Assert.Equal(0, source.Calls);

        using var allowed = await client.GetAsync("/apps/crm", Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(1, source.Calls);
        using var limited = await client.GetAsync("/apps/crm", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    public async Task EndpointsWithoutThePolicyRemainUnlimited()
    {
        var builder = CreateBuilder();
        await using var app = builder.Build();
        app.UseRateLimiter();
        app.MapGet("/limited", () => TypedResults.Ok()).RequireRateLimiting(TenantPlanRateLimiterPolicy.Name);
        app.MapGet("/bff/user", () => TypedResults.Ok());
        app.MapGet("/health", () => TypedResults.Ok());
        app.MapGet("/index.html", () => TypedResults.Ok());
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();

        using var first = await client.GetAsync("/limited", Ct);
        using var denied = await client.GetAsync("/limited", Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
        foreach (var path in new[] { "/bff/user", "/health", "/index.html" })
        {
            for (var i = 0; i < 3; i++)
            {
                using var response = await client.GetAsync(path, Ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }
    }

    [Fact]
    public async Task BillingBypassesTheTenantBudgetAndLimitsEachUser()
    {
        const string path = "/api/platform/subscription";
        const int billingLimit = 2;
        var token = EntitlementTestSession.CreateAccessToken("""{"organization":["bakery-a"]}""");
        var session = new EntitlementTestSession(accessToken: token);
        var source = new FreeEntitlementSource();
        using var platform = new HttpMessageInvoker(new PlatformHandler(token));
        var builder = CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimits:Billing"] = "2",
            ["Services:platform:http:0"] = "http://platform.test",
        });
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        builder.Services.AddDistributedMemoryCache();
        builder.Services.AddHybridCache();
        builder.Services.AddServiceDiscovery();
        builder.Services.AddSingleton<IEntitlementSource>(source);
        // Records the generation bump the proxy makes after a successful plan change.
        var generations = new RecordingGenerations();
        builder.Services.AddSingleton<IEntitlementGenerations>(generations);
        session.Register(builder.Services);
        builder.AddPlatformProxy();
        builder.Services.AddSingleton<IForwarderHttpClientFactory>(new PlatformForwarderClientFactory(platform));
        await using var app = builder.Build();
        app.UseRouting();
        app.Use((http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", http.Request.Query["user"].ToString())], "test"));
            return next(http);
        });
        app.UseMiddleware<TenantPlanMiddleware>();
        app.UseRateLimiter();
        app.UseAuthorization();
        app.MapReverseProxy();
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("Cookie", "session=browser");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", "forged-tenant");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "browser-token");

        for (var i = 0; i < 2; i++)
        {
            using var allowed = await client.GetAsync(path + "?user=alice", Ct);
            Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
        }

        using var tenantDenied = await client.GetAsync(path + "?user=alice", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, tenantDenied.StatusCode);
        Assert.Equal(3, source.Calls);

        for (var i = 0; i < billingLimit; i++)
        {
            using var upgrade = await client.PostAsync(path + "?user=alice", null, Ct);
            Assert.Equal(HttpStatusCode.NoContent, upgrade.StatusCode);
        }

        using var denied = await client.PostAsync(path + "?user=alice", null, Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
        Assert.Equal("application/problem+json", denied.Content.Headers.ContentType?.MediaType);
        Assert.True(denied.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        using var problem = await JsonDocument.ParseAsync(await denied.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal(429, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("https://onebiz.dev/problems/rate-limited", problem.RootElement.GetProperty("type").GetString());
        Assert.Equal("Too many requests", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal("billing", problem.RootElement.GetProperty("plan").GetString());
        Assert.Equal(billingLimit, problem.RootElement.GetProperty("limit").GetInt32());

        using var otherUser = await client.PostAsync(path + "?user=bob", null, Ct);
        Assert.Equal(HttpStatusCode.NoContent, otherUser.StatusCode);
        Assert.Equal(3, source.Calls);
        var cache = app.Services.GetRequiredService<IDistributedCache>();
        Assert.Contains("bakery-a", generations.Advanced);
    }

    [Fact]
    public async Task YarpExposesThePolicyAsEndpointMetadataForPlanResolution()
    {
        var builder = CreateBuilder();
        builder.Services.AddServiceDiscovery();
        builder.AddPlatformProxy();
        await using var app = builder.Build();
        app.MapReverseProxy();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
            .OrderBy(endpoint => endpoint.DisplayName, StringComparer.Ordinal);

        Assert.Collection(endpoints,
            endpoint => Assert.Equal(TenantPlanRateLimiterPolicy.Name,
                endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName),
            endpoint => Assert.Equal(BillingRateLimiterPolicy.Name,
                endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName),
            endpoint => Assert.Equal(TenantPlanRateLimiterPolicy.Name,
                endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName));
    }

    private static WebApplicationBuilder CreateBuilder()
    {
        // These in-memory hosts do not need file watchers or configuration reloads.
        var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimits:Free"] = "2",
            ["RateLimits:Growth"] = "3",
            ["RateLimits:Anonymous"] = "1",
        });
        builder.Services.AddTenantPlanRateLimiting(builder.Configuration);

        // The platform proxy references the module policies by name.
        builder.Services.AddAuthorization(options => options.AddPolicy(
            ModuleRoutes.Policy("reports"), policy => policy.RequireAuthenticatedUser()));
        return builder;
    }

    private sealed class FreeEntitlementSource : IEntitlementSource
    {
        public int Calls { get; private set; }

        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(new TenantEntitlements(tenant, "free", new HashSet<string> { "crm" }));
        }

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An allowed request must not load the plan catalog.");
    }

    private sealed class PlatformForwarderClientFactory(HttpMessageInvoker platform) : IForwarderHttpClientFactory
    {
        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) => platform;
    }

    private sealed class PlatformHandler(string token) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/subscription", request.RequestUri?.AbsolutePath);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal("bakery-a", Assert.Single(request.Headers.GetValues("X-Tenant-Id")));
            Assert.Equal(new AuthenticationHeaderValue("Bearer", token), request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    private sealed class RecordingGenerations : IEntitlementGenerations
    {
        public ConcurrentQueue<string> Advanced { get; } = new();

        public ValueTask<string?> GetAsync(string tenant, CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);

        public ValueTask<string?> AdvanceAsync(string tenant, Guid? eventId, CancellationToken cancellationToken)
        {
            Advanced.Enqueue(tenant);
            return ValueTask.FromResult<string?>(null);
        }
    }
}
