namespace OneBiz.Platform.Data.Entities;

/// <summary>A captured payment waiting for its order to be projected.</summary>
public sealed class CommercePendingCapture
{
    public Guid TenantId { get; init; }

    public Tenant? Tenant { get; init; }

    public required string OrderId { get; init; }

    public required string PaymentId { get; init; }

    public decimal Amount { get; init; }

    public required string CurrencyCode { get; init; }

    public DateTimeOffset CapturedAt { get; init; }

    public DateTimeOffset ReceivedAt { get; init; }
}
