using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Website.Storefront;
using OrchardCore.Environment.Shell;

namespace OneBiz.Website.Tests;

/// <summary>The shop on a tenant site: catalog pages, the cart and the checkout, through the real host with a stub Medusa store.</summary>
[Collection(StorefrontTestGroup.Name)]
public sealed class StorefrontShopTests(StorefrontFixture fixture)
{
    private const string Main = "shop-main";
    private const string Other = "shop-other";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private StubMedusaStore Store => fixture.StoreShop;

    private async Task<ShopBrowser> OpenAsync(string slug = Main)
    {
        await fixture.ProvisionSiteAsync(slug, slug, Store.Url, StorefrontFixture.KeyShop, Ct);
        return new ShopBrowser(fixture.CreateSiteClient(slug));
    }

    private string VariantOf(string handle, int index = 0) =>
        StubMedusaStore.VariantId(Store.Products.Single(p => p.Handle == handle), index);

    private async Task<ShopResponse> AddAsync(ShopBrowser browser, string handle, int quantity = 1, int variant = 0) =>
        await browser.PostWithTokenAsync(
            $"/products/{handle}", "/cart/items", ("variantId", VariantOf(handle, variant)), ("quantity", quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private async Task WithTenantAsync(string slug, Func<IServiceProvider, Task> action)
    {
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync(slug.Replace('-', '_'));
        await scope.UsingAsync(async tenant => await action(tenant.ServiceProvider));
    }

    private static string Hidden(string html, string name) =>
        Regex.Match(html, "name=\"" + name + "\" value=\"([^\"]*)\"").Groups[1].Value;

    private static string Text(string html) => WebUtility.HtmlDecode(html);

    private static string Normalize(StubCall call, StubCart cart) =>
        call.Method + " " + call.PathAndQuery
            .Replace(cart.Id, "{cart}", StringComparison.Ordinal)
            .Replace(cart.PaymentCollectionId ?? "-", "{collection}", StringComparison.Ordinal);

    private static readonly (string Name, string Value)[] ValidDetails =
    [
        ("Email", "ana@example.test"),
        ("FirstName", "Ana"),
        ("LastName", "Hoxha"),
        ("Phone", "+355 69 000 0000"),
        ("Address1", "Rruga e Kavajes 18"),
        ("City", "Tirana"),
        ("PostalCode", "1001"),
        ("CountryCode", "al"),
        ("PaymentProviderId", "pp_system_default"),
    ];

    /// <summary>Loads the checkout page, then posts the form the way a browser would; the recording starts right before the POST.</summary>
    private async Task<ShopResponse> CheckoutAsync(
        ShopBrowser browser,
        Func<string, string>? expectedTotal = null,
        string? option = null,
        params (string Name, string Value)[] overrides)
    {
        var page = await browser.GetAsync("/checkout");
        return await PostCheckoutAsync(browser, page.Body, expectedTotal, option, overrides);
    }

    private async Task<ShopResponse> PostCheckoutAsync(
        ShopBrowser browser,
        string pageHtml,
        Func<string, string>? expectedTotal = null,
        string? option = null,
        params (string Name, string Value)[] overrides)
    {
        var token = ShopBrowser.ExtractToken(pageHtml)!;
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["ExpectedTotal"] = expectedTotal is null ? Hidden(pageHtml, "ExpectedTotal") : expectedTotal(Hidden(pageHtml, "ExpectedTotal")),
            ["ExpectedOptionId"] = Hidden(pageHtml, "ExpectedOptionId"),
            ["ShippingOptionId"] = option ?? "so_standardcourier01",
        };
        foreach (var (name, value) in ValidDetails)
        {
            fields[name] = value;
        }

        foreach (var (name, value) in overrides)
        {
            fields[name] = value;
        }

        Store.ResetRecording();
        return await browser.PostAsync("/checkout", fields);
    }

    // ---- catalog ----

    [Fact]
    public async Task ProductsPageListsEveryProductWithPhotoPriceAndCategoryLinks()
    {
        using var browser = await OpenAsync();

        var response = await browser.GetAsync("/products");

        Assert.Equal(HttpStatusCode.OK, response.Status);
        foreach (var handle in new[] { "sourdough-loaf", "country-rye", "butter-croissant", "apple-tart", "last-cake" })
        {
            Assert.Contains($"href=\"/products/{handle}\"", response.Body, StringComparison.Ordinal);
        }

        Assert.Contains("<li class=\"onebiz-product shop-card\">", response.Body, StringComparison.Ordinal);
        Assert.Contains("6.00 EUR", response.Body, StringComparison.Ordinal);
        Assert.Contains("https://cdn.test/shop/sourdough.jpg", response.Body, StringComparison.Ordinal);
        foreach (var handle in new[] { "bread", "pastry", "cakes-cookies" })
        {
            Assert.Contains($"href=\"/products?category={handle}\"", response.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CategoryPageShowsOnlyItsProductsAndUnknownOrMalformedCategoriesAre404()
    {
        using var browser = await OpenAsync();

        var bread = await browser.GetAsync("/products?category=bread");
        var unknown = await browser.GetAsync("/products?category=nope");
        var before = Store.Calls.Count;
        var malformed = await browser.GetAsync("/products?category=Not%20A%20Handle");
        var after = Store.Calls.Count;

        Assert.Equal(HttpStatusCode.OK, bread.Status);
        Assert.Contains("href=\"/products/sourdough-loaf\"", bread.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/products/country-rye\"", bread.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/products/butter-croissant\"", bread.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/products/apple-tart\"", bread.Body, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\"", bread.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
        Assert.Equal(HttpStatusCode.NotFound, malformed.Status);
        Assert.Equal(before, after);
    }

    [Theory]
    [InlineData("price-asc", new[] { "butter-croissant", "html-bun", "country-rye", "sourdough-loaf", "apple-tart", "last-cake" })]
    [InlineData("price-desc", new[] { "last-cake", "apple-tart", "sourdough-loaf", "country-rye", "html-bun", "butter-croissant" })]
    [InlineData("name", new[] { "html-bun", "apple-tart", "butter-croissant", "country-rye", "last-cake", "sourdough-loaf" })]
    [InlineData("unknown-sort", new[] { "sourdough-loaf", "country-rye", "butter-croissant", "html-bun", "apple-tart", "last-cake" })]
    public async Task ProductsCanBeSortedAndAnUnknownSortKeepsTheStoreOrder(string sort, string[] expected)
    {
        using var browser = await OpenAsync();

        var response = await browser.GetAsync("/products?sort=" + sort);

        var order = Regex.Matches(response.Body, "<a class=\"onebiz-product-title\" href=\"/products/([^\"]+)\"").Select(m => m.Groups[1].Value);
        Assert.Equal(expected, order);
    }

    [Fact]
    public async Task ProductsPageIsUnavailableWhenTheStoreIsDownAndMissingWhenTheSiteHasNoStore()
    {
        await fixture.ProvisionSiteAsync("shop-down", "Shop down", fixture.StoreBroken.Url, StorefrontFixture.KeyBroken, Ct);
        await fixture.ProvisionSiteAsync("shop-none", "Shop none", null, null, Ct);
        using var down = new ShopBrowser(fixture.CreateSiteClient("shop-down"));
        using var none = new ShopBrowser(fixture.CreateSiteClient("shop-none"));

        var unavailable = await down.GetAsync("/products");
        var missing = await none.GetAsync("/products");
        var missingCart = await none.GetAsync("/cart");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.Status);
        Assert.Contains("Products are temporarily unavailable.", unavailable.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Equal(HttpStatusCode.NotFound, missingCart.Status);
    }

    [Fact]
    public async Task GridCardsOfferAddToCartForOneVariantAndChooseOptionsForSeveral()
    {
        using var browser = await OpenAsync();

        var response = await browser.GetAsync("/products");
        var cards = Regex.Split(response.Body, "<li class=\"onebiz-product shop-card\">").Skip(1).ToArray();
        string Card(string handle) => cards.Single(c => c.Contains($"href=\"/products/{handle}\"", StringComparison.Ordinal));

        Assert.Contains("Add to cart", Card("sourdough-loaf"), StringComparison.Ordinal);
        Assert.Contains($"name=\"variantId\" value=\"{VariantOf("sourdough-loaf")}\"", Card("sourdough-loaf"), StringComparison.Ordinal);
        Assert.Contains("__RequestVerificationToken", Card("sourdough-loaf"), StringComparison.Ordinal);
        Assert.Contains("Choose options", Card("apple-tart"), StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"variantId\"", Card("apple-tart"), StringComparison.Ordinal);
        Assert.Contains("<span class=\"onebiz-product-price\">", Card("sourdough-loaf"), StringComparison.Ordinal);
        Assert.Contains("6.00 EUR", Card("sourdough-loaf"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductPageHasBreadcrumbVariantSelectQuantityAndThreeRelatedAtMost()
    {
        using var browser = await OpenAsync();

        var tart = await browser.GetAsync("/products/apple-tart");
        var rye = await browser.GetAsync("/products/country-rye");
        var croissant = await browser.GetAsync("/products/butter-croissant");

        Assert.Equal(HttpStatusCode.OK, tart.Status);
        Assert.Contains("aria-label=\"Breadcrumb\"", tart.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/products?category=cakes-cookies\"", tart.Body, StringComparison.Ordinal);
        Assert.Contains("<select id=\"shop-variant\" name=\"variantId\">", tart.Body, StringComparison.Ordinal);
        Assert.Contains($"value=\"{VariantOf("apple-tart", 0)}\"", tart.Body, StringComparison.Ordinal);
        Assert.Contains($"value=\"{VariantOf("apple-tart", 1)}\"", tart.Body, StringComparison.Ordinal);
        Assert.Contains("name=\"quantity\"", tart.Body, StringComparison.Ordinal);
        Assert.Contains("12.00 EUR", tart.Body, StringComparison.Ordinal);
        Assert.Contains("You may also like", tart.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/products/last-cake\"", tart.Body, StringComparison.Ordinal);

        // A single variant is sent as a hidden field, not a select.
        Assert.DoesNotContain("<select id=\"shop-variant\"", rye.Body, StringComparison.Ordinal);
        Assert.Contains($"<input type=\"hidden\" name=\"variantId\" value=\"{VariantOf("country-rye")}\"", rye.Body, StringComparison.Ordinal);
        Assert.Contains("href=\"/products/sourdough-loaf\"", rye.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/products/butter-croissant\"", rye.Body, StringComparison.Ordinal);

        var related = Regex.Count(croissant.Body, "<li class=\"onebiz-product shop-card\">");
        Assert.True(related is >= 1 and <= 3, $"related products: {related}");
    }

    [Fact]
    public async Task StoreStringsAreHtmlEncodedOnTheCatalogTheCartAndTheConfirmation()
    {
        using var browser = await OpenAsync();

        var products = await browser.GetAsync("/products");
        var page = await browser.GetAsync("/products/html-bun");
        await AddAsync(browser, "html-bun", 1);
        var cart = await browser.GetAsync("/cart");
        var checkout = await CheckoutAsync(browser);
        var confirmation = await browser.GetAsync("/checkout/confirmation");

        Assert.Equal(HttpStatusCode.SeeOther, checkout.Status);
        foreach (var html in new[] { products.Body, page.Body, cart.Body, confirmation.Body })
        {
            Assert.DoesNotContain("<script>alert('bun')", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<img src=x", html, StringComparison.Ordinal);
            Assert.Contains("&lt;script&gt;alert(", html, StringComparison.Ordinal);
        }
    }

    // ---- cart ----

    [Fact]
    public async Task AddingAnItemSetsTheCartCookiesAndShowsItInTheCartAndTheHeader()
    {
        using var browser = await OpenAsync();

        var added = await AddAsync(browser, "sourdough-loaf", 2);
        var cart = await browser.GetAsync(added.Location!);
        var home = await browser.GetAsync("/products");

        Assert.Equal(HttpStatusCode.SeeOther, added.Status);
        Assert.Equal("/cart?m=added", added.Location);
        Assert.Contains("Sourdough loaf", cart.Body, StringComparison.Ordinal);
        Assert.Contains("value=\"2\"", cart.Body, StringComparison.Ordinal);
        Assert.Contains("12.00 EUR", cart.Body, StringComparison.Ordinal);
        Assert.Contains("Added to your cart.", cart.Body, StringComparison.Ordinal);
        Assert.Contains("role=\"status\" aria-live=\"polite\"", cart.Body, StringComparison.Ordinal);
        Assert.Contains("<span class=\"shop-cart-count\" aria-hidden=\"true\">2</span>", home.Body, StringComparison.Ordinal);

        // Both cookies: host-only, HttpOnly, Secure, SameSite=Lax, Path=/, 30 days; the counter is digits only.
        foreach (var name in new[] { "__Host-onebiz-shop-cart", "__Host-onebiz-shop-count" })
        {
            var line = added.SetCookie(name)!;
            Assert.NotNull(line);
            Assert.Contains("max-age=2592000", line, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/", line, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", line, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", line, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("domain=", line, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Matches("^[0-9]+$", browser.Cookies["__Host-onebiz-shop-count"]);
        Assert.DoesNotContain(Store.LatestCart.Id, browser.Cookies["__Host-onebiz-shop-cart"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task CartAndOrderPagesAreNoStoreAndTheCounterCostsNoStoreCall()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");

        var cart = await browser.GetAsync("/cart");
        await browser.GetAsync("/products");
        Store.ResetRecording();
        var products = await browser.GetAsync("/products");
        var cartCalls = Store.Calls.Where(c => c.PathAndQuery.Contains("/store/carts", StringComparison.Ordinal)).ToArray();

        Assert.Equal("no-store", cart.Header("Cache-Control"));
        Assert.Contains("shop-cart-count", products.Body, StringComparison.Ordinal);
        Assert.Empty(cartCalls);
    }

    [Fact]
    public async Task QuantityCanBeChangedAndAnItemRemovedByZeroOrByTheRemoveButton()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        await AddAsync(browser, "country-rye");
        var cart = await browser.GetAsync("/cart");
        var items = Regex.Matches(cart.Body, "action=\"/cart/items/(cali_[A-Za-z0-9]+)\" class=\"shop-qty-form\"").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(2, items.Length);

        var updated = await browser.PostWithTokenAsync("/cart", $"/cart/items/{items[0]}", ("quantity", "4"));
        var afterUpdate = await browser.GetAsync("/cart");
        var zero = await browser.PostWithTokenAsync("/cart", $"/cart/items/{items[0]}", ("quantity", "0"));
        var removed = await browser.PostWithTokenAsync("/cart", $"/cart/items/{items[1]}/remove");
        var empty = await browser.GetAsync("/cart");

        Assert.Equal("/cart?m=updated", updated.Location);
        Assert.Contains("value=\"4\"", afterUpdate.Body, StringComparison.Ordinal);
        Assert.Contains("€24.00", Text(afterUpdate.Body), StringComparison.Ordinal);
        Assert.Equal("/cart?m=removed", zero.Location);
        Assert.Equal("/cart?m=removed", removed.Location);
        Assert.Contains("Your cart is empty.", empty.Body, StringComparison.Ordinal);
        Assert.Equal("0", browser.Cookies["__Host-onebiz-shop-count"]);
    }

    [Theory]
    [InlineData("/cart/items")]
    [InlineData("/cart/items/cali_01TESTITEM0000001")]
    [InlineData("/cart/items/cali_01TESTITEM0000001/remove")]
    [InlineData("/checkout")]
    public async Task PostWithoutAValidAntiforgeryTokenIs400AndTouchesNoCart(string path)
    {
        using var browser = await OpenAsync();
        await browser.GetAsync("/products");
        Store.ResetRecording();

        var none = await browser.PostAsync(path, [KeyValuePair.Create("quantity", "1"), KeyValuePair.Create("variantId", VariantOf("sourdough-loaf"))]);
        var wrong = await browser.PostAsync(path, [KeyValuePair.Create("quantity", "1"), KeyValuePair.Create("__RequestVerificationToken", "not-a-token")]);

        Assert.Equal(HttpStatusCode.BadRequest, none.Status);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.Status);
        Assert.DoesNotContain(Store.Calls, c => c.Method != "GET");
    }

    [Fact]
    public async Task OrchardAntiforgeryCookieSurvivesTheGatewayAndOursDoesNotCollideWithIt()
    {
        using var browser = await OpenAsync();

        var page = await browser.GetAsync("/products/sourdough-loaf");
        var antiforgery = page.SetCookies.Select(c => c.Split('=')[0]).Where(n => n.Contains("antiforgery", StringComparison.OrdinalIgnoreCase)).ToArray();

        Assert.NotEmpty(antiforgery);
        // The gateway strips cookies named .AspNetCore.Antiforgery.* and .AspNetCore.Correlation.*; Orchard's own name is different.
        Assert.All(antiforgery, n => Assert.False(n.StartsWith(".AspNetCore.", StringComparison.OrdinalIgnoreCase), n));
        Assert.DoesNotContain(antiforgery, n => n.StartsWith("onebiz-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("cart_01TESTCART0000001")]
    [InlineData("CfDJ8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task ATamperedOrUnprotectedCartCookieIsNoCartAndNoStoreCartCallIsMade(string cookie)
    {
        using var browser = await OpenAsync();
        browser.Cookies["__Host-onebiz-shop-cart"] = cookie;
        Store.ResetRecording();

        var cart = await browser.GetAsync("/cart");

        Assert.Equal(HttpStatusCode.OK, cart.Status);
        Assert.Contains("Your cart is empty.", cart.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(Store.Calls, c => c.PathAndQuery.Contains("/store/carts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACartCookieOfOneSiteIsNotAcceptedByAnotherSite()
    {
        using var first = await OpenAsync();
        using var second = await OpenAsync(Other);
        await AddAsync(first, "sourdough-loaf");
        second.Cookies["__Host-onebiz-shop-cart"] = first.Cookies["__Host-onebiz-shop-cart"];
        second.Cookies["__Host-onebiz-shop-count"] = "1";
        var cartId = Store.LatestCart.Id;
        Store.ResetRecording();

        var replay = await second.GetAsync("/cart");
        var own = await first.GetAsync("/cart");

        Assert.Contains("Your cart is empty.", replay.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Sourdough loaf", replay.Body, StringComparison.Ordinal);
        Assert.Contains("Sourdough loaf", own.Body, StringComparison.Ordinal);
        // Only the first site asked the store for that cart.
        Assert.Single(Store.Calls, c => c.PathAndQuery.StartsWith($"/store/carts/{cartId}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOrderCookieOfOneSiteIsNotAcceptedByAnotherSite()
    {
        using var first = await OpenAsync();
        using var second = await OpenAsync(Other);
        await AddAsync(first, "sourdough-loaf");
        Assert.Equal(HttpStatusCode.SeeOther, (await CheckoutAsync(first)).Status);
        second.Cookies["__Host-onebiz-shop-order"] = first.Cookies["__Host-onebiz-shop-order"];

        var replay = await second.GetAsync("/checkout/confirmation");
        var own = await first.GetAsync("/checkout/confirmation");

        Assert.Equal("/", replay.Location);
        Assert.Equal(HttpStatusCode.OK, own.Status);
    }

    [Fact]
    public async Task AnUnknownCartIsForgottenAndTheCookiesAreCleared()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.Carts.TryRemove(Store.LatestCart.Id, out _);

        var response = await browser.GetAsync("/cart");

        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.Contains("Your cart is empty.", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.DoesNotContain("__Host-onebiz-shop-order", browser.Cookies.Keys);
        // Deleting a __Host- cookie needs the same attributes as setting it, or the browser keeps it.
        var line = response.SetCookie("__Host-onebiz-shop-cart")!;
        Assert.StartsWith("__Host-onebiz-shop-cart=;", line, StringComparison.Ordinal);
        Assert.Contains("secure", line, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", line, StringComparison.OrdinalIgnoreCase);
        var count = response.SetCookie("__Host-onebiz-shop-count")!;
        Assert.Contains("secure", count, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", count, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("onebiz-cart")]
    [InlineData("onebiz-shop-cart")]
    [InlineData("__Host-onebiz-cart")]
    public async Task ACartCookieUnderAnOtherNameThanTheHostPrefixedOneIsIgnored(string name)
    {
        using var first = await OpenAsync();
        using var second = await OpenAsync();
        await AddAsync(first, "sourdough-loaf");
        second.Cookies[name] = first.Cookies["__Host-onebiz-shop-cart"];
        Store.ResetRecording();

        var cart = await second.GetAsync("/cart");

        Assert.Contains("Your cart is empty.", cart.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(Store.Calls, c => c.PathAndQuery.Contains("/store/carts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOrderCookieUnderTheOldNameIsIgnored()
    {
        using var first = await OpenAsync();
        using var second = await OpenAsync();
        await AddAsync(first, "sourdough-loaf");
        Assert.Equal(HttpStatusCode.SeeOther, (await CheckoutAsync(first)).Status);
        second.Cookies["onebiz-order"] = first.Cookies["__Host-onebiz-shop-order"];

        var replay = await second.GetAsync("/checkout/confirmation");

        Assert.Equal("/", replay.Location);
    }

    // The checkout whose answer is lost: the order exists, the visitor is back with the cart cookie.
    private async Task<(ShopBrowser Browser, StubCart Cart)> LostAnswerAsync()
    {
        var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        Store.AmbiguousCompleteFailures = 1;
        var failed = await CheckoutAsync(browser);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
        Assert.NotNull(cart.OrderId);
        return (browser, cart);
    }

    [Fact]
    public async Task OpeningTheCartAfterALostCompleteAnswerRecoversTheOrderInsteadOfForgettingIt()
    {
        var (browser, cart) = await LostAnswerAsync();
        using var _ = browser;
        var orders = Store.Orders.Count;

        var opened = await browser.GetAsync("/cart");

        Assert.Equal(HttpStatusCode.SeeOther, opened.Status);
        Assert.Equal("/checkout/confirmation", opened.Location);
        Assert.Contains("__Host-onebiz-shop-order", browser.Cookies.Keys);
        Assert.DoesNotContain("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.DoesNotContain("__Host-onebiz-shop-count", browser.Cookies.Keys);
        var confirmation = await browser.GetAsync("/checkout/confirmation");
        Assert.Equal(HttpStatusCode.OK, confirmation.Status);
        Assert.Contains($"#{Store.Orders[cart.OrderId!].DisplayId}", confirmation.Body, StringComparison.Ordinal);
        Assert.Equal(orders, Store.Orders.Count);
    }

    [Fact]
    public async Task AddingOrChangingAnItemOnACompletedCartRecoversTheOrderAndChangesNothing()
    {
        var (browser, cart) = await LostAnswerAsync();
        using var _ = browser;
        var carts = Store.Carts.Count;
        var lineId = cart.Lines.Single().Id;
        var cartCookie = browser.Cookies["__Host-onebiz-shop-cart"];

        var added = await AddAsync(browser, "country-rye");

        Assert.Equal(HttpStatusCode.SeeOther, added.Status);
        Assert.Equal("/checkout/confirmation", added.Location);
        Assert.Contains("__Host-onebiz-shop-order", browser.Cookies.Keys);
        Assert.DoesNotContain("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.Equal(carts, Store.Carts.Count);
        Assert.Equal(1, cart.Lines.Single().Quantity);

        // The same for a change of quantity, from a browser that still has the cart cookie.
        browser.Cookies["__Host-onebiz-shop-cart"] = cartCookie;
        var changed = await browser.PostWithTokenAsync("/products/sourdough-loaf", $"/cart/items/{lineId}", ("quantity", "3"));

        Assert.Equal(HttpStatusCode.SeeOther, changed.Status);
        Assert.Equal("/checkout/confirmation", changed.Location);
        Assert.Equal(1, cart.Lines.Single().Quantity);
        Assert.DoesNotContain("__Host-onebiz-shop-cart", browser.Cookies.Keys);
    }

    [Fact]
    public async Task WhenTheStoreCannotSayWhetherACompletedCartHasAnOrderTheCartCookieStaysAndAddingIs503()
    {
        var (browser, cart) = await LostAnswerAsync();
        using var _ = browser;
        Store.FailNext("POST", "/complete", 500, times: 2);

        var added = await AddAsync(browser, "country-rye");
        var opened = await browser.GetAsync("/cart");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, added.Status);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, opened.Status);
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.DoesNotContain("__Host-onebiz-shop-order", browser.Cookies.Keys);

        // The store is back: the next try finds the order.
        Assert.Equal("/checkout/confirmation", (await browser.GetAsync("/cart")).Location);
        Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
    }

    [Fact]
    public async Task WhenTheStoreAnswersNotFoundWhileRecoveringACompletedCartAddingStartsANewCart()
    {
        var (browser, cart) = await LostAnswerAsync();
        using var _ = browser;
        Store.FailNext("POST", "/complete", 404);

        var added = await AddAsync(browser, "country-rye");

        Assert.Equal("/cart?m=added", added.Location);
        Assert.NotEqual(cart.Id, Store.LatestCart.Id);
        Assert.Contains("Country rye", (await browser.GetAsync("/cart")).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddingToAGoneCartStartsANewCartInsteadOfFailing()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var oldCart = Store.LatestCart;
        Store.Carts.TryRemove(oldCart.Id, out _);

        var added = await AddAsync(browser, "country-rye");
        var cart = await browser.GetAsync("/cart");

        Assert.Equal("/cart?m=added", added.Location);
        Assert.NotEqual(oldCart.Id, Store.LatestCart.Id);
        Assert.Contains("Country rye", cart.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Sourdough loaf", cart.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TooManyItemsShowAFixedMessageNotTheStoresText()
    {
        using var browser = await OpenAsync();

        var tooMany = await AddAsync(browser, "last-cake", 3);
        var page = await browser.GetAsync(tooMany.Location!);

        Assert.Equal(HttpStatusCode.SeeOther, tooMany.Status);
        Assert.Equal("/cart?m=stock", tooMany.Location);
        Assert.Contains("Sorry, we do not have that many in stock.", page.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("required quantity", page.Body, StringComparison.Ordinal);

        await AddAsync(browser, "last-cake", 2);
        var again = await AddAsync(browser, "last-cake", 1);
        Assert.Equal("/cart?m=stock", again.Location);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("100")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("")]
    [InlineData("99999999999999999999")]
    public async Task InvalidQuantitiesAndVariantsAreAMessageNeverAnErrorPage(string quantity)
    {
        using var browser = await OpenAsync();
        await browser.GetAsync("/products/sourdough-loaf");
        Store.ResetRecording();

        var badQuantity = await browser.PostWithTokenAsync("/products/sourdough-loaf", "/cart/items", ("variantId", VariantOf("sourdough-loaf")), ("quantity", quantity));
        var badVariant = await browser.PostWithTokenAsync("/products/sourdough-loaf", "/cart/items", ("variantId", "variant_x/../../admin"), ("quantity", "1"));
        var noVariant = await browser.PostWithTokenAsync("/products/sourdough-loaf", "/cart/items", ("quantity", "1"));
        var badItem = await browser.PostWithTokenAsync("/products/sourdough-loaf", "/cart/items/not-an-item", ("quantity", "1"));

        foreach (var response in new[] { badQuantity, badVariant, noVariant, badItem })
        {
            Assert.Equal(HttpStatusCode.SeeOther, response.Status);
            Assert.Equal("/cart?m=invalid", response.Location);
        }

        Assert.DoesNotContain(Store.Calls, c => c.Method != "GET");
        var page = await browser.GetAsync("/cart?m=invalid");
        Assert.Contains("could not be processed", page.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("nope")]
    [InlineData("")]
    public async Task OnlyMessageCodesFromTheFixedListAreShown(string code)
    {
        using var browser = await OpenAsync();

        var page = await browser.GetAsync("/cart?m=" + Uri.EscapeDataString(code));

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.DoesNotContain("<script>alert(1)", page.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"shop-message\"", page.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoreDownOnAnAddIsA503PageAndTheCartCookieIsKept()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cookie = browser.Cookies["__Host-onebiz-shop-cart"];
        Store.FailNext("POST", "/line-items", 500);

        var failed = await AddAsync(browser, "country-rye");
        Assert.Equal(cookie, browser.Cookies["__Host-onebiz-shop-cart"]);
        var recovered = await browser.GetAsync("/cart");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
        Assert.Contains("temporarily unavailable", failed.Body, StringComparison.Ordinal);
        Assert.Contains("Sourdough loaf", recovered.Body, StringComparison.Ordinal);
        // The failed write was not repeated.
        Assert.Equal(1, Store.CallsTo("POST", "/line-items").Count(c => c.Body.Contains(VariantOf("country-rye"), StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("abc<script>")]
    [InlineData("-5")]
    [InlineData("99999999")]
    [InlineData("")]
    public async Task AMalformedCounterCookieShowsNoCounterAndIsNeverEchoed(string value)
    {
        using var browser = await OpenAsync();
        browser.Cookies["__Host-onebiz-shop-count"] = value;

        var page = await browser.GetAsync("/products");

        Assert.DoesNotContain("<script>", page.Body.Replace("<script src", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("shop-cart-count", page.Body, StringComparison.Ordinal);
    }

    // ---- checkout ----

    [Fact]
    public async Task CheckoutHappyPathCallsTheStoreInOrderPlacesOneOrderAndShowsTheConfirmation()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf", 2);
        var cart = Store.LatestCart;
        var page = await browser.GetAsync("/checkout");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Equal("no-store", page.Header("Cache-Control"));
        Assert.Equal("15.00", Hidden(page.Body, "ExpectedTotal"));
        Assert.Contains("Pay on delivery", page.Body, StringComparison.Ordinal);
        Assert.Contains("We do not ask for any card details", page.Body, StringComparison.Ordinal);
        Assert.Contains("Standard courier", page.Body, StringComparison.Ordinal);
        Assert.Contains("3.00", page.Body, StringComparison.Ordinal);
        Assert.Contains("7.50", page.Body, StringComparison.Ordinal);
        Assert.Contains("<option value=\"al\" selected=\"selected\">Albania</option>", page.Body, StringComparison.Ordinal);
        Store.ResetRecording();

        var placed = await CheckoutAsync(browser);

        Assert.Equal(HttpStatusCode.SeeOther, placed.Status);
        Assert.Equal("/checkout/confirmation", placed.Location);
        Assert.Equal(
            [
                "GET /store/carts/{cart}?fields=%2Bpayment_collection.id%2C%2Bshipping_methods.shipping_option_id",
                "GET /store/regions?limit=1",
                "POST /store/carts/{cart}?fields=%2Bpayment_collection.id%2C%2Bshipping_methods.shipping_option_id",
                "GET /store/shipping-options?cart_id={cart}",
                "POST /store/carts/{cart}/shipping-methods?fields=%2Bpayment_collection.id%2C%2Bshipping_methods.shipping_option_id",
                "GET /store/carts/{cart}?fields=%2Bpayment_collection.id%2C%2Bshipping_methods.shipping_option_id",
                "GET /store/payment-providers?region_id=" + StubMedusaStore.RegionId,
                "POST /store/payment-collections",
                "POST /store/payment-collections/{collection}/payment-sessions",
                "POST /store/carts/{cart}/complete",
            ],
            Store.Calls.Select(c => Normalize(c, cart)).Select(c => c.Replace(cart.PaymentCollectionId ?? "-", "{collection}", StringComparison.Ordinal)));

        // The cart is gone from the browser, the order cookie is set and the order exists once.
        Assert.DoesNotContain("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.DoesNotContain("__Host-onebiz-shop-count", browser.Cookies.Keys);
        var orderCookie = placed.SetCookie("__Host-onebiz-shop-order")!;
        Assert.Contains("max-age=3600", orderCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", orderCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", orderCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", orderCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", orderCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", orderCookie, StringComparison.OrdinalIgnoreCase);
        var order = Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
        Assert.DoesNotContain(order.Id, orderCookie, StringComparison.Ordinal);

        // What the store received.
        var update = JsonBody(Store.CallsTo("POST", $"/store/carts/{cart.Id}").First(c => c.PathAndQuery.StartsWith($"/store/carts/{cart.Id}?", StringComparison.Ordinal)));
        Assert.Equal("ana@example.test", update.GetProperty("email").GetString());
        Assert.Equal("al", update.GetProperty("shipping_address").GetProperty("country_code").GetString());
        Assert.Equal("Rruga e Kavajes 18", update.GetProperty("billing_address").GetProperty("address_1").GetString());
        Assert.Equal("so_standardcourier01", JsonBody(Store.CallsTo("POST", "/shipping-methods").Single()).GetProperty("option_id").GetString());
        Assert.Equal("pp_system_default", JsonBody(Store.CallsTo("POST", "/payment-sessions").Single()).GetProperty("provider_id").GetString());

        var confirmation = await browser.GetAsync("/checkout/confirmation");
        var again = await browser.GetAsync("/checkout/confirmation");
        Assert.Equal(HttpStatusCode.OK, confirmation.Status);
        Assert.Equal("no-store", confirmation.Header("Cache-Control"));
        Assert.Contains($"#{order.DisplayId}", confirmation.Body, StringComparison.Ordinal);
        Assert.Contains("Sourdough loaf", confirmation.Body, StringComparison.Ordinal);
        Assert.Contains("ana@example.test", confirmation.Body, StringComparison.Ordinal);
        Assert.Contains("Rruga e Kavajes 18", confirmation.Body, StringComparison.Ordinal);
        Assert.Contains("15.00 EUR", confirmation.Body, StringComparison.Ordinal);
        Assert.Contains("What happens next", confirmation.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(order.Id, confirmation.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, again.Status);
    }

    private static System.Text.Json.JsonElement JsonBody(StubCall call) => System.Text.Json.JsonDocument.Parse(call.Body).RootElement.Clone();

    [Fact]
    public async Task CheckoutWithAnEmptyOrMissingCartGoesBackToTheCart()
    {
        using var browser = await OpenAsync();
        Store.ResetRecording();

        var empty = await browser.GetAsync("/checkout");
        var posted = await browser.PostWithTokenAsync("/products/sourdough-loaf", "/checkout", ("Email", "a@b.test"));

        Assert.Equal("/cart", empty.Location);
        Assert.Equal("/cart?m=gone", posted.Location);
        Assert.DoesNotContain(Store.Calls.TakeLast(3), c => c.PathAndQuery.Contains("/complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidationErrorsAreShownNextToTheFieldsTheEnteredValuesAreKeptAndTheStoreIsNotCalled()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        await browser.GetAsync("/checkout");
        Store.ResetRecording();

        var response = await CheckoutAsync(
            browser,
            null,
            null,
            ("Email", "not-an-email"),
            ("FirstName", ""),
            ("LastName", new string('x', 81)),
            ("Phone", "abc"),
            ("City", "Tirana <b>"),
            ("CountryCode", "al"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.Status);
        Assert.Contains("Enter a valid email address.", response.Body, StringComparison.Ordinal);
        Assert.Contains("Enter your first name.", response.Body, StringComparison.Ordinal);
        Assert.Contains("The last name is too long", response.Body, StringComparison.Ordinal);
        Assert.Contains("Enter a phone number of 6 to 30 characters.", response.Body, StringComparison.Ordinal);
        Assert.Contains("id=\"f-email-error\"", response.Body, StringComparison.Ordinal);
        Assert.Contains("aria-describedby=\"f-email-error\"", response.Body, StringComparison.Ordinal);
        Assert.Contains("value=\"not-an-email\"", response.Body, StringComparison.Ordinal);
        Assert.Contains("value=\"Rruga e Kavajes 18\"", response.Body, StringComparison.Ordinal);
        // The entered value is encoded when it is shown again.
        Assert.Contains("value=\"Tirana &lt;b&gt;\"", response.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(Store.Calls, c => c.Method != "GET");
    }

    [Fact]
    public async Task ACountryOutsideTheRegionIsRefusedBeforeTheStoreAndAStoreRefusalRedisplaysTheForm()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        await browser.GetAsync("/checkout");
        Store.ResetRecording();

        var wrongCountry = await CheckoutAsync(browser, null, null, ("CountryCode", "us"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongCountry.Status);
        Assert.Contains("We do not deliver to that country.", wrongCountry.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(Store.Calls, c => c.Method != "GET");

        Store.FailNext("POST", $"/store/carts/{Store.LatestCart.Id}", 400);
        var refused = await CheckoutAsync(browser);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
        Assert.Contains("did not accept these details", refused.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Country with code", refused.Body, StringComparison.Ordinal);
        Assert.Empty(Store.CallsTo("POST", "/complete"));
    }

    [Fact]
    public async Task ADeliveryOptionThatIsNotListedForTheAddressRedisplaysTheFormAndPlacesNothing()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.ResetRecording();

        var response = await CheckoutAsync(browser, null, "so_unlistedoption0001");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.Status);
        Assert.Contains("not available for your address", response.Body, StringComparison.Ordinal);
        Assert.Empty(Store.CallsTo("POST", "/shipping-methods"));
        Assert.Empty(Store.CallsTo("POST", "/complete"));
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
    }

    [Fact]
    public async Task AChangedTotalIsShownAgainInsteadOfPlacingTheOrderAndTheNextSubmitSucceeds()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var page = await browser.GetAsync("/checkout");
        var seen = Hidden(page.Body, "ExpectedTotal");
        var original = Store.ShippingOptions[0].Amount;
        try
        {
            Store.ShippingOptions[0].Amount = original + 1m;
            Store.ResetRecording();

            var changed = await browser.PostAsync("/checkout", ValidDetails
                .Select(d => KeyValuePair.Create(d.Name, d.Value))
                .Concat([
                    KeyValuePair.Create("__RequestVerificationToken", ShopBrowser.ExtractToken(page.Body)!),
                    KeyValuePair.Create("ExpectedTotal", seen),
                    KeyValuePair.Create("ExpectedOptionId", "so_standardcourier01"),
                    KeyValuePair.Create("ShippingOptionId", "so_standardcourier01"),
                ]));

            Assert.Equal(HttpStatusCode.Conflict, changed.Status);
            Assert.Contains("The total has changed", changed.Body, StringComparison.Ordinal);
            Assert.Empty(Store.CallsTo("POST", "/complete"));
            Assert.DoesNotContain(Store.Orders.Values, o => o.Cart.Id == Store.LatestCart.Id);
            Assert.Equal((decimal.Parse(seen, System.Globalization.CultureInfo.InvariantCulture) + 1m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), Hidden(changed.Body, "ExpectedTotal"));

            var retry = await CheckoutAsync(browser);
            Assert.Equal(HttpStatusCode.SeeOther, retry.Status);
        }
        finally
        {
            Store.ShippingOptions[0].Amount = original;
        }
    }

    [Fact]
    public async Task ChoosingAnotherDeliveryOptionThanThePreselectedOneIsNotATotalChange()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");

        var placed = await CheckoutAsync(browser, null, "so_expresscourier001");

        Assert.Equal(HttpStatusCode.SeeOther, placed.Status);
        Assert.Equal("so_expresscourier001", Store.LatestCart.ShippingMethod!.Id);
        var confirmation = await browser.GetAsync("/checkout/confirmation");
        Assert.Contains("13.50 EUR", confirmation.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACompleteThatFailsBeforeTheOrderExistsKeepsTheCartAndTheRetryReusesThePaymentCollection()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        var ordersBefore = Store.Orders.Count;
        var collectionsBefore = Store.PaymentCollectionsCreated;
        var sessionsBefore = Store.PaymentSessionsCreated;
        Store.FailNext("POST", $"/store/carts/{cart.Id}/complete", 500);

        var failed = await CheckoutAsync(browser);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
        // A 500 on complete is ambiguous: the order may exist, so the page must not claim that nothing happened.
        Assert.Contains("We could not confirm your order yet.", failed.Body, StringComparison.Ordinal);
        Assert.Contains("value=\"ana@example.test\"", failed.Body, StringComparison.Ordinal);
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.DoesNotContain("__Host-onebiz-shop-order", browser.Cookies.Keys);
        Assert.Equal(ordersBefore, Store.Orders.Count);

        var retried = await PostCheckoutAsync(browser, failed.Body);

        Assert.Equal(HttpStatusCode.SeeOther, retried.Status);
        Assert.Equal("/checkout/confirmation", retried.Location);
        Assert.Equal(ordersBefore + 1, Store.Orders.Count);
        Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
        // The payment collection of the first attempt is reused (a second one would be refused by the store); the session is opened again.
        Assert.DoesNotContain(Store.Calls, c => c.Method == "POST" && c.PathAndQuery == "/store/payment-collections");
        Assert.Equal(collectionsBefore + 1, Store.PaymentCollectionsCreated);
        Assert.Equal(sessionsBefore + 2, Store.PaymentSessionsCreated);
    }

    [Fact]
    public async Task ACompleteWhoseAnswerIsLostCreatesNoSecondOrderWhetherTheFormIsSubmittedAgainOrTheCheckoutIsOpened()
    {
        using var browser = await OpenAsync();
        using var other = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        var cartCookie = browser.Cookies["__Host-onebiz-shop-cart"];
        var ordersBefore = Store.Orders.Count;
        Store.AmbiguousCompleteFailures = 1;

        var failed = await CheckoutAsync(browser);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.Equal(ordersBefore + 1, Store.Orders.Count);
        Assert.Contains("We could not confirm your order yet. Please do not order again: press Place order once more to check.", failed.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was charged", failed.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("could not place your order", failed.Body, StringComparison.Ordinal);

        // The same form again: the store refuses changes to the completed cart, completing it returns the order that exists.
        var again = await PostCheckoutAsync(browser, failed.Body);
        Assert.Equal(HttpStatusCode.SeeOther, again.Status);
        Assert.Equal("/checkout/confirmation", again.Location);
        Assert.Equal(ordersBefore + 1, Store.Orders.Count);
        Assert.DoesNotContain("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/checkout/confirmation")).Status);

        // Opening the checkout with a cart that is already an order also leads to that order.
        other.Cookies["__Host-onebiz-shop-cart"] = cartCookie;
        var opened = await other.GetAsync("/checkout");
        Assert.Equal(HttpStatusCode.SeeOther, opened.Status);
        Assert.Equal("/checkout/confirmation", opened.Location);
        Assert.DoesNotContain("__Host-onebiz-shop-cart", other.Cookies.Keys);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/checkout/confirmation")).Status);
        Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
    }

    [Fact]
    public async Task ACompletedCartKeepsItsCookieWhenTheStoreIsDownSoThatTheNextTryShowsTheOrder()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.AmbiguousCompleteFailures = 1;
        await CheckoutAsync(browser);
        Store.FailNext("POST", "/complete", 500);

        var down = await browser.GetAsync("/checkout");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.Status);
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);

        Assert.Equal("/checkout/confirmation", (await browser.GetAsync("/checkout")).Location);
    }

    [Fact]
    public async Task VariantsAreListedCheapestFirstAndTheirPriceIsShownAsFrom()
    {
        using var browser = await OpenAsync();

        var page = (await browser.GetAsync("/products/apple-tart")).Body;

        Assert.True(page.IndexOf("Small - ", StringComparison.Ordinal) < page.IndexOf("Large - ", StringComparison.Ordinal));
        Assert.Contains("shop-from", page, StringComparison.Ordinal);
        Assert.DoesNotContain("shop-from", (await browser.GetAsync("/cart")).Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("al", "Albania")]
    [InlineData("zz1", "ZZ1")]
    [InlineData(null, "")]
    public void CountryNamesFallBackToTheCode(string? code, string expected) => Assert.Equal(expected, ShopHtml.CountryName(code));

    [Fact]
    public async Task APaymentStepThatFailsRedisplaysTheFormWithAGenericMessage()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.FailNext("POST", "/payment-sessions", 500);

        var failed = await CheckoutAsync(browser);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
        Assert.Contains("We could not finish your order yet.", failed.Body, StringComparison.Ordinal);
        Assert.Empty(Store.CallsTo("POST", $"/store/carts/{Store.LatestCart.Id}/complete"));
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
    }

    [Fact]
    public async Task PostingTheSameFormTwiceEndsOnTheSameOrder()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        using var twin = new ShopBrowser(fixture.CreateSiteClient(Main));
        foreach (var cookie in browser.Cookies)
        {
            twin.Cookies[cookie.Key] = cookie.Value;
        }

        var page = await browser.GetAsync("/checkout");
        var twinPage = await twin.GetAsync("/checkout");

        var results = await Task.WhenAll(PostAsync(browser, page.Body), PostAsync(twin, twinPage.Body));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.SeeOther, r.Status));
        Assert.All(results, r => Assert.Equal("/checkout/confirmation", r.Location));
        Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);

        Task<ShopResponse> PostAsync(ShopBrowser who, string html)
        {
            var fields = ValidDetails.ToDictionary(d => d.Name, d => d.Value);
            fields["__RequestVerificationToken"] = ShopBrowser.ExtractToken(html)!;
            fields["ExpectedTotal"] = Hidden(html, "ExpectedTotal");
            fields["ExpectedOptionId"] = Hidden(html, "ExpectedOptionId");
            fields["ShippingOptionId"] = "so_standardcourier01";
            return who.PostAsync("/checkout", fields);
        }
    }

    [Fact]
    public async Task ASecondSubmitAfterSuccessFindsTheOrderCookieAndAnOldCartCookieFindsTheSameOrder()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var oldCartCookie = browser.Cookies["__Host-onebiz-shop-cart"];
        var page = await browser.GetAsync("/checkout");
        var token = ShopBrowser.ExtractToken(page.Body)!;
        Assert.Equal(HttpStatusCode.SeeOther, (await CheckoutAsync(browser)).Status);
        var ordersAfterFirst = Store.Orders.Count;

        // No cart cookie any more, order cookie present: back to the confirmation.
        var second = await browser.PostAsync("/checkout", ValidDetails.Select(d => KeyValuePair.Create(d.Name, d.Value)).Append(KeyValuePair.Create("__RequestVerificationToken", token)));
        Assert.Equal(HttpStatusCode.SeeOther, second.Status);
        Assert.Equal("/checkout/confirmation", second.Location);

        // The old cart cookie is still valid for this site: the cart is completed, so completing it again returns the same order.
        browser.Cookies["__Host-onebiz-shop-cart"] = oldCartCookie;
        var third = await browser.PostAsync("/checkout", ValidDetails.Select(d => KeyValuePair.Create(d.Name, d.Value)).Append(KeyValuePair.Create("__RequestVerificationToken", token)));
        Assert.Equal(HttpStatusCode.SeeOther, third.Status);
        Assert.Equal("/checkout/confirmation", third.Location);
        Assert.Equal(ordersAfterFirst, Store.Orders.Count);
    }

    [Fact]
    public async Task ConfirmationNeedsTheOrderCookieAndIgnoresATamperedOne()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Assert.Equal(HttpStatusCode.SeeOther, (await CheckoutAsync(browser)).Status);
        var order = Store.Orders.Values.MaxBy(o => o.DisplayId)!;
        using var anonymous = new ShopBrowser(fixture.CreateSiteClient(Main));
        using var plain = new ShopBrowser(fixture.CreateSiteClient(Main));
        plain.Cookies["__Host-onebiz-shop-order"] = order.Id;
        using var garbage = new ShopBrowser(fixture.CreateSiteClient(Main));
        garbage.Cookies["__Host-onebiz-shop-order"] = "CfDJ8garbagegarbagegarbage";
        var withId = await anonymous.GetAsync($"/checkout/confirmation?order={order.Id}");

        var results = new[] { await anonymous.GetAsync("/checkout/confirmation"), await plain.GetAsync("/checkout/confirmation"), await garbage.GetAsync("/checkout/confirmation"), withId };

        Assert.All(results, r =>
        {
            Assert.Equal(HttpStatusCode.Redirect, r.Status);
            Assert.Equal("/", r.Location);
        });
    }

    [Fact]
    public async Task CheckoutWithTheStoreDownIsA503PageAndKeepsTheCart()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        // The client retries a failed read twice, so three failures make the store look down.
        Store.FailNext("GET", "/store/carts/", 500, 3);

        var down = await browser.GetAsync("/checkout");
        var back = await browser.GetAsync("/checkout");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.Status);
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.Equal(HttpStatusCode.OK, back.Status);
    }

    [Fact]
    public async Task ShopPagesAreStyledAndNavigableTheErrorPageIsInTheSiteTheme()
    {
        using var browser = await OpenAsync();

        var missing = await browser.GetAsync("/no-such-page");
        var css = await browser.GetAsync("/OneBiz.Website.ShopTheme/css/shop.css?v=1");
        var home = await browser.GetAsync("/");

        using var api = new HttpRequestMessage(HttpMethod.Get, "/no-such-page");
        api.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var apiClient = fixture.CreateSiteClient(Main);
        using var apiResponse = await apiClient.SendAsync(api, Ct);

        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Contains("Page not found", missing.Body, StringComparison.Ordinal);
        // A client that does not ask for HTML keeps the bare status.
        Assert.Equal(HttpStatusCode.NotFound, apiResponse.StatusCode);
        Assert.Empty(await apiResponse.Content.ReadAsStringAsync(Ct));
        Assert.Contains("class=\"shop-header\"", missing.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, css.Status);
        Assert.Contains("prefers-reduced-motion", css.Body, StringComparison.Ordinal);
        Assert.Contains("<a class=\"shop-skip\" href=\"#main\">", home.Body, StringComparison.Ordinal);
        Assert.Contains("id=\"main\"", home.Body, StringComparison.Ordinal);
        Assert.Contains("class=\"shop-footer\"", home.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("https://fonts.", home.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("cdn.jsdelivr", home.Body, StringComparison.Ordinal);
    }

    // ---- review fixes ----

    private static string Money(decimal amount) => amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(0.2, 0, "9.60")]
    [InlineData(0, 3, "6.00")]
    [InlineData(0.2, 1, "8.40")]
    public async Task ATaxedOrDiscountedShippingPriceNeverLocksTheCheckoutAndTheShownTotalIsTheOrdersTotal(double rate, double discount, string expected)
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.ShippingTaxRate = (decimal)rate;
        Store.ShippingDiscount = (decimal)discount;
        try
        {
            var page = await browser.GetAsync("/checkout");
            // The option is not on the cart yet, so the first total is an estimate from the list price.
            Assert.Equal("9.00", Hidden(page.Body, "ExpectedTotal"));

            var first = await PostCheckoutAsync(browser, page.Body);
            var conflicts = 0;
            var last = first;
            while (last.Status == HttpStatusCode.Conflict && conflicts < 3)
            {
                conflicts++;
                // The redisplay shows the cart's own total, which is what the next submit is checked against.
                Assert.Equal(expected, Hidden(last.Body, "ExpectedTotal"));
                Assert.Contains(expected + " EUR", Text(last.Body), StringComparison.Ordinal);
                last = await PostCheckoutAsync(browser, last.Body);
            }

            Assert.True(conflicts <= 1, "at most one 409");
            Assert.Equal(HttpStatusCode.SeeOther, last.Status);
            var confirmation = await browser.GetAsync("/checkout/confirmation");
            Assert.Contains(expected + " EUR", confirmation.Body, StringComparison.Ordinal);
            Assert.Equal(Money(Store.LatestCart.Subtotal(Store) + ShippingOfLatest()), expected);
        }
        finally
        {
            Store.ShippingTaxRate = 0m;
            Store.ShippingDiscount = 0m;
        }
    }

    private decimal ShippingOfLatest()
    {
        var order = Store.Orders.Values.Single(o => o.Cart.Id == Store.LatestCart.Id);
        return Store.OrderTotalFor(order) - order.Cart.Subtotal(Store);
    }

    [Fact]
    public async Task ReopeningTheCheckoutWhenTheOptionIsOnTheCartShowsTheCartsTotalNotAnEstimate()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.ShippingTaxRate = 0.2m;
        try
        {
            var conflict = await CheckoutAsync(browser);
            Assert.Equal(HttpStatusCode.Conflict, conflict.Status);

            var reopened = await browser.GetAsync("/checkout");

            Assert.Equal("9.60", Hidden(reopened.Body, "ExpectedTotal"));
            Assert.Equal(HttpStatusCode.SeeOther, (await PostCheckoutAsync(browser, reopened.Body)).Status);
        }
        finally
        {
            Store.ShippingTaxRate = 0m;
        }
    }

    // ---- review fixes, round 2 ----

    /// <summary>Subtotal + Delivery + Tax - Discount of the summary rows, and the Total row.</summary>
    private static (decimal Rows, decimal Total) SummaryRows(string html)
    {
        var list = Regex.Match(html, "<dl class=\"shop-totals\">(.*?)</dl>", RegexOptions.Singleline).Groups[1].Value;
        decimal rows = 0m, total = -1m;
        foreach (Match row in Regex.Matches(list, "<div[^>]*><dt>(.*?)</dt><dd>(.*?)</dd></div>", RegexOptions.Singleline))
        {
            var label = row.Groups[1].Value.Trim();
            var amountText = Regex.Match(Text(Regex.Replace(row.Groups[2].Value, "<[^>]+>", string.Empty)), "-?\\d+\\.\\d\\d");
            var amount = amountText.Success ? decimal.Parse(amountText.Value, System.Globalization.CultureInfo.InvariantCulture) : 0m;
            switch (label)
            {
                case "Total":
                    total = amount;
                    break;
                case "Subtotal" or "Delivery" or "Tax":
                    rows += amount;
                    break;
                case "Discount":
                    rows -= Math.Abs(amount);
                    break;
                default:
                    Assert.Fail("Unexpected summary row " + label);
                    break;
            }
        }

        return (rows, total);
    }

    private static void AssertRowsAddUp(string html, string expectedTotal)
    {
        var (rows, total) = SummaryRows(html);
        Assert.Equal(decimal.Parse(expectedTotal, System.Globalization.CultureInfo.InvariantCulture), total);
        Assert.Equal(total, rows);
    }

    [Theory]
    [InlineData(0.2, 0, "9.60")]
    [InlineData(0, 3, "6.00")]
    [InlineData(0.2, 1, "8.40")]
    [InlineData(0.2, 3, "6.00")]
    public async Task TheSummaryRowsAddUpToTheTotalBeforeAndAfterThe409AndOnTheConfirmation(double rate, double discount, string expected)
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.ShippingTaxRate = (decimal)rate;
        Store.ShippingDiscount = (decimal)discount;
        try
        {
            var page = await browser.GetAsync("/checkout");
            AssertRowsAddUp(page.Body, "9.00");

            var first = await PostCheckoutAsync(browser, page.Body);
            var last = first;
            if (first.Status == HttpStatusCode.Conflict)
            {
                AssertRowsAddUp(first.Body, expected);
                var reopened = await browser.GetAsync("/checkout");
                AssertRowsAddUp(reopened.Body, expected);
                last = await PostCheckoutAsync(browser, reopened.Body);
            }

            Assert.Equal(HttpStatusCode.SeeOther, last.Status);
            var confirmation = await browser.GetAsync("/checkout/confirmation");
            AssertRowsAddUp(confirmation.Body, expected);
        }
        finally
        {
            Store.ShippingTaxRate = 0m;
            Store.ShippingDiscount = 0m;
        }
    }

    [Fact]
    public async Task ATaxedDeliveryIsShownWithoutItsTaxAndTheTaxRowCarriesTheTax()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.ShippingTaxRate = 0.2m;
        try
        {
            var conflict = await CheckoutAsync(browser);

            var summary = Text(Regex.Match(conflict.Body, "<dl class=\"shop-totals\">.*?</dl>", RegexOptions.Singleline).Value);
            Assert.Matches("Delivery</dt><dd>€3\\.00", summary);
            Assert.Matches("Tax</dt><dd>€0\\.60", summary);
            Assert.DoesNotContain("3.60", summary, StringComparison.Ordinal);
        }
        finally
        {
            Store.ShippingTaxRate = 0m;
        }
    }

    [Fact]
    public async Task TheCartPageShowsTheDeliveryWithoutTaxAndTheDiscountOfAShippingMethodOnTheCart()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.ShippingTaxRate = 0.2m;
        Store.ShippingDiscount = 1m;
        try
        {
            Assert.Equal(HttpStatusCode.Conflict, (await CheckoutAsync(browser)).Status);

            var cart = Text((await browser.GetAsync("/cart")).Body);

            var summary = Regex.Match(cart, "<dl class=\"shop-totals\">.*?</dl>", RegexOptions.Singleline).Value;
            Assert.Matches("Delivery</dt><dd>€3\\.00", summary);
            Assert.Matches("Tax</dt><dd>€0\\.40", summary);
            Assert.Matches("Discount</dt><dd>-€1\\.00", summary);
        }
        finally
        {
            Store.ShippingTaxRate = 0m;
            Store.ShippingDiscount = 0m;
        }
    }

    [Fact]
    public async Task AnAmbiguousCompleteWhileTheStoreStaysDownStillTellsTheVisitorNotToOrderAgain()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        Store.AmbiguousCompleteFailures = 1;
        Store.StoreDownAfterAmbiguousComplete = true;
        try
        {
            var failed = await CheckoutAsync(browser);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
            Assert.Contains("We could not confirm your order yet. Please do not order again", failed.Body, StringComparison.Ordinal);
            Assert.Contains("href=\"/checkout\"", failed.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("temporarily unavailable", failed.Body, StringComparison.Ordinal);
            Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        }
        finally
        {
            Store.StoreDownAfterAmbiguousComplete = false;
            Store.ClearFailures();
        }

        // The link recovers the order that exists.
        Assert.Equal("/checkout/confirmation", (await browser.GetAsync("/checkout")).Location);
        Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
    }

    [Fact]
    public async Task ACompleteAnswered409WhileTheCartIsNotCompletedIsAnUnknownOutcomeAndTheRetryEndsOnOneOrder()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        var ordersBefore = Store.Orders.Count;
        Store.FailNext("POST", $"/store/carts/{cart.Id}/complete", 409);

        var busy = await CheckoutAsync(browser);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.Status);
        Assert.Contains("We could not confirm your order yet.", busy.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing was charged", busy.Body, StringComparison.Ordinal);
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        Assert.Equal(ordersBefore, Store.Orders.Count);

        var retried = await PostCheckoutAsync(browser, busy.Body);

        Assert.Equal(HttpStatusCode.SeeOther, retried.Status);
        Assert.Equal(ordersBefore + 1, Store.Orders.Count);
        Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
    }

    [Fact]
    public async Task WhenTheCartCannotBeReadAfterARefusedStepTheVisitorIsNeverToldNothingWasCharged()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var page = await browser.GetAsync("/checkout");
        Store.FailNext("POST", $"/store/carts/{Store.LatestCart.Id}?", 400);
        // The first read of the cart is the checkout's own; the next ones (the read after the refusal, with its retries) fail.
        Store.FailNext("GET", "/store/carts/", 500, times: 3, skip: 1);
        try
        {
            var failed = await PostCheckoutAsync(browser, page.Body);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
            Assert.Contains("We could not confirm your order yet.", failed.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("Nothing was charged", failed.Body, StringComparison.Ordinal);
        }
        finally
        {
            Store.ClearFailures();
        }
    }

    // ---- review fixes, round 3 ----

    [Theory]
    [InlineData("/store/carts/{cart}?", 409)]
    [InlineData("/shipping-methods", 409)]
    [InlineData("/store/payment-collections", 409)]
    [InlineData("/payment-sessions", 409)]
    [InlineData("/store/carts/{cart}?", 500)]
    [InlineData("/payment-sessions", 500)]
    public async Task AStepThatFailsWhileAnotherSubmitPlacesTheOrderEndsOnThatOrder(string path, int status)
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        Store.ResetRecording();
        Store.FailNext("POST", path.Replace("{cart}", cart.Id, StringComparison.Ordinal), status, then: () => Store.CompleteElsewhere(cart));

        var answer = await CheckoutAsync(browser);

        Assert.Equal(HttpStatusCode.SeeOther, answer.Status);
        Assert.Equal("/checkout/confirmation", answer.Location);
        Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
        if (path == "/store/payment-collections")
        {
            // No payment write goes to the collection of the order that exists.
            Assert.DoesNotContain(Store.Calls, c => c.Method == "POST" && c.PathAndQuery.EndsWith("/payment-sessions", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task APaymentCollectionThatAConcurrentSubmitCreatesIsReusedAfterA409()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        Store.FailNext("POST", "/store/payment-collections", 409, then: () => cart.PaymentCollectionId = "paycol_01CONCURRENT0001");

        var answer = await CheckoutAsync(browser);

        Assert.Equal("/checkout/confirmation", answer.Location);
        Assert.Contains(Store.Calls, c => c.PathAndQuery == "/store/payment-collections/paycol_01CONCURRENT0001/payment-sessions");
    }

    [Theory]
    [InlineData("/store/carts/{cart}?")]
    [InlineData("/shipping-methods")]
    [InlineData("/payment-sessions")]
    public async Task AStepAnswered409BeforeTheOrderExistsMakesNoClaimAboutTheOutcomeAndTheRetrySucceeds(string path)
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        Store.FailNext("POST", path.Replace("{cart}", cart.Id, StringComparison.Ordinal), 409);

        var busy = await CheckoutAsync(browser);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.Status);
        Assert.Contains("We could not finish your order yet.", busy.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("charged", busy.Body, StringComparison.Ordinal);
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);

        Assert.Equal(HttpStatusCode.SeeOther, (await PostCheckoutAsync(browser, busy.Body)).Status);
        Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
    }

    [Fact]
    public async Task AnUnconfirmedOrderKeepsItsCartCookieWhenTheFormCannotBeRebuilt()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        var cart = Store.LatestCart;
        var page = await browser.GetAsync("/checkout");
        Store.AmbiguousCompleteFailures = 1;
        // The submit lists the options once; the list for the redisplayed form is answered 404.
        Store.FailNext("GET", "/store/shipping-options", 404, skip: 1);
        try
        {
            var failed = await PostCheckoutAsync(browser, page.Body);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
            Assert.Contains("use the button below to check", failed.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("press Place order", failed.Body, StringComparison.Ordinal);
            Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        }
        finally
        {
            Store.ClearFailures();
        }

        Assert.Equal("/checkout/confirmation", (await browser.GetAsync("/checkout")).Location);
        Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
    }

    [Fact]
    public async Task AnotherOptionThanTheTaxedOneOnTheCartIsEstimatedWithoutTheTaxOfTheOldOne()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.ShippingTaxRate = 0.2m;
        try
        {
            var first = await CheckoutAsync(browser);
            Assert.Equal(HttpStatusCode.Conflict, first.Status);

            // The form comes back for an invalid field with the other option selected.
            var other = await PostCheckoutAsync(browser, first.Body, null, "so_expresscourier001", ("Email", "not an address"));

            Assert.Equal(HttpStatusCode.UnprocessableEntity, other.Status);
            AssertRowsAddUp(other.Body, "13.50");
            Assert.DoesNotContain("<dt>Tax</dt>", other.Body, StringComparison.Ordinal);
        }
        finally
        {
            Store.ShippingTaxRate = 0m;
        }
    }

    [Theory]
    [InlineData(409, true)]
    [InlineData(400, false)]
    public async Task RecoveringACompletedCartKeepsTheCookieOnA409AndClearsItOnADefiniteRefusal(int status, bool cookieKept)
    {
        var (browser, cart) = await LostAnswerAsync();
        using var _ = browser;
        Store.FailNext("POST", $"/store/carts/{cart.Id}/complete", status);

        var opened = await browser.GetAsync("/cart");

        Assert.Equal(cookieKept, browser.Cookies.ContainsKey("__Host-onebiz-shop-cart"));
        Assert.Equal(cookieKept ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, opened.Status);
        if (cookieKept)
        {
            // The order is still reachable.
            Assert.Equal("/checkout/confirmation", (await browser.GetAsync("/cart")).Location);
            Assert.Single(Store.Orders.Values, o => o.Cart.Id == cart.Id);
        }
    }

    private static bool SubmitIsDisabled(string html) =>
        Regex.IsMatch(html, "<button type=\"submit\"[^>]*disabled");

    [Fact]
    public async Task AnAddressWithoutDeliveryOptionsCanBeSavedAndChangedAndDoesNotLockTheVisitor()
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.OptionlessCountries.Add("de");
        try
        {
            var page = await browser.GetAsync("/checkout");

            // Germany has no option: submitting without one saves the address and says so at the delivery section.
            var saved = await PostCheckoutAsync(browser, page.Body, null, "", ("CountryCode", "de"));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, saved.Status);
            Assert.Contains("We have no delivery option for this address.", saved.Body, StringComparison.Ordinal);
            Assert.False(SubmitIsDisabled(saved.Body));
            Assert.Equal("de", Store.LatestCart.ShippingAddress!.Value.GetProperty("country_code").GetString());
            Assert.Empty(Store.CallsTo("POST", "/shipping-methods"));
            Assert.Empty(Store.CallsTo("POST", "/complete"));

            // Reloading lists the options of the saved address (none) and the form can still be submitted.
            var reloaded = await browser.GetAsync("/checkout");
            Assert.Contains("No delivery options are available right now.", reloaded.Body, StringComparison.Ordinal);
            Assert.False(SubmitIsDisabled(reloaded.Body));

            // Changing the country recovers: the address is saved again and the options are listed to choose from.
            var changed = await PostCheckoutAsync(browser, reloaded.Body, null, "", ("CountryCode", "al"));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, changed.Status);
            Assert.Contains("Choose a delivery option.", changed.Body, StringComparison.Ordinal);
            Assert.Contains("Standard courier", changed.Body, StringComparison.Ordinal);

            var placed = await PostCheckoutAsync(browser, changed.Body);
            Assert.Equal(HttpStatusCode.SeeOther, placed.Status);
        }
        finally
        {
            Store.OptionlessCountries.Clear();
        }
    }

    [Fact]
    public async Task ASoldOutVariantIsShownAsSoldOutBecauseTheInventoryFieldsAreRequested()
    {
        Store.Products.Single(p => p.Handle == "last-cake").EffectiveVariants[0].Stock = 0;
        try
        {
            Store.ResetRecording();
            // The catalog is cached per site, so a site of its own reads the store afresh.
            using var fresh = await OpenAsync("shop-soldout");
            var page = await fresh.GetAsync("/products/last-cake");
            var list = await fresh.GetAsync("/products");

            Assert.Contains("<p class=\"shop-muted\">Sold out</p>", page.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("name=\"variantId\"", page.Body, StringComparison.Ordinal);
            Assert.Contains("<span class=\"shop-muted\">Sold out</span>", list.Body, StringComparison.Ordinal);
            var fields = Store.Requests.Where(r => r.StartsWith("/store/products", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(fields);
            Assert.All(fields, r => Assert.Contains("variants.inventory_quantity", Uri.UnescapeDataString(r), StringComparison.Ordinal));
        }
        finally
        {
            Store.Products.Single(p => p.Handle == "last-cake").EffectiveVariants[0].Stock = 2;
        }
    }

    [Theory]
    [InlineData("/complete")]
    [InlineData("/shipping-methods")]
    [InlineData("/payment-sessions")]
    public async Task InsufficientStockDuringCheckoutSendsTheVisitorToTheCartWithTheStockMessageAndKeepsTheCart(string step)
    {
        using var browser = await OpenAsync();
        await AddAsync(browser, "sourdough-loaf");
        Store.FailNext("POST", step, 400, code: "insufficient_inventory");

        var response = await CheckoutAsync(browser);

        Assert.Equal(HttpStatusCode.Found, response.Status);
        Assert.Equal("/cart?m=stock", response.Location);
        Assert.Contains("__Host-onebiz-shop-cart", browser.Cookies.Keys);
        var cart = await browser.GetAsync(response.Location!);
        Assert.Contains("Sorry, we do not have that many in stock.", cart.Body, StringComparison.Ordinal);
        Assert.Contains("Sourdough loaf", cart.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void AVisitorsOwnAbortIsNotRememberedAsTheStoreBeingDown()
    {
        using var aborted = new CancellationTokenSource();
        aborted.Cancel();

        Assert.True(ShopChrome.RemembersOutage(CancellationToken.None));
        Assert.False(ShopChrome.RemembersOutage(aborted.Token));
    }
}
