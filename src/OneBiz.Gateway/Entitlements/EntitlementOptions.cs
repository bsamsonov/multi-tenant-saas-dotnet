namespace OneBiz.Gateway.Entitlements;

internal sealed class EntitlementOptions
{
    public TimeSpan Expiration { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan LocalExpiration { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan PlanExpiration { get; set; } = TimeSpan.FromMinutes(10);
}
