using Microsoft.Extensions.Caching.Distributed;

namespace OneBiz.Gateway.Auth;

/// <summary>
/// The selected tenant of a BFF session, stored apart from the authentication ticket. The ticket is rewritten on
/// every renewal and token refresh with whatever snapshot the renewing request loaded; keeping the selection in the
/// ticket let such a late write undo a tenant switch. Here only a switch (or a membership revocation) writes it.
/// Key <c>onebiz:session-tenant:{sessionId}</c>, value the tenant slug, sliding expiration equal to the cookie lifetime
/// (the Redis cache slides on read).
/// </summary>
internal sealed class SessionTenantStore(IDistributedCache cache)
{
    private const string Prefix = "onebiz:session-tenant:";

    /// <summary>Equal to the cookie's <c>ExpireTimeSpan</c>.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);

    private static readonly DistributedCacheEntryOptions Options = new() { SlidingExpiration = Lifetime };

    public async Task<string?> GetAsync(string sessionId, CancellationToken cancellationToken = default) =>
        await cache.GetStringAsync(Prefix + sessionId, cancellationToken).ConfigureAwait(false);

    public Task SetAsync(string sessionId, string tenant, CancellationToken cancellationToken = default) =>
        cache.SetStringAsync(Prefix + sessionId, tenant, Options, cancellationToken);

    public Task RemoveAsync(string sessionId, CancellationToken cancellationToken = default) =>
        cache.RemoveAsync(Prefix + sessionId, cancellationToken);

    /// <summary>
    /// Removes the selection only when it still equals <paramref name="expectedTenant"/>, so a revocation noticed for an
    /// old tenant never deletes a newer choice. Not atomic (read, then remove): a switch that lands between the two
    /// steps may be lost, which is benign - the user is simply asked to pick a tenant again.
    /// </summary>
    public async Task ClearIfAsync(string sessionId, string expectedTenant, CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (string.Equals(current, expectedTenant, StringComparison.Ordinal))
        {
            await RemoveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
    }
}
