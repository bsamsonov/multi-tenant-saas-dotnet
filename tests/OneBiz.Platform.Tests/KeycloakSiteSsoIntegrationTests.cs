using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Configurations;
using Microsoft.Extensions.Options;
using OneBiz.Platform.Provisioning;
using OneBiz.Platform.Websites;

namespace OneBiz.Platform.Tests;

/// <summary>
/// The admin API calls of <see cref="KeycloakSiteSso"/> against a real Keycloak that imported the realm file of the repository:
/// the provisioner's service account may manage the sites client, the client starts without site URIs, and Keycloak accepts a
/// site's redirect URI at its authorization endpoint only after the platform registered it.
/// </summary>
public sealed class KeycloakSiteSsoIntegrationTests : IAsyncLifetime
{
    private const string Image = "quay.io/keycloak/keycloak:26.8";
    private const string ProvisionerSecret = "provisioner-it-secret";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IContainer? _keycloak;

    private Uri BaseUri => new($"http://{_keycloak!.Hostname}:{_keycloak.GetMappedPublicPort(8080)}");

    public async ValueTask InitializeAsync()
    {
        var realmFile = FindRealmFile();
        _keycloak = new ContainerBuilder(Image)
            .WithCommand("start-dev", "--import-realm")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", "admin")
            .WithEnvironment("ONEBIZ_GATEWAY_CLIENT_SECRET", "gateway-it-secret")
            .WithEnvironment("ONEBIZ_PROVISIONER_CLIENT_SECRET", ProvisionerSecret)
            .WithEnvironment("ONEBIZ_SITE_PROVISIONER_CLIENT_SECRET", "site-provisioner-it-secret")
            .WithEnvironment("ONEBIZ_SITES_CLIENT_SECRET", "sites-it-secret")
            .WithEnvironment("ONEBIZ_GATEWAY_URL", "https://localhost:7008")
            .WithEnvironment("ONEBIZ_GATEWAY_BACKCHANNEL_URL", "http://gateway:8080")
            .WithBindMount(realmFile, "/opt/keycloak/data/import/onebiz-realm.json", AccessMode.ReadOnly)
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(
                request => request.ForPort(8080).ForPath("/realms/onebiz/.well-known/openid-configuration"),
                strategy => strategy.WithTimeout(TimeSpan.FromMinutes(3))))
            .Build();
        await _keycloak.StartAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_keycloak is not null)
        {
            await _keycloak.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProvisionerRegistersSiteUrisThatKeycloakThenAcceptsAndKeepsTheClientSecret()
    {
        using var http = new HttpClient { BaseAddress = BaseUri };
        using var tokens = new KeycloakTokenCache(TimeProvider.System);
        var sso = new KeycloakSiteSso(
            http,
            tokens,
            Options.Create(new KeycloakProvisionerOptions
            {
                AdminUrl = BaseUri,
                Realm = "onebiz",
                ClientId = "onebiz-provisioner",
                ClientSecret = ProvisionerSecret,
            }),
            Options.Create(new SiteSsoOptions { SitesOrigin = "https://{slug}.dev.localhost:7010" }));

        // The realm import leaves the sites client without any site URI: Keycloak refuses a site's redirect URI.
        Assert.False(await AuthorizationAcceptsAsync(http, "https://bakery-a.dev.localhost:7010/signin-oidc"));

        // Admin console token of the realm master, only to read the sites client's secret before and after.
        var adminToken = await MasterTokenAsync(http);
        var secretBefore = await ReadSecretAsync(http, adminToken);

        await sso.EnsureRegisteredAsync("bakery-a", Ct);
        await sso.EnsureRegisteredAsync("bakery-a", Ct);
        await sso.EnsureRegisteredAsync("bakery-b", Ct);

        var client = await ReadClientAsync(http, adminToken);
        Assert.Equal(
            [
                "https://bakery-a.dev.localhost:7010/signin-oidc",
                "https://bakery-b.dev.localhost:7010/signin-oidc",
            ],
            client["redirectUris"]!.AsArray().Select(n => n!.GetValue<string>()).Order());
        Assert.Equal(
            [
                "https://bakery-a.dev.localhost:7010/signout-callback-oidc",
                "https://bakery-b.dev.localhost:7010/signout-callback-oidc",
            ],
            client["attributes"]![KeycloakSiteSso.PostLogoutAttribute]!.GetValue<string>()
                .Split(KeycloakSiteSso.PostLogoutSeparator).Order());
        Assert.Equal("S256", client["attributes"]!["pkce.code.challenge.method"]!.GetValue<string>());
        Assert.Equal(secretBefore, await ReadSecretAsync(http, adminToken));

        Assert.True(await AuthorizationAcceptsAsync(http, "https://bakery-a.dev.localhost:7010/signin-oidc"));
        Assert.True(await AuthorizationAcceptsAsync(http, "https://bakery-b.dev.localhost:7010/signin-oidc"));
        Assert.False(await AuthorizationAcceptsAsync(http, "https://bakery-c.dev.localhost:7010/signin-oidc"));
        Assert.False(await AuthorizationAcceptsAsync(http, "https://bakery-a.dev.localhost:7010/other"));
    }

    private static async Task<bool> AuthorizationAcceptsAsync(HttpClient http, string redirectUri)
    {
        var query = $"client_id=onebiz-sites&response_type=code&scope=openid&redirect_uri={Uri.EscapeDataString(redirectUri)}"
            + "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256&state=s";
        using var response = await http.GetAsync($"/realms/onebiz/protocol/openid-connect/auth?{query}", Ct);
        return response.StatusCode == HttpStatusCode.OK;
    }

    private static async Task<string> MasterTokenAsync(HttpClient http)
    {
        using var response = await http.PostAsync(
            "/realms/master/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = "admin",
                ["password"] = "admin",
            }),
            Ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonObject>(Ct);
        return json!["access_token"]!.GetValue<string>();
    }

    private static async Task<JsonObject> ReadClientAsync(HttpClient http, string adminToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/realms/onebiz/clients?clientId=onebiz-sites");
        request.Headers.Authorization = new("Bearer", adminToken);
        using var response = await http.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonArray>(Ct))!.Single()!.AsObject();
    }

    private static async Task<string> ReadSecretAsync(HttpClient http, string adminToken)
    {
        var id = (await ReadClientAsync(http, adminToken))["id"]!.GetValue<string>();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/admin/realms/onebiz/clients/{id}/client-secret");
        request.Headers.Authorization = new("Bearer", adminToken);
        using var response = await http.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!["value"]!.GetValue<string>();
    }

    private static string FindRealmFile()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "infra", "keycloak", "onebiz-realm.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("infra/keycloak/onebiz-realm.json was not found above the test output directory.");
    }
}
