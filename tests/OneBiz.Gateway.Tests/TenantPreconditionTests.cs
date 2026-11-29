using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OneBiz.Gateway.Entitlements;
using Wolverine;
using Yarp.ReverseProxy.Forwarder;

namespace OneBiz.Gateway.Tests;

public sealed class TenantPreconditionTests
{
    private const string Header = "X-OneBiz-Tenant";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MatchingTenantReachesPlatformWithoutTheHeader()
    {
        await using var gateway = Gateway.Create();
        using var client = gateway.CreateClient();

        using var response = await client.SendAsync(Request("/api/platform/tenant", "bakery-a"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/api/tenant", forwarded.PathAndQuery);
        Assert.Equal("bakery-a", forwarded.TenantId);
        Assert.False(forwarded.HasPreconditionHeader);
    }

    [Fact]
    public async Task MismatchIsA409ProblemBeforeAnyPlanLookupPermitOrProxying()
    {
        await using var gateway = Gateway.Create(freeRateLimit: 1);
        using var client = gateway.CreateClient();

        using var response = await client.SendAsync(Request("/api/platform/tenant", "bakery-b"), Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var problem = json.RootElement;
        Assert.Equal("https://onebiz.dev/problems/tenant-mismatch", problem.GetProperty("type").GetString());
        Assert.Equal("The selected tenant has changed", problem.GetProperty("title").GetString());
        Assert.Equal(409, problem.GetProperty("status").GetInt32());
        Assert.Equal("bakery-b", problem.GetProperty("expectedTenant").GetString());
        Assert.Equal("bakery-a", problem.GetProperty("currentTenant").GetString());
        Assert.Empty(gateway.Upstream.Requests);
        Assert.Equal(0, gateway.Entitlements.Calls);

        // The single free-plan permit is still there: the 409 did not use it.
        using var allowed = await client.SendAsync(Request("/api/platform/tenant", "bakery-a"), Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var limited = await client.SendAsync(Request("/api/platform/tenant", "bakery-a"), Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Single(gateway.Upstream.Requests);

        // One plan lookup per matching request (the limiter needs the plan), none for the mismatch.
        Assert.Equal(2, gateway.Entitlements.Calls);
    }

    [Fact]
    public async Task MismatchAlsoGuardsWrites()
    {
        await using var gateway = Gateway.Create();
        using var client = gateway.CreateClient();
        using var request = Request("/api/platform/subscription", "bakery-b", HttpMethod.Post);

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task NoSelectionMakesAnyHeaderAMismatchWithANullCurrentTenant()
    {
        await using var gateway = Gateway.Create(tenant: null);
        using var client = gateway.CreateClient();

        using var response = await client.SendAsync(Request("/api/platform/tenant", "bakery-a"), Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("bakery-a", json.RootElement.GetProperty("expectedTenant").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("currentTenant").ValueKind);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task AnonymousCallsKeepTheirUnauthorizedAnswer()
    {
        await using var gateway = Gateway.Create(authenticated: false);
        using var client = gateway.CreateClient();

        using var response = await client.SendAsync(Request("/api/platform/tenant", "bakery-b"), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task WithoutTheHeaderNothingChanges()
    {
        await using var gateway = Gateway.Create();
        using var client = gateway.CreateClient();

        using var response = await client.SendAsync(Request("/api/platform/tenant", header: null), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("bakery-a", Assert.Single(gateway.Upstream.Requests).TenantId);
    }

    [Fact]
    public async Task ARepeatedHeaderIsABadRequest()
    {
        await using var gateway = Gateway.Create();
        using var client = gateway.CreateClient();
        using var request = Request("/api/platform/tenant", header: null);
        request.Headers.TryAddWithoutValidation(Header, ["bakery-a", "bakery-a"]);

        using var response = await client.SendAsync(request, Ct);

        await AssertInvalidHeaderAsync(response);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task ABlankHeaderIsABadRequest()
    {
        // The test host drops a header whose value is completely empty, so blank (spaces only) stands for empty here.
        await using var gateway = Gateway.Create();
        using var client = gateway.CreateClient();

        using var response = await client.SendAsync(Request("/api/platform/tenant", "   "), Ct);

        await AssertInvalidHeaderAsync(response);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task AHeaderLongerThanSixtyFourCharactersIsABadRequest()
    {
        await using var gateway = Gateway.Create();
        using var client = gateway.CreateClient();

        using var tooLong = await client.SendAsync(Request("/api/platform/tenant", new string('a', 65)), Ct);
        await AssertInvalidHeaderAsync(tooLong);

        // 64 characters is still a well-formed header: it simply is not the selected tenant.
        using var longest = await client.SendAsync(Request("/api/platform/tenant", new string('a', 64)), Ct);
        Assert.Equal(HttpStatusCode.Conflict, longest.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task BffRoutesAreNotChecked()
    {
        await using var gateway = Gateway.Create();
        using var client = gateway.CreateClient();

        using var response = await client.SendAsync(Request("/bff/user", "bakery-z"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task APlatformConflictPassesThroughUnchanged()
    {
        await using var gateway = Gateway.Create();
        using var client = gateway.CreateClient();
        using var request = Request("/api/platform/subscription", "bakery-a", HttpMethod.Post);
        request.Content = new StringContent("""{"plan":"free"}""", Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Already on this plan", json.RootElement.GetProperty("title").GetString());
        Assert.False(json.RootElement.TryGetProperty("expectedTenant", out _));
        Assert.Single(gateway.Upstream.Requests);
    }

    private static async Task AssertInvalidHeaderAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Invalid X-OneBiz-Tenant header", json.RootElement.GetProperty("title").GetString());
    }

    private static HttpRequestMessage Request(string path, string? header, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        request.Headers.Add("X-CSRF", "1");
        if (header is not null)
        {
            request.Headers.TryAddWithoutValidation(Header, header);
        }

        return request;
    }

    private sealed class Gateway : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _root;
        private readonly WebApplicationFactory<Program> _factory;
        private readonly HttpMessageInvoker _invoker;

        private Gateway(WebApplicationFactory<Program> root, WebApplicationFactory<Program> factory,
            HttpMessageInvoker invoker, RecordingPlatformHandler upstream, CountingEntitlementSource entitlements)
        {
            _root = root;
            _factory = factory;
            _invoker = invoker;
            Upstream = upstream;
            Entitlements = entitlements;
        }

        public RecordingPlatformHandler Upstream { get; }

        public CountingEntitlementSource Entitlements { get; }

        public static Gateway Create(string? tenant = "bakery-a", bool authenticated = true, int freeRateLimit = 100)
        {
            var token = EntitlementTestSession.CreateAccessToken("""{"organization":["bakery-a","bakery-b"]}""");
            var session = new EntitlementTestSession(tenant, accessToken: token);
            var entitlements = new CountingEntitlementSource();
            var upstream = new RecordingPlatformHandler();
            var invoker = new HttpMessageInvoker(upstream);
            var root = new WebApplicationFactory<Program>();
            var factory = root.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
                builder.UseSetting("Oidc:Authority", "https://identity.test");
                builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
                builder.UseSetting("Services:platform:http:0", "http://platform.test");
                builder.UseSetting("RateLimits:Free", freeRateLimit.ToString(System.Globalization.CultureInfo.InvariantCulture));
                builder.ConfigureTestServices(services =>
                {
                    services.DisableAllExternalWolverineTransports();
                    services.RemoveAll<IDistributedCache>();
                    services.AddDistributedMemoryCache();
                    if (authenticated)
                    {
                        session.Register(services);
                    }
                    else
                    {
                        // The real cookie and OIDC handlers, without a discovery document to download.
                        services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
                            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                                new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://identity.test/authorize" }));
                    }

                    services.AddSingleton<IEntitlementSource>(entitlements);
                    services.RemoveAll<IForwarderHttpClientFactory>();
                    services.AddSingleton<IForwarderHttpClientFactory>(new StubForwarderClientFactory(invoker));
                });
            });
            return new Gateway(root, factory, invoker, upstream, entitlements);
        }

        public HttpClient CreateClient() =>
            _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            await _root.DisposeAsync();
            _invoker.Dispose();
        }
    }

    private sealed class CountingEntitlementSource : IEntitlementSource
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult(new TenantEntitlements(tenant, "free", new HashSet<string>(["crm", "commerce"], StringComparer.Ordinal)));
        }

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<EntitlementPlan[]>([new("free", 1, ["crm", "commerce"])]);
    }

    private sealed class StubForwarderClientFactory(HttpMessageInvoker invoker) : IForwarderHttpClientFactory
    {
        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) => invoker;
    }

    private sealed record ForwardedRequest(string? PathAndQuery, string? TenantId, bool HasPreconditionHeader);

    private sealed class RecordingPlatformHandler : HttpMessageHandler
    {
        public ConcurrentQueue<ForwardedRequest> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(new ForwardedRequest(
                request.RequestUri?.PathAndQuery,
                request.Headers.TryGetValues("X-Tenant-Id", out var tenants) ? string.Join(",", tenants) : null,
                request.Headers.Contains(Header)));
            if (request.RequestUri?.AbsolutePath == "/api/subscription")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"title":"Already on this plan","status":409}""", Encoding.UTF8, "application/problem+json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }
    }
}
