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
    private static async Task<Ok<TenantResponse>> GetCurrentTenantAsync(
        TenantContext tenant, PlatformDbContext db, CancellationToken cancellationToken)
    {
        // One SQL query: tenant + active subscription + plan + commerce store, projected straight into the response shape.
        var response = await ProjectAsync(tenant, db, cancellationToken);

        // Subscriptions and commerce stores are filtered twice: by EF query filters and by PostgreSQL RLS.
        return TypedResults.Ok(response);
    }

    internal static Task<TenantResponse> ProjectAsync(
        TenantContext tenant, PlatformDbContext db, CancellationToken cancellationToken) =>
        db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenant.Id)
            .Select(t => new TenantResponse(
                t.Slug,
                t.Name,
                t.ReleaseChannel,
                t.Subscriptions
                    .Where(s => s.Status == SubscriptionStatus.Active)
                    .Select(s => new ActivePlan(s.Plan!.Code, s.Plan.Name, s.StartedAt, s.Plan.Modules))
                    .FirstOrDefault(),
                t.CommerceStore == null
                    ? null
                    : new CommerceStoreInfo(t.CommerceStore.Url, t.CommerceStore.PublishableKey)))
            .FirstAsync(cancellationToken);
}

internal sealed record TenantResponse(
    string Slug, string Name, ReleaseChannel ReleaseChannel, ActivePlan? Plan, CommerceStoreInfo? Commerce);

internal sealed record ActivePlan(string Code, string Name, DateTimeOffset Since, IReadOnlyList<string> Modules);

internal sealed record CommerceStoreInfo(string Url, string PublishableKey);
