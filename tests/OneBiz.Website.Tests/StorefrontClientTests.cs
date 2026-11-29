using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OneBiz.Website.Provisioning;
using OneBiz.Website.Storefront;
using OrchardCore.Entities;
using OrchardCore.Environment.Shell;
using OrchardCore.Settings;

namespace OneBiz.Website.Tests;

internal sealed class StubMedusaHandler : HttpMessageHandler
{
    private readonly List<HttpRequestMessage> _requests = [];

    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Json("{}");

    public IReadOnlyList<HttpRequestMessage> Requests => _requests;

    public int ProductRequests => _requests.Count(r => r.RequestUri!.AbsolutePath == "/store/products");

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Keep the request data: the client disposes the message after the call.
        var copy = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var header in request.Headers)
        {
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        lock (_requests)
        {
            _requests.Add(copy);
        }

        return Task.FromResult(Respond(request));
    }

    /// <summary>A store with one region and the given products JSON array.</summary>
    public static Func<HttpRequestMessage, HttpResponseMessage> Store(string productsJson, string regionsJson = """{"regions":[{"id":"reg_1","currency_code":"eur"},{"id":"reg_2"}]}""") =>
        request => request.RequestUri!.AbsolutePath switch
        {
            "/store/regions" => Json(regionsJson),
            "/store/products" => Json($$"""{"products":{{productsJson}},"count":1}"""),
            _ => Json("{}", HttpStatusCode.NotFound),
        };
}

