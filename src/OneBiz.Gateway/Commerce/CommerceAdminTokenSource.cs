using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace OneBiz.Gateway.Commerce;

/// <summary>The logged-in user as the store's single sign-on endpoint needs it (claims of the OIDC session).</summary>
internal sealed record CommerceAdminIdentity(
    string Subject, string Email, bool EmailVerified, string? FirstName, string? LastName);

/// <summary>
/// Gives the gateway a short-lived Medusa admin token for (tenant, user). Behind an interface so tests do not need
/// a store; the gateway, not the browser, holds the token.
/// </summary>
internal interface ICommerceAdminTokenSource
{
    /// <exception cref="CommerceSsoNotConfiguredException">The tenant has no single sign-on secret.</exception>
    /// <exception cref="CommerceSsoException">The store did not issue a token.</exception>
    ValueTask<string> GetTokenAsync(
        string tenant, Uri storeEndpoint, CommerceAdminIdentity identity, CancellationToken cancellationToken);

    /// <summary>Forgets the cached token, for example after the store answered 401 to it.</summary>
    void Invalidate(string tenant, string subject);
}

internal sealed class CommerceSsoNotConfiguredException(string tenant)
    : InvalidOperationException($"Commerce single sign-on secret is not configured for tenant {tenant}.");

internal sealed class CommerceSsoException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Calls <c>POST /onebiz/sso/token</c> of the tenant's Medusa store with the per-store shared secret and caches the token
/// in memory per (tenant, subject). The cache lives shorter than the token (a minute less, at most ten minutes), so a
/// cached token is never close to expiry when it is forwarded. The token is never written to the shared cache or sent to
/// the browser: revoking the OneBiz session cuts admin access at once, because the session is the only way to get here.
/// Registered as a singleton on purpose: the striped locks below must be shared by all requests, otherwise parallel SPA
/// calls on a cold cache would each call the store (a typed client is transient and would get new locks every time).
/// </summary>
internal sealed class MedusaAdminTokenSource(
    IHttpClientFactory httpClientFactory, IMemoryCache cache, IOptions<CommerceSsoOptions> options)
    : ICommerceAdminTokenSource
{
    /// <summary>Named client of the single sign-on call; see <see cref="CommerceAdminProxy"/> for how it is configured.</summary>
    public const string HttpClientName = "commerce-sso";
    public const string SecretHeader = "x-onebiz-sso-secret";
    public const string Path = "/onebiz/sso/token";

    internal static readonly TimeSpan MaxCacheTime = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan CacheMargin = TimeSpan.FromSeconds(60);

    // One request per user warms the cache while parallel SPA calls wait; striped locks bound the memory.
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async ValueTask<string> GetTokenAsync(
        string tenant, Uri storeEndpoint, CommerceAdminIdentity identity, CancellationToken cancellationToken)
    {
        var secret = options.Value.SecretFor(tenant) ?? throw new CommerceSsoNotConfiguredException(tenant);
        var key = CacheKey(tenant, identity.Subject);
        if (cache.TryGetValue(key, out string? cached) && cached is not null)
        {
            return cached;
        }

        var gate = _locks[(uint)key.GetHashCode() % _locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(key, out cached) && cached is not null)
            {
                return cached;
            }

            var (token, expiresIn) = await RequestAsync(secret, storeEndpoint, identity, cancellationToken);
            var lifetime = TimeSpan.FromSeconds(expiresIn) - CacheMargin;
            if (lifetime > TimeSpan.Zero)
            {
                cache.Set(key, token, lifetime < MaxCacheTime ? lifetime : MaxCacheTime);
            }

            return token;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Invalidate(string tenant, string subject) => cache.Remove(CacheKey(tenant, subject));

    private async Task<(string Token, int ExpiresIn)> RequestAsync(
        string secret, Uri storeEndpoint, CommerceAdminIdentity identity, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(storeEndpoint, Path))
        {
            Content = JsonContent.Create(new SsoRequest(
                identity.Subject, identity.Email, identity.EmailVerified, identity.FirstName, identity.LastName)),
        };
        request.Headers.TryAddWithoutValidation(SecretHeader, secret);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            var http = httpClientFactory.CreateClient(HttpClientName);
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // The body is not read or logged: it may describe the store's internals.
                throw new CommerceSsoException($"The store answered {(int)response.StatusCode} to the single sign-on call.");
            }

            var body = await response.Content.ReadFromJsonAsync<SsoResponse>(cancellationToken);
            if (body is not { Token.Length: > 0 })
            {
                throw new CommerceSsoException("The store returned no admin token.");
            }

            return (body.Token, body.ExpiresIn);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new CommerceSsoException("The single sign-on call to the store failed.", exception);
        }
    }

    private static string CacheKey(string tenant, string subject) => $"commerce-admin-token:{tenant}:{subject}";

    private sealed record SsoRequest(
        string Subject,
        string Email,
        [property: JsonPropertyName("email_verified")] bool EmailVerified,
        [property: JsonPropertyName("first_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FirstName,
        [property: JsonPropertyName("last_name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastName);

    private sealed record SsoResponse(
        string? Token, [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
