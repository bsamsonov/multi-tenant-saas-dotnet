using System.Text.RegularExpressions;
using OrchardCore.ContentManagement;

namespace OneBiz.Website.Storefront;

/// <summary>
/// The content of one landing page block. All five shop widget types (<see cref="ShopBlocks"/>) carry this part and use the
/// properties their template needs; the editor shows only those. Every value is HTML-encoded when rendered and the URLs pass
/// <see cref="ShopBlocks.SafeUrl"/>.
/// </summary>
public sealed class ShopBlockPart : ContentPart
{
    public string? Eyebrow { get; set; }

    public string? Title { get; set; }

    public string? Text { get; set; }

    public string? ImageUrl { get; set; }

    public string? ButtonText { get; set; }

    public string? ButtonUrl { get; set; }

    public string? SecondaryButtonText { get; set; }

    public string? SecondaryButtonUrl { get; set; }

    /// <summary>Highlights only: up to four lines, each <c>Title | Text</c>.</summary>
    public string? Items { get; set; }
}

public sealed record ShopHighlight(string Title, string? Text);

public static partial class ShopBlocks
{
    public const string Hero = "ShopHero";
    public const string Highlights = "ShopHighlights";
    public const string Categories = "ShopCategories";
    public const string Story = "ShopStory";
    public const string Callout = "ShopCallout";
    public const int MaxHighlights = 4;
    public const int MaxText = 1000;
    public const int MaxShort = 200;
    public const int MaxUrl = 500;
    public const int MaxItems = 2000;

    public static readonly IReadOnlyList<string> Types = [Hero, Highlights, Categories, Story, Callout];

    /// <summary>The properties of <see cref="ShopBlockPart"/> a widget type uses, in editor order.</summary>
    public static IReadOnlyList<string> FieldsOf(string contentType) => contentType switch
    {
        Hero => [nameof(ShopBlockPart.Eyebrow), nameof(ShopBlockPart.Title), nameof(ShopBlockPart.Text), nameof(ShopBlockPart.ImageUrl),
            nameof(ShopBlockPart.ButtonText), nameof(ShopBlockPart.ButtonUrl), nameof(ShopBlockPart.SecondaryButtonText), nameof(ShopBlockPart.SecondaryButtonUrl)],
        Highlights => [nameof(ShopBlockPart.Title), nameof(ShopBlockPart.Items)],
        Categories => [nameof(ShopBlockPart.Title)],
        Story => [nameof(ShopBlockPart.Title), nameof(ShopBlockPart.Text), nameof(ShopBlockPart.ImageUrl), nameof(ShopBlockPart.ButtonText), nameof(ShopBlockPart.ButtonUrl)],
        Callout => [nameof(ShopBlockPart.Title), nameof(ShopBlockPart.Text), nameof(ShopBlockPart.ButtonText), nameof(ShopBlockPart.ButtonUrl)],
        _ => [],
    };

    public static int MaxLengthOf(string field) => field switch
    {
        nameof(ShopBlockPart.Text) => MaxText,
        nameof(ShopBlockPart.Items) => MaxItems,
        nameof(ShopBlockPart.ImageUrl) or nameof(ShopBlockPart.ButtonUrl) or nameof(ShopBlockPart.SecondaryButtonUrl) => MaxUrl,
        _ => MaxShort,
    };

    public static bool IsUrlField(string field) =>
        field is nameof(ShopBlockPart.ImageUrl) or nameof(ShopBlockPart.ButtonUrl) or nameof(ShopBlockPart.SecondaryButtonUrl);

    /// <summary>
    /// Returns the URL when it is a site-relative path (<c>/x</c>, never <c>//x</c> or <c>/\x</c>), a plain <c>#anchor</c> or an
    /// absolute http(s) URL; otherwise null. Anything with whitespace or control characters is refused.
    /// </summary>
    public static string? SafeUrl(string? value)
    {
        var url = value?.Trim();
        if (string.IsNullOrEmpty(url) || url.Length > MaxUrl || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\'))
        {
            return null;
        }

        if (url[0] == '/')
        {
            return url.Length > 1 && url[1] == '/' ? null : url;
        }

        if (url[0] == '#')
        {
            return AnchorPattern().IsMatch(url) ? url : null;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrEmpty(uri.Host)
                ? url
                : null;
    }

    /// <summary>Turns an already validated URL into a link: site-relative paths get the site's path base, the rest stays as it is.</summary>
    public static string? Link(Func<string, string> href, string? safeUrl) =>
        safeUrl is null ? null : safeUrl[0] == '/' ? href("~" + safeUrl) : safeUrl;

    public static IReadOnlyList<ShopHighlight> ParseHighlights(string? items)
    {
        var result = new List<ShopHighlight>();
        foreach (var line in (items ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (result.Count >= MaxHighlights)
            {
                break;
            }

            var separator = line.IndexOf('|', StringComparison.Ordinal);
            var title = (separator < 0 ? line : line[..separator]).Trim();
            var text = separator < 0 ? null : line[(separator + 1)..].Trim();
            if (title.Length > 0)
            {
                result.Add(new ShopHighlight(title, string.IsNullOrEmpty(text) ? null : text));
            }
        }

        return result;
    }

    [GeneratedRegex(@"^#[A-Za-z][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AnchorPattern();
}
