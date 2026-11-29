using System.Globalization;

namespace OneBiz.Website.Storefront;

/// <summary>A price in major currency units (for example 6.00 EUR), as returned by the Medusa Store API.</summary>
public sealed record Price(decimal Amount, string CurrencyCode)
{
    /// <summary>Invariant display text such as "6.00 EUR".</summary>
    public string Format() =>
        string.Create(CultureInfo.InvariantCulture, $"{Amount:0.00} {CurrencyCode.ToUpperInvariant()}");
}

public sealed record StoreProduct(
    string Id,
    string Handle,
    string Title,
    string? Description,
    string? ThumbnailUrl,
    Price? Price);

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
