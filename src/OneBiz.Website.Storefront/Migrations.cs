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
}
