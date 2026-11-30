namespace OneBiz.Gateway.RateLimiting;

internal sealed class RateLimitOptions
{
    public static TimeSpan ReplenishmentPeriod => TimeSpan.FromSeconds(10);

    public TimeSpan FailureCooldown { get; set; } = TimeSpan.FromSeconds(5);

    public int Free { get; set; } = 60;

    public int Growth { get; set; } = 300;

    public int Pro { get; set; } = 1200;

    public int Business { get; set; } = 3000;

    public int Enterprise { get; set; } = 10000;

    public int Anonymous { get; set; } = 30;

    /// <summary>Per IP on the tenant sites: one shop page is an HTML document plus a dozen styles and photos.</summary>
    public int Sites { get; set; } = 600;

    public int Billing { get; set; } = 5;

    public (string Plan, int Limit) Resolve(string? plan) => plan switch
    {
        "growth" => ("growth", Growth),
        "pro" => ("pro", Pro),
        "business" => ("business", Business),
        "enterprise" => ("enterprise", Enterprise),
        _ => ("free", Free),
    };
}
