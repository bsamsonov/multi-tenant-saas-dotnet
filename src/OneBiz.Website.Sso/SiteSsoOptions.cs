namespace OneBiz.Website.Sso;

public sealed class SiteSsoOptions
{
    public const string SectionName = "OneBiz:SiteSso";
    public const string Scheme = "OneBiz";
    public const string DisplayName = "OneBiz";
    public const string CorrelationCookieName = "onebiz-site-corr.";
    public const string NonceCookieName = "onebiz-site-nonce.";

    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public bool RequireHttpsMetadata { get; set; } = true;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Authority)
        && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret);
}
