using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace OneBiz.Website.Tests;

internal sealed record StubCall(string Method, string PathAndQuery, string Body);

internal sealed class StubShippingOption(string id, string name, decimal amount)
{
    public string Id { get; } = id;

    public string Name { get; } = name;

    public decimal Amount { get; set; } = amount;
}

internal sealed class StubCartLine
{
    public required string Id { get; init; }

    public required StubProduct Product { get; init; }

    public required int VariantIndex { get; init; }

    public int Quantity { get; set; }
}

internal sealed class StubCart
{
    public required string Id { get; init; }

    public int Sequence { get; init; }

    public List<StubCartLine> Lines { get; } = [];

    public string? Email { get; set; }

    public JsonElement? ShippingAddress { get; set; }

    public StubShippingOption? ShippingMethod { get; set; }

    public string? PaymentCollectionId { get; set; }

    public string? PaymentProvider { get; set; }

    public string? OrderId { get; set; }

    public decimal Subtotal(StubMedusaStore store) => Lines.Sum(l => l.Product.EffectiveVariants[l.VariantIndex].Price * l.Quantity);
}

internal sealed class StubOrder
{
    public required string Id { get; init; }

    public required int DisplayId { get; init; }

    public required StubCart Cart { get; init; }
}

/// <summary>Cart, checkout and order part of the Medusa Store API stub (in-memory, one cart set per stub store).</summary>
internal sealed partial class StubMedusaStore
{
    public const string RegionId = "reg_stubregion01";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentQueue<StubCall> _calls = new();
    private readonly List<StubFailure> _failures = [];
    private readonly Lock _gate = new();
    private int _orderCounter = 1000;
    private int _cartCounter;

    public ConcurrentDictionary<string, StubCart> Carts { get; } = new();

    public ConcurrentDictionary<string, StubOrder> Orders { get; } = new();

    public IReadOnlyList<StubCall> Calls => _calls.ToArray();

    /// <summary>The cart created last (the one of the browser that just added an item, when tests run one after the other).</summary>
    public StubCart LatestCart => Carts.Values.MaxBy(c => c.Sequence)!;

    public StubShippingOption[] ShippingOptions { get; set; } =
    [
        new("so_standardcourier01", "Standard courier", 3m),
        new("so_expresscourier001", "Express courier", 7.5m),
    ];

    /// <summary>Tax rate on the (tax-exclusive) shipping price, for example 0.2 turns 3.00 into 3.60 in the cart's shipping total.</summary>
    public decimal ShippingTaxRate { get; set; }

    /// <summary>A promotion that takes this much off the shipping price (before tax).</summary>
    public decimal ShippingDiscount { get; set; }

    /// <summary>Countries for which the store lists no shipping option (no service zone).</summary>
    public HashSet<string> OptionlessCountries { get; } = new(StringComparer.Ordinal);

    /// <summary>Medusa refuses a second payment collection for a cart.</summary>
    public int PaymentCollectionsCreated { get; private set; }

    public int PaymentSessionsCreated { get; private set; }

    public int CompleteCalls => Calls.Count(c => c.Method == "POST" && c.PathAndQuery.EndsWith("/complete", StringComparison.Ordinal));

    /// <summary>The next N calls of <c>complete</c> create the order and then answer 500 (an ambiguous failure).</summary>
    public int AmbiguousCompleteFailures { get; set; }

    /// <summary>When an ambiguous <c>complete</c> fires, every later read of the store fails (the store went down with the answer).</summary>
    public bool StoreDownAfterAmbiguousComplete { get; set; }

    public IReadOnlyList<StubCall> CallsTo(string method, string pathContains) =>
        Calls.Where(c => c.Method == method && c.PathAndQuery.Contains(pathContains, StringComparison.Ordinal)).ToList();

    /// <summary>Answers calls whose path contains <paramref name="pathContains"/> with <paramref name="status"/> for the next <paramref name="times"/> calls.</summary>
    public void FailNext(string method, string pathContains, int status, int times = 1, string? code = null, int skip = 0, Action? then = null)
    {
        lock (_gate)
        {
            _failures.Add(new StubFailure(method, pathContains, status, times) { Code = code, Skip = skip, Then = then });
        }
    }

