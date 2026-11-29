using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OneBiz.Gateway.Bff;
using OneBiz.Gateway.Commerce;
using OneBiz.Gateway.Entitlements;
using Wolverine;

namespace OneBiz.Gateway.Tests;

public sealed class CommerceAdminProxyTests
{
    private static readonly string AdminToken = EntitlementTestSession.CreateAccessToken(
        """{"organization":["bakery-a","bakery-b"],"realm_access":{"roles":["offline_access","tenant-admin"]}}""");

    private static readonly string MemberToken = EntitlementTestSession.CreateAccessToken(
        """{"organization":["bakery-a","bakery-b"],"realm_access":{"roles":["offline_access"]}}""");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TenantAdminApiCallIsForwardedWithTheMedusaBearerAndWithoutBrowserCredentials()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        // No X-CSRF header: the Medusa SPA cannot send it.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/admin/users/me?fields=id,email");
        request.Headers.Add("Cookie", "__Host-onebiz=session-secret");
        request.Headers.Add("Authorization", "Bearer browser-jwt");
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Add("X-Tenant-Id", "bakery-b");
        request.Headers.Add("x-publishable-api-key", "pk_forged");
        request.Headers.Add("x-onebiz-sso-secret", "forged");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        using var json = await ReadJsonAsync(response);
        Assert.Equal("GET", json.RootElement.GetProperty("method").GetString());
        Assert.Equal("/admin/users/me", json.RootElement.GetProperty("path").GetString());
        Assert.Equal("?fields=id,email", json.RootElement.GetProperty("query").GetString());
        Assert.Equal("Bearer medusa-jwt-1", json.RootElement.GetProperty("authorization").GetString());
        Assert.False(json.RootElement.GetProperty("hasCookie").GetBoolean());
        Assert.False(json.RootElement.GetProperty("hasCsrf").GetBoolean());
        Assert.False(json.RootElement.GetProperty("hasTenantHeader").GetBoolean());
        Assert.False(json.RootElement.GetProperty("hasPublishableKey").GetBoolean());
        Assert.False(json.RootElement.GetProperty("hasSsoSecret").GetBoolean());

