using System.Text.Json.Serialization;

namespace OneBiz.Contracts;

/// <summary>
/// A commerce domain event published by a tenant's Medusa store. Carries <see cref="TenantSlug"/> rather than
/// a control-plane tenant ID because each store only knows its slug and the Platform resolves it on consume.
/// Because all stores share one broker user in this POC, a store could claim another tenant's slug; production
/// requires one broker user per store with RabbitMQ topic permissions scoped to its own routing keys.
/// </summary>
public interface ICommerceEvent
{
    Guid EventId { get; }
    string TenantSlug { get; }
    string Type { get; }
    DateTimeOffset OccurredAt { get; }
}

/// <summary>Emitted when a customer completes checkout in a tenant's Medusa store.</summary>
public sealed record CommerceOrderPlaced(
    [property: JsonPropertyName("event_id")] Guid EventId,
    [property: JsonPropertyName("tenant_slug")] string TenantSlug,
    [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("payload")] CommerceOrderPlacedPayload Payload) : ICommerceEvent
{
    [JsonPropertyName("type")]
    public string Type => EventTypes.CommerceOrderPlaced;
}

public sealed record CommerceOrderPlacedPayload(
    [property: JsonPropertyName("order_id")] string OrderId,
    [property: JsonPropertyName("display_id")] int DisplayId,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("currency_code")] string CurrencyCode,
    [property: JsonPropertyName("total")]
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    decimal Total,
    [property: JsonPropertyName("customer_id")] string? CustomerId);

/// <summary>Emitted when a customer record is created in a tenant's Medusa store.</summary>
public sealed record CommerceCustomerCreated(
    [property: JsonPropertyName("event_id")] Guid EventId,
    [property: JsonPropertyName("tenant_slug")] string TenantSlug,
    [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("payload")] CommerceCustomerCreatedPayload Payload) : ICommerceEvent
{
    [JsonPropertyName("type")]
    public string Type => EventTypes.CommerceCustomerCreated;
}

public sealed record CommerceCustomerCreatedPayload(
    [property: JsonPropertyName("customer_id")] string CustomerId,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("has_account")] bool HasAccount);

/// <summary>Emitted when a payment is fully captured for an order in a tenant's Medusa store.</summary>
public sealed record CommercePaymentCaptured(
    [property: JsonPropertyName("event_id")] Guid EventId,
    [property: JsonPropertyName("tenant_slug")] string TenantSlug,
    [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("payload")] CommercePaymentCapturedPayload Payload) : ICommerceEvent
{
    [JsonPropertyName("type")]
    public string Type => EventTypes.CommercePaymentCaptured;
}

public sealed record CommercePaymentCapturedPayload(
    [property: JsonPropertyName("payment_id")] string PaymentId,
    [property: JsonPropertyName("order_id")] string OrderId,
    [property: JsonPropertyName("amount")]
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    decimal Amount,
    [property: JsonPropertyName("currency_code")] string CurrencyCode,
    [property: JsonPropertyName("captured_at")] DateTimeOffset CapturedAt);
