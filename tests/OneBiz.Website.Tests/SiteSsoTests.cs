using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OneBiz.Contracts;
using OneBiz.Website.Sso;
using OrchardCore.Entities;
using OrchardCore.Environment.Shell;
using OrchardCore.Environment.Shell.Descriptor;
using OrchardCore.Settings;
using OrchardCore.Users;
using OrchardCore.Users.Models;
using OrchardCore.Users.Services;
using Testcontainers.PostgreSql;

namespace OneBiz.Website.Tests;

public class SiteSsoFixture : IAsyncLifetime
{
    private const string PostgresImage = "postgres:18.6";
    public const string ProvisioningIssuer = "https://keycloak.test/realms/onebiz";
    public const string ProvisioningAudience = "onebiz-website";
    public const string ProvisioningClientId = "onebiz-site-provisioner";
    public const string SitesOrigin = "https://localhost:7010";
    public const string SitesDomain = "dev.localhost";
    public const string SsoClientId = "onebiz-sites";
    public const string SsoClientSecret = "test-sites-client-secret";

    private static readonly SymmetricSecurityKey ProvisioningSigningKey =
        new(Encoding.UTF8.GetBytes("website-sso-provisioning-test-signing-key"));

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(PostgresImage)
        .WithDatabase("website")
        .Build();

    private readonly string _appDataPath = Path.Combine(
        Path.GetTempPath(), $"onebiz-website-sso-tests-{Guid.NewGuid():N}");

    private WebApplicationFactory<Program>? _root;
    private WebApplicationFactory<Program>? _factory;

    public WebApplicationFactory<Program> Factory =>
        _factory ?? throw new InvalidOperationException("Fixture not initialized.");

    internal StubOidcIdp Idp { get; } = new(SsoClientId, SsoClientSecret);

    protected virtual TimeSpan? SessionLifetime => null;

    protected virtual void ConfigureTenantServices(IServiceCollection tenantServices)
    {
    }

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();

        var root = new WebApplicationFactory<Program>();
        var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
            builder.UseSetting("ConnectionStrings:websitedb", _postgres.GetConnectionString());
            builder.UseSetting("OrchardCore:OrchardCore_AutoSetup:Tenants:0:AdminPassword", "OneBizHostAdminPass!1234567890ab");
            builder.UseSetting("OneBiz:Provisioning:Authority", ProvisioningIssuer);
            builder.UseSetting("OneBiz:SiteSso:Authority", StubOidcIdp.DefaultAuthority);
            builder.UseSetting("OneBiz:SiteSso:ClientId", SsoClientId);
            builder.UseSetting("OneBiz:SiteSso:ClientSecret", SsoClientSecret);
            if (SessionLifetime is { } sessionLifetime)
            {
                builder.UseSetting("OneBiz:SiteSso:SessionLifetime", sessionLifetime.ToString("c", CultureInfo.InvariantCulture));
            }
            builder.ConfigureServices(services =>
            {
                // The gateway reaches the website over loopback; TestServer has no peer address, so give every request one
                // (X-Forwarded-* headers are only honored from a known proxy).
                services.AddSingleton<IStartupFilter, LoopbackPeerStartupFilter>();
                services.PostConfigure<ShellOptions>(options => options.ShellsApplicationDataPath = _appDataPath);
                services.Configure<JwtBearerOptions>("OneBizProvisioning", options =>
                {
                    var config = new OpenIdConnectConfiguration { Issuer = ProvisioningIssuer };
                    config.SigningKeys.Add(ProvisioningSigningKey);
                    options.Configuration = config;
                });
                services.AddOrchardCore().ConfigureServices(tenantServices =>
                {
                    tenantServices.PostConfigure<OpenIdConnectOptions>(SiteSsoOptions.Scheme, options =>
                    {
                        options.BackchannelHttpHandler = Idp.CreateBackchannelHandler();
                    });
                    ConfigureTenantServices(tenantServices);
                });
            });
        });

        _root = root;
        _factory = factory;

        using var warmup = CreateSitesClient();
        var shellHost = _factory.Services.GetRequiredService<IShellHost>();
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var defaultSettings)
                && defaultSettings.IsRunning())
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        Assert.True(
            shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var ready) && ready.IsRunning(),
            "Default tenant did not reach Running state within 60 seconds.");
    }

    public async ValueTask DisposeAsync()
    {
        Idp.Dispose();

        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_root is not null)
        {
            await _root.DisposeAsync();
        }

        await _postgres.DisposeAsync();

        if (Directory.Exists(_appDataPath))
        {
            Directory.Delete(_appDataPath, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    public HttpClient CreateProvisioningClient()
    {
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(SitesOrigin),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateProvisioningToken());
        return client;
    }

    /// <summary>A client on the bare host (the Default tenant's <c>/host</c> prefix).</summary>
    public HttpClient CreateSitesClient(bool handleCookies = true) =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(SitesOrigin),
            AllowAutoRedirect = false,
            HandleCookies = handleCookies,
        });

    /// <summary>A client on one site's own origin, the way the gateway forwards a site request (its host, path unchanged).</summary>
    public HttpClient CreateSiteClient(string slug, bool handleCookies = true) =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri($"https://{slug}.{SitesDomain}:7010"),
            AllowAutoRedirect = false,
            HandleCookies = handleCookies,
        });

    public async Task<long> ReadSiteSettingsDocumentVersionAsync(string tablePrefix, CancellationToken ct)
    {
        var result = await _postgres.ExecScriptAsync(
            $"""SELECT "Version" FROM "{tablePrefix}_Document" WHERE "Type" LIKE '%SiteSettings%' ORDER BY "Id" LIMIT 1;""",
            ct);
        Assert.True(result.ExitCode == 0, $"Failed to read SiteSettings version: {result.Stderr}");
        var lines = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (long.TryParse(line, out var version))
            {
                return version;
            }
        }

        throw new InvalidOperationException($"Could not parse SiteSettings version from psql output: {result.Stdout}");
    }

    public async Task ProvisionSiteAsync(string slug, string name, CancellationToken ct)
    {
        using var authed = CreateProvisioningClient();
        using var response = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", new
        {
            name,
            enabled = true,
            commerce = (object?)null,
        }, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"Expected 200 OK provisioning '{slug}', got {(int)response.StatusCode}: {body}");
    }

    private static string CreateProvisioningToken()
    {
        var claims = new Dictionary<string, object>
        {
            ["azp"] = ProvisioningClientId,
            ["sub"] = "service-account-onebiz-site-provisioner",
        };

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = ProvisioningIssuer,
            Audience = ProvisioningAudience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(ProvisioningSigningKey, SecurityAlgorithms.HmacSha256),
        });
    }
}

internal sealed class LoopbackPeerStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
        app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress ??= System.Net.IPAddress.Loopback;
                return nextMiddleware(context);
            });
            next(app);
        };
}

