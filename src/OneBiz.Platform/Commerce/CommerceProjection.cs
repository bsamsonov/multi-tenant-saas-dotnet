using Microsoft.EntityFrameworkCore;
using OneBiz.Contracts;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Tenancy;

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
/// Deduplicates through <c>inbox_events</c> in the same database transaction as the read-model write
/// so redeliveries never re-apply an event and failures roll back the inbox entry cleanly.
/// </summary>
internal sealed partial class CommerceProjection(
    PlatformDbContext db,
    TenantContext tenantContext,
    TimeProvider time,
    ILogger<CommerceProjection> logger) : ICommerceProjection
{
    public Task HandleAsync(CommerceOrderPlaced message, CancellationToken cancellationToken) =>
        ApplyAsync(message, async (tenantId, now, ct) =>
        {
            var payload = message.Payload;
            var order = await db.CommerceOrders
                .SingleOrDefaultAsync(o => o.TenantId == tenantId && o.OrderId == payload.OrderId, ct);

            if (order is null)
            {
                db.CommerceOrders.Add(new CommerceOrder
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
                });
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
        }, cancellationToken);

    public Task HandleAsync(CommerceCustomerCreated message, CancellationToken cancellationToken) =>
        ApplyAsync(message, async (tenantId, now, ct) =>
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
        ApplyAsync(message, async (tenantId, now, ct) =>
        {
            var payload = message.Payload;
            var order = await db.CommerceOrders
                .SingleOrDefaultAsync(o => o.TenantId == tenantId && o.OrderId == payload.OrderId, ct);

            if (order is null)
            {
                LogOrderNotProjected(logger, payload.OrderId, message.TenantSlug, message.Type, message.EventId);
                throw new OrderNotProjectedException(payload.OrderId, message.TenantSlug);
            }

            order.PaymentStatus = CommercePaymentStatus.Captured;
            order.CapturedAmount = payload.Amount;
            order.CapturedAt = payload.CapturedAt;
            order.UpdatedAt = now;
        }, cancellationToken);

    private async Task ApplyAsync(
        ICommerceEvent message,
        Func<Guid, DateTimeOffset, CancellationToken, Task> project,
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

        var resolvedTenantId = tenantId.Value;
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
                LogDuplicateEvent(logger, message.Type, message.EventId, message.TenantSlug);
                await transaction.CommitAsync(cancellationToken);
                return;
            }

            await project(resolvedTenantId, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            LogEventApplied(logger, message.Type, message.EventId, message.TenantSlug);
        });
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

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Order {OrderId} is not yet projected for tenant {TenantSlug} while handling {EventType} ({EventId})")]
    private static partial void LogOrderNotProjected(
        ILogger logger, string orderId, string tenantSlug, string eventType, Guid eventId);
}
