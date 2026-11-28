namespace OneBiz.Platform.Data.Entities;

/// <summary>
/// A tenant's dedicated commerce store (Medusa silo). Provisioning registers the store URL and storefront
/// publishable key here; the gateway reads them through the control plane to route store API calls.
/// </summary>
public sealed class CommerceStore
{
    public Guid TenantId { get; init; }

    public Tenant? Tenant { get; init; }

    public required string Url { get; set; }

    public required string PublishableKey { get; set; }

    public DateTimeOffset RegisteredAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }
}
