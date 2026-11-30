using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using OneBiz.Contracts;

namespace OneBiz.Platform.Provisioning;

/// <summary>
/// Keycloak Admin REST API client for organizations, authenticated as the service account of the confidential
/// client <c>onebiz-provisioner</c> (client credentials grant). Keycloak enforces unique organization names, so the
/// slug is both name and alias; the display name goes to the description. The creator becomes the tenant admin through
/// the organization group <c>admins</c>, which carries the realm role <c>tenant-admin</c> (the role counts only inside
/// that organization).
/// </summary>
/// <remarks>
/// Response bodies are never copied into exceptions or logs: they are Keycloak internals, not caller information.
/// Organization create is not idempotent; the HTTP client registration therefore disables automatic retries for
/// POST (see <see cref="ProvisioningServices"/>). A blind retry after a lost response would answer 409 and report a
/// slug as taken that the first attempt had just created.
/// </remarks>
internal sealed class KeycloakOrganizations(
    HttpClient http, KeycloakTokenCache tokens, IOptions<KeycloakProvisionerOptions> options) : IOrganizationDirectory
{
    /// <summary>The organization group that carries the <c>tenant-admin</c> role.</summary>
    internal const string AdminGroupName = "admins";

    private readonly KeycloakProvisionerOptions _options = options.Value;

    public async Task<string> CreateAsync(string slug, string name, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, Admin("organizations"))
        {
            Content = JsonContent.Create(new OrganizationRepresentation(slug, slug, Enabled: true, Description: name)),
        }, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new OrganizationExistsException(slug);
        }

        EnsureSuccess(response, "create organization");
        return OrganizationId(response.Headers.Location)
            ?? throw new OrganizationDirectoryException("Keycloak created the organization but returned no usable Location.");
    }

    public async Task AddAdminAsync(string organizationId, string userId, CancellationToken cancellationToken)
    {
        var organization = Uri.EscapeDataString(organizationId);

        // 1. The member. The body is the bare user id as a JSON string. A user who is already a member (409) is fine.
        using (var response = await SendAsync(() => new HttpRequestMessage(
            HttpMethod.Post, Admin($"organizations/{organization}/members"))
        {
            Content = JsonContent.Create(userId),
        }, cancellationToken))
        {
            if (response.StatusCode != HttpStatusCode.Conflict)
            {
                EnsureSuccess(response, "add organization member");
            }
        }

        // 2. The group. The organization is new, so a 409 is a failure, not "already there". The role cannot be
        // given inline: Keycloak ignores realmRoles on creation, it is mapped in step 4.
        string groupId;
        using (var response = await SendAsync(() => new HttpRequestMessage(
            HttpMethod.Post, Admin($"organizations/{organization}/groups"))
        {
            Content = JsonContent.Create(new GroupRepresentation(AdminGroupName)),
        }, cancellationToken))
        {
            EnsureSuccess(response, "create organization group");
            groupId = await ReadGroupIdAsync(response, cancellationToken)
                ?? throw new OrganizationDirectoryException("Keycloak created the organization group but returned no usable id.");
        }

        // 3. The realm role to map; only its id and name are needed.
        RoleRepresentation role;
        using (var response = await SendAsync(() => new HttpRequestMessage(
            HttpMethod.Get, Admin($"roles/{Uri.EscapeDataString(TenantRoles.TenantAdmin)}")), cancellationToken))
        {
            EnsureSuccess(response, "read the tenant-admin role");
            role = await ReadRoleAsync(response, cancellationToken)
                ?? throw new OrganizationDirectoryException("Keycloak returned an unusable role representation.");
        }

        // 4. Map the role to the group (not to the user): it counts only in this organization.
        using (var response = await SendAsync(() => new HttpRequestMessage(
            HttpMethod.Post, Admin($"organizations/{organization}/groups/{Uri.EscapeDataString(groupId)}/role-mappings/realm"))
        {
            Content = JsonContent.Create(new[] { role }),
        }, cancellationToken))
        {
            EnsureSuccess(response, "map the tenant-admin role to the organization group");
        }

        // 5. The user joins the group. PUT is idempotent and may be retried, so a 409 means it already happened.
        using (var response = await SendAsync(() => new HttpRequestMessage(
            HttpMethod.Put, Admin($"organizations/{organization}/groups/{Uri.EscapeDataString(groupId)}/members/{Uri.EscapeDataString(userId)}")),
            cancellationToken))
        {
            if (response.StatusCode != HttpStatusCode.Conflict)
            {
                EnsureSuccess(response, "add the user to the organization group");
            }
        }
    }

    public async Task DeleteAsync(string organizationId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(
            HttpMethod.Delete, Admin($"organizations/{Uri.EscapeDataString(organizationId)}")), cancellationToken);

        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            EnsureSuccess(response, "delete organization");
        }
    }

    /// <summary>The last path segment of <c>.../organizations/{id}</c>.</summary>
    internal static string? OrganizationId(Uri? location)
    {
        if (location is null)
        {
            return null;
        }

        var path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?', '#')[0];
        var segment = path.TrimEnd('/');
        var id = Uri.UnescapeDataString(segment[(segment.LastIndexOf('/') + 1)..]);
        return string.IsNullOrWhiteSpace(id) || !segment.Contains("/organizations/", StringComparison.Ordinal) ? null : id;
    }

    /// <summary>Sends with a bearer token. A 401 means the cached token is stale (Keycloak restarted, session
    /// revoked): the request was not processed, so it is sent once more with a new token.</summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var accessToken = await tokens.GetAsync(RequestTokenAsync, cancellationToken);
            using var request = createRequest();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized || attempt == 2)
            {
                return response;
            }

            response.Dispose();
            tokens.Invalidate(accessToken);
        }
    }

    private async Task<(string AccessToken, TimeSpan Lifetime)> RequestTokenAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url($"realms/{Uri.EscapeDataString(_options.Realm)}/protocol/openid-connect/token"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _options.ClientId,
                ["client_secret"] = _options.ClientSecret,
            }),
        };
        using var response = await http.SendAsync(request, cancellationToken);
        EnsureSuccess(response, "obtain an access token");
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken);
        if (string.IsNullOrEmpty(token?.AccessToken) || token.ExpiresIn <= 0)
        {
            throw new OrganizationDirectoryException("Keycloak returned an unusable token response.");
        }

        return (token.AccessToken, TimeSpan.FromSeconds(token.ExpiresIn));
    }

    /// <summary>The id from the response body, or from the Location header if the body has none. Never throws on content.</summary>
    private static async Task<string?> ReadGroupIdAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var group = await response.Content.ReadFromJsonAsync<GroupRepresentation>(cancellationToken);
            if (!string.IsNullOrWhiteSpace(group?.Id))
            {
                return group.Id;
            }
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            // Fall back to Location; the body is never copied into the error.
        }

        var location = response.Headers.Location;
        if (location is null)
        {
            return null;
        }

        var path = (location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?', '#')[0]).TrimEnd('/');
        var id = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private static async Task<RoleRepresentation?> ReadRoleAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var role = await response.Content.ReadFromJsonAsync<RoleRepresentation>(cancellationToken);
            return string.IsNullOrWhiteSpace(role?.Id) || string.IsNullOrWhiteSpace(role.Name) ? null : role;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new OrganizationDirectoryException($"Keycloak could not {operation}: HTTP {(int)response.StatusCode}.");
        }
    }

    private Uri Admin(string relative) => Url($"admin/realms/{Uri.EscapeDataString(_options.Realm)}/{relative}");

    private Uri Url(string relative)
    {
        var root = _options.AdminUrl ?? throw new InvalidOperationException($"{KeycloakProvisionerOptions.Section}:AdminUrl is not configured.");
        // A trailing slash keeps a path prefix (e.g. https://host/auth) when combining.
        var baseUri = root.AbsoluteUri.EndsWith('/') ? root : new Uri(root.AbsoluteUri + "/");
        return new Uri(baseUri, relative);
    }

    private sealed record OrganizationRepresentation(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("alias")] string Alias,
        [property: JsonPropertyName("enabled")] bool Enabled,
        [property: JsonPropertyName("description")] string Description);

    private sealed record GroupRepresentation(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id = null);

    private sealed record RoleRepresentation(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("name")] string? Name);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
