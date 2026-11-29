using Microsoft.Extensions.Options;

namespace OneBiz.Website.Sso;

public sealed class SiteSsoOptions
{
    public const string SectionName = "OneBiz:SiteSso";
    public const string Scheme = "OneBiz";
    public const string DisplayName = "OneBiz";
    public const string CorrelationCookieName = "onebiz-site-corr.";
    public const string NonceCookieName = "onebiz-site-nonce.";
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromMinutes(30);

    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public bool RequireHttpsMetadata { get; set; } = true;

    public TimeSpan SessionLifetime { get; set; } = DefaultSessionLifetime;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Authority)
        && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret);

    public void Validate()
    {
        if (SessionLifetime <= TimeSpan.Zero)
        {
            throw new OptionsValidationException(
                Options.DefaultName,
                typeof(SiteSsoOptions),
                [$"{SectionName}:SessionLifetime must be greater than zero."]);
        }
    }
}
