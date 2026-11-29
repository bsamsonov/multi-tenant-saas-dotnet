namespace OneBiz.Website.Storefront;

/// <summary>Bound from <c>OneBiz:Storefront</c>.</summary>
public sealed class StorefrontOptions
{
    public const string SectionName = "OneBiz:Storefront";

    public static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan MaxCacheDuration = TimeSpan.FromDays(1);

    public static readonly TimeSpan MinRequestTimeout = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxRequestTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long successful store results are cached (a <see cref="TimeSpan"/> such as <c>00:01:00</c>). Values outside
    /// 0 &lt; value &lt;= 1 day fall back to the default.
    /// </summary>
    public TimeSpan CacheDuration { get; set; } = DefaultCacheDuration;

    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Overall budget of one store call including retries (a <see cref="TimeSpan"/> such as <c>00:00:05</c>). Values
    /// outside 1 second .. 5 minutes fall back to the default.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = DefaultRequestTimeout;

    public TimeSpan EffectiveRequestTimeout => RequestTimeout >= MinRequestTimeout && RequestTimeout <= MaxRequestTimeout ? RequestTimeout : DefaultRequestTimeout;

    public TimeSpan EffectiveCacheDuration => CacheDuration > TimeSpan.Zero && CacheDuration <= MaxCacheDuration ? CacheDuration : DefaultCacheDuration;
}
