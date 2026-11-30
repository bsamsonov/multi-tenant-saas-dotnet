using OrchardCore.Modules.Manifest;

[assembly: Module(
    Id = "OneBiz.Website.Storefront",
    Name = "OneBiz Storefront",
    Author = "OneBiz",
    Version = "1.0.0",
    Description = "Product grid widget, landing page widgets, catalog, cart and checkout backed by the tenant's commerce store.",
    Category = "OneBiz",
    Dependencies = ["OrchardCore.Contents", "OrchardCore.Widgets", "OrchardCore.Themes"]
)]
