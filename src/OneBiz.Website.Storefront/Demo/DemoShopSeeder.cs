using Microsoft.AspNetCore.Routing;
using OneBiz.Website.Provisioning;
using OrchardCore.Autoroute.Models;
using OrchardCore.ContentManagement;
using OrchardCore.Entities;
using OrchardCore.Flows.Models;
using OrchardCore.Html.Models;
using OrchardCore.Settings;
using OrchardCore.Themes.Services;
using OrchardCore.Title.Models;

namespace OneBiz.Website.Storefront;

/// <summary>
/// Writes the demo shop once: shop settings, the landing page (created only when its fixed content item id is missing), the home
/// route and the site theme. The marker is stored last, so a failed attempt is retried completely by the next call.
/// </summary>
public sealed class DemoShopSeeder(ISiteService siteService, IContentManager contentManager, ISiteThemeService themeService) : IDemoShopSeeder
{
    public async Task ApplyAsync()
    {
        var site = await siteService.LoadSiteSettingsAsync();
        if (site.TryGet<OneBizDemoShopSettings>(out var marker) && marker is { Applied: true })
        {
            return;
        }

        if (await contentManager.GetAsync(DemoShopContent.LandingContentItemId, VersionOptions.Latest) is null)
        {
            await CreateLandingAsync();
        }

        await themeService.SetSiteThemeAsync(DemoShopContent.ThemeId);

        // Load again: the theme service writes the same settings document.
        site = await siteService.LoadSiteSettingsAsync();
        site.Put(DemoShopContent.Settings());
        site.HomeRoute = new RouteValueDictionary
        {
            { "Action", "Display" },
            { "Controller", "Item" },
            { "Area", "OrchardCore.Contents" },
            { "ContentItemId", DemoShopContent.LandingContentItemId },
        };
        site.Put(new OneBizDemoShopSettings { Applied = true });
        await siteService.UpdateSiteSettingsAsync(site);
    }

    private async Task CreateLandingAsync()
    {
        var page = await contentManager.NewAsync("Page");
        page.ContentItemId = DemoShopContent.LandingContentItemId;
        page.DisplayText = DemoShopContent.LandingTitle;
        page.Alter<TitlePart>(part => part.Title = DemoShopContent.LandingTitle);
        page.Alter<AutoroutePart>(part => part.Path = DemoShopContent.LandingPath);
        page.Alter<HtmlBodyPart>(part => part.Html = string.Empty);

        var widgets = new List<ContentItem>
        {
            await BlockAsync(ShopBlocks.Hero, DemoShopContent.Hero()),
            await BlockAsync(ShopBlocks.Highlights, DemoShopContent.Highlights()),
            await BlockAsync(ShopBlocks.Categories, DemoShopContent.Categories()),
        };

        var grid = await contentManager.NewAsync(Migrations.WidgetTypeName);
        grid.Alter<ProductGridPart>(part =>
        {
            part.Heading = DemoShopContent.GridHeading;
            part.Limit = DemoShopContent.GridLimit;
        });
        widgets.Add(grid);
        widgets.Add(await BlockAsync(ShopBlocks.Story, DemoShopContent.Story()));

        page.Alter<FlowPart>(part => part.Widgets.AddRange(widgets));
        await contentManager.CreateAsync(page, VersionOptions.Published);
    }

    private async Task<ContentItem> BlockAsync(string type, ShopBlockPart content)
    {
        var widget = await contentManager.NewAsync(type);
        widget.Alter<ShopBlockPart>(part =>
        {
            part.Eyebrow = content.Eyebrow;
            part.Title = content.Title;
            part.Text = content.Text;
            part.ImageUrl = content.ImageUrl;
            part.ButtonText = content.ButtonText;
            part.ButtonUrl = content.ButtonUrl;
            part.SecondaryButtonText = content.SecondaryButtonText;
            part.SecondaryButtonUrl = content.SecondaryButtonUrl;
            part.Items = content.Items;
        });
        return widget;
    }
}