public sealed class MedusaStoreClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly StoreConnection Connection = new("http://medusa-bakery-a", "pk_test_secret_key");

    private static (MedusaStoreClient Client, StubMedusaHandler Handler, CapturingLoggerProvider Logs) Create()
    {
        var handler = new StubMedusaHandler();
        var logs = new CapturingLoggerProvider();
        var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        return (new MedusaStoreClient(new HttpClient(handler), factory.CreateLogger<MedusaStoreClient>()), handler, logs);
    }

    [Fact]
    public async Task ListSendsPublishableKeyRegionLimitAndPriceFieldsAndUsesTheFirstRegion()
    {
        var (client, handler, _) = Create();
        handler.Respond = StubMedusaHandler.Store("[]");

        var result = await client.ListProductsAsync(Connection, 7, Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
        Assert.Empty(result.Value!);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("pk_test_secret_key", Assert.Single(r.Headers.GetValues("x-publishable-api-key")));
            Assert.Equal("medusa-bakery-a", r.RequestUri!.Host);
        });

        Assert.Equal("/store/regions", handler.Requests[0].RequestUri!.AbsolutePath);
        var query = QueryHelpers.ParseQuery(handler.Requests[1].RequestUri!.Query);
        Assert.Equal("/store/products", handler.Requests[1].RequestUri!.AbsolutePath);
        Assert.Equal("reg_1", query["region_id"]);
        Assert.Equal("7", query["limit"]);
        Assert.Contains("variants.calculated_price", query["fields"].ToString());
        Assert.False(query.ContainsKey("handle"));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(51, 50)]
    [InlineData(500, 50)]
    [InlineData(50, 50)]
    public async Task ListClampsTheLimitToTheStoreRange(int requested, int sent)
    {
        var (client, handler, _) = Create();
        handler.Respond = StubMedusaHandler.Store("[]");

        await client.ListProductsAsync(Connection, requested, Ct);

        var query = QueryHelpers.ParseQuery(handler.Requests[1].RequestUri!.Query);
        Assert.Equal(sent.ToString(System.Globalization.CultureInfo.InvariantCulture), query["limit"]);
    }

    [Fact]
    public async Task GetProductFiltersByHandleAndReturnsTheExactMatchOnly()
    {
        var (client, handler, _) = Create();
        handler.Respond = StubMedusaHandler.Store("""
            [{"id":"p1","handle":"sourdough-loaf-xl","title":"Big loaf"},
             {"id":"p2","handle":"sourdough-loaf","title":"Sourdough loaf"}]
            """);

        var result = await client.GetProductAsync(Connection, "sourdough-loaf", Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
        Assert.Equal("p2", result.Value!.Id);
        var query = QueryHelpers.ParseQuery(handler.Requests[1].RequestUri!.Query);
        Assert.Equal("sourdough-loaf", query["handle"]);
    }

    [Fact]
    public async Task GetProductWithoutAMatchIsASuccessWithNoProduct()
    {
        var (client, handler, _) = Create();
        handler.Respond = StubMedusaHandler.Store("""[{"id":"p1","handle":"other","title":"Other"}]""");

        var result = await client.GetProductAsync(Connection, "sourdough-loaf", Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task ProductsAreMappedWithTheLowestVariantPriceAndOptionalFields()
    {
        var (client, handler, _) = Create();
        handler.Respond = StubMedusaHandler.Store("""
            [
              {"id":"p1","handle":"sourdough-loaf","title":"Sourdough loaf","description":"Crusty.","thumbnail":"https://cdn.test/a.png",
               "variants":[
                 {"calculated_price":{"calculated_amount":8,"currency_code":"eur"}},
                 {"calculated_price":{"calculated_amount":6,"currency_code":"eur"}},
                 {"calculated_price":null},
                 {"id":"v-no-price"}]},
              {"id":"p2","handle":"plain","title":"Plain","description":"","thumbnail":null,"variants":[]},
              {"id":"p3","handle":"half-cent","title":"Half","variants":[{"calculated_price":{"calculated_amount":2.5,"currency_code":"eur"}}]},
              {"handle":"no-id","title":"Broken"}
            ]
            """);

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        var products = result.Value!;
        Assert.Equal(3, products.Count);
        Assert.Equal(
            new StoreProduct("p1", "sourdough-loaf", "Sourdough loaf", "Crusty.", "https://cdn.test/a.png", new Price(6m, "eur")),
            products[0]);
        Assert.Equal("6.00 EUR", products[0].Price!.Format());
        Assert.Equal(new StoreProduct("p2", "plain", "Plain", null, null, null), products[1]);
        Assert.Equal("2.50 EUR", products[2].Price!.Format());
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("/static/a.png")]
    [InlineData("//cdn.test/a.png")]
    [InlineData("ftp://cdn.test/a.png")]
    [InlineData("")]
    public async Task ThumbnailIsDroppedUnlessItIsAnAbsoluteHttpUrl(string thumbnail)
    {
        var (client, handler, _) = Create();
        handler.Respond = StubMedusaHandler.Store(
            $$"""[{"id":"p1","handle":"a","title":"A","thumbnail":{{System.Text.Json.JsonSerializer.Serialize(thumbnail)}}}]""");

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Null(Assert.Single(result.Value!).ThumbnailUrl);
    }

    [Fact]
    public async Task HttpThumbnailIsKept()
    {
        var (client, handler, _) = Create();
        handler.Respond = StubMedusaHandler.Store("""[{"id":"p1","handle":"a","title":"A","thumbnail":"http://cdn.test/a.png"}]""");

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal("http://cdn.test/a.png", Assert.Single(result.Value!).ThumbnailUrl);
    }

    [Fact]
    public async Task StoreWithoutRegionsStillListsProductsWithoutPrices()
    {
        var (client, handler, _) = Create();
        handler.Respond = StubMedusaHandler.Store("""[{"id":"p1","handle":"a","title":"A"}]""", """{"regions":[]}""");

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
        Assert.Null(Assert.Single(result.Value!).Price);
        var query = QueryHelpers.ParseQuery(handler.Requests[1].RequestUri!.Query);
        Assert.False(query.ContainsKey("region_id"));
        Assert.DoesNotContain("calculated_price", query["fields"].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoreThatRejectsPricesWithoutARegionStillListsProductsWhenThereIsNoRegion()
    {
        var (client, handler, _) = Create();
        var store = StubMedusaHandler.Store("""[{"id":"p1","handle":"a","title":"A"}]""", """{"regions":[]}""");
        handler.Respond = request =>
            request.RequestUri!.AbsolutePath == "/store/products"
            && request.RequestUri.Query.Contains("calculated_price", StringComparison.Ordinal)
            && !request.RequestUri.Query.Contains("region_id=", StringComparison.Ordinal)
                ? StubMedusaHandler.Json("{}", HttpStatusCode.BadRequest)
                : store(request);

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
        Assert.Equal("A", Assert.Single(result.Value!).Title);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    [InlineData("true")]
    public async Task NonObjectRootOfEitherResponseIsUnavailableNotAnException(string root)
    {
        foreach (var brokenPath in new[] { "/store/regions", "/store/products" })
        {
            var (client, handler, _) = Create();
            var store = StubMedusaHandler.Store("[]");
            handler.Respond = request => request.RequestUri!.AbsolutePath == brokenPath ? StubMedusaHandler.Json(root) : store(request);

            var list = await client.ListProductsAsync(Connection, 12, Ct);
            var product = await client.GetProductAsync(Connection, "a", Ct);

            Assert.Equal(StoreResultStatus.Unavailable, list.Status);
            Assert.Equal(StoreResultStatus.Unavailable, product.Status);
        }
    }

    [Fact]
    public async Task ProductItemsAndVariantsOfUnexpectedShapeAreSkippedNotFatal()
    {
        var (client, handler, _) = Create();
        handler.Respond = StubMedusaHandler.Store("""
            [1, "x", null, [], {"id":"p0","handle":"z","title":"Z","variants":{"calculated_price":{}}},
             {"id":"p1","handle":"a","title":"A","variants":[7,[],{"calculated_price":[]},{"calculated_price":{"calculated_amount":"x","currency_code":"eur"}},
             {"calculated_price":{"calculated_amount":2.5,"currency_code":"eur"}}]}]
            """);

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
        Assert.Equal(["z", "a"], result.Value!.Select(p => p.Handle));
        Assert.Null(result.Value![0].Price);
        Assert.Equal(2.5m, result.Value![1].Price!.Amount);
    }

    [Theory]
    [InlineData("", "pk")]
    [InlineData("http://medusa-a", "")]
    [InlineData("  ", "  ")]
    public async Task EmptyUrlOrKeyIsNotConfiguredAndNothingIsSent(string url, string key)
    {
        var (client, handler, _) = Create();

        var result = await client.ListProductsAsync(new StoreConnection(url, key), 12, Ct);
        var product = await client.GetProductAsync(new StoreConnection(url, key), "a", Ct);

        Assert.Equal(StoreResultStatus.NotConfigured, result.Status);
        Assert.Equal(StoreResultStatus.NotConfigured, product.Status);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://medusa-a")]
    [InlineData("/relative")]
    public async Task InvalidStoreUrlIsUnavailableAndNothingIsSent(string url)
    {
        var (client, handler, _) = Create();

        var result = await client.ListProductsAsync(new StoreConnection(url, "pk"), 12, Ct);

        Assert.Equal(StoreResultStatus.Unavailable, result.Status);
        Assert.Empty(handler.Requests);
    }

    public static TheoryData<string> FailureKinds =>
    [
        "network", "timeout", "status-500", "status-404", "status-401", "bad-json", "wrong-shape", "regions-failure", "regions-bad-json",
    ];

    [Theory]
    [MemberData(nameof(FailureKinds))]
    public async Task EveryFailureKindIsUnavailableAndTheKeyIsNeverLogged(string kind)
    {
        var (client, handler, logs) = Create();
        handler.Respond = request =>
        {
            var isRegions = request.RequestUri!.AbsolutePath == "/store/regions";
            return kind switch
            {
                "network" => throw new HttpRequestException("connection refused"),
                "timeout" => throw new TaskCanceledException("timeout", new TimeoutException()),
                "status-500" => StubMedusaHandler.Json("{}", HttpStatusCode.InternalServerError),
                "status-404" => StubMedusaHandler.Json("{}", HttpStatusCode.NotFound),
                "status-401" => StubMedusaHandler.Json("{}", HttpStatusCode.Unauthorized),
                "bad-json" => isRegions ? StubMedusaHandler.Json("""{"regions":[]}""") : StubMedusaHandler.Json("<html>"),
                "wrong-shape" => isRegions ? StubMedusaHandler.Json("""{"regions":[]}""") : StubMedusaHandler.Json("""{"products":{}}"""),
                "regions-failure" => isRegions ? StubMedusaHandler.Json("{}", HttpStatusCode.BadGateway) : StubMedusaHandler.Json("""{"products":[]}"""),
                "regions-bad-json" => isRegions ? StubMedusaHandler.Json("nope") : StubMedusaHandler.Json("""{"products":[]}"""),
                _ => throw new InvalidOperationException(kind),
            };
        };

        var list = await client.ListProductsAsync(Connection, 12, Ct);
        var product = await client.GetProductAsync(Connection, "a", Ct);

        Assert.Equal(StoreResultStatus.Unavailable, list.Status);
        Assert.Equal(StoreResultStatus.Unavailable, product.Status);
        var warnings = logs.Entries.Where(e => e.Level == LogLevel.Warning).ToArray();
        Assert.NotEmpty(warnings);
        Assert.All(logs.Entries, e => Assert.DoesNotContain("pk_test_secret_key", e.Message, StringComparison.Ordinal));
    }

    private static (MedusaStoreClient Client, StubMedusaHandler Handler) CreateWithRetry(TimeSpan? attemptTimeout = null)
    {
        var handler = new StubMedusaHandler();
        var retry = new TransientRetryHandler([TimeSpan.Zero, TimeSpan.Zero], attemptTimeout ?? TimeSpan.FromSeconds(5)) { InnerHandler = handler };
        var factory = LoggerFactory.Create(_ => { });
        return (new MedusaStoreClient(new HttpClient(retry), factory.CreateLogger<MedusaStoreClient>()), handler);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task TransientStatusOnTheFirstAttemptIsRetriedAndProductsAreShown(HttpStatusCode status)
    {
        var (client, handler) = CreateWithRetry();
        var store = StubMedusaHandler.Store("""[{"id":"p1","handle":"a","title":"A"}]""");
        var failed = false;
        handler.Respond = request =>
        {
            if (request.RequestUri!.AbsolutePath == "/store/products" && !failed)
            {
                failed = true;
                return StubMedusaHandler.Json("{}", status);
            }

            return store(request);
        };

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
        Assert.Equal("A", Assert.Single(result.Value!).Title);
        Assert.Equal(2, handler.ProductRequests);
        Assert.All(handler.Requests, r => Assert.Equal("pk_test_secret_key", Assert.Single(r.Headers.GetValues("x-publishable-api-key"))));
    }

    [Fact]
    public async Task NetworkErrorIsRetried()
    {
        var (client, handler) = CreateWithRetry();
        var store = StubMedusaHandler.Store("""[{"id":"p1","handle":"a","title":"A"}]""");
        var calls = 0;
        handler.Respond = request => ++calls == 1 ? throw new HttpRequestException("reset") : store(request);

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
    }

    [Fact]
    public async Task AlwaysFailingStoreIsUnavailableAfterTheBoundedNumberOfAttempts()
    {
        var (client, handler) = CreateWithRetry();
        handler.Respond = _ => StubMedusaHandler.Json("{}", HttpStatusCode.ServiceUnavailable);

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Unavailable, result.Status);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task NonTransientStatusIsNotRetried(HttpStatusCode status)
    {
        var (client, handler) = CreateWithRetry();
        handler.Respond = _ => StubMedusaHandler.Json("{}", status);

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Unavailable, result.Status);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task HangingAttemptTimesOutPerAttemptAndIsRetried()
    {
        var handler = new HangingThenOkHandler();
        var retry = new TransientRetryHandler([TimeSpan.Zero, TimeSpan.Zero], TimeSpan.FromMilliseconds(100)) { InnerHandler = handler };
        using var http = new HttpClient(retry) { Timeout = TimeSpan.FromSeconds(10) };
        var client = new MedusaStoreClient(http, LoggerFactory.Create(_ => { }).CreateLogger<MedusaStoreClient>());

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
        Assert.True(handler.Calls >= 3);
    }

    [Fact]
    public async Task RetriesStayInsideTheOverallBudget()
    {
        var handler = new HangingThenOkHandler { HangForever = true };
        var retry = new TransientRetryHandler([TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50)], TimeSpan.FromSeconds(30)) { InnerHandler = handler };
        using var http = new HttpClient(retry) { Timeout = TimeSpan.FromMilliseconds(300) };
        var client = new MedusaStoreClient(http, LoggerFactory.Create(_ => { }).CreateLogger<MedusaStoreClient>());

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Unavailable, result.Status);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("hang")]
    [InlineData("break")]
    public async Task StalledOrBrokenBodyOnTheFirstAttemptIsRetried(string mode)
    {
        var calls = 0;
        var inner = new FuncHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/store/products" && Interlocked.Increment(ref calls) == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new FaultyContent(mode == "hang") };
            }

            return StubMedusaHandler.Store("""[{"id":"p1","handle":"a","title":"A"}]""")(request);
        });
        var retry = new TransientRetryHandler([TimeSpan.Zero, TimeSpan.Zero], TimeSpan.FromMilliseconds(200)) { InnerHandler = inner };
        using var http = new HttpClient(retry) { Timeout = TimeSpan.FromSeconds(10) };
        var client = new MedusaStoreClient(http, LoggerFactory.Create(_ => { }).CreateLogger<MedusaStoreClient>());

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Success, result.Status);
        Assert.Equal("A", Assert.Single(result.Value!).Title);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task StalledBodyStaysInsideTheOverallBudget()
    {
        var inner = new FuncHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new FaultyContent(true) });
        var retry = new TransientRetryHandler([TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50)], TimeSpan.FromSeconds(30)) { InnerHandler = inner };
        using var http = new HttpClient(retry) { Timeout = TimeSpan.FromMilliseconds(400) };
        var client = new MedusaStoreClient(http, LoggerFactory.Create(_ => { }).CreateLogger<MedusaStoreClient>());
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await client.ListProductsAsync(Connection, 12, Ct);

        Assert.Equal(StoreResultStatus.Unavailable, result.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    private sealed class FuncHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class FaultyContent(bool hang) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync("{\"prod"u8.ToArray(), cancellationToken);
            await stream.FlushAsync(cancellationToken);
            if (hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            throw new IOException("connection reset");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class HangingThenOkHandler : HttpMessageHandler
    {
        private int _calls;

        public bool HangForever { get; set; }

        public int Calls => _calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            if (HangForever || (request.RequestUri!.AbsolutePath == "/store/regions" && call < 3))
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return StubMedusaHandler.Store("[]")(request);
        }
    }

    [Fact]
    public async Task CancellationByTheCallerIsNotSwallowed()
    {
        var (client, handler, _) = Create();
        using var cts = new CancellationTokenSource();
        handler.Respond = _ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.ListProductsAsync(Connection, 12, cts.Token));
    }
}

