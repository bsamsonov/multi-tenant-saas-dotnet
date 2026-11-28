namespace OneBiz.Platform.Notifications;

/// <summary>
/// Platform-internal command enqueued in the projection's transactional outbox when a new order is inserted,
/// decoupling SMTP delivery from the RabbitMQ commerce consumer transaction.
/// Public because Wolverine compiles generated handlers in a separate assembly; not part of <c>OneBiz.Contracts</c>.
/// </summary>
public sealed record OrderPlacedNotification(Guid TenantId, string TenantSlug, string OrderId);
