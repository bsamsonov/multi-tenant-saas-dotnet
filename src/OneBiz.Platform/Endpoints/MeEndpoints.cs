using System.Security.Claims;
using OneBiz.Platform.Tenancy;

namespace OneBiz.Platform.Endpoints;

internal static class MeEndpoints
{
    public static IEndpointRouteBuilder MapMeEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/me", GetMe).WithName("GetMe");
        return routes;
    }

    // Parameters are injected by the framework: ClaimsPrincipal from HttpContext.User,
    // TenantContext from the DI container (scoped to this request).
    private static MeResponse GetMe(ClaimsPrincipal user, TenantContext tenant) =>
        new(
            UserId: user.FindFirstValue("sub") ?? string.Empty,
            UserName: user.Identity?.Name,
            Email: user.FindFirstValue("email"),
            Tenant: tenant.TenantId,
            Tenants: TenantClaims.Tenants(user));
}

internal sealed record MeResponse(
    string UserId,
    string? UserName,
    string? Email,
    string Tenant,
    IReadOnlyList<string> Tenants);