internal sealed class FakeSiteService : ISiteService
{
    public SiteSettings Site { get; private set; } = new();

    // A fresh settings object per change, as Orchard loads one after the settings are saved.
    public void Configure(string url, string key)
    {
        Site = new SiteSettings();
        Site.Put(new OneBizCommerceSettings { StoreUrl = url, PublishableKey = key });
    }

    public Task<ISite> GetSiteSettingsAsync() => Task.FromResult<ISite>(Site);

    public Task<ISite> LoadSiteSettingsAsync() => Task.FromResult<ISite>(Site);

    public Task UpdateSiteSettingsAsync(ISite site) => Task.CompletedTask;
}

public sealed class StorefrontCatalogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string OneProduct = """[{"id":"p1","handle":"a","title":"A","variants":[{"calculated_price":{"calculated_amount":6,"currency_code":"eur"}}]}]""";

    private static StorefrontCatalog CreateCatalog(
        string shell,
        FakeSiteService site,
        StubMedusaHandler handler,
        IMemoryCache cache,
        TimeSpan? cacheDuration = null)
    {
        var client = new MedusaStoreClient(new HttpClient(handler), LoggerFactory.Create(_ => { }).CreateLogger<MedusaStoreClient>());
        var options = Options.Create(new StorefrontOptions { CacheDuration = cacheDuration ?? StorefrontOptions.DefaultCacheDuration });
        return new StorefrontCatalog(site, new ShellSettings { Name = shell }, cache, client, options);
    }

    [Fact]
    public async Task SiteWithoutCommerceSettingsIsNotConfigured()
    {
        var handler = new StubMedusaHandler();
        var catalog = CreateCatalog("a", new FakeSiteService(), handler, new MemoryCache(new MemoryCacheOptions()));

        Assert.Equal(StoreResultStatus.NotConfigured, (await catalog.GetProductsAsync(12, Ct)).Status);
        Assert.Equal(StoreResultStatus.NotConfigured, (await catalog.GetProductAsync("a", Ct)).Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EmptyUrlOrKeyInTheSettingsIsNotConfigured()
    {
        var site = new FakeSiteService();
        site.Configure("http://medusa-a", "");
        var handler = new StubMedusaHandler();
        var catalog = CreateCatalog("a", site, handler, new MemoryCache(new MemoryCacheOptions()));

        Assert.Equal(StoreResultStatus.NotConfigured, (await catalog.GetProductsAsync(12, Ct)).Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SecondCallIsServedFromTheCacheIncludingTheRegion()
    {
        var site = new FakeSiteService();
        site.Configure("http://medusa-a", "pk_a");
        var handler = new StubMedusaHandler { Respond = StubMedusaHandler.Store(OneProduct) };
        var catalog = CreateCatalog("a", site, handler, new MemoryCache(new MemoryCacheOptions()));

        var first = await catalog.GetProductsAsync(12, Ct);
        var second = await catalog.GetProductsAsync(12, Ct);

        Assert.Equal("A", Assert.Single(first.Value!).Title);
        Assert.Equal("A", Assert.Single(second.Value!).Title);
        Assert.Equal(2, handler.Requests.Count);

        // Another limit is another operation.
        await catalog.GetProductsAsync(5, Ct);
        Assert.Equal(4, handler.Requests.Count);

        // A product by handle is cached per handle, "not found" included.
        await catalog.GetProductAsync("a", Ct);
        await catalog.GetProductAsync("a", Ct);
        await catalog.GetProductAsync("zzz", Ct);
        await catalog.GetProductAsync("zzz", Ct);
        Assert.Equal(8, handler.Requests.Count);
    }

    [Fact]
    public async Task CachedEntriesExpireAfterTheConfiguredDuration()
    {
        var site = new FakeSiteService();
        site.Configure("http://medusa-a", "pk_a");
        var handler = new StubMedusaHandler { Respond = StubMedusaHandler.Store(OneProduct) };
        var catalog = CreateCatalog("a", site, handler, new MemoryCache(new MemoryCacheOptions()), TimeSpan.FromMilliseconds(150));

        await catalog.GetProductsAsync(12, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(400), Ct);
        await catalog.GetProductsAsync(12, Ct);

        Assert.Equal(2, handler.ProductRequests);
    }

    [Fact]
    public void CacheDurationDefaultsToSixtySecondsAndIgnoresNonPositiveValues()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), new StorefrontOptions().EffectiveCacheDuration);
        Assert.Equal(TimeSpan.FromSeconds(60), new StorefrontOptions { CacheDuration = TimeSpan.Zero }.EffectiveCacheDuration);
        Assert.Equal(TimeSpan.FromSeconds(60), new StorefrontOptions { CacheDuration = TimeSpan.FromSeconds(-1) }.EffectiveCacheDuration);
        Assert.Equal(TimeSpan.FromSeconds(5), new StorefrontOptions { CacheDuration = TimeSpan.FromSeconds(5) }.EffectiveCacheDuration);
        Assert.Equal(TimeSpan.FromSeconds(60), new StorefrontOptions { CacheDuration = TimeSpan.FromDays(2) }.EffectiveCacheDuration);
        Assert.Equal(TimeSpan.FromSeconds(60), new StorefrontOptions { CacheDuration = TimeSpan.MaxValue }.EffectiveCacheDuration);
        Assert.Equal(TimeSpan.FromDays(1), new StorefrontOptions { CacheDuration = TimeSpan.FromDays(1) }.EffectiveCacheDuration);
    }

    [Theory]
    [InlineData("00:00:05", 5)]
    [InlineData("00:00:01", 1)]
    [InlineData("00:05:00", 300)]
    [InlineData("00:00:00.5", 5)]
    [InlineData("00:05:01", 5)]
    [InlineData("-00:00:01", 5)]
    [InlineData("00:00:00", 5)]
    [InlineData("10675199.02:48:05", 5)]
    public void RequestTimeoutOutsideTheSupportedRangeFallsBackToTheDefault(string value, int expectedSeconds)
    {
        var options = new StorefrontOptions { RequestTimeout = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture) };

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), options.EffectiveRequestTimeout);
        using var client = new HttpClient { Timeout = options.EffectiveRequestTimeout };
    }

    [Fact]
    public async Task FailuresAreNotCached()
    {
        var site = new FakeSiteService();
        site.Configure("http://medusa-a", "pk_a");
        var handler = new StubMedusaHandler { Respond = _ => StubMedusaHandler.Json("{}", HttpStatusCode.InternalServerError) };
        var catalog = CreateCatalog("a", site, handler, new MemoryCache(new MemoryCacheOptions()));

        Assert.Equal(StoreResultStatus.Unavailable, (await catalog.GetProductsAsync(12, Ct)).Status);
        Assert.Equal(StoreResultStatus.Unavailable, (await catalog.GetProductsAsync(12, Ct)).Status);
        Assert.Equal(2, handler.Requests.Count);

        handler.Respond = StubMedusaHandler.Store(OneProduct);
        var recovered = await catalog.GetProductsAsync(12, Ct);
        Assert.Equal(StoreResultStatus.Success, recovered.Status);
    }

    [Fact]
    public async Task TwoShellsWithTheSameStoreAndKeyDoNotShareEntries()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var siteA = new FakeSiteService();
        siteA.Configure("http://medusa-shared", "pk_same");
        var siteB = new FakeSiteService();
        siteB.Configure("http://medusa-shared", "pk_same");
        var handler = new StubMedusaHandler { Respond = StubMedusaHandler.Store(OneProduct) };

        await CreateCatalog("shell_a", siteA, handler, cache).GetProductsAsync(12, Ct);
        await CreateCatalog("shell_b", siteB, handler, cache).GetProductsAsync(12, Ct);

        Assert.Equal(2, handler.ProductRequests);
    }

    [Fact]
    public async Task TwoKeysOnTheSameShellAndStoreDoNotShareEntries()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var siteA = new FakeSiteService();
        siteA.Configure("http://medusa-shared", "pk_one");
        var siteB = new FakeSiteService();
        siteB.Configure("http://medusa-shared", "pk_two");
        var handler = new StubMedusaHandler { Respond = StubMedusaHandler.Store(OneProduct) };

        await CreateCatalog("same", siteA, handler, cache).GetProductsAsync(12, Ct);
        await CreateCatalog("same", siteB, handler, cache).GetProductsAsync(12, Ct);

        Assert.Equal(2, handler.ProductRequests);
    }

    [Fact]
    public async Task ChangedSettingsServeTheNewStoresDataNotTheCachedOne()
    {
        var site = new FakeSiteService();
        site.Configure("http://medusa-old", "pk_old");
        var handler = new StubMedusaHandler
        {
            Respond = request => request.RequestUri!.Host == "medusa-old"
                ? StubMedusaHandler.Store("""[{"id":"o","handle":"old","title":"Old store product"}]""")(request)
                : StubMedusaHandler.Store("""[{"id":"n","handle":"new","title":"New store product"}]""")(request),
        };
        var catalog = CreateCatalog("a", site, handler, new MemoryCache(new MemoryCacheOptions()));

        Assert.Equal("Old store product", Assert.Single((await catalog.GetProductsAsync(12, Ct)).Value!).Title);

        site.Configure("http://medusa-new", "pk_new");
        Assert.Equal("New store product", Assert.Single((await catalog.GetProductsAsync(12, Ct)).Value!).Title);

        // Same URL, new key: also a new entry.
        site.Configure("http://medusa-new", "pk_rotated");
        await catalog.GetProductsAsync(12, Ct);
        Assert.Equal(3, handler.ProductRequests);
    }

    [Fact]
    public async Task CacheKeysNeverContainThePublishableKey()
    {
        var site = new FakeSiteService();
        site.Configure("http://medusa-a", "pk_very_secret");
        var cache = new MemoryCache(new MemoryCacheOptions());
        var handler = new StubMedusaHandler { Respond = StubMedusaHandler.Store(OneProduct) };
        var catalog = CreateCatalog("a", site, handler, cache);

        await catalog.GetProductsAsync(12, Ct);

        var key = catalog.CacheKey(new StoreConnection("http://medusa-a", "pk_very_secret"), "products:12");
        Assert.DoesNotContain("pk_very_secret", key, StringComparison.Ordinal);
        Assert.Contains("|a|http://medusa-a|", key, StringComparison.Ordinal);
        Assert.True(cache.TryGetValue(key, out _));
    }
}

