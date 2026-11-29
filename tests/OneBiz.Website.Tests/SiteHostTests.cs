using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Contracts;
using OrchardCore.ContentManagement;
using OrchardCore.Autoroute.Models;
using OrchardCore.Environment.Shell;
using OrchardCore.Environment.Shell.Models;
using OrchardCore.Title.Models;
using OrchardCore.Users;
using OrchardCore.Users.Models;
using Microsoft.AspNetCore.Identity;

namespace OneBiz.Website.Tests;

/// <summary>
/// Every site is an Orchard tenant bound to its own host <c>{slug}.dev.localhost</c> with an empty URL prefix, so each site is
/// its own browser origin. These tests also pin the Orchard Core 3.0.1 host matching the design relies on.
/// </summary>
public sealed class SiteHostTests(SiteProvisioningFixture fixture) : IClassFixture<SiteProvisioningFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Url(string slug, string path) => SiteProvisioningFixture.SiteUrl(slug, path);

    [Fact]
    public async Task SiteIsServedOnItsOwnHostOnlyAndOtherHostsAndTheOldPrefixAre404()
    {
        await PutAsync("host-alpha", "Host Alpha", enabled: true);
        await PutAsync("host-beta", "Host Beta", enabled: true);
        using var anonymous = fixture.CreateAnonymousClient();

        var alpha = await GetBodyAsync(anonymous, Url("host-alpha", "/"));
        var beta = await GetBodyAsync(anonymous, Url("host-beta", "/"));
        Assert.Equal(HttpStatusCode.OK, alpha.Status);
        Assert.Contains("Host Alpha", alpha.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Host Beta", alpha.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, beta.Status);
        Assert.Contains("Host Beta", beta.Body, StringComparison.Ordinal);

        // The old prefix URL, a host nobody owns, the bare host and a prefix on the site's own host are no site.
        foreach (var url in new[]
        {
            "https://localhost:7010/host-alpha/",
            "https://localhost:7010/host-alpha/admin",
            "https://unknown-site.dev.localhost:7010/",
            "https://dev.localhost:7010/",
            "https://localhost:7010/",
            Url("host-alpha", "/host-alpha/"),
            "https://host-alpha.evil.example:7010/",
            "https://host-alpha.dev.localhost.evil.example:7010/",
        })
        {
            using var response = await anonymous.GetAsync(url, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{url} answered {(int)response.StatusCode}.");
        }
    }

    [Fact]
    public async Task ShellSettingsCarryTheHostAnEmptyPrefixAndTheSlug()
    {
        await PutAsync("host-settings", "Host Settings", enabled: true);

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        Assert.True(shellHost.TryGetSettings("host_settings", out var settings));
        Assert.Equal("host-settings.dev.localhost", settings.RequestUrlHost);
        Assert.True(string.IsNullOrEmpty(settings.RequestUrlPrefix));
        Assert.Equal("host-settings", settings[SiteHosts.SlugSettingKey]);
    }

    [Fact]
    public async Task DefaultTenantStaysOnTheHostPrefixAndIsNotReachableOnASiteHost()
    {
        await PutAsync("host-default", "Host Default", enabled: true);
        using var authed = fixture.CreateAuthenticatedClient();

        // Directly (the way the platform reaches it) the provisioning API answers under /host.
        using var direct = await authed.GetAsync("https://localhost:7010/host/api/onebiz/sites/host-default", Ct);
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);

        // The site's own host does not expose the Default tenant's API: the site tenant has no such endpoint.
        using var onSiteHost = await authed.GetAsync(Url("host-default", "/host/api/onebiz/sites/host-default"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, onSiteHost.StatusCode);
        using var onSiteHostApi = await authed.GetAsync(Url("host-default", "/api/onebiz/sites/host-default"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, onSiteHostApi.StatusCode);
    }

    [Fact]
    public async Task SiteIsReachableWithAndWithoutThePortAndRegardlessOfHostCase()
    {
        await PutAsync("host-ports", "Host Ports", enabled: true);
        using var anonymous = fixture.CreateAnonymousClient();

        foreach (var authority in new[] { "host-ports.dev.localhost:7010", "host-ports.dev.localhost", "host-ports.dev.localhost:8443", "HOST-PORTS.Dev.Localhost:7010" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://localhost:7010/");
            request.Headers.Host = authority;
            using var response = await anonymous.SendAsync(request, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{authority} answered {(int)response.StatusCode}.");
            Assert.Contains("Host Ports", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OrchardMatchesHostsWithOrWithoutPortSeveralHostsAndTheDefaultTenantWithoutHost()
    {
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var table = fixture.Factory.Services.GetRequiredService<IRunningShellTable>();
        var manager = fixture.Factory.Services.GetRequiredService<IShellSettingsManager>();

        var multi = manager.CreateDefaultSettings();
        multi.Name = "match_multi";
        multi.RequestUrlHost = "multi-one.dev.localhost,multi-two.dev.localhost";
        multi.RequestUrlPrefix = string.Empty;
        multi.AsUninitialized();
        await shellHost.UpdateShellSettingsAsync(multi);

        var withPort = manager.CreateDefaultSettings();
        withPort.Name = "match_port";
        withPort.RequestUrlHost = "with-port.dev.localhost:7010";
        withPort.RequestUrlPrefix = string.Empty;
        withPort.AsUninitialized();
        await shellHost.UpdateShellSettingsAsync(withPort);

        // A host in the settings matches the request host with any port, or without one; hosts are case-insensitive.
        Assert.Equal("match_multi", Match("multi-one.dev.localhost", 7010, "/")?.Name);
        Assert.Equal("match_multi", Match("multi-one.dev.localhost", null, "/")?.Name);
        Assert.Equal("match_multi", Match("MULTI-ONE.dev.localhost", 9999, "/some/path")?.Name);
        Assert.Equal("match_multi", Match("multi-two.dev.localhost", 7010, "/")?.Name);
        Assert.Null(Match("multi-three.dev.localhost", 7010, "/"));
        Assert.Null(Match("dev.localhost", 7010, "/"));

        // A host with a port in the settings matches that port only.
        Assert.Equal("match_port", Match("with-port.dev.localhost", 7010, "/")?.Name);
        Assert.Null(Match("with-port.dev.localhost", 8080, "/"));

        // The Default tenant has no host and the prefix "host": it answers on any host, below /host only.
        Assert.Equal(ShellSettings.DefaultShellName, Match("localhost", 7010, "/host/api")?.Name);
        // A host-bound shell wins on its own host, so /host there is that site's path, never the Default tenant.
        Assert.Equal("match_multi", Match("multi-one.dev.localhost", 7010, "/host/x")?.Name);
        Assert.Null(Match("localhost", 7010, "/"));
        Assert.Null(Match("localhost", 7010, "/multi-one"));

        ShellSettings? Match(string host, int? port, string path) =>
            table.Match(port is null ? new HostString(host) : new HostString(host, port.Value), path, fallbackToDefault: false);
    }

    [Fact]
    public async Task PutMovesAShellCreatedWithAUrlPrefixToItsHostAndKeepsItsData()
    {
        const string slug = "host-legacy";
        const string shellName = "host_legacy";
        await PutAsync(slug, "Host Legacy", enabled: true);
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();

        // Content and a user that the move must not touch.
        var scope = await shellHost.GetScopeAsync(shellName);
        await scope.UsingAsync(async tenant =>
        {
            var contentManager = tenant.ServiceProvider.GetRequiredService<IContentManager>();
            var page = await contentManager.NewAsync("Page");
            page.DisplayText = "Kept page";
            page.Alter<TitlePart>(part => part.Title = "Kept page");
            page.Alter<AutoroutePart>(part => part.Path = "kept-page");
            await contentManager.CreateAsync(page, VersionOptions.Published);
        });

        // Make it look like a site created before sites had their own host: the slug as URL prefix, no host, no stored slug.
        Assert.True(shellHost.TryGetSettings(shellName, out var settings));
        var tablePrefix = settings["TablePrefix"];
        var secret = settings["Secret"];
        settings.RequestUrlHost = string.Empty;
        settings.RequestUrlPrefix = slug;
        settings[SiteHosts.SlugSettingKey] = null;
        await shellHost.UpdateShellSettingsAsync(settings);

        using var anonymous = fixture.CreateAnonymousClient();
        // A prefix-only shell is no longer served on any host: it would share an origin with other such shells.
        Assert.Equal(HttpStatusCode.NotFound, (await GetBodyAsync(anonymous, $"https://localhost:7010/{slug}/kept-page")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetBodyAsync(anonymous, Url(slug, "/kept-page"))).Status);

        // The next provisioning PUT moves the shell.
        var response = await PutAsync(slug, "Host Legacy", enabled: true);
        Assert.False(response.GetProperty("created").GetBoolean());
        Assert.Equal("running", response.GetProperty("state").GetString());

        Assert.True(shellHost.TryGetSettings(shellName, out var moved));
        Assert.Equal($"{slug}.dev.localhost", moved.RequestUrlHost);
        Assert.True(string.IsNullOrEmpty(moved.RequestUrlPrefix));
        Assert.Equal(slug, moved[SiteHosts.SlugSettingKey]);
        Assert.Equal(tablePrefix, moved["TablePrefix"]);
        Assert.Equal(secret, moved["Secret"]);
        Assert.True(moved.IsRunning());

        var served = await GetBodyAsync(anonymous, Url(slug, "/kept-page"));
        Assert.Equal(HttpStatusCode.OK, served.Status);
        Assert.Contains("Kept page", served.Body, StringComparison.Ordinal);
        var home = await GetBodyAsync(anonymous, Url(slug, "/"));
        Assert.Equal(HttpStatusCode.OK, home.Status);
        Assert.Contains("Host Legacy", home.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await GetBodyAsync(anonymous, $"https://localhost:7010/{slug}/kept-page")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetBodyAsync(anonymous, Url(slug, $"/{slug}/kept-page"))).Status);

        // Data untouched: the admin user created by the setup is still there.
        var after = await shellHost.GetScopeAsync(shellName);
        await after.UsingAsync(async tenant =>
        {
            var users = tenant.ServiceProvider.GetRequiredService<UserManager<IUser>>();
            Assert.NotNull(await users.FindByNameAsync("site-admin"));
        });

        // A second PUT changes nothing.
        await PutAsync(slug, "Host Legacy", enabled: true);
        Assert.True(shellHost.TryGetSettings(shellName, out var again));
        Assert.Equal($"{slug}.dev.localhost", again.RequestUrlHost);
    }

    [Fact]
    public async Task PrefixOnlyShellsAreNotServedOnAnyHostWhileAMigratedShellIsServedOnItsHost()
    {
        const string legacyA = "host-prefix-a";
        const string legacyB = "host-prefix-b";
        const string migrated = "host-prefix-ok";
        await PutAsync(legacyA, "Prefix A", enabled: true);
        await PutAsync(legacyB, "Prefix B", enabled: true);
        await PutAsync(migrated, "Prefix Migrated", enabled: true);
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        foreach (var slug in new[] { legacyA, legacyB })
        {
            Assert.True(shellHost.TryGetSettings(slug.Replace('-', '_'), out var settings));
            settings.RequestUrlHost = string.Empty;
            settings.RequestUrlPrefix = slug;
            settings[SiteHosts.SlugSettingKey] = null;
            await shellHost.UpdateShellSettingsAsync(settings);
            Assert.True(settings.IsRunning());
        }

        using var anonymous = fixture.CreateAnonymousClient();

        // Two running prefix shells on one unclaimed host would be two tenants on one origin.
        foreach (var url in new[]
        {
            $"https://unused.dev.localhost:7010/{legacyA}/",
            $"https://unused.dev.localhost:7010/{legacyB}/",
            $"https://{migrated}.dev.localhost:7010/{legacyA}/",
            $"https://localhost:7010/{legacyA}/",
            $"https://localhost:7010/{legacyB}/",
        })
        {
            using var response = await anonymous.GetAsync(url, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{url} answered {(int)response.StatusCode}.");
        }

        var served = await GetBodyAsync(anonymous, Url(migrated, "/"));
        Assert.Equal(HttpStatusCode.OK, served.Status);
        Assert.Contains("Prefix Migrated", served.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PutMovesADisabledShellToItsHostWithoutEnablingIt()
    {
        const string slug = "host-legacy-off";
        const string shellName = "host_legacy_off";
        await PutAsync(slug, "Host Legacy Off", enabled: true);
        await PutAsync(slug, "Host Legacy Off", enabled: false);
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        Assert.True(shellHost.TryGetSettings(shellName, out var settings));
        Assert.True(settings.IsDisabled());
        settings.RequestUrlHost = string.Empty;
        settings.RequestUrlPrefix = slug;
        settings[SiteHosts.SlugSettingKey] = null;
        await shellHost.UpdateShellSettingsAsync(settings);

        var disabled = await PutAsync(slug, "Host Legacy Off", enabled: false);

        Assert.Equal("disabled", disabled.GetProperty("state").GetString());
        Assert.True(shellHost.TryGetSettings(shellName, out var moved));
        Assert.Equal($"{slug}.dev.localhost", moved.RequestUrlHost);
        Assert.True(string.IsNullOrEmpty(moved.RequestUrlPrefix));
        Assert.True(moved.IsDisabled());

        using var anonymous = fixture.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.NotFound, (await GetBodyAsync(anonymous, Url(slug, "/"))).Status);

        await PutAsync(slug, "Host Legacy Off", enabled: true);
        var home = await GetBodyAsync(anonymous, Url(slug, "/"));
        Assert.Equal(HttpStatusCode.OK, home.Status);
        Assert.Contains("Host Legacy Off", home.Body, StringComparison.Ordinal);
    }

    private async Task<JsonElement> PutAsync(string slug, string name, bool enabled)
    {
        using var authed = fixture.CreateAuthenticatedClient();
        using var response = await authed.PutAsJsonAsync(
            $"/host/api/onebiz/sites/{slug}", new { name, enabled, commerce = (object?)null }, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"PUT '{slug}' answered {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetBodyAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }
}
