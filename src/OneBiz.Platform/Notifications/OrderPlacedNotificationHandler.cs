using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OneBiz.Platform.Data;
using OneBiz.Platform.Tenancy;
using OneBiz.ServiceDefaults;
using Wolverine.Attributes;

namespace OneBiz.Platform.Notifications;

/// <summary>
/// Wolverine handler for <see cref="OrderPlacedNotification"/> on the durable <c>order-notifications</c> local queue.
/// Delegates to <see cref="IOrderPlacedNotificationService"/> resolved from the message's DI scope so
/// <see cref="TenantContext"/> and <see cref="NotificationOptions"/> remain internal.
/// </summary>
[WolverineHandler]
public static class OrderPlacedNotificationHandler
{
    public static Task HandleAsync(
        OrderPlacedNotification message,
        IOrderPlacedNotificationService service,
        CancellationToken cancellationToken) =>
        service.HandleAsync(message, cancellationToken);
}

/// <summary>Loads tenant and order state under RLS and emails the store owner about a newly placed order.</summary>
public interface IOrderPlacedNotificationService
{
    Task HandleAsync(OrderPlacedNotification message, CancellationToken cancellationToken);
}

/// <summary>
/// Loads tenant and order details under RLS and emails the store owner about a newly placed order.
/// Delivery is at-least-once: if the process crashes after SMTP accepts the message but before the local durable
/// queue acknowledges it, Wolverine replays the handler and the deterministic <c>Message-Id</c> lets mail clients
/// collapse duplicate deliveries.
/// </summary>
internal sealed partial class OrderPlacedNotificationService(
    PlatformDbContext db,
    TenantContext tenantContext,
    IOwnerMailer mailer,
    IOptions<NotificationOptions> options,
    ILogger<OrderPlacedNotificationService> logger) : IOrderPlacedNotificationService
{
    public async Task HandleAsync(OrderPlacedNotification message, CancellationToken cancellationToken)
    {
        // Set tenant context before opening any database connection so TenantConnectionInterceptor
        // applies app.tenant_id and RLS restricts the commerce_orders read to this tenant alone.
        tenantContext.Set(message.TenantSlug, message.TenantId);

        // The address lives in a tenant-owned table with forced RLS; the tenant name comes from the catalog.
        var tenantName = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == message.TenantId)
            .Select(t => t.Name)
            .SingleOrDefaultAsync(cancellationToken);
        var notificationEmail = await db.TenantNotificationSettings
            .AsNoTracking()
            .Where(s => s.TenantId == message.TenantId)
            .Select(s => s.Email)
            .SingleOrDefaultAsync(cancellationToken);

        if (tenantName is not null)
        {
            // Confirmed by the registry lookup above; the same tags are also set by TenantContext.Set.
            TenantTelemetry.Tag(Activity.Current, message.TenantId, message.TenantSlug);
        }

        if (tenantName is null || string.IsNullOrWhiteSpace(notificationEmail))
        {
            LogMissingNotificationEmail(logger, message.OrderId, message.TenantSlug);
            return;
        }

        var order = await db.CommerceOrders
            .AsNoTracking()
            .Where(o => o.TenantId == message.TenantId && o.OrderId == message.OrderId)
            .Select(o => new { o.DisplayId, o.Email, o.Total, o.CurrencyCode, o.PlacedAt })
            .SingleOrDefaultAsync(cancellationToken);

        if (order is null)
        {
            LogOrderNotFound(logger, message.OrderId, message.TenantSlug);
            return;
        }

        var subject = FormattableString.Invariant($"New order #{order.DisplayId} in {tenantName}");
        var amount = FormattableString.Invariant($"{order.Total:F2} {order.CurrencyCode.ToUpperInvariant()}");
        var customer = string.IsNullOrWhiteSpace(order.Email) ? "guest" : order.Email;
        var placedAt = order.PlacedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var baseUrl = options.Value.AppBaseUrl.TrimEnd('/');
        // A shell route, not the Medusa admin itself: it switches to the order's tenant after a membership check and a click.
        var orderUrl = $"{baseUrl}/open/{Uri.EscapeDataString(message.TenantSlug)}/orders/{Uri.EscapeDataString(message.OrderId)}";
        var messageId = $"<order-{message.OrderId}.{message.TenantSlug}@onebiz.test>";

        var body = string.Create(CultureInfo.InvariantCulture,
            $"""
            A new order has been placed in {tenantName}.

            Order: #{order.DisplayId}
            Total: {amount}
            Customer: {customer}
            Placed at: {placedAt}
            View order: {orderUrl}
            """);

        await mailer.SendAsync(new OwnerMail(notificationEmail, subject, body, messageId), cancellationToken);
        LogOrderNotificationSent(logger, message.OrderId, message.TenantSlug);
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Skipping order notification for order {OrderId} in tenant {TenantSlug}: tenant has no notification email")]
    private static partial void LogMissingNotificationEmail(ILogger logger, string orderId, string tenantSlug);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Skipping order notification: order {OrderId} was not found in tenant {TenantSlug}")]
    private static partial void LogOrderNotFound(ILogger logger, string orderId, string tenantSlug);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Sent new-order notification for order {OrderId} in tenant {TenantSlug}")]
    private static partial void LogOrderNotificationSent(ILogger logger, string orderId, string tenantSlug);
}
