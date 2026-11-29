using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrchardCore.Users;

namespace OneBiz.Website.Sso;

/// <summary>
/// Blocks local password authentication in code on site tenants regardless of Orchard Core's
/// <c>LoginSettings.DisableLocalLogin</c> site setting, while leaving external SSO sign-in intact
/// and carrying the verified Keycloak sign-in timestamp from the external ticket into the
/// application cookie sign-in.
/// </summary>
internal sealed class SiteSignInManager(
    UserManager<IUser> userManager,
    IHttpContextAccessor contextAccessor,
    IUserClaimsPrincipalFactory<IUser> claimsFactory,
    IOptions<IdentityOptions> optionsAccessor,
    ILogger<SignInManager<IUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<IUser> confirmation)
    : SignInManager<IUser>(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
{
    private const string LoginProviderPropertyKey = "LoginProvider";
    private const string AuthSchemePropertyKey = ".AuthScheme";

    public override Task<SignInResult> CheckPasswordSignInAsync(IUser user, string password, bool lockoutOnFailure) =>
        Task.FromResult(SignInResult.NotAllowed);

    public override Task<SignInResult> PasswordSignInAsync(IUser user, string password, bool isPersistent, bool lockoutOnFailure) =>
        Task.FromResult(SignInResult.NotAllowed);

    public override Task<SignInResult> PasswordSignInAsync(string userName, string password, bool isPersistent, bool lockoutOnFailure) =>
        Task.FromResult(SignInResult.NotAllowed);

    public override async Task<SignInResult> ExternalLoginSignInAsync(
        string loginProvider,
        string providerKey,
        bool isPersistent,
        bool bypassTwoFactor)
    {
        if (!string.Equals(loginProvider, SiteSsoOptions.Scheme, StringComparison.Ordinal))
        {
            return await base.ExternalLoginSignInAsync(loginProvider, providerKey, isPersistent, bypassTwoFactor);
        }

        // Read the external ticket before base.ExternalLoginSignInAsync clears Identity.External
        // and creates a fresh application AuthenticationProperties without copying external items.
        var externalAuth = await Context.AuthenticateAsync(IdentityConstants.ExternalScheme);
        var hasFreshStamp = TryExtractVerifiedExternalStamp(externalAuth, providerKey, out var ssoAt);

        if (hasFreshStamp)
        {
            Context.Items[SiteSsoSession.PendingStampHttpContextKey] = ssoAt;
        }

        try
        {
            return await base.ExternalLoginSignInAsync(loginProvider, providerKey, isPersistent, bypassTwoFactor);
        }
        finally
        {
            if (hasFreshStamp)
            {
                Context.Items.Remove(SiteSsoSession.PendingStampHttpContextKey);
            }
        }
    }

    private static bool TryExtractVerifiedExternalStamp(
        AuthenticateResult externalAuth,
        string providerKey,
        out DateTimeOffset ssoAt)
    {
        ssoAt = default;

        if (!externalAuth.Succeeded || externalAuth.Properties is null)
        {
            return false;
        }

        var isOurScheme =
            (externalAuth.Properties.Items.TryGetValue(LoginProviderPropertyKey, out var loginProvider)
                && string.Equals(loginProvider, SiteSsoOptions.Scheme, StringComparison.Ordinal))
            || (externalAuth.Properties.Items.TryGetValue(AuthSchemePropertyKey, out var authScheme)
                && string.Equals(authScheme, SiteSsoOptions.Scheme, StringComparison.Ordinal));
        if (!isOurScheme)
        {
            return false;
        }

        var externalSubject = externalAuth.Principal?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? externalAuth.Principal?.FindFirstValue("sub");
        if (string.IsNullOrEmpty(externalSubject)
            || !string.Equals(externalSubject, providerKey, StringComparison.Ordinal))
        {
            return false;
        }

        return SiteSsoSession.TryReadTimestamp(externalAuth.Properties, out ssoAt);
    }
}
