using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace OneBiz.Website.Storefront;

/// <summary>
/// Typed HTTP client for the cart, checkout and order part of the Medusa v2 Store API. It is a separate client from the
/// catalog client and its writes are never retried (a retried POST could add an item twice). Failures are statuses, never
/// exceptions. Ids that become URL segments must pass <see cref="StoreIds"/>; callers validate, this client checks again.
/// </summary>
public sealed partial class MedusaCartClient(HttpClient httpClient, ILogger<MedusaCartClient> logger, IOptions<StorefrontOptions>? options = null)
{
    private const string CartFields = "+payment_collection.id,+shipping_methods.shipping_option_id";

    private readonly TimeSpan _callBudget = options?.Value.EffectiveRequestTimeout ?? StorefrontOptions.DefaultRequestTimeout;
    private readonly TimeSpan _completeBudget = options?.Value.EffectiveCompleteTimeout ?? StorefrontOptions.DefaultCompleteTimeout;

    public Task<CartCall<StoreRegion>> GetRegionAsync(StoreConnection connection, CancellationToken cancellationToken) =>
        CallAsync(connection, HttpMethod.Get, "store/regions?limit=1", null, ParseRegion, cancellationToken);

    public Task<CartCall<StoreCart>> CreateCartAsync(StoreConnection connection, string regionId, CancellationToken cancellationToken) =>
        !StoreIds.IsValid(regionId)
            ? Task.FromResult(Invalid<StoreCart>())
            : CallAsync(connection, HttpMethod.Post, $"store/carts?fields={Uri.EscapeDataString(CartFields)}", new { region_id = regionId }, b => ParseCart(b, "cart"), cancellationToken);

    public Task<CartCall<StoreCart>> GetCartAsync(StoreConnection connection, string cartId, CancellationToken cancellationToken) =>
        !StoreIds.IsCartId(cartId)
            ? Task.FromResult(Invalid<StoreCart>())
            : CallAsync(
                connection,
                HttpMethod.Get,
                $"store/carts/{StoreIds.Escape(cartId)}?fields={Uri.EscapeDataString(CartFields)}",
                null,
                b => ParseCart(b, "cart"),
                cancellationToken);

    public Task<CartCall<StoreCart>> AddItemAsync(
        StoreConnection connection, string cartId, string variantId, int quantity, CancellationToken cancellationToken) =>
        !StoreIds.IsCartId(cartId) || !StoreIds.IsValid(variantId)
            ? Task.FromResult(Invalid<StoreCart>())
            : CallAsync(
                connection,
                HttpMethod.Post,
                $"store/carts/{StoreIds.Escape(cartId)}/line-items?fields={Uri.EscapeDataString(CartFields)}",
                new { variant_id = variantId, quantity },
                b => ParseCart(b, "cart"),
                cancellationToken);

    public Task<CartCall<StoreCart>> UpdateItemAsync(
        StoreConnection connection, string cartId, string itemId, int quantity, CancellationToken cancellationToken) =>
        !StoreIds.IsCartId(cartId) || !StoreIds.IsValid(itemId)
            ? Task.FromResult(Invalid<StoreCart>())
            : CallAsync(
                connection,
                HttpMethod.Post,
                $"store/carts/{StoreIds.Escape(cartId)}/line-items/{StoreIds.Escape(itemId)}?fields={Uri.EscapeDataString(CartFields)}",
                new { quantity },
                b => ParseCart(b, "cart"),
                cancellationToken);

    public Task<CartCall<StoreCart>> RemoveItemAsync(
        StoreConnection connection, string cartId, string itemId, CancellationToken cancellationToken) =>
        !StoreIds.IsCartId(cartId) || !StoreIds.IsValid(itemId)
            ? Task.FromResult(Invalid<StoreCart>())
            : CallAsync(
                connection,
                HttpMethod.Delete,
                $"store/carts/{StoreIds.Escape(cartId)}/line-items/{StoreIds.Escape(itemId)}?fields={Uri.EscapeDataString(CartFields)}",
                null,
                b => ParseCart(b, "parent"),
                cancellationToken);

