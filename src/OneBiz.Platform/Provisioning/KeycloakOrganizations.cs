using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace OneBiz.Platform.Provisioning;

/// <summary>
/// Keycloak Admin REST API client for organizations, authenticated as the service account of the confidential
/// client <c>onebiz-provisioner</c> (client credentials grant). Keycloak enforces unique organization names, so the
/// slug is both name and alias; the display name goes to the description.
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

    public async Task AddMemberAsync(string organizationId, string userId, CancellationToken cancellationToken)
    {
        // The body is the bare user id as a JSON string.
        using var response = await SendAsync(() => new HttpRequestMessage(
            HttpMethod.Post, Admin($"organizations/{Uri.EscapeDataString(organizationId)}/members"))
        {
            Content = JsonContent.Create(userId),
        }, cancellationToken);

        if (response.StatusCode != HttpStatusCode.Conflict)
        {
            EnsureSuccess(response, "add organization member");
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

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
