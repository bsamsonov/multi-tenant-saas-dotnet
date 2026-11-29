using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OneBiz.Contracts;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Provisioning;
using OneBiz.Platform.Websites;

namespace OneBiz.Platform.Tests;

/// <summary>Redirect URIs of the sites on the shared Keycloak client, against a stateful fake of the admin API.</summary>
public sealed class KeycloakSiteSsoTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RegistersExactRedirectAndPostLogoutUrisWithTheProvisionerTokenAndKeepsEverythingElse()
    {
        using var keycloak = new FakeKeycloak();
        var sso = CreateSso(keycloak, out var tokens);
        using var _ = tokens;

        await sso.EnsureRegisteredAsync("bakery-a", Ct);

        Assert.Equal(["https://bakery-a.dev.localhost:7010/signin-oidc"], keycloak.RedirectUris);
        Assert.Equal(["https://bakery-a.dev.localhost:7010/signout-callback-oidc"], keycloak.PostLogoutRedirectUris);

        // Token request: the provisioner's client credentials. Then GET by clientId, then one PUT to the client's id.
        var token = keycloak.Calls[0];
        Assert.Equal(HttpMethod.Post, token.Method);
        Assert.Equal("/realms/onebiz/protocol/openid-connect/token", token.Path);
        Assert.Contains("client_id=onebiz-provisioner", token.Body, StringComparison.Ordinal);
        Assert.Contains("grant_type=client_credentials", token.Body, StringComparison.Ordinal);
        var get = keycloak.Calls[1];
        Assert.Equal(HttpMethod.Get, get.Method);
        Assert.Equal("/admin/realms/onebiz/clients", get.Path);
        Assert.Equal("?clientId=onebiz-sites", get.Query);
        Assert.Equal("Bearer kc-token-1", get.Authorization);
        var put = Assert.Single(keycloak.Writes);
        Assert.Equal($"/admin/realms/onebiz/clients/{FakeKeycloak.ClientUuid}", put.Path);
        Assert.Equal("Bearer kc-token-1", put.Authorization);

        // The whole representation is written back (Keycloak drops attributes it does not receive), without the secret.
        var written = JsonNode.Parse(put.Body)!.AsObject();
        Assert.Equal("S256", written["attributes"]!["pkce.code.challenge.method"]!.GetValue<string>());
        Assert.Equal("onebiz-sites", written["clientId"]!.GetValue<string>());
        Assert.True(written["standardFlowEnabled"]!.GetValue<bool>());
        Assert.Equal(4, written["defaultClientScopes"]!.AsArray().Count);
        Assert.False(written.ContainsKey("secret"));
    }

    [Theory]
    [InlineData("+")]
    [InlineData("-")]
    [InlineData("")]
    [InlineData("+##https://bakery-a.dev.localhost:7010/signout-callback-oidc")]
    public async Task ExplicitPostLogoutUrisReplaceKeycloaksDefaultMarkerSoOnlyTheExactCallbacksAreAllowed(string existing)
    {
        using var keycloak = new FakeKeycloak();
        keycloak.SetPostLogoutAttribute(existing);
        var sso = CreateSso(keycloak, out var tokens);
        using var _ = tokens;

        await sso.EnsureRegisteredAsync("bakery-a", Ct);
        await sso.EnsureRegisteredAsync("bakery-a", Ct);

        Assert.Equal(["https://bakery-a.dev.localhost:7010/signout-callback-oidc"], keycloak.PostLogoutRedirectUris);
        Assert.Single(keycloak.Writes);
    }

    [Fact]
    public async Task IsIdempotentAddsEachSiteOnceAndNeverWritesWhenNothingChanges()
    {
        using var keycloak = new FakeKeycloak();
        var sso = CreateSso(keycloak, out var tokens);
        using var _ = tokens;

        await sso.EnsureRegisteredAsync("bakery-a", Ct);
        await sso.EnsureRegisteredAsync("bakery-a", Ct);
        await sso.EnsureRegisteredAsync("bakery-b", Ct);
        await sso.EnsureRegisteredAsync("bakery-a", Ct);
        await sso.EnsureRegisteredAsync("bakery-b", Ct);

        Assert.Equal(
            [
                "https://bakery-a.dev.localhost:7010/signin-oidc",
                "https://bakery-b.dev.localhost:7010/signin-oidc",
            ],
            keycloak.RedirectUris);
        Assert.Equal(
            [
                "https://bakery-a.dev.localhost:7010/signout-callback-oidc",
                "https://bakery-b.dev.localhost:7010/signout-callback-oidc",
            ],
            keycloak.PostLogoutRedirectUris);
        Assert.Equal(2, keycloak.Writes.Count);
        Assert.Equal(1, keycloak.TokenRequests);
    }

    [Fact]
    public async Task KeepsUrisAlreadyOnTheClientAndRepairsAHalfRegisteredSite()
    {
        using var keycloak = new FakeKeycloak();
        var sso = CreateSso(keycloak, out var tokens);
        using var _ = tokens;
        await sso.EnsureRegisteredAsync("bakery-a", Ct);

        // Someone (or a half-finished earlier run) left only the redirect URI of bakery-b on the client.
        var put = Assert.Single(keycloak.Writes);
        var representation = JsonNode.Parse(put.Body)!.AsObject();
        representation["redirectUris"]!.AsArray().Add("https://bakery-b.dev.localhost:7010/signin-oidc");
        using var http = new HttpClient(keycloak);
        using var seed = new HttpRequestMessage(HttpMethod.Put, $"https://kc.test/admin/realms/onebiz/clients/{FakeKeycloak.ClientUuid}")
        {
            Content = JsonContent.Create(representation),
        };
        seed.Headers.Authorization = new("Bearer", "kc-token-1");
        (await http.SendAsync(seed, Ct)).EnsureSuccessStatusCode();

        await sso.EnsureRegisteredAsync("bakery-b", Ct);

        Assert.Equal(
            [
                "https://bakery-a.dev.localhost:7010/signin-oidc",
                "https://bakery-b.dev.localhost:7010/signin-oidc",
            ],
            keycloak.RedirectUris);
        Assert.Equal(
            [
                "https://bakery-a.dev.localhost:7010/signout-callback-oidc",
                "https://bakery-b.dev.localhost:7010/signout-callback-oidc",
            ],
            keycloak.PostLogoutRedirectUris);
    }

    [Fact]
    public async Task RequestsANewTokenAfterA401AndRetriesOnce()
    {
        using var keycloak = new FakeKeycloak();
        var sso = CreateSso(keycloak, out var tokens);
        using var _ = tokens;
        await sso.EnsureRegisteredAsync("bakery-a", Ct);

        keycloak.RevokeTokens();
        await sso.EnsureRegisteredAsync("bakery-b", Ct);

        Assert.Equal(2, keycloak.TokenRequests);
        Assert.Equal("Bearer kc-token-2", keycloak.Writes[^1].Authorization);
        Assert.Contains("https://bakery-b.dev.localhost:7010/signin-oidc", keycloak.RedirectUris);
    }

    [Fact]
    public async Task RepeatsTheWholeReadModifyWriteWhenTheRealmIsReimportedBetweenTheLookupAndTheUpdate()
    {
        using var keycloak = new FakeKeycloak();
        var sso = CreateSso(keycloak, out var tokens);
        using var _ = tokens;
        keycloak.ReimportRealmAfterNextClientLookup();

        await sso.EnsureRegisteredAsync("bakery-a", Ct);

        // The first update went to the old id and got 404; the second round looked the client up again and wrote to the new id.
        Assert.Equal(["https://bakery-a.dev.localhost:7010/signin-oidc"], keycloak.RedirectUris);
        Assert.Equal(["https://bakery-a.dev.localhost:7010/signout-callback-oidc"], keycloak.PostLogoutRedirectUris);
        Assert.Equal(2, keycloak.Writes.Count);
        Assert.Equal(2, keycloak.AdminCalls.Count(c => c.Method == HttpMethod.Get));
        Assert.NotEqual(keycloak.Writes[0].Path, keycloak.Writes[1].Path);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task KeycloakFailureSurfacesAsAProvisioningExceptionWithItsStatusSoTheQueueRetryRulesApply(HttpStatusCode status)
    {
        using var keycloak = new FakeKeycloak();
        var sso = CreateSso(keycloak, out var tokens);
        using var _ = tokens;
        keycloak.FailNextAdminCall(status);

        var failure = await Assert.ThrowsAsync<WebsiteProvisioningException>(() => sso.EnsureRegisteredAsync("bakery-a", Ct));

        Assert.Equal(status, failure.StatusCode);
        Assert.Empty(keycloak.RedirectUris);
    }

    [Fact]
    public async Task MissingSitesClientIsATransientFailureNotAnError4xx()
    {
        using var keycloak = new FakeKeycloak();
        var sso = CreateSso(keycloak, out var tokens);
        using var _ = tokens;
        keycloak.RemoveClient();

        var failure = await Assert.ThrowsAsync<WebsiteProvisioningException>(() => sso.EnsureRegisteredAsync("bakery-a", Ct));

        Assert.Null(failure.StatusCode);
    }

    [Theory]
    [InlineData("https://{slug}.dev.localhost:7010", true)]
    [InlineData("https://{slug}.sites.example.com", true)]
    [InlineData("http://{slug}.localhost:8080/", true)]
    [InlineData("", false)]
    [InlineData("https://dev.localhost:7010", false)]
    [InlineData("https://localhost:7010/{slug}", false)]
    [InlineData("https://{slug}.dev.localhost:7010/sub", false)]
    [InlineData("https://{slug}.dev.localhost:7010?x=1", false)]
    [InlineData("https://user@{slug}.dev.localhost:7010", false)]
    [InlineData("ftp://{slug}.dev.localhost", false)]
    [InlineData("https://x{slug}.dev.localhost:7010", false)]
    [InlineData("https://evil.com/{slug}@", false)]
    public void SitesOriginTemplateMustPutTheSlugInTheLeadingLabelOfTheHost(string template, bool valid)
    {
        Assert.Equal(valid, new SiteSsoOptions { SitesOrigin = template }.IsValid);
    }

    [Theory]
    [InlineData("https://{slug}.dev.localhost:7010", "https://bakery-a.dev.localhost:7010/signin-oidc")]
    [InlineData("https://{slug}.sites.example.com:443", "https://bakery-a.sites.example.com/signin-oidc")]
    [InlineData("HTTPS://{slug}.Dev.Localhost:7010/", "https://bakery-a.dev.localhost:7010/signin-oidc")]
    public void RedirectUriMatchesWhatTheWebsiteSendsFromTheForwardedHost(string template, string expected)
    {
        Assert.Equal(expected, new SiteSsoOptions { SitesOrigin = template }.RedirectUri("bakery-a"));
    }

    [Fact]
    public void RedirectUriRejectsASlugThatCannotBeAHostLabel()
    {
        var options = new SiteSsoOptions { SitesOrigin = "https://{slug}.dev.localhost:7010" };

        Assert.Throws<InvalidOperationException>(() => options.RedirectUri("evil.com/x"));
        Assert.Throws<InvalidOperationException>(() => options.RedirectUri("host"));
    }

    private static KeycloakSiteSso CreateSso(FakeKeycloak keycloak, out KeycloakTokenCache tokens)
    {
        tokens = new KeycloakTokenCache(TimeProvider.System);
        return new KeycloakSiteSso(
            new HttpClient(keycloak, disposeHandler: false),
            tokens,
            Options.Create(new KeycloakProvisionerOptions
            {
                AdminUrl = new Uri("https://kc.test"),
                Realm = "onebiz",
                ClientId = "onebiz-provisioner",
                ClientSecret = "provisioner-secret",
            }),
            Options.Create(new SiteSsoOptions { SitesOrigin = "https://{slug}.dev.localhost:7010" }));
    }
}

