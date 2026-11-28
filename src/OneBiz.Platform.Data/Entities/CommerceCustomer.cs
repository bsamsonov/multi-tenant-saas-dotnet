namespace OneBiz.Platform.Data.Entities;

/// <summary>
/// Control-plane read model of a customer created in a tenant's Medusa store.
/// Projected asynchronously from commerce integration events; Medusa remains the source of truth.
/// </summary>
public sealed class CommerceCustomer
{
    public Guid TenantId { get; init; }

    public Tenant? Tenant { get; init; }

    public required string CustomerId { get; init; }

    public string? Email { get; set; }

    public bool HasAccount { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }
}
