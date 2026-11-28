using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data;

namespace OneBiz.Platform.Billing;

/// <summary>
/// Per-tenant transaction-scoped advisory lock that prevents an uncommitted plan change from racing
/// <see cref="CommissionLedger"/>'s subscription rate lookup under <c>READ COMMITTED</c>.
/// </summary>
/// <remarks>
/// Plan changes take the shared mode and ledger lookups take the exclusive mode on the same key:
/// <list type="bullet">
///   <item>Plan changes and ledger lookups are mutually exclusive. If the ledger wins, the plan change
///   takes a later timestamp after the ledger commits, so the capture belongs to the old plan; if the
///   plan change wins, the ledger waits until commit and reads the committed subscription history.</item>
///   <item>Concurrent plan changes still overlap on the shared lock so the endpoint's optimistic
///   concurrency check (<c>409 Conflict</c>) keeps arbitrating competing updates instead of serializing
///   them into back-to-back subscriptions.</item>
///   <item>Lock order: <see cref="Commerce.CommerceProjection"/> holds the per-order lock before
///   calling the ledger, while plan changes hold no other advisory lock, so no deadlock cycle exists.</item>
/// </list>
/// </remarks>
internal static class PlanChangeLock
{
    public static Task AcquireForPlanChangeAsync(
        PlatformDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var key = Key(tenantId);
        return db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock_shared(hashtextextended({key}, 0))", cancellationToken);
    }

    public static Task AcquireForLedgerAsync(
        PlatformDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var key = Key(tenantId);
        return db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);
    }

    private static string Key(Guid tenantId) => $"plan:{tenantId}";
}
