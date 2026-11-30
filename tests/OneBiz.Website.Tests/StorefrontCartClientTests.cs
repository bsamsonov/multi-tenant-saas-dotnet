using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OneBiz.Website.Storefront;

namespace OneBiz.Website.Tests;

internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Body, string? Key);

internal sealed class RecordingHandler : HttpMessageHandler
{
    private readonly List<RecordedRequest> _requests = [];

    public Func<RecordedRequest, HttpResponseMessage> Respond { get; set; } = _ => Json("{}");

    public IReadOnlyList<RecordedRequest> Requests => _requests;

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var key = request.Headers.TryGetValues("x-publishable-api-key", out var values) ? values.Single() : null;
        var recorded = new RecordedRequest(request.Method, request.RequestUri!, body, key);
        lock (_requests)
        {
            _requests.Add(recorded);
        }

        return Respond(recorded);
    }
}

public sealed class MedusaCartClientTests
{
    private const string CartId = "cart_01TESTCART0000001";
    private const string ItemId = "cali_01TESTITEM0000001";
    private const string VariantId = "variant_01TESTVARIANT01";
    private const string OptionId = "so_01TESTOPTION000001";

    private static readonly StoreConnection Connection = new("http://medusa-bakery-a", "pk_test_secret_key");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (MedusaCartClient Client, RecordingHandler Handler, CapturingLoggerProvider Logs) Create()
    {
        var handler = new RecordingHandler();
        var logs = new CapturingLoggerProvider();
        var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        return (new MedusaCartClient(new HttpClient(handler), factory.CreateLogger<MedusaCartClient>()), handler, logs);
    }

    private static string CartJson(string items = "[]", string extra = "") =>
        "{\"cart\":{\"id\":\"" + CartId + "\",\"region_id\":\"reg_01TESTREGION001\",\"currency_code\":\"eur\",\"item_subtotal\":12,"
        + "\"shipping_total\":3,\"tax_total\":0,\"total\":15,\"completed_at\":null,\"email\":null,\"items\":" + items + extra + "}}";

    private const string OneItem =
        """[{"id":"cali_01TESTITEM0000001","product_title":"Apple tart","product_handle":"apple-tart","variant_title":"Small","thumbnail":"https://cdn.test/t.jpg","unit_price":6,"quantity":2,"total":null,"subtotal":null}]""";

    [Fact]
    public async Task GetRegionReadsTheFirstRegionWithItsCountries()
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => RecordingHandler.Json(
            """{"regions":[{"id":"reg_01TESTREGION001","currency_code":"eur","countries":[{"iso_2":"AL","display_name":"Albania"},{"iso_2":"de","display_name":"Germany"},{"iso_2":"x"}]}]}""");

        var result = await client.GetRegionAsync(Connection, Ct);

