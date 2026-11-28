using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;

namespace OneBiz.Gateway.Auth;

/// <summary>
/// Keeps the authentication ticket (claims + tokens) in the distributed cache (Redis).
/// The cookie carries only the random key. Values are encrypted with Data Protection,
/// so a Redis dump alone does not leak tokens.
/// A second entry maps the Keycloak session id (<c>sid</c>) to the key, so a back-channel logout
/// from Keycloak can find and delete the session without the browser.
/// </summary>
internal sealed class DistributedCacheTicketStore(IDistributedCache cache, IDataProtectionProvider dataProtection)
    : ITicketStore
{
    private const string SessionPrefix = "onebiz:session:";
    private const string SidPrefix = "onebiz:sid:";
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(8);

    private readonly IDataProtector _protector = dataProtection.CreateProtector("OneBiz.Gateway.Session");

    public async Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await RenewAsync(key, ticket).ConfigureAwait(false);
        return key;
    }

    public async Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        var options = new DistributedCacheEntryOptions
        {
            AbsoluteExpiration = ticket.Properties.ExpiresUtc ?? DateTimeOffset.UtcNow.Add(DefaultLifetime),
        };
        var payload = _protector.Protect(TicketSerializer.Default.Serialize(ticket));
        await cache.SetAsync(SessionPrefix + key, payload, options).ConfigureAwait(false);

        if (ticket.Principal.FindFirst(OidcClaims.SessionId)?.Value is { Length: > 0 } sid)
        {
            await cache.SetStringAsync(SidPrefix + sid, key, options).ConfigureAwait(false);
        }
    }

    public async Task<AuthenticationTicket?> RetrieveAsync(string key)
    {
        var payload = await cache.GetAsync(SessionPrefix + key).ConfigureAwait(false);
        if (payload is null)
        {
            return null;
        }

        try
        {
            return TicketSerializer.Default.Deserialize(_protector.Unprotect(payload));
        }
        catch (CryptographicException)
        {
            // Data Protection key was rotated or lost: treat as "no session", the user logs in again.
            return null;
        }
    }

    public Task RemoveAsync(string key) => cache.RemoveAsync(SessionPrefix + key);

    /// <summary>Deletes the session that belongs to a Keycloak session id. Returns false if there was none.</summary>
    public async Task<bool> RemoveBySessionIdAsync(string sid, CancellationToken cancellationToken)
    {
        var key = await cache.GetStringAsync(SidPrefix + sid, cancellationToken).ConfigureAwait(false);
        await cache.RemoveAsync(SidPrefix + sid, cancellationToken).ConfigureAwait(false);
        if (key is null)
        {
            return false;
        }

        await cache.RemoveAsync(SessionPrefix + key, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
