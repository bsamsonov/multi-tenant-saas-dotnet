namespace OneBiz.Platform.Data.Entities;

/// <summary>
/// A customer business. <see cref="Slug"/> equals the alias of the tenant's organization in Keycloak,
/// which is how a token's "organization" claim is mapped to this row.
/// </summary>
public sealed class Tenant
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public required string Slug { get; init; }

    public required string Name { get; set; }

    /// <summary>Which release ring gets new versions first. Canary tenants get them before stable ones.</summary>
    public ReleaseChannel ReleaseChannel { get; set; } = ReleaseChannel.Stable;

    /// <summary>
    /// Address that receives operational notifications such as new-order alerts.
    /// Stored on the tenant rather than looked up in Keycloak at send time so sending stays off the identity
    /// provider's hot path, remains deterministic in tests, and lets owners change the address without
    /// changing identity-provider membership.
    /// </summary>
    public string? NotificationEmail { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public List<Subscription> Subscriptions { get; } = [];

    public CommerceStore? CommerceStore { get; set; }
}

public enum ReleaseChannel
{
    Stable,
    Canary,
}