        Assert.Equal(CartCallStatus.Success, result.Status);
        Assert.Equal("reg_01TESTREGION001", result.Value!.Id);
        Assert.Equal([new StoreCountry("al", "Albania"), new StoreCountry("de", "Germany")], result.Value.Countries);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/store/regions", request.Uri.AbsolutePath);
        Assert.Equal("pk_test_secret_key", request.Key);
    }

    [Fact]
    public async Task CreateCartPostsTheRegionAndComputesLinesBecauseTheStoreSendsNoLineTotals()
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => RecordingHandler.Json(CartJson(OneItem));

        var result = await client.CreateCartAsync(Connection, "reg_01TESTREGION001", Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/store/carts", request.Uri.AbsolutePath);
        Assert.Equal("reg_01TESTREGION001", JsonDocument.Parse(request.Body).RootElement.GetProperty("region_id").GetString());
        var cart = result.Value!;
        Assert.Equal(CartId, cart.Id);
        Assert.Equal(12m, cart.ItemSubtotal);
        Assert.Equal(15m, cart.Total);
        var item = Assert.Single(cart.Items);
        Assert.Equal(12m, item.LineTotal);
        Assert.Equal("apple-tart", item.ProductHandle);
        Assert.Equal(2, cart.ItemCount);
        Assert.False(cart.Completed);
    }

    [Fact]
    public async Task GetCartAsksForThePaymentCollectionAndReadsCompletion()
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => RecordingHandler.Json(
            CartJson(extra: ",\"payment_collection\":{\"id\":\"paycol_01TESTCOLLECT01\"}").Replace("\"completed_at\":null", "\"completed_at\":\"2026-11-30T10:00:00Z\""));

        var result = await client.GetCartAsync(Connection, CartId, Ct);

        var request = Assert.Single(handler.Requests);
        Assert.Equal($"/store/carts/{CartId}", request.Uri.AbsolutePath);
        Assert.Contains("payment_collection", QueryHelpers.ParseQuery(request.Uri.Query)["fields"].ToString(), StringComparison.Ordinal);
        Assert.Equal("paycol_01TESTCOLLECT01", result.Value!.PaymentCollectionId);
        Assert.True(result.Value.Completed);
    }

    [Fact]
    public async Task AddUpdateAndRemoveUseTheLineItemEndpoints()
    {
        var (client, handler, _) = Create();
        handler.Respond = request => RecordingHandler.Json(
            request.Method == HttpMethod.Delete
                ? "{\"id\":\"" + ItemId + "\",\"object\":\"line-item\",\"deleted\":true,\"parent\":" + CartJson(OneItem)[8..^1] + "}"
                : CartJson(OneItem));

        var added = await client.AddItemAsync(Connection, CartId, VariantId, 3, Ct);
        var updated = await client.UpdateItemAsync(Connection, CartId, ItemId, 5, Ct);
        var removed = await client.RemoveItemAsync(Connection, CartId, ItemId, Ct);

        Assert.All(new[] { added, updated, removed }, r => Assert.Equal(CartCallStatus.Success, r.Status));
        Assert.Equal(CartId, removed.Value!.Id);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal($"/store/carts/{CartId}/line-items", handler.Requests[0].Uri.AbsolutePath);
        var addBody = JsonDocument.Parse(handler.Requests[0].Body).RootElement;
        Assert.Equal(VariantId, addBody.GetProperty("variant_id").GetString());
        Assert.Equal(3, addBody.GetProperty("quantity").GetInt32());
        Assert.Equal($"/store/carts/{CartId}/line-items/{ItemId}", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal(5, JsonDocument.Parse(handler.Requests[1].Body).RootElement.GetProperty("quantity").GetInt32());
        Assert.Equal(HttpMethod.Delete, handler.Requests[2].Method);
    }

    [Fact]
    public async Task UpdateCartSendsEmailAndBothAddresses()
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => RecordingHandler.Json(CartJson());
        var details = new CheckoutDetails("a@b.test", new StoreAddress("Ana", "Hoxha", "Rruga 1", "Tirana", "1001", "al", "+355 69 000 0000"));

        var result = await client.UpdateCartAsync(Connection, CartId, details, Ct);

        Assert.True(result.IsSuccess);
        var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body).RootElement;
        Assert.Equal("a@b.test", body.GetProperty("email").GetString());
        foreach (var name in new[] { "shipping_address", "billing_address" })
        {
            var address = body.GetProperty(name);
            Assert.Equal("Ana", address.GetProperty("first_name").GetString());
            Assert.Equal("Hoxha", address.GetProperty("last_name").GetString());
            Assert.Equal("Rruga 1", address.GetProperty("address_1").GetString());
            Assert.Equal("Tirana", address.GetProperty("city").GetString());
            Assert.Equal("1001", address.GetProperty("postal_code").GetString());
            Assert.Equal("al", address.GetProperty("country_code").GetString());
            Assert.Equal("+355 69 000 0000", address.GetProperty("phone").GetString());
        }
    }

    [Fact]
    public async Task ShippingOptionsAndMethodAndPaymentProvidersAreReadAndSent()
    {
        var (client, handler, _) = Create();
        handler.Respond = request => request.Uri.AbsolutePath switch
        {
            "/store/shipping-options" => RecordingHandler.Json(
                "{\"shipping_options\":[{\"id\":\"" + OptionId + "\",\"name\":\"Courier\",\"amount\":3,\"type\":{\"description\":\"Same day\"}},{\"id\":\"bad id\",\"name\":\"x\",\"amount\":1}]}"),
            "/store/payment-providers" => RecordingHandler.Json("""{"payment_providers":[{"id":"pp_system_default"}]}"""),
            _ => RecordingHandler.Json(CartJson()),
        };

        var options = await client.GetShippingOptionsAsync(Connection, CartId, Ct);
        var method = await client.AddShippingMethodAsync(Connection, CartId, OptionId, Ct);
        var providers = await client.GetPaymentProvidersAsync(Connection, "reg_01TESTREGION001", Ct);

        Assert.Equal([new StoreShippingOption(OptionId, "Courier", 3m, "Same day")], options.Value);
        Assert.True(method.IsSuccess);
        Assert.Equal("pp_system_default", Assert.Single(providers.Value!).Id);
        Assert.Equal(CartId, QueryHelpers.ParseQuery(handler.Requests[0].Uri.Query)["cart_id"]);
        Assert.Equal(OptionId, JsonDocument.Parse(handler.Requests[1].Body).RootElement.GetProperty("option_id").GetString());
        Assert.Equal("reg_01TESTREGION001", QueryHelpers.ParseQuery(handler.Requests[2].Uri.Query)["region_id"]);
    }

    [Fact]
    public async Task PaymentSessionReusesAnExistingCollectionAndOtherwiseCreatesOne()
    {
        var (client, handler, _) = Create();
        handler.Respond = request => request.Uri.AbsolutePath == "/store/payment-collections"
            ? RecordingHandler.Json("""{"payment_collection":{"id":"paycol_01NEWCOLLECT001"}}""")
            : RecordingHandler.Json("""{"payment_collection":{"id":"x"}}""");
        var withoutCollection = new StoreCart(CartId, null, "eur", 1, 0, 0, 1, false, null, null, []);
        var withCollection = withoutCollection with { PaymentCollectionId = "paycol_01OLDCOLLECT001" };

        var created = await client.StartPaymentSessionAsync(Connection, withoutCollection, "pp_system_default", Ct);
        var reused = await client.StartPaymentSessionAsync(Connection, withCollection, "pp_system_default", Ct);

        Assert.True(created.IsSuccess);
        Assert.True(reused.IsSuccess);
        Assert.Equal(
            ["/store/payment-collections", "/store/payment-collections/paycol_01NEWCOLLECT001/payment-sessions", "/store/payment-collections/paycol_01OLDCOLLECT001/payment-sessions"],
            handler.Requests.Select(r => r.Uri.AbsolutePath));
        Assert.Equal(CartId, JsonDocument.Parse(handler.Requests[0].Body).RootElement.GetProperty("cart_id").GetString());
        Assert.Equal("pp_system_default", JsonDocument.Parse(handler.Requests[1].Body).RootElement.GetProperty("provider_id").GetString());
    }

    [Fact]
    public async Task APaymentCollectionCreatedByAConcurrentSubmitIsReadFromTheCartAndReused()
    {
        var (client, handler, _) = Create();
        handler.Respond = request => request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/store/payment-collections"
            ? RecordingHandler.Json("""{"type":"invalid_data","message":"Payment collection already exists"}""", HttpStatusCode.BadRequest)
            : request.Method == HttpMethod.Get
                ? RecordingHandler.Json(CartJson(extra: ",\"payment_collection\":{\"id\":\"paycol_01RACEWINNER001\"}"))
                : RecordingHandler.Json("""{"payment_collection":{"id":"x"}}""");
        var cart = new StoreCart(CartId, null, "eur", 1, 0, 0, 1, false, null, null, []);

        var result = await client.StartPaymentSessionAsync(Connection, cart, "pp_system_default", Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("/store/payment-collections/paycol_01RACEWINNER001/payment-sessions", handler.Requests[^1].Uri.AbsolutePath);

        // When the cart has no collection either, the refusal stays a refusal.
        handler.Respond = request => request.Method == HttpMethod.Get ? RecordingHandler.Json(CartJson()) : RecordingHandler.Json("{}", HttpStatusCode.BadRequest);
        var refused = await client.StartPaymentSessionAsync(Connection, cart, "pp_system_default", Ct);
        Assert.Equal(CartCallStatus.Rejected, refused.Status);
    }

    [Fact]
    public async Task CompleteReturnsTheOrderIdOrTheStoresReasonButNeverThrows()
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => RecordingHandler.Json("""{"type":"order","order":{"id":"order_01TESTORDER000001","display_id":7}}""");
        var order = await client.CompleteAsync(Connection, CartId, Ct);

        handler.Respond = _ => RecordingHandler.Json("""{"type":"cart","cart":{},"error":{"message":"Payment is not authorized","type":"payment"}}""");
        var notCompleted = await client.CompleteAsync(Connection, CartId, Ct);

        Assert.Equal("order_01TESTORDER000001", order.Value!.OrderId);
        Assert.Null(notCompleted.Value!.OrderId);
        Assert.Equal("Payment is not authorized", notCompleted.Value.FailureMessage);
        Assert.Equal($"/store/carts/{CartId}/complete", handler.Requests[0].Uri.AbsolutePath);
    }

    [Fact]
    public async Task GetOrderMapsItemsTotalsAndAddress()
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => RecordingHandler.Json(
            """
            {"order":{"id":"order_01TESTORDER000001","display_id":7,"email":"a@b.test","currency_code":"eur","item_subtotal":12,"shipping_total":3,"tax_total":0,"total":15,
            "shipping_address":{"first_name":"Ana","last_name":"Hoxha","address_1":"Rruga 1","city":"Tirana","postal_code":"1001","country_code":"al","phone":"1"},
            "items":
            """ + OneItem + "}}");

        var result = await client.GetOrderAsync(Connection, "order_01TESTORDER000001", Ct);

        var order = result.Value!;
        Assert.Equal("7", order.DisplayId);
        Assert.Equal(15m, order.Total);
        Assert.Equal("Tirana", order.ShippingAddress!.City);
        Assert.Equal(12m, Assert.Single(order.Items).LineTotal);
        Assert.Equal("/store/orders/order_01TESTORDER000001", handler.Requests[0].Uri.AbsolutePath);
    }

    [Theory]
    [InlineData(404, """{"type":"not_found","message":"Cart was not found"}""", CartCallStatus.NotFound)]
    [InlineData(400, """{"code":"insufficient_inventory","type":"not_allowed","message":"Some of the products do not have the required quantity"}""", CartCallStatus.InsufficientInventory)]
    [InlineData(400, """{"type":"invalid_data","message":"Country with code us is not within region Europe"}""", CartCallStatus.Rejected)]
    [InlineData(422, "{}", CartCallStatus.Rejected)]
    [InlineData(409, """{"type":"conflict","message":"Cart is being updated by another request"}""", CartCallStatus.Unavailable)]
    [InlineData(401, """{"message":"Publishable API key required"}""", CartCallStatus.Unavailable)]
    [InlineData(500, "oops", CartCallStatus.Unavailable)]
    [InlineData(503, "", CartCallStatus.Unavailable)]
    public async Task ErrorStatusesMapToTheStatusTheCallersActOn(int status, string body, CartCallStatus expected)
    {
        var (client, handler, logs) = Create();
        handler.Respond = _ => RecordingHandler.Json(body, (HttpStatusCode)status);

        var result = await client.AddItemAsync(Connection, CartId, VariantId, 1, Ct);

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Value);
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("pk_test_secret_key", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("network")]
    [InlineData("timeout")]
    [InlineData("bad-json")]
    [InlineData("wrong-shape")]
    public async Task NetworkTimeoutAndMalformedAnswersAreUnavailable(string kind)
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => kind switch
        {
            "network" => throw new HttpRequestException("refused"),
            "timeout" => throw new TaskCanceledException("t", new TimeoutException()),
            "bad-json" => RecordingHandler.Json("<html>"),
            _ => RecordingHandler.Json("""{"cart":{"id":"nope"}}"""),
        };

        var result = await client.CreateCartAsync(Connection, "reg_01TESTREGION001", Ct);

        Assert.Equal(CartCallStatus.Unavailable, result.Status);
    }

    [Fact]
    public async Task IdsThatAreNotStoreIdsNeverReachTheStore()
    {
        var (client, handler, _) = Create();
        var bad = new[] { "", "cart_x", "cart_01TEST/../x", "cart_01TEST CART0001", "../cart_01TESTCART0000001", "cart_01TESTCART0000001\n" };

        foreach (var id in bad)
        {
            Assert.Equal(CartCallStatus.Rejected, (await client.GetCartAsync(Connection, id, Ct)).Status);
            Assert.Equal(CartCallStatus.Rejected, (await client.AddItemAsync(Connection, id, VariantId, 1, Ct)).Status);
        }

        Assert.Equal(CartCallStatus.Rejected, (await client.AddItemAsync(Connection, CartId, "variant_x/../..", 1, Ct)).Status);
        Assert.Equal(CartCallStatus.Rejected, (await client.UpdateItemAsync(Connection, CartId, "cali_bad id", 1, Ct)).Status);
        Assert.Equal(CartCallStatus.Rejected, (await client.RemoveItemAsync(Connection, CartId, "../x", Ct)).Status);
        Assert.Equal(CartCallStatus.Rejected, (await client.AddShippingMethodAsync(Connection, CartId, "so_?x", Ct)).Status);
        Assert.Equal(CartCallStatus.Rejected, (await client.GetOrderAsync(Connection, "order_1/2", Ct)).Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UnconfiguredOrInvalidStoreSendsNothing()
    {
        var (client, handler, _) = Create();

        Assert.Equal(CartCallStatus.NotConfigured, (await client.GetCartAsync(new StoreConnection("", "pk"), CartId, Ct)).Status);
        Assert.Equal(CartCallStatus.NotConfigured, (await client.GetCartAsync(new StoreConnection("http://x", " "), CartId, Ct)).Status);
        Assert.Equal(CartCallStatus.Unavailable, (await client.GetCartAsync(new StoreConnection("ftp://x", "pk"), CartId, Ct)).Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TheCartIsReadWithItsShippingMethodAndTheOptionOfTheMethodIsParsed()
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => RecordingHandler.Json(
            CartJson(extra: ""","shipping_methods":[{"id":"casm_01TESTMETHOD0001","shipping_option_id":"so_01TESTOPTION000001"}]"""));

        var result = await client.GetCartAsync(Connection, CartId, Ct);

        Assert.Equal("so_01TESTOPTION000001", result.Value!.ShippingOptionId);
        var fields = QueryHelpers.ParseQuery(Assert.Single(handler.Requests).Uri.Query)["fields"].ToString();
        Assert.Contains("shipping_methods.shipping_option_id", fields, StringComparison.Ordinal);
        handler.Respond = _ => RecordingHandler.Json(CartJson());
        Assert.Null((await client.GetCartAsync(Connection, CartId, Ct)).Value!.ShippingOptionId);
    }

    [Fact]
    public async Task EveryCallWhoseCartIsParsedAsksForTheShippingOptionAndThePaymentCollection()
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => RecordingHandler.Json(CartJson());
        var details = new CheckoutDetails("a@example.test", new StoreAddress("A", "B", "Street 1", "Tirana", "1001", "al", null));

        await client.CreateCartAsync(Connection, "reg_01TESTREGION0001", Ct);
        await client.AddItemAsync(Connection, CartId, VariantId, 1, Ct);
        await client.UpdateItemAsync(Connection, CartId, ItemId, 2, Ct);
        await client.UpdateCartAsync(Connection, CartId, details, Ct);
        await client.AddShippingMethodAsync(Connection, CartId, "so_01TESTOPTION000001", Ct);
        await client.GetCartAsync(Connection, CartId, Ct);
        await client.RemoveItemAsync(Connection, CartId, ItemId, Ct);

        Assert.Equal(7, handler.Requests.Count);
        foreach (var request in handler.Requests)
        {
            var fields = QueryHelpers.ParseQuery(request.Uri.Query)["fields"].ToString();
            Assert.Contains("shipping_methods.shipping_option_id", fields, StringComparison.Ordinal);
            Assert.Contains("payment_collection.id", fields, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ShippingSubtotalAndTaxAreParsedOfTheCartAndDefaultToTheTaxExclusivePartOfTheShippingTotal()
    {
        var (client, handler, _) = Create();
        handler.Respond = _ => RecordingHandler.Json(
            CartJson(extra: ""","shipping_subtotal":2.5,"shipping_tax_total":0.5"""));

        var cart = (await client.GetCartAsync(Connection, CartId, Ct)).Value!;

        Assert.Equal(2.5m, cart.ShippingSubtotal);
        Assert.Equal(0.5m, cart.ShippingTaxTotal);

        handler.Respond = _ => RecordingHandler.Json(
            CartJson(extra: ""","shipping_tax_total":0.5"""));
        Assert.Equal(2.5m, (await client.GetCartAsync(Connection, CartId, Ct)).Value!.ShippingSubtotal);
    }

    private sealed class SlowHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return RecordingHandler.Json(
                request.RequestUri!.AbsolutePath.EndsWith("/complete", StringComparison.Ordinal)
                    ? """{"type":"order","order":{"id":"order_01TESTORDER000001"}}"""
                    : CartJson());
        }
    }

    [Fact]
    public async Task OnlyTheOrderPlacingCallGetsTheLongBudgetAndTheHttpClientDoesNotCutItShort()
    {
        var options = Options.Create(new StorefrontOptions { RequestTimeout = TimeSpan.FromSeconds(1), CompleteTimeout = TimeSpan.FromSeconds(10) });
        using var http = new HttpClient(new SlowHandler(TimeSpan.FromMilliseconds(1500))) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new MedusaCartClient(http, LoggerFactory.Create(_ => { }).CreateLogger<MedusaCartClient>(), options);

        var read = await client.GetCartAsync(Connection, CartId, Ct);
        var completed = await client.CompleteAsync(Connection, CartId, Ct);

        Assert.Equal(CartCallStatus.Unavailable, read.Status);
        Assert.Equal(CartCallStatus.Success, completed.Status);
        Assert.Equal("order_01TESTORDER000001", completed.Value!.OrderId);
    }

    [Fact]
    public async Task AVisitorsOwnAbortStaysAnAbortWhileTheBudgetRunningOutIsUnavailable()
    {
        var options = Options.Create(new StorefrontOptions { RequestTimeout = TimeSpan.FromSeconds(5) });
        using var http = new HttpClient(new SlowHandler(TimeSpan.FromSeconds(30))) { Timeout = Timeout.InfiniteTimeSpan };
        var client = new MedusaCartClient(http, LoggerFactory.Create(_ => { }).CreateLogger<MedusaCartClient>(), options);
        using var aborted = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        aborted.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetCartAsync(Connection, CartId, aborted.Token));
    }

    [Theory]
    [InlineData("00:00:20", 20)]
    [InlineData("00:00:00", 20)]
    [InlineData("00:00:00.5", 20)]
    [InlineData("00:06:00", 20)]
    [InlineData("00:01:30", 90)]
    [InlineData("00:05:00", 300)]
    public void CompleteTimeoutOutsideTheSupportedRangeFallsBackToTheDefault(string value, int expectedSeconds)
    {
        var options = new StorefrontOptions { CompleteTimeout = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture) };

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), options.EffectiveCompleteTimeout);
        Assert.Equal(TimeSpan.FromSeconds(20), new StorefrontOptions().EffectiveCompleteTimeout);
    }

    [Fact]
    public async Task NoWriteIsRetriedButTheTenantRetryHandlerStillRetriesReads()
    {
        // The client is wired the way the module wires it: the retry handler in front of the transport.
        var transport = new RecordingHandler { Respond = _ => RecordingHandler.Json("{}", HttpStatusCode.InternalServerError) };
        var retry = new TransientRetryHandler([TimeSpan.Zero, TimeSpan.Zero], TimeSpan.FromSeconds(2)) { InnerHandler = transport };
        var client = new MedusaCartClient(new HttpClient(retry), LoggerFactory.Create(_ => { }).CreateLogger<MedusaCartClient>());

        await client.AddItemAsync(Connection, CartId, VariantId, 1, Ct);
        await client.UpdateItemAsync(Connection, CartId, ItemId, 1, Ct);
        await client.RemoveItemAsync(Connection, CartId, ItemId, Ct);
        await client.CompleteAsync(Connection, CartId, Ct);
        await client.StartPaymentSessionAsync(
            Connection, new StoreCart(CartId, null, "eur", 1, 0, 0, 1, false, "paycol_01OLDCOLLECT001", null, []), "pp_system_default", Ct);
        Assert.Equal(5, transport.Requests.Count);

        var before = transport.Requests.Count;
        await client.GetCartAsync(Connection, CartId, Ct);
        Assert.Equal(3, transport.Requests.Count - before);
    }
}

