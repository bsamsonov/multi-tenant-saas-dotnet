namespace OneBiz.Platform.Data.Entities;

/// <summary>
/// A tenant on a plan for a period. History is kept: changing the plan ends the current subscription
/// and starts a new one. At most one subscription per tenant is active (enforced by a partial unique index).
/// </summary>
public sealed class Subscription
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid TenantId { get; init; }

    public Tenant? Tenant { get; init; }

    public required string PlanCode { get; set; }

    public Plan? Plan { get; init; }

    public SubscriptionStatus Status { get; set; } = SubscriptionStatus.Active;

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? EndedAt { get; set; }
}

public enum SubscriptionStatus
{
    Active,
    Ended,
}
