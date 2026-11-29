using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace OneBiz.Website.Sso;

/// <summary>
/// Applies a bounded, non-sliding, non-persistent session lifetime anchored at the Keycloak
/// sign-in timestamp to Orchard Core's tenant Identity application cookie so admin sessions
/// re-evaluate Keycloak access rules regularly and cannot be extended by local cookie re-issue.
/// </summary>
internal sealed class SiteCookieAuthenticationPostConfigure(
    IOptions<SiteSsoOptions> ssoOptions,
    IOptions<IdentityOptions> identityOptions,
    TimeProvider timeProvider)
    : IPostConfigureOptions<CookieAuthenticationOptions>
{
    public void PostConfigure(string? name, CookieAuthenticationOptions options)
    {
        if (!string.Equals(name, IdentityConstants.ApplicationScheme, StringComparison.Ordinal))
        {
            return;
        }

        var lifetime = ssoOptions.Value.SessionLifetime;
        options.ExpireTimeSpan = lifetime;
        options.SlidingExpiration = false;
        options.Cookie.MaxAge = null;
        options.TimeProvider ??= timeProvider;

        options.Events ??= new CookieAuthenticationEvents();

        var existingOnSigningIn = options.Events.OnSigningIn;
        options.Events.OnSigningIn = async context =>
        {
            if (existingOnSigningIn is not null)
            {
                await existingOnSigningIn(context);
            }

            var clock = context.Options.TimeProvider ?? timeProvider;
            var now = clock.GetUtcNow();
            var currentLifetime = ssoOptions.Value.SessionLifetime;

            context.Properties.IsPersistent = false;
            context.CookieOptions.Expires = null;
            context.CookieOptions.MaxAge = null;

            if (context.HttpContext.Items.TryGetValue(SiteSsoSession.PendingStampHttpContextKey, out var pendingStamp)
                && pendingStamp is DateTimeOffset freshSsoAt)
            {
                SiteSsoSession.WriteTimestamp(context.Properties, freshSsoAt);
                context.Properties.ExpiresUtc = SiteSsoSession.ComputeExpiry(freshSsoAt, currentLifetime);
                return;
            }

            var existingAuth = await context.HttpContext.AuthenticateAsync(context.Scheme.Name);
            if (existingAuth.Succeeded
                && IsSameUser(existingAuth.Principal, context.Principal, identityOptions.Value.ClaimsIdentity.UserIdClaimType)
                && SiteSsoSession.TryReadTimestamp(existingAuth.Properties, out var existingSsoAt)
                && now - existingSsoAt < currentLifetime)
            {
                SiteSsoSession.WriteTimestamp(context.Properties, existingSsoAt);
                context.Properties.ExpiresUtc = SiteSsoSession.ComputeExpiry(existingSsoAt, currentLifetime);
                return;
            }

            // Local sign-in without a fresh Keycloak sign-in or a valid existing SSO session must
            // not receive an SSO stamp; OnValidatePrincipal will reject the unstamped ticket.
            SiteSsoSession.RemoveTimestamp(context.Properties);
        };

        var existingOnValidatePrincipal = options.Events.OnValidatePrincipal;
        options.Events.OnValidatePrincipal = async context =>
        {
            var clock = context.Options.TimeProvider ?? timeProvider;
            var now = clock.GetUtcNow();
            var currentLifetime = ssoOptions.Value.SessionLifetime;

            if (!SiteSsoSession.TryReadTimestamp(context.Properties, out var ssoAt)
                || now - ssoAt >= currentLifetime)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(context.Scheme.Name);
                return;
            }

            if (existingOnValidatePrincipal is not null)
            {
                await existingOnValidatePrincipal(context);
            }

            if (context.ShouldRenew && context.Principal is not null)
            {
                // Keep any security-stamp refresh anchored to the original Keycloak sign-in deadline.
                context.Properties.IssuedUtc = now;
                context.Properties.ExpiresUtc = SiteSsoSession.ComputeExpiry(ssoAt, currentLifetime);
                SiteSsoSession.WriteTimestamp(context.Properties, ssoAt);
            }
        };
    }

    private static bool IsSameUser(
        ClaimsPrincipal? existingPrincipal,
        ClaimsPrincipal? signingInPrincipal,
        string userIdClaimType)
    {
        var existingUserId = existingPrincipal?.FindFirst(userIdClaimType)?.Value;
        var signingInUserId = signingInPrincipal?.FindFirst(userIdClaimType)?.Value;
        return !string.IsNullOrEmpty(existingUserId)
            && string.Equals(existingUserId, signingInUserId, StringComparison.Ordinal);
    }
}
