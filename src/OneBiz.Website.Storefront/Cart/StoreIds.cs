using System.Text.RegularExpressions;

namespace OneBiz.Website.Storefront;

/// <summary>
/// Patterns of the Medusa ids that become URL segments or request values (cart, line item, variant, shipping option,
/// payment collection, order). Anything else is rejected before it reaches the store.
/// </summary>
public static partial class StoreIds
{
    public const int MaxLength = 80;

    /// <summary>A prefixed Medusa id such as <c>variant_01J9XYZABC</c> or <c>pay_col_01J9XYZABC</c>.</summary>
    public static bool IsValid(string? id) =>
        id is { Length: > 0 and <= MaxLength } && IdPattern().IsMatch(id);

    /// <summary>A cart id: <c>cart_</c> followed by 10 to 64 letters and digits.</summary>
    public static bool IsCartId(string? id) =>
        id is { Length: > 0 and <= MaxLength } && CartIdPattern().IsMatch(id);

    public static string Escape(string id) => Uri.EscapeDataString(id);

    // \z, not $: a trailing newline must not pass.
    [GeneratedRegex(@"^[a-z]{2,12}(?:_[a-z]{2,12})*_[A-Za-z0-9]{10,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^cart_[A-Za-z0-9]{10,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CartIdPattern();
}
