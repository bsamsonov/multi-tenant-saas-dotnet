using System.Collections.Frozen;
using Microsoft.AspNetCore.Authentication;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Proxy;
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
                var tenant = auth.Properties is null ? null : TenantSelection.Get(auth.Properties);
                if (segment == "storefront")
                {
                    if (string.IsNullOrWhiteSpace(tenant))
                    {
                        return Results.Problem(statusCode: StatusCodes.Status403Forbidden);
                    }

                    var websiteOrigin = http.RequestServices.GetRequiredService<WebsitePublicOrigin>();
                    return websiteOrigin.TenantAdminUrl(tenant) is { } adminUrl
                        ? Results.Redirect(adminUrl)
                        : Results.Problem(statusCode: StatusCodes.Status403Forbidden);
                }

                return Results.Ok(new
                {
                    module,
                    tenant,
                    status = "placeholder",
                });
            }).RequireAuthorization(Policy(module)).RequireRateLimiting(TenantPlanRateLimiterPolicy.Name);
        }

        return routes;
    }
}
