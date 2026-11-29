namespace OneBiz.Website.Storefront;

/// <summary>Bound from <c>OneBiz:Storefront</c>.</summary>
public sealed class StorefrontOptions
{
    public const string SectionName = "OneBiz:Storefront";

    public static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromSeconds(60);

    /// <summary>How long successful store results are cached. Non-positive values fall back to the default.</summary>
    public TimeSpan CacheDuration { get; set; } = DefaultCacheDuration;

    public TimeSpan EffectiveCacheDuration => CacheDuration > TimeSpan.Zero ? CacheDuration : DefaultCacheDuration;
}
