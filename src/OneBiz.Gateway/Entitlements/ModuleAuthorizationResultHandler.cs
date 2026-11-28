using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using OneBiz.Gateway.Commerce;

namespace OneBiz.Gateway.Entitlements;

/// <summary>Adds actionable module denials while preserving the BFF's existing API challenges and login redirects.</summary>
internal sealed class ModuleAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (result.Forbidden && context.User.Identity?.IsAuthenticated == true
            && result.AuthorizationFailure?.FailureReasons.Any(r => r.Handler is ModuleEntitlementHandler) == true
            && context.Items[typeof(ModuleDenial)] is ModuleDenial denial)
        {
            if (denial.MissingMembership)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
            }

            return TypedResults.Problem(
                statusCode: denial.StatusCode,
                type: denial.Unavailable ? null : "https://onebiz.dev/problems/module-not-in-plan",
                title: denial.Unavailable ? "Entitlements unavailable" : "Module not in plan",
                extensions: new Dictionary<string, object?>
                {
                    ["module"] = denial.Module,
                    ["currentPlan"] = denial.CurrentPlan,
                    ["upgradeTo"] = denial.UpgradeTo,
                    ["upgradeUrl"] = "/api/platform/subscription",
                }).ExecuteAsync(context);
        }

        if (result.Forbidden && context.User.Identity?.IsAuthenticated == true
            && result.AuthorizationFailure?.FailureReasons.Any(r => r.Handler is CommerceAdminHandler) == true)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Tenant admin role required").ExecuteAsync(context);
        }

        return _default.HandleAsync(next, context, policy, result);
    }
}