    public Task<CartCall<StoreCart>> UpdateCartAsync(
        StoreConnection connection, string cartId, CheckoutDetails details, CancellationToken cancellationToken)
    {
        if (!StoreIds.IsCartId(cartId))
        {
            return Task.FromResult(Invalid<StoreCart>());
        }

        var address = new
        {
            first_name = details.Address.FirstName,
            last_name = details.Address.LastName,
            address_1 = details.Address.Address1,
            city = details.Address.City,
            postal_code = details.Address.PostalCode,
            country_code = details.Address.CountryCode,
            phone = details.Address.Phone,
        };
        return CallAsync(
            connection,
            HttpMethod.Post,
            $"store/carts/{StoreIds.Escape(cartId)}?fields={Uri.EscapeDataString(CartFields)}",
            new { email = details.Email, shipping_address = address, billing_address = address },
            b => ParseCart(b, "cart"),
            cancellationToken);
    }

    public Task<CartCall<IReadOnlyList<StoreShippingOption>>> GetShippingOptionsAsync(
        StoreConnection connection, string cartId, CancellationToken cancellationToken) =>
        !StoreIds.IsCartId(cartId)
            ? Task.FromResult(Invalid<IReadOnlyList<StoreShippingOption>>())
            : CallAsync(
                connection,
                HttpMethod.Get,
                $"store/shipping-options?cart_id={StoreIds.Escape(cartId)}",
                null,
                ParseShippingOptions,
                cancellationToken);

    public Task<CartCall<StoreCart>> AddShippingMethodAsync(
        StoreConnection connection, string cartId, string optionId, CancellationToken cancellationToken) =>
        !StoreIds.IsCartId(cartId) || !StoreIds.IsValid(optionId)
            ? Task.FromResult(Invalid<StoreCart>())
            : CallAsync(
                connection,
                HttpMethod.Post,
                $"store/carts/{StoreIds.Escape(cartId)}/shipping-methods?fields={Uri.EscapeDataString(CartFields)}",
                new { option_id = optionId },
                b => ParseCart(b, "cart"),
                cancellationToken);

    public Task<CartCall<IReadOnlyList<StorePaymentProvider>>> GetPaymentProvidersAsync(
        StoreConnection connection, string regionId, CancellationToken cancellationToken) =>
        !StoreIds.IsValid(regionId)
            ? Task.FromResult(Invalid<IReadOnlyList<StorePaymentProvider>>())
            : CallAsync(
                connection,
                HttpMethod.Get,
                $"store/payment-providers?region_id={StoreIds.Escape(regionId)}",
                null,
                ParsePaymentProviders,
                cancellationToken);

    /// <summary>
    /// Makes sure the cart has a payment collection (reusing <see cref="StoreCart.PaymentCollectionId"/>) and opens a payment
    /// session with the provider on it.
    /// </summary>
    public async Task<CartCall<string>> StartPaymentSessionAsync(
        StoreConnection connection, StoreCart cart, string providerId, CancellationToken cancellationToken)
    {
        if (!StoreIds.IsCartId(cart.Id) || string.IsNullOrWhiteSpace(providerId) || providerId.Length > StoreIds.MaxLength)
        {
            return Invalid<string>();
        }

        var collectionId = cart.PaymentCollectionId;
        if (collectionId is null)
        {
            var created = await CallAsync(
                connection,
                HttpMethod.Post,
                "store/payment-collections",
                new { cart_id = cart.Id },
                b => ParseId(b, "payment_collection"),
                cancellationToken);
            if (created.Status is CartCallStatus.Rejected or CartCallStatus.Unavailable)
            {
                // A concurrent submit of the same form may have created the collection a moment ago: read it from the cart.
                // A cart that is completed already gets no payment write: the caller finishes on its order.
                var current = await GetCartAsync(connection, cart.Id, cancellationToken);
                if (current.IsSuccess && !current.Value!.Completed && current.Value.PaymentCollectionId is { } existing)
                {
                    created = new CartCall<string>(CartCallStatus.Success, existing);
                }
            }

            if (!created.IsSuccess)
            {
                return created;
            }

            collectionId = created.Value;
        }

        if (!StoreIds.IsValid(collectionId))
        {
            return Invalid<string>();
        }

        return await CallAsync(
            connection,
            HttpMethod.Post,
            $"store/payment-collections/{StoreIds.Escape(collectionId!)}/payment-sessions",
            new { provider_id = providerId },
            _ => collectionId!,
            cancellationToken);
    }

