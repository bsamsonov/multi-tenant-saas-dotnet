using OrchardCore.ContentManagement.Metadata;
using OrchardCore.ContentManagement.Metadata.Settings;
using OrchardCore.Data.Migration;

namespace OneBiz.Website.Storefront;

/// <summary>Creates the "Product grid" widget content type when the feature is enabled.</summary>
public sealed class Migrations(IContentDefinitionManager contentDefinitionManager) : DataMigration
{
    public const string WidgetTypeName = "ProductGrid";

    public async Task<int> CreateAsync()
    {
        await contentDefinitionManager.AlterPartDefinitionAsync(nameof(ProductGridPart), part => part
            .WithDisplayName("Product grid")
            .WithDescription("Shows the products of the site's own store."));

        await contentDefinitionManager.AlterTypeDefinitionAsync(WidgetTypeName, type => type
            .WithDisplayName("Product grid")
            .Stereotype("Widget")
            .WithPart(nameof(ProductGridPart), part => part.WithPosition("0")));

        return 1;
    }

    /// <summary>The landing page widgets: hero, highlights, categories, story and callout.</summary>
    public async Task<int> UpdateFrom1Async()
    {
        await contentDefinitionManager.AlterPartDefinitionAsync(nameof(ShopBlockPart), part => part
            .WithDisplayName("Shop block")
            .WithDescription("The texts, image and buttons of a landing page block."));

        await AddWidgetAsync(ShopBlocks.Hero, "Shop hero", "A large headline with a photo and up to two buttons.");
        await AddWidgetAsync(ShopBlocks.Highlights, "Shop highlights", "A heading and up to four short selling points.");
        await AddWidgetAsync(ShopBlocks.Categories, "Shop categories", "Tiles for the categories of the store, with a product photo.");
        await AddWidgetAsync(ShopBlocks.Story, "Shop story", "A text next to a photo; the anchor of the Our story link.");
        await AddWidgetAsync(ShopBlocks.Callout, "Shop callout", "A highlighted message with one button.");

        return 2;
    }

    private Task AddWidgetAsync(string name, string displayName, string description) =>
        contentDefinitionManager.AlterTypeDefinitionAsync(name, type => type
            .WithDisplayName(displayName)
            .WithDescription(description)
            .Stereotype("Widget")
            .WithPart(nameof(ShopBlockPart), part => part.WithPosition("0")));
}
