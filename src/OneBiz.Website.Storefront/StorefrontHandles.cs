using System.Text.RegularExpressions;

namespace OneBiz.Website.Storefront;

/// <summary>The one definition of a product handle the site serves. Used by the product route and by the grid links.</summary>
public static partial class StorefrontHandles
{
    public const int MaxLength = 100;

    public static bool IsValid(string? handle) =>
        handle is { Length: > 0 and <= MaxLength } && HandlePattern().IsMatch(handle);

    // \z, not $: a trailing newline must not pass.
    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex HandlePattern();
}
