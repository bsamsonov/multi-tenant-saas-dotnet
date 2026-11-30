using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using OneBiz.Contracts;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.Commerce;

/// <summary>Only a tenant admin of the selected tenant may enter the store admin.</summary>
internal sealed class CommerceAdminRequirement : IAuthorizationRequirement
{
    public const string PolicyName = "commerce-admin";
}

/// <summary>
/// The gateway is the only policy decision point for the Medusa admin. Medusa (MIT edition) has no roles: every user
/// the single sign-on creates is a full store admin, so the check has to happen here, on the session's selected tenant
/// (never a browser header), and the <c>tenant-admin</c> role the access token grants inside that tenant's organization
/// (which also implies the membership).
/// The plan entitlement (<c>module:commerce</c>) is a separate policy on the same routes.
/// </summary>
internal sealed class CommerceAdminHandler : AuthorizationHandler<CommerceAdminRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, CommerceAdminRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true || context.Resource is not HttpContext http)
        {
            return;
        }

        var auth = await http.AuthenticateAsync();
        var tenant = auth.Properties is null ? null : TenantSelection.Get(auth.Properties);
        var accessToken = auth.Properties?.GetTokenValue("access_token");
        if (auth.Succeeded && !string.IsNullOrWhiteSpace(tenant) && !string.IsNullOrWhiteSpace(accessToken)
            && TenantClaims.HasRole(accessToken, tenant, TenantRoles.TenantAdmin))
        {
            context.Succeed(requirement);
            return;
        }

        context.Fail(new AuthorizationFailureReason(this, "Tenant admin role required."));
    }
}
