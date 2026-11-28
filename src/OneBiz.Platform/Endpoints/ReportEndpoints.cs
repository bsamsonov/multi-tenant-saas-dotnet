using Microsoft.AspNetCore.Http.HttpResults;
using OneBiz.Platform.Auth;
using OneBiz.Platform.Reports;

namespace OneBiz.Platform.Endpoints;

/// <summary>Tenant-scoped owner dashboard reports over the commerce read models and the commission ledger.</summary>
internal static class ReportEndpoints
{
    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder routes)
    {
        var reports = routes.MapGroup("/reports").RequireAuthorization(RealmRoles.TenantAdmin);
        reports.MapGet("/summary", GetSummaryAsync).WithName("GetReportSummary");
        return routes;
    }

    private static async Task<Results<Ok<ReportSummaryResponse>, ValidationProblem>> GetSummaryAsync(
        string? period, ReportSummaryQuery query, TimeProvider time, CancellationToken cancellationToken)
    {
        DateOnly periodStart;
        if (period is null)
        {
            var utcNow = time.GetUtcNow();
            periodStart = new DateOnly(utcNow.Year, utcNow.Month, 1);
        }
        else if (!BillingEndpoints.TryParsePeriod(period, out periodStart))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["period"] = ["Period must be in YYYY-MM format."],
            });
        }

        return TypedResults.Ok(await query.GetAsync(periodStart, cancellationToken));
    }
}
