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

/// <summary>The palette list, the demo content sets and their names, without a host.</summary>
public sealed class DemoShopUnitTests
{
    [Theory]
    [InlineData(null, "terracotta")]
    [InlineData("", "terracotta")]
    [InlineData("   ", "terracotta")]
    [InlineData("terracotta", "terracotta")]
    [InlineData("plum", "plum")]
    [InlineData("PLUM", "plum")]
    [InlineData("  plum ", "plum")]
    [InlineData("red", "terracotta")]
    [InlineData("plum;color:red", "terracotta")]
    [InlineData("plum\"><script>alert(1)</script>", "terracotta")]
    [InlineData("\" onload=\"x", "terracotta")]
    public void OnlyAListedPaletteIsResolvedAndEverythingElseIsTheDefault(string? stored, string expected) =>
        Assert.Equal(expected, ShopPalettes.Resolve(stored));

    [Fact]
    public void TheEditorRefusesAPaletteThatIsNotOnTheList()
    {
        Assert.Empty(ShopSettingsValidator.Validate(new ShopSettingsViewModel { Palette = "plum" }));
        Assert.Empty(ShopSettingsValidator.Validate(new ShopSettingsViewModel { Palette = null }));
        var errors = ShopSettingsValidator.Validate(new ShopSettingsViewModel { Palette = "neon" });

        Assert.Equal(nameof(ShopSettingsViewModel.Palette), Assert.Single(errors).Field);
    }

    [Fact]
    public void EveryDemoShopNameHasItsOwnContentAndAnUnknownNameHasNone()
    {
        foreach (var name in DemoShopNames.All)
        {
            var content = DemoShopContent.Find(name);

            Assert.NotNull(content);
            Assert.Equal(name, content.Name);
            Assert.True(ShopPalettes.IsListed(content.Settings.Palette), name);
        }

        Assert.Null(DemoShopContent.Find("no-such-shop"));
        Assert.Null(DemoShopContent.Find(null));
        Assert.Null(DemoShopContent.Find("Golden-Crust"));
        Assert.Equal("4onebizdemoshoplanding0001", DemoShopContent.Find(DemoShopNames.GoldenCrust)!.LandingContentItemId);
        Assert.Equal(DemoShopNames.All.Count, DemoShopNames.All.Select(n => DemoShopContent.Find(n)!.LandingContentItemId).Distinct().Count());
        Assert.Equal(DemoShopNames.All.Count, DemoShopNames.All.Select(n => DemoShopContent.Find(n)!.Settings.BrandName).Distinct().Count());
    }

    [Fact]
    public void EachDemoShopWritesItsOwnBrandHeroAndPalette()
    {
        var golden = DemoShopContent.Find(DemoShopNames.GoldenCrust)!;
        var plum = DemoShopContent.Find(DemoShopNames.PlumPraline)!;

        Assert.Equal("Golden Crust", golden.Settings.BrandName);
        Assert.Equal("terracotta", golden.Settings.Palette);
        Assert.Equal("Slow bread, baked with patience", golden.Hero.Title);
        Assert.Null(golden.Callout);
        Assert.Equal("Plum & Praline", plum.Settings.BrandName);
        Assert.Equal("Patisserie & chocolate", plum.Settings.Tagline);
        Assert.Equal("plum", plum.Settings.Palette);
        Assert.Equal("Cakes for the table, chocolate for later", plum.Hero.Title);
        Assert.Equal("Planning a celebration?", plum.Callout!.Title);
    }

    [Fact]
    public void EveryPhotoOfADemoShopIsAFileOfTheTheme()
    {
        var demo = FindDemoFolder();
        foreach (var name in DemoShopNames.All)
        {
            var content = DemoShopContent.Find(name)!;
            foreach (var url in new[] { content.Hero.ImageUrl, content.Story.ImageUrl })
            {
                Assert.StartsWith(DemoShopContent.PhotoBase, url, StringComparison.Ordinal);
                Assert.True(File.Exists(Path.Combine(demo, url![DemoShopContent.PhotoBase.Length..])), $"{name}: {url}");
            }
        }
    }

    [Fact]
    public async Task AnUnknownNameStopsTheRunnerBeforeAnyShellIsTouched()
    {
        var runner = new DemoShopRunner(null!);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ApplyAsync("any_shell", "no-such-shop"));

