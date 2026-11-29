using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace OneBiz.Website.Sso;

/// <summary>
/// Applies a bounded, non-sliding, non-persistent session lifetime to Orchard Core's tenant
/// Identity application cookie so admin sessions re-evaluate Keycloak access rules regularly.
/// </summary>
internal sealed class SiteCookieAuthenticationPostConfigure(IOptions<SiteSsoOptions> ssoOptions)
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

        options.Events ??= new CookieAuthenticationEvents();
        var existingOnSigningIn = options.Events.OnSigningIn;
        options.Events.OnSigningIn = async context =>
        {
            if (existingOnSigningIn is not null)
            {
                await existingOnSigningIn(context);
            }

            context.Properties.IsPersistent = false;
            context.CookieOptions.Expires = null;
            context.CookieOptions.MaxAge = null;
        };
    }
}