public sealed class ProductHandleAndGridValidationTests
{
    [Theory]
    [InlineData("café-noir", false)]
    [InlineData("sourdough-loaf", true)]
    [InlineData("Sourdough", false)]
    public void GridAndRouteShareOneHandleValidator(string handle, bool valid)
    {
        Assert.Equal(valid, StorefrontHandles.IsValid(handle));
        Assert.Equal(valid, Storefront.Controllers.ProductController.IsValidHandle(handle));
    }

    [Theory]
    [InlineData("sourdough-loaf", true)]
    [InlineData("a", true)]
    [InlineData("a1-b2-c3", true)]
    [InlineData("", false)]
    [InlineData("Sourdough", false)]
    [InlineData("-a", false)]
    [InlineData("a-", false)]
    [InlineData("a--b", false)]
    [InlineData("a_b", false)]
    [InlineData("a b", false)]
    [InlineData("a/b", false)]
    [InlineData("..", false)]
    [InlineData("a\n", false)]
    [InlineData("<script>", false)]
    public void HandlePatternIsStrict(string handle, bool valid) =>
        Assert.Equal(valid, Storefront.Controllers.ProductController.IsValidHandle(handle));

    [Fact]
    public void HandleLongerThanOneHundredCharactersIsInvalid()
    {
        Assert.True(Storefront.Controllers.ProductController.IsValidHandle(new string('a', 100)));
        Assert.False(Storefront.Controllers.ProductController.IsValidHandle(new string('a', 101)));
        Assert.False(Storefront.Controllers.ProductController.IsValidHandle(null));
    }

