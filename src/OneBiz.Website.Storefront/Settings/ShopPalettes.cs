namespace OneBiz.Website.Storefront;

/// <summary>
/// The colour palettes of the shop theme: a fixed list. Only a name from this list ever reaches the markup (the layout writes it
/// into <c>data-palette</c> on the html element and shop.css has a block per name); a stored value that is not on the list,
/// whatever it contains, renders as <see cref="Default"/>.
/// </summary>
public static class ShopPalettes
{
    public const string Terracotta = "terracotta";
    public const string Plum = "plum";
    public const string Default = Terracotta;

    public static IReadOnlyList<string> All { get; } = [Terracotta, Plum];

    /// <summary>The listed palette that equals <paramref name="stored"/> (ignoring case and outer spaces), else the default.</summary>
    public static string Resolve(string? stored)
    {
        var wanted = stored?.Trim();
        foreach (var palette in All)
        {
            if (string.Equals(palette, wanted, StringComparison.OrdinalIgnoreCase))
            {
                return palette;
            }
        }

        return Default;
    }

    public static bool IsListed(string? value) =>
        All.Any(palette => string.Equals(palette, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The label of a listed palette in the settings editor.</summary>
    public static string Label(string palette) => palette switch
    {
        Plum => "Plum",
        _ => "Terracotta",
    };
}
