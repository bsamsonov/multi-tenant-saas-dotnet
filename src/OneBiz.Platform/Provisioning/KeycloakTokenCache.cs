namespace OneBiz.Platform.Provisioning;

/// <summary>
/// Keeps the provisioner's access token across requests. The typed <see cref="HttpClient"/> that uses it is
/// transient, so the cache is a separate singleton. One token request at a time: concurrent signups wait for the
/// same token instead of each asking Keycloak for one.
/// </summary>
internal sealed class KeycloakTokenCache(TimeProvider time) : IDisposable
{
    /// <summary>Renew this long before expiry, so a token does not expire between the check and Keycloak's own.</summary>
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CachedToken? _token;

    public async ValueTask<string> GetAsync(
        Func<CancellationToken, Task<(string AccessToken, TimeSpan Lifetime)>> requestToken, CancellationToken cancellationToken)
    {
        if (Current() is { } token)
        {
            return token;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Current() is { } fresh)
            {
                return fresh;
            }

            var (accessToken, lifetime) = await requestToken(cancellationToken);
            // Short-lived tokens are renewed halfway rather than never cached.
            var margin = lifetime > RefreshMargin * 2 ? RefreshMargin : lifetime / 2;
            Volatile.Write(ref _token, new CachedToken(accessToken, time.GetUtcNow() + lifetime - margin));
            return accessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the token if it is still the cached one (Keycloak rejected it, e.g. after a restart).</summary>
    public void Invalidate(string accessToken)
    {
        var current = Volatile.Read(ref _token);
        if (current is not null && current.Value == accessToken)
        {
            Interlocked.CompareExchange(ref _token, null, current);
        }
    }

    public void Dispose() => _gate.Dispose();

    private string? Current() =>
        Volatile.Read(ref _token) is { } token && time.GetUtcNow() < token.RenewAt ? token.Value : null;

    private sealed record CachedToken(string Value, DateTimeOffset RenewAt);
}
