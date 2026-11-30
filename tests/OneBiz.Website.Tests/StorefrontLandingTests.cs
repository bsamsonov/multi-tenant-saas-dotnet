using System.Net;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Website.Provisioning;
using OneBiz.Website.Storefront;
using OneBiz.Website.Storefront.Drivers;
using OneBiz.Website.Storefront.Settings;
using OrchardCore.Admin;
using OrchardCore.Autoroute.Models;
using OrchardCore.ContentManagement;
using OrchardCore.DisplayManagement.Handlers;
using OrchardCore.Entities;
using OrchardCore.Environment.Shell;
using OrchardCore.Flows.Models;
using OrchardCore.Settings;
using OrchardCore.Themes.Services;
using OrchardCore.Title.Models;

namespace OneBiz.Website.Tests;

public sealed class ShopBlockUnitTests
{
    [Theory]
    [InlineData("/products", "/products")]
    [InlineData("/products?category=bread", "/products?category=bread")]
    [InlineData("  /cart  ", "/cart")]
    [InlineData("#story", "#story")]
    [InlineData("https://example.test/a?b=1", "https://example.test/a?b=1")]
    [InlineData("http://example.test", "http://example.test")]
    [InlineData("//evil.test/x", null)]
    [InlineData("/\\evil.test", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("JaVaScRiPt:alert(1)", null)]
    [InlineData("data:text/html,x", null)]
    [InlineData("vbscript:x", null)]
    [InlineData("ftp://example.test", null)]
    [InlineData("example.test/x", null)]
    [InlineData("relative/path", null)]
    [InlineData("#", null)]
    [InlineData("#bad anchor", null)]
    [InlineData("#a\"onclick=\"x", null)]
    [InlineData("/ok\nSet-Cookie: x=1", null)]
    [InlineData("/white space", null)]
    [InlineData("https://", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void OnlySiteRelativeAnchorOrAbsoluteHttpUrlsPassTheEditorUrlCheck(string? input, string? expected) =>
        Assert.Equal(expected, ShopBlocks.SafeUrl(input));

    [Fact]
    public void UrlLongerThanTheLimitIsRefused() =>
        Assert.Null(ShopBlocks.SafeUrl("/" + new string('a', ShopBlocks.MaxUrl)));

    [Fact]
    public void HighlightsAreParsedFromLinesAtMostFour()
    {
        var items = ShopBlocks.ParseHighlights("  One | First text \r\nTwo\n\n | no title\nThree | with | pipe\nFour | x\nFive | dropped");

        Assert.Equal(
            [new ShopHighlight("One", "First text"), new ShopHighlight("Two", null), new ShopHighlight("Three", "with | pipe"), new ShopHighlight("Four", "x")],
            items);
        Assert.Empty(ShopBlocks.ParseHighlights(null));
    }

    [Fact]
    public void EachWidgetTypeHasItsOwnEditorFields()
    {
        Assert.Contains("ImageUrl", ShopBlocks.FieldsOf(ShopBlocks.Hero));
        Assert.Contains("SecondaryButtonUrl", ShopBlocks.FieldsOf(ShopBlocks.Hero));
        Assert.Contains("Items", ShopBlocks.FieldsOf(ShopBlocks.Highlights));
        Assert.DoesNotContain("ImageUrl", ShopBlocks.FieldsOf(ShopBlocks.Callout));
        Assert.Empty(ShopBlocks.FieldsOf("Page"));
    }

    [Fact]
    public void EditorRefusesUnsafeUrlsAndTooLongValuesOnlyForTheFieldsOfTheType()
    {
        var model = new ShopBlockEditViewModel
        {
            ButtonUrl = "javascript:alert(1)",
            ImageUrl = "//evil.test/a.png",
            Title = new string('t', ShopBlocks.MaxShort + 1),
            SecondaryButtonUrl = "javascript:ignored",
        };

        var errors = ShopBlockValidator.Validate(model, ShopBlocks.FieldsOf(ShopBlocks.Story));

        Assert.Equal(["ButtonUrl", "ImageUrl", "Title"], errors.Select(e => e.Field).Order(StringComparer.Ordinal));
        Assert.Empty(ShopBlockValidator.Validate(new ShopBlockEditViewModel { ButtonUrl = "#story", ImageUrl = "/a.png" }, ShopBlocks.FieldsOf(ShopBlocks.Story)));
    }

    [Fact]
    public void ProductGridCategoryMustBeAHandle()
    {
        Assert.Empty(ProductGridPartValidator.Validate("Heading", 12, "cakes-cookies"));
        Assert.Empty(ProductGridPartValidator.Validate("Heading", 12, null));
        Assert.Empty(ProductGridPartValidator.Validate("Heading", 12, "  "));
        Assert.Equal("Category", Assert.Single(ProductGridPartValidator.Validate("Heading", 12, "Not A Handle")).Field);
    }

    [Fact]
    public void ShopSettingsValuesAreLengthChecked()
    {
        Assert.Empty(ShopSettingsValidator.Validate(new ShopSettingsViewModel { BrandName = "Golden Crust", About = new string('a', ShopSettings.MaxLong) }));
        var errors = ShopSettingsValidator.Validate(new ShopSettingsViewModel { BrandName = new string('b', ShopSettings.MaxShort + 1), About = new string('a', ShopSettings.MaxLong + 1) });
        Assert.Equal(["About", "BrandName"], errors.Select(e => e.Field).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void LinksOfSiteRelativeUrlsGetThePathBaseAndOthersStayAsTheyAre()
    {
        Assert.Equal("BASE/~/products", ShopBlocks.Link(path => "BASE/" + path, "/products"));
        Assert.Equal("#story", ShopBlocks.Link(path => "BASE/" + path, "#story"));
        Assert.Equal("https://a.test/", ShopBlocks.Link(path => "BASE/" + path, "https://a.test/"));
        Assert.Null(ShopBlocks.Link(path => path, null));
    }
}

/// <summary>The theme, the landing widgets, the shop settings and the demo shop on real sites.</summary>
[Collection(StorefrontTestGroup.Name)]
public sealed class StorefrontLandingTests(StorefrontFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ShopBrowser> OpenAsync(string slug)
    {
        await fixture.ProvisionSiteAsync(slug, slug, fixture.StoreShop.Url, StorefrontFixture.KeyShop, Ct);
        return new ShopBrowser(fixture.CreateSiteClient(slug));
    }

    private async Task WithTenantAsync(string slug, Func<IServiceProvider, Task> action)
    {
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync(slug.Replace('-', '_'));
        await scope.UsingAsync(async tenant => await action(tenant.ServiceProvider));
    }

    private static string Text(string html) => WebUtility.HtmlDecode(html);

    private async Task CreatePageAsync(string slug, string path, params Func<IContentManager, Task<ContentItem>>[] widgets)
    {
        await WithTenantAsync(slug, async sp =>
        {
            var contentManager = sp.GetRequiredService<IContentManager>();
            var page = await contentManager.NewAsync("Page");
            page.DisplayText = path;
            page.Alter<TitlePart>(part => part.Title = path);
            page.Alter<AutoroutePart>(part => part.Path = path);
            var items = new List<ContentItem>();
            foreach (var make in widgets)
            {
                items.Add(await make(contentManager));
            }

            page.Alter<FlowPart>(part => part.Widgets.AddRange(items));
            await contentManager.CreateAsync(page, VersionOptions.Published);
        });
    }

    private static Func<IContentManager, Task<ContentItem>> Block(string type, Action<ShopBlockPart> fill) =>
        async manager =>
        {
            var widget = await manager.NewAsync(type);
            widget.Alter(fill);
            return widget;
        };

    [Fact]
    public async Task LandingWidgetsRenderEditedTextEncodedAndRefuseUnsafeUrls()
    {
        using var browser = await OpenAsync("land-blocks");
        await CreatePageAsync(
            "land-blocks",
            "landing-test",
            Block(ShopBlocks.Hero, p =>
            {
                p.Eyebrow = "<i>eyebrow</i>";
                p.Title = "<script>alert('t')</script> Fresh & warm";
                p.Text = "Text \"quoted\" <b>bold</b>";
                p.ImageUrl = "//evil.test/hero.png";
                p.ButtonText = "Shop";
                p.ButtonUrl = "javascript:alert(1)";
                p.SecondaryButtonText = "Story";
                p.SecondaryButtonUrl = "#story";
            }),
            Block(ShopBlocks.Highlights, p =>
            {
                p.Title = "Why";
                p.Items = "<b>A</b> | one\nB | two\nC | three\nD | four\nE | five";
            }),
            Block(ShopBlocks.Categories, p => p.Title = "Categories"),
            Block(ShopBlocks.Story, p =>
            {
                p.Title = "Our story";
                p.Text = "Long ago.";
                p.ImageUrl = "/OneBiz.Website.ShopTheme/demo/story.jpg";
                p.ButtonText = "More";
                p.ButtonUrl = "https://example.test/more";
            }),
            Block(ShopBlocks.Callout, p =>
            {
                p.Title = "Call";
                p.Text = "Out";
                p.ButtonText = "Go";
                p.ButtonUrl = "/products";
            }));

        var page = await browser.GetAsync("/landing-test");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        var html = page.Body;
        Assert.DoesNotContain("<script>alert('t')", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>bold</b>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<i>eyebrow</i>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>A</b>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(", html, StringComparison.Ordinal);
        Assert.Contains("Fresh &amp; warm", html, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("evil.test", html, StringComparison.Ordinal);
        // The secondary button is an in-page anchor and the story section carries the anchor id.
        Assert.Contains("href=\"#story\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"story\"", html, StringComparison.Ordinal);
        Assert.Contains("src=\"/OneBiz.Website.ShopTheme/demo/story.jpg\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://example.test/more\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/products\"", html, StringComparison.Ordinal);
        // Only four highlights.
        Assert.Contains("four", html, StringComparison.Ordinal);
        Assert.DoesNotContain("five", html, StringComparison.Ordinal);
        // The category tiles come from the store.
        Assert.Contains("href=\"/products?category=bread\"", html, StringComparison.Ordinal);
        Assert.Contains("https://cdn.test/shop/sourdough.jpg", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductGridWidgetCanBeLimitedToACategory()
    {
        using var browser = await OpenAsync("land-grid");
        await CreatePageAsync(
            "land-grid",
            "pastries",
            async manager =>
            {
                var grid = await manager.NewAsync("ProductGrid");
                grid.Alter<ProductGridPart>(part =>
                {
                    part.Heading = "Pastry only";
                    part.Limit = 8;
                    part.Category = "pastry";
                });
                return grid;
            });
        await CreatePageAsync(
            "land-grid",
            "badcategory",
            async manager =>
            {
                var grid = await manager.NewAsync("ProductGrid");
                grid.Alter<ProductGridPart>(part =>
                {
                    part.Heading = "Bad";
                    part.Limit = 1;
                    part.Category = "Not A Handle";
                });
                return grid;
            });

        var pastries = await browser.GetAsync("/pastries");
        var bad = await browser.GetAsync("/badcategory");

        Assert.Contains("Pastry only", pastries.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/products/butter-croissant\"", pastries.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/products/html-bun\"", pastries.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/products/sourdough-loaf\"", pastries.Body, StringComparison.Ordinal);
        // A malformed handle is ignored, the limit still applies.
        Assert.Contains("href=\"/products/sourdough-loaf\"", bad.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/products/country-rye\"", bad.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NewSitesUseTheShopThemeWithAGenericLandingPageAndKeepAdminOnTheAdminTheme()
    {
        using var browser = await OpenAsync("land-new");

        string? site = null;
        string? admin = null;
        await WithTenantAsync("land-new", async sp =>
        {
            var themes = sp.GetRequiredService<ISiteThemeService>();
            site = await themes.GetSiteThemeNameAsync();
            admin = (await sp.GetRequiredService<IAdminThemeService>().GetAdminThemeNameAsync());
        });
        var home = await browser.GetAsync("/");
        var products = await browser.GetAsync("/products");
        var css = await browser.GetAsync("/OneBiz.Website.ShopTheme/css/shop.css?v=1");
        var js = await browser.GetAsync("/OneBiz.Website.ShopTheme/js/shop.js?v=1");

        Assert.Equal("OneBiz.Website.ShopTheme", site);
        Assert.Equal("TheAdmin", admin);
        // Generic landing: hero, categories, the product grid with its heading.
        Assert.Contains("Welcome to our shop", home.Body, StringComparison.Ordinal);
        Assert.Contains("Shop by category", home.Body, StringComparison.Ordinal);
        Assert.Contains("Our products", home.Body, StringComparison.Ordinal);
        // The page chrome: skip link, sticky header with brand, nav and cart, announcement-free top, footer.
        Assert.Contains("class=\"shop-skip\"", home.Body, StringComparison.Ordinal);
        Assert.Contains("class=\"shop-header\"", home.Body, StringComparison.Ordinal);
        Assert.Contains("land-new", home.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/cart\"", home.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/#story\"", home.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/products?category=pastry\"", products.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"shop-topstrip\"", home.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("<h1>Welcome</h1>", home.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, css.Status);
        Assert.Equal(HttpStatusCode.OK, js.Status);
        Assert.DoesNotContain("http://", css.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("@import", css.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASiteThatKeepsAnotherThemeKeepsItAndTheShopPagesStillRenderThere()
    {
        using var browser = await OpenAsync("land-old");
        await WithTenantAsync("land-old", async sp => await sp.GetRequiredService<ISiteThemeService>().SetSiteThemeAsync("TheTheme"));

        await fixture.ProvisionSiteAsync("land-old", "land-old", fixture.StoreShop.Url, StorefrontFixture.KeyShop, Ct);
        string? site = null;
        await WithTenantAsync("land-old", async sp => site = await sp.GetRequiredService<ISiteThemeService>().GetSiteThemeNameAsync());
        var home = await browser.GetAsync("/");
        var products = await browser.GetAsync("/products");
        var product = await browser.GetAsync("/products/apple-tart");
        var cart = await browser.GetAsync("/cart");
        var added = await browser.PostWithTokenAsync(
            "/products/sourdough-loaf", "/cart/items", ("variantId", StubMedusaStore.VariantId(fixture.StoreShop.Products.Single(p => p.Handle == "sourdough-loaf"), 0)), ("quantity", "1"));
        var checkout = await browser.GetAsync("/checkout");

        Assert.Equal("TheTheme", site);
        Assert.DoesNotContain("class=\"shop-header\"", home.Body, StringComparison.Ordinal);
        foreach (var page in new[] { products, product, cart, checkout })
        {
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Contains("<html", page.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("class=\"shop-header\"", page.Body, StringComparison.Ordinal);
        }

        Assert.Contains("12.00 EUR", product.Body, StringComparison.Ordinal);
        Assert.Contains("name=\"variantId\"", product.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.SeeOther, added.Status);
        Assert.Contains("Pay on delivery", checkout.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShopSettingsFeedTheHeaderAndFooterAndEmptyBlocksAreHidden()
    {
        using var browser = await OpenAsync("land-settings");
        var before = await browser.GetAsync("/products");

        await WithTenantAsync("land-settings", async sp =>
        {
            var siteService = sp.GetRequiredService<ISiteService>();
            var site = await siteService.LoadSiteSettingsAsync();
            site.Put(new ShopSettings
            {
                BrandName = "Test <Bakery>",
                Tagline = "Since forever",
                About = "About \"us\"",
                Email = "hello@test.example",
                Phone = "+355 4 000 0000",
                Announcement = "Free <b>delivery</b>",
                OpeningHours = "Mon-Fri 8-16 / Sat 9-12",
            });
            await siteService.UpdateSiteSettingsAsync(site);
        });
        var after = await browser.GetAsync("/products");

        // Without settings the site name is the brand and nothing else is drawn.
        Assert.Contains("<span class=\"shop-brand-name\">land-settings</span>", before.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("shop-topstrip", before.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Opening hours", before.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("mailto:", before.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("tel:", before.Body, StringComparison.Ordinal);

        Assert.Contains("<span class=\"shop-brand-name\">Test &lt;Bakery&gt;</span>", after.Body, StringComparison.Ordinal);
        Assert.Contains("Since forever", after.Body, StringComparison.Ordinal);
        Assert.Contains("Free &lt;b&gt;delivery&lt;/b&gt;", after.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>delivery</b>", after.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"mailto:hello@test.example\"", after.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"tel:+35540000000\"", Text(after.Body), StringComparison.Ordinal);
        Assert.Contains("<li>Mon-Fri 8-16</li>", after.Body, StringComparison.Ordinal);
        Assert.Contains("<li>Sat 9-12</li>", after.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheShopSettingsEditorIsRegisteredForTheSiteSettingsOfEverySite()
    {
        await fixture.ProvisionSiteAsync("land-editor", "land-editor", null, null, Ct);

        await WithTenantAsync("land-editor", sp =>
        {
            Assert.Contains(sp.GetServices<IDisplayDriver<ISite>>(), d => d is ShopSettingsDisplayDriver);
            return Task.CompletedTask;
        });
    }

    // ---- demo shop ----

    [Fact]
    public async Task ADemoSiteGetsTheDemoShopOnceAndTheOwnersEditsSurviveTheNextPut()
    {
        using var browser = await OpenAsync("demo-shop");

        await WithTenantAsync("demo-shop", async sp =>
        {
            var site = await sp.GetRequiredService<ISiteService>().GetSiteSettingsAsync();
            Assert.True(site.TryGet<OneBizDemoShopSettings>(out var marker) && marker!.Applied);
            Assert.True(site.TryGet<ShopSettings>(out var shop));
            Assert.Equal("Golden Crust", shop!.BrandName);
            Assert.Equal("Artisan bakery", shop.Tagline);
            Assert.Equal("Rruga e Kavajës 18, Tirana", shop.Address);
            Assert.Equal("+355 4 000 0000", shop.Phone);
            Assert.Equal("hello@goldencrust.example", shop.Email);
            Assert.Equal("Mon–Sat 7:00–19:00 / Sun 8:00–14:00", shop.OpeningHours);
            Assert.Equal("Baked at dawn. Same-day courier for €3.", shop.Announcement);
            Assert.Equal("OneBiz.Website.ShopTheme", await sp.GetRequiredService<ISiteThemeService>().GetSiteThemeNameAsync());
            var landing = await sp.GetRequiredService<IContentManager>().GetAsync(DemoShopContent.LandingContentItemId);
            Assert.NotNull(landing);
        });

        var home = await browser.GetAsync("/");
        var old = await browser.GetAsync("/welcome");
        var photo = await browser.GetAsync("/OneBiz.Website.ShopTheme/demo/hero.jpg");
        var story = await browser.GetAsync("/OneBiz.Website.ShopTheme/demo/story.jpg");

        Assert.Equal(HttpStatusCode.OK, home.Status);
        var text = Text(home.Body);
        foreach (var expected in new[]
        {
            "Baked this morning", "Slow bread, baked with patience", "Sourdough with a 24-hour rise, hand-rolled pastry and honest cakes, delivered the day they leave the oven.",
            "Shop the bakery", "Our story", "Naturally leavened", "A 24-hour rise and nothing but flour, water and salt.", "Baked every morning",
            "We bake to order, so nothing sits on a shelf overnight.", "Same-day courier", "Your order leaves the oven and goes straight to your door.",
            "Our bestsellers", "A small oven and a lot of time", "Baked at dawn. Same-day courier for €3.", "Golden Crust", "Artisan bakery",
            "Rruga e Kavajës 18, Tirana", "hello@goldencrust.example", "Mon–Sat 7:00–19:00", "Sun 8:00–14:00", "id=\"story\"",
            "src=\"/OneBiz.Website.ShopTheme/demo/hero.jpg\"", "src=\"/OneBiz.Website.ShopTheme/demo/story.jpg\"", "href=\"/products\"", "href=\"#story\"",
        })
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.OK, old.Status);
        Assert.Contains("image/jpeg", photo.Message.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, story.Status);

        // The owner edits the shop settings and the landing page; the next PUT must not write the demo again.
        await WithTenantAsync("demo-shop", async sp =>
        {
            var siteService = sp.GetRequiredService<ISiteService>();
            var site = await siteService.LoadSiteSettingsAsync();
            var shop = site.GetOrCreate<ShopSettings>();
            shop.BrandName = "My Own Bakery";
            site.Put(shop);
            await siteService.UpdateSiteSettingsAsync(site);

            var contentManager = sp.GetRequiredService<IContentManager>();
            var landing = (await contentManager.GetAsync(DemoShopContent.LandingContentItemId, VersionOptions.Latest))!;
            landing.Alter<FlowPart>(part => part.Widgets.RemoveAll(w => w.ContentType == ShopBlocks.Highlights));
            await contentManager.UpdateAsync(landing);
            await contentManager.PublishAsync(landing);
            await sp.GetRequiredService<ISiteThemeService>().SetSiteThemeAsync("TheTheme");
        });
        var attempts = fixture.DemoRunner.Attempts("demo_shop");

        await fixture.ProvisionSiteAsync("demo-shop", "demo-shop", fixture.StoreShop.Url, StorefrontFixture.KeyShop, Ct);

        Assert.True(fixture.DemoRunner.Attempts("demo_shop") > attempts);
        await WithTenantAsync("demo-shop", async sp =>
        {
            var site = await sp.GetRequiredService<ISiteService>().GetSiteSettingsAsync();
            Assert.Equal("My Own Bakery", site.GetOrCreate<ShopSettings>().BrandName);
            Assert.Equal("TheTheme", await sp.GetRequiredService<ISiteThemeService>().GetSiteThemeNameAsync());
            var landing = (await sp.GetRequiredService<IContentManager>().GetAsync(DemoShopContent.LandingContentItemId))!;
            Assert.DoesNotContain(landing.GetOrCreate<FlowPart>().Widgets, w => w.ContentType == ShopBlocks.Highlights);
        });
    }

    [Fact]
    public async Task ASiteThatIsNotListedIsNotTouchedByTheDemoShop()
    {
        using var browser = await OpenAsync("land-plain");

        await WithTenantAsync("land-plain", async sp =>
        {
            var site = await sp.GetRequiredService<ISiteService>().GetSiteSettingsAsync();
            Assert.False(site.TryGet<OneBizDemoShopSettings>(out _));
            Assert.False(site.TryGet<ShopSettings>(out _));
            Assert.Null(await sp.GetRequiredService<IContentManager>().GetAsync(DemoShopContent.LandingContentItemId));
        });
        var home = await browser.GetAsync("/");

        Assert.DoesNotContain("Slow bread, baked with patience", home.Body, StringComparison.Ordinal);
        Assert.Equal(0, fixture.DemoRunner.Attempts("land_plain"));
    }

    [Fact]
    public async Task AFailingDemoShopDoesNotFailThePutIsLoggedAndIsTriedAgainByTheNextPut()
    {
        fixture.DemoRunner.FailNext("demo_retry");

        // ProvisionSiteAsync asserts 200 OK.
        using var browser = await OpenAsync("demo-retry");
        var first = await browser.GetAsync("/");
        await WithTenantAsync("demo-retry", async sp =>
        {
            var site = await sp.GetRequiredService<ISiteService>().GetSiteSettingsAsync();
            Assert.False(site.TryGet<OneBizDemoShopSettings>(out _));
        });

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.DoesNotContain("Slow bread, baked with patience", first.Body, StringComparison.Ordinal);
        Assert.Contains(
            fixture.Logs.Entries,
            e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("demo shop of site demo-retry", StringComparison.Ordinal));

        await fixture.ProvisionSiteAsync("demo-retry", "demo-retry", fixture.StoreShop.Url, StorefrontFixture.KeyShop, Ct);

        var second = await browser.GetAsync("/");
        Assert.Contains("Slow bread, baked with patience", second.Body, StringComparison.Ordinal);
        Assert.Equal(2, fixture.DemoRunner.Attempts("demo_retry"));
    }
}
