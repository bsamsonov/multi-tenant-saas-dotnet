namespace OneBiz.Platform.Data.Entities;

/// <summary>
/// Operational notification settings of a tenant, kept in a tenant-owned table with forced row-level security
/// so the application role can read only the current tenant's address (the <c>tenants</c> catalog has no RLS).
/// The address receives alerts such as new orders. It is stored here rather than looked up in Keycloak at send time
/// so sending stays off the identity provider's hot path and owners can change it without changing membership.
/// </summary>
public sealed class TenantNotificationSettings
{
    public Guid TenantId { get; init; }

    public Tenant? Tenant { get; init; }

    public required string Email { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
