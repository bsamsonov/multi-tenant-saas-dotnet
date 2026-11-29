namespace OneBiz.Platform.Websites;

/// <summary>
/// Configuration for calling the website host's desired-state provisioning API using the dedicated
/// confidential client <c>onebiz-site-provisioner</c>. Token endpoint URLs reuse <c>Keycloak:Provisioner</c>.
/// </summary>
internal sealed class WebsiteProvisionerOptions
{
    public const string Section = "Website:Provisioner";

    public Uri BaseUrl { get; set; } = new("https+http://website");

    public string ClientId { get; set; } = "onebiz-site-provisioner";

    public string ClientSecret { get; set; } = string.Empty;

    public bool ResyncOnStartup { get; set; } = true;

    /// <summary>How often the startup resync tries one tenant when reconciling it fails with a transient error (1 = no retry).</summary>
    public int ResyncTenantAttempts { get; set; } = 4;

    /// <summary>Wait before the first retry of a tenant in the startup resync; every further retry waits twice as long as the one before.</summary>
    public TimeSpan ResyncTenantRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Upper bound for <see cref="ResyncTenantAttempts"/>.</summary>
    internal const int MaxResyncTenantAttempts = 20;

    /// <summary>Upper bound for <see cref="ResyncTenantRetryDelay"/> and for the doubled delay between attempts.</summary>
    internal static readonly TimeSpan MaxResyncTenantRetryDelay = TimeSpan.FromMinutes(1);

    internal const string ConnectionRulesMessage =
        $"{Section} needs an absolute BaseUrl, ClientId and ClientSecret.";

    internal static readonly string ResyncRetryRulesMessage =
        $"{Section}:{nameof(ResyncTenantAttempts)} must be between 1 and {MaxResyncTenantAttempts} "
        + $"and {Section}:{nameof(ResyncTenantRetryDelay)} must be between 00:00:00 and {MaxResyncTenantRetryDelay}.";

    public bool IsValid => HasValidConnection && HasValidResyncRetry;

    internal bool HasValidConnection =>
        BaseUrl is { IsAbsoluteUri: true } url
        && (url.Scheme == Uri.UriSchemeHttps
            || url.Scheme == Uri.UriSchemeHttp
            || string.Equals(url.Scheme, "https+http", StringComparison.OrdinalIgnoreCase)
            || string.Equals(url.Scheme, "http+https", StringComparison.OrdinalIgnoreCase))
        && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret);

    internal bool HasValidResyncRetry =>
        ResyncTenantAttempts is >= 1 and <= MaxResyncTenantAttempts
        && ResyncTenantRetryDelay >= TimeSpan.Zero
        && ResyncTenantRetryDelay <= MaxResyncTenantRetryDelay;
}
