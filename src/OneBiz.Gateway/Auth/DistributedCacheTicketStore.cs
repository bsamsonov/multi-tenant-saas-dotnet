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
/// <para>
/// The selected tenant is not part of the stored ticket. This store owns the overlay: it never writes the selection (the
/// initial one is written to <see cref="SessionTenantStore"/> at login, see <c>OnTicketReceived</c>) and puts the stored
/// selection back into the properties when it loads a ticket. A request that renews an old snapshot therefore cannot undo
/// a tenant switch, and a switch cannot undo a token refresh. A ticket without a session id is not loaded.
/// </para>
/// </summary>
internal sealed class DistributedCacheTicketStore(
    IDistributedCache cache, IDataProtectionProvider dataProtection, SessionTenantStore tenants)
    : ITicketStore
{
    private const string SessionPrefix = "onebiz:session:";
    private const string SidPrefix = "onebiz:sid:";
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(8);

    private readonly IDataProtector _protector = dataProtection.CreateProtector("OneBiz.Gateway.Session");

    public async Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        // Never writes the selection: the initial one is written at login (OnTicketReceived), where the new session id
        // is born. The cookie handler may call RenewAsync instead of StoreAsync for a re-login on a request that still
        // carries the old cookie, so this store cannot be the place that seeds the selection.
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await WriteAsync(key, ticket).ConfigureAwait(false);
        return key;
    }

    /// <summary>Rewrites the ticket without the selection. The caller's properties stay untouched: the current request still reads them.</summary>
    public Task RenewAsync(string key, AuthenticationTicket ticket) => WriteAsync(key, ticket);

    private async Task WriteAsync(string key, AuthenticationTicket ticket)
    {
        var options = new DistributedCacheEntryOptions
        {
            AbsoluteExpiration = ticket.Properties.ExpiresUtc ?? DateTimeOffset.UtcNow.Add(DefaultLifetime),
        };
        var properties = ticket.Properties.Clone();
        TenantSelection.Clear(properties);
        var stored = new AuthenticationTicket(ticket.Principal, properties, ticket.AuthenticationScheme);
        var payload = _protector.Protect(TicketSerializer.Default.Serialize(stored));
        await cache.SetAsync(SessionPrefix + key, payload, options).ConfigureAwait(false);

        if (ticket.Principal.FindFirst(OidcClaims.SessionId)?.Value is { Length: > 0 } sid)
        {
            await cache.SetStringAsync(SidPrefix + sid, key, options).ConfigureAwait(false);
        }
    }

    public async Task<AuthenticationTicket?> RetrieveAsync(string key)
    {
        var ticket = await ReadAsync(key, CancellationToken.None).ConfigureAwait(false);
        if (ticket is null)
        {
            return null;
        }

        // A ticket without a session id (old format, from before the selection moved out of the ticket) has no selection
        // and could never get one: treat it as no session, so the user logs in again and gets an id.
        if (TenantSelection.GetSessionId(ticket.Properties) is not { } sessionId)
        {
            return null;
        }

        var tenant = await tenants.GetAsync(sessionId).ConfigureAwait(false);
        if (tenant is { Length: > 0 })
        {
            TenantSelection.Set(ticket.Properties, tenant);
        }
        else
        {
            TenantSelection.Clear(ticket.Properties);
        }

        return ticket;
    }

    private async Task<AuthenticationTicket?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        var payload = await cache.GetAsync(SessionPrefix + key, cancellationToken).ConfigureAwait(false);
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

    public async Task RemoveAsync(string key)
    {
        await RemoveSelectionAsync(key, CancellationToken.None).ConfigureAwait(false);
        await cache.RemoveAsync(SessionPrefix + key).ConfigureAwait(false);
    }

    /// <summary>Best effort: when the ticket cannot be read the selection simply expires with its sliding lifetime.</summary>
    private async Task RemoveSelectionAsync(string key, CancellationToken cancellationToken)
    {
        var ticket = await ReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (ticket is not null && TenantSelection.GetSessionId(ticket.Properties) is { } sessionId)
        {
            await tenants.RemoveAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Deletes the session that belongs to a Keycloak session id. Returns false if there was none.</summary>
    public async Task<bool> RemoveBySessionIdAsync(string sid, CancellationToken cancellationToken)
    {
        var key = await cache.GetStringAsync(SidPrefix + sid, cancellationToken).ConfigureAwait(false);
        await cache.RemoveAsync(SidPrefix + sid, cancellationToken).ConfigureAwait(false);
        if (key is null)
        {
            return false;
        }

        await RemoveSelectionAsync(key, cancellationToken).ConfigureAwait(false);
        await cache.RemoveAsync(SessionPrefix + key, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
