using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Tenancy;

namespace OneBiz.Platform.Crm;

/// <summary>
/// Query-time Customer 360 views over projected commerce read models.
/// Segments are evaluated inside PostgreSQL so list filtering and paging happen in the database.
/// </summary>
internal sealed class CustomerInsights(PlatformDbContext db, TenantContext tenant, IOptions<CrmOptions> options)
{
    private const int ProfileOrderLimit = 50;

    private readonly CrmOptions _segments = options.Value;

    public Task<CustomerListResponse> ListCustomersAsync(
        CustomerSegment? segment, int limit, int offset, CancellationToken cancellationToken)
    {
        var tenantId = tenant.Id;

        // Read segment counts, the requested page, and per-currency LTV from one RepeatableRead snapshot
        // so an order or capture committing between queries cannot make counts, totals, and rows disagree.
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead, cancellationToken);

            var segmentRows = await QueryCustomerSummaries(tenantId)
                .GroupBy(c => c.Segment)
                .Select(g => new { Segment = g.Key, Count = g.Count() })
                .ToListAsync(cancellationToken);

            var newCount = 0;
            var repeatCount = 0;
            var vipCount = 0;
            foreach (var row in segmentRows)
            {
                switch (CustomerSegmentCodec.FromWireValue(row.Segment))
                {
                    case CustomerSegment.New:
                        newCount = row.Count;
                        break;
                    case CustomerSegment.Repeat:
                        repeatCount = row.Count;
                        break;
                    case CustomerSegment.Vip:
                        vipCount = row.Count;
                        break;
                }
            }

            var counts = new CustomerSegmentCounts(newCount, repeatCount, vipCount);
            var total = segment switch
            {
                CustomerSegment.New => newCount,
                CustomerSegment.Repeat => repeatCount,
                CustomerSegment.Vip => vipCount,
                _ => newCount + repeatCount + vipCount,
            };

            if (total == 0 || offset >= total)
            {
                await transaction.CommitAsync(cancellationToken);
                return new CustomerListResponse(counts, total, limit, offset, []);
            }

            var filtered = QueryCustomerSummaries(tenantId);
            if (segment is { } filter)
            {
                var wireFilter = CustomerSegmentCodec.ToWireValue(filter);
                filtered = filtered.Where(c => c.Segment == wireFilter);
            }

            // PostgreSQL orders NULLs first on DESC; sort non-null lastOrderAt before nulls, then tie-break stably.
            var page = await filtered
                .OrderBy(c => c.LastOrderAt == null)
                .ThenByDescending(c => c.LastOrderAt)
                .ThenByDescending(c => c.CreatedAt)
                .ThenBy(c => c.CustomerId)
                .Skip(offset)
                .Take(limit)
                .ToListAsync(cancellationToken);

            var customerIdsWithOrders = page
                .Where(c => c.OrderCount > 0)
                .Select(c => c.CustomerId)
                .ToArray();
            var lifetimeValues = await LoadLifetimeValuesAsync(customerIdsWithOrders, cancellationToken);

            await transaction.CommitAsync(cancellationToken);

            var items = page.Select(c => new CustomerListItem(
                c.CustomerId,
                c.Email,
                c.HasAccount,
                c.CreatedAt,
                c.OrderCount,
                c.LastOrderAt,
                lifetimeValues.TryGetValue(c.CustomerId, out var ltv) ? ltv : [],
                CustomerSegmentCodec.FromWireValue(c.Segment))).ToList();

