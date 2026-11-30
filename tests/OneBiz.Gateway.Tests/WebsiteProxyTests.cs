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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.Proxy;
using Wolverine;
using Yarp.ReverseProxy.Forwarder;

namespace OneBiz.Gateway.Tests;

public sealed class WebsiteProxyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SiteHostForwardsPathUnchangedWithSiteHostAndStripsGatewayCredentials()
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateSiteClient("bakery-a");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/menu/today?x=1");
        request.Headers.Add("Cookie", $"{BffAuthentication.SessionCookieName}=session-secret; {BffAuthentication.SessionCookieName}C1=chunk");
        request.Headers.Add("X-Tenant-Id", "forged-tenant");
        request.Headers.Add("X-OneBiz-Tenant", "bakery-b");
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Add("X-Forwarded-Prefix", "/forged");
        request.Headers.Add("X-Forwarded-Host", "evil.example");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "browser-token");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/menu/today?x=1", forwarded.PathAndQuery);
        Assert.Null(forwarded.Host);
        Assert.Null(forwarded.ForwardedPrefix);
        Assert.Equal("bakery-a.dev.localhost:7010", forwarded.ForwardedHost);
        Assert.Equal("https", forwarded.ForwardedProto);
        Assert.Null(forwarded.Cookie);
        Assert.Null(forwarded.Authorization);
        Assert.Null(forwarded.TenantId);
        Assert.Null(forwarded.SelectedTenant);
        Assert.Null(forwarded.Csrf);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/admin")]
    [InlineData("/signin-oidc?code=abc&state=xyz")]
    [InlineData("/signout-callback-oidc")]
    [InlineData("/api/content")]
    [InlineData("/index.html")]
    [InlineData("/default")]
    [InlineData("/bakery-a/about")]
    public async Task SiteHostForwardsEverySitePathIncludingAdminAndSsoCallbacks(string path)
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateSiteClient("bakery-a");

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(path, Assert.Single(gateway.Upstream.Requests).PathAndQuery);
    }

    [Fact]
    public async Task SiteRoutePreservesWebsiteOwnCookiesWhileStrippingSessionCookie()
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateSiteClient("bakery-a");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/about?preview=1");
        request.Headers.Add("Cookie", $"{BffAuthentication.SessionCookieName}=session-secret; .OrchardCore.Antiforgery=token-123");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/about?preview=1", forwarded.PathAndQuery);
        Assert.Null(forwarded.ForwardedPrefix);
        Assert.Equal(".OrchardCore.Antiforgery=token-123", forwarded.Cookie);
    }

    [Fact]
    public async Task SiteRouteAllowsAnonymousVisitorsAndUsesTheSitesRateLimit()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false, sitesLimit: 1);
        using var client = gateway.CreateSiteClient("bakery-a");

        using var first = await client.GetAsync("/", Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/", forwarded.PathAndQuery);
        Assert.Null(forwarded.ForwardedPrefix);
        Assert.Null(forwarded.Cookie);
        Assert.Null(forwarded.Authorization);
        Assert.Null(forwarded.TenantId);

        using var limited = await client.GetAsync("/", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("application/problem+json", limited.Content.Headers.ContentType?.MediaType);
        using var json = await JsonDocument.ParseAsync(await limited.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal("sites", json.RootElement.GetProperty("plan").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("limit").GetInt32());
        Assert.Single(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/host")]
    [InlineData("/host/")]
    [InlineData("/host/admin")]
    [InlineData("/host/api/onebiz/sites/bakery-a")]
    [InlineData("/HOST/")]
    [InlineData("/health")]
    [InlineData("/HEALTH")]
    [InlineData("/alive")]
    [InlineData("/ALIVE")]
    [InlineData("/bff/user")]
    [InlineData("/bff/login")]
    public async Task SiteHostBlocksWebsiteHostEndpointsAndBffPathsWithoutForwarding(string path)
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateSiteClient("bakery-a");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/host")]
    [InlineData("/host/")]
    [InlineData("/host/admin")]
    [InlineData("/HOST/")]
    [InlineData("/health")]
    [InlineData("/alive")]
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
    [InlineData("/Bakery-A/")]
    [InlineData("/ab/")]
    public async Task BareSitesHostIsA404LandingForEverythingButLegacySlugLinks(string path)
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateSitesClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/bakery-a/about?x=1", "https://bakery-a.dev.localhost:7010/about?x=1")]
    [InlineData("/bakery-a/", "https://bakery-a.dev.localhost:7010/")]
    [InlineData("/bakery-a", "https://bakery-a.dev.localhost:7010/")]
    [InlineData("/bakery-a/admin", "https://bakery-a.dev.localhost:7010/admin")]
    [InlineData("/bakery-a/menu/", "https://bakery-a.dev.localhost:7010/menu/")]
    [InlineData("/bakery-a/hello%20world?x=1&y=2", "https://bakery-a.dev.localhost:7010/hello%20world?x=1&y=2")]
    [InlineData("/bakery-a?next=%2Fadmin", "https://bakery-a.dev.localhost:7010/?next=%2Fadmin")]
    public async Task LegacySlugLinkOnBareSitesHostRedirectsToTheSiteOrigin(string path, string expectedLocation)
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateSitesClient();

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(expectedLocation, response.Headers.Location?.OriginalString);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/sites/bakery-a/about?x=1", "https://bakery-a.dev.localhost:7010/about?x=1")]
    [InlineData("/sites/bakery-a/", "https://bakery-a.dev.localhost:7010/")]
    [InlineData("/sites/bakery-a", "https://bakery-a.dev.localhost:7010/")]
    [InlineData("/sites/bakery-a/admin", "https://bakery-a.dev.localhost:7010/admin")]
    [InlineData("/sites/bakery-a/hello%20world?x=1&y=2", "https://bakery-a.dev.localhost:7010/hello%20world?x=1&y=2")]
    public async Task AppOriginSitesPathRedirectsToTheSiteOrigin(string path, string expectedLocation)
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateAppClient();

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(expectedLocation, response.Headers.Location?.OriginalString);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/sites/@evil.com/path")]
    [InlineData("/sites/evil.com/path")]
    [InlineData("/sites/Bakery-A/")]
    [InlineData("/sites/ab/")]
    [InlineData("/sites/admin/")]
    [InlineData("/sites/bakery--a/")]
    [InlineData("/sites/%2e%2e/x")]
    [InlineData("/sites")]
    [InlineData("/sites/")]
    [InlineData("/SITES/")]
    [InlineData("/sites/host")]
    [InlineData("/sites/host/")]
    [InlineData("/sites/host/x")]
    [InlineData("/sites/host/admin")]
    [InlineData("/SITES/Host/")]
    public async Task AppOriginHostTenantBareSitesAndInvalidSlugsReturn404WithoutForwarding(string path)
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateAppClient();

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(response.Headers.Location);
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
    public async Task StorefrontEntryPointRedirectsToSelectedTenantAdminOnItsOwnOriginOnGrowth()
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateAppClient();

        using var response = await client.GetAsync("/apps/storefront/", Ct);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://bakery-a.dev.localhost:7010/admin", response.Headers.Location?.OriginalString);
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
        using var siteClient = gateway.CreateSiteClient("bakery-a");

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

        // Public website requests on a site origin must never invoke BFF authentication or touch the ticket store.
        using var siteRequest = new HttpRequestMessage(HttpMethod.Get, "/");
        siteRequest.Headers.Add("Cookie", $"{BffAuthentication.SessionCookieName}={cookieValue}");
        using var response = await siteClient.SendAsync(siteRequest, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, ticketStore.RetrieveCalls);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/", forwarded.PathAndQuery);
        Assert.Null(forwarded.ForwardedPrefix);
        Assert.Null(forwarded.Cookie);

        // BFF paths on a site origin also return 404 without touching the ticket store.
        using var sitesBffRequest = new HttpRequestMessage(HttpMethod.Get, "/bff/user");
        sitesBffRequest.Headers.Add("X-CSRF", "1");
        sitesBffRequest.Headers.Add("Cookie", $"{BffAuthentication.SessionCookieName}={cookieValue}");
        using var sitesBffResponse = await siteClient.SendAsync(sitesBffRequest, Ct);

        Assert.Equal(HttpStatusCode.NotFound, sitesBffResponse.StatusCode);
        Assert.Equal(0, ticketStore.RetrieveCalls);
        Assert.Single(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task SiteWritesHaveANarrowBudgetOfTheirOwn()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false, writeLimit: 1);
        using var client = gateway.CreateSiteClient("bakery-a");

        using var first = await client.PostAsync("/cart/items", new FormUrlEncodedContent([]), Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var limited = await client.PostAsync("/cart/items", new FormUrlEncodedContent([]), Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        // A whole page load (document, styles, photos) does not touch the write budget.
        for (var i = 0; i < 40; i++)
        {
            using var read = await client.GetAsync("/products", Ct);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }
    }

    [Fact]
    public async Task LocalWebsiteNotFoundEndpointsBypassTheSitesRateLimit()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false, sitesLimit: 1);
        using var client = gateway.CreateSiteClient("bakery-a");
        using var landing = gateway.CreateSitesClient();

        using var first = await client.GetAsync("/", Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var limited = await client.GetAsync("/", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        using var hostAdmin = await client.GetAsync("/host/admin", Ct);
        Assert.Equal(HttpStatusCode.NotFound, hostAdmin.StatusCode);

        using var health = await client.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.NotFound, health.StatusCode);

        using var bffUser = await client.GetAsync("/bff/user", Ct);
        Assert.Equal(HttpStatusCode.NotFound, bffUser.StatusCode);

        using var root = await landing.GetAsync("/", Ct);
        Assert.Equal(HttpStatusCode.NotFound, root.StatusCode);

        using var legacy = await landing.GetAsync("/bakery-a/", Ct);
        Assert.Equal(HttpStatusCode.Found, legacy.StatusCode);

        Assert.Single(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("bakery-a.dev.localhost:7010", "bakery-a.dev.localhost:7010")]
    [InlineData("BAKERY-A.Dev.Localhost:7010", "bakery-a.dev.localhost:7010")]
    [InlineData("a1b.dev.localhost:7010", "a1b.dev.localhost:7010")]
    [InlineData("shop-42.dev.localhost:7010", "shop-42.dev.localhost:7010")]
    public async Task SiteHostIsMatchedCaseInsensitivelyAndForwardedLowercase(string host, string expectedForwardedHost)
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateSitesClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/menu");
        request.Headers.Host = host;

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal(expectedForwardedHost, forwarded.ForwardedHost);
        Assert.Equal("/menu", forwarded.PathAndQuery);
    }

    [Theory]
    // Foreign authorities, or the right name on the wrong port: 400.
    [InlineData("localhost:7008", HttpStatusCode.BadRequest)]
    [InlineData("localhost", HttpStatusCode.BadRequest)]
    [InlineData("evil.example", HttpStatusCode.BadRequest)]
    [InlineData("bakery-a.evil.example:7010", HttpStatusCode.BadRequest)]
    [InlineData("bakery-a.dev.localhost.evil.example:7010", HttpStatusCode.BadRequest)]
    [InlineData("evildev.localhost:7010", HttpStatusCode.BadRequest)]
    [InlineData("bakery-a.dev.localhost:7008", HttpStatusCode.BadRequest)]
    [InlineData("bakery-a.dev.localhost", HttpStatusCode.BadRequest)]
    [InlineData("bakery-a.localhost:7010", HttpStatusCode.BadRequest)]
    // Names below the sites domain that are no site: 404.
    [InlineData("dev.localhost:7010", HttpStatusCode.NotFound)]
    [InlineData("host.dev.localhost:7010", HttpStatusCode.NotFound)]
    [InlineData("www.dev.localhost:7010", HttpStatusCode.NotFound)]
    [InlineData("api.dev.localhost:7010", HttpStatusCode.NotFound)]
    [InlineData("ab.dev.localhost:7010", HttpStatusCode.NotFound)]
    [InlineData("-bakery.dev.localhost:7010", HttpStatusCode.NotFound)]
    [InlineData("bakery-.dev.localhost:7010", HttpStatusCode.NotFound)]
    [InlineData("bakery--a.dev.localhost:7010", HttpStatusCode.NotFound)]
    [InlineData("bakery_a.dev.localhost:7010", HttpStatusCode.NotFound)]
    [InlineData("x.bakery-a.dev.localhost:7010", HttpStatusCode.NotFound)]
    public async Task SitesListenerAnswersForeignHosts400AndNonSiteNamesInTheDomain404WithoutForwarding(
        string host, HttpStatusCode expected)
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateSitesClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/menu");
        request.Headers.Host = host;
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("/bakery-a/", "localhost:7010")]
    [InlineData("/bff/user", "localhost:7010")]
    [InlineData("/sites/bakery-a/", "localhost:7010")]
    [InlineData("/", "bakery-a.dev.localhost:7010")]
    [InlineData("/bff/user", "bakery-a.dev.localhost:7010")]
    [InlineData("/sites/bakery-a/", "bakery-a.dev.localhost:7010")]
    [InlineData("/", "host.dev.localhost:7010")]
    public async Task AppListenerRejectsSitesAuthoritiesWithBadRequest(string path, string host)
    {
        await using var gateway = GatewayHarness.Create(authenticated: true, plan: "growth");
        using var client = gateway.CreateAppClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task SitesListenerUsesConfiguredListenerPortOverrideAndSitesDomain()
    {
        await using var gateway = GatewayHarness.Create(
            authenticated: true,
            plan: "growth",
            publicOrigin: "https://sites.example.com",
            listenerPort: 8081,
            sitesDomain: "sites.example.com");

        using var siteClient = gateway.CreateClientForListener(localPort: 8081, baseAddress: "https://bakery-a.sites.example.com");
        using var okResponse = await siteClient.GetAsync("/menu", Ct);
        Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Null(forwarded.Host);
        Assert.Equal("bakery-a.sites.example.com", forwarded.ForwardedHost);

        using var landingClient = gateway.CreateClientForListener(localPort: 8081, baseAddress: "https://sites.example.com");
        using var legacy = await landingClient.GetAsync("/bakery-a/menu", Ct);
        Assert.Equal(HttpStatusCode.Found, legacy.StatusCode);
        Assert.Equal("https://bakery-a.sites.example.com/menu", legacy.Headers.Location?.OriginalString);

        using var wrongHostOnSitesListener = new HttpRequestMessage(HttpMethod.Get, "/menu");
        wrongHostOnSitesListener.Headers.Host = "app.example.com";
        using var badSitesResponse = await siteClient.SendAsync(wrongHostOnSitesListener, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badSitesResponse.StatusCode);

        using var appClient = gateway.CreateAppClient();
        using var sitesHostOnAppListener = new HttpRequestMessage(HttpMethod.Get, "/menu");
        sitesHostOnAppListener.Headers.Host = "bakery-a.sites.example.com";
        using var badAppResponse = await appClient.SendAsync(sitesHostOnAppListener, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badAppResponse.StatusCode);

        Assert.Single(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task SiteRouteClearsUpstreamHostOverrideWhileKeepingXForwardedHost()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateSiteClient("bakery-a");

        using var response = await client.GetAsync("/menu", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Null(forwarded.Host);
        Assert.Equal("bakery-a.dev.localhost:7010", forwarded.ForwardedHost);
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
            "orchauth_bakery-a=auth-token; Path=/; HttpOnly; Secure",
            "orchantiforgery_bakery-a=af-token; Path=/; HttpOnly",
            "tenant_pref=dark; Path=/; Expires=Wed, 21 Oct 2026 07:28:00 GMT",
        ];

        await using var gateway = GatewayHarness.Create(authenticated: false, responseSetCookies: upstreamSetCookies);
        using var client = gateway.CreateSiteClient("bakery-a");

        using var response = await client.GetAsync("/", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var clientSetCookies));
        Assert.Equal(
            [
                "orchauth_bakery-a=auth-token; Path=/; HttpOnly; Secure",
                "orchantiforgery_bakery-a=af-token; Path=/; HttpOnly",
                "tenant_pref=dark; Path=/; Expires=Wed, 21 Oct 2026 07:28:00 GMT",
            ],
            clientSetCookies.ToArray());
    }

    [Theory]
    [InlineData("https://localhost:7010", "dev.localhost", "bakery-a", "https://bakery-a.dev.localhost:7010")]
    [InlineData("https://localhost:7010", null, "bakery-a", "https://bakery-a.dev.localhost:7010")]
    [InlineData("https://localhost:7010", " Sites.Test ", "shop-42", "https://shop-42.sites.test:7010")]
    [InlineData("https://sites.example.com", "sites.example.com", "bakery-a", "https://bakery-a.sites.example.com")]
    [InlineData("http://localhost:8080", "localhost", "bakery-a", "http://bakery-a.localhost:8080")]
    public void SiteOriginIsBuiltFromSchemePortDomainAndSlug(string origin, string? domain, string slug, string expected)
    {
        var sut = new WebsitePublicOrigin(origin, listenerPort: null, domain);

        Assert.Equal(expected, sut.SiteOrigin(slug));
        Assert.Equal($"{expected}/admin", sut.TenantAdminUrl(slug));
    }

    [Theory]
    [InlineData("bad_domain")]
    [InlineData("-dev.localhost")]
    [InlineData("dev..localhost")]
    [InlineData(".dev.localhost")]
    [InlineData("dev.localhost:7010")]
    [InlineData("dev.localhost/x")]
    [InlineData("https://dev.localhost")]
    public void InvalidSitesDomainFailsConfiguration(string domain)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Website:SitesDomain"] = domain })
            .Build();

        var failure = Assert.Throws<InvalidOperationException>(() => WebsitePublicOrigin.FromConfiguration(configuration));
        Assert.Contains("Website:SitesDomain", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("ab")]
    [InlineData("Bakery-A")]
    [InlineData("bakery--a")]
    [InlineData("evil.com")]
    [InlineData("@evil")]
    public void SiteOriginRejectsSlugsThatCannotBeHostLabels(string slug)
    {
        var sut = new WebsitePublicOrigin("https://localhost:7010");

        Assert.Throws<ArgumentException>(() => sut.SiteOrigin(slug));
        Assert.Null(sut.TenantAdminUrl(slug));
    }

    [Theory]
    [InlineData("/admin")]
    [InlineData("/admin/")]
    [InlineData("/Admin/Contents/ContentItems?x=1")]
    [InlineData("/signin-oidc?code=abc&state=xyz")]
    [InlineData("/signout-callback-oidc")]
    [InlineData("/Login")]
    [InlineData("/login?ReturnUrl=%2Fadmin")]
    [InlineData("/ExternalLogin")]
    [InlineData("/LoginWithTwoFactorAuthentication")]
    [InlineData("/LogOff")]
    [InlineData("/AccessDenied")]
    [InlineData("/Users/LogOff")]
    [InlineData("/users/ChangePassword")]
    [InlineData("/Error/403")]
    public async Task SiteAdminAndSignInResponsesCannotBeFramed(string path)
    {
        await using var gateway = GatewayHarness.Create(authenticated: false, siteSendsFrameHeaders: true);
        using var client = gateway.CreateSiteClient("bakery-a");

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The site's SAMEORIGIN becomes DENY; the site's own policy stays and the frame rule is one more policy next to it.
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal(["default-src 'self'", "frame-ancestors 'none'"], response.Headers.GetValues("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/about")]
    [InlineData("/administrator")]
    [InlineData("/adminx/panel")]
    [InlineData("/blog/admin")]
    [InlineData("/loginfo")]
    [InlineData("/products/signin-oidc")]
    [InlineData("/products/Users/LogOff")]
    [InlineData("/usersguide")]
    [InlineData("/errors")]
    public async Task StorefrontResponsesKeepWhatTheSiteSent(string path)
    {
        await using var gateway = GatewayHarness.Create(authenticated: false, siteSendsFrameHeaders: true);
        using var client = gateway.CreateSiteClient("bakery-a");

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("SAMEORIGIN", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("default-src 'self'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task StorefrontPagesGetNoFrameHeadersFromTheGateway()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false);
        using var client = gateway.CreateSiteClient("bakery-a");

        using var response = await client.GetAsync("/about", Ct);

        Assert.False(response.Headers.Contains("X-Frame-Options"));
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task ResponsesTheGatewayAnswersItselfOnTheAdminPathAreNotFrameableEither()
    {
        await using var gateway = GatewayHarness.Create(authenticated: false, sitesLimit: 1);
        using var client = gateway.CreateSiteClient("bakery-a");

        using var first = await client.GetAsync("/admin", Ct);
        using var limited = await client.GetAsync("/admin", Ct);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("DENY", Assert.Single(limited.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("frame-ancestors 'none'", Assert.Single(limited.Headers.GetValues("Content-Security-Policy")));
    }

    [Theory]
    [InlineData("/admin", true)]
    [InlineData("/ADMIN/x", true)]
    [InlineData("/signin-oidc", true)]
    [InlineData("/signout-callback-oidc", true)]
    [InlineData("/Login", true)]
    [InlineData("/ExternalLogins/LinkLogin", true)]
    [InlineData("/Users/LogOff", true)]
    [InlineData("/Error/403", true)]
    [InlineData("/shop/Error/403", false)]
    [InlineData("/", false)]
    [InlineData("", false)]
    [InlineData("/admin-guide", false)]
    [InlineData("/shop/admin", false)]
    public void FrameProtectionDecidesByTheFirstPathSegment(string path, bool protectedPath) =>
        Assert.Equal(protectedPath, WebsiteProxy.IsFrameProtectedPath(path));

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
            int? sitesLimit = null,
            int? writeLimit = null,
            ITicketStore? ticketStore = null,
            string? publicOrigin = null,
            int? listenerPort = null,
            string[]? responseSetCookies = null,
            string? sitesDomain = null,
            bool siteSendsFrameHeaders = false)
        {
            var token = EntitlementTestSession.CreateAccessToken("""{"organization":["bakery-a"]}""");
            var session = authenticated ? new EntitlementTestSession(accessToken: token) : null;
            var source = new StubEntitlementSource(plan);
            var upstream = new RecordingWebsiteHandler(responseSetCookies, siteSendsFrameHeaders);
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

                if (sitesDomain is not null)
                {
                    builder.UseSetting("Website:SitesDomain", sitesDomain);
                }

                if (writeLimit is { } writes)
                {
                    builder.UseSetting("RateLimits:Anonymous", writes.ToString(CultureInfo.InvariantCulture));
                }

                if (sitesLimit is { } limit)
                {
                    builder.UseSetting("RateLimits:Sites", limit.ToString(CultureInfo.InvariantCulture));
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

        /// <summary>A client on the bare sites origin (the landing that only redirects legacy links).</summary>
        public HttpClient CreateSitesClient() =>
            CreateClientForListener(localPort: _sitesListenerPort, baseAddress: "https://localhost:7010");

        /// <summary>A client on one site's own origin.</summary>
        public HttpClient CreateSiteClient(string slug) =>
            CreateClientForListener(localPort: _sitesListenerPort, baseAddress: $"https://{slug}.dev.localhost:7010");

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
        string? SelectedTenant,
        string? Csrf);

    private sealed class RecordingWebsiteHandler(string[]? responseSetCookies = null, bool frameHeaders = false) : HttpMessageHandler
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
                Header(request, "X-OneBiz-Tenant"),
                Header(request, "X-CSRF")));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html></html>", Encoding.UTF8, "text/html"),
            };
            if (frameHeaders)
            {
                response.Headers.TryAddWithoutValidation("X-Frame-Options", "SAMEORIGIN");
                response.Headers.TryAddWithoutValidation("Content-Security-Policy", "default-src 'self'");
            }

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
