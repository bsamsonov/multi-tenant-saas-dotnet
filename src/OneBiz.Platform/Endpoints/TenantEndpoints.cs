using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Tenancy;

namespace OneBiz.Platform.Endpoints;

internal static class TenantEndpoints
{
    public static IEndpointRouteBuilder MapTenantEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/tenant", GetCurrentTenantAsync).WithName("GetCurrentTenant");
        return routes;
    }

    /// <summary>The current tenant with its active plan: what the shell needs to draw navigation.</summary>
    private static async Task<Results<Ok<TenantResponse>, ProblemHttpResult>> GetCurrentTenantAsync(
        TenantContext tenant, PlatformDbContext db, CancellationToken cancellationToken)
    {
        // One SQL query: tenant + active subscription + plan, projected straight into the response shape.
        var response = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Slug == tenant.TenantId)
            .Select(t => new TenantResponse(
                t.Slug,
                t.Name,
                t.ReleaseChannel,
                t.Subscriptions
                    .Where(s => s.Status == SubscriptionStatus.Active)
                    .Select(s => new ActivePlan(s.Plan!.Code, s.Plan.Name, s.StartedAt, s.Plan.Modules))
                    .FirstOrDefault()))
            .FirstOrDefaultAsync(cancellationToken);

        return response is null
            ? TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Tenant is not provisioned",
                detail: $"The organization '{tenant.TenantId}' exists in the identity provider but not in the control plane.")
            : TypedResults.Ok(response);
    }
}

internal sealed record TenantResponse(string Slug, string Name, ReleaseChannel ReleaseChannel, ActivePlan? Plan);

internal sealed record ActivePlan(string Code, string Name, DateTimeOffset Since, IReadOnlyList<string> Modules);
