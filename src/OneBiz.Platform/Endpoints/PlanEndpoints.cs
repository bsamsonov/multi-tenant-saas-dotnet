using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data;

namespace OneBiz.Platform.Endpoints;

internal static class PlanEndpoints
{
    public static IEndpointRouteBuilder MapPlanEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/plans", GetPlansAsync).WithName("GetPlans");
        return routes;
    }

    // The plan catalog is the same for every tenant: no tenant filter here.
    private static async Task<List<PlanResponse>> GetPlansAsync(PlatformDbContext db, CancellationToken cancellationToken) =>
        await db.Plans
            .AsNoTracking()
            .OrderBy(p => p.SortOrder)
            .Select(p => new PlanResponse(p.Code, p.Name, p.MonthlyPrice, p.TransactionFeePercent, p.MaxUsers, p.Modules, p.SortOrder))
            .ToListAsync(cancellationToken);
}

internal sealed record PlanResponse(
    string Code,
    string Name,
    decimal MonthlyPrice,
    decimal TransactionFeePercent,
    int? MaxUsers,
    IReadOnlyList<string> Modules,
    int SortOrder);