            return new CustomerListResponse(counts, total, limit, offset, items);
        });
    }

    public Task<CustomerProfileResponse?> GetProfileAsync(string customerId, CancellationToken cancellationToken)
    {
        var tenantId = tenant.Id;

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead, cancellationToken);

            var summary = await QueryCustomerSummaries(tenantId)
                .Where(c => c.CustomerId == customerId)
                .SingleOrDefaultAsync(cancellationToken);

            if (summary is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            IReadOnlyList<CurrencyAmount> lifetimeValue = [];
            IReadOnlyList<CustomerOrderItem> orders = [];

            if (summary.OrderCount > 0)
            {
                var ltvMap = await LoadLifetimeValuesAsync([customerId], cancellationToken);
                if (ltvMap.TryGetValue(customerId, out var ltv))
                {
                    lifetimeValue = ltv;
                }

                // EF query filters and PostgreSQL RLS both isolate commerce_orders to the current tenant.
                orders = await db.CommerceOrders
                    .AsNoTracking()
                    .Where(o => o.CustomerId == customerId)
                    .OrderByDescending(o => o.PlacedAt)
                    .ThenByDescending(o => o.OrderId)
                    .Take(ProfileOrderLimit)
                    .Select(o => new CustomerOrderItem(
                        o.OrderId,
                        o.DisplayId,
                        o.PlacedAt,
                        o.CurrencyCode,
                        o.Total,
                        o.PaymentStatus,
                        o.CapturedAmount,
                        o.CapturedAt))
                    .ToListAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);

            return new CustomerProfileResponse(
                summary.CustomerId,
                summary.Email,
                summary.HasAccount,
                summary.CreatedAt,
                summary.OrderCount,
                summary.LastOrderAt,
                summary.FirstOrderAt,
                lifetimeValue,
                CustomerSegmentCodec.FromWireValue(summary.Segment),
                orders);
        });
    }

    /// <summary>
    /// Single source of truth for the customer segment rule. Evaluates order counts, order bounds,
    /// and per-currency captured LTV in PostgreSQL so every list, count, and profile query agrees.
    /// Explicit <c>tenant_id</c> predicates mirror the EF query filter because raw SQL bypasses EF filters;
    /// forced PostgreSQL RLS remains active underneath as the second layer.
    /// </summary>
    private IQueryable<CustomerSummaryRow> QueryCustomerSummaries(Guid tenantId)
    {
        var repeatMinOrders = _segments.RepeatMinOrders;
        var vipMinOrders = _segments.VipMinOrders;
        var vipMinLifetimeValue = _segments.VipMinLifetimeValue;

        // Roll up orders by (customer_id, currency_code) first so LTV thresholds are compared per currency
        // without ever summing amounts across different currencies, while scanning commerce_orders only once.
        return db.Database.SqlQuery<CustomerSummaryRow>($"""
            SELECT
                c.customer_id,
                c.email,
                c.has_account,
                c.created_at,
                COALESCE(s.order_count, 0) AS order_count,
                s.first_order_at,
                s.last_order_at,
                CASE
                    WHEN COALESCE(s.order_count, 0) >= {vipMinOrders} OR COALESCE(s.has_vip_ltv, FALSE) THEN 'vip'
                    WHEN COALESCE(s.order_count, 0) >= {repeatMinOrders} THEN 'repeat'
                    ELSE 'new'
                END AS segment
            FROM commerce_customers c
            LEFT JOIN (
                SELECT
                    per_currency.customer_id,
                    SUM(per_currency.order_count)::int AS order_count,
                    MIN(per_currency.first_order_at) AS first_order_at,
                    MAX(per_currency.last_order_at) AS last_order_at,
                    BOOL_OR(per_currency.captured_total >= {vipMinLifetimeValue}) AS has_vip_ltv
                FROM (
                    SELECT
                        o.customer_id,
                        o.currency_code,
                        COUNT(*) AS order_count,
                        MIN(o.placed_at) AS first_order_at,
                        MAX(o.placed_at) AS last_order_at,
                        SUM(o.captured_amount) AS captured_total
                    FROM commerce_orders o
                    WHERE o.tenant_id = {tenantId}
                      AND o.customer_id IS NOT NULL
                    GROUP BY o.customer_id, o.currency_code
                ) per_currency
                GROUP BY per_currency.customer_id
            ) s ON s.customer_id = c.customer_id
            WHERE c.tenant_id = {tenantId}
            """);
    }

    private async Task<Dictionary<string, IReadOnlyList<CurrencyAmount>>> LoadLifetimeValuesAsync(
        string[] customerIds, CancellationToken cancellationToken)
    {
        if (customerIds.Length == 0)
        {
            return [];
        }

        // Only captured money counts toward lifetime value; uncaptured orders (CapturedAmount == null) are excluded.
        var rows = await db.CommerceOrders
            .AsNoTracking()
            .Where(o => o.CustomerId != null && customerIds.Contains(o.CustomerId) && o.CapturedAmount != null)
            .GroupBy(o => new { CustomerId = o.CustomerId!, o.CurrencyCode })
            .OrderBy(g => g.Key.CustomerId)
            .ThenBy(g => g.Key.CurrencyCode)
            .Select(g => new
            {
                g.Key.CustomerId,
                g.Key.CurrencyCode,
                Amount = g.Sum(o => o.CapturedAmount!.Value),
            })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(r => r.CustomerId, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                IReadOnlyList<CurrencyAmount> (g) => [.. g.Select(r => new CurrencyAmount(r.CurrencyCode, r.Amount))],
                StringComparer.Ordinal);
    }

    private sealed class CustomerSummaryRow
    {
        public string CustomerId { get; init; } = string.Empty;

        public string? Email { get; init; }

        public bool HasAccount { get; init; }

        public DateTimeOffset CreatedAt { get; init; }

        public int OrderCount { get; init; }

        public DateTimeOffset? FirstOrderAt { get; init; }

        public DateTimeOffset? LastOrderAt { get; init; }

        public string Segment { get; init; } = string.Empty;
    }
}