    /// <summary>
    /// Completes the cart. Medusa completes a cart once and returns the same order again for a completed cart, so a retry after an
    /// ambiguous failure is safe.
    /// </summary>
    public Task<CartCall<CompleteOutcome>> CompleteAsync(StoreConnection connection, string cartId, CancellationToken cancellationToken) =>
        !StoreIds.IsCartId(cartId)
            ? Task.FromResult(Invalid<CompleteOutcome>())
            : CallAsync(
                connection,
                HttpMethod.Post,
                $"store/carts/{StoreIds.Escape(cartId)}/complete",
                new { },
                ParseComplete,
                cancellationToken,
                _completeBudget);

    public Task<CartCall<StoreOrder>> GetOrderAsync(StoreConnection connection, string orderId, CancellationToken cancellationToken) =>
        !StoreIds.IsValid(orderId)
            ? Task.FromResult(Invalid<StoreOrder>())
            : CallAsync(connection, HttpMethod.Get, $"store/orders/{StoreIds.Escape(orderId)}", null, ParseOrder, cancellationToken);

    private static CartCall<T> Invalid<T>() => new(CartCallStatus.Rejected);

    private async Task<CartCall<T>> CallAsync<T>(
        StoreConnection connection,
        HttpMethod method,
        string pathAndQuery,
        object? body,
        Func<string, T> parse,
        CancellationToken cancellationToken,
        TimeSpan? budget = null)
    {
        if (string.IsNullOrWhiteSpace(connection.BaseUrl) || string.IsNullOrWhiteSpace(connection.PublishableKey))
        {
            return new CartCall<T>(CartCallStatus.NotConfigured);
        }

        if (!Uri.TryCreate(connection.BaseUrl.Trim(), UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            LogInvalidStoreUrl(logger);
            return new CartCall<T>(CartCallStatus.Unavailable);
        }

        using var request = new HttpRequestMessage(method, new Uri(WithTrailingSlash(baseUri), pathAndQuery));
        request.Headers.TryAddWithoutValidation(MedusaStoreClient.PublishableKeyHeader, connection.PublishableKey.Trim());
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        // The overall budget of this call (the HttpClient has none of its own): the visitor's abort stays an abort, the budget
        // running out is "unavailable".
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(budget ?? _callBudget);
        try
        {
            using var response = await httpClient.SendAsync(request, callCts.Token);
            var text = await response.Content.ReadAsStringAsync(callCts.Token);
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    return new CartCall<T>(CartCallStatus.Success, parse(text));
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or KeyNotFoundException)
                {
                    LogBadResponse(logger, baseUri.Authority, ex.Message);
                    return new CartCall<T>(CartCallStatus.Unavailable);
                }
            }

            var (code, message) = ReadError(text);
            LogUnexpectedStatus(logger, baseUri.Authority, (int)response.StatusCode);
            return response.StatusCode switch
            {
                HttpStatusCode.NotFound => new CartCall<T>(CartCallStatus.NotFound, default, message),
                // 409 means the store is busy with a concurrent request on the same cart: the outcome of a write is unknown.
                HttpStatusCode.Conflict => new CartCall<T>(CartCallStatus.Unavailable, default, message),
                HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity =>
                    new CartCall<T>(
                        string.Equals(code, "insufficient_inventory", StringComparison.Ordinal)
                            ? CartCallStatus.InsufficientInventory
                            : CartCallStatus.Rejected,
                        default,
                        message),
                _ => new CartCall<T>(CartCallStatus.Unavailable, default, message),
            };
        }
        catch (HttpRequestException ex)
        {
            LogRequestFailed(logger, baseUri.Authority, ex.GetType().Name, ex.Message);
            return new CartCall<T>(CartCallStatus.Unavailable);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogRequestFailed(logger, baseUri.Authority, ex.GetType().Name, "The request timed out.");
            return new CartCall<T>(CartCallStatus.Unavailable);
        }
    }

    private static (string? Code, string? Message) ReadError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? (GetString(document.RootElement, "code"), GetString(document.RootElement, "message"))
                : (null, null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static Uri WithTrailingSlash(Uri uri) =>
        uri.AbsolutePath.EndsWith('/') ? uri : new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;

    private static StoreRegion ParseRegion(string body)
    {
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("regions", out var regions) || regions.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The regions response has no regions array.");
        }

        foreach (var region in regions.EnumerateArray())
        {
            var id = GetString(region, "id");
            if (!StoreIds.IsValid(id))
            {
                throw new InvalidDataException("The region has no valid id.");
            }

            var countries = new List<StoreCountry>();
            if (region.TryGetProperty("countries", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var country in list.EnumerateArray())
                {
                    if (GetString(country, "iso_2") is { Length: 2 } code)
                    {
                        countries.Add(new StoreCountry(code.ToLowerInvariant(), GetString(country, "display_name") ?? code.ToUpperInvariant()));
                    }
                }
            }

            return new StoreRegion(id!, GetString(region, "currency_code") ?? "eur", countries);
        }

        throw new InvalidDataException("The store has no region.");
    }

    internal static StoreCart ParseCart(string body, string property)
    {
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty(property, out var cart) || cart.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The response has no cart.");
        }

        var id = GetString(cart, "id");
        if (!StoreIds.IsCartId(id))
        {
            throw new InvalidDataException("The cart has no valid id.");
        }

        var items = ParseItems(cart);
        var subtotal = GetDecimal(cart, "item_subtotal") ?? items.Sum(i => i.LineTotal);
        var shipping = GetDecimal(cart, "shipping_total") ?? 0m;
        var tax = GetDecimal(cart, "tax_total") ?? 0m;
        var shippingTax = GetDecimal(cart, "shipping_tax_total") ?? 0m;
        var shippingSubtotal = GetDecimal(cart, "shipping_subtotal") ?? shipping - shippingTax;
        string? shippingOptionId = null;
        if (cart.TryGetProperty("shipping_methods", out var methods) && methods.ValueKind == JsonValueKind.Array)
        {
            foreach (var method in methods.EnumerateArray())
            {
                if (GetString(method, "shipping_option_id") is { } optionId && StoreIds.IsValid(optionId))
                {
                    shippingOptionId = optionId;
                }
            }
        }

        var paymentCollection = cart.TryGetProperty("payment_collection", out var collection) && collection.ValueKind == JsonValueKind.Object
            ? GetString(collection, "id")
            : null;
        return new StoreCart(
            id!,
            GetString(cart, "region_id"),
            GetString(cart, "currency_code") ?? "eur",
            subtotal,
            shipping,
            tax,
            GetDecimal(cart, "total") ?? subtotal + shipping + tax,
            cart.TryGetProperty("completed_at", out var completed) && completed.ValueKind != JsonValueKind.Null,
            StoreIds.IsValid(paymentCollection) ? paymentCollection : null,
            GetString(cart, "email"),
            items,
            shippingOptionId,
            shippingSubtotal,
            shippingTax);
    }

    private static List<StoreCartItem> ParseItems(JsonElement owner)
    {
        var items = new List<StoreCartItem>();
        if (!owner.TryGetProperty("items", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || GetString(item, "id") is not { Length: > 0 } id
                || !StoreIds.IsValid(id)
                || GetDecimal(item, "unit_price") is not { } unitPrice
                || !item.TryGetProperty("quantity", out var quantity)
                || quantity.ValueKind != JsonValueKind.Number
                || !quantity.TryGetInt32(out var count))
            {
                continue;
            }

            var handle = GetString(item, "product_handle");
            var thumbnail = GetString(item, "thumbnail");
            items.Add(new StoreCartItem(
                id,
                GetString(item, "product_title") ?? GetString(item, "title") ?? string.Empty,
                StorefrontHandles.IsValid(handle) ? handle : null,
                GetString(item, "variant_title"),
                thumbnail is not null && Uri.TryCreate(thumbnail, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                    ? thumbnail
                    : null,
                unitPrice,
                count));
        }

        return items;
    }

    private static IReadOnlyList<StoreShippingOption> ParseShippingOptions(string body)
    {
        using var document = JsonDocument.Parse(body);
        var result = new List<StoreShippingOption>();
        if (!document.RootElement.TryGetProperty("shipping_options", out var options) || options.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The response has no shipping options array.");
        }

        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind == JsonValueKind.Object
                && GetString(option, "id") is { } id
                && StoreIds.IsValid(id)
                && GetDecimal(option, "amount") is { } amount)
            {
                var description = option.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Object
                    ? GetString(type, "description")
                    : null;
                result.Add(new StoreShippingOption(id, GetString(option, "name") ?? id, amount, description));
            }
        }

        return result;
    }

    private static IReadOnlyList<StorePaymentProvider> ParsePaymentProviders(string body)
    {
        using var document = JsonDocument.Parse(body);
        var result = new List<StorePaymentProvider>();
        if (!document.RootElement.TryGetProperty("payment_providers", out var providers) || providers.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The response has no payment providers array.");
        }

        foreach (var provider in providers.EnumerateArray())
        {
            if (provider.ValueKind == JsonValueKind.Object
                && GetString(provider, "id") is { Length: > 0 and <= StoreIds.MaxLength } id)
            {
                result.Add(new StorePaymentProvider(id));
            }
        }

        return result;
    }

    private static string ParseId(string body, string property)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty(property, out var element)
            && element.ValueKind == JsonValueKind.Object
            && GetString(element, "id") is { } id
            && StoreIds.IsValid(id)
                ? id
                : throw new InvalidDataException("The response has no id.");
    }

    private static CompleteOutcome ParseComplete(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (GetString(root, "type") == "order"
            && root.TryGetProperty("order", out var order)
            && order.ValueKind == JsonValueKind.Object
            && GetString(order, "id") is { } id
            && StoreIds.IsValid(id))
        {
            return new CompleteOutcome(id, null);
        }

        var message = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
            ? GetString(error, "message")
            : null;
        return new CompleteOutcome(null, message ?? "The cart could not be completed.");
    }

    private static StoreOrder ParseOrder(string body)
    {
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("order", out var order) || order.ValueKind != JsonValueKind.Object
            || GetString(order, "id") is not { } id || !StoreIds.IsValid(id))
        {
            throw new InvalidDataException("The response has no order.");
        }

        var items = ParseItems(order);
        var subtotal = GetDecimal(order, "item_subtotal") ?? items.Sum(i => i.LineTotal);
        var shipping = GetDecimal(order, "shipping_total") ?? 0m;
        var tax = GetDecimal(order, "tax_total") ?? 0m;
        var shippingTax = GetDecimal(order, "shipping_tax_total") ?? 0m;
        var shippingSubtotal = GetDecimal(order, "shipping_subtotal") ?? shipping - shippingTax;
        StoreAddress? address = null;
        if (order.TryGetProperty("shipping_address", out var a) && a.ValueKind == JsonValueKind.Object)
        {
            address = new StoreAddress(
                GetString(a, "first_name") ?? string.Empty,
                GetString(a, "last_name") ?? string.Empty,
                GetString(a, "address_1") ?? string.Empty,
                GetString(a, "city") ?? string.Empty,
                GetString(a, "postal_code") ?? string.Empty,
                GetString(a, "country_code") ?? string.Empty,
                GetString(a, "phone"));
        }

        return new StoreOrder(
            id,
            order.TryGetProperty("display_id", out var display) && display.ValueKind is JsonValueKind.Number or JsonValueKind.String
                ? display.ToString()
                : null,
            GetString(order, "email"),
            GetString(order, "currency_code") ?? "eur",
            subtotal,
            shipping,
            tax,
            GetDecimal(order, "total") ?? subtotal + shipping + tax,
            address,
            items,
            shippingSubtotal);
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static decimal? GetDecimal(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
            JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The commerce store URL of this site is not an absolute http(s) URL.")]
    private static partial void LogInvalidStoreUrl(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Commerce store {Store} answered a cart call with HTTP {StatusCode}.")]
    private static partial void LogUnexpectedStatus(ILogger logger, string store, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Commerce store {Store} is unreachable for a cart call ({ExceptionType}): {Reason}")]
    private static partial void LogRequestFailed(ILogger logger, string store, string exceptionType, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Commerce store {Store} returned an unexpected cart response: {Reason}")]
    private static partial void LogBadResponse(ILogger logger, string store, string reason);
}
