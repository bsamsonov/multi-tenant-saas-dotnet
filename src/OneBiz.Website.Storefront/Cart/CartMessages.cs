namespace OneBiz.Website.Storefront;

/// <summary>
/// The messages a redirect can carry to the cart page, by a short code from this fixed list. A query value that is not on the
/// list shows nothing; store text is never shown to the visitor.
/// </summary>
public static class CartMessages
{
    public const string QueryName = "m";
    public const string Added = "added";
    public const string Updated = "updated";
    public const string Removed = "removed";
    public const string OutOfStock = "stock";
    public const string Invalid = "invalid";
    public const string Gone = "gone";

    private static readonly Dictionary<string, string> Texts = new(StringComparer.Ordinal)
    {
        [Added] = "Added to your cart.",
        [Updated] = "Your cart has been updated.",
        [Removed] = "The item was removed from your cart.",
        [OutOfStock] = "Sorry, we do not have that many in stock.",
        [Invalid] = "That request could not be processed. Please check the quantity and try again.",
        [Gone] = "Your cart is no longer available. Please add your items again.",
    };

    public static string? Resolve(string? code) =>
        code is not null && Texts.TryGetValue(code, out var text) ? text : null;

    public static string CodeFor(CartChange change, string success) => change switch
    {
        CartChange.Done => success,
        CartChange.OutOfStock => OutOfStock,
        _ => Invalid,
    };
}
