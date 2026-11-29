using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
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
        Assert.Null(forwarded.Host);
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
    [InlineData("/admin")]
    [InlineData("/default")]
    [InlineData("/default/")]
    [InlineData("/signin-oidc")]
    [InlineData("/signout-oidc")]
    [InlineData("/signout-callback-oidc")]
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

    [Theory]
    [InlineData("/bff/user", "localhost:7008")]
    [InlineData("/bakery-a/", "localhost:7008")]
    [InlineData("/bakery-a/", "evil.example")]
    public async Task SitesListenerRejectsNonSitesHostWithBadRequestWithoutForwarding(string path, string host)
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateSitesClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/bakery-a/")]
    [InlineData("/bff/user")]
    [InlineData("/sites/bakery-a/")]
    public async Task AppListenerRejectsSitesHostWithBadRequest(string path)
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateAppClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = "localhost:7010";
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task SitesListenerUsesConfiguredListenerPortOverride()
    {
        await using var gateway = GatewayHarness.Create(
            authenticated: true,
            plan: "growth",
            publicOrigin: "https://sites.example.com",
            listenerPort: 8081);

        using var sitesClient = gateway.CreateClientForListener(localPort: 8081, baseAddress: "https://sites.example.com");
        using var okResponse = await sitesClient.GetAsync("/bakery-a/", Ct);
        Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Null(forwarded.Host);
        Assert.Equal("sites.example.com", forwarded.ForwardedHost);

        using var wrongHostOnSitesListener = new HttpRequestMessage(HttpMethod.Get, "/bakery-a/");
        wrongHostOnSitesListener.Headers.Host = "app.example.com";
        using var badSitesResponse = await sitesClient.SendAsync(wrongHostOnSitesListener, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badSitesResponse.StatusCode);

        using var appClient = gateway.CreateAppClient();
        using var sitesHostOnAppListener = new HttpRequestMessage(HttpMethod.Get, "/bakery-a/");
        sitesHostOnAppListener.Headers.Host = "sites.example.com";
        using var badAppResponse = await appClient.SendAsync(sitesHostOnAppListener, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badAppResponse.StatusCode);

        Assert.Single(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task SiteRouteClearsUpstreamHostOverrideWhileKeepingXForwardedHost()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateSitesClient();

        using var response = await client.GetAsync("/bakery-a/menu", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Null(forwarded.Host);
        Assert.Equal("localhost:7010", forwarded.ForwardedHost);
    }

    [Fact]
    public async Task SiteResponseStripsGatewaySetCookieHeadersWhileKeepingTenantCookies()
    {
        string[] upstreamSetCookies =
        [
            $"{BffAuthentication.SessionCookieName}=; Path=/; Secure; Max-Age=0",
            $"{BffAuthentication.SessionCookieName}C1=poison; Path=/; Secure",
            $"{BffAuthentication.SessionCookieName}C12=poison; Path=/; Secure",
            ".AspNetCore.Correlation.abc123=x; Path=/; HttpOnly; Secure",
            ".AspNetCore.OpenIdConnect.Nonce.xyz=y; Path=/; HttpOnly; Secure",
            ".AspNetCore.Antiforgery.foo=z; Path=/; HttpOnly",
            "orchauth_bakery-a=auth-token; Path=/bakery-a; HttpOnly; Secure",
            "orchantiforgery_bakery-a=af-token; Path=/bakery-a; HttpOnly",
            "tenant_pref=dark; Path=/bakery-a; Expires=Wed, 21 Oct 2026 07:28:00 GMT",
        ];

        await using var gateway = GatewayHarness.Create(authenticated: false, responseSetCookies: upstreamSetCookies);
        using var client = gateway.CreateSitesClient();

        using var response = await client.GetAsync("/bakery-a/", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var clientSetCookies));
        Assert.Equal(
            [
                "orchauth_bakery-a=auth-token; Path=/bakery-a; HttpOnly; Secure",
                "orchantiforgery_bakery-a=af-token; Path=/bakery-a; HttpOnly",
                "tenant_pref=dark; Path=/bakery-a; Expires=Wed, 21 Oct 2026 07:28:00 GMT",
            ],
            clientSetCookies.ToArray());
    }

    private sealed class GatewayHarness : IAsyncDisposable
    {
        private const string LocalPortHeader = "X-Test-Local-Port";

        private readonly WebApplicationFactory<Program> _root;
        private readonly WebApplicationFactory<Program> _factory;
        private readonly HttpMessageInvoker _invoker;
        private readonly int _sitesListenerPort;

        private GatewayHarness(
            WebApplicationFactory<Program> root,
            WebApplicationFactory<Program> factory,
            HttpMessageInvoker invoker,
            RecordingWebsiteHandler upstream,
            int sitesListenerPort)
        {
            _root = root;
            _factory = factory;
            _invoker = invoker;
            Upstream = upstream;
            _sitesListenerPort = sitesListenerPort;
        }

        public RecordingWebsiteHandler Upstream { get; }

        public static GatewayHarness Create(
            bool authenticated,
            string plan = "growth",
            int? anonymousLimit = null,
            ITicketStore? ticketStore = null,
            string? publicOrigin = null,
            int? listenerPort = null,
            string[]? responseSetCookies = null)
        {
            var token = EntitlementTestSession.CreateAccessToken("""{"organization":["bakery-a"]}""");
            var session = authenticated ? new EntitlementTestSession(accessToken: token) : null;
            var source = new StubEntitlementSource(plan);
            var upstream = new RecordingWebsiteHandler(responseSetCookies);
            var invoker = new HttpMessageInvoker(upstream);
            var root = new WebApplicationFactory<Program>();
            var factory = root.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
                builder.UseSetting("Oidc:Authority", "https://identity.test");
                builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
                builder.UseSetting("Services:website:http:0", "http://website.test");
                if (publicOrigin is not null)
                {
                    builder.UseSetting("Website:PublicOrigin", publicOrigin);
                }

                if (listenerPort is { } port)
                {
                    builder.UseSetting("Website:ListenerPort", port.ToString(CultureInfo.InvariantCulture));
                }

                if (anonymousLimit is { } limit)
                {
                    builder.UseSetting("RateLimits:Anonymous", limit.ToString(CultureInfo.InvariantCulture));
                }

                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<IStartupFilter, LocalPortStartupFilter>();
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
            var effectiveSitesPort = listenerPort ?? (publicOrigin is not null ? new Uri(publicOrigin).Port : 7010);
            return new GatewayHarness(root, factory, invoker, upstream, effectiveSitesPort);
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
            CreateClientForListener(localPort: 7008, baseAddress: "https://localhost:7008");

        public HttpClient CreateSitesClient() =>
            CreateClientForListener(localPort: _sitesListenerPort, baseAddress: "https://localhost:7010");

        public HttpClient CreateClientForListener(int localPort, string baseAddress) =>
            _factory.CreateDefaultClient(
                new Uri(baseAddress),
                new LocalPortDelegatingHandler(localPort));

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            await _root.DisposeAsync();
            _invoker.Dispose();
        }

        private sealed class LocalPortDelegatingHandler(int localPort) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                request.Headers.Remove(LocalPortHeader);
                request.Headers.Add(LocalPortHeader, localPort.ToString(CultureInfo.InvariantCulture));
                return base.SendAsync(request, cancellationToken);
            }
        }

        private sealed class LocalPortStartupFilter : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
                app =>
                {
                    app.Use(async (context, middlewareNext) =>
                    {
                        if (context.Request.Headers.TryGetValue(LocalPortHeader, out var values)
                            && int.TryParse(values.FirstOrDefault(), CultureInfo.InvariantCulture, out var port))
                        {
                            context.Request.Headers.Remove(LocalPortHeader);
                            context.Connection.LocalPort = port;
                        }

                        await middlewareNext(context);
                    });

                    next(app);
                };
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
        string? Host,
        string? ForwardedPrefix,
        string? ForwardedHost,
        string? ForwardedProto,
        string? Cookie,
        string? Authorization,
        string? TenantId,
        string? Csrf);

    private sealed class RecordingWebsiteHandler(string[]? responseSetCookies = null) : HttpMessageHandler
    {
        public ConcurrentQueue<ForwardedRequest> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(new ForwardedRequest(
                request.RequestUri?.PathAndQuery,
                request.Headers.Host,
                Header(request, "X-Forwarded-Prefix"),
                Header(request, "X-Forwarded-Host"),
                Header(request, "X-Forwarded-Proto"),
                Header(request, "Cookie"),
                request.Headers.Authorization?.ToString(),
                Header(request, "X-Tenant-Id"),
                Header(request, "X-CSRF")));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html></html>", Encoding.UTF8, "text/html"),
            };
            if (responseSetCookies is not null)
            {
                foreach (var setCookie in responseSetCookies)
                {
                    response.Headers.TryAddWithoutValidation("Set-Cookie", setCookie);
                }
            }

            return Task.FromResult(response);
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