public sealed class MedusaStoreClientCatalogTests
{
    private static readonly StoreConnection Connection = new("http://medusa-bakery-a", "pk_test_secret_key");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ProductsCarryVariantsCategoriesAndImagesAndTheStoreIsAskedForThem()
    {
        var handler = new StubMedusaHandler();
        var client = new MedusaStoreClient(new HttpClient(handler), LoggerFactory.Create(_ => { }).CreateLogger<MedusaStoreClient>());
        handler.Respond = StubMedusaHandler.Store("""
            [{"id":"p1","handle":"apple-tart","title":"Apple tart","thumbnail":null,
              "images":[{"url":"https://cdn.test/1.jpg"},{"url":"javascript:alert(1)"},{"url":"/relative.jpg"}],
              "categories":[{"id":"c1","name":"Cakes","handle":"cakes-cookies"},{"id":"c2","name":"Bad","handle":"Bad Handle"},{"id":"c3","name":"","handle":"x"},
                            {"id":"c1","name":"Cakes again","handle":"cakes-cookies"}],
              "variants":[{"id":"variant_01SMALL000000","title":"Small","calculated_price":{"calculated_amount":12,"currency_code":"eur"}},
                          {"id":"variant_01LARGE000000","title":"Large","calculated_price":{"calculated_amount":18,"currency_code":"eur"},"inventory_quantity":0},
                          {"id":"not a valid id","title":"Broken"}]}]
            """);

        var result = await client.ListProductsAsync(Connection, 50, Ct);

        var product = Assert.Single(result.Value!);
        Assert.Equal(new Price(12m, "eur"), product.Price);
        Assert.Equal(
            [new StoreVariant("variant_01SMALL000000", "Small", new Price(12m, "eur"), null), new StoreVariant("variant_01LARGE000000", "Large", new Price(18m, "eur"), false)],
            product.Variants);
        Assert.Equal([new StoreCategory("Cakes", "cakes-cookies")], product.Categories);
        Assert.Equal(["https://cdn.test/1.jpg"], product.ImageUrls);
        Assert.Equal("https://cdn.test/1.jpg", product.PhotoUrl);
        var fields = QueryHelpers.ParseQuery(handler.Requests[1].RequestUri!.Query)["fields"].ToString();
        foreach (var wanted in new[]
        {
            "*categories", "*images", "variants.id", "variants.title", "variants.calculated_price",
            "variants.inventory_quantity", "variants.manage_inventory", "variants.allow_backorder",
        })
        {
            Assert.Contains(wanted, fields, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CatalogHelpersFilterByCategorySortAndListCategoriesOnce()
    {
        var bread = new StoreCategory("Bread", "bread");
        var pastry = new StoreCategory("Pastry", "pastry");
        StoreProduct Make(string handle, string title, decimal? price, params StoreCategory[] categories) =>
            new(handle + "_id", handle, title, null, null, price is null ? null : new Price(price.Value, "eur")) { Categories = categories };
        var products = new[] { Make("b", "banana", 5m, bread), Make("a", "Apple", 2m, pastry, bread), Make("n", "none", null), Make("c", "cherry", 9m, pastry) };

        Assert.Equal([bread, pastry], StorefrontCatalog.CategoriesOf(products));
        Assert.Equal(["b", "a"], StorefrontCatalog.InCategory(products, "bread").Select(p => p.Handle));
        Assert.Equal(["a", "b", "c", "n"], StorefrontCatalog.Sort(products, "name").Select(p => p.Handle));
        Assert.Equal(["a", "b", "c", "n"], StorefrontCatalog.Sort(products, "price-asc").Select(p => p.Handle));
        Assert.Equal(["c", "b", "a", "n"], StorefrontCatalog.Sort(products, "price-desc").Select(p => p.Handle));
        Assert.Equal(["b", "a", "n", "c"], StorefrontCatalog.Sort(products, "whatever").Select(p => p.Handle));
    }

    [Theory]
    [InlineData("eur", 6, "€6.00", "6.00 EUR")]
    [InlineData("EUR", 2.5, "€2.50", "2.50 EUR")]
    [InlineData("usd", 1, "$1.00", "1.00 USD")]
    [InlineData("all", 700, "700.00 ALL", "700.00 ALL")]
    public void PriceHasAShortFormAndTheContractForm(string currency, double amount, string shortForm, string contractForm)
    {
        var price = new Price((decimal)amount, currency);

        Assert.Equal(shortForm, price.FormatShort());
        Assert.Equal(contractForm, price.Format());
    }
}
