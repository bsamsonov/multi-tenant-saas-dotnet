using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using OneBiz.Website.Provisioning;
using OneBiz.Website.Storefront;
using OrchardCore.Autoroute.Models;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Metadata;
using OrchardCore.ContentManagement.Metadata.Settings;
using OrchardCore.Environment.Shell;
using OrchardCore.Flows.Models;
using OrchardCore.Title.Models;
using Testcontainers.PostgreSql;

namespace OneBiz.Website.Tests;

/// <summary>An in-process Medusa Store API stub on a random loopback port, bound to one publishable key.</summary>
internal sealed partial class StubMedusaStore : IAsyncDisposable
{
    private readonly string _publishableKey;
    private readonly ConcurrentQueue<string> _requests = new();
    private WebApplication? _app;

    public StubMedusaStore(string publishableKey, params StubProduct[] products)
    {
        _publishableKey = publishableKey;
        Products = products;
    }

    public StubProduct[] Products { get; }

    public bool Fail { get; set; }

    public string Url { get; private set; } = string.Empty;

    public IReadOnlyCollection<string> Requests => _requests.ToArray();

    public int ProductRequests => _requests.Count(r => r.StartsWith("/store/products", StringComparison.Ordinal));

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            _requests.Enqueue(context.Request.Path + context.Request.QueryString.Value);
            if (await RecordAndSimulateFailureAsync(context))
            {
                return;
            }

            if (Fail)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return;
            }

            if (context.Request.Headers["x-publishable-api-key"] != _publishableKey)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { message = "Publishable API key required" });
                return;
            }

            await next(context);
        });

        app.MapGet("/store/regions", () => Results.Json(new
        {
            regions = new[]
            {
                new
                {
                    id = RegionId,
                    name = "Europe",
                    currency_code = "eur",
                    countries = new[]
                    {
                        new { iso_2 = "al", display_name = "Albania" },
                        new { iso_2 = "de", display_name = "Germany" },
                    },
                },
            },
        }));

        app.MapGet("/store/products", (HttpContext context) =>
        {
            var handle = context.Request.Query["handle"].ToString();
            var regionId = context.Request.Query["region_id"].ToString();
            if (regionId.Length == 0 && context.Request.Query["fields"].ToString().Contains("calculated_price", StringComparison.Ordinal))
            {
                // Like Medusa: calculated prices need a pricing context.
                return Results.Json(new { message = "Pricing context is required" }, statusCode: StatusCodes.Status400BadRequest);
            }

            var requested = context.Request.Query["fields"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var limit = int.TryParse(context.Request.Query["limit"], out var parsedLimit) ? parsedLimit : 50;
            var products = Products
                .Where(p => handle.Length == 0 || p.Handle == handle)
                .Take(limit)
                .Select(p => new
                {
                    id = p.Handle + "_id",
                    title = p.Title,
                    handle = p.Handle,
                    description = p.Description,
                    thumbnail = p.Thumbnail,
                    categories = p.Categories.Select(c => new { id = "pcat_" + c, name = CategoryName(c), handle = c }),
                    images = p.Thumbnail is null ? [] : new[] { new { url = p.Thumbnail } },
                    variants = p.EffectiveVariants.Select((v, index) =>
                    {
                        // Like Medusa, the inventory fields are only present when they are asked for.
                        var variant = new Dictionary<string, object?>
                        {
                            ["id"] = VariantId(p, index),
                            ["title"] = v.Title,
                            ["calculated_price"] = regionId == RegionId
                                ? new { calculated_amount = v.Price, currency_code = "eur" }
                                : null,
                        };
                        if (requested.Contains("variants.inventory_quantity"))
                        {
                            variant["inventory_quantity"] = v.Stock;
                        }

                        if (requested.Contains("variants.manage_inventory"))
                        {
                            variant["manage_inventory"] = true;
                        }

                        if (requested.Contains("variants.allow_backorder"))
                        {
                            variant["allow_backorder"] = false;
                        }

                        return variant;
                    }),
                });
            return Results.Json(new { products, count = products.Count() });
        });

        MapCartApi(app);

        await app.StartAsync();
        _app = app;
        Url = app.Urls.First();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }
}

internal sealed record StubProduct(string Handle, string Title, decimal Price, string? Description = null, string? Thumbnail = null)
{
    /// <summary>Category handles of the product.</summary>
    public string[] Categories { get; init; } = [];

