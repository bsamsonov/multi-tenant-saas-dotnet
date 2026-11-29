using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using OneBiz.Contracts;
using OneBiz.Platform.Billing;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Notifications;
using OneBiz.Platform.Tenancy;
using OneBiz.ServiceDefaults;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime;

namespace OneBiz.Platform.Commerce;

/// <summary>Idempotently projects commerce integration events into tenant-scoped control-plane read models.</summary>
public interface ICommerceProjection
{
    Task HandleAsync(CommerceOrderPlaced message, CancellationToken cancellationToken);

    Task HandleAsync(CommerceCustomerCreated message, CancellationToken cancellationToken);

    Task HandleAsync(CommercePaymentCaptured message, CancellationToken cancellationToken);
}

/// <summary>
/// Consumes commerce events from Medusa stores under the least-privilege <c>onebiz_app</c> role.
/// Commits the <c>inbox_events</c> entry with the read-model or pending capture write.
/// Captures received before their order are stored until the order is projected.
/// </summary>
internal sealed partial class CommerceProjection(
    PlatformDbContext db,
    ICommissionLedger commissionLedger,
    TenantContext tenantContext,
    TimeProvider time,
    IWolverineRuntime messaging,
    ILogger<CommerceProjection> logger) : ICommerceProjection
{
    public Task HandleAsync(CommerceOrderPlaced message, CancellationToken cancellationToken) =>
        ApplyAsync(message, async (tenantId, now, enrollOutbox, ct) =>
        {
            var payload = message.Payload;
            await LockOrderAsync(tenantId, payload.OrderId, ct);
            var order = await db.CommerceOrders
                .SingleOrDefaultAsync(o => o.TenantId == tenantId && o.OrderId == payload.OrderId, ct);

            var isNewOrder = order is null;
            if (order is null)
            {
                order = new CommerceOrder
                {
                    TenantId = tenantId,
                    OrderId = payload.OrderId,
                    DisplayId = payload.DisplayId,
                    Email = payload.Email,
                    CurrencyCode = payload.CurrencyCode,
                    Total = payload.Total,
                    CustomerId = payload.CustomerId,
                    PaymentStatus = CommercePaymentStatus.Awaiting,
                    PlacedAt = message.OccurredAt,
                    UpdatedAt = now,
                };
                db.CommerceOrders.Add(order);
            }
            else
            {
                order.DisplayId = payload.DisplayId;
                order.Email = payload.Email;
                order.CurrencyCode = payload.CurrencyCode;
                order.Total = payload.Total;
                order.CustomerId = payload.CustomerId;
                order.PlacedAt = message.OccurredAt;
                order.UpdatedAt = now;
                if (order.PaymentStatus != CommercePaymentStatus.Captured)
                {
                    order.PaymentStatus = CommercePaymentStatus.Awaiting;
                }
            }

            var pendingCaptures = await db.CommercePendingCaptures
                .Where(c => c.TenantId == tenantId && c.OrderId == payload.OrderId)
                .ToListAsync(ct);
            foreach (var capture in pendingCaptures)
            {
                ApplyCapture(order, capture.Amount, capture.CapturedAt, now);
            }

            db.CommercePendingCaptures.RemoveRange(pendingCaptures);

            // Notify only when the order row is inserted for the first time, never on duplicate events or replay updates.
            if (isNewOrder)
            {
                await enrollOutbox().PublishAsync(new OrderPlacedNotification(tenantId, message.TenantSlug, payload.OrderId));
            }
        }, cancellationToken);

    public Task HandleAsync(CommerceCustomerCreated message, CancellationToken cancellationToken) =>
        ApplyAsync(message, async (tenantId, now, _, ct) =>
        {
            var payload = message.Payload;
            var customer = await db.CommerceCustomers
                .SingleOrDefaultAsync(c => c.TenantId == tenantId && c.CustomerId == payload.CustomerId, ct);

            if (customer is null)
            {
                db.CommerceCustomers.Add(new CommerceCustomer
                {
                    TenantId = tenantId,
                    CustomerId = payload.CustomerId,
                    Email = payload.Email,
                    HasAccount = payload.HasAccount,
                    CreatedAt = message.OccurredAt,
                    UpdatedAt = now,
                });
            }
            else
            {
                customer.Email = payload.Email;
                customer.HasAccount = payload.HasAccount;
                customer.UpdatedAt = now;
            }
        }, cancellationToken);

    public Task HandleAsync(CommercePaymentCaptured message, CancellationToken cancellationToken) =>
        ApplyAsync(message, async (tenantId, now, _, ct) =>
        {
            var payload = message.Payload;
            await LockOrderAsync(tenantId, payload.OrderId, ct);
            var order = await db.CommerceOrders
                .SingleOrDefaultAsync(o => o.TenantId == tenantId && o.OrderId == payload.OrderId, ct);

            if (order is null)
            {
                db.CommercePendingCaptures.Add(new CommercePendingCapture
                {
                    TenantId = tenantId,
                    OrderId = payload.OrderId,
                    PaymentId = payload.PaymentId,
                    Amount = payload.Amount,
                    CurrencyCode = payload.CurrencyCode,
                    CapturedAt = payload.CapturedAt,
                    ReceivedAt = now,
                });
                LogPendingCapture(logger, payload.PaymentId, payload.OrderId, message.TenantSlug, message.EventId);
            }
            else
            {
                ApplyCapture(order, payload.Amount, payload.CapturedAt, now);
            }

            // Commission belongs to the capture event itself, regardless of whether the order arrived yet.
            await commissionLedger.RecordAsync(tenantId, message, now, ct);
        }, cancellationToken);

    private Task<int> LockOrderAsync(Guid tenantId, string orderId, CancellationToken cancellationToken)
    {
        // Serialize the order and capture handlers even when the order row does not exist yet.
        var orderKey = $"{tenantId}:{orderId}";
        return db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({orderKey}, 0))", cancellationToken);
    }

    private static void ApplyCapture(CommerceOrder order, decimal amount, DateTimeOffset capturedAt, DateTimeOffset now)
    {
        order.PaymentStatus = CommercePaymentStatus.Captured;
        order.CapturedAmount = order.CapturedAmount.GetValueOrDefault() + amount;
        if (order.CapturedAt is null || capturedAt > order.CapturedAt)
        {
            order.CapturedAt = capturedAt;
        }

        order.UpdatedAt = now;
    }

    private async Task ApplyAsync(
        ICommerceEvent message,
        Func<Guid, DateTimeOffset, Func<DbContextOutbox<PlatformDbContext>>, CancellationToken, Task> project,
        CancellationToken cancellationToken)
    {
        var tenantId = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Slug == message.TenantSlug)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (tenantId is null)
        {
            LogUnknownTenant(logger, message.Type, message.EventId, message.TenantSlug);
            throw new UnknownTenantException(message.TenantSlug);
        }

        // Set the tenant context before opening any transaction: TenantConnectionInterceptor writes
        // app.tenant_id when the next connection opens, and RLS WITH CHECK fails closed if this order breaks.
        tenantContext.Set(message.TenantSlug, tenantId.Value);
        TenantTelemetry.Tag(Activity.Current, tenantId.Value, message.TenantSlug);

        var resolvedTenantId = tenantId.Value;
        DbContextOutbox<PlatformDbContext>? outbox = null;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // A retry after a transient failure must not reuse tracked entities from a rolled-back attempt.
            db.ChangeTracker.Clear();

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var now = time.GetUtcNow();

            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inbox_events (tenant_id, event_id, type, received_at)
                VALUES ({resolvedTenantId}, {message.EventId}, {message.Type}, {now})
                ON CONFLICT (tenant_id, event_id) DO NOTHING
                """, cancellationToken);

            if (inserted == 0)
            {
                // The inbox row can already exist because an earlier attempt committed but its acknowledgment was
                // lost. Keep that attempt's outbox (it survives any failed attempts in between, because the outbox is
                // only reset once this attempt owns the event) so the post-commit flush still runs. A duplicate send is
                // acceptable: delivery is at-least-once and the mail has a deterministic Message-Id.
                LogDuplicateEvent(logger, message.Type, message.EventId, message.TenantSlug);
                await transaction.CommitAsync(cancellationToken);
                return;
            }

            // This attempt owns the event, so every earlier attempt rolled back: drop its envelopes.
            outbox = null;

            // Each attempt gets a fresh outbox enrolled in this DbContext only when the projection emits a message.
            DbContextOutbox<PlatformDbContext> EnrollOutbox() =>
                outbox ??= new DbContextOutbox<PlatformDbContext>(messaging, db, []);

            await project(resolvedTenantId, now, EnrollOutbox, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            LogEventApplied(logger, message.Type, message.EventId, message.TenantSlug);
        });

        // Flush outside the retry strategy: the envelope is already committed in Wolverine storage,
        // so a flush failure does not lose it. It stays in durable storage and is recovered by Wolverine's
        // durability recovery, which may be delayed until the owning node releases it.
        if (outbox is not null)
        {
            try
            {
                await outbox.FlushOutgoingMessagesAsync();
            }
            catch (Exception exception)
            {
                LogOutboxFlushFailed(logger, exception, message.Type, message.EventId, message.TenantSlug);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Applied commerce event {EventType} ({EventId}) for tenant {TenantSlug}")]
    private static partial void LogEventApplied(ILogger logger, string eventType, Guid eventId, string tenantSlug);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Ignored duplicate commerce event {EventType} ({EventId}) for tenant {TenantSlug}")]
    private static partial void LogDuplicateEvent(ILogger logger, string eventType, Guid eventId, string tenantSlug);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Rejected commerce event {EventType} ({EventId}) for unknown tenant {TenantSlug}")]
    private static partial void LogUnknownTenant(ILogger logger, string eventType, Guid eventId, string tenantSlug);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Deferring capture for payment {PaymentId} ({EventId}) until order {OrderId} is projected for tenant {TenantSlug}")]
    private static partial void LogPendingCapture(
        ILogger logger, string paymentId, string orderId, string tenantSlug, Guid eventId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Applied commerce event {EventType} ({EventId}) for tenant {TenantSlug}, but flushing the outbox failed; the envelope stays in durable storage and is recovered by Wolverine's durability recovery, possibly after a delay")]
    private static partial void LogOutboxFlushFailed(
        ILogger logger, Exception exception, string eventType, Guid eventId, string tenantSlug);
}
