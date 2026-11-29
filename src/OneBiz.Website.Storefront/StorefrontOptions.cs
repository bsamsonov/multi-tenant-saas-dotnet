namespace OneBiz.Website.Storefront;

/// <summary>Bound from <c>OneBiz:Storefront</c>.</summary>
public sealed class StorefrontOptions
{
    public const string SectionName = "OneBiz:Storefront";

    public static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromSeconds(60);

    /// <summary>How long successful store results are cached. Non-positive values fall back to the default.</summary>
    public TimeSpan CacheDuration { get; set; } = DefaultCacheDuration;

    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Overall budget of one store call including retries. Non-positive values fall back to the default.</summary>
    public TimeSpan RequestTimeout { get; set; } = DefaultRequestTimeout;

    public TimeSpan EffectiveRequestTimeout => RequestTimeout > TimeSpan.Zero ? RequestTimeout : DefaultRequestTimeout;

    public TimeSpan EffectiveCacheDuration => CacheDuration > TimeSpan.Zero ? CacheDuration : DefaultCacheDuration;
}
