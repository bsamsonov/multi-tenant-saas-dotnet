using Microsoft.EntityFrameworkCore;
using OneBiz.Contracts;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Billing;

/// <summary>Appends commission ledger entries for captured commerce payments inside the caller's transaction.</summary>
public interface ICommissionLedger
{
    Task RecordAsync(Guid tenantId, CommercePaymentCaptured message, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Thrown when a payment capture cannot be rated because the tenant has no subscription.</summary>
internal sealed class MissingSubscriptionException(Guid tenantId, string tenantSlug)
    : Exception($"Tenant '{tenantSlug}' ({tenantId}) has no subscription to rate payment capture.")
{
    public Guid TenantId { get; } = tenantId;

    public string TenantSlug { get; } = tenantSlug;
}

/// <summary>
/// Stages append-only <see cref="CommissionEntry"/> rows using the subscription in effect at capture time,
/// falling back to the tenant's earliest subscription when a capture predates subscription history.
/// Runs inside <see cref="Commerce.CommerceProjection"/>'s transaction without calling <c>SaveChanges</c> itself
/// so inbox deduplication, read-model updates, and commission recording commit atomically.
/// </summary>
internal sealed partial class CommissionLedger(
    PlatformDbContext db,
    ILogger<CommissionLedger> logger) : ICommissionLedger
{
    public async Task RecordAsync(
        Guid tenantId, CommercePaymentCaptured message, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var payload = message.Payload;
        var capturedAt = payload.CapturedAt;

        // Coordinate with concurrent plan changes so an uncommitted switch cannot hide a newer rate under READ COMMITTED.
        await PlanChangeLock.AcquireForLedgerAsync(db, tenantId, cancellationToken);

        var planRate = await db.Subscriptions
            .AsNoTracking()
            .Where(s => s.TenantId == tenantId
                && s.StartedAt <= capturedAt
                && (s.EndedAt == null || s.EndedAt > capturedAt))
            .OrderByDescending(s => s.StartedAt)
            .Select(s => new PlanRate(s.PlanCode, s.Plan!.TransactionFeePercent))
            .FirstOrDefaultAsync(cancellationToken);

        // Fall back to the tenant's earliest subscription if a capture predates subscription history
        // (e.g. store clock skew), so the rate is deterministic regardless of delivery time.
        planRate ??= await db.Subscriptions
            .AsNoTracking()
            .Where(s => s.TenantId == tenantId)
            .OrderBy(s => s.StartedAt)
            .ThenBy(s => s.Id)
            .Select(s => new PlanRate(s.PlanCode, s.Plan!.TransactionFeePercent))
            .FirstOrDefaultAsync(cancellationToken);

        if (planRate is null)
        {
            LogMissingSubscription(logger, message.EventId, message.TenantSlug);
            throw new MissingSubscriptionException(tenantId, message.TenantSlug);
        }

        var capturedUtc = capturedAt.ToUniversalTime();
        var period = new DateOnly(capturedUtc.Year, capturedUtc.Month, 1);

        // Captured amounts are in major currency units; MVP rounds each entry to two decimal places.
        // Zero-decimal (e.g. JPY) and three-decimal (e.g. KWD) currencies are a known limitation.
        var commissionAmount = Math.Round(
            payload.Amount * planRate.TransactionFeePercent / 100m,
            2,
            MidpointRounding.AwayFromZero);

        db.CommissionEntries.Add(new CommissionEntry
        {
            TenantId = tenantId,
            SourceEventId = message.EventId,
            PaymentId = payload.PaymentId,
            OrderId = payload.OrderId,
            CurrencyCode = payload.CurrencyCode,
            CapturedAmount = payload.Amount,
            PlanCode = planRate.PlanCode,
            RatePercent = planRate.TransactionFeePercent,
            CommissionAmount = commissionAmount,
            Period = period,
            CapturedAt = capturedAt,
            RecordedAt = now,
        });

        LogCommissionRecorded(logger, message.TenantSlug, payload.PaymentId, planRate.TransactionFeePercent);
    }

    private sealed record PlanRate(string PlanCode, decimal TransactionFeePercent);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Recorded commission entry for tenant {TenantSlug}, payment {PaymentId} at rate {RatePercent}%")]
    private static partial void LogCommissionRecorded(
        ILogger logger, string tenantSlug, string paymentId, decimal ratePercent);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Rejected payment capture ({EventId}) for tenant {TenantSlug} because no subscription was found")]
    private static partial void LogMissingSubscription(ILogger logger, Guid eventId, string tenantSlug);
}
