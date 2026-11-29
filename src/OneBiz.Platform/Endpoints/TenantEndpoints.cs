using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OneBiz.Contracts;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Tenancy;
using OneBiz.Platform.Websites;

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
        TenantContext tenant, PlatformDbContext db, IOptions<SiteSsoOptions> sites, CancellationToken cancellationToken)
    {
        // One SQL query: tenant + active subscription + plan + commerce store, projected straight into the response shape.
        var response = await ProjectAsync(tenant, db, sites.Value, cancellationToken);

        // Subscriptions and commerce stores are filtered twice: by EF query filters and by PostgreSQL RLS.
        return TypedResults.Ok(response);
    }

    internal static async Task<TenantResponse> ProjectAsync(
        TenantContext tenant, PlatformDbContext db, SiteSsoOptions sites, CancellationToken cancellationToken)
    {
        var response = await QueryAsync(tenant, db, cancellationToken);
        return response with { Website = WebsiteLinksOf(response, sites) };
    }

    /// <summary>
    /// Where the tenant's site and its admin are, when the active plan has the website module. This is the desired state:
    /// whether the site is already provisioned and running is not checked here. The origin comes from the same template
    /// the site sign-in is registered with, so the shell never builds a site address itself.
    /// </summary>
    internal static WebsiteLinks? WebsiteLinksOf(TenantResponse tenant, SiteSsoOptions sites)
    {
        if (tenant.Plan?.Modules.Contains(Modules.Website) != true || !sites.IsValid || !SiteHosts.IsValidSlug(tenant.Slug))
        {
            return null;
        }

        var origin = sites.SiteOrigin(tenant.Slug);
        return new WebsiteLinks($"{origin}/", $"{origin}/admin");
    }

    private static Task<TenantResponse> QueryAsync(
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
                    : new CommerceStoreInfo(t.CommerceStore.Url, t.CommerceStore.PublishableKey),
                null))
            .FirstAsync(cancellationToken);
}

internal sealed record TenantResponse(
    string Slug, string Name, ReleaseChannel ReleaseChannel, ActivePlan? Plan, CommerceStoreInfo? Commerce, WebsiteLinks? Website);

/// <summary>The public site of a tenant and its admin entry (absolute URLs on the site's own origin).</summary>
internal sealed record WebsiteLinks(string Url, string AdminUrl);

internal sealed record ActivePlan(string Code, string Name, DateTimeOffset Since, IReadOnlyList<string> Modules);

internal sealed record CommerceStoreInfo(string Url, string PublishableKey);