public sealed class SiteSsoTests(SiteSsoFixture fixture) : IClassFixture<SiteSsoFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AdminSsoRedirectsWithPkceOrgScopeRenamedCookiesAllowsAdminAndDeniesUnauthorized()
    {
        const string slug = "sso-bakery";
        const string shellName = "sso_bakery";
        await fixture.ProvisionSiteAsync(slug, "SSO Bakery", Ct);

        // 1. Anonymous GET /{slug}/admin -> Login -> OIDC authorize redirect with PKCE, organization:*, renamed cookies.
        using var aliceClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (aliceAuthUri, setCookies) = await StartAdminChallengeAsync(aliceClient);

        Assert.Equal($"{StubOidcIdp.DefaultAuthority}/protocol/openid-connect/auth", aliceAuthUri.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(aliceAuthUri.Query);
        Assert.Equal(SiteSsoFixture.SsoClientId, query["client_id"].ToString());
        Assert.Equal($"https://{slug}.{SiteSsoFixture.SitesDomain}:7010/signin-oidc", query["redirect_uri"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.False(string.IsNullOrWhiteSpace(query["code_challenge"].ToString()));
        Assert.Equal("code", query["response_type"].ToString());

        var scopes = query["scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("openid", scopes);
        Assert.Contains("profile", scopes);
        Assert.Contains("email", scopes);
        Assert.Contains("organization:*", scopes);

        var cookieNames = setCookies.Select(ExtractCookieName).ToArray();
        Assert.Contains(cookieNames, name => name.StartsWith(SiteSsoOptions.CorrelationCookieName, StringComparison.Ordinal));
        Assert.Contains(cookieNames, name => name.StartsWith(SiteSsoOptions.NonceCookieName, StringComparison.Ordinal));
        Assert.DoesNotContain(cookieNames, name => name.StartsWith(".AspNetCore.", StringComparison.OrdinalIgnoreCase));

        foreach (var header in setCookies.Where(h =>
            ExtractCookieName(h).StartsWith(SiteSsoOptions.CorrelationCookieName, StringComparison.Ordinal)
            || ExtractCookieName(h).StartsWith(SiteSsoOptions.NonceCookieName, StringComparison.Ordinal)))
        {
            Assert.Contains("secure", header, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", header, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=none", header, StringComparison.OrdinalIgnoreCase);
            // Host-only cookies of the site's own origin: no Domain attribute, and the path is the callback path at the
            // site root (the OpenID Connect handler scopes them to it), with no tenant prefix.
            Assert.Equal("/signin-oidc", CookiePath(header));
            Assert.DoesNotContain("domain=", header, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Full login for allowed user: member of sso-bakery + tenant-admin + verified email.
        var alice = new StubOidcUser(
            Subject: "11111111-1111-4111-8111-111111111111",
            PreferredUsername: "alice",
            Email: "alice@onebiz.test",
            EmailVerified: true,
            Organizations: [slug, "bakery-other"],
            AdminOf: [slug]);

        var (aliceCode, aliceState) = fixture.Idp.IssueAuthorizationCode(aliceAuthUri, alice);
        using var signinResponse = await PostOidcCallbackAsync(aliceClient, aliceCode, aliceState);
        Assert.Equal(HttpStatusCode.Found, signinResponse.StatusCode);
        Assert.NotNull(signinResponse.Headers.Location);

        // Follow ExternalLoginCallback -> admin.
        using var callbackResponse = await aliceClient.GetAsync(signinResponse.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.Found, callbackResponse.StatusCode);
        Assert.NotNull(callbackResponse.Headers.Location);
        Assert.Equal("/admin", callbackResponse.Headers.Location.ToString());

        using var adminResponse = await aliceClient.GetAsync(callbackResponse.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.OK, adminResponse.StatusCode);

        // The admin session cookie belongs to the site's own origin: host-only, path "/".
        var sessionCookies = new[] { signinResponse, callbackResponse }
            .SelectMany(r => r.Headers.TryGetValues("Set-Cookie", out var values) ? values : [])
            .Where(h => ExtractCookieName(h).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(sessionCookies);
        Assert.All(sessionCookies, header =>
        {
            Assert.Equal("/", CookiePath(header));
            Assert.DoesNotContain("domain=", header, StringComparison.OrdinalIgnoreCase);
        });

        // Verify JIT Orchard user created with Administrator role, email, and external login link.
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync(shellName);
        await scope.UsingAsync(async tenantScope =>
        {
            var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<IUser>>();
            var foundByLogin = await userManager.FindByLoginAsync(SiteSsoOptions.Scheme, alice.Subject);
            Assert.NotNull(foundByLogin);
            var orchardUser = Assert.IsType<User>(foundByLogin);
            Assert.Equal("alice", orchardUser.UserName);
            Assert.Equal("alice@onebiz.test", orchardUser.Email);
            Assert.True(await userManager.IsInRoleAsync(foundByLogin, "Administrator"));
        });

        // Repeat login with a fresh browser session reuses the linked Orchard user and still lands on /admin 200.
        using var aliceSecondClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (aliceSecondAuthUri, _) = await StartAdminChallengeAsync(aliceSecondClient);
        var (aliceSecondCode, aliceSecondState) = fixture.Idp.IssueAuthorizationCode(aliceSecondAuthUri, alice);
        using var secondSignin = await PostOidcCallbackAsync(aliceSecondClient, aliceSecondCode, aliceSecondState);
        Assert.Equal(HttpStatusCode.Found, secondSignin.StatusCode);
        using var secondCallback = await aliceSecondClient.GetAsync(secondSignin.Headers.Location!, Ct);
        Assert.Equal(HttpStatusCode.Found, secondCallback.StatusCode);
        using var secondAdmin = await aliceSecondClient.GetAsync(secondCallback.Headers.Location!, Ct);
        Assert.Equal(HttpStatusCode.OK, secondAdmin.StatusCode);

        // 3. Denied user (member without tenant-admin): 403 HTML and no Orchard user created.
        var bob = new StubOidcUser(
            Subject: "22222222-2222-4222-8222-222222222222",
            PreferredUsername: "bob",
            Email: "bob@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: []);

        using var bobClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (bobAuthUri, _) = await StartAdminChallengeAsync(bobClient);
        var (bobCode, bobState) = fixture.Idp.IssueAuthorizationCode(bobAuthUri, bob);
        using var bobSignin = await PostOidcCallbackAsync(bobClient, bobCode, bobState);
        Assert.Equal(HttpStatusCode.Forbidden, bobSignin.StatusCode);
        var bobHtml = await bobSignin.Content.ReadAsStringAsync(Ct);
        Assert.Contains("You do not have access to the admin of this site.", bobHtml, StringComparison.Ordinal);

        // 4. Denied user (tenant-admin of a different organization only): 403 and no Orchard user created.
        var otherOrgAdmin = new StubOidcUser(
            Subject: "33333333-3333-4333-8333-333333333333",
            PreferredUsername: "carol",
            Email: "carol@onebiz.test",
            EmailVerified: true,
            Organizations: ["other-bakery"],
            AdminOf: ["other-bakery"]);

        using var carolClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (carolAuthUri, _) = await StartAdminChallengeAsync(carolClient);
        var (carolCode, carolState) = fixture.Idp.IssueAuthorizationCode(carolAuthUri, otherOrgAdmin);
        using var carolSignin = await PostOidcCallbackAsync(carolClient, carolCode, carolState);
        Assert.Equal(HttpStatusCode.Forbidden, carolSignin.StatusCode);

        // 5. Denied user (member of this organization, tenant-admin of another one): the role does not travel.
        var adminElsewhere = new StubOidcUser(
            Subject: "44444444-4444-4444-8444-444444444444",
            PreferredUsername: "dave",
            Email: "dave@onebiz.test",
            EmailVerified: true,
            Organizations: [slug, "other-bakery"],
            AdminOf: ["other-bakery"]);

        using var daveClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (daveAuthUri, _) = await StartAdminChallengeAsync(daveClient);
        var (daveCode, daveState) = fixture.Idp.IssueAuthorizationCode(daveAuthUri, adminElsewhere);
        using var daveSignin = await PostOidcCallbackAsync(daveClient, daveCode, daveState);
        Assert.Equal(HttpStatusCode.Forbidden, daveSignin.StatusCode);

        // 6. Denied user (member of this organization, tenant-admin only in the top-level realm_access): ignored.
        var realmRoleOnly = new StubOidcUser(
            Subject: "55555555-5555-4555-8555-555555555555",
            PreferredUsername: "erin",
            Email: "erin@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [],
            TopLevelRealmRoles: ["tenant-admin"]);

        using var erinClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (erinAuthUri, _) = await StartAdminChallengeAsync(erinClient);
        var (erinCode, erinState) = fixture.Idp.IssueAuthorizationCode(erinAuthUri, realmRoleOnly);
        using var erinSignin = await PostOidcCallbackAsync(erinClient, erinCode, erinState);
        Assert.Equal(HttpStatusCode.Forbidden, erinSignin.StatusCode);

        var verifyScope = await shellHost.GetScopeAsync(shellName);
        await verifyScope.UsingAsync(async tenantScope =>
        {
            var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<IUser>>();
            Assert.Null(await userManager.FindByNameAsync("dave"));
            Assert.Null(await userManager.FindByNameAsync("erin"));
            Assert.Null(await userManager.FindByLoginAsync(SiteSsoOptions.Scheme, bob.Subject));
            Assert.Null(await userManager.FindByNameAsync("bob"));
            Assert.Null(await userManager.FindByEmailAsync("bob@onebiz.test"));
            Assert.Null(await userManager.FindByLoginAsync(SiteSsoOptions.Scheme, otherOrgAdmin.Subject));
            Assert.Null(await userManager.FindByNameAsync("carol"));
            Assert.Null(await userManager.FindByEmailAsync("carol@onebiz.test"));
        });
    }

    [Fact]
    public async Task LocalLoginIsDisabledOnSiteAndSiteAdminPostDoesNotSignIn()
    {
        const string slug = "local-disabled-bakery";
        const string shellName = "local_disabled_bakery";
        const string knownPassword = "BreakGlass!Password123456";
        await fixture.ProvisionSiteAsync(slug, "Local Disabled Bakery", Ct);

        // Bypass the single-provider redirect with externalLoginError=1 to inspect the rendered login page.
        using var client = fixture.CreateSiteClient(slug, handleCookies: true);
        using var loginPage = await client.GetAsync("/Login?externalLoginError=1", Ct);
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
        var loginHtml = await loginPage.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("type=\"password\"", loginHtml, StringComparison.OrdinalIgnoreCase);

        // Give site-admin a known password and mint a valid antiforgery pair for POST /{slug}/Login.
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        string? antiforgeryToken = null;
        string? antiforgeryCookieHeader = null;
        var scope = await shellHost.GetScopeAsync(shellName);
        await scope.UsingAsync(async tenantScope =>
        {
            var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<IUser>>();
            var siteAdmin = await userManager.FindByNameAsync("site-admin");
            Assert.NotNull(siteAdmin);
            var resetToken = await userManager.GeneratePasswordResetTokenAsync(siteAdmin);
            var resetResult = await userManager.ResetPasswordAsync(siteAdmin, resetToken, knownPassword);
            Assert.True(resetResult.Succeeded, string.Join("; ", resetResult.Errors.Select(e => e.Description)));

            var antiforgery = tenantScope.ServiceProvider.GetRequiredService<IAntiforgery>();
            var httpContext = new DefaultHttpContext
            {
                RequestServices = tenantScope.ServiceProvider,
            };
            httpContext.Request.Scheme = "https";
            httpContext.Request.Host = new HostString($"{slug}.{SiteSsoFixture.SitesDomain}", 7010);
            var tokens = antiforgery.GetAndStoreTokens(httpContext);
            antiforgeryToken = tokens.RequestToken;
            antiforgeryCookieHeader = httpContext.Response.Headers.SetCookie.FirstOrDefault();
        });

        Assert.False(string.IsNullOrWhiteSpace(antiforgeryToken));
        Assert.False(string.IsNullOrWhiteSpace(antiforgeryCookieHeader));

        using var postClient = fixture.CreateSiteClient(slug, handleCookies: true);
        using var postRequest = new HttpRequestMessage(HttpMethod.Post, "/Login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["LoginForm.UserName"] = "site-admin",
                ["LoginForm.Password"] = knownPassword,
                ["__RequestVerificationToken"] = antiforgeryToken!,
            }),
        };
        postRequest.Headers.Add("Cookie", antiforgeryCookieHeader!.Split(';', 2)[0]);

        using var postResponse = await postClient.SendAsync(postRequest, Ct);
        var postSetCookies = postResponse.Headers.TryGetValues("Set-Cookie", out var rawCookies)
            ? rawCookies.ToArray()
            : [];
        Assert.DoesNotContain(postSetCookies, c => ExtractCookieName(c).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase));

        using var adminAttempt = await postClient.GetAsync("/admin", Ct);
        Assert.Equal(HttpStatusCode.Found, adminAttempt.StatusCode);
    }

    [Fact]
    public async Task RedirectUriIsBuiltFromTheForwardedSiteHostAndCallbackPathsSitAtTheSiteRoot()
    {
        const string slug = "sso-forwarded";
        await fixture.ProvisionSiteAsync(slug, "SSO Forwarded", Ct);

        // The way the gateway calls the website: its own address as Host, the public site host in X-Forwarded-Host.
        using var client = fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://website.internal"),
            AllowAutoRedirect = false,
            HandleCookies = true,
        });
        client.DefaultRequestHeaders.Add("X-Forwarded-Host", $"{slug}.dev.localhost:7010");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");

        var (authorizeUri, setCookies) = await StartAdminChallengeAsync(client);

        var query = QueryHelpers.ParseQuery(authorizeUri.Query);
        Assert.Equal($"https://{slug}.dev.localhost:7010/signin-oidc", query["redirect_uri"].ToString());
        Assert.All(
            setCookies.Where(h => ExtractCookieName(h).StartsWith("onebiz-site-", StringComparison.Ordinal)),
            header => Assert.Equal("/signin-oidc", CookiePath(header)));

        // The callback and sign-out callback paths are routed at the root of the site's host; a prefixed path is no site.
        using var prefixed = await client.PostAsync(
            $"/{slug}/signin-oidc", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = "x", ["state"] = "y" }), Ct);
        Assert.Equal(HttpStatusCode.NotFound, prefixed.StatusCode);
    }

    [Fact]
    public async Task ShellStillOnAUrlPrefixIsNotServedUntilItIsMovedAndThenSignsInOnItsHost()
    {
        const string slug = "sso-prefix-fallback";
        const string shellName = "sso_prefix_fallback";
        await fixture.ProvisionSiteAsync(slug, "SSO Prefix Fallback", Ct);

        // A shell created before sites had their own host: slug as URL prefix, nothing stored.
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        Assert.True(shellHost.TryGetSettings(shellName, out var settings));
        Assert.Equal(slug, settings[SiteHosts.SlugSettingKey]);
        settings.RequestUrlHost = string.Empty;
        settings.RequestUrlPrefix = slug;
        settings[SiteHosts.SlugSettingKey] = null;
        await shellHost.UpdateShellSettingsAsync(settings);

        // A shell reachable only by its prefix is not served on any host until its migration PUT (two such shells would share an origin).
        using var client = fixture.CreateSitesClient(handleCookies: true);
        using var legacyAdmin = await client.GetAsync($"/{slug}/admin", Ct);
        Assert.Equal(HttpStatusCode.NotFound, legacyAdmin.StatusCode);

        var member = new StubOidcUser(
            Subject: "77777777-7777-4777-8777-777777777777",
            PreferredUsername: "pam",
            Email: "pam@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [slug]);

        // The next PUT moves the shell to its host; from then on the stored slug applies and the prefix is gone.
        await fixture.ProvisionSiteAsync(slug, "SSO Prefix Fallback", Ct);
        Assert.True(shellHost.TryGetSettings(shellName, out var moved));
        Assert.Equal(slug, moved[SiteHosts.SlugSettingKey]);
        using var movedClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (movedUri, _) = await StartAdminChallengeAsync(movedClient);
        Assert.Equal(
            $"https://{slug}.{SiteSsoFixture.SitesDomain}:7010/signin-oidc",
            QueryHelpers.ParseQuery(movedUri.Query)["redirect_uri"].ToString());
        var (movedCode, movedState) = fixture.Idp.IssueAuthorizationCode(movedUri, member);
        using var movedSignin = await PostOidcCallbackAsync(movedClient, movedCode, movedState);
        using var movedCallback = await movedClient.GetAsync(movedSignin.Headers.Location!, Ct);
        Assert.Equal("/admin", movedCallback.Headers.Location!.ToString());
        using var movedAdmin = await movedClient.GetAsync(movedCallback.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.OK, movedAdmin.StatusCode);

        // The access rule keeps using the slug: a member of another organization is still denied on the moved site.
        using var outsiderClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (outsiderUri, _) = await StartAdminChallengeAsync(outsiderClient);
        var outsider = member with { Subject = "88888888-8888-4888-8888-888888888888", PreferredUsername = "otto", Email = "otto@onebiz.test", Organizations = ["bakery-other"], AdminOf = ["bakery-other"] };
        var (outsiderCode, outsiderState) = fixture.Idp.IssueAuthorizationCode(outsiderUri, outsider);
        using var denied = await PostOidcCallbackAsync(outsiderClient, outsiderCode, outsiderState);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task DefaultTenantHasNoOneBizSchemeAndSsoFeatureIsNotEnabled()
    {
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var defaultScope = await shellHost.GetScopeAsync(ShellSettings.DefaultShellName);
        await defaultScope.UsingAsync(async scope =>
        {
            var descriptorManager = scope.ServiceProvider.GetRequiredService<IShellDescriptorManager>();
            var descriptor = await descriptorManager.GetShellDescriptorAsync();
            Assert.DoesNotContain(descriptor.Features, f => string.Equals(f.Id, "OneBiz.Website.Sso", StringComparison.Ordinal));

            var schemeProvider = scope.ServiceProvider.GetRequiredService<IAuthenticationSchemeProvider>();
            var scheme = await schemeProvider.GetSchemeAsync(SiteSsoOptions.Scheme);
            Assert.Null(scheme);
        });

        using var client = fixture.CreateSitesClient(handleCookies: false);
        using var adminResponse = await client.GetAsync("/host/admin", Ct);
        Assert.Equal(HttpStatusCode.Found, adminResponse.StatusCode);
        Assert.NotNull(adminResponse.Headers.Location);
        Assert.Contains("/host/Login", adminResponse.Headers.Location.ToString(), StringComparison.OrdinalIgnoreCase);

        using var loginResponse = await client.GetAsync(adminResponse.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var loginHtml = await loginResponse.Content.ReadAsStringAsync(Ct);
        Assert.Contains("type=\"password\"", loginHtml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProvisioningAppliesSsoToSiteWithoutFeatureAndSecondPutChangesNothing()
    {
        const string slug = "legacy-recipe-bakery";
        const string shellName = "legacy_recipe_bakery";
        await fixture.ProvisionSiteAsync(slug, "Legacy Recipe Bakery", Ct);

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();

        // Simulate a site created by the pre-SSO recipe: disable the SSO features and reset site login settings.
        var disableScope = await shellHost.GetScopeAsync(shellName);
        await disableScope.UsingAsync(async scope =>
        {
            var featuresManager = scope.ServiceProvider.GetRequiredService<IShellFeaturesManager>();
            var enabled = await featuresManager.GetEnabledFeaturesAsync();
            var toDisable = enabled
                .Where(f => f.Id is "OneBiz.Website.Sso" or "OrchardCore.Users.ExternalAuthentication")
                .ToArray();
            await featuresManager.DisableFeaturesAsync(toDisable, force: true);
        });

        var resetSettingsScope = await shellHost.GetScopeAsync(shellName);
        await resetSettingsScope.UsingAsync(async scope =>
        {
            var siteService = scope.ServiceProvider.GetRequiredService<ISiteService>();
            var site = await siteService.LoadSiteSettingsAsync();
            site.Put(new LoginSettings { DisableLocalLogin = false });
            site.Put(new ExternalLoginSettings { UseExternalProviderIfOnlyOneDefined = false });
            site.Put(new ExternalRegistrationSettings
            {
                DisableNewRegistrations = true,
                NoPassword = false,
                NoUsername = false,
                NoEmail = false,
            });
            await siteService.UpdateSiteSettingsAsync(site);
            scope.ServiceProvider.GetRequiredService<IShellReleaseManager>().RequestRelease();
        });

        // Confirm the feature is off before reconciliation.
        var beforeScope = await shellHost.GetScopeAsync(shellName);
        await beforeScope.UsingAsync(async scope =>
        {
            var descriptorManager = scope.ServiceProvider.GetRequiredService<IShellDescriptorManager>();
            var descriptor = await descriptorManager.GetShellDescriptorAsync();
            Assert.DoesNotContain(descriptor.Features, f => f.Id == "OneBiz.Website.Sso");
        });

        // First PUT brings the running legacy site to full SSO state.
        await fixture.ProvisionSiteAsync(slug, "Legacy Recipe Bakery", Ct);

        int serialAfterFirstPut = 0;
        var afterFirstScope = await shellHost.GetScopeAsync(shellName);
        await afterFirstScope.UsingAsync(async scope =>
        {
            var descriptorManager = scope.ServiceProvider.GetRequiredService<IShellDescriptorManager>();
            var descriptor = await descriptorManager.GetShellDescriptorAsync();
            serialAfterFirstPut = descriptor.SerialNumber;
            Assert.Contains(descriptor.Features, f => f.Id == "OneBiz.Website.Sso");
            Assert.Contains(descriptor.Features, f => f.Id == "OrchardCore.Users.ExternalAuthentication");

            var siteService = scope.ServiceProvider.GetRequiredService<ISiteService>();
            var site = await siteService.GetSiteSettingsAsync();
            Assert.True(site.TryGet<LoginSettings>(out var loginSettings) && loginSettings!.DisableLocalLogin);
            Assert.True(site.TryGet<ExternalLoginSettings>(out var externalLogin) && externalLogin!.UseExternalProviderIfOnlyOneDefined);
            Assert.True(site.TryGet<ExternalRegistrationSettings>(out var externalReg));
            Assert.False(externalReg!.DisableNewRegistrations);
            Assert.True(externalReg.NoPassword);
            Assert.True(externalReg.NoUsername);
            Assert.True(externalReg.NoEmail);
        });

        // Verify the migrated site immediately redirects /admin to the IdP.
        using var verifyClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (migratedAuthUri, _) = await StartAdminChallengeAsync(verifyClient);
        Assert.Equal($"{StubOidcIdp.DefaultAuthority}/protocol/openid-connect/auth", migratedAuthUri.GetLeftPart(UriPartial.Path));

        Assert.True(shellHost.TryGetSettings(shellName, out var shellSettings));
        var tablePrefix = shellSettings["TablePrefix"]!;
        var versionAfterFirstPut = await fixture.ReadSiteSettingsDocumentVersionAsync(tablePrefix, Ct);

        // Second identical PUT must change neither shell descriptor nor SiteSettings document.
        await fixture.ProvisionSiteAsync(slug, "Legacy Recipe Bakery", Ct);

        var afterSecondScope = await shellHost.GetScopeAsync(shellName);
        await afterSecondScope.UsingAsync(async scope =>
        {
            var descriptorManager = scope.ServiceProvider.GetRequiredService<IShellDescriptorManager>();
            var descriptor = await descriptorManager.GetShellDescriptorAsync();
            Assert.Equal(serialAfterFirstPut, descriptor.SerialNumber);
        });

        var versionAfterSecondPut = await fixture.ReadSiteSettingsDocumentVersionAsync(tablePrefix, Ct);
        Assert.Equal(versionAfterFirstPut, versionAfterSecondPut);
    }

    [Fact]
    public async Task LocalPasswordLoginRemainsBlockedEvenWhenDisableLocalLoginSettingIsTurnedOff()
    {
        const string slug = "local-override-bakery";
        const string shellName = "local_override_bakery";
        const string localUserName = "backdoor-admin";
        const string localPassword = "Backdoor!Password123456";
        await fixture.ProvisionSiteAsync(slug, "Local Override Bakery", Ct);

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        string? antiforgeryToken = null;
        string? antiforgeryCookieHeader = null;
        var scope = await shellHost.GetScopeAsync(shellName);
        await scope.UsingAsync(async tenantScope =>
        {
            var siteService = tenantScope.ServiceProvider.GetRequiredService<ISiteService>();
            var site = await siteService.LoadSiteSettingsAsync();
            site.Put(new LoginSettings { DisableLocalLogin = false });
            await siteService.UpdateSiteSettingsAsync(site);

            var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<IUser>>();
            var localUser = new User
            {
                UserName = localUserName,
                Email = "backdoor@onebiz.test",
                EmailConfirmed = true,
                IsEnabled = true,
                RoleNames = ["Administrator"],
            };
            var createResult = await userManager.CreateAsync(localUser, localPassword);
            Assert.True(createResult.Succeeded, string.Join("; ", createResult.Errors.Select(e => e.Description)));
            Assert.True(await userManager.CheckPasswordAsync(localUser, localPassword));

            // Programmatic password auth via IUserService must also be rejected.
            var userService = tenantScope.ServiceProvider.GetRequiredService<IUserService>();
            var errors = new List<string>();
            var authenticated = await userService.AuthenticateAsync(
                localUserName,
                localPassword,
                (_, message) => errors.Add(message));
            Assert.Null(authenticated);
            Assert.NotEmpty(errors);

            var antiforgery = tenantScope.ServiceProvider.GetRequiredService<IAntiforgery>();
            var httpContext = new DefaultHttpContext
            {
                RequestServices = tenantScope.ServiceProvider,
            };
            httpContext.Request.Scheme = "https";
            httpContext.Request.Host = new HostString($"{slug}.{SiteSsoFixture.SitesDomain}", 7010);
            var tokens = antiforgery.GetAndStoreTokens(httpContext);
            antiforgeryToken = tokens.RequestToken;
            antiforgeryCookieHeader = httpContext.Response.Headers.SetCookie.FirstOrDefault();
        });

        Assert.False(string.IsNullOrWhiteSpace(antiforgeryToken));
        Assert.False(string.IsNullOrWhiteSpace(antiforgeryCookieHeader));

        // Confirm DisableLocalLogin = false took effect in Orchard's rendered login form.
        using var inspectClient = fixture.CreateSiteClient(slug, handleCookies: true);
        using var loginPage = await inspectClient.GetAsync("/Login?externalLoginError=1", Ct);
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
        var loginHtml = await loginPage.Content.ReadAsStringAsync(Ct);
        Assert.Contains("type=\"password\"", loginHtml, StringComparison.OrdinalIgnoreCase);

        // Posting valid local credentials must still fail to sign in and issue no auth cookie.
        using var postClient = fixture.CreateSiteClient(slug, handleCookies: true);
        using var postRequest = new HttpRequestMessage(HttpMethod.Post, "/Login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["LoginForm.UserName"] = localUserName,
                ["LoginForm.Password"] = localPassword,
                ["__RequestVerificationToken"] = antiforgeryToken!,
            }),
        };
        postRequest.Headers.Add("Cookie", antiforgeryCookieHeader!.Split(';', 2)[0]);

        using var postResponse = await postClient.SendAsync(postRequest, Ct);
        var postSetCookies = postResponse.Headers.TryGetValues("Set-Cookie", out var rawCookies)
            ? rawCookies.ToArray()
            : [];
        Assert.DoesNotContain(postSetCookies, c => ExtractCookieName(c).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase));

        using var adminAttempt = await postClient.GetAsync("/admin", Ct);
        Assert.Equal(HttpStatusCode.Found, adminAttempt.StatusCode);

        // External OIDC sign-in (first login and repeat login) must still work on the same site.
        var alice = new StubOidcUser(
            Subject: "44444444-4444-4444-8444-444444444444",
            PreferredUsername: "alice-override",
            Email: "alice-override@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [slug]);

        using var firstSsoClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var firstCallbackCookies = await CompleteOidcAdminSignInAsync(firstSsoClient, fixture.Idp, slug, alice);
        Assert.Contains(firstCallbackCookies, c => ExtractCookieName(c).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase));

        using var repeatSsoClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var repeatCallbackCookies = await CompleteOidcAdminSignInAsync(repeatSsoClient, fixture.Idp, slug, alice);
        Assert.Contains(repeatCallbackCookies, c => ExtractCookieName(c).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AdminSessionCookieIsNonPersistentWithDefaultLifetimeAndNonSliding()
    {
        const string slug = "session-defaults-bakery";
        const string shellName = "session_defaults_bakery";
        await fixture.ProvisionSiteAsync(slug, "Session Defaults Bakery", Ct);

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();

        // Site tenant application cookie has 30-minute non-sliding expiration.
        var siteScope = await shellHost.GetScopeAsync(shellName);
        await siteScope.UsingAsync(scope =>
        {
            var cookieOptions = scope.ServiceProvider
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);
            Assert.Equal(SiteSsoOptions.DefaultSessionLifetime, cookieOptions.ExpireTimeSpan);
            Assert.False(cookieOptions.SlidingExpiration);
            Assert.Null(cookieOptions.Cookie.MaxAge);
            return Task.CompletedTask;
        });

        // Default tenant application cookie keeps Orchard's defaults (14-day sliding).
        var defaultScope = await shellHost.GetScopeAsync(ShellSettings.DefaultShellName);
        await defaultScope.UsingAsync(scope =>
        {
            var cookieOptions = scope.ServiceProvider
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);
            Assert.Equal(TimeSpan.FromDays(14), cookieOptions.ExpireTimeSpan);
            Assert.True(cookieOptions.SlidingExpiration);
            return Task.CompletedTask;
        });

        var alice = new StubOidcUser(
            Subject: "55555555-5555-4555-8555-555555555555",
            PreferredUsername: "alice-session",
            Email: "alice-session@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [slug]);

        using var client = fixture.CreateSiteClient(slug, handleCookies: true);
        var callbackSetCookies = await CompleteOidcAdminSignInAsync(client, fixture.Idp, slug, alice);
        var authCookieHeaders = callbackSetCookies
            .Where(header => ExtractCookieName(header).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(authCookieHeaders);
        Assert.All(authCookieHeaders, header =>
        {
            Assert.DoesNotContain("expires=", header, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("max-age=", header, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task RemoteAuthenticationFailureReturnsBadRequestWithRetryLink()
    {
        const string slug = "remote-failure-bakery";
        await fixture.ProvisionSiteAsync(slug, "Remote Failure Bakery", Ct);

        var alice = new StubOidcUser(
            Subject: "66666666-6666-4666-8666-666666666666",
            PreferredUsername: "alice-failure",
            Email: "alice-failure@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [slug]);

        // 1. Missing correlation cookie on callback -> 400 with retry link (not 403).
        using var challengeClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (missingCookieAuthUri, _) = await StartAdminChallengeAsync(challengeClient);
        var (missingCookieCode, missingCookieState) = fixture.Idp.IssueAuthorizationCode(missingCookieAuthUri, alice);

        using var noCookieClient = fixture.CreateSiteClient(slug, handleCookies: false);
        using var missingCookieResponse = await PostOidcCallbackAsync(noCookieClient, missingCookieCode, missingCookieState);
        Assert.Equal(HttpStatusCode.BadRequest, missingCookieResponse.StatusCode);
        var missingCookieHtml = await missingCookieResponse.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Sign-in failed. Please try again.", missingCookieHtml, StringComparison.Ordinal);
        Assert.Contains($"href=\"/admin\"", missingCookieHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("You do not have access to the admin of this site.", missingCookieHtml, StringComparison.Ordinal);

        // 2. Tampered correlation cookie on callback -> 400 with retry link.
        using var manualClient = fixture.CreateSiteClient(slug, handleCookies: false);
        var (tamperedAuthUri, challengeSetCookies) = await StartAdminChallengeAsync(manualClient);
        var (tamperedCode, tamperedState) = fixture.Idp.IssueAuthorizationCode(tamperedAuthUri, alice);

        var tamperedCookiePairs = challengeSetCookies.Select(header =>
        {
            var name = ExtractCookieName(header);
            var pair = header.Split(';', 2)[0];
            return name.StartsWith(SiteSsoOptions.CorrelationCookieName, StringComparison.Ordinal)
                ? $"{name}=tampered"
                : pair;
        });

        using var tamperedRequest = new HttpRequestMessage(HttpMethod.Post, "/signin-oidc")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = tamperedCode,
                ["state"] = tamperedState,
            }),
        };
        tamperedRequest.Headers.Add("Cookie", string.Join("; ", tamperedCookiePairs));

        using var tamperedResponse = await manualClient.SendAsync(tamperedRequest, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tamperedResponse.StatusCode);
        var tamperedHtml = await tamperedResponse.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Sign-in failed. Please try again.", tamperedHtml, StringComparison.Ordinal);
        Assert.Contains($"href=\"/admin\"", tamperedHtml, StringComparison.Ordinal);

        // 3. User cancels at the IdP (error=access_denied) -> 400 with retry link (not 403).
        using var cancelledClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (cancelledAuthUri, _) = await StartAdminChallengeAsync(cancelledClient);
        var cancelledState = QueryHelpers.ParseQuery(cancelledAuthUri.Query)["state"].ToString();
        using var cancelledResponse = await cancelledClient.PostAsync(
            "/signin-oidc",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["error"] = "access_denied",
                ["state"] = cancelledState,
            }),
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, cancelledResponse.StatusCode);
        var cancelledHtml = await cancelledResponse.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Sign-in failed. Please try again.", cancelledHtml, StringComparison.Ordinal);
        Assert.Contains($"href=\"/admin\"", cancelledHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("You do not have access to the admin of this site.", cancelledHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TokenResponseWithoutAccessTokenReturnsBadRequestWithRetryLink()
    {
        const string slug = "missing-token-bakery";
        const string shellName = "missing_token_bakery";
        await fixture.ProvisionSiteAsync(slug, "Missing Token Bakery", Ct);

        var alice = new StubOidcUser(
            Subject: "66666666-6666-4666-8666-666666666667",
            PreferredUsername: "alice-missing-token",
            Email: "alice-missing-token@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [slug]);

        // 1. Token endpoint omits access_token -> 400 sign-in failure with retry link (not 403).
        using var missingClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (missingAuthUri, _) = await StartAdminChallengeAsync(missingClient);
        var (missingCode, missingState) = fixture.Idp.IssueAuthorizationCode(missingAuthUri, alice, omitAccessToken: true);
        using var missingResponse = await PostOidcCallbackAsync(missingClient, missingCode, missingState);
        Assert.Equal(HttpStatusCode.BadRequest, missingResponse.StatusCode);
        var missingHtml = await missingResponse.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Sign-in failed. Please try again.", missingHtml, StringComparison.Ordinal);
        Assert.Contains($"href=\"/admin\"", missingHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("You do not have access to the admin of this site.", missingHtml, StringComparison.Ordinal);

        // 2. Token endpoint returns an unreadable access_token -> 400 sign-in failure with retry link (not 403).
        using var malformedClient = fixture.CreateSiteClient(slug, handleCookies: true);
        var (malformedAuthUri, _) = await StartAdminChallengeAsync(malformedClient);
        var (malformedCode, malformedState) = fixture.Idp.IssueAuthorizationCode(malformedAuthUri, alice, rawAccessToken: "not-a-jwt");
        using var malformedResponse = await PostOidcCallbackAsync(malformedClient, malformedCode, malformedState);
        Assert.Equal(HttpStatusCode.BadRequest, malformedResponse.StatusCode);
        var malformedHtml = await malformedResponse.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Sign-in failed. Please try again.", malformedHtml, StringComparison.Ordinal);
        Assert.Contains($"href=\"/admin\"", malformedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("You do not have access to the admin of this site.", malformedHtml, StringComparison.Ordinal);

        // Neither protocol failure creates an Orchard user.
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync(shellName);
        await scope.UsingAsync(async tenantScope =>
        {
            var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<IUser>>();
            Assert.Null(await userManager.FindByLoginAsync(SiteSsoOptions.Scheme, alice.Subject));
            Assert.Null(await userManager.FindByEmailAsync(alice.Email));
        });
    }

    internal static async Task<string[]> CompleteOidcAdminSignInAsync(
        HttpClient client,
        StubOidcIdp idp,
        string slug,
        StubOidcUser user)
    {
        var (authUri, _) = await StartAdminChallengeAsync(client);
        var (code, state) = idp.IssueAuthorizationCode(authUri, user);

        using var signinResponse = await PostOidcCallbackAsync(client, code, state);
        Assert.Equal(HttpStatusCode.Found, signinResponse.StatusCode);
        Assert.NotNull(signinResponse.Headers.Location);

        using var callbackResponse = await client.GetAsync(signinResponse.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.Found, callbackResponse.StatusCode);
        Assert.NotNull(callbackResponse.Headers.Location);
        Assert.Equal("/admin", callbackResponse.Headers.Location.ToString());

        var callbackSetCookies = callbackResponse.Headers.TryGetValues("Set-Cookie", out var headers)
            ? headers.ToArray()
            : [];

        using var adminResponse = await client.GetAsync(callbackResponse.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.OK, adminResponse.StatusCode);
        return callbackSetCookies;
    }

    internal static async Task<(Uri AuthorizeUri, string[] SetCookies)> StartAdminChallengeAsync(HttpClient client, string pathBase = "")
    {
        using var adminResponse = await client.GetAsync($"{pathBase}/admin", Ct);
        Assert.Equal(HttpStatusCode.Found, adminResponse.StatusCode);
        Assert.NotNull(adminResponse.Headers.Location);

        using var loginResponse = await client.GetAsync(adminResponse.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.Found, loginResponse.StatusCode);
        Assert.NotNull(loginResponse.Headers.Location);

        var setCookies = loginResponse.Headers.TryGetValues("Set-Cookie", out var headers)
            ? headers.ToArray()
            : [];
        return (loginResponse.Headers.Location, setCookies);
    }

    internal static Task<HttpResponseMessage> PostOidcCallbackAsync(
        HttpClient client,
        string code,
        string state,
        string pathBase = "") =>
        client.PostAsync(
            $"{pathBase}/signin-oidc",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = code,
                ["state"] = state,
            }),
            Ct);

    /// <summary>The path of a redirect target, relative or absolute: a site redirects within its own host, with no tenant prefix.</summary>
    internal static string PathOf(Uri location) => location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?', 2)[0];

    internal static string CookiePath(string setCookieHeader) =>
        setCookieHeader.Split(';', StringSplitOptions.TrimEntries)
            .Where(part => part.StartsWith("path=", StringComparison.OrdinalIgnoreCase))
            .Select(part => part[5..])
            .SingleOrDefault() ?? "(none)";

    internal static string ExtractCookieName(string setCookieHeader)
    {
        var semicolon = setCookieHeader.IndexOf(';');
        var pair = semicolon >= 0 ? setCookieHeader[..semicolon] : setCookieHeader;
        var equals = pair.IndexOf('=');
        return (equals >= 0 ? pair[..equals] : pair).Trim();
    }
}

public sealed class ControllableClockSiteSsoFixture : SiteSsoFixture
{
    public static readonly TimeSpan ConfiguredSessionLifetime = TimeSpan.FromMinutes(10);

    // A sub-second start keeps the deadline off a whole second, so the tests cover the whole-second
    // precision of ExpiresUtc in the serialized ticket (RFC1123).
    internal ControllableTimeProvider Clock { get; } =
        new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddMilliseconds(250));

    protected override TimeSpan? SessionLifetime => ConfiguredSessionLifetime;

    protected override void ConfigureTenantServices(IServiceCollection tenantServices)
    {
        tenantServices.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
    }
}

public sealed class SiteSsoSessionExpiryTests(ControllableClockSiteSsoFixture fixture)
    : IClassFixture<ControllableClockSiteSsoFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AdminSessionExpiresAfterConfiguredLifetimeAndRevokedUserIsDeniedOnReSignIn()
    {
        const string slug = "session-expiry-bakery";
        const string shellName = "session_expiry_bakery";
        await fixture.ProvisionSiteAsync(slug, "Session Expiry Bakery", Ct);

        // Confirm the site tenant's cookie handler uses the registered controllable TimeProvider.
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var checkScope = await shellHost.GetScopeAsync(shellName);
        await checkScope.UsingAsync(scope =>
        {
            var cookieOptions = scope.ServiceProvider
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);
            Assert.Same(fixture.Clock, cookieOptions.TimeProvider);
            Assert.Equal(ControllableClockSiteSsoFixture.ConfiguredSessionLifetime, cookieOptions.ExpireTimeSpan);
            return Task.CompletedTask;
        });

        const string aliceSubject = "77777777-7777-4777-8777-777777777777";
        var aliceAllowed = new StubOidcUser(
            Subject: aliceSubject,
            PreferredUsername: "alice-expiring",
            Email: "alice-expiring@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [slug]);

        var signInTime = fixture.Clock.GetUtcNow();
        using var client = fixture.CreateSiteClient(slug, handleCookies: true);
        var callbackSetCookies = await SiteSsoTests.CompleteOidcAdminSignInAsync(client, fixture.Idp, slug, aliceAllowed);

        var authCookieHeaders = callbackSetCookies
            .Where(header => SiteSsoTests.ExtractCookieName(header).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(authCookieHeaders);
        Assert.All(authCookieHeaders, header =>
        {
            Assert.DoesNotContain("expires=", header, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("max-age=", header, StringComparison.OrdinalIgnoreCase);
        });

        // Advance just past the midpoint of the 10-minute lifetime: /admin must succeed and not extend the deadline.
        fixture.Clock.Advance(TimeSpan.FromMinutes(6));
        using var midpointAdminResponse = await client.GetAsync("/admin", Ct);
        Assert.Equal(HttpStatusCode.OK, midpointAdminResponse.StatusCode);
        var midpointSetCookies = midpointAdminResponse.Headers.TryGetValues("Set-Cookie", out var rawMidpointCookies)
            ? rawMidpointCookies.ToArray()
            : [];
        Assert.DoesNotContain(
            midpointSetCookies,
            header => SiteSsoTests.ExtractCookieName(header).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase));

        // Advance to the exact deadline (signInTime + 10m; would still be valid if midpoint extended the deadline).
        // At exact equality ReadCookieTicket passes the ticket on, so OnValidatePrincipal enforces now >= stamp + lifetime.
        fixture.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(signInTime + ControllableClockSiteSsoFixture.ConfiguredSessionLifetime, fixture.Clock.GetUtcNow());

        // Expired ticket must redirect back through login instead of serving /admin.
        using var expiredAdminResponse = await client.GetAsync("/admin", Ct);
        Assert.Equal(HttpStatusCode.Found, expiredAdminResponse.StatusCode);
        Assert.NotNull(expiredAdminResponse.Headers.Location);
        Assert.Equal("/Login", SiteSsoTests.PathOf(expiredAdminResponse.Headers.Location));

        // Follow the re-authentication challenge with tenant-admin revoked at the IdP -> 403 Forbidden.
        using var loginRedirect = await client.GetAsync(expiredAdminResponse.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.Found, loginRedirect.StatusCode);
        Assert.NotNull(loginRedirect.Headers.Location);

        var aliceRevoked = aliceAllowed with { AdminOf = [] };
        var (revokedCode, revokedState) = fixture.Idp.IssueAuthorizationCode(loginRedirect.Headers.Location, aliceRevoked);
        using var revokedSignin = await SiteSsoTests.PostOidcCallbackAsync(client, revokedCode, revokedState);
        Assert.Equal(HttpStatusCode.Forbidden, revokedSignin.StatusCode);
        var revokedHtml = await revokedSignin.Content.ReadAsStringAsync(Ct);
        Assert.Contains("You do not have access to the admin of this site.", revokedHtml, StringComparison.Ordinal);

        // Confirm the user still cannot enter /admin after the denied re-login.
        using var adminAfterRevocation = await client.GetAsync("/admin", Ct);
        Assert.Equal(HttpStatusCode.Found, adminAfterRevocation.StatusCode);
    }

    [Fact]
    public async Task LocallyReissuedApplicationCookieKeepsOriginalSsoDeadline()
    {
        const string slug = "reissue-deadline-bakery";
        const string shellName = "reissue_deadline_bakery";
        await fixture.ProvisionSiteAsync(slug, "Reissue Deadline Bakery", Ct);

        var alice = new StubOidcUser(
            Subject: "88888888-8888-4888-8888-888888888888",
            PreferredUsername: "alice-reissue",
            Email: "alice-reissue@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [slug]);

        var originalSignInTime = fixture.Clock.GetUtcNow();
        using var client = fixture.CreateSiteClient(slug, handleCookies: true);
        var callbackSetCookies = await SiteSsoTests.CompleteOidcAdminSignInAsync(client, fixture.Idp, slug, alice);

        var originalAuthHeaders = callbackSetCookies
            .Where(header => SiteSsoTests.ExtractCookieName(header).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(originalAuthHeaders);
        var originalCookieHeader = string.Join("; ", originalAuthHeaders.Select(ExtractCookiePair));

        // Advance past the midpoint (6 minutes of the 10-minute lifetime).
        fixture.Clock.Advance(TimeSpan.FromMinutes(6));

        // Simulate Orchard locally re-issuing the application cookie for the signed-in user
        // (e.g., ExternalAuthenticationsController.RemoveLogin calling SignInAsync(user, isPersistent: false)).
        string? reissuedCookieHeader = null;
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync(shellName);
        await scope.UsingAsync(async tenantScope =>
        {
            var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<IUser>>();
            var signInManager = tenantScope.ServiceProvider.GetRequiredService<SignInManager<IUser>>();
            var httpContextAccessor = tenantScope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            var cookieOptions = tenantScope.ServiceProvider
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);

            var aliceUser = await userManager.FindByLoginAsync(SiteSsoOptions.Scheme, alice.Subject);
            Assert.NotNull(aliceUser);

            var httpContext = new DefaultHttpContext { RequestServices = tenantScope.ServiceProvider };
            httpContext.Request.Scheme = "https";
            httpContext.Request.Host = new HostString($"{slug}.{SiteSsoFixture.SitesDomain}", 7010);
            httpContext.Request.Headers.Cookie = originalCookieHeader;
            httpContextAccessor.HttpContext = httpContext;

            await signInManager.SignInAsync(aliceUser, isPersistent: false);

            var reissuedHeaders = httpContext.Response.Headers.SetCookie
                .Where(header => header is not null
                    && SiteSsoTests.ExtractCookieName(header).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase))
                .Cast<string>()
                .ToArray();
            Assert.NotEmpty(reissuedHeaders);
            Assert.All(reissuedHeaders, header =>
            {
                Assert.DoesNotContain("expires=", header, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("max-age=", header, StringComparison.OrdinalIgnoreCase);
            });

            var primaryCookie = Assert.Single(reissuedHeaders, header =>
                string.Equals(SiteSsoTests.ExtractCookieName(header), cookieOptions.Cookie.Name, StringComparison.Ordinal));
            var reissuedTicket = cookieOptions.TicketDataFormat.Unprotect(ExtractCookieValue(primaryCookie));
            Assert.NotNull(reissuedTicket);
            Assert.True(SiteSsoSession.TryReadTimestamp(reissuedTicket.Properties, out var carriedStamp));
            Assert.Equal(originalSignInTime, carriedStamp);
            Assert.Equal(
                SiteSsoSession.ComputeExpiry(originalSignInTime, ControllableClockSiteSsoFixture.ConfiguredSessionLifetime),
                reissuedTicket.Properties.ExpiresUtc);

            reissuedCookieHeader = string.Join("; ", reissuedHeaders.Select(ExtractCookiePair));
        });

        Assert.False(string.IsNullOrWhiteSpace(reissuedCookieHeader));

        // The re-issued cookie is still valid before the original deadline (T0 + 6m).
        using var manualClient = fixture.CreateSiteClient(slug, handleCookies: false);
        using (var beforeDeadlineRequest = new HttpRequestMessage(HttpMethod.Get, "/admin"))
        {
            beforeDeadlineRequest.Headers.Add("Cookie", reissuedCookieHeader);
            using var beforeDeadlineResponse = await manualClient.SendAsync(beforeDeadlineRequest, Ct);
            Assert.Equal(HttpStatusCode.OK, beforeDeadlineResponse.StatusCode);
        }

        // Advance past the original deadline (T0 + 11m, only 5m after local re-issue).
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        using (var afterDeadlineRequest = new HttpRequestMessage(HttpMethod.Get, "/admin"))
        {
            afterDeadlineRequest.Headers.Add("Cookie", reissuedCookieHeader);
            using var afterDeadlineResponse = await manualClient.SendAsync(afterDeadlineRequest, Ct);
            Assert.Equal(HttpStatusCode.Found, afterDeadlineResponse.StatusCode);
            Assert.NotNull(afterDeadlineResponse.Headers.Location);
            Assert.Equal("/Login", SiteSsoTests.PathOf(afterDeadlineResponse.Headers.Location));
        }
    }

    [Fact]
    public async Task CookieExpiryIsNotBeforeSignInPlusLifetimeAndSessionLastsUntilThePreciseDeadline()
    {
        const string slug = "precise-deadline-bakery";
        await fixture.ProvisionSiteAsync(slug, "Precise Deadline Bakery", Ct);

        var alice = new StubOidcUser(
            Subject: "99999999-9999-4999-8999-999999999991",
            PreferredUsername: "alice-precise",
            Email: "alice-precise@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [slug]);

        var signInTime = fixture.Clock.GetUtcNow();
        Assert.NotEqual(0, signInTime.Ticks % TimeSpan.TicksPerSecond);
        var deadline = signInTime + ControllableClockSiteSsoFixture.ConfiguredSessionLifetime;

        using var client = fixture.CreateSiteClient(slug, handleCookies: true);
        var setCookies = await SiteSsoTests.CompleteOidcAdminSignInAsync(client, fixture.Idp, slug, alice);

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var shellScope = await shellHost.GetScopeAsync("precise_deadline_bakery");
        await shellScope.UsingAsync(scope =>
        {
            var cookieOptions = scope.ServiceProvider
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);
            // The last Set-Cookie for the application cookie is the issued ticket (an earlier one may clear a stale cookie).
            var primary = setCookies.Last(header =>
                string.Equals(SiteSsoTests.ExtractCookieName(header), cookieOptions.Cookie.Name, StringComparison.Ordinal));
            var ticket = cookieOptions.TicketDataFormat.Unprotect(ExtractCookieValue(primary));
            Assert.NotNull(ticket);
            Assert.True(SiteSsoSession.TryReadTimestamp(ticket.Properties, out var stamp));
            Assert.Equal(signInTime, stamp);
            var expiresUtc = Assert.NotNull(ticket.Properties.ExpiresUtc);
            Assert.True(expiresUtc >= deadline, $"Cookie expiry {expiresUtc:O} is before the deadline {deadline:O}.");
            Assert.True(expiresUtc - deadline < TimeSpan.FromSeconds(1));
            return Task.CompletedTask;
        });

        // 100 ms before the precise deadline the session must still be valid (a truncated expiry would end it earlier).
        fixture.Clock.Advance(ControllableClockSiteSsoFixture.ConfiguredSessionLifetime - TimeSpan.FromMilliseconds(100));
        using var beforeDeadline = await client.GetAsync("/admin", Ct);
        Assert.Equal(HttpStatusCode.OK, beforeDeadline.StatusCode);

        // At the precise deadline the stamp check ends it even though the rounded cookie expiry is still ahead.
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(deadline, fixture.Clock.GetUtcNow());
        using var atDeadline = await client.GetAsync("/admin", Ct);
        Assert.Equal(HttpStatusCode.Found, atDeadline.StatusCode);
        Assert.Equal("/Login", SiteSsoTests.PathOf(atDeadline.Headers.Location!));
    }

    [Fact]
    public async Task SessionDeadlineIsAnchoredAtKeycloakSignInNotAtCookieIssuance()
    {
        const string slug = "delayed-callback-bakery";
        await fixture.ProvisionSiteAsync(slug, "Delayed Callback Bakery", Ct);

        var alice = new StubOidcUser(
            Subject: "99999999-9999-4999-8999-999999999992",
            PreferredUsername: "alice-delayed",
            Email: "alice-delayed@onebiz.test",
            EmailVerified: true,
            Organizations: [slug],
            AdminOf: [slug]);

        using var client = fixture.CreateSiteClient(slug, handleCookies: true);
        var (authUri, _) = await SiteSsoTests.StartAdminChallengeAsync(client);
        var (code, state) = fixture.Idp.IssueAuthorizationCode(authUri, alice);

        var keycloakSignInTime = fixture.Clock.GetUtcNow();
        using var oidcCallback = await SiteSsoTests.PostOidcCallbackAsync(client, code, state);
        Assert.Equal(HttpStatusCode.Found, oidcCallback.StatusCode);
        Assert.NotNull(oidcCallback.Headers.Location);

        // The browser reaches the application sign-in step 3 minutes after the OIDC callback.
        fixture.Clock.Advance(TimeSpan.FromMinutes(3));
        var cookieIssuanceTime = fixture.Clock.GetUtcNow();

        using var signInResponse = await client.GetAsync(oidcCallback.Headers.Location, Ct);
        Assert.Equal(HttpStatusCode.Found, signInResponse.StatusCode);
        var setCookies = signInResponse.Headers.TryGetValues("Set-Cookie", out var raw) ? raw.ToArray() : [];

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var shellScope = await shellHost.GetScopeAsync("delayed_callback_bakery");
        await shellScope.UsingAsync(scope =>
        {
            var cookieOptions = scope.ServiceProvider
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);
            // The last Set-Cookie for the application cookie is the issued ticket (an earlier one may clear a stale cookie).
            var primary = setCookies.Last(header =>
                string.Equals(SiteSsoTests.ExtractCookieName(header), cookieOptions.Cookie.Name, StringComparison.Ordinal));
            var ticket = cookieOptions.TicketDataFormat.Unprotect(ExtractCookieValue(primary));
            Assert.NotNull(ticket);
            Assert.True(SiteSsoSession.TryReadTimestamp(ticket.Properties, out var stamp));
            Assert.Equal(keycloakSignInTime, stamp);
            Assert.NotEqual(cookieIssuanceTime, stamp);
            Assert.Equal(
                SiteSsoSession.ComputeExpiry(keycloakSignInTime, ControllableClockSiteSsoFixture.ConfiguredSessionLifetime),
                ticket.Properties.ExpiresUtc);
            return Task.CompletedTask;
        });

        // Valid 1 minute before the Keycloak-anchored deadline, rejected at it (cookie issuance + 10m would still be valid).
        fixture.Clock.Advance(TimeSpan.FromMinutes(6));
        using var beforeDeadline = await client.GetAsync("/admin", Ct);
        Assert.Equal(HttpStatusCode.OK, beforeDeadline.StatusCode);

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(keycloakSignInTime + ControllableClockSiteSsoFixture.ConfiguredSessionLifetime, fixture.Clock.GetUtcNow());
        using var atDeadline = await client.GetAsync("/admin", Ct);
        Assert.Equal(HttpStatusCode.Found, atDeadline.StatusCode);
        Assert.Equal("/Login", SiteSsoTests.PathOf(atDeadline.Headers.Location!));
    }

    [Fact]
    public async Task ApplicationCookieWithoutSsoStampIsRejected()
    {
        const string slug = "unstamped-cookie-bakery";
        const string shellName = "unstamped_cookie_bakery";
        await fixture.ProvisionSiteAsync(slug, "Unstamped Cookie Bakery", Ct);

        string? directSignInCookieHeader = null;
        string? legacyCookieHeader = null;
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync(shellName);
        await scope.UsingAsync(async tenantScope =>
        {
            var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<IUser>>();
            var signInManager = tenantScope.ServiceProvider.GetRequiredService<SignInManager<IUser>>();
            var httpContextAccessor = tenantScope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            var cookieOptions = tenantScope.ServiceProvider
                .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(IdentityConstants.ApplicationScheme);

            var adminUser = await userManager.FindByNameAsync("site-admin");
            Assert.NotNull(adminUser);

            // 1. Direct SignInAsync without our external OIDC flow produces a cookie with no onebiz_sso_at stamp.
            var httpContext = new DefaultHttpContext { RequestServices = tenantScope.ServiceProvider };
            httpContext.Request.Scheme = "https";
            httpContext.Request.Host = new HostString($"{slug}.{SiteSsoFixture.SitesDomain}", 7010);
            httpContextAccessor.HttpContext = httpContext;

            await signInManager.SignInAsync(adminUser, isPersistent: false);

            var directHeaders = httpContext.Response.Headers.SetCookie
                .Where(header => header is not null
                    && SiteSsoTests.ExtractCookieName(header).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase))
                .Cast<string>()
                .ToArray();
            var directPrimary = Assert.Single(directHeaders, header =>
                string.Equals(SiteSsoTests.ExtractCookieName(header), cookieOptions.Cookie.Name, StringComparison.Ordinal));
            var directTicket = cookieOptions.TicketDataFormat.Unprotect(ExtractCookieValue(directPrimary));
            Assert.NotNull(directTicket);
            Assert.False(SiteSsoSession.TryReadTimestamp(directTicket.Properties, out _));
            directSignInCookieHeader = string.Join("; ", directHeaders.Select(ExtractCookiePair));

            // 2. A legacy 14-day ticket issued before SSO stamping also has no onebiz_sso_at stamp.
            var now = fixture.Clock.GetUtcNow();
            var principal = await signInManager.CreateUserPrincipalAsync(adminUser);
            var legacyProperties = new AuthenticationProperties
            {
                IssuedUtc = now,
                ExpiresUtc = now.AddDays(14),
                IsPersistent = true,
            };
            var protectedLegacy = cookieOptions.TicketDataFormat.Protect(
                new AuthenticationTicket(principal, legacyProperties, IdentityConstants.ApplicationScheme));
            legacyCookieHeader = $"{cookieOptions.Cookie.Name}={protectedLegacy}";
        });

        using var client = fixture.CreateSiteClient(slug, handleCookies: false);

        foreach (var cookieHeader in new[] { directSignInCookieHeader!, legacyCookieHeader! })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/admin");
            request.Headers.Add("Cookie", cookieHeader);
            using var response = await client.SendAsync(request, Ct);

            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.NotNull(response.Headers.Location);
            Assert.Equal("/Login", SiteSsoTests.PathOf(response.Headers.Location));

            var setCookies = response.Headers.TryGetValues("Set-Cookie", out var rawCookies)
                ? rawCookies.ToArray()
                : [];
            Assert.Contains(setCookies, header =>
                SiteSsoTests.ExtractCookieName(header).StartsWith("orchauth_", StringComparison.OrdinalIgnoreCase)
                && header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static string ExtractCookiePair(string setCookieHeader)
    {
        var semicolon = setCookieHeader.IndexOf(';');
        return (semicolon >= 0 ? setCookieHeader[..semicolon] : setCookieHeader).Trim();
    }

    private static string ExtractCookieValue(string setCookieHeader)
    {
        var pair = ExtractCookiePair(setCookieHeader);
        var equals = pair.IndexOf('=');
        return equals >= 0 ? Uri.UnescapeDataString(pair[(equals + 1)..]) : string.Empty;
    }
}

public sealed class MissingSiteSsoConfigurationTests : IAsyncLifetime
{
    private const string PostgresImage = "postgres:18.6";
    private const string ProvisioningIssuer = "https://keycloak.test/realms/onebiz";
    private const string ProvisioningAudience = "onebiz-website";
    private const string ProvisioningClientId = "onebiz-site-provisioner";

    private static readonly SymmetricSecurityKey ProvisioningSigningKey =
        new(Encoding.UTF8.GetBytes("website-missing-sso-test-signing-key-256"));

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(PostgresImage)
        .WithDatabase("website")
        .Build();

    private readonly string _appDataPath = Path.Combine(
        Path.GetTempPath(), $"onebiz-website-nosso-tests-{Guid.NewGuid():N}");

    private readonly CapturingLoggerProvider _logs = new();
    private WebApplicationFactory<Program>? _root;
    private WebApplicationFactory<Program>? _factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();

        var root = new WebApplicationFactory<Program>();
        var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
            builder.UseSetting("ConnectionStrings:websitedb", _postgres.GetConnectionString());
            builder.UseSetting("OrchardCore:OrchardCore_AutoSetup:Tenants:0:AdminPassword", "OneBizHostAdminPass!1234567890ab");
            builder.UseSetting("OneBiz:Provisioning:Authority", ProvisioningIssuer);
            builder.ConfigureLogging(logging => logging.AddProvider(_logs));
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<ShellOptions>(options => options.ShellsApplicationDataPath = _appDataPath);
                services.Configure<JwtBearerOptions>("OneBizProvisioning", options =>
                {
                    var config = new OpenIdConnectConfiguration { Issuer = ProvisioningIssuer };
                    config.SigningKeys.Add(ProvisioningSigningKey);
                    options.Configuration = config;
                });
            });
        });

        _root = root;
        _factory = factory;

        using var warmup = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var shellHost = _factory.Services.GetRequiredService<IShellHost>();
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var defaultSettings)
                && defaultSettings.IsRunning())
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        Assert.True(
            shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var ready) && ready.IsRunning(),
            "Default tenant did not reach Running state within 60 seconds.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_root is not null)
        {
            await _root.DisposeAsync();
        }

        await _postgres.DisposeAsync();
        _logs.Dispose();

        if (Directory.Exists(_appDataPath))
        {
            Directory.Delete(_appDataPath, recursive: true);
        }
    }

    [Fact]
    public async Task MissingSiteSsoConfigurationRegistersNoSchemeLogsWarningOnceAndServesPublicPages()
    {
        const string slug = "unconfigured-sso-bakery";
        const string shellName = "unconfigured_sso_bakery";

        using var authed = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        authed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateProvisioningToken());
        using var putResponse = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", new
        {
            name = "Unconfigured SSO Bakery",
            enabled = true,
            commerce = (object?)null,
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        // Public pages still return 200 OK.
        using var anonymous = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var home = await anonymous.GetAsync($"https://{slug}.dev.localhost:7010/", Ct);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var homeHtml = await home.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Unconfigured SSO Bakery", homeHtml, StringComparison.Ordinal);

        // No OneBiz scheme registered in the tenant shell.
        var shellHost = _factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync(shellName);
        await scope.UsingAsync(async tenantScope =>
        {
            var schemeProvider = tenantScope.ServiceProvider.GetRequiredService<IAuthenticationSchemeProvider>();
            Assert.Null(await schemeProvider.GetSchemeAsync(SiteSsoOptions.Scheme));
        });

        // Login page fails closed: no password form and no external redirect.
        using var loginPage = await anonymous.GetAsync($"https://{slug}.dev.localhost:7010/Login", Ct);
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
        var loginHtml = await loginPage.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("type=\"password\"", loginHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OneBiz", loginHtml, StringComparison.Ordinal);

        // Warning was logged exactly once across shell activation and reload.
        var ssoWarnings = _logs.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("OneBiz:SiteSso", StringComparison.Ordinal))
            .ToArray();
        Assert.Single(ssoWarnings);
    }

    private static string CreateProvisioningToken()
    {
        var claims = new Dictionary<string, object>
        {
            ["azp"] = ProvisioningClientId,
            ["sub"] = "service-account-onebiz-site-provisioner",
        };

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = ProvisioningIssuer,
            Audience = ProvisioningAudience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(ProvisioningSigningKey, SecurityAlgorithms.HmacSha256),
        });
    }
}

internal sealed record StubOidcUser(
    string Subject,
    string PreferredUsername,
    string Email,
    bool EmailVerified,
    string[] Organizations,
    string[] AdminOf,
    string[]? TopLevelRealmRoles = null);

internal sealed class StubOidcIdp : IDisposable
{
    public const string DefaultAuthority = "https://idp.test/realms/onebiz";
    private const string KeyId = "stub-rsa-key-1";

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RsaSecurityKey _signingKey;
    private readonly string _expectedClientId;
    private readonly string _expectedClientSecret;
    private readonly ConcurrentDictionary<string, IssuedCode> _codes = new(StringComparer.Ordinal);

    public StubOidcIdp(string expectedClientId, string expectedClientSecret)
    {
        _expectedClientId = expectedClientId;
        _expectedClientSecret = expectedClientSecret;
        _signingKey = new RsaSecurityKey(_rsa) { KeyId = KeyId };
    }

    public (string Code, string State) IssueAuthorizationCode(
        Uri authorizeRedirectUri,
        StubOidcUser user,
        bool omitAccessToken = false,
        string? rawAccessToken = null)
    {
        var query = QueryHelpers.ParseQuery(authorizeRedirectUri.Query);
        var state = query["state"].ToString();
        var nonce = query["nonce"].ToString();
        var codeChallenge = query["code_challenge"].ToString();
        var redirectUri = query["redirect_uri"].ToString();

        var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _codes[code] = new IssuedCode(user, nonce, codeChallenge, redirectUri, omitAccessToken, rawAccessToken);
        return (code, state);
    }

    public HttpMessageHandler CreateBackchannelHandler() => new StubBackchannelHandler(this);

    private async Task<HttpResponseMessage> HandleBackchannelRequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri?.GetLeftPart(UriPartial.Path);

        if (request.Method == HttpMethod.Get && string.Equals(url, $"{DefaultAuthority}/.well-known/openid-configuration", StringComparison.Ordinal))
        {
            var discovery = new
            {
                issuer = DefaultAuthority,
                authorization_endpoint = $"{DefaultAuthority}/protocol/openid-connect/auth",
                token_endpoint = $"{DefaultAuthority}/protocol/openid-connect/token",
                jwks_uri = $"{DefaultAuthority}/protocol/openid-connect/certs",
                response_types_supported = new[] { "code" },
                subject_types_supported = new[] { "public" },
                id_token_signing_alg_values_supported = new[] { "RS256" },
            };
            return JsonResponse(discovery);
        }

        if (request.Method == HttpMethod.Get && string.Equals(url, $"{DefaultAuthority}/protocol/openid-connect/certs", StringComparison.Ordinal))
        {
            var publicParams = _rsa.ExportParameters(includePrivateParameters: false);
            var jwks = new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA",
                        use = "sig",
                        kid = KeyId,
                        alg = "RS256",
                        n = Base64UrlEncoder.Encode(publicParams.Modulus!),
                        e = Base64UrlEncoder.Encode(publicParams.Exponent!),
                    },
                },
            };
            return JsonResponse(jwks);
        }

        if (request.Method == HttpMethod.Post && string.Equals(url, $"{DefaultAuthority}/protocol/openid-connect/token", StringComparison.Ordinal))
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            var form = QueryHelpers.ParseQuery(body);
            var code = form["code"].ToString();
            var clientId = form["client_id"].ToString();
            var clientSecret = form["client_secret"].ToString();
            var redirectUri = form["redirect_uri"].ToString();
            var codeVerifier = form["code_verifier"].ToString();

            if (!string.Equals(clientId, _expectedClientId, StringComparison.Ordinal)
                || !string.Equals(clientSecret, _expectedClientSecret, StringComparison.Ordinal)
                || !_codes.TryRemove(code, out var issued)
                || !string.Equals(redirectUri, issued.RedirectUri, StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json"),
                };
            }

            var computedChallenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
            if (!string.Equals(computedChallenge, issued.CodeChallenge, StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":"invalid_grant","error_description":"PKCE mismatch"}""", Encoding.UTF8, "application/json"),
                };
            }

            var credentials = new SigningCredentials(_signingKey, SecurityAlgorithms.RsaSha256);
            var handler = new JsonWebTokenHandler();
            var now = DateTime.UtcNow;

            var idToken = handler.CreateToken(new SecurityTokenDescriptor
            {
                Issuer = DefaultAuthority,
                Audience = _expectedClientId,
                IssuedAt = now,
                NotBefore = now,
                Expires = now.AddMinutes(5),
                SigningCredentials = credentials,
                Claims = new Dictionary<string, object>
                {
                    ["sub"] = issued.User.Subject,
                    ["preferred_username"] = issued.User.PreferredUsername,
                    ["email"] = issued.User.Email,
                    ["email_verified"] = issued.User.EmailVerified,
                    ["nonce"] = issued.Nonce,
                },
            });

            if (issued.OmitAccessToken)
            {
                return JsonResponse(new
                {
                    token_type = "Bearer",
                    expires_in = 300,
                    id_token = idToken,
                });
            }

            var accessToken = issued.RawAccessToken ?? handler.CreateToken(new SecurityTokenDescriptor
            {
                Issuer = DefaultAuthority,
                Audience = _expectedClientId,
                IssuedAt = now,
                NotBefore = now,
                Expires = now.AddMinutes(5),
                SigningCredentials = credentials,
                Claims = new Dictionary<string, object>
                {
                    ["sub"] = issued.User.Subject,
                    ["organization"] = OrganizationClaim(issued.User),
                    // The claim of a realm role assigned to the user directly; the site sign-in must ignore it.
                    ["realm_access"] = new Dictionary<string, object>
                    {
                        ["roles"] = issued.User.TopLevelRealmRoles ?? [],
                    },
                },
            });

            return JsonResponse(new
            {
                token_type = "Bearer",
                expires_in = 300,
                id_token = idToken,
                access_token = accessToken,
            });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// The object form Keycloak emits for the scope <c>organization:*</c>: one entry per organization, with the
    /// role in <c>realm_access.roles</c> only in the organizations whose group grants it.
    /// </summary>
    private static readonly string[] TenantAdminRoles = ["tenant-admin"];
    private static readonly string[] AdminGroups = ["/admins"];

    private static Dictionary<string, object> OrganizationClaim(StubOidcUser user) =>
        user.Organizations.Concat(user.AdminOf).Distinct(StringComparer.Ordinal).ToDictionary(
            slug => slug,
            slug => user.AdminOf.Contains(slug, StringComparer.Ordinal)
                ? (object)new Dictionary<string, object>
                {
                    ["realm_access"] = new Dictionary<string, object> { ["roles"] = TenantAdminRoles },
                    ["groups"] = AdminGroups,
                }
                : new Dictionary<string, object> { ["groups"] = Array.Empty<string>() },
            StringComparer.Ordinal);

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };

    public void Dispose() => _rsa.Dispose();

    private sealed record IssuedCode(
        StubOidcUser User,
        string Nonce,
        string CodeChallenge,
        string RedirectUri,
        bool OmitAccessToken,
        string? RawAccessToken);

    private sealed class StubBackchannelHandler(StubOidcIdp idp) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            idp.HandleBackchannelRequestAsync(request, cancellationToken);
    }
}

internal sealed class ControllableTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
{
    private long _utcTicks = initialUtcNow.ToUniversalTime().Ticks;

    public override DateTimeOffset GetUtcNow() =>
        new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

    public void Advance(TimeSpan delta) =>
        Interlocked.Add(ref _utcTicks, delta.Ticks);
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<CapturedLogEntry> _entries = new();

    public IReadOnlyCollection<CapturedLogEntry> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(ConcurrentQueue<CapturedLogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new CapturedLogEntry(logLevel, formatter(state, exception)));
    }
}

internal sealed record CapturedLogEntry(LogLevel Level, string Message);