    /// <summary>Another submit of the same cart places the order.</summary>
    public void CompleteElsewhere(StubCart cart)
    {
        lock (_gate)
        {
            var order = new StubOrder { Id = "order_" + Guid.NewGuid().ToString("N")[..20], DisplayId = ++_orderCounter, Cart = cart };
            Orders[order.Id] = order;
            cart.OrderId = order.Id;
            cart.PaymentCollectionId ??= "paycol_" + Guid.NewGuid().ToString("N")[..20];
        }
    }

    public void ClearFailures()
    {
        lock (_gate)
        {
            _failures.Clear();
        }
    }

    public void ResetRecording()
    {
        while (_calls.TryDequeue(out _))
        {
        }
    }

    public static string VariantId(StubProduct product, int index) =>
        "variant_" + new string(product.Handle.Where(char.IsAsciiLetterOrDigit).ToArray()) + "V" + index + "000000";

    public static string CategoryName(string handle) =>
        string.Join(' ', handle.Split('-').Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

    private async Task<bool> RecordAndSimulateFailureAsync(HttpContext context)
    {
        context.Request.EnableBuffering();
        using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        context.Request.Body.Position = 0;
        var path = context.Request.Path + context.Request.QueryString.Value;
        _calls.Enqueue(new StubCall(context.Request.Method, path, body));
        string? failureCode = null;

        lock (_gate)
        {
            var rule = _failures.FirstOrDefault(f =>
                f.Remaining > 0 && f.Method == context.Request.Method && path.Contains(f.PathContains, StringComparison.Ordinal)
                && (f.Skip == 0 || --f.Skip < 0));
            if (rule is null)
            {
                return false;
            }

            rule.Remaining--;
            context.Response.StatusCode = rule.Status;
            failureCode = rule.Code;
            rule.Then?.Invoke();
        }

        if (failureCode is not null)
        {
            await context.Response.WriteAsJsonAsync(new { code = failureCode, type = "not_allowed", message = "Simulated failure" });
        }

        return true;
    }

    private static IResult Error(int status, string type, string message, string? code = null) =>
        Results.Json(new { code, type, message }, statusCode: status);

    private static IResult NotFoundCart(string id) => Error(404, "not_found", $"Cart with id: {id} was not found");

    private void MapCartApi(WebApplication app)
    {
        app.MapPost("/store/carts", async (HttpContext context) =>
        {
            var body = await ReadAsync(context);
            if (GetString(body, "region_id") != RegionId)
            {
                return Error(400, "invalid_data", "Region not found");
            }

            var cart = new StubCart { Id = "cart_" + Guid.NewGuid().ToString("N"), Sequence = Interlocked.Increment(ref _cartCounter) };
            Carts[cart.Id] = cart;
            return Results.Json(new { cart = CartJson(cart, context) });
        });

        app.MapGet("/store/carts/{id}", (string id, HttpContext context) =>
            Carts.TryGetValue(id, out var cart)
                ? Results.Json(new { cart = CartJson(cart, context) })
                : NotFoundCart(id));

        app.MapPost("/store/carts/{id}/line-items", async (string id, HttpContext context) =>
        {
            if (!Carts.TryGetValue(id, out var cart))
            {
                return NotFoundCart(id);
            }

            var body = await ReadAsync(context);
            var variantId = GetString(body, "variant_id");
            var quantity = body.TryGetProperty("quantity", out var q) && q.TryGetInt32(out var parsed) ? parsed : 0;
            var match = Products
                .SelectMany(p => p.EffectiveVariants.Select((v, index) => (Product: p, Index: index)))
                .FirstOrDefault(x => VariantId(x.Product, x.Index) == variantId);
            if (match.Product is null || quantity < 1)
            {
                return Error(400, "invalid_data", "Variant not found");
            }

            lock (_gate)
            {
                if (cart.OrderId is not null)
                {
                    return Error(400, "not_allowed", "Cart is already completed");
                }

                var existing = cart.Lines.FirstOrDefault(l => l.Product.Handle == match.Product.Handle && l.VariantIndex == match.Index);
                var newTotal = (existing?.Quantity ?? 0) + quantity;
                if (newTotal > match.Product.EffectiveVariants[match.Index].Stock)
                {
                    return Error(400, "not_allowed", "Some of the products you are trying to add do not have the required quantity.", "insufficient_inventory");
                }

                if (existing is null)
                {
                    cart.Lines.Add(new StubCartLine
                    {
                        Id = "cali_" + Guid.NewGuid().ToString("N")[..20],
                        Product = match.Product,
                        VariantIndex = match.Index,
                        Quantity = quantity,
                    });
                }
                else
                {
                    existing.Quantity = newTotal;
                }
            }

            return Results.Json(new { cart = CartJson(cart, context) });
        });

        app.MapPost("/store/carts/{id}/line-items/{itemId}", async (string id, string itemId, HttpContext context) =>
        {
            if (!Carts.TryGetValue(id, out var cart))
            {
                return NotFoundCart(id);
            }

            var body = await ReadAsync(context);
            var quantity = body.TryGetProperty("quantity", out var q) && q.TryGetInt32(out var parsed) ? parsed : -1;
            lock (_gate)
            {
                var line = cart.Lines.FirstOrDefault(l => l.Id == itemId);
                if (line is null)
                {
                    return Error(404, "not_found", "Line item not found");
                }

                if (cart.OrderId is not null)
                {
                    return Error(400, "not_allowed", "Cart is already completed");
                }

                if (quantity < 1)
                {
                    return Error(400, "invalid_data", "Quantity must be at least 1");
                }

                if (quantity > line.Product.EffectiveVariants[line.VariantIndex].Stock)
                {
                    return Error(400, "not_allowed", "Not enough stock.", "insufficient_inventory");
                }

                line.Quantity = quantity;
            }

            return Results.Json(new { cart = CartJson(cart, context) });
        });

        app.MapDelete("/store/carts/{id}/line-items/{itemId}", (string id, string itemId, HttpContext context) =>
        {
            if (!Carts.TryGetValue(id, out var cart))
            {
                return NotFoundCart(id);
            }

            lock (_gate)
            {
                if (cart.Lines.RemoveAll(l => l.Id == itemId) == 0)
                {
                    return Error(404, "not_found", "Line item not found");
                }
            }

            return Results.Json(new { id = itemId, @object = "line-item", deleted = true, parent = CartJson(cart, context) });
        });

        app.MapPost("/store/carts/{id}", async (string id, HttpContext context) =>
        {
            if (!Carts.TryGetValue(id, out var cart))
            {
                return NotFoundCart(id);
            }

            var body = await ReadAsync(context);
            if (cart.OrderId is not null)
            {
                return Error(400, "not_allowed", "Cart is already completed");
            }

            if (body.TryGetProperty("shipping_address", out var address) && address.ValueKind == JsonValueKind.Object)
            {
                var country = GetString(address, "country_code");
                if (country is not ("al" or "de"))
                {
                    return Error(400, "invalid_data", $"Country with code {country} is not within region Europe");
                }

                cart.ShippingAddress = address.Clone();
            }

            cart.Email = GetString(body, "email") ?? cart.Email;
            return Results.Json(new { cart = CartJson(cart, context) });
        });

        app.MapGet("/store/shipping-options", (HttpContext context) =>
        {
            var id = context.Request.Query["cart_id"].ToString();
            return Carts.TryGetValue(id, out var optionCart)
                ? Results.Json(new
                {
                    shipping_options = (OptionlessCountries.Contains(GetString(optionCart.ShippingAddress ?? default, "country_code") ?? string.Empty)
                        ? Array.Empty<StubShippingOption>()
                        : ShippingOptions).Select(o => new
                    {
                        id = o.Id,
                        name = o.Name,
                        amount = o.Amount,
                        type = new { description = o.Id.Contains("express", StringComparison.Ordinal) ? "Next day" : "Within two days" },
                    }),
                })
                : NotFoundCart(id);
        });

        app.MapPost("/store/carts/{id}/shipping-methods", async (string id, HttpContext context) =>
        {
            if (!Carts.TryGetValue(id, out var cart))
            {
                return NotFoundCart(id);
            }

            var body = await ReadAsync(context);
            var option = ShippingOptions.FirstOrDefault(o => o.Id == GetString(body, "option_id"));
            if (option is null)
            {
                return Error(400, "invalid_data", "Shipping option not found");
            }

            cart.ShippingMethod = new StubShippingOption(option.Id, option.Name, option.Amount);
            return Results.Json(new { cart = CartJson(cart, context) });
        });

        app.MapGet("/store/payment-providers", (HttpContext context) =>
            context.Request.Query["region_id"].ToString() == RegionId
                ? Results.Json(new { payment_providers = new[] { new { id = "pp_system_default" } } })
                : Error(400, "invalid_data", "Region not found"));

        app.MapPost("/store/payment-collections", async (HttpContext context) =>
        {
            var body = await ReadAsync(context);
            if (!Carts.TryGetValue(GetString(body, "cart_id") ?? string.Empty, out var cart))
            {
                return Error(404, "not_found", "Cart not found");
            }

            lock (_gate)
            {
                if (cart.PaymentCollectionId is not null)
                {
                    return Error(400, "invalid_data", "Payment collection already exists");
                }

                cart.PaymentCollectionId = "paycol_" + Guid.NewGuid().ToString("N")[..20];
                PaymentCollectionsCreated++;
            }

            return Results.Json(new { payment_collection = new { id = cart.PaymentCollectionId } });
        });

        app.MapPost("/store/payment-collections/{id}/payment-sessions", async (string id, HttpContext context) =>
        {
            var cart = Carts.Values.FirstOrDefault(c => c.PaymentCollectionId == id);
            if (cart is null)
            {
                return Error(404, "not_found", "Payment collection not found");
            }

            var body = await ReadAsync(context);
            cart.PaymentProvider = GetString(body, "provider_id");
            PaymentSessionsCreated++;
            return Results.Json(new { payment_collection = new { id } });
        });

        app.MapPost("/store/carts/{id}/complete", (string id) =>
        {
            if (!Carts.TryGetValue(id, out var cart))
            {
                return NotFoundCart(id);
            }

            lock (_gate)
            {
                if (cart.OrderId is null)
                {
                    if (cart.Lines.Count == 0 || cart.ShippingMethod is null || cart.PaymentProvider is null || cart.Email is null)
                    {
                        return Results.Json(new { type = "cart", cart = CartJson(cart, null), error = new { message = "Cart is not ready", type = "invalid_data" } });
                    }

                    var order = new StubOrder { Id = "order_" + Guid.NewGuid().ToString("N")[..20], DisplayId = ++_orderCounter, Cart = cart };
                    Orders[order.Id] = order;
                    cart.OrderId = order.Id;
                }

                if (AmbiguousCompleteFailures > 0)
                {
                    AmbiguousCompleteFailures--;
                    if (StoreDownAfterAmbiguousComplete)
                    {
                        _failures.Add(new StubFailure("GET", "/store/", 500, 100));
                    }

                    return Results.StatusCode(500);
                }

                return Results.Json(new { type = "order", order = OrderJson(Orders[cart.OrderId]) });
            }
        });

        app.MapGet("/store/orders/{id}", (string id) =>
            Orders.TryGetValue(id, out var order)
                ? Results.Json(new { order = OrderJson(order) })
                : Error(404, "not_found", $"Order with id: {id} was not found"));
    }

    private static async Task<JsonElement> ReadAsync(HttpContext context)
    {
        using var document = await JsonDocument.ParseAsync(context.Request.Body);
        return document.RootElement.Clone();
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Like the store, the option of the shipping method is part of the answer only when the request asks for it in <c>fields</c>.</summary>
    private object CartJson(StubCart cart, HttpContext? context)
    {
        var subtotal = cart.Subtotal(this);
        var (shipping, shippingTax) = ShippingOf(cart);
        var fields = context?.Request.Query["fields"].ToString() ?? string.Empty;
        var withOption = cart.ShippingMethod is not null && fields.Contains("shipping_methods.shipping_option_id", StringComparison.Ordinal);
        return new
        {
            id = cart.Id,
            region_id = RegionId,
            currency_code = "eur",
            email = cart.Email,
            item_subtotal = subtotal,
            shipping_total = shipping,
            shipping_subtotal = cart.ShippingMethod?.Amount ?? 0m,
            shipping_tax_total = shippingTax,
            discount_total = cart.ShippingMethod is null ? 0m : Math.Min(ShippingDiscount, cart.ShippingMethod.Amount),
            tax_total = shippingTax,
            total = subtotal + shipping,
            shipping_methods = !withOption
                ? []
                : new[] { new { id = "casm_" + cart.Id[5..15], shipping_option_id = cart.ShippingMethod!.Id } },
            completed_at = cart.OrderId is null ? null : "2026-11-30T10:00:00Z",
            payment_collection = cart.PaymentCollectionId is null ? null : new { id = cart.PaymentCollectionId },
            items = ItemsJson(cart),
        };
    }

    /// <summary>The cart's shipping total (price less promotion, plus tax on it, like Medusa) and the tax part of it.</summary>
    public decimal OrderTotalFor(StubOrder order) => order.Cart.Subtotal(this) + ShippingOf(order.Cart).Total;

    private (decimal Total, decimal Tax) ShippingOf(StubCart cart)
    {
        var price = Math.Max((cart.ShippingMethod?.Amount ?? 0m) - (cart.ShippingMethod is null ? 0m : ShippingDiscount), 0m);
        var tax = Math.Round(price * ShippingTaxRate, 2);
        return (price + tax, tax);
    }

    private static object[] ItemsJson(StubCart cart) =>
        cart.Lines.Select(l => (object)new
        {
            id = l.Id,
            product_title = l.Product.Title,
            product_handle = l.Product.Handle,
            variant_id = VariantId(l.Product, l.VariantIndex),
            variant_title = l.Product.EffectiveVariants[l.VariantIndex].Title,
            thumbnail = l.Product.Thumbnail,
            unit_price = l.Product.EffectiveVariants[l.VariantIndex].Price,
            quantity = l.Quantity,
            total = (decimal?)null,
            subtotal = (decimal?)null,
        }).ToArray();

    private object OrderJson(StubOrder order)
    {
        var cart = order.Cart;
        var subtotal = cart.Subtotal(this);
        var (shipping, shippingTax) = ShippingOf(cart);
        return new
        {
            id = order.Id,
            display_id = order.DisplayId,
            email = cart.Email,
            currency_code = "eur",
            item_subtotal = subtotal,
            shipping_total = shipping,
            shipping_subtotal = cart.ShippingMethod?.Amount ?? 0m,
            shipping_tax_total = shippingTax,
            discount_total = cart.ShippingMethod is null ? 0m : Math.Min(ShippingDiscount, cart.ShippingMethod.Amount),
            tax_total = shippingTax,
            total = subtotal + shipping,
            shipping_address = cart.ShippingAddress,
            items = ItemsJson(cart),
        };
    }

    private sealed class StubFailure(string method, string pathContains, int status, int remaining)
    {
        public string Method { get; } = method;

        public string PathContains { get; } = pathContains;

        public int Status { get; } = status;

        public int Remaining { get; set; } = remaining;

        public string? Code { get; init; }

        /// <summary>The first matching calls that pass before the rule starts to fail.</summary>
        public int Skip { get; set; }

        /// <summary>What happens in the store when the call fails (for example a concurrent submit completes the cart).</summary>
        public Action? Then { get; init; }
    }
}
