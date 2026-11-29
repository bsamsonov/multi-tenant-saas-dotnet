using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using OneBiz.Platform.Provisioning;

namespace OneBiz.Platform.Websites;

public interface IWebsiteSites
{
    Task PutAsync(SiteDesiredState state, CancellationToken cancellationToken);
}

public sealed class WebsiteProvisioningException : Exception
{
    public WebsiteProvisioningException(HttpStatusCode statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public WebsiteProvisioningException(string message)
        : base(message)
    {
    }

    public HttpStatusCode? StatusCode { get; }
}

/// <summary>
/// Typed HTTP client for the website host's desired-state provisioning API (<c>PUT /host/api/onebiz/sites/{slug}</c>).
/// Uses a dedicated <see cref="KeycloakTokenCache"/> instance for the <c>onebiz-site-provisioner</c> client so tokens
/// never mix with the Keycloak admin API provisioner.
/// </summary>
internal sealed class WebsiteSitesClient(
    HttpClient http,
    [FromKeyedServices(WebsiteProvisioningServices.TokenCacheKey)] KeycloakTokenCache tokens,
    IOptions<WebsiteProvisionerOptions> websiteOptions,
    IOptions<KeycloakProvisionerOptions> keycloakOptions) : IWebsiteSites
{
    private readonly WebsiteProvisionerOptions _website = websiteOptions.Value;
    private readonly KeycloakProvisionerOptions _keycloak = keycloakOptions.Value;

    public async Task PutAsync(SiteDesiredState state, CancellationToken cancellationToken)
    {
        var payload = new SiteDesiredStatePayload(
            state.Name,
            state.Enabled,
            state.Commerce is null
                ? null
                : new SiteCommercePayload(state.Commerce.StoreUrl, state.Commerce.PublishableKey));

        var targetUri = Combine(_website.BaseUrl, $"host/api/onebiz/sites/{Uri.EscapeDataString(state.Slug)}");

        for (var attempt = 1; ; attempt++)
        {
            var accessToken = await tokens.GetAsync(RequestTokenAsync, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Put, targetUri)
            {
                Content = JsonContent.Create(payload),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
            {
                tokens.Invalidate(accessToken);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new WebsiteProvisioningException(
                    response.StatusCode,
                    $"Website host rejected desired state for '{state.Slug}': HTTP {(int)response.StatusCode}.");
            }

            return;
        }
    }

    private async Task<(string AccessToken, TimeSpan Lifetime)> RequestTokenAsync(CancellationToken cancellationToken)
    {
        var adminUrl = _keycloak.AdminUrl
            ?? throw new InvalidOperationException($"{KeycloakProvisionerOptions.Section}:AdminUrl is not configured.");
        var tokenUri = Combine(adminUrl, $"realms/{Uri.EscapeDataString(_keycloak.Realm)}/protocol/openid-connect/token");

        using var request = new HttpRequestMessage(HttpMethod.Post, tokenUri)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _website.ClientId,
                ["client_secret"] = _website.ClientSecret,
            }),
        };

        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new WebsiteProvisioningException(
                response.StatusCode,
                $"Keycloak could not obtain a website provisioning access token: HTTP {(int)response.StatusCode}.");
        }

        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken);
        if (string.IsNullOrEmpty(token?.AccessToken) || token.ExpiresIn <= 0)
        {
            throw new WebsiteProvisioningException("Keycloak returned an unusable website provisioning token response.");
        }

        return (token.AccessToken, TimeSpan.FromSeconds(token.ExpiresIn));
    }

    private static Uri Combine(Uri root, string relative)
    {
        var baseUri = root.AbsoluteUri.EndsWith('/') ? root : new Uri(root.AbsoluteUri + "/");
        return new Uri(baseUri, relative);
    }

    private sealed record SiteDesiredStatePayload(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("enabled")] bool Enabled,
        [property: JsonPropertyName("commerce")] SiteCommercePayload? Commerce);

    private sealed record SiteCommercePayload(
        [property: JsonPropertyName("store_url")] string StoreUrl,
        [property: JsonPropertyName("publishable_key")] string PublishableKey);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