/// <summary>The reconciler registers sites with Keycloak under the reconciliation locks; the startup resync heals a realm re-import.</summary>
public sealed class SiteSsoReconciliationTests : IClassFixture<PlatformApiFactory>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PlatformApiFactory _factory;

    public SiteSsoReconciliationTests(PlatformApiFactory factory)
    {
        _factory = factory;
        Reset();
    }

    public void Dispose() => Reset();

    private void Reset()
    {
        _factory.WebsiteSites.Reset();
        _factory.Keycloak.Reset();
        _factory.OnSiteStateReadStarting = null;
    }

    [Fact]
    public async Task ReconcilingARunningSiteRegistersItsUrisBeforeThePutAndADisabledSiteIsNotRegistered()
    {
        var running = await CreateTenantAsync(PlanCatalog.Growth);
        var disabled = await CreateTenantAsync(PlanCatalog.Free);

        await ReconcileAsync(running.Id);
        await ReconcileAsync(disabled.Id);

        Assert.Equal([$"https://{running.Slug}.dev.localhost:7010/signin-oidc"], _factory.Keycloak.RedirectUris);
        Assert.Equal([$"https://{running.Slug}.dev.localhost:7010/signout-callback-oidc"], _factory.Keycloak.PostLogoutRedirectUris);
        Assert.Contains(_factory.WebsiteSites.Puts, p => p.Slug == running.Slug && p.Enabled);
        Assert.Contains(_factory.WebsiteSites.Puts, p => p.Slug == disabled.Slug && !p.Enabled);
    }

    [Fact]
    public async Task ADisabledSiteKeepsItsRegistration()
    {
        var tenant = await CreateTenantAsync(PlanCatalog.Growth);
        await ReconcileAsync(tenant.Id);
        var registered = _factory.Keycloak.RedirectUris;

        await using (var owner = _factory.CreateOwnerContext())
        {
            var subscription = owner.Subscriptions.IgnoreQueryFilters().Single(s => s.TenantId == tenant.Id);
            subscription.PlanCode = PlanCatalog.Free;
            await owner.SaveChangesAsync(Ct);
        }

        await ReconcileAsync(tenant.Id);

        Assert.False(_factory.WebsiteSites.Puts[^1].Enabled);
        Assert.Equal(registered, _factory.Keycloak.RedirectUris);
        Assert.Single(_factory.Keycloak.Writes);
    }

    [Fact]
    public async Task ReconcilingAgainDoesNotRewriteTheClient()
    {
        var tenant = await CreateTenantAsync(PlanCatalog.Pro);

        await ReconcileAsync(tenant.Id);
        await ReconcileAsync(tenant.Id);

        Assert.Single(_factory.Keycloak.Writes);
        Assert.Single(_factory.Keycloak.RedirectUris);
    }

    [Fact]
    public async Task KeycloakFailureStopsTheReconcileBeforeThePutSoTheMessageCanRetry()
    {
        var tenant = await CreateTenantAsync(PlanCatalog.Growth);
        _factory.Keycloak.FailNextAdminCall(HttpStatusCode.ServiceUnavailable);

        var failure = await Assert.ThrowsAsync<WebsiteProvisioningException>(() => ReconcileAsync(tenant.Id));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.DoesNotContain(_factory.WebsiteSites.Puts, p => p.Slug == tenant.Slug);

        // The retry registers and provisions the site.
        await ReconcileAsync(tenant.Id);
        Assert.Contains($"https://{tenant.Slug}.dev.localhost:7010/signin-oidc", _factory.Keycloak.RedirectUris);
        Assert.Contains(_factory.WebsiteSites.Puts, p => p.Slug == tenant.Slug && p.Enabled);
    }

    [Fact]
    public async Task ConcurrentReconcilesOfDifferentSitesSerializeTheClientUpdateAndLoseNoRegistration()
    {
        var tenants = new List<Tenant>();
        for (var i = 0; i < 4; i++)
        {
            tenants.Add(await CreateTenantAsync(PlanCatalog.Growth));
        }

        // Every admin call takes a moment, so without the lock the four read-modify-write cycles interleave and overwrite each other.
        _factory.Keycloak.AdminCallDelay = () => Task.Delay(100, Ct);

        await Task.WhenAll(tenants.Select(t => ReconcileAsync(t.Id)));

        Assert.Equal(1, _factory.Keycloak.MaxConcurrentAdminCalls);
        foreach (var tenant in tenants)
        {
            Assert.Contains($"https://{tenant.Slug}.dev.localhost:7010/signin-oidc", _factory.Keycloak.RedirectUris);
            Assert.Contains($"https://{tenant.Slug}.dev.localhost:7010/signout-callback-oidc", _factory.Keycloak.PostLogoutRedirectUris);
        }

        Assert.Equal(4, _factory.Keycloak.RedirectUris.Length);
    }

    [Fact]
    public async Task StartupResyncRegistersEveryRunningSiteAgainAfterTheRealmWasReimported()
    {
        var resync = _factory.Services.GetRequiredService<SiteResyncService>();
        var tenant = await CreateTenantAsync(PlanCatalog.Growth);

        await resync.ResyncAllAsync(Ct);

        // Seeded bakery-b and the new tenant run; seeded bakery-a (Free) does not.
        var first = _factory.Keycloak.RedirectUris;
        Assert.Contains("https://bakery-b.dev.localhost:7010/signin-oidc", first);
        Assert.Contains($"https://{tenant.Slug}.dev.localhost:7010/signin-oidc", first);
        Assert.DoesNotContain("https://bakery-a.dev.localhost:7010/signin-oidc", first);

        // Keycloak imports the realm file again on every start: the client has no site URIs.
        _factory.Keycloak.ResetRealm();
        Assert.Empty(_factory.Keycloak.RedirectUris);

        await resync.ResyncAllAsync(Ct);

        Assert.Equal(first.Order(), _factory.Keycloak.RedirectUris.Order());
        Assert.Equal(first.Length, _factory.Keycloak.PostLogoutRedirectUris.Length);
    }

    [Fact]
    public async Task StartupResyncRetriesATenantAfterTransientKeycloakFailuresWithoutAnyNewEvent()
    {
        var resync = _factory.Services.GetRequiredService<SiteResyncService>();
        await CreateTenantAsync(PlanCatalog.Growth);
        await resync.ResyncAllAsync(Ct);
        var runningSites = _factory.Keycloak.RedirectUris.Length;
        Assert.True(runningSites >= 2);

        // Two transient failures hit the first tenant of the scan; a retry registers it, a skipped tenant would be missing.
        _factory.Keycloak.ResetRealm();
        _factory.WebsiteSites.Reset();
        _factory.Keycloak.FailNextAdminCall(HttpStatusCode.ServiceUnavailable);
        _factory.Keycloak.FailNextAdminCall(HttpStatusCode.BadGateway);

        await resync.ResyncAllAsync(Ct);

        Assert.Equal(runningSites, _factory.Keycloak.RedirectUris.Length);
        Assert.Equal(runningSites, _factory.Keycloak.PostLogoutRedirectUris.Length);
        Assert.Contains("https://bakery-b.dev.localhost:7010/signin-oidc", _factory.Keycloak.RedirectUris);
        Assert.Contains("https://bakery-b.dev.localhost:7010/signout-callback-oidc", _factory.Keycloak.PostLogoutRedirectUris);
        Assert.Contains(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-b" && p.Enabled);
    }

    [Fact]
    public async Task StartupResyncGivesUpOnATenantAfterTheLastAttemptAndContinuesWithTheNext()
    {
        var resync = _factory.Services.GetRequiredService<SiteResyncService>();
        await CreateTenantAsync(PlanCatalog.Growth);
        await resync.ResyncAllAsync(Ct);
        var runningSites = _factory.Keycloak.RedirectUris.Length;
        Assert.True(runningSites >= 2);

        // More failures than attempts: the first tenant is given up on, every other one is still reconciled.
        _factory.Keycloak.ResetRealm();
        for (var i = 0; i < 4; i++)
        {
            _factory.Keycloak.FailNextAdminCall(HttpStatusCode.ServiceUnavailable);
        }

        await resync.ResyncAllAsync(Ct);

        Assert.Equal(runningSites - 1, _factory.Keycloak.RedirectUris.Length);
    }

    [Fact]
    public async Task KeycloakIsConfiguredWithTheSiteOriginTemplateAndTheSharedClient()
    {
        var options = _factory.Services.GetRequiredService<IOptions<SiteSsoOptions>>().Value;

        Assert.Equal("https://{slug}.dev.localhost:7010", options.SitesOrigin);
        Assert.Equal("onebiz-sites", options.SitesClientId);
        await Task.CompletedTask;
    }

    private async Task ReconcileAsync(Guid tenantId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISiteReconciler>().ReconcileAsync(tenantId, Ct);
    }

    private async Task<Tenant> CreateTenantAsync(string planCode)
    {
        var slug = "sso-" + Guid.NewGuid().ToString("N")[..8];
        var tenant = new Tenant { Slug = slug, Name = $"Tenant {slug}", CreatedAt = PlatformApiFactory.Now };
        tenant.Subscriptions.Add(new Subscription { PlanCode = planCode, StartedAt = PlatformApiFactory.Now });
        await using var owner = _factory.CreateOwnerContext();
        owner.Tenants.Add(tenant);
        await owner.SaveChangesAsync(Ct);
        return tenant;
    }
}
