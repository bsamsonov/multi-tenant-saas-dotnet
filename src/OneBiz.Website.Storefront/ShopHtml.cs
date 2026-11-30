using System.Globalization;
using Microsoft.AspNetCore.Html;

namespace OneBiz.Website.Storefront;

/// <summary>Small HTML helpers shared by the views.</summary>
public static class ShopHtml
{
    /// <summary>
    /// A price as <c>€6.00</c> for the eye, with the contract text <c>6.00 EUR</c> visually hidden next to it (screen readers read
    /// that one and external checks find it). <paramref name="cssClass"/> is a fixed class name chosen by the view.
    /// </summary>
    public static IHtmlContent Price(Price? price, string cssClass)
    {
        if (price is null)
        {
            return HtmlString.Empty;
        }

        var builder = new HtmlContentBuilder();
        builder.AppendHtml("<span class=\"" + cssClass + "\"><span aria-hidden=\"true\">");
        builder.Append(price.FormatShort());
        builder.AppendHtml("</span><span class=\"shop-visually-hidden\">");
        builder.Append(price.Format());
        builder.AppendHtml("</span></span>");
        return builder;
    }

    /// <summary>The English name of an ISO country code, or the code itself when it is unknown.</summary>
    public static string CountryName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return string.Empty;
        }

        try
        {
            return new RegionInfo(code.Trim().ToUpperInvariant()).EnglishName;
        }
        catch (ArgumentException)
        {
            return code.Trim().ToUpperInvariant();
        }
    }

    /// <summary>True when the variants have different prices, so the shown (lowest) price is a "from" price.</summary>
    public static bool HasPriceRange(StoreProduct product) =>
        product.Variants.Select(v => v.Price?.Amount).OfType<decimal>().Distinct().Skip(1).Any();

    /// <summary>The short price text only, for places where it is part of a label (for example a select option).</summary>
    public static string PriceText(Price? price) => price is null ? string.Empty : price.FormatShort();

    /// <summary>Humanises a payment provider id such as <c>pp_system_default</c>; the system provider is "Pay on delivery".</summary>
    public static string PaymentLabel(string providerId) => providerId switch
    {
        "pp_system_default" => "Pay on delivery",
        _ => ToTitle(providerId),
    };

    public static string? PaymentNote(string providerId) => providerId == "pp_system_default"
        ? "You pay when your order arrives. We do not ask for any card details on this site."
        : null;

    private static string ToTitle(string id)
    {
        var text = id.StartsWith("pp_", StringComparison.Ordinal) ? id[3..] : id;
        text = text.Replace('_', ' ').Replace('-', ' ').Trim();
        return text.Length == 0 ? id : char.ToUpperInvariant(text[0]) + text[1..];
    }
}
