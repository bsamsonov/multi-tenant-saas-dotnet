namespace OneBiz.Website.Storefront;

/// <summary>
/// Shop details shown by the shop theme (header, footer, announcement strip). Stored on the site settings; every value is
/// optional and an empty block is not rendered.
/// </summary>
public sealed class ShopSettings
{
    public const int MaxShort = 120;
    public const int MaxLong = 1000;

    public string? BrandName { get; set; }

    public string? Tagline { get; set; }

    public string? About { get; set; }

    public string? Email { get; set; }

    public string? Phone { get; set; }

    public string? Address { get; set; }

    public string? OpeningHours { get; set; }

    public string? Announcement { get; set; }

    /// <summary>A name from <see cref="ShopPalettes.All"/>; empty or unknown values render as <see cref="ShopPalettes.Default"/>.</summary>
    public string? Palette { get; set; }
}
