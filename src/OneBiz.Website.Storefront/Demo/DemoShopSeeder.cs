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
/// Writes the named demo shop once: shop settings, the landing page (created only when its fixed content item id is missing), the home
/// route and the site theme. The marker is stored last, so a failed attempt is retried completely by the next call.
/// </summary>
public sealed class DemoShopSeeder(ISiteService siteService, IContentManager contentManager, ISiteThemeService themeService) : IDemoShopSeeder
{
    public async Task ApplyAsync(string demoShop)
    {
        var content = DemoShopContent.Find(demoShop)
            ?? throw new InvalidOperationException($"Unknown demo shop '{demoShop}'. Known names: {DemoShopNames.Describe()}.");

        var site = await siteService.LoadSiteSettingsAsync();
        if (site.TryGet<OneBizDemoShopSettings>(out var marker) && marker is { Applied: true })
        {
            return;
        }

        if (await contentManager.GetAsync(content.LandingContentItemId, VersionOptions.Latest) is null)
        {
            await CreateLandingAsync(content);
        }

        await themeService.SetSiteThemeAsync(DemoShopContent.ThemeId);

        // Load again: the theme service writes the same settings document.
        site = await siteService.LoadSiteSettingsAsync();
        site.Put(content.Settings);
        site.HomeRoute = new RouteValueDictionary
        {
            { "Action", "Display" },
            { "Controller", "Item" },
            { "Area", "OrchardCore.Contents" },
            { "ContentItemId", content.LandingContentItemId },
        };
        site.Put(new OneBizDemoShopSettings { Applied = true });
        await siteService.UpdateSiteSettingsAsync(site);
    }

    private async Task CreateLandingAsync(DemoShopContent content)
    {
        var page = await contentManager.NewAsync("Page");
        page.ContentItemId = content.LandingContentItemId;
        page.DisplayText = content.LandingTitle;
        page.Alter<TitlePart>(part => part.Title = content.LandingTitle);
        page.Alter<AutoroutePart>(part => part.Path = DemoShopContent.LandingPath);
        page.Alter<HtmlBodyPart>(part => part.Html = string.Empty);

        var widgets = new List<ContentItem>
        {
            await BlockAsync(ShopBlocks.Hero, content.Hero),
            await BlockAsync(ShopBlocks.Highlights, content.Highlights),
            await BlockAsync(ShopBlocks.Categories, content.Categories),
        };

        var grid = await contentManager.NewAsync(Migrations.WidgetTypeName);
        grid.Alter<ProductGridPart>(part =>
        {
            part.Heading = content.GridHeading;
            part.Limit = content.GridLimit;
        });
        widgets.Add(grid);
        widgets.Add(await BlockAsync(ShopBlocks.Story, content.Story));
        if (content.Callout is not null)
        {
            widgets.Add(await BlockAsync(ShopBlocks.Callout, content.Callout));
        }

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
