namespace OneBiz.Platform.Data.Entities;

/// <summary>
/// Immutable commission ledger entry recorded for a captured commerce payment.
/// Stores the plan code and fee rate in effect when the payment was captured so later plan changes
/// never rewrite historical billing; corrections are appended as new entries.
/// </summary>
public sealed class CommissionEntry
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid TenantId { get; init; }

    public Tenant? Tenant { get; init; }

    public Guid SourceEventId { get; init; }

    public required string PaymentId { get; init; }

    public required string OrderId { get; init; }

    public required string CurrencyCode { get; init; }

    public decimal CapturedAmount { get; init; }

    public required string PlanCode { get; init; }

    public decimal RatePercent { get; init; }

    public decimal CommissionAmount { get; init; }

    /// <summary>First day of the UTC month of <see cref="CapturedAt"/>, used to group monthly statements.</summary>
    public DateOnly Period { get; init; }

    public DateTimeOffset CapturedAt { get; init; }

    public DateTimeOffset RecordedAt { get; init; }
}