        Assert.Contains("no-such-shop", error.Message, StringComparison.Ordinal);
        Assert.Contains("golden-crust, plum-praline", error.Message, StringComparison.Ordinal);
    }

    private static string FindDemoFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "OneBiz.Website.ShopTheme", "wwwroot", "demo");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("The demo photo folder of the shop theme was not found above the test output.");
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
            Assert.Equal("terracotta", shop.Palette);
            Assert.Equal("Artisan bakery", shop.Tagline);
            Assert.Equal("Rruga e Kavajës 18, Tirana", shop.Address);
            Assert.Equal("+355 4 000 0000", shop.Phone);
            Assert.Equal("hello@goldencrust.example", shop.Email);
            Assert.Equal("Mon–Sat 7:00–19:00 / Sun 8:00–14:00", shop.OpeningHours);
            Assert.Equal("Baked at dawn. Same-day courier for €3.", shop.Announcement);
            Assert.Equal("OneBiz.Website.ShopTheme", await sp.GetRequiredService<ISiteThemeService>().GetSiteThemeNameAsync());
            var landing = await sp.GetRequiredService<IContentManager>().GetAsync(DemoShopContent.GoldenCrustLandingContentItemId);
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
            var landing = (await contentManager.GetAsync(DemoShopContent.GoldenCrustLandingContentItemId, VersionOptions.Latest))!;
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
            var landing = (await sp.GetRequiredService<IContentManager>().GetAsync(DemoShopContent.GoldenCrustLandingContentItemId))!;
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
            Assert.Null(await sp.GetRequiredService<IContentManager>().GetAsync(DemoShopContent.GoldenCrustLandingContentItemId));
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

    [Fact]
    public async Task EachDemoNameWritesItsOwnBrandHeroAndPaletteAndTwoSitesStaySeparate()
    {
        using var plum = await OpenAsync("demo-plum");
        using var golden = await OpenAsync("demo-gold");

        var plumHome = await plum.GetAsync("/");
        var plumProducts = await plum.GetAsync("/products");
        var goldenHome = await golden.GetAsync("/");
        var hero = await plum.GetAsync("/OneBiz.Website.ShopTheme/demo/plum-praline/hero.jpg");
        var story = await plum.GetAsync("/OneBiz.Website.ShopTheme/demo/plum-praline/story.jpg");
        var goldenHero = await golden.GetAsync("/OneBiz.Website.ShopTheme/demo/hero.jpg");

        Assert.Equal(HttpStatusCode.OK, plumHome.Status);
        var text = Text(plumHome.Body);
        foreach (var expected in new[]
        {
            "data-palette=\"plum\"", "Made in small batches", "Cakes for the table, chocolate for later",
            "Layered cakes, hand-dipped pralines and a short breakfast menu, finished the same day they reach you.", "Shop the counter", "How we work",
            "Why it tastes this way", "Small batches", "We make a few of each cake and start again the next morning.", "Chocolate by hand",
            "Packed with care", "Pick a counter", "From the counter", "One bench, two crafts", "Cakes travel upright. Same-day courier for €3.",
            "Planning a celebration?", "Order a whole cake a day ahead and we will have it boxed and ready.", "See the cakes", "href=\"/products?category=cakes-tarts\"",
            "Plum & Praline", "Patisserie & chocolate", "Rruga Ibrahim Rugova 7, Tirana", "hello@plumandpraline.example", "Tue–Sat 9:00–20:00", "Sun 10:00–16:00",
            "src=\"/OneBiz.Website.ShopTheme/demo/plum-praline/hero.jpg\"", "src=\"/OneBiz.Website.ShopTheme/demo/plum-praline/story.jpg\"",
        })
        {
            Assert.Contains(expected, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Golden Crust", plumHome.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Slow bread, baked with patience", plumHome.Body, StringComparison.Ordinal);
        Assert.Contains("data-palette=\"plum\"", plumProducts.Body, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, goldenHome.Status);
        Assert.Contains("data-palette=\"terracotta\"", goldenHome.Body, StringComparison.Ordinal);
        Assert.Contains("Slow bread, baked with patience", goldenHome.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Plum", goldenHome.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Planning a celebration?", goldenHome.Body, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, hero.Status);
        Assert.Equal(HttpStatusCode.OK, story.Status);
        Assert.Equal(HttpStatusCode.OK, goldenHero.Status);
        Assert.Contains("image/jpeg", hero.Message.Content.Headers.ContentType?.ToString(), StringComparison.Ordinal);

        await WithTenantAsync("demo-plum", async sp =>
        {
            var contentManager = sp.GetRequiredService<IContentManager>();
            Assert.NotNull(await contentManager.GetAsync(DemoShopContent.PlumPralineLandingContentItemId));
            Assert.Null(await contentManager.GetAsync(DemoShopContent.GoldenCrustLandingContentItemId));
            var shop = (await sp.GetRequiredService<ISiteService>().GetSiteSettingsAsync()).GetOrCreate<ShopSettings>();
            Assert.Equal("plum", shop.Palette);
        });
        await WithTenantAsync("demo-gold", async sp =>
        {
            var contentManager = sp.GetRequiredService<IContentManager>();
            Assert.NotNull(await contentManager.GetAsync(DemoShopContent.GoldenCrustLandingContentItemId));
            Assert.Null(await contentManager.GetAsync(DemoShopContent.PlumPralineLandingContentItemId));
        });
    }

    [Fact]
    public async Task ABrandWithAnAmpersandIsEncodedExactlyOnceInTitleHeaderAndFooter()
    {
        using var browser = await OpenAsync("demo-plum");

        foreach (var path in new[] { "/", "/products" })
        {
            var page = await browser.GetAsync(path);

            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Contains("<span class=\"shop-brand-name\">Plum &amp; Praline</span>", page.Body, StringComparison.Ordinal);
            Assert.Contains("<p class=\"shop-footer-brand\">Plum &amp; Praline</p>", page.Body, StringComparison.Ordinal);
            Assert.Contains("<span class=\"shop-brand-tagline\">Patisserie &amp; chocolate</span>", page.Body, StringComparison.Ordinal);
            Assert.Matches(path == "/" ? "<title>Plum &amp; Praline - Patisserie &amp; chocolate</title>" : "<title>[^<]*Plum &amp; Praline[^<]*</title>", page.Body);
            Assert.DoesNotContain("&amp;amp;", page.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("Plum & Praline", page.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ThePaletteIsTheDefaultPlumOrTheDefaultAgainForAStoredValueThatIsNotListed()
    {
        using var browser = await OpenAsync("land-palette");
        var none = await browser.GetAsync("/products");

        var rendered = new List<string>();
        foreach (var stored in new[] { "plum", "", "<script>alert(1)</script>", "plum\" onclick=\"alert(2)", "plum;}body{display:none" })
        {
            await WithTenantAsync("land-palette", async sp =>
            {
                var siteService = sp.GetRequiredService<ISiteService>();
                var site = await siteService.LoadSiteSettingsAsync();
                site.Put(new ShopSettings { BrandName = "Palette test", Palette = stored });
                await siteService.UpdateSiteSettingsAsync(site);
            });
            var page = await browser.GetAsync("/products");
            rendered.Add(Palette(page.Body));
            Assert.DoesNotContain("<script>alert(1)", page.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("onclick=\"alert(2)", page.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("display:none", page.Body, StringComparison.Ordinal);
        }

        Assert.Equal("terracotta", Palette(none.Body));
        Assert.Equal(["plum", "terracotta", "terracotta", "terracotta", "terracotta"], rendered);
    }

    [Fact]
    public async Task AnUnknownDemoNameDoesNotFailThePutWritesNoMarkerAndIsTriedAgainByTheNextPut()
    {
        using var browser = await OpenAsync("demo-unknown");
        var home = await browser.GetAsync("/");

        await WithTenantAsync("demo-unknown", async sp =>
        {
            var site = await sp.GetRequiredService<ISiteService>().GetSiteSettingsAsync();
            Assert.False(site.TryGet<OneBizDemoShopSettings>(out _));
            Assert.False(site.TryGet<ShopSettings>(out _));
        });
        Assert.Equal(HttpStatusCode.OK, home.Status);
        Assert.Equal(1, fixture.DemoRunner.Attempts("demo_unknown"));
        Assert.Contains(
            fixture.Logs.Entries,
            e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                && e.Message.Contains("demo shop of site demo-unknown", StringComparison.Ordinal)
                && e.Message.Contains("no-such-shop", StringComparison.Ordinal));

        await fixture.ProvisionSiteAsync("demo-unknown", "demo-unknown", fixture.StoreShop.Url, StorefrontFixture.KeyShop, Ct);

        Assert.Equal(2, fixture.DemoRunner.Attempts("demo_unknown"));
    }

    [Fact]
    public async Task TheSeederOfASiteRefusesAnUnknownNameAndWritesNothing()
    {
        using var browser = await OpenAsync("land-plain");

        await WithTenantAsync("land-plain", async sp =>
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sp.GetRequiredService<IDemoShopSeeder>().ApplyAsync("no-such-shop"));
            Assert.Contains("golden-crust, plum-praline", error.Message, StringComparison.Ordinal);
            var site = await sp.GetRequiredService<ISiteService>().GetSiteSettingsAsync();
            Assert.False(site.TryGet<OneBizDemoShopSettings>(out _));
            Assert.False(site.TryGet<ShopSettings>(out _));
        });
    }

    [Fact]
    public async Task ASecondPutOfAPlumSiteKeepsTheOwnersBrandAndPalette()
    {
        using var browser = await OpenAsync("demo-plum-edit");
        await WithTenantAsync("demo-plum-edit", async sp =>
        {
            var siteService = sp.GetRequiredService<ISiteService>();
            var site = await siteService.LoadSiteSettingsAsync();
            var shop = site.GetOrCreate<ShopSettings>();
            shop.BrandName = "Owner Sweets";
            shop.Palette = "terracotta";
            site.Put(shop);
            await siteService.UpdateSiteSettingsAsync(site);
        });

        await fixture.ProvisionSiteAsync("demo-plum-edit", "demo-plum-edit", fixture.StoreShop.Url, StorefrontFixture.KeyShop, Ct);

        var home = await browser.GetAsync("/");
        Assert.Contains("<span class=\"shop-brand-name\">Owner Sweets</span>", home.Body, StringComparison.Ordinal);
        Assert.Equal("terracotta", Palette(home.Body));
    }

    private static string Palette(string html)
    {
        var match = System.Text.RegularExpressions.Regex.Match(html, "<html[^>]* data-palette=\"([^\"]*)\"");
        Assert.True(match.Success, "The html element has no data-palette attribute.");
        return match.Groups[1].Value;
    }
}
