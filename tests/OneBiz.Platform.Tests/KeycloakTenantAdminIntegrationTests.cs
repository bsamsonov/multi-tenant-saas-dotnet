using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using OneBiz.Contracts;
using OneBiz.Platform.Provisioning;

namespace OneBiz.Platform.Tests;

/// <summary>
/// The tenant-admin role per organization, against the pinned Keycloak that imported the real realm file: what the realm
/// import grants (alice, bob, carol), what the gateway and sites clients put into their access tokens, and what the admin
/// API calls of <see cref="KeycloakOrganizations.AddAdminAsync"/> do. The tokens are the ones Keycloak would issue
/// (admin REST API "evaluate scopes"), read through <see cref="TenantRoles"/> like the services do.
/// </summary>
[Collection(KeycloakRealmCollectionDefinition.Name)]
public sealed class KeycloakTenantAdminIntegrationTests(KeycloakRealmFixture keycloak)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> ClientsThatCarryOrganizationRoles => ["onebiz-gateway", "onebiz-sites"];

    [Theory]
    [MemberData(nameof(ClientsThatCarryOrganizationRoles))]
    public async Task ImportedUsersHaveTheRoleOnlyInTheOrganizationsWhoseAdminsGroupTheyBelongTo(string clientId)
    {
        using var http = new HttpClient { BaseAddress = keycloak.BaseUri };
        var adminToken = await KeycloakRealmFixture.MasterTokenAsync(http);
        var client = await KeycloakRealmFixture.ClientIdAsync(http, adminToken, clientId);

        var alice = await KeycloakRealmFixture.ExampleAccessTokenAsync(http, adminToken, client, KeycloakRealmFixture.AliceId);
        var bob = await KeycloakRealmFixture.ExampleAccessTokenAsync(http, adminToken, client, KeycloakRealmFixture.BobId);
        var carol = await KeycloakRealmFixture.ExampleAccessTokenAsync(http, adminToken, client, KeycloakRealmFixture.CarolId);

        // alice: admin of both bakeries, through the admins group of each.
        Assert.Equal(["bakery-a", "bakery-b"], Organizations(alice).Order());
        Assert.True(TenantRoles.HasRole(alice.GetProperty("organization"), "bakery-a", TenantRoles.TenantAdmin));
        Assert.True(TenantRoles.HasRole(alice.GetProperty("organization"), "bakery-b", TenantRoles.TenantAdmin));

        // bob: plain member of bakery-a.
        Assert.Equal(["bakery-a"], Organizations(bob));
        Assert.False(TenantRoles.HasRole(bob.GetProperty("organization"), "bakery-a", TenantRoles.TenantAdmin));
        Assert.False(TenantRoles.HasRole(bob.GetProperty("organization"), "bakery-b", TenantRoles.TenantAdmin));

        // carol: plain member of bakery-a, admin of bakery-b: the role does not follow her into bakery-a.
        Assert.Equal(["bakery-a", "bakery-b"], Organizations(carol).Order());
        Assert.False(TenantRoles.HasRole(carol.GetProperty("organization"), "bakery-a", TenantRoles.TenantAdmin));
        Assert.True(TenantRoles.HasRole(carol.GetProperty("organization"), "bakery-b", TenantRoles.TenantAdmin));

        // The role is granted by the groups only: nobody carries it as a direct realm role, so the top-level claim is empty of it.
        foreach (var token in new[] { alice, bob, carol })
        {
            Assert.DoesNotContain("tenant-admin", TopLevelRealmRoles(token));
        }
    }

    [Theory]
    [MemberData(nameof(ClientsThatCarryOrganizationRoles))]
    public async Task IdTokenStillListsEveryOrganizationAsAnArrayOfAliases(string clientId)
    {
        using var http = new HttpClient { BaseAddress = keycloak.BaseUri };
        var adminToken = await KeycloakRealmFixture.MasterTokenAsync(http);
        var client = await KeycloakRealmFixture.ClientIdAsync(http, adminToken, clientId);

        var carol = await KeycloakRealmFixture.ExampleIdTokenAsync(http, adminToken, client, KeycloakRealmFixture.CarolId);

        Assert.Equal(
            ["bakery-a", "bakery-b"],
            carol.GetProperty("organization").EnumerateArray().Select(alias => alias.GetString()).Order());
    }

    [Fact]
    public async Task ImportedUsersHaveNoDirectRealmRole()
    {
        using var http = new HttpClient { BaseAddress = keycloak.BaseUri };
        var adminToken = await KeycloakRealmFixture.MasterTokenAsync(http);

        foreach (var userId in new[] { KeycloakRealmFixture.AliceId, KeycloakRealmFixture.BobId, KeycloakRealmFixture.CarolId })
        {
            using var request = KeycloakRealmFixture.AdminRequest(
                HttpMethod.Get, $"/admin/realms/onebiz/users/{userId}/role-mappings/realm", adminToken);
            using var response = await http.SendAsync(request, Ct);
            response.EnsureSuccessStatusCode();
            var roles = await response.Content.ReadFromJsonAsync<JsonArray>(Ct);
            Assert.DoesNotContain(roles!, role => role?["name"]?.GetValue<string>() == "tenant-admin");
        }
    }

    [Fact]
    public async Task SignupAdminCallsMakeTheCreatorAdminOfTheNewOrganizationOnly()
    {
        using var http = new HttpClient { BaseAddress = keycloak.BaseUri };
        using var tokens = new KeycloakTokenCache(TimeProvider.System);
        var organizations = new KeycloakOrganizations(http, tokens, Options.Create(new KeycloakProvisionerOptions
        {
            AdminUrl = keycloak.BaseUri,
            Realm = "onebiz",
            ClientId = "onebiz-provisioner",
            ClientSecret = KeycloakRealmFixture.ProvisionerSecret,
        }));
        var slug = "it-" + Guid.NewGuid().ToString("N")[..10];
        var adminToken = await KeycloakRealmFixture.MasterTokenAsync(http);
        var gateway = await KeycloakRealmFixture.ClientIdAsync(http, adminToken, "onebiz-gateway");

        // bob is a plain member of bakery-a and founds a new business.
        var organizationId = await organizations.CreateAsync(slug, "Integration Test Bakery", Ct);
        await organizations.AddAdminAsync(organizationId, KeycloakRealmFixture.BobId, Ct);

        var bob = await KeycloakRealmFixture.ExampleAccessTokenAsync(http, adminToken, gateway, KeycloakRealmFixture.BobId);
        Assert.Equal(["bakery-a", slug], Organizations(bob).Order(StringComparer.Ordinal));
        Assert.True(TenantRoles.HasRole(bob.GetProperty("organization"), slug, TenantRoles.TenantAdmin));
        Assert.False(TenantRoles.HasRole(bob.GetProperty("organization"), "bakery-a", TenantRoles.TenantAdmin));
        Assert.DoesNotContain("tenant-admin", TopLevelRealmRoles(bob));

        // Nobody else gained anything: carol, a member of other organizations, has no entry for the new one.
        var carol = await KeycloakRealmFixture.ExampleAccessTokenAsync(http, adminToken, gateway, KeycloakRealmFixture.CarolId);
        Assert.DoesNotContain(slug, Organizations(carol));

        // The contract the client relies on, checked on the real server: the group exists once, and
        // a repeated PUT is 409, a PUT for a user who is not an organization member is 400 (hence member first), the role is mapped.
        var groups = await GetJsonAsync<JsonArray>(http, adminToken, $"/admin/realms/onebiz/organizations/{organizationId}/groups");
        var group = Assert.Single(groups!);
        var groupId = group!["id"]!.GetValue<string>();
        Assert.Equal("admins", group["name"]!.GetValue<string>());
        var mapped = await GetJsonAsync<JsonArray>(
            http, adminToken, $"/admin/realms/onebiz/organizations/{organizationId}/groups/{groupId}/role-mappings/realm");
        Assert.Contains(mapped!, role => role?["name"]?.GetValue<string>() == "tenant-admin");

        var provisionerToken = await ProvisionerTokenAsync(http);
        using var repeated = KeycloakRealmFixture.AdminRequest(
            HttpMethod.Put,
            $"/admin/realms/onebiz/organizations/{organizationId}/groups/{groupId}/members/{KeycloakRealmFixture.BobId}",
            provisionerToken);
        using var repeatedResponse = await http.SendAsync(repeated, Ct);
        Assert.Equal(HttpStatusCode.Conflict, repeatedResponse.StatusCode);

        using var outsider = KeycloakRealmFixture.AdminRequest(
            HttpMethod.Put,
            $"/admin/realms/onebiz/organizations/{organizationId}/groups/{groupId}/members/{KeycloakRealmFixture.AliceId}",
            provisionerToken);
        using var outsiderResponse = await http.SendAsync(outsider, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, outsiderResponse.StatusCode);

        // Compensation: deleting the organization removes its groups, and the role with them.
        await organizations.DeleteAsync(organizationId, Ct);
        var after = await KeycloakRealmFixture.ExampleAccessTokenAsync(http, adminToken, gateway, KeycloakRealmFixture.BobId);
        Assert.DoesNotContain(slug, Organizations(after));
        await organizations.DeleteAsync(organizationId, Ct);
    }

    private static string[] Organizations(JsonElement accessToken) =>
        accessToken.TryGetProperty("organization", out var organizations) && organizations.ValueKind == JsonValueKind.Object
            ? [.. organizations.EnumerateObject().Select(property => property.Name)]
            : [];

    private static string[] TopLevelRealmRoles(JsonElement accessToken) =>
        accessToken.TryGetProperty("realm_access", out var access) && access.TryGetProperty("roles", out var roles)
            ? [.. roles.EnumerateArray().Select(role => role.GetString()!)]
            : [];

    private static async Task<T?> GetJsonAsync<T>(HttpClient http, string token, string path)
    {
        using var request = KeycloakRealmFixture.AdminRequest(HttpMethod.Get, path, token);
        using var response = await http.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(Ct);
    }

    private static async Task<string> ProvisionerTokenAsync(HttpClient http)
    {
        using var response = await http.PostAsync(
            "/realms/onebiz/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = "onebiz-provisioner",
                ["client_secret"] = KeycloakRealmFixture.ProvisionerSecret,
            }),
            Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonObject>(Ct))!["access_token"]!.GetValue<string>();
    }
}
