using System.Globalization;

namespace OneBiz.Website.Storefront;

/// <summary>A price in major currency units (for example 6.00 EUR), as returned by the Medusa Store API.</summary>
public sealed record Price(decimal Amount, string CurrencyCode)
{
    /// <summary>Invariant display text such as "6.00 EUR".</summary>
    public string Format() =>
        string.Create(CultureInfo.InvariantCulture, $"{Amount:0.00} {CurrencyCode.ToUpperInvariant()}");

    /// <summary>Invariant display text such as "€6.00" for the currencies with a well-known symbol, otherwise "6.00 USD".</summary>
    public string FormatShort() =>
        CurrencyCode.ToUpperInvariant() switch
        {
            "EUR" => string.Create(CultureInfo.InvariantCulture, $"€{Amount:0.00}"),
            "USD" => string.Create(CultureInfo.InvariantCulture, $"${Amount:0.00}"),
            "GBP" => string.Create(CultureInfo.InvariantCulture, $"£{Amount:0.00}"),
            _ => Format(),
        };
}

public sealed record StoreProduct(
    string Id,
    string Handle,
    string Title,
    string? Description,
    string? ThumbnailUrl,
    Price? Price)
{
    public IReadOnlyList<StoreVariant> Variants { get; init; } = [];

    public IReadOnlyList<StoreCategory> Categories { get; init; } = [];

    public IReadOnlyList<string> ImageUrls { get; init; } = [];

    /// <summary>The thumbnail, or the first image when the product has no thumbnail.</summary>
    public string? PhotoUrl => ThumbnailUrl ?? (ImageUrls.Count > 0 ? ImageUrls[0] : null);

    // The lists compare by content, so two products read from the same data are equal.
    public bool Equals(StoreProduct? other) =>
        other is not null
        && Id == other.Id
        && Handle == other.Handle
        && Title == other.Title
        && Description == other.Description
        && ThumbnailUrl == other.ThumbnailUrl
        && Equals(Price, other.Price)
        && Variants.SequenceEqual(other.Variants)
        && Categories.SequenceEqual(other.Categories)
        && ImageUrls.SequenceEqual(other.ImageUrls);

    public override int GetHashCode() => HashCode.Combine(Id, Handle, Title, Description, ThumbnailUrl, Price);
}

/// <summary>One purchasable variant. <see cref="InStock"/> is null when the store API does not say.</summary>
public sealed record StoreVariant(string Id, string Title, Price? Price, bool? InStock);

public sealed record StoreCategory(string Name, string Handle);

public enum StoreResultStatus
{
    Success,
    NotConfigured,
    Unavailable,
}

/// <summary>Outcome of a store call. Failures never throw to the page: they are a status.</summary>
public sealed class StoreResult<T>
{
    public StoreResult(StoreResultStatus status, T? value)
    {
        Status = status;
        Value = value;
    }

    public StoreResultStatus Status { get; }

    public T? Value { get; }

    public bool IsSuccess => Status == StoreResultStatus.Success;
}

/// <summary>Factories for <see cref="StoreResult{T}"/>.</summary>
public static class StoreResult
{
    public static StoreResult<T> Success<T>(T value) => new(StoreResultStatus.Success, value);

    public static StoreResult<T> NotConfigured<T>() => new(StoreResultStatus.NotConfigured, default);

    public static StoreResult<T> Unavailable<T>() => new(StoreResultStatus.Unavailable, default);
}

/// <summary>Store base URL (service-discovery name or absolute URL) and publishable key of one site.</summary>
public sealed record StoreConnection(string BaseUrl, string PublishableKey);