    /// <summary>The variants; one default variant with the product price when not set.</summary>
    public StubVariant[]? Variants { get; init; }

    public StubVariant[] EffectiveVariants => Variants ?? [new StubVariant("Default", Price)];
}

internal sealed record StubVariant(string Title, decimal Price, int Stock = 100)
{
    public int Stock { get; set; } = Stock;
}

public sealed class StorefrontFixture : IAsyncLifetime
{
    private const string PostgresImage = "postgres:18.6";
    public const string Issuer = "https://keycloak.test/realms/onebiz";
    public const string Audience = "onebiz-website";
    public const string ClientId = "onebiz-site-provisioner";
    public const string SitesOrigin = "https://localhost:7010";
    public const string KeyA = "pk_store_a";
    public const string KeyB = "pk_store_b";
    public const string KeyBroken = "pk_store_broken";
    public const string KeyHtml = "pk_store_html";
    public const string KeyShop = "pk_store_shop";

    /// <summary>The service-discovery name of store B, resolved from configuration (services:medusa-b:http:0).</summary>
    public const string StoreBDiscoveryUrl = "http://medusa-b";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("website-storefront-test-signing-key-hs256"));

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(PostgresImage)
        .WithDatabase("website")
        .Build();

    private readonly string _appDataPath = Path.Combine(
        Path.GetTempPath(), $"onebiz-website-storefront-tests-{Guid.NewGuid():N}");

    private readonly CapturingLoggerProvider _logs = new();
    private WebApplicationFactory<Program>? _root;
    private WebApplicationFactory<Program>? _factory;

    internal StubMedusaStore StoreA { get; } = new(
        KeyA,
        new StubProduct("sourdough-loaf", "Sourdough loaf A", 6m, "Crusty bread from store A.", "https://cdn.test/a/sourdough.png"),
        new StubProduct("butter-croissant", "Butter croissant A", 2.5m));

    internal StubMedusaStore StoreB { get; } = new(
        KeyB,
        new StubProduct("rye-bread", "Rye bread B", 4.2m, "Dark rye from store B."));

    internal StubMedusaStore StoreBroken { get; } = new(KeyBroken, new StubProduct("never-served", "Never served", 1m)) { Fail = true };

    internal StubMedusaStore StoreHtml { get; } = new(
        KeyHtml,
        new StubProduct(
            "html-product",
            "<script>alert('title')</script> Tom & \"Jerry\"",
            9m,
            "<img src=x onerror=alert('desc')>",
            "https://cdn.test/h.png?a=1&b=\"2\""),
        new StubProduct("café-noir", "Cafe Noir", 3m));

    /// <summary>A store with categories, one product with two variants and one with little stock, for the catalog, cart and checkout tests.</summary>
    internal StubMedusaStore StoreShop { get; } = new(
        KeyShop,
        new StubProduct("sourdough-loaf", "Sourdough loaf", 6m, "Slow bread.", "https://cdn.test/shop/sourdough.jpg") { Categories = ["bread"] },
        new StubProduct("country-rye", "Country rye", 5.5m, "Dark rye.", "https://cdn.test/shop/rye.jpg") { Categories = ["bread"] },
        new StubProduct("butter-croissant", "Butter croissant", 2.5m, "Flaky.", "https://cdn.test/shop/croissant.jpg") { Categories = ["pastry"] },
        new StubProduct("html-bun", "<script>alert('bun')</script> Tom & \"Jerry\" bun", 3m, "<img src=x onerror=alert('d')>") { Categories = ["pastry"] },
        new StubProduct("apple-tart", "Apple tart", 12m, "Tart.", "https://cdn.test/shop/tart.jpg")
        {
            Categories = ["cakes-cookies"],
            Variants = [new StubVariant("Large", 18m), new StubVariant("Small", 12m)],
        },
        new StubProduct("last-cake", "Last cake", 20m, "Only two left.") { Categories = ["cakes-cookies"], Variants = [new StubVariant("Whole", 20m, Stock: 2)] });

    internal FaultyDemoShopRunner DemoRunner { get; } = new();

    internal CapturingLoggerProvider Logs => _logs;

    public WebApplicationFactory<Program> Factory =>
        _factory ?? throw new InvalidOperationException("Fixture not initialized.");

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(StoreA.StartAsync(), StoreB.StartAsync(), StoreBroken.StartAsync(), StoreHtml.StartAsync(), StoreShop.StartAsync(), _postgres.StartAsync());

        var root = new WebApplicationFactory<Program>();
        var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
            builder.UseSetting("ConnectionStrings:websitedb", _postgres.GetConnectionString());
            builder.UseSetting("OrchardCore:OrchardCore_AutoSetup:Tenants:0:AdminPassword", "OneBizHostAdminPass!1234567890ab");
            builder.UseSetting("OneBiz:Provisioning:Authority", Issuer);
            // Aspire supplies this entry for the stores the website references; here it points the name at the stub.
            builder.UseSetting("services:medusa-b:http:0", StoreB.Url);
            // Slug to demo shop name.
            builder.UseSetting("OneBiz:DemoShop:Sites:demo-shop", DemoShopNames.GoldenCrust);
            builder.UseSetting("OneBiz:DemoShop:Sites:demo-retry", DemoShopNames.GoldenCrust);
            builder.UseSetting("OneBiz:DemoShop:Sites:demo-fail", DemoShopNames.GoldenCrust);
            builder.UseSetting("OneBiz:DemoShop:Sites:demo-gold", DemoShopNames.GoldenCrust);
            builder.UseSetting("OneBiz:DemoShop:Sites:demo-plum", DemoShopNames.PlumPraline);
            builder.UseSetting("OneBiz:DemoShop:Sites:demo-plum-edit", DemoShopNames.PlumPraline);
            builder.UseSetting("OneBiz:DemoShop:Sites:demo-unknown", "no-such-shop");
            builder.ConfigureLogging(logging => logging.AddProvider(_logs));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IDemoShopRunner>(provider => DemoRunner.Wrap(new DemoShopRunner(provider.GetRequiredService<IShellHost>())));
                services.PostConfigure<ShellOptions>(options => options.ShellsApplicationDataPath = _appDataPath);
                services.Configure<JwtBearerOptions>("OneBizProvisioning", options =>
                {
                    var config = new OpenIdConnectConfiguration { Issuer = Issuer };
                    config.SigningKeys.Add(SigningKey);
                    options.Configuration = config;
                });
            });
        });

        _root = root;
        _factory = factory;

        using var warmup = CreateSitesClient();
        var shellHost = _factory.Services.GetRequiredService<IShellHost>();
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var defaultSettings)
                && defaultSettings.IsRunning())
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        Assert.True(
            shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var ready) && ready.IsRunning(),
            "Default tenant did not reach Running state within 60 seconds.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_root is not null)
        {
            await _root.DisposeAsync();
        }

        await StoreA.DisposeAsync();
        await StoreB.DisposeAsync();
        await StoreBroken.DisposeAsync();
        await StoreHtml.DisposeAsync();
        await StoreShop.DisposeAsync();
        await _postgres.DisposeAsync();

        if (Directory.Exists(_appDataPath))
        {
            Directory.Delete(_appDataPath, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>A client on one site's own origin, the way the gateway forwards a site request (its host, path unchanged).</summary>
    public HttpClient CreateSiteClient(string slug) =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri($"https://{slug}.dev.localhost:7010"),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

    public HttpClient CreateSitesClient() =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(SitesOrigin),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

    public async Task ProvisionSiteAsync(string slug, string name, string? storeUrl, string? key, CancellationToken ct)
    {
        using var client = CreateSitesClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
        object? commerce = storeUrl is null ? null : new { store_url = storeUrl, publishable_key = key };
        using var response = await client.PutAsJsonAsync(
            $"/host/api/onebiz/sites/{slug}",
            new { name, enabled = true, commerce },
            ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"Expected 200 OK provisioning '{slug}', got {(int)response.StatusCode}: {body}");
    }

    private static string CreateToken() =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["azp"] = ClientId,
                ["sub"] = "service-account-onebiz-site-provisioner",
            },
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
}

