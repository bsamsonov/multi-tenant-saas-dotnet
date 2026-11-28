using System.Data;
using System.Globalization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Auth;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Endpoints;

/// <summary>Tenant-scoped billing statement endpoint over the append-only commission ledger.</summary>
internal static class BillingEndpoints
{
    private const int PageSize = 50;

    public static IEndpointRouteBuilder MapBillingEndpoints(this IEndpointRouteBuilder routes)
    {
        var billing = routes.MapGroup("/billing").RequireAuthorization(RealmRoles.TenantAdmin);
        billing.MapGet("/statement", GetStatementAsync).WithName("GetBillingStatement");
        return routes;
    }

    private static async Task<Results<Ok<BillingStatementResponse>, ValidationProblem>> GetStatementAsync(
        string? period, PlatformDbContext db, TimeProvider time, CancellationToken cancellationToken)
    {
        DateOnly periodStart;
        if (period is null)
        {
            var utcNow = time.GetUtcNow();
            periodStart = new DateOnly(utcNow.Year, utcNow.Month, 1);
        }
        else if (!TryParsePeriod(period, out periodStart))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["period"] = ["Period must be in YYYY-MM format."],
            });
        }

        // Read the active subscription, per-currency totals, and latest entries from one RepeatableRead snapshot
        // so a capture committing between statements cannot make totals and entries disagree.
        var statement = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead, cancellationToken);

            // Subscriptions and commission entries are isolated twice: by EF query filters and PostgreSQL RLS.
            var subscription = await db.Subscriptions
                .AsNoTracking()
                .Where(s => s.Status == SubscriptionStatus.Active)
                .Select(s => new BillingSubscriptionSummary(s.PlanCode, s.Plan!.MonthlyPrice))
                .FirstOrDefaultAsync(cancellationToken);

            // Totals sum the stored, already-rounded entry amounts so the statement reconciles with the ledger.
            var commissions = await db.CommissionEntries
                .AsNoTracking()
                .Where(e => e.Period == periodStart)
                .GroupBy(e => e.CurrencyCode)
                .OrderBy(g => g.Key)
                .Select(g => new CurrencyCommissionSummary(
                    g.Key,
                    g.Sum(e => e.CapturedAmount),
                    g.Sum(e => e.CommissionAmount),
                    g.Count()))
                .ToListAsync(cancellationToken);

            var entries = await db.CommissionEntries
                .AsNoTracking()
                .Where(e => e.Period == periodStart)
                .OrderByDescending(e => e.CapturedAt)
                .ThenByDescending(e => e.Id)
                .Take(PageSize)
                .Select(e => new CommissionEntryItem(
                    e.PaymentId,
                    e.OrderId,
                    e.CurrencyCode,
                    e.CapturedAmount,
                    e.PlanCode,
                    e.RatePercent,
                    e.CommissionAmount,
                    e.CapturedAt))
                .ToListAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);

            return new BillingStatementResponse(
                periodStart.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                subscription,
                commissions,
                entries);
        });

        return TypedResults.Ok(statement);
    }

    internal static bool TryParsePeriod(string value, out DateOnly periodStart)
    {
        periodStart = default;
        if (value.Length != 7 || value[4] != '-'
            || !char.IsAsciiDigit(value[0]) || !char.IsAsciiDigit(value[1])
            || !char.IsAsciiDigit(value[2]) || !char.IsAsciiDigit(value[3])
            || !char.IsAsciiDigit(value[5]) || !char.IsAsciiDigit(value[6])
            || !int.TryParse(value.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || !int.TryParse(value.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            || year < 1 || month is < 1 or > 12)
        {
            return false;
        }

        periodStart = new DateOnly(year, month, 1);
        return true;
    }
}

internal sealed record BillingStatementResponse(
    string Period,
    BillingSubscriptionSummary? Subscription,
    IReadOnlyList<CurrencyCommissionSummary> Commissions,
    IReadOnlyList<CommissionEntryItem> Entries);

internal sealed record BillingSubscriptionSummary(string PlanCode, decimal MonthlyPrice);

internal sealed record CurrencyCommissionSummary(
    string CurrencyCode,
    decimal CapturedTotal,
    decimal CommissionTotal,
    int Entries);

internal sealed record CommissionEntryItem(
    string PaymentId,
    string OrderId,
    string CurrencyCode,
    decimal CapturedAmount,
    string PlanCode,
    decimal RatePercent,
    decimal CommissionAmount,
    DateTimeOffset CapturedAt);
