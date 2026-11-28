namespace OneBiz.Platform.Data.Entities;

/// <summary>
/// Control-plane read model of an order placed in a tenant's Medusa store.
/// Projected asynchronously from commerce integration events; Medusa remains the source of truth.
/// </summary>
public sealed class CommerceOrder
{
    public Guid TenantId { get; init; }

    public Tenant? Tenant { get; init; }

    public required string OrderId { get; init; }

    public int DisplayId { get; set; }

    public string? Email { get; set; }

    public required string CurrencyCode { get; set; }

    public decimal Total { get; set; }

    public string? CustomerId { get; set; }

    public CommercePaymentStatus PaymentStatus { get; set; } = CommercePaymentStatus.Awaiting;

    public decimal? CapturedAmount { get; set; }

    public DateTimeOffset PlacedAt { get; set; }

    public DateTimeOffset? CapturedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum CommercePaymentStatus
{
    Awaiting,
    Captured,
}