/// <summary>
/// One host and one PostgreSQL container for every storefront test class (catalog, shop, landing); the classes run one after the other.
/// </summary>
[CollectionDefinition(StorefrontTestGroup.Name)]
public sealed class StorefrontTestGroup : ICollectionFixture<StorefrontFixture>
{
    public const string Name = "Storefront";
}

[Collection(StorefrontTestGroup.Name)]
public sealed class StorefrontHostTests(StorefrontFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(HttpStatusCode Status, string Body)> GetAsync(string slug, string path)
    {
        using var client = fixture.CreateSiteClient(slug);
        using var response = await client.GetAsync(path, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task EachSiteHomePageShowsOnlyTheProductsOfItsOwnStore()
    {
        await fixture.ProvisionSiteAsync("store-a", "Store A", fixture.StoreA.Url, StorefrontFixture.KeyA, Ct);
        await fixture.ProvisionSiteAsync("store-b", "Store B", StorefrontFixture.StoreBDiscoveryUrl, StorefrontFixture.KeyB, Ct);

        var (statusA, homeA) = await GetAsync("store-a", "/");
        var (statusB, homeB) = await GetAsync("store-b", "/");

        Assert.Equal(HttpStatusCode.OK, statusA);
        Assert.Equal(HttpStatusCode.OK, statusB);

        // The recipe puts the widget with the "Our products" heading on the home page.
        Assert.Contains("Our products", homeA, StringComparison.Ordinal);
        Assert.Contains("Sourdough loaf A", homeA, StringComparison.Ordinal);
        Assert.Contains("Butter croissant A", homeA, StringComparison.Ordinal);
        Assert.Contains("6.00 EUR", homeA, StringComparison.Ordinal);
        Assert.Contains("2.50 EUR", homeA, StringComparison.Ordinal);
        Assert.Contains("https://cdn.test/a/sourdough.png", homeA, StringComparison.Ordinal);
        // Links are root-relative, so they stay on the site's own origin; no tenant prefix is part of the path any more.
        Assert.Contains("href=\"/products/sourdough-loaf\"", homeA, StringComparison.Ordinal);
        Assert.DoesNotContain("/store-a/", homeA, StringComparison.Ordinal);
        Assert.DoesNotContain("Rye bread B", homeA, StringComparison.Ordinal);

        Assert.Contains("Our products", homeB, StringComparison.Ordinal);
        Assert.Contains("Rye bread B", homeB, StringComparison.Ordinal);
        Assert.Contains("4.20 EUR", homeB, StringComparison.Ordinal);
        Assert.Contains("href=\"/products/rye-bread\"", homeB, StringComparison.Ordinal);
        Assert.DoesNotContain("Sourdough loaf A", homeB, StringComparison.Ordinal);
        Assert.DoesNotContain("Butter croissant A", homeB, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServiceDiscoveryNameResolvesFromConfigurationInsideTheTenantContainer()
    {
        await fixture.ProvisionSiteAsync("store-disco", "Store Disco", null, null, Ct);

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync("store_disco");
        await scope.UsingAsync(async tenant =>
        {
            var client = tenant.ServiceProvider.GetRequiredService<MedusaStoreClient>();
            var result = await client.ListProductsAsync(
                new StoreConnection(StorefrontFixture.StoreBDiscoveryUrl, StorefrontFixture.KeyB), 12, Ct);

            Assert.Equal(StoreResultStatus.Success, result.Status);
            Assert.Equal("Rye bread B", Assert.Single(result.Value!).Title);
        });
    }

    [Fact]
    public async Task ProductPageShowsTitlePriceDescriptionThumbnailAndBackLinkInTheSiteTheme()
    {
        await fixture.ProvisionSiteAsync("store-page", "Store Page", fixture.StoreA.Url, StorefrontFixture.KeyA, Ct);

        var (status, html) = await GetAsync("store-page", "/products/sourdough-loaf");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Sourdough loaf A", html, StringComparison.Ordinal);
        Assert.Contains("6.00 EUR", html, StringComparison.Ordinal);
        Assert.Contains("Crusty bread from store A.", html, StringComparison.Ordinal);
        Assert.Contains("https://cdn.test/a/sourdough.png", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/\"", html, StringComparison.Ordinal);
        // The theme layout wraps the module view.
        Assert.Contains("<html", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<title>", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnknownHandleIsNotFoundAndNotConfiguredSiteHasNoProductPages()
    {
        await fixture.ProvisionSiteAsync("store-missing", "Store Missing", fixture.StoreA.Url, StorefrontFixture.KeyA, Ct);

        var (unknown, _) = await GetAsync("store-missing", "/products/no-such-product");
        Assert.Equal(HttpStatusCode.NotFound, unknown);

        await fixture.ProvisionSiteAsync("store-none", "Store None", null, null, Ct);
        var (notConfigured, _) = await GetAsync("store-none", "/products/sourdough-loaf");
        Assert.Equal(HttpStatusCode.NotFound, notConfigured);
    }

    [Theory]
    [InlineData("Upper-Case")]
    [InlineData("under_score")]
    [InlineData("-leading")]
    [InlineData("trailing-")]
    [InlineData("double--dash")]
    [InlineData("a%0A")]
    [InlineData("a%20b")]
    [InlineData("%3Cscript%3E")]
    public async Task InvalidHandleIsNotFoundWithoutCallingTheStore(string handle)
    {
        await fixture.ProvisionSiteAsync("store-invalid", "Store Invalid", fixture.StoreA.Url, StorefrontFixture.KeyA, Ct);
        var before = fixture.StoreA.Requests.Count;

        var (status, _) = await GetAsync("store-invalid", $"/products/{handle}");

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal(before, fixture.StoreA.Requests.Count);
    }

    [Fact]
    public async Task OverlongHandleIsNotFoundWithoutCallingTheStore()
    {
        await fixture.ProvisionSiteAsync("store-long", "Store Long", fixture.StoreA.Url, StorefrontFixture.KeyA, Ct);
        var before = fixture.StoreA.Requests.Count;

        var (status, _) = await GetAsync("store-long", $"/products/{new string('a', 101)}");

        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal(before, fixture.StoreA.Requests.Count);
    }

    [Fact]
    public async Task BrokenStoreKeepsTheHomePageUpAndMakesTheProductPageUnavailable()
    {
        await fixture.ProvisionSiteAsync("store-broken", "Store Broken", fixture.StoreBroken.Url, StorefrontFixture.KeyBroken, Ct);

        var (homeStatus, home) = await GetAsync("store-broken", "/");
        var (productStatus, product) = await GetAsync("store-broken", "/products/never-served");

        Assert.Equal(HttpStatusCode.OK, homeStatus);
        Assert.Contains("Products are temporarily unavailable.", home, StringComparison.Ordinal);
        Assert.Contains("Welcome", home, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, productStatus);
        Assert.Contains("Products are temporarily unavailable.", product, StringComparison.Ordinal);
        Assert.DoesNotContain(
            fixture.Logs.Entries,
            entry => entry.Message.Contains(StorefrontFixture.KeyBroken, StringComparison.Ordinal));
    }

    [Fact]
    public async Task GridShowsAHandleTheProductRouteWouldRejectAsPlainTextWithoutALink()
    {
        await fixture.ProvisionSiteAsync("store-html", "Store Html", fixture.StoreHtml.Url, StorefrontFixture.KeyHtml, Ct);

        var (_, home) = await GetAsync("store-html", "/");
        var (status, _) = await GetAsync("store-html", "/products/caf%C3%A9-noir");

        Assert.Contains("""<span class="onebiz-product-title">Cafe Noir</span>""", home, StringComparison.Ordinal);
        Assert.DoesNotContain("caf%C3%A9", home, StringComparison.Ordinal);
        Assert.Contains("""<a class="onebiz-product-title" href="/products/html-product">""", home, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task SiteWithoutCommerceSettingsShowsTheNotConnectedText()
    {
        await fixture.ProvisionSiteAsync("store-unconnected", "Store Unconnected", null, null, Ct);

        var (status, home) = await GetAsync("store-unconnected", "/");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Our products", home, StringComparison.Ordinal);
        Assert.Contains("This store is not connected yet.", home, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoreDataIsHtmlEncodedOnTheGridAndOnTheProductPage()
    {
        await fixture.ProvisionSiteAsync("store-html", "Store Html", fixture.StoreHtml.Url, StorefrontFixture.KeyHtml, Ct);

        var (_, home) = await GetAsync("store-html", "/");
        var (status, page) = await GetAsync("store-html", "/products/html-product");

        Assert.Equal(HttpStatusCode.OK, status);
        foreach (var html in new[] { home, page })
        {
            Assert.DoesNotContain("<script>alert('title')", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<img src=x", html, StringComparison.Ordinal);
            Assert.DoesNotContain("onerror=alert('desc')>", html.Replace("&#x27;", "'", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Contains("&lt;script&gt;alert(", html, StringComparison.Ordinal);
            Assert.Contains("Tom &amp; &quot;Jerry&quot;", html, StringComparison.Ordinal);
            Assert.DoesNotContain("src=\"https://cdn.test/h.png?a=1&b=\"2\"\"", html, StringComparison.Ordinal);
        }

        Assert.Contains("&lt;img src=x onerror=", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PageBuiltThroughTheContentManagerRendersTheGridWidgetWithItsOwnLimit()
    {
        await fixture.ProvisionSiteAsync("store-widget", "Store Widget", fixture.StoreA.Url, StorefrontFixture.KeyA, Ct);

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync("store_widget");
        await scope.UsingAsync(async tenant =>
        {
            var definitions = tenant.ServiceProvider.GetRequiredService<IContentDefinitionManager>();
            var type = await definitions.GetTypeDefinitionAsync("ProductGrid");
            Assert.NotNull(type);
            Assert.Equal("Widget", type.GetSettings<ContentTypeSettings>().Stereotype);
            Assert.Contains(type.Parts, p => p.PartDefinition.Name == nameof(ProductGridPart));

            var contentManager = tenant.ServiceProvider.GetRequiredService<IContentManager>();
            var widget = await contentManager.NewAsync("ProductGrid");
            widget.Alter<ProductGridPart>(part =>
            {
                part.Heading = "Fresh today";
                part.Limit = 1;
            });

            var page = await contentManager.NewAsync("Page");
            page.DisplayText = "Shop";
            page.Alter<TitlePart>(part => part.Title = "Shop");
            page.Alter<AutoroutePart>(part => part.Path = "shop");
            page.Alter<FlowPart>(part => part.Widgets.Add(widget));
            await contentManager.CreateAsync(page, VersionOptions.Published);
        });

        var (status, html) = await GetAsync("store-widget", "/shop");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Fresh today", html, StringComparison.Ordinal);
        Assert.Contains("Sourdough loaf A", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Butter croissant A", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PutOfAnExistingSiteEnablesTheStorefrontFeature()
    {
        await fixture.ProvisionSiteAsync("store-feature", "Store Feature", null, null, Ct);

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var scope = await shellHost.GetScopeAsync("store_feature");
        await scope.UsingAsync(async tenant =>
        {
            var features = tenant.ServiceProvider.GetRequiredService<IShellFeaturesManager>();
            Assert.Contains(await features.GetEnabledFeaturesAsync(), f => f.Id == "OneBiz.Website.Storefront");
            var storefront = (await features.GetAvailableFeaturesAsync()).Single(f => f.Id == "OneBiz.Website.Storefront");
            await features.DisableFeaturesAsync([storefront], force: true);
        });

        var afterDisable = await shellHost.GetScopeAsync("store_feature");
        await afterDisable.UsingAsync(async tenant =>
        {
            var features = tenant.ServiceProvider.GetRequiredService<IShellFeaturesManager>();
            Assert.DoesNotContain(await features.GetEnabledFeaturesAsync(), f => f.Id == "OneBiz.Website.Storefront");
        });

        await fixture.ProvisionSiteAsync("store-feature", "Store Feature", null, null, Ct);

        var afterPut = await shellHost.GetScopeAsync("store_feature");
        await afterPut.UsingAsync(async tenant =>
        {
            var features = tenant.ServiceProvider.GetRequiredService<IShellFeaturesManager>();
            Assert.Contains(await features.GetEnabledFeaturesAsync(), f => f.Id == "OneBiz.Website.Storefront");
        });
    }
}

/// <summary>The demo shop runner of the host with a switch: the next N attempts for a shell fail before anything is written.</summary>
internal sealed class FaultyDemoShopRunner : IDemoShopRunner
{
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private IDemoShopRunner? _inner;

    public FaultyDemoShopRunner Wrap(IDemoShopRunner inner)
    {
        _inner = inner;
        return this;
    }

    public void FailNext(string shellName, int times = 1) => _failures[shellName] = times;

    public int Attempts(string shellName) => _attempts.GetValueOrDefault(shellName);

    public async Task ApplyAsync(string shellName, string demoShop)
    {
        _attempts.AddOrUpdate(shellName, 1, (_, n) => n + 1);
        if (_failures.TryGetValue(shellName, out var remaining) && remaining > 0)
        {
            _failures[shellName] = remaining - 1;
            throw new InvalidOperationException("Simulated demo shop failure.");
        }

        await _inner!.ApplyAsync(shellName, demoShop);
    }
}
