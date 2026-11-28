using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OneBiz.MigrationService;

/// <summary>Reads storefront registration details from a tenant's Medusa instance over its Admin API.</summary>
internal interface ICommerceStoreAdmin
{
    Task<string> GetPublishableKeyAsync(string tenantSlug, CommerceStoreOptions store, CancellationToken cancellationToken);
}

/// <summary>
/// Authenticates against a tenant's Medusa store and reads the active <c>OneBiz storefront</c> publishable key.
/// Never copies passwords, admin tokens or upstream error bodies into exceptions or logs.
/// </summary>
internal sealed class MedusaStoreAdmin(HttpClient http) : ICommerceStoreAdmin
{
    public const string StorefrontKeyTitle = "OneBiz storefront";

    private const string LoginPath = "auth/user/emailpass";
    private const string PublishableKeysPath =
        "admin/api-keys?type=publishable&title=OneBiz%20storefront&fields=id,title,token,revoked_at";

    public async Task<string> GetPublishableKeyAsync(
        string tenantSlug, CommerceStoreOptions store, CancellationToken cancellationToken)
    {
        if (!store.TryGetValidUri(out var storeUri)
            || string.IsNullOrWhiteSpace(store.AdminEmail)
            || string.IsNullOrWhiteSpace(store.AdminPassword))
        {
            throw new InvalidOperationException(
                $"Commerce store configuration for tenant '{tenantSlug}' is invalid: an absolute http/https Url, AdminEmail and AdminPassword are required.");
        }

        var root = storeUri!.AbsoluteUri.EndsWith('/') ? storeUri : new Uri(storeUri.AbsoluteUri + "/");
        var adminToken = await LoginAsync(tenantSlug, root, store.AdminEmail, store.AdminPassword, cancellationToken);
        return await FetchPublishableKeyAsync(tenantSlug, root, adminToken, cancellationToken);
    }

    private async Task<string> LoginAsync(
        string tenantSlug, Uri root, string email, string password, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, LoginPath))
        {
            Content = JsonContent.Create(new LoginRequest(email, password)),
        };

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"Commerce store admin login failed for tenant '{tenantSlug}': {ex.Message}", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Commerce store admin login failed for tenant '{tenantSlug}': HTTP {(int)response.StatusCode}.");
            }

            LoginResponse? payload;
            try
            {
                payload = await response.Content.ReadFromJsonAsync<LoginResponse>(cancellationToken);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"Commerce store admin login for tenant '{tenantSlug}' returned invalid JSON.", ex);
            }

            if (string.IsNullOrWhiteSpace(payload?.Token))
            {
                throw new InvalidOperationException(
                    $"Commerce store admin login for tenant '{tenantSlug}' returned no token.");
            }

            return payload.Token;
        }
    }

    private async Task<string> FetchPublishableKeyAsync(
        string tenantSlug, Uri root, string adminToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, PublishableKeysPath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"Commerce store API key lookup failed for tenant '{tenantSlug}': {ex.Message}", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Commerce store API key lookup failed for tenant '{tenantSlug}': HTTP {(int)response.StatusCode}.");
            }

            ApiKeysResponse? payload;
            try
            {
                payload = await response.Content.ReadFromJsonAsync<ApiKeysResponse>(cancellationToken);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"Commerce store API key lookup for tenant '{tenantSlug}' returned invalid JSON.", ex);
            }

            // Medusa also auto-creates a "Default Publishable API Key" linked to an empty sales channel;
            // match the exact seeded title and skip revoked keys.
            var key = payload?.ApiKeys?
                .FirstOrDefault(k => k is not null
                    && string.Equals(k.Title, StorefrontKeyTitle, StringComparison.Ordinal)
                    && !k.IsRevoked
                    && !string.IsNullOrWhiteSpace(k.Token));

            if (key is null)
            {
                throw new InvalidOperationException(
                    $"Commerce store for tenant '{tenantSlug}' has no active '{StorefrontKeyTitle}' publishable key (store may not be seeded yet).");
            }

            return key.Token!;
        }
    }

    private sealed record LoginRequest(
        [property: JsonPropertyName("email")] string Email,
        [property: JsonPropertyName("password")] string Password);

    private sealed record LoginResponse(
        [property: JsonPropertyName("token")] string? Token);

    private sealed record ApiKeysResponse(
        [property: JsonPropertyName("api_keys")] ApiKeyRecord[]? ApiKeys);

    private sealed record ApiKeyRecord(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("token")] string? Token,
        [property: JsonPropertyName("revoked_at")] JsonElement? RevokedAt)
    {
        public bool IsRevoked => RevokedAt is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined };
    }
}
