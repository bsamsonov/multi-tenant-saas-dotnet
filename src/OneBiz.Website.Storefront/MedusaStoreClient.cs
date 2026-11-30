using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace OneBiz.Website.Storefront;

/// <summary>
/// Typed HTTP client for the read-only part of the Medusa v2 Store API. The store URL and the publishable key
/// are passed per call because each site tenant has its own store.
/// </summary>
public sealed class MedusaStoreClient(HttpClient httpClient, ILogger<MedusaStoreClient> logger)
{
    public const int MaxLimit = 50;
    public const string PublishableKeyHeader = "x-publishable-api-key";

    private const string ProductFields = "id,title,handle,description,thumbnail,*categories,*images,variants.id,variants.title,variants.inventory_quantity,variants.manage_inventory,variants.allow_backorder";

    // Medusa rejects calculated prices without a pricing context, so they are requested only together with a region.
    private const string PriceField = ",variants.calculated_price";

    public async Task<StoreResult<IReadOnlyList<StoreProduct>>> ListProductsAsync(
        StoreConnection connection,
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, MaxLimit);
        return await FetchProductsAsync(connection, limit, handle: null, cancellationToken);
    }

    /// <summary>Returns the first product whose handle matches exactly, or a success with <c>null</c>.</summary>
    public async Task<StoreResult<StoreProduct?>> GetProductAsync(
        StoreConnection connection,
        string handle,
        CancellationToken cancellationToken)
    {
        var result = await FetchProductsAsync(connection, 1, handle, cancellationToken);
        if (!result.IsSuccess)
        {
            return result.Status == StoreResultStatus.NotConfigured
                ? StoreResult.NotConfigured<StoreProduct?>()
                : StoreResult.Unavailable<StoreProduct?>();
        }

        var match = result.Value!.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        return StoreResult.Success<StoreProduct?>(match);
    }

    private async Task<StoreResult<IReadOnlyList<StoreProduct>>> FetchProductsAsync(
        StoreConnection connection,
        int limit,
        string? handle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connection.BaseUrl) || string.IsNullOrWhiteSpace(connection.PublishableKey))
        {
            return StoreResult.NotConfigured<IReadOnlyList<StoreProduct>>();
        }

        if (!Uri.TryCreate(connection.BaseUrl.Trim(), UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            LogInvalidStoreUrl(logger);
            return StoreResult.Unavailable<IReadOnlyList<StoreProduct>>();
        }

        try
        {
            var regionBody = await SendAsync(baseUri, "store/regions?limit=1", connection.PublishableKey, cancellationToken);
            if (regionBody is null)
            {
                return StoreResult.Unavailable<IReadOnlyList<StoreProduct>>();
            }

            var regionId = ParseFirstRegionId(regionBody);

            var fields = regionId is null ? ProductFields : ProductFields + PriceField;
            var query = $"limit={limit}&fields={Uri.EscapeDataString(fields)}";
            if (regionId is not null)
            {
                query += $"&region_id={Uri.EscapeDataString(regionId)}";
            }

            if (handle is not null)
            {
                query += $"&handle={Uri.EscapeDataString(handle)}";
            }

            var productsBody = await SendAsync(baseUri, "store/products?" + query, connection.PublishableKey, cancellationToken);
            if (productsBody is null)
            {
                return StoreResult.Unavailable<IReadOnlyList<StoreProduct>>();
            }

            return StoreResult.Success<IReadOnlyList<StoreProduct>>(ParseProducts(productsBody));
        }
        catch (JsonException ex)
        {
            LogBadResponse(logger, baseUri.Authority, ex.Message);
            return StoreResult.Unavailable<IReadOnlyList<StoreProduct>>();
        }
        catch (InvalidDataException ex)
        {
            LogBadResponse(logger, baseUri.Authority, ex.Message);
            return StoreResult.Unavailable<IReadOnlyList<StoreProduct>>();
        }
    }

    // Returns the response body, or null after logging a failure (network error, timeout or non-2xx).
    private async Task<string?> SendAsync(Uri baseUri, string pathAndQuery, string publishableKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(WithTrailingSlash(baseUri), pathAndQuery));
        request.Headers.TryAddWithoutValidation(PublishableKeyHeader, publishableKey.Trim());
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogUnexpectedStatus(logger, baseUri.Authority, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            LogRequestFailed(logger, baseUri.Authority, ex.GetType().Name, ex.Message);
            return null;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogRequestFailed(logger, baseUri.Authority, ex.GetType().Name, "The request timed out.");
            return null;
        }
    }

    // A base URL with a path (a store behind a path prefix) keeps that path.
    private static Uri WithTrailingSlash(Uri uri) =>
        uri.AbsolutePath.EndsWith('/') ? uri : new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;

    private static string? ParseFirstRegionId(string body)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("regions", out var regions) || regions.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The regions response has no regions array.");
        }

        foreach (var region in regions.EnumerateArray())
        {
            if (region.ValueKind == JsonValueKind.Object
                && region.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(id.GetString()))
            {
                return id.GetString();
            }

            break;
        }

        return null;
    }

    private static List<StoreProduct> ParseProducts(string body)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The products response has no products array.");
        }

        var result = new List<StoreProduct>();
        foreach (var element in products.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = GetString(element, "id");
            var handle = GetString(element, "handle");
            var title = GetString(element, "title");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(handle) || string.IsNullOrEmpty(title))
            {
                continue;
            }

            result.Add(new StoreProduct(
                id,
                handle,
                title,
                GetString(element, "description") is { Length: > 0 } description ? description : null,
                GetAbsoluteHttpUrl(element, "thumbnail"),
                GetLowestPrice(element))
            {
                Variants = ParseVariants(element),
                Categories = ParseCategories(element),
                ImageUrls = ParseImageUrls(element),
            });
        }

        return result;
    }

    private static List<StoreVariant> ParseVariants(JsonElement product)
    {
        var result = new List<StoreVariant>();
        if (!product.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var variant in variants.EnumerateArray())
        {
            if (variant.ValueKind != JsonValueKind.Object || GetString(variant, "id") is not { Length: > 0 } id || !StoreIds.IsValid(id))
            {
                continue;
            }

            bool? inStock = null;
            if (variant.TryGetProperty("inventory_quantity", out var quantity) && quantity.ValueKind == JsonValueKind.Number && quantity.TryGetInt64(out var count))
            {
                var backorder = variant.TryGetProperty("allow_backorder", out var allow) && allow.ValueKind == JsonValueKind.True;
                var managed = !variant.TryGetProperty("manage_inventory", out var manage) || manage.ValueKind != JsonValueKind.False;
                inStock = !managed || backorder || count > 0;
            }

            result.Add(new StoreVariant(id, GetString(variant, "title") ?? string.Empty, GetVariantPrice(variant), inStock));
        }

        // Cheapest first: the preselected option is then the one whose price the page shows. The sort is stable.
        return [.. result.OrderBy(v => v.Price is null).ThenBy(v => v.Price?.Amount)];
    }

    private static List<StoreCategory> ParseCategories(JsonElement product)
    {
        var result = new List<StoreCategory>();
        if (!product.TryGetProperty("categories", out var categories) || categories.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var category in categories.EnumerateArray())
        {
            if (category.ValueKind == JsonValueKind.Object
                && GetString(category, "name") is { Length: > 0 } name
                && GetString(category, "handle") is { } handle
                && StorefrontHandles.IsValid(handle)
                && result.All(c => c.Handle != handle))
            {
                result.Add(new StoreCategory(name, handle));
            }
        }

        return result;
    }

    private static List<string> ParseImageUrls(JsonElement product)
    {
        var result = new List<string>();
        if (!product.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var image in images.EnumerateArray())
        {
            if (image.ValueKind == JsonValueKind.Object && GetAbsoluteHttpUrl(image, "url") is { } url)
            {
                result.Add(url);
            }
        }

        return result;
    }

    private static Price? GetVariantPrice(JsonElement variant) =>
        variant.TryGetProperty("calculated_price", out var calculated)
        && calculated.ValueKind == JsonValueKind.Object
        && calculated.TryGetProperty("calculated_amount", out var amountElement)
        && amountElement.ValueKind == JsonValueKind.Number
        && amountElement.TryGetDecimal(out var amount)
        && GetString(calculated, "currency_code") is { Length: > 0 } currency
            ? new Price(amount, currency)
            : null;

    private static Price? GetLowestPrice(JsonElement product)
    {
        if (!product.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        Price? lowest = null;
        foreach (var variant in variants.EnumerateArray())
        {
            if (variant.ValueKind != JsonValueKind.Object
                || !variant.TryGetProperty("calculated_price", out var calculated)
                || calculated.ValueKind != JsonValueKind.Object
                || !calculated.TryGetProperty("calculated_amount", out var amountElement)
                || amountElement.ValueKind != JsonValueKind.Number
                || !amountElement.TryGetDecimal(out var amount)
                || GetString(calculated, "currency_code") is not { Length: > 0 } currency)
            {
                continue;
            }

            if (lowest is null || amount < lowest.Amount)
            {
                lowest = new Price(amount, currency);
            }
        }

        return lowest;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? GetAbsoluteHttpUrl(JsonElement element, string name)
    {
        var value = GetString(element, name);
        return value is not null
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? value
            : null;
    }

    private static void LogInvalidStoreUrl(ILogger logger) => InvalidStoreUrlMessage(logger, null);

    private static void LogUnexpectedStatus(ILogger logger, string store, int statusCode) =>
        UnexpectedStatusMessage(logger, store, statusCode, null);

    private static void LogRequestFailed(ILogger logger, string store, string exceptionType, string reason) =>
        RequestFailedMessage(logger, store, exceptionType, reason, null);

    private static void LogBadResponse(ILogger logger, string store, string reason) =>
        BadResponseMessage(logger, store, reason, null);

    private static readonly Action<ILogger, Exception?> InvalidStoreUrlMessage = LoggerMessage.Define(
        LogLevel.Warning,
        new EventId(1, nameof(LogInvalidStoreUrl)),
        "The commerce store URL of this site is not an absolute http(s) URL.");

    private static readonly Action<ILogger, string, int, Exception?> UnexpectedStatusMessage =
        LoggerMessage.Define<string, int>(
            LogLevel.Warning,
            new EventId(2, nameof(LogUnexpectedStatus)),
            "Commerce store {Store} answered with HTTP {StatusCode}.");

    private static readonly Action<ILogger, string, string, string, Exception?> RequestFailedMessage =
        LoggerMessage.Define<string, string, string>(
            LogLevel.Warning,
            new EventId(3, nameof(LogRequestFailed)),
            "Commerce store {Store} is unreachable ({ExceptionType}): {Reason}");

    private static readonly Action<ILogger, string, string, Exception?> BadResponseMessage =
        LoggerMessage.Define<string, string>(
            LogLevel.Warning,
            new EventId(4, nameof(LogBadResponse)),
            "Commerce store {Store} returned an unexpected response: {Reason}");
}
