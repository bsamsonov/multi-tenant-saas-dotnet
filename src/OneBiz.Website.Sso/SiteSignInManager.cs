using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrchardCore.Users;

namespace OneBiz.Website.Sso;

/// <summary>
/// Blocks local password authentication in code on site tenants regardless of Orchard Core's
/// <c>LoginSettings.DisableLocalLogin</c> site setting, while leaving external SSO sign-in intact.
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
    public override Task<SignInResult> CheckPasswordSignInAsync(IUser user, string password, bool lockoutOnFailure) =>
        Task.FromResult(SignInResult.NotAllowed);

    public override Task<SignInResult> PasswordSignInAsync(IUser user, string password, bool isPersistent, bool lockoutOnFailure) =>
        Task.FromResult(SignInResult.NotAllowed);

    public override Task<SignInResult> PasswordSignInAsync(string userName, string password, bool isPersistent, bool lockoutOnFailure) =>
        Task.FromResult(SignInResult.NotAllowed);
}