    [Theory]
    [InlineData(null, 12, 0)]
    [InlineData("Our products", 1, 0)]
    [InlineData("Our products", 50, 0)]
    [InlineData("Our products", 0, 1)]
    [InlineData("Our products", 51, 1)]
    [InlineData("Our products", -3, 1)]
    public void LimitMustBeBetweenOneAndFifty(string? heading, int limit, int errors) =>
        Assert.Equal(errors, Storefront.Drivers.ProductGridPartValidator.Validate(heading, limit).Count);

    [Fact]
    public void HeadingIsLimitedToOneHundredCharacters()
    {
        Assert.Empty(Storefront.Drivers.ProductGridPartValidator.Validate(new string('x', 100), 12));
        var error = Assert.Single(Storefront.Drivers.ProductGridPartValidator.Validate(new string('x', 101), 12));
        Assert.Equal("Heading", error.Field);
        Assert.Equal(2, Storefront.Drivers.ProductGridPartValidator.Validate(new string('x', 101), 0).Count);
    }

    [Theory]
    [InlineData(0, 12)]
    [InlineData(-1, 12)]
    [InlineData(51, 12)]
    [InlineData(1, 1)]
    [InlineData(50, 50)]
    public void GridRendersAValidLimitEvenForBadStoredData(int stored, int effective) =>
        Assert.Equal(effective, Storefront.Drivers.ProductGridPartDisplayDriver.NormalizeLimit(stored));
}
