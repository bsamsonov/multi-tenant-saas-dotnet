namespace OneBiz.Website.Provisioning;

/// <summary>
/// Per-tenant commerce connection details persisted on the tenant's Orchard Core site settings.
/// </summary>
public sealed class OneBizCommerceSettings
{
    public string StoreUrl { get; set; } = string.Empty;

    public string PublishableKey { get; set; } = string.Empty;
}
