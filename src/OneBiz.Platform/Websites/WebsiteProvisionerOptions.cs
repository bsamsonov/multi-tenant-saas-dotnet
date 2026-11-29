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

    public bool IsValid =>
        BaseUrl is { IsAbsoluteUri: true } url
        && (url.Scheme == Uri.UriSchemeHttps
            || url.Scheme == Uri.UriSchemeHttp
            || string.Equals(url.Scheme, "https+http", StringComparison.OrdinalIgnoreCase)
            || string.Equals(url.Scheme, "http+https", StringComparison.OrdinalIgnoreCase))
        && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret);
}
