using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Entitlements;
using Wolverine;
using Yarp.ReverseProxy.Forwarder;

namespace OneBiz.Gateway.Tests;

public sealed class WebsiteProxyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SiteRouteForwardsOnSitesOriginWithoutPrefixAndStripsGatewayCredentials()
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateSitesClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/bakery-a/");
        request.Headers.Add("Cookie", $"{BffAuthentication.SessionCookieName}=session-secret; {BffAuthentication.SessionCookieName}C1=chunk");
        request.Headers.Add("X-Tenant-Id", "forged-tenant");
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Add("X-Forwarded-Prefix", "/forged");
        request.Headers.Add("X-Forwarded-Host", "evil.example");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "browser-token");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/bakery-a/", forwarded.PathAndQuery);
        Assert.Null(forwarded.ForwardedPrefix);
        Assert.Equal("localhost:7010", forwarded.ForwardedHost);
        Assert.Equal("https", forwarded.ForwardedProto);
        Assert.Null(forwarded.Cookie);
        Assert.Null(forwarded.Authorization);
        Assert.Null(forwarded.TenantId);
        Assert.Null(forwarded.Csrf);
    }

    [Fact]
    public async Task SiteRoutePreservesWebsiteOwnCookiesWhileStrippingSessionCookie()
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateSitesClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/bakery-a/about?preview=1");
        request.Headers.Add("Cookie", $"{BffAuthentication.SessionCookieName}=session-secret; .OrchardCore.Antiforgery=token-123");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/bakery-a/about?preview=1", forwarded.PathAndQuery);
        Assert.Null(forwarded.ForwardedPrefix);
        Assert.Equal(".OrchardCore.Antiforgery=token-123", forwarded.Cookie);
    }

    [Fact]
    public async Task SiteRouteAllowsAnonymousVisitorsAndUsesAnonymousRateLimit()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false, anonymousLimit: 1);
        using var client = gateway.CreateSitesClient();

        using var first = await client.GetAsync("/bakery-a/", Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/bakery-a/", forwarded.PathAndQuery);
        Assert.Null(forwarded.ForwardedPrefix);
        Assert.Null(forwarded.Cookie);
        Assert.Null(forwarded.Authorization);
        Assert.Null(forwarded.TenantId);

        using var limited = await client.GetAsync("/bakery-a/", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("application/problem+json", limited.Content.Headers.ContentType?.MediaType);
        using var json = await JsonDocument.ParseAsync(await limited.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal("anonymous", json.RootElement.GetProperty("plan").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("limit").GetInt32());
        Assert.Single(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/host")]
    [InlineData("/host/")]
    [InlineData("/host/admin")]
    [InlineData("/HOST/")]
    [InlineData("/health")]
    [InlineData("/HEALTH")]
    [InlineData("/alive")]
    [InlineData("/ALIVE")]
    [InlineData("/api/me")]
    [InlineData("/api/platform/tenant")]
    [InlineData("/bff/user")]
    [InlineData("/bff/login")]
    [InlineData("/apps/commerce/")]
    [InlineData("/apps/storefront/")]
    [InlineData("/index.html")]
    public async Task SitesOriginBlockedAndGatewayPathsReturn404WithoutForwarding(string path)
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateSitesClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/sites/bakery-a/about?x=1", "https://localhost:7010/bakery-a/about?x=1")]
    [InlineData("/sites/bakery-a/", "https://localhost:7010/bakery-a/")]
    [InlineData("/sites/bakery-a", "https://localhost:7010/bakery-a")]
    [InlineData("/sites/bakery-a/hello%20world?x=1&y=2", "https://localhost:7010/bakery-a/hello%20world?x=1&y=2")]
    [InlineData("/sites/@evil.com/path", "https://localhost:7010/%40evil.com/path")]
    public async Task AppOriginSitesPathRedirectsToPublicOrigin(string path, string expectedLocation)
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateAppClient();

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(expectedLocation, response.Headers.Location?.OriginalString);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/sites")]
    [InlineData("/sites/")]
    [InlineData("/SITES/")]
    [InlineData("/sites/host")]
    [InlineData("/sites/host/")]
    [InlineData("/sites/host/x")]
    [InlineData("/sites/host/admin")]
    [InlineData("/SITES/Host/")]
    public async Task AppOriginHostTenantAndBareSitesPathsReturn404WithoutForwarding(string path)
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateAppClient();

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task AppOriginDoesNotProxyWebsitePaths()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateAppClient();

        using var response = await client.GetAsync("/bakery-a/", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task StorefrontEntryPointRedirectsToSelectedTenantAdminOnGrowth()
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateAppClient();

        using var response = await client.GetAsync("/apps/storefront/", Ct);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://localhost:7010/bakery-a/admin", response.Headers.Location?.OriginalString);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task StorefrontEntryPointReturnsUpgradeProblemOnFree()
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "free");
        using var client = gateway.CreateAppClient();

        using var response = await client.GetAsync("/apps/storefront/", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        var problem = json.RootElement;
        Assert.Equal("https://onebiz.dev/problems/module-not-in-plan", problem.GetProperty("type").GetString());
        Assert.Equal("Module not in plan", problem.GetProperty("title").GetString());
        Assert.Equal("website", problem.GetProperty("module").GetString());
        Assert.Equal("free", problem.GetProperty("currentPlan").GetString());
        Assert.Equal("growth", problem.GetProperty("upgradeTo").GetString());
        Assert.Equal("/api/platform/subscription", problem.GetProperty("upgradeUrl").GetString());
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task SiteRouteSkipsBffSessionStoreWhenTicketStoreThrows()
    {
        var ticketStore = new ThrowingTicketStore();
        await using var gateway = GatewayHarness.Create(authenticated: false, ticketStore: ticketStore);
        var cookieValue = gateway.CreateProtectedSessionCookie("session-key-1");
        using var appClient = gateway.CreateAppClient();
        using var sitesClient = gateway.CreateSitesClient();

        // Confirm the protected cookie really hits the ticket store on BFF paths on the app origin.
        using (var bffRequest = new HttpRequestMessage(HttpMethod.Get, "/bff/user"))
        {
            bffRequest.Headers.Add("X-CSRF", "1");
            bffRequest.Headers.Add("Cookie", $"{BffAuthentication.SessionCookieName}={cookieValue}");
            using var bffResponse = await appClient.SendAsync(bffRequest, Ct);
            Assert.Equal(HttpStatusCode.InternalServerError, bffResponse.StatusCode);
        }

        Assert.True(ticketStore.RetrieveCalls > 0);
        ticketStore.Reset();

        // Public website requests on the sites origin must never invoke BFF authentication or touch the ticket store.
        using var siteRequest = new HttpRequestMessage(HttpMethod.Get, "/bakery-a/");
        siteRequest.Headers.Add("Cookie", $"{BffAuthentication.SessionCookieName}={cookieValue}");
        using var response = await sitesClient.SendAsync(siteRequest, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, ticketStore.RetrieveCalls);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/bakery-a/", forwarded.PathAndQuery);
        Assert.Null(forwarded.ForwardedPrefix);
        Assert.Null(forwarded.Cookie);

        // BFF paths on the sites origin also return 404 without touching the ticket store.
        using var sitesBffRequest = new HttpRequestMessage(HttpMethod.Get, "/bff/user");
        sitesBffRequest.Headers.Add("X-CSRF", "1");
        sitesBffRequest.Headers.Add("Cookie", $"{BffAuthentication.SessionCookieName}={cookieValue}");
        using var sitesBffResponse = await sitesClient.SendAsync(sitesBffRequest, Ct);

        Assert.Equal(HttpStatusCode.NotFound, sitesBffResponse.StatusCode);
        Assert.Equal(0, ticketStore.RetrieveCalls);
        Assert.Single(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task LocalWebsiteNotFoundEndpointsBypassAnonymousRateLimit()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false, anonymousLimit: 1);
        using var client = gateway.CreateSitesClient();

        using var first = await client.GetAsync("/bakery-a/", Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var limited = await client.GetAsync("/bakery-a/", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        using var hostAdmin = await client.GetAsync("/host/admin", Ct);
        Assert.Equal(HttpStatusCode.NotFound, hostAdmin.StatusCode);

        using var root = await client.GetAsync("/", Ct);
        Assert.Equal(HttpStatusCode.NotFound, root.StatusCode);

        using var health = await client.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.NotFound, health.StatusCode);

        using var bffUser = await client.GetAsync("/bff/user", Ct);
        Assert.Equal(HttpStatusCode.NotFound, bffUser.StatusCode);

        Assert.Single(gateway.Upstream.Requests);
    }

    private sealed class GatewayHarness : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _root;
        private readonly WebApplicationFactory<Program> _factory;
        private readonly HttpMessageInvoker _invoker;

        private GatewayHarness(
            WebApplicationFactory<Program> root,
            WebApplicationFactory<Program> factory,
            HttpMessageInvoker invoker,
            RecordingWebsiteHandler upstream)
        {
            _root = root;
            _factory = factory;
            _invoker = invoker;
            Upstream = upstream;
        }

        public RecordingWebsiteHandler Upstream { get; }

        public static GatewayHarness Create(
            bool authenticated,
            string plan = "growth",
            int? anonymousLimit = null,
            ITicketStore? ticketStore = null)
        {
            var token = EntitlementTestSession.CreateAccessToken("""{"organization":["bakery-a"]}""");
            var session = authenticated ? new EntitlementTestSession(accessToken: token) : null;
            var source = new StubEntitlementSource(plan);
            var upstream = new RecordingWebsiteHandler();
            var invoker = new HttpMessageInvoker(upstream);
            var root = new WebApplicationFactory<Program>();
            var factory = root.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
                builder.UseSetting("Oidc:Authority", "https://identity.test");
                builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
                builder.UseSetting("Services:website:http:0", "http://website.test");
                if (anonymousLimit is { } limit)
                {
                    builder.UseSetting("RateLimits:Anonymous", limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                builder.ConfigureTestServices(services =>
                {
                    services.DisableAllExternalWolverineTransports();
                    services.RemoveAll<IDistributedCache>();
                    services.AddDistributedMemoryCache();
                    if (ticketStore is not null)
                    {
                        services.RemoveAll<ITicketStore>();
                        services.AddSingleton(ticketStore);
                    }

                    session?.Register(services);
                    services.AddSingleton<IEntitlementSource>(source);
                    services.RemoveAll<IForwarderHttpClientFactory>();
                    services.AddSingleton<IForwarderHttpClientFactory>(new StubForwarderClientFactory(invoker));
                });
            });
            return new GatewayHarness(root, factory, invoker, upstream);
        }

        public string CreateProtectedSessionCookie(string sessionKey)
        {
            var options = _factory.Services
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(CookieAuthenticationDefaults.AuthenticationScheme);
            var identity = new ClaimsIdentity(
                [new Claim("Microsoft.AspNetCore.Authentication.Cookies-SessionId", sessionKey)],
                CookieAuthenticationDefaults.AuthenticationScheme);
            var ticket = new AuthenticationTicket(
                new ClaimsPrincipal(identity),
                CookieAuthenticationDefaults.AuthenticationScheme);
            return options.TicketDataFormat.Protect(ticket);
        }

        public HttpClient CreateAppClient() =>
            _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost:7008"),
                AllowAutoRedirect = false,
            });

        public HttpClient CreateSitesClient() =>
            _factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost:7010"),
                AllowAutoRedirect = false,
            });

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            await _root.DisposeAsync();
            _invoker.Dispose();
        }
    }

    private sealed class StubEntitlementSource(string plan) : IEntitlementSource
    {
        private static readonly EntitlementPlan[] Catalog =
        [
            new("free", 1, ["crm", "commerce"]),
            new("growth", 2, ["crm", "commerce", "inventory", "website"]),
            new("pro", 3, ["crm", "commerce", "inventory", "website", "integrations", "reports"]),
        ];

        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken)
        {
            string[] modules = plan switch
            {
                "free" => ["crm", "commerce"],
                "growth" => ["crm", "commerce", "inventory", "website"],
                _ => ["crm", "commerce", "inventory", "website", "integrations", "reports"],
            };
            return ValueTask.FromResult(new TenantEntitlements(tenant, plan, new HashSet<string>(modules, StringComparer.Ordinal)));
        }

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Catalog);
    }

    private sealed class StubForwarderClientFactory(HttpMessageInvoker invoker) : IForwarderHttpClientFactory
    {
        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) => invoker;
    }

    private sealed record ForwardedRequest(
        string? PathAndQuery,
        string? ForwardedPrefix,
        string? ForwardedHost,
        string? ForwardedProto,
        string? Cookie,
        string? Authorization,
        string? TenantId,
        string? Csrf);

    private sealed class RecordingWebsiteHandler : HttpMessageHandler
    {
        public ConcurrentQueue<ForwardedRequest> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(new ForwardedRequest(
                request.RequestUri?.PathAndQuery,
                Header(request, "X-Forwarded-Prefix"),
                Header(request, "X-Forwarded-Host"),
                Header(request, "X-Forwarded-Proto"),
                Header(request, "Cookie"),
                request.Headers.Authorization?.ToString(),
                Header(request, "X-Tenant-Id"),
                Header(request, "X-CSRF")));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html></html>", Encoding.UTF8, "text/html"),
            });
        }

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : null;
    }

    private sealed class ThrowingTicketStore : ITicketStore
    {
        private int _retrieveCalls;

        public int RetrieveCalls => Volatile.Read(ref _retrieveCalls);

        public void Reset() => Interlocked.Exchange(ref _retrieveCalls, 0);

        public Task<string> StoreAsync(AuthenticationTicket ticket) =>
            throw new InvalidOperationException("Session store is unavailable.");

        public Task RenewAsync(string key, AuthenticationTicket ticket) =>
            throw new InvalidOperationException("Session store is unavailable.");

        public Task<AuthenticationTicket?> RetrieveAsync(string key)
        {
            Interlocked.Increment(ref _retrieveCalls);
            throw new InvalidOperationException("Session store is unavailable.");
        }

        public Task RemoveAsync(string key) =>
            throw new InvalidOperationException("Session store is unavailable.");
    }
}
