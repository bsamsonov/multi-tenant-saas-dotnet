using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace OneBiz.Platform.Tests;

/// <summary>One Keycloak that imported the REAL <c>infra/keycloak/onebiz-realm.json</c>, shared by the Keycloak integration tests.</summary>
public sealed class KeycloakRealmFixture : IAsyncLifetime
{
    // The image tag the Keycloak integration tests have always used; they check the admin API contract of exactly this version.
    private const string Image = "quay.io/keycloak/keycloak:26.8";
    public const string ProvisionerSecret = "provisioner-it-secret";
    public const string GatewaySecret = "gateway-it-secret";
    public const string SitesSecret = "sites-it-secret";

    // Fixed ids of the demo users in the realm file.
    public const string AliceId = "11111111-1111-4111-8111-111111111111";
    public const string BobId = "22222222-2222-4222-8222-222222222222";
    public const string CarolId = "33333333-3333-4333-8333-333333333333";

    private IContainer? _keycloak;

    public Uri BaseUri => new($"http://{_keycloak!.Hostname}:{_keycloak.GetMappedPublicPort(8080)}");

    public async ValueTask InitializeAsync()
    {
        var realmFile = FindRealmFile();
        _keycloak = new ContainerBuilder(Image)
            .WithCommand("start-dev", "--import-realm")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", "admin")
            .WithEnvironment("ONEBIZ_GATEWAY_CLIENT_SECRET", GatewaySecret)
            .WithEnvironment("ONEBIZ_PROVISIONER_CLIENT_SECRET", ProvisionerSecret)
            .WithEnvironment("ONEBIZ_SITE_PROVISIONER_CLIENT_SECRET", "site-provisioner-it-secret")
            .WithEnvironment("ONEBIZ_SITES_CLIENT_SECRET", SitesSecret)
            .WithEnvironment("ONEBIZ_GATEWAY_URL", "https://localhost:7008")
            .WithEnvironment("ONEBIZ_GATEWAY_BACKCHANNEL_URL", "http://gateway:8080")
            .WithBindMount(realmFile, "/opt/keycloak/data/import/onebiz-realm.json", AccessMode.ReadOnly)
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(
                request => request.ForPort(8080).ForPath("/realms/onebiz/.well-known/openid-configuration"),
                strategy => strategy.WithTimeout(TimeSpan.FromMinutes(3))))
            .Build();
        await _keycloak.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_keycloak is not null)
        {
            await _keycloak.DisposeAsync();
        }
    }

    /// <summary>Admin console token of the master realm.</summary>
    public static async Task<string> MasterTokenAsync(HttpClient http)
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
            TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken);
        return json!["access_token"]!.GetValue<string>();
    }

    /// <summary>The internal id of a client of the realm.</summary>
    public static async Task<string> ClientIdAsync(HttpClient http, string adminToken, string clientId)
    {
        using var request = AdminRequest(HttpMethod.Get, $"/admin/realms/onebiz/clients?clientId={Uri.EscapeDataString(clientId)}", adminToken);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var clients = await response.Content.ReadFromJsonAsync<JsonArray>(TestContext.Current.CancellationToken);
        return clients!.Single()!["id"]!.GetValue<string>();
    }

    /// <summary>
    /// The access token Keycloak would issue to the user for the client with the scopes <c>openid organization:*</c>
    /// (admin REST API "evaluate scopes"), as a JSON object of its claims.
    /// </summary>
    public static Task<JsonElement> ExampleAccessTokenAsync(HttpClient http, string adminToken, string clientUuid, string userId) =>
        ExampleTokenAsync(http, adminToken, clientUuid, userId, "generate-example-access-token");

    /// <summary>The ID token for the same request: the gateway builds the session's tenant list from it.</summary>
    public static Task<JsonElement> ExampleIdTokenAsync(HttpClient http, string adminToken, string clientUuid, string userId) =>
        ExampleTokenAsync(http, adminToken, clientUuid, userId, "generate-example-id-token");

    private static async Task<JsonElement> ExampleTokenAsync(
        HttpClient http, string adminToken, string clientUuid, string userId, string endpoint)
    {
        var scope = Uri.EscapeDataString("openid organization:*");
        using var request = AdminRequest(
            HttpMethod.Get,
            $"/admin/realms/onebiz/clients/{clientUuid}/evaluate-scopes/{endpoint}?scope={scope}&userId={userId}",
            adminToken);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).Clone();
    }

    public static HttpRequestMessage AdminRequest(HttpMethod method, string path, string adminToken)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", adminToken);
        return request;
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

[CollectionDefinition(Name)]
public sealed class KeycloakRealmCollectionDefinition : ICollectionFixture<KeycloakRealmFixture>
{
    public const string Name = "keycloak-realm";
}