internal enum CustomerSegment
{
    New,
    Repeat,
    Vip,
}

internal static class CustomerSegmentCodec
{
    public static string ToWireValue(CustomerSegment segment) => segment switch
    {
        CustomerSegment.New => "new",
        CustomerSegment.Repeat => "repeat",
        CustomerSegment.Vip => "vip",
        _ => throw new ArgumentOutOfRangeException(nameof(segment), segment, "Unknown customer segment."),
    };

    public static CustomerSegment FromWireValue(string value) => value switch
    {
        "new" => CustomerSegment.New,
        "repeat" => CustomerSegment.Repeat,
        "vip" => CustomerSegment.Vip,
        _ => throw new InvalidOperationException($"Unknown customer segment '{value}'."),
    };

    public static bool TryParse(string value, out CustomerSegment segment)
    {
        if (value.Equals("new", StringComparison.OrdinalIgnoreCase))
        {
            segment = CustomerSegment.New;
            return true;
        }

        if (value.Equals("repeat", StringComparison.OrdinalIgnoreCase))
        {
            segment = CustomerSegment.Repeat;
            return true;
        }

        if (value.Equals("vip", StringComparison.OrdinalIgnoreCase))
        {
            segment = CustomerSegment.Vip;
            return true;
        }

        segment = default;
        return false;
    }
}

internal sealed record CustomerListResponse(
    CustomerSegmentCounts Segments,
    int Total,
    int Limit,
    int Offset,
    IReadOnlyList<CustomerListItem> Customers);

internal sealed record CustomerSegmentCounts(int New, int Repeat, int Vip);

internal sealed record CustomerListItem(
    string CustomerId,
    string? Email,
    bool HasAccount,
    DateTimeOffset CreatedAt,
    int OrderCount,
    DateTimeOffset? LastOrderAt,
    IReadOnlyList<CurrencyAmount> LifetimeValue,
    CustomerSegment Segment);

internal sealed record CustomerProfileResponse(
    string CustomerId,
    string? Email,
    bool HasAccount,
    DateTimeOffset CreatedAt,
    int OrderCount,
    DateTimeOffset? LastOrderAt,
    DateTimeOffset? FirstOrderAt,
    IReadOnlyList<CurrencyAmount> LifetimeValue,
    CustomerSegment Segment,
    IReadOnlyList<CustomerOrderItem> Orders);

internal sealed record CurrencyAmount(string CurrencyCode, decimal Amount);

internal sealed record CustomerOrderItem(
    string OrderId,
    int DisplayId,
    DateTimeOffset PlacedAt,
    string CurrencyCode,
    decimal Total,
    CommercePaymentStatus PaymentStatus,
    decimal? CapturedAmount,
    DateTimeOffset? CapturedAt);
