using OrchardCore.ContentManagement;

namespace OneBiz.Website.Storefront;

/// <summary>Settings of the "Product grid" widget.</summary>
public sealed class ProductGridPart : ContentPart
{
    public const int DefaultLimit = 12;
    public const int MaxHeadingLength = 100;

    public string? Heading { get; set; }

    public int Limit { get; set; } = DefaultLimit;
}
