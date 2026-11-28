namespace OneBiz.Platform.Data.Entities;

/// <summary>
/// Deduplication record for an external integration event applied to the control plane.
/// Inserted in the same database transaction as the read-model projection so redeliveries are no-ops.
/// </summary>
public sealed class InboxEvent
{
    public Guid TenantId { get; init; }

    public Tenant? Tenant { get; init; }

    public Guid EventId { get; init; }

    public required string Type { get; init; }

    public DateTimeOffset ReceivedAt { get; init; }
}
