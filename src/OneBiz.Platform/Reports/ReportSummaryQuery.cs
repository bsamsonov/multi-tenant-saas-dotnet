using System.Data;
using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data;
using OneBiz.Platform.Tenancy;

namespace OneBiz.Platform.Reports;

/// <summary>
/// Owner dashboard summary of one UTC calendar month. Orders are counted by <c>placed_at</c> and captured money by
/// <c>captured_at</c>, so an order placed in one month and captured in the next appears in both months accordingly.
/// Amounts are never summed across currencies. Raw SQL carries explicit <c>tenant_id</c> predicates because EF query
/// filters do not apply to it; forced PostgreSQL RLS stays active underneath as the second layer.
/// </summary>
internal sealed class ReportSummaryQuery(PlatformDbContext db, TenantContext tenant, TimeProvider time)
{
    private const int TopCustomerLimit = 5;

    public Task<ReportSummaryResponse> GetAsync(DateOnly periodStart, CancellationToken cancellationToken)
    {
        var tenantId = tenant.Id;
        var from = new DateTimeOffset(periodStart.Year, periodStart.Month, 1, 0, 0, 0, TimeSpan.Zero);

        // All queries read one read-only RepeatableRead snapshot so totals, daily series and rankings reconcile
        // even when an order or capture commits while the report is being built.
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead, cancellationToken);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);

            var orderTotals = await db.Database.SqlQuery<OrderTotalRow>($"""
                SELECT UPPER(o.currency_code COLLATE "C") AS currency_code,
                       COUNT(*)::int AS orders_placed,
                       SUM(o.total) AS order_value
                FROM commerce_orders o
                WHERE o.tenant_id = {tenantId}
                  AND o.placed_at >= {from}
                  AND o.placed_at < (({from} AT TIME ZONE 'UTC') + interval '1 month') AT TIME ZONE 'UTC'
                GROUP BY UPPER(o.currency_code COLLATE "C")
                """).ToListAsync(cancellationToken);

            var captureTotals = await db.Database.SqlQuery<CaptureTotalRow>($"""
                SELECT UPPER(e.currency_code COLLATE "C") AS currency_code,
                       SUM(e.captured_amount) AS revenue,
                       SUM(e.commission_amount) AS commission
                FROM commission_entries e
                WHERE e.tenant_id = {tenantId}
                  AND e.captured_at >= {from}
                  AND e.captured_at < (({from} AT TIME ZONE 'UTC') + interval '1 month') AT TIME ZONE 'UTC'
                GROUP BY UPPER(e.currency_code COLLATE "C")
                """).ToListAsync(cancellationToken);

            var dailyOrders = await db.Database.SqlQuery<DailyOrderRow>($"""
                SELECT (o.placed_at AT TIME ZONE 'UTC')::date AS day,
                       UPPER(o.currency_code COLLATE "C") AS currency_code,
                       COUNT(*)::int AS orders_placed
                FROM commerce_orders o
                WHERE o.tenant_id = {tenantId}
                  AND o.placed_at >= {from}
                  AND o.placed_at < (({from} AT TIME ZONE 'UTC') + interval '1 month') AT TIME ZONE 'UTC'
                GROUP BY 1, 2
                """).ToListAsync(cancellationToken);

            var dailyCaptures = await db.Database.SqlQuery<DailyCaptureRow>($"""
                SELECT (e.captured_at AT TIME ZONE 'UTC')::date AS day,
                       UPPER(e.currency_code COLLATE "C") AS currency_code,
                       SUM(e.captured_amount) AS revenue
                FROM commission_entries e
                WHERE e.tenant_id = {tenantId}
                  AND e.captured_at >= {from}
                  AND e.captured_at < (({from} AT TIME ZONE 'UTC') + interval '1 month') AT TIME ZONE 'UTC'
                GROUP BY 1, 2
                """).ToListAsync(cancellationToken);

            // Captures join orders by (tenant_id, order_id); captures of unprojected or customer-less orders drop out here only.
            // Ties on revenue break by customer_id in byte order so the ranking is stable across collations.
            var topCustomers = await db.Database.SqlQuery<TopCustomerRow>($"""
                WITH per_customer AS (
                    SELECT UPPER(e.currency_code COLLATE "C") AS currency_code,
                           o.customer_id AS customer_id,
                           SUM(e.captured_amount) AS revenue,
                           COUNT(DISTINCT e.order_id)::int AS orders
                    FROM commission_entries e
                    JOIN commerce_orders o ON o.tenant_id = e.tenant_id AND o.order_id = e.order_id
                    WHERE e.tenant_id = {tenantId}
                      AND o.tenant_id = {tenantId}
                      AND o.customer_id IS NOT NULL
                      AND e.captured_at >= {from}
                      AND e.captured_at < (({from} AT TIME ZONE 'UTC') + interval '1 month') AT TIME ZONE 'UTC'
                    GROUP BY UPPER(e.currency_code COLLATE "C"), o.customer_id
                ),
                ranked AS (
                    SELECT p.*,
                           ROW_NUMBER() OVER (
                               PARTITION BY p.currency_code
                               ORDER BY p.revenue DESC, p.customer_id COLLATE "C") AS rank
                    FROM per_customer p
                )
                SELECT r.currency_code,
                       r.customer_id,
                       CASE
                           WHEN c.customer_id IS NOT NULL THEN c.email
                           ELSE (SELECT lo.email
                                 FROM commerce_orders lo
                                 WHERE lo.tenant_id = {tenantId}
                                   AND lo.customer_id = r.customer_id
                                 ORDER BY lo.placed_at DESC, lo.order_id DESC
                                 LIMIT 1)
                       END AS email,
                       r.revenue,
                       r.orders
                FROM ranked r
                LEFT JOIN commerce_customers c
                    ON c.tenant_id = {tenantId} AND c.customer_id = r.customer_id
                WHERE r.rank <= {TopCustomerLimit}
                ORDER BY r.currency_code COLLATE "C", r.rank
                """).ToListAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);

            return Build(periodStart, orderTotals, captureTotals, dailyOrders, dailyCaptures, topCustomers);
        });
    }

    private ReportSummaryResponse Build(
        DateOnly periodStart,
        List<OrderTotalRow> orderTotals,
        List<CaptureTotalRow> captureTotals,
        List<DailyOrderRow> dailyOrders,
        List<DailyCaptureRow> dailyCaptures,
        List<TopCustomerRow> topCustomers)
    {
        var ordersByCurrency = orderTotals.ToDictionary(r => r.CurrencyCode, StringComparer.Ordinal);
        var capturesByCurrency = captureTotals.ToDictionary(r => r.CurrencyCode, StringComparer.Ordinal);

        var currencies = ordersByCurrency.Keys
            .Union(capturesByCurrency.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(code =>
            {
                ordersByCurrency.TryGetValue(code, out var orders);
                capturesByCurrency.TryGetValue(code, out var captures);
                var revenue = captures?.Revenue ?? 0m;
                var commission = captures?.Commission ?? 0m;
                return new CurrencyReport(
                    code, orders?.OrdersPlaced ?? 0, orders?.OrderValue ?? 0m, revenue, commission, revenue - commission);
            })
            .ToList();

        var orderCounts = dailyOrders.ToDictionary(r => (r.Day, r.CurrencyCode));
        var dailyRevenue = dailyCaptures.ToDictionary(r => (r.Day, r.CurrencyCode));
        var daily = orderCounts.Keys
            .Union(dailyRevenue.Keys)
            .OrderBy(k => k.Day)
            .ThenBy(k => k.CurrencyCode, StringComparer.Ordinal)
            .Select(k => new DailyReport(
                k.Day,
                k.CurrencyCode,
                orderCounts.TryGetValue(k, out var orders) ? orders.OrdersPlaced : 0,
                dailyRevenue.TryGetValue(k, out var captures) ? captures.Revenue : 0m))
            .ToList();

        var top = topCustomers
            .Select(r => new TopCustomer(r.CustomerId, r.Email, r.CurrencyCode, r.Revenue, r.Orders))
            .ToList();

        return new ReportSummaryResponse(
            periodStart.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
            time.GetUtcNow(),
            currencies,
            daily,
            top);
    }

    private sealed class OrderTotalRow
    {
        public string CurrencyCode { get; init; } = string.Empty;

        public int OrdersPlaced { get; init; }

        public decimal OrderValue { get; init; }
    }

    private sealed class CaptureTotalRow
    {
        public string CurrencyCode { get; init; } = string.Empty;

        public decimal Revenue { get; init; }

        public decimal Commission { get; init; }
    }

    private sealed class DailyOrderRow
    {
        public DateOnly Day { get; init; }

        public string CurrencyCode { get; init; } = string.Empty;

        public int OrdersPlaced { get; init; }
    }

    private sealed class DailyCaptureRow
    {
        public DateOnly Day { get; init; }

        public string CurrencyCode { get; init; } = string.Empty;

        public decimal Revenue { get; init; }
    }

    private sealed class TopCustomerRow
    {
        public string CurrencyCode { get; init; } = string.Empty;

        public string CustomerId { get; init; } = string.Empty;

        public string? Email { get; init; }

        public decimal Revenue { get; init; }

        public int Orders { get; init; }
    }
}

internal sealed record ReportSummaryResponse(
    string Period,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<CurrencyReport> Currencies,
    IReadOnlyList<DailyReport> Daily,
    IReadOnlyList<TopCustomer> TopCustomers);

internal sealed record CurrencyReport(
    string Currency,
    int OrdersPlaced,
    decimal OrderValue,
    decimal Revenue,
    decimal Commission,
    decimal NetRevenue);

internal sealed record DailyReport(DateOnly Date, string Currency, int OrdersPlaced, decimal Revenue);

internal sealed record TopCustomer(string CustomerId, string? Email, string Currency, decimal Revenue, int Orders);
