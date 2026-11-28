using System.Collections.Frozen;
using Microsoft.AspNetCore.Authentication;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.RateLimiting;

namespace OneBiz.Gateway.Entitlements;

/// <summary>Gateway-owned entry points keep product routing independent of the control plane's data model.</summary>
internal static class ModuleRoutes
{
    public static IReadOnlyDictionary<string, string> Map { get; } = new Dictionary<string, string>
    {
        ["storefront"] = "website",
        ["commerce"] = "commerce",
        ["crm"] = "crm",
        ["inventory"] = "inventory",
        ["reports"] = "reports",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public static string Policy(string module) => $"module:{module}";

    public static IEndpointRouteBuilder MapModuleEndpoints(this IEndpointRouteBuilder routes)
    {
        foreach (var (segment, module) in Map)
        {
            routes.MapGet($"/apps/{segment}/{{**rest}}", async (HttpContext http) =>
            {
                var auth = await http.AuthenticateAsync();
                return TypedResults.Ok(new
                {
                    module,
                    tenant = auth.Properties is null ? null : TenantSelection.Get(auth.Properties),
                    status = "placeholder",
                });
            }).RequireAuthorization(Policy(module)).RequireRateLimiting(TenantPlanRateLimiterPolicy.Name);
        }

        return routes;
    }
}