        var asked = Assert.Single(fixture.Tokens.Requests);
        Assert.Equal("bakery-a", asked.Tenant);
        Assert.Equal(new Uri("http://store-a.test"), asked.StoreEndpoint);
        Assert.Equal(new CommerceAdminIdentity("user-1", "alice@example.test", true, "Alice", "Baker"), asked.Identity);
    }

    [Fact]
    public async Task TheTokenIsRequestedOncePerUserAcrossCalls()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        for (var i = 0; i < 2; i++)
        {
            using var response = await client.GetAsync("/apps/commerce/admin/products", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = await ReadJsonAsync(response);
            Assert.Equal("Bearer medusa-jwt-1", json.RootElement.GetProperty("authorization").GetString());
        }

        Assert.Single(fixture.Tokens.Requests);
    }

    [Fact]
    public async Task StoreRejectingTheTokenEvictsItFromTheCache()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync("/apps/commerce/admin/expired", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal([("bakery-a", "user-1")], fixture.Tokens.Invalidated);
    }

    [Fact]
    public async Task PostBodyIsForwardedAndStoreCookiesAreDropped()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/apps/commerce/admin/products")
        {
            Content = new StringContent("""{"title":"Rye"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Origin", "http://localhost");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        using var json = await ReadJsonAsync(response);
        Assert.Equal("""{"title":"Rye"}""", json.RootElement.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData("https://evil.test", null, false)]
    [InlineData("null", null, false)]
    [InlineData("http://localhost:81", null, false)]
    [InlineData("https://localhost", null, false)]
    [InlineData("http://localhost", null, true)]
    [InlineData("HTTP://LOCALHOST", null, true)]
    [InlineData(null, "same-origin", true)]
    [InlineData(null, "cross-site", false)]
    [InlineData(null, "same-site", false)]
    [InlineData(null, "none", false)]
    [InlineData(null, null, false)]
    [InlineData("https://evil.test", "same-origin", false)]
    public async Task UnsafeAdminCallsRequireTheGatewaysOwnOrigin(string? origin, string? fetchSite, bool allowed)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/apps/commerce/admin/products")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(allowed ? HttpStatusCode.Created : HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(allowed ? 1 : 0, fixture.Store.Requests.Count);
        Assert.Equal(allowed ? 1 : 0, fixture.Tokens.Requests.Count);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task OtherUnsafeMethodsAreOriginChecked(string method)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var foreign = new HttpRequestMessage(new HttpMethod(method), "/apps/commerce/admin/products/p1");
        foreign.Headers.Add("Origin", "https://evil.test");
        using var rejected = await client.SendAsync(foreign, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);

        using var own = new HttpRequestMessage(new HttpMethod(method), "/apps/commerce/admin/products/p1");
        own.Headers.Add("Origin", "http://localhost");
        using var accepted = await client.SendAsync(own, Ct);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Single(fixture.Store.Requests);
    }

    [Fact]
    public async Task StoreApiStillRequiresTheCsrfHeaderAndAdminApiDoesNot()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var store = await client.GetAsync("/apps/commerce/store/products", Ct);
        using var admin = await client.GetAsync("/apps/commerce/admin/products", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, store.StatusCode);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
    }

    [Theory]
    [InlineData("/apps/commerce/app/", "/apps/commerce/app/")]
    [InlineData("/apps/commerce/app", "/apps/commerce/app")]
    [InlineData("/apps/commerce/app/assets/x.js", "/apps/commerce/app/assets/x.js")]
    [InlineData("/apps/commerce/app/orders/ord_1?tab=items", "/apps/commerce/app/orders/ord_1")]
    public async Task AdminSpaIsServedFromTheSamePathWithoutABearerOrRateLimit(string requestPath, string upstreamPath)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, requestPath);
        request.Headers.Add("Cookie", "__Host-onebiz=session-secret");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        using var json = await ReadJsonAsync(response);
        Assert.Equal(upstreamPath, json.RootElement.GetProperty("path").GetString());
        Assert.Equal("", json.RootElement.GetProperty("authorization").GetString());
        Assert.False(json.RootElement.GetProperty("hasCookie").GetBoolean());
        Assert.Empty(fixture.Tokens.Requests);
    }

    [Fact]
    public async Task AdminSpaAcceptsOnlyReadMethods()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/apps/commerce/app/"), Ct);
        using var post = await client.PostAsync("/apps/commerce/app/", new StringContent("{}"), Ct);

        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    [Fact]
    public async Task MemberWithoutTheTenantAdminRoleIsForbiddenOnBothRoutes()
    {
        await using var fixture = await Fixture.StartAsync(accessToken: MemberToken);
        using var client = fixture.CreateClient();

        foreach (var path in new[] { "/apps/commerce/app/", "/apps/commerce/admin/users/me" })
        {
            using var response = await client.GetAsync(path, Ct);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            using var problem = await ReadJsonAsync(response);
            Assert.Equal("Tenant admin role required", problem.RootElement.GetProperty("title").GetString());
        }

        Assert.Empty(fixture.Store.Requests);
        Assert.Empty(fixture.Tokens.Requests);
    }

    [Fact]
    public async Task AdminRoleOfAnotherTenantsTokenDoesNotHelpWithoutMembership()
    {
        var token = EntitlementTestSession.CreateAccessToken(
            """{"organization":["bakery-b"],"realm_access":{"roles":["tenant-admin"]}}""");
        await using var fixture = await Fixture.StartAsync(accessToken: token);
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync("/apps/commerce/admin/users/me", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(fixture.Store.Requests);
    }

    [Fact]
    public async Task AnonymousApiCallGets401AndAnonymousPageNavigationIsRedirectedToLogin()
    {
        await using var fixture = await Fixture.StartAsync(session: false);
        using var client = fixture.CreateClient();

        using var api = await client.GetAsync("/apps/commerce/admin/users/me", Ct);
        using var page = await client.GetAsync("/apps/commerce/app/", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.Equal("identity.test", page.Headers.Location?.Host);
        Assert.Empty(fixture.Store.Requests);
    }

    [Fact]
    public async Task LogoutOfTheSpaEndsLocallyWithoutCallingTheStore()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Delete, "/apps/commerce/auth/session");
        request.Headers.Add("Origin", "http://localhost");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(fixture.Store.Requests);

        using var foreign = new HttpRequestMessage(HttpMethod.Delete, "/apps/commerce/auth/session");
        foreign.Headers.Add("Origin", "https://evil.test");
        using var rejected = await client.SendAsync(foreign, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/apps/commerce/auth/user/providers")]
    [InlineData("POST", "/apps/commerce/auth/user/emailpass")]
    [InlineData("GET", "/apps/commerce/auth/session")]
    [InlineData("GET", "/apps/commerce/auth/mfa/factors")]
    public async Task OtherMedusaAuthCallsAreNotOffered(string method, string path)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Origin", "http://localhost");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(fixture.Store.Requests);
    }

    [Fact]
    public async Task TenantWithoutAStoreGetsNotFound()
    {
        await using var fixture = await Fixture.StartAsync(withStore: false);
        using var client = fixture.CreateClient();

        using var admin = await client.GetAsync("/apps/commerce/admin/users/me", Ct);
        using var app = await client.GetAsync("/apps/commerce/app/", Ct);

        Assert.Equal(HttpStatusCode.NotFound, admin.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, app.StatusCode);
        Assert.Empty(fixture.Tokens.Requests);
    }

    [Fact]
    public async Task TenantWithoutASingleSignOnSecretGetsServiceUnavailable()
    {
        await using var fixture = await Fixture.StartAsync(fakeTokens: false);
        using var client = fixture.CreateClient();

        using var admin = await client.GetAsync("/apps/commerce/admin/users/me", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, admin.StatusCode);
        Assert.Equal("application/problem+json", admin.Content.Headers.ContentType?.MediaType);
        using var problem = await ReadJsonAsync(admin);
        Assert.Equal("Commerce admin single sign-on is not configured", problem.RootElement.GetProperty("title").GetString());
        Assert.Empty(fixture.Store.Requests);
    }

    [Fact]
    public async Task FailedSingleSignOnBecomesBadGatewayWithoutDetails()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Tokens.Failure = new CommerceSsoException("internal-store-detail");
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync("/apps/commerce/admin/users/me", Ct);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain("internal-store-detail", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Empty(fixture.Store.Requests);
    }

    [Fact]
    public async Task SessionWithoutEmailCannotBeSignedIn()
    {
        await using var fixture = await Fixture.StartAsync(withEmail: false);
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync("/apps/commerce/admin/users/me", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(fixture.Tokens.Requests);
    }

    [Theory]
    [InlineData("/apps/commerce/admin/../store/products")]
    [InlineData("/apps/commerce/admin/..%2Fstore")]
    [InlineData("/apps/commerce/admin/%2e%2e/auth")]
    [InlineData("/apps/commerce/admin/users/..\\..")]
    [InlineData("/apps/commerce/admin/%252e%252e/x")]
    [InlineData("/apps/commerce/app/../admin/users")]
    [InlineData("/apps/commerce/app/%2e%2e/%2e%2e/admin")]
    [InlineData("/apps/commerce/app/..%5cadmin")]
    public async Task DotSegmentPathsAreRejectedBeforeForwarding(string rawPath)
    {
        await using var fixture = await Fixture.StartAsync();

        // Bypass HttpClient URI normalization to simulate raw requests (such as curl --path-as-is).
        var context = await fixture.Host.Server.SendAsync(c =>
        {
            c.Request.Method = HttpMethods.Get;
            c.Request.Path = new PathString(rawPath);
            c.Request.Headers[CommerceAdminTenantBinding.HeaderName] = "bakery-a";
        }, Ct);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Empty(fixture.Store.Requests);
        Assert.Empty(fixture.Tokens.Requests);
    }

    [Fact]
    public async Task AdminPathPrefixesDoNotMatchLongerSegments()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        // Not /apps/commerce/app/...: falls to the module placeholder, never to the store.
        using var response = await client.GetAsync("/apps/commerce/application/x", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(fixture.Store.Requests);
    }

    [Theory]
    [InlineData("/apps/commerce/admin/users/me", true)]
    [InlineData("/apps/commerce/admin", true)]
    [InlineData("/apps/commerce/auth/session", true)]
    [InlineData("/apps/commerce/app/", false)]
    [InlineData("/apps/commerce/app/assets/x.js", false)]
    [InlineData("/apps/commerce/administrators", false)]
    [InlineData("/apps/commerce/store/products", true)]
    public void AdminCallsAreApiCallsAndTheSpaPagesAreNavigations(string path, bool apiCall)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;

        Assert.Equal(apiCall, BffPaths.IsApiCall(context.Request));
        Assert.Equal(apiCall && !path.StartsWith("/apps/commerce/a", StringComparison.Ordinal), BffPaths.RequiresCsrfHeader(context.Request));
    }

    [Fact]
    public void IdentityComesFromThePrincipalWithTheAccessTokenAsFallback()
    {
        var token = EntitlementTestSession.CreateAccessToken(
            """{"sub":"from-token","email":"token@example.test","email_verified":true,"given_name":"Tok"}""");
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", "from-principal"),
            new Claim("email", "alice@example.test"),
            new Claim("given_name", "  "),
        ], "test"));

        var identity = CommerceAdminProxy.ToIdentity(principal, token);

        Assert.Equal(new CommerceAdminIdentity("from-principal", "alice@example.test", true, null, null), identity);
        Assert.Null(CommerceAdminProxy.ToIdentity(new ClaimsPrincipal(), "not-a-jwt"));
    }

    [Fact]
    public async Task AdminPagesAreBoundToTheSelectedTenantAndNotCached()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/app/spa");
        request.Headers.Add("Accept-Encoding", "gzip, br");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.StartsWith("<!DOCTYPE html><HEAD lang=\"en\"><script>", body, StringComparison.Ordinal);
        Assert.Contains("T=\"bakery-a\"", body, StringComparison.Ordinal);
        Assert.Contains("\"X-OneBiz-Admin-Tenant\"", body, StringComparison.Ordinal);
        Assert.Contains("</script><title>Admin</title>", body, StringComparison.Ordinal);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.False(response.Headers.Contains("ETag"));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Equal(Encoding.UTF8.GetByteCount(body), response.Content.Headers.ContentLength);
        // The body is rewritten, so the store must not compress it.
        Assert.Equal("", Assert.Single(response.Headers.GetValues("X-Seen-Accept-Encoding")));
    }

    [Fact]
    public async Task TheShellPolicyDoesNotReachTheAdminPagesItsInlineScriptWouldBreak()
    {
        var shellRoot = Path.Combine(Path.GetTempPath(), "onebiz-shell-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(shellRoot);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(shellRoot, "index.html"), "<!doctype html>", Ct);
            await using var fixture = await Fixture.StartAsync(shellRoot: shellRoot);
            using var client = fixture.CreateClient();

            using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/app/spa");
            request.Headers.Accept.ParseAdd("text/html");
            using var response = await client.SendAsync(request, Ct);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("<script>", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.False(response.Headers.Contains("Content-Security-Policy"));
            Assert.False(response.Headers.Contains("X-Frame-Options"));
            Assert.False(response.Headers.Contains("Referrer-Policy"));
        }
        finally
        {
            Directory.Delete(shellRoot, recursive: true);
        }
    }

    [Fact]
    public async Task PageWithoutAHeadTagGetsTheScriptBeforeItsFirstScript()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        var withScript = await client.GetStringAsync("/apps/commerce/app/nohead", Ct);
        var plain = await client.GetStringAsync("/apps/commerce/app/headless", Ct);

        Assert.StartsWith("<html><body><script>(function(){", withScript, StringComparison.Ordinal);
        Assert.Contains("</script><script src=\"/a.js\"></script>", withScript, StringComparison.Ordinal);
        Assert.Equal("<html><body>plain</body></html>", plain);
    }

    [Fact]
    public async Task NonHtmlAssetsAreForwardedUntouched()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync("/apps/commerce/app/assets/y.js", Ct);

        Assert.Equal("<head>console.log(1)", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("\"asset\"", response.Headers.ETag?.Tag);
        Assert.Contains("immutable", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bakery-b")]
    [InlineData("Bakery-A")]
    public async Task AdminCallsFromADashboardOfAnotherTenantAreRefusedWithAConflict(string? header)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient(bound: false);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/admin/products");
        if (header is not null)
        {
            request.Headers.Add(CommerceAdminTenantBinding.HeaderName, header);
        }

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = await ReadJsonAsync(response);
        Assert.Equal("The selected tenant changed; reload the commerce admin", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal("bakery-a", problem.RootElement.GetProperty("tenant").GetString());
        Assert.Empty(fixture.Store.Requests);
        Assert.Empty(fixture.Tokens.Requests);
    }

    [Fact]
    public async Task AdminCallOfTheBoundTenantIsForwardedWithoutTheBindingHeader()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync("/apps/commerce/admin/products", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        Assert.False(json.RootElement.GetProperty("hasBindingHeader").GetBoolean());
    }

    [Fact]
    public async Task MissingBindingDoesNotChangeAnonymousOrMemberAnswers()
    {
        await using (var anonymous = await Fixture.StartAsync(session: false))
        {
            using var client = anonymous.CreateClient(bound: false);
            using var response = await client.GetAsync("/apps/commerce/admin/users/me", Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        await using var member = await Fixture.StartAsync(accessToken: MemberToken);
        using var memberClient = member.CreateClient(bound: false);
        using var forbidden = await memberClient.GetAsync("/apps/commerce/admin/users/me", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/apps/commerce/admin/api-keys")]
    [InlineData("DELETE", "/apps/commerce/admin/api-keys/apk_1")]
    [InlineData("POST", "/apps/commerce/admin/api-keys/apk_1/revoke")]
    [InlineData("POST", "/apps/commerce/admin/invites")]
    [InlineData("POST", "/apps/commerce/admin/invites/accept")]
    [InlineData("PUT", "/apps/commerce/admin/Invites/inv_1")]
    [InlineData("POST", "/apps/commerce/admin/api%2Dkeys")]
    [InlineData("POST", "/apps/commerce/admin/api-keys/")]
    public async Task WritesToApiKeysAndInvitesAreManagedByOneBiz(string method, string path)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Origin", "http://localhost");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = await ReadJsonAsync(response);
        Assert.Equal("Managed by OneBiz", problem.RootElement.GetProperty("title").GetString());
        Assert.Empty(fixture.Store.Requests);
        Assert.Empty(fixture.Tokens.Requests);
    }

    [Theory]
    [InlineData("/apps/commerce/admin/api-keys", "/admin/api-keys")]
    [InlineData("/apps/commerce/admin/invites/inv_1", "/admin/invites/inv_1")]
    [InlineData("/apps/commerce/admin/api-keys-archive", "/admin/api-keys-archive")]
    public async Task ReadsOfApiKeysAndInvitesAreForwarded(string path, string upstreamPath)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        Assert.Equal(upstreamPath, json.RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public async Task WritesToOtherAdminResourcesAreNotAffectedByTheCredentialRule()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/apps/commerce/admin/products");
        request.Headers.Add("Origin", "http://localhost");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task StoreFilesAreServedToAnyMemberWithoutABearerOrCredentials()
    {
        await using var fixture = await Fixture.StartAsync(accessToken: MemberToken);
        using var client = fixture.CreateClient(bound: false);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/static/1700-rye.png?v=2");
        request.Headers.Add("Cookie", "__Host-onebiz=session-secret");
        request.Headers.Add("Authorization", "Bearer browser-jwt");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        using var json = await ReadJsonAsync(response);
        Assert.Equal("/static/1700-rye.png", json.RootElement.GetProperty("path").GetString());
        Assert.Equal("?v=2", json.RootElement.GetProperty("query").GetString());
        Assert.Equal("", json.RootElement.GetProperty("authorization").GetString());
        Assert.False(json.RootElement.GetProperty("hasCookie").GetBoolean());
        Assert.Empty(fixture.Tokens.Requests);

        using var post = await client.PostAsync("/apps/commerce/static/x.png", new StringContent("{}"), Ct);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    [Theory]
    [InlineData("/apps/commerce/static/upload.html", "text/html", true)]
    [InlineData("/apps/commerce/static/upload.svg", "image/svg+xml", true)]
    [InlineData("/apps/commerce/static/upload.png", "image/png", false)]
    public async Task UploadedFilesAreSandboxedAndOnlyRasterImagesStayInline(string path, string contentType, bool download)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient(bound: false);

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("default-src 'none'; img-src 'self'; sandbox", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        var disposition = response.Content.Headers.ContentDisposition?.DispositionType;
        Assert.Equal(download ? "attachment" : null, disposition);
    }

    [Fact]
    public async Task NotModifiedUploadKeepsSandboxHeadersWithoutTurningIntoADownload()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient(bound: false);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/static/not-modified.png");
        request.Headers.TryAddWithoutValidation("If-None-Match", "\"img-1\"");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Null(response.Content.Headers.ContentType);
        Assert.Equal("default-src 'none'; img-src 'self'; sandbox", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Null(response.Content.Headers.ContentDisposition);
        Assert.False(response.Content.Headers.Contains("Content-Disposition"));
    }

    [Theory]
    [InlineData("POST", "/apps/commerce/admin/users/usr_1/reset-password")]
    [InlineData("POST", "/apps/commerce/admin/users/usr_1/auth-providers")]
    [InlineData("DELETE", "/apps/commerce/admin/users/usr_1/auth-providers/emailpass")]
    [InlineData("POST", "/apps/commerce/admin/Users/usr_1/Reset-Password")]
    [InlineData("POST", "/apps/commerce/admin/users/usr_1/reset%2Dpassword")]
    public async Task PasswordResetAndAuthProviderWritesAreManagedByOneBiz(string method, string path)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Origin", "http://localhost");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var problem = await ReadJsonAsync(response);
        Assert.Equal("Managed by OneBiz", problem.RootElement.GetProperty("title").GetString());
        Assert.Empty(fixture.Store.Requests);
    }

    [Theory]
    [InlineData("POST", "/apps/commerce/admin/users/me")]
    [InlineData("POST", "/apps/commerce/admin/users/usr_1")]
    [InlineData("GET", "/apps/commerce/admin/users/usr_1/auth-providers")]
    public async Task OtherUserCallsStayAllowed(string method, string path)
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Origin", "http://localhost");
        using var response = await client.SendAsync(request, Ct);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Single(fixture.Store.Requests);
    }

    [Fact]
    public async Task ConditionalHeadersAreNotForwardedForThePageSoItIsAlwaysStamped()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/app/spa");
        request.Headers.TryAddWithoutValidation("If-None-Match", "\"v1\"");
        request.Headers.TryAddWithoutValidation("If-Modified-Since", "Wed, 21 Oct 2026 07:28:00 GMT");
        request.Headers.TryAddWithoutValidation("If-Match", "\"v1\"");
        request.Headers.TryAddWithoutValidation("If-Unmodified-Since", "Wed, 21 Oct 2026 07:28:00 GMT");
        request.Headers.TryAddWithoutValidation("If-Range", "\"v1\"");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("", Assert.Single(response.Headers.GetValues("X-Seen-Conditional")));
        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("bakery-a", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RangeAndIfRangeHeadersAreNotForwardedForThePage()
    {
        await using var fixture = await Fixture.StartAsync();
        using var client = fixture.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/app/spa");
        request.Headers.TryAddWithoutValidation("Range", "bytes=0-10");
        request.Headers.TryAddWithoutValidation("If-Range", "\"v1\"");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("", Assert.Single(response.Headers.GetValues("X-Seen-Range")));
        Assert.Equal("", Assert.Single(response.Headers.GetValues("X-Seen-Conditional")));
        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("bakery-a", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/apps/commerce/static/../admin/users")]
    [InlineData("/apps/commerce/static/%2e%2e/admin")]
    [InlineData("/apps/commerce/static/..%5cadmin")]
    [InlineData("/apps/commerce/static/a/%252e%252e/b")]
    public async Task StoreFilePathsWithDotSegmentsAreRejected(string rawPath)
    {
        await using var fixture = await Fixture.StartAsync();

        var context = await fixture.Host.Server.SendAsync(c =>
        {
            c.Request.Method = HttpMethods.Get;
            c.Request.Path = new PathString(rawPath);
        }, Ct);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Empty(fixture.Store.Requests);
    }

    [Fact]
    public async Task AnonymousStoreFileRequestsAreNotServed()
    {
        await using var fixture = await Fixture.StartAsync(session: false);
        using var client = fixture.CreateClient(bound: false);

        using var response = await client.GetAsync("/apps/commerce/static/x.png", Ct);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(fixture.Store.Requests);
    }

    [Fact]
    public void ManagedPathsAreRecognisedPerSegmentAfterDecoding()
    {
        Assert.True(CommerceAdminProxy.IsOneBizManagedPath("/admin/api-keys"));
        Assert.True(CommerceAdminProxy.IsOneBizManagedPath("/admin/API-Keys/apk_1/revoke"));
        Assert.True(CommerceAdminProxy.IsOneBizManagedPath("/admin//invites"));
        Assert.True(CommerceAdminProxy.IsOneBizManagedPath("/admin/%69nvites"));
        Assert.False(CommerceAdminProxy.IsOneBizManagedPath("/admin/products/api-keys"));
        Assert.False(CommerceAdminProxy.IsOneBizManagedPath("/admin/invitesx"));
        Assert.False(CommerceAdminProxy.IsOneBizManagedPath("/admin"));
    }

    [Fact]
    public void TheBindingScriptCarriesTheTenantAsAnEscapedJsonString()
    {
        var script = CommerceAdminTenantBinding.Script("a\"</script><b");

        Assert.Contains("T=\"a\\u0022\\u003C/script\\u003E\\u003Cb\"", script, StringComparison.Ordinal);
        Assert.Equal(1, script.Split("</script>").Length - 1);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly WebApplication _store;

        private Fixture(WebApplication store, WebApplicationFactory<Program> host, FakeTokenSource tokens, StoreRecorder recorder)
        {
            _store = store;
            Host = host;
            Tokens = tokens;
            Store = recorder;
        }

        public WebApplicationFactory<Program> Host { get; }

        public FakeTokenSource Tokens { get; }

        public StoreRecorder Store { get; }

        /// <summary>A browser tab whose dashboard was opened for <c>bakery-a</c>, unless <paramref name="bound"/> is false.</summary>
        public HttpClient CreateClient(bool bound = true)
        {
            var client = Host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            if (bound)
            {
                client.DefaultRequestHeaders.Add(CommerceAdminTenantBinding.HeaderName, "bakery-a");
            }

            return client;
        }

        public static async Task<Fixture> StartAsync(
            string? accessToken = null, bool session = true, bool withStore = true, bool fakeTokens = true, bool withEmail = true,
            string? shellRoot = null)
        {
            var recorder = new StoreRecorder();
            var store = await StartFakeStoreAsync(recorder);
            var invoker = new HttpMessageInvoker(store.GetTestServer().CreateHandler());
            var tokens = new FakeTokenSource();
            var entitlements = new StubEntitlementSource();
            if (withStore)
            {
                entitlements.Stores["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a");
            }

            var testSession = new EntitlementTestSession("bakery-a", true, accessToken ?? AdminToken);
            if (withEmail)
            {
                ((ClaimsIdentity)testSession.User.Identity!).AddClaims(
                [
                    new Claim("email", "alice@example.test"),
                    new Claim("email_verified", "true", ClaimValueTypes.Boolean),
                    new Claim("given_name", "Alice"),
                    new Claim("family_name", "Baker"),
                ]);
            }

            var resolver = new StubDestinationResolver();
            resolver.Destinations["http://medusa-bakery-a"] = new Uri("http://store-a.test");
            var root = new WebApplicationFactory<Program>();
            var host = root.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
                builder.UseSetting("Oidc:Authority", "https://identity.test");
                builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
                if (shellRoot is not null)
                {
                    builder.UseSetting("Shell:Root", shellRoot);
                }

                builder.ConfigureTestServices(services =>
                {
                    services.DisableAllExternalWolverineTransports();
                    services.RemoveAll<IDistributedCache>();
                    services.AddDistributedMemoryCache();
                    if (session)
                    {
                        testSession.Register(services);
                    }
                    else
                    {
                        // The real cookie and OIDC handlers, without a discovery document to download.
                        services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
                            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                                new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://identity.test/authorize" }));
                    }

                    services.AddSingleton<IEntitlementSource>(entitlements);
                    services.AddSingleton<ICommerceDestinationResolver>(resolver);
                    services.AddSingleton<ICommerceForwarderClient>(new StubForwarderClient(invoker));
                    if (fakeTokens)
                    {
                        services.RemoveAll<ICommerceAdminTokenSource>();
                        services.AddSingleton<ICommerceAdminTokenSource>(tokens);
                    }
                });
            });
            return new Fixture(store, host, tokens, recorder);
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await _store.DisposeAsync();
        }
    }

    private sealed class StoreRecorder
    {
        public List<string> Requests { get; } = [];
    }

    private static readonly string[] ConditionalHeaders =
        ["If-None-Match", "If-Modified-Since", "If-Match", "If-Unmodified-Since", "If-Range"];

    private static async Task<WebApplication> StartFakeStoreAsync(StoreRecorder recorder)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.Map("{**path}", async (HttpContext http) =>
        {
            recorder.Requests.Add($"{http.Request.Method} {http.Request.Path}");
            http.Response.Headers["X-Seen-Accept-Encoding"] = http.Request.Headers.AcceptEncoding.ToString();
            http.Response.Headers["X-Seen-Conditional"] = string.Join(
                ",", ConditionalHeaders.Where(http.Request.Headers.ContainsKey));
            http.Response.Headers["X-Seen-Range"] = http.Request.Headers.Range.ToString();
            if (http.Request.Path.Value == "/static/not-modified.png")
            {
                http.Response.StatusCode = StatusCodes.Status304NotModified;
                http.Response.Headers.ETag = "\"img-1\"";
                return;
            }

            if (http.Request.Path.Value is { } upload && upload.StartsWith("/static/upload.", StringComparison.Ordinal))
            {
                var (type, content) = upload switch
                {
                    "/static/upload.html" => ("text/html", "<script>alert(1)</script>"),
                    "/static/upload.svg" => ("image/svg+xml", "<svg onload=\"alert(1)\"/>"),
                    _ => ("image/png", "png"),
                };
                http.Response.Headers.ContentSecurityPolicy = "script-src 'unsafe-inline'";
                http.Response.Headers.ContentDisposition = "inline";
                http.Response.ContentType = type;
                await http.Response.WriteAsync(content, http.RequestAborted);
                return;
            }

            if (http.Request.Path.Value is "/apps/commerce/app/spa" or "/apps/commerce/app/nohead" or "/apps/commerce/app/headless")
            {
                http.Response.Headers.Append("Set-Cookie", "connect.sid=medusa-cookie; Path=/; HttpOnly");
                http.Response.Headers.ETag = "\"v1\"";
                http.Response.Headers.CacheControl = "public, max-age=3600";
                http.Response.ContentType = "text/html; charset=utf-8";
                await http.Response.WriteAsync(http.Request.Path.Value switch
                {
                    "/apps/commerce/app/spa" => "<!DOCTYPE html><HEAD lang=\"en\"><title>Admin</title><script src=\"/a.js\"></script></HEAD><body></body>",
                    "/apps/commerce/app/nohead" => "<html><body><script src=\"/a.js\"></script></body></html>",
                    _ => "<html><body>plain</body></html>",
                }, http.RequestAborted);
                return;
            }

            if (http.Request.Path.Value == "/apps/commerce/app/assets/y.js")
            {
                http.Response.Headers.ETag = "\"asset\"";
                http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                http.Response.ContentType = "text/javascript";
                await http.Response.WriteAsync("<head>console.log(1)", http.RequestAborted);
                return;
            }

            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(http.RequestAborted);
            http.Response.Headers.Append("Set-Cookie", "connect.sid=medusa-cookie; Path=/; HttpOnly");
            http.Response.StatusCode = http.Request.Path.Value == "/admin/expired"
                ? StatusCodes.Status401Unauthorized
                : HttpMethods.IsPost(http.Request.Method) ? StatusCodes.Status201Created : StatusCodes.Status200OK;
            await http.Response.WriteAsJsonAsync(new
            {
                method = http.Request.Method,
                path = http.Request.Path.Value,
                query = http.Request.QueryString.Value,
                authorization = http.Request.Headers.Authorization.ToString(),
                hasCookie = http.Request.Headers.ContainsKey("Cookie"),
                hasCsrf = http.Request.Headers.ContainsKey("X-CSRF"),
                hasTenantHeader = http.Request.Headers.ContainsKey("X-Tenant-Id"),
                hasPublishableKey = http.Request.Headers.ContainsKey("x-publishable-api-key"),
                hasSsoSecret = http.Request.Headers.ContainsKey("x-onebiz-sso-secret"),
                hasBindingHeader = http.Request.Headers.ContainsKey("X-OneBiz-Admin-Tenant"),
                body,
            }, http.RequestAborted);
        });
        await app.StartAsync(Ct);
        return app;
    }

    private sealed record TokenRequest(string Tenant, Uri StoreEndpoint, CommerceAdminIdentity Identity);

    private sealed class FakeTokenSource : ICommerceAdminTokenSource
    {
        private readonly Dictionary<(string, string), string> _cache = [];

        public List<TokenRequest> Requests { get; } = [];

        public List<(string Tenant, string Subject)> Invalidated { get; } = [];

        public Exception? Failure { get; set; }

        public ValueTask<string> GetTokenAsync(
            string tenant, Uri storeEndpoint, CommerceAdminIdentity identity, CancellationToken cancellationToken)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            if (_cache.TryGetValue((tenant, identity.Subject), out var cached))
            {
                return ValueTask.FromResult(cached);
            }

            Requests.Add(new TokenRequest(tenant, storeEndpoint, identity));
            return ValueTask.FromResult(_cache[(tenant, identity.Subject)] = $"medusa-jwt-{Requests.Count}");
        }

        public void Invalidate(string tenant, string subject)
        {
            Invalidated.Add((tenant, subject));
            _cache.Remove((tenant, subject));
        }
    }

    private sealed class StubEntitlementSource : IEntitlementSource
    {
        public Dictionary<string, CommerceStore> Stores { get; } = new(StringComparer.Ordinal);

        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new TenantEntitlements(
                tenant,
                "free",
                new HashSet<string>(StringComparer.Ordinal) { "crm", "commerce" },
                Stores.GetValueOrDefault(tenant)));

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<EntitlementPlan[]>([]);
    }

    private sealed class StubDestinationResolver : ICommerceDestinationResolver
    {
        public Dictionary<string, Uri> Destinations { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ValueTask<Uri?> ResolveAsync(Uri storeUrl, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Destinations.GetValueOrDefault(storeUrl.AbsoluteUri.TrimEnd('/')));
    }

    private sealed class StubForwarderClient(HttpMessageInvoker invoker) : ICommerceForwarderClient
    {
        public HttpMessageInvoker Invoker { get; } = invoker;
    }
}
