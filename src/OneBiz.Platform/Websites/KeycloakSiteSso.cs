using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using OneBiz.Platform.Provisioning;

namespace OneBiz.Platform.Websites;

/// <summary>
/// Makes a site's admin sign-in possible: registers the site's redirect URIs on the shared Keycloak client of the sites.
/// </summary>
internal interface ISiteSsoRegistry
{
    /// <summary>Idempotent: does nothing (no write) when the site's URIs are already registered.</summary>
    Task EnsureRegisteredAsync(string slug, CancellationToken cancellationToken);
}

/// <summary>
/// Keycloak Admin REST API client that adds the redirect URIs of a site to the <c>onebiz-sites</c> client, authenticated as
/// the service account of <c>onebiz-provisioner</c> (<c>manage-clients</c>). Keycloak allows a wildcard only at the end of a
/// URI path, so one client cannot cover <c>{slug}.{domain}</c> for all sites: every site gets its own exact URIs.
/// </summary>
/// <remarks>
/// The client is rewritten from its own representation (read-modify-write), so the caller must hold
/// <see cref="SiteReconciliationLock.Lease.AcquireSitesClientAsync"/>; otherwise two sites reconciling at once lose an update.
/// URIs are never removed: a disabled site keeps its registration.
/// Failures are <see cref="WebsiteProvisioningException"/>s, so the handler's retry rules apply (5xx and network errors retry,
/// 4xx go to the error queue). Response bodies are never copied into exceptions.
/// </remarks>
internal sealed class KeycloakSiteSso(
    HttpClient http,
    KeycloakTokenCache tokens,
    IOptions<KeycloakProvisionerOptions> keycloakOptions,
    IOptions<SiteSsoOptions> siteOptions) : ISiteSsoRegistry
{
    /// <summary>Keycloak keeps several post-logout redirect URIs in one attribute, separated by this token.</summary>
    internal const string PostLogoutAttribute = "post.logout.redirect.uris";
    internal const string PostLogoutSeparator = "##";

    /// <summary>
    /// What Keycloak stores for a client without explicit post-logout URIs: <c>+</c> means "the valid redirect URIs", <c>-</c> "none".
    /// A realm import and a new client both start with <c>+</c> (verified against Keycloak 26.8). Explicit URIs replace the marker, so
    /// the only allowed post-logout targets are the exact sign-out callbacks of the registered sites.
    /// </summary>
    private static readonly string[] PostLogoutMarkers = ["+", "-"];

    private readonly KeycloakProvisionerOptions _keycloak = keycloakOptions.Value;
    private readonly SiteSsoOptions _sites = siteOptions.Value;

    public async Task EnsureRegisteredAsync(string slug, CancellationToken cancellationToken)
    {
        // Keycloak imports the realm file again on every start. If that happens between the lookup and the update, the client
        // has a new id and the update answers 404: look the client up again and redo the whole read-modify-write once.
        if (!await TryRegisterAsync(slug, failOnClientGone: false, cancellationToken))
        {
            await TryRegisterAsync(slug, failOnClientGone: true, cancellationToken);
        }
    }

    /// <summary>Returns false only when the update answered 404 and <paramref name="failOnClientGone"/> is false.</summary>
    private async Task<bool> TryRegisterAsync(string slug, bool failOnClientGone, CancellationToken cancellationToken)
    {
        var redirectUri = _sites.RedirectUri(slug);
        var postLogoutUri = _sites.PostLogoutRedirectUri(slug);

        // GET /admin/realms/{realm}/clients?clientId=... returns the matching clients as an array.
        using var list = await SendAsync(() => new HttpRequestMessage(
            HttpMethod.Get, Admin($"clients?clientId={Uri.EscapeDataString(_sites.SitesClientId)}")), cancellationToken);
        EnsureSuccess(list, "look up the sites client");
        var clients = await list.Content.ReadFromJsonAsync<JsonArray>(cancellationToken);
        var client = clients?
            .OfType<JsonObject>()
            .FirstOrDefault(c => string.Equals(c["clientId"]?.GetValue<string>(), _sites.SitesClientId, StringComparison.Ordinal));
        var id = client?["id"]?.GetValue<string>();
        if (client is null || string.IsNullOrEmpty(id))
        {
            throw new WebsiteProvisioningException($"Keycloak has no client '{_sites.SitesClientId}'.");
        }

        var changed = AddRedirectUri(client, redirectUri);
        changed |= AddPostLogoutUri(client, postLogoutUri);
        if (!changed)
        {
            return true;
        }

        // The secret is write-only data of the client; never send it back (Keycloak may return it masked).
        client.Remove("secret");

        // PUT /admin/realms/{realm}/clients/{id} with the full representation (attributes absent from it are removed).
        using var update = await SendAsync(() => new HttpRequestMessage(
            HttpMethod.Put, Admin($"clients/{Uri.EscapeDataString(id)}"))
        {
            Content = JsonContent.Create(client),
        }, cancellationToken);
        if (update.StatusCode == HttpStatusCode.NotFound && !failOnClientGone)
        {
            return false;
        }

        EnsureSuccess(update, "update the sites client");
        return true;
    }

    private static bool AddRedirectUri(JsonObject client, string uri)
    {
        if (client["redirectUris"] is not JsonArray uris)
        {
            uris = [];
            client["redirectUris"] = uris;
        }

        if (uris.Any(u => string.Equals(u?.GetValue<string>(), uri, StringComparison.Ordinal)))
        {
            return false;
        }

        uris.Add(uri);
        return true;
    }

    private static bool AddPostLogoutUri(JsonObject client, string uri)
    {
        if (client["attributes"] is not JsonObject attributes)
        {
            attributes = [];
            client["attributes"] = attributes;
        }

        var current = attributes[PostLogoutAttribute]?.GetValue<string>() ?? string.Empty;
        var values = current.Split(PostLogoutSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var explicitUris = values.Where(v => !PostLogoutMarkers.Contains(v, StringComparer.Ordinal)).ToArray();
        if (explicitUris.Length == values.Length && explicitUris.Contains(uri, StringComparer.Ordinal))
        {
            return false;
        }

        attributes[PostLogoutAttribute] = string.Join(
            PostLogoutSeparator, explicitUris.Contains(uri, StringComparer.Ordinal) ? explicitUris : [.. explicitUris, uri]);
        return true;
    }

    /// <summary>Sends with a bearer token. A 401 means the cached token is stale (Keycloak restarted): resend once with a new one.</summary>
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
        using var request = new HttpRequestMessage(
            HttpMethod.Post, Url($"realms/{Uri.EscapeDataString(_keycloak.Realm)}/protocol/openid-connect/token"))
        {
            // The client's default scope kc-admin-api carries the admin API audience; no scope parameter is needed.
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _keycloak.ClientId,
                ["client_secret"] = _keycloak.ClientSecret,
            }),
        };
        using var response = await http.SendAsync(request, cancellationToken);
        EnsureSuccess(response, "obtain an access token");
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken);
        if (string.IsNullOrEmpty(token?.AccessToken) || token.ExpiresIn <= 0)
        {
            throw new WebsiteProvisioningException("Keycloak returned an unusable token response.");
        }

        return (token.AccessToken, TimeSpan.FromSeconds(token.ExpiresIn));
    }

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new WebsiteProvisioningException(
                response.StatusCode, $"Keycloak could not {operation}: HTTP {(int)response.StatusCode}.");
        }
    }

    private Uri Admin(string relative) => Url($"admin/realms/{Uri.EscapeDataString(_keycloak.Realm)}/{relative}");

    private Uri Url(string relative)
    {
        var root = _keycloak.AdminUrl ?? throw new InvalidOperationException($"{KeycloakProvisionerOptions.Section}:AdminUrl is not configured.");
        // A trailing slash keeps a path prefix (e.g. https://host/auth) when combining.
        var baseUri = root.AbsoluteUri.EndsWith('/') ? root : new Uri(root.AbsoluteUri + "/");
        return new Uri(baseUri, relative);
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
