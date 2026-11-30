namespace OneBiz.Website.Storefront;

public sealed record StoreCartItem(
    string Id,
    string ProductTitle,
    string? ProductHandle,
    string? VariantTitle,
    string? ThumbnailUrl,
    decimal UnitPrice,
    int Quantity)
{
    /// <summary>The store returns no line totals for a cart item, so the line is computed.</summary>
    public decimal LineTotal => UnitPrice * Quantity;
}

/// <param name="ShippingOptionId">The option of the cart's shipping method, when the cart has one and the store was asked for it.</param>
public sealed record StoreCart(
    string Id,
    string? RegionId,
    string CurrencyCode,
    decimal ItemSubtotal,
    decimal ShippingTotal,
    decimal TaxTotal,
    decimal Total,
    bool Completed,
    string? PaymentCollectionId,
    string? Email,
    IReadOnlyList<StoreCartItem> Items,
    string? ShippingOptionId = null,
    decimal ShippingSubtotal = 0m,
    decimal ShippingTaxTotal = 0m)
{
    /// <summary>What the discounts took off: the rest that makes subtotal, delivery and tax add up to the total.</summary>
    public decimal DiscountTotal => SummaryMath.Discount(ItemSubtotal, ShippingSubtotal, TaxTotal, Total);

    public int ItemCount => Items.Sum(i => i.Quantity);

    public Price Money(decimal amount) => new(amount, CurrencyCode);
}

public sealed record StoreCountry(string Code, string Name);

public sealed record StoreRegion(string Id, string CurrencyCode, IReadOnlyList<StoreCountry> Countries);

public sealed record StoreShippingOption(string Id, string Name, decimal Amount, string? Description);

public sealed record StorePaymentProvider(string Id);

public sealed record StoreAddress(
    string FirstName,
    string LastName,
    string Address1,
    string City,
    string PostalCode,
    string CountryCode,
    string? Phone);

public sealed record StoreOrder(
    string Id,
    string? DisplayId,
    string? Email,
    string CurrencyCode,
    decimal ItemSubtotal,
    decimal ShippingTotal,
    decimal TaxTotal,
    decimal Total,
    StoreAddress? ShippingAddress,
    IReadOnlyList<StoreCartItem> Items,
    decimal ShippingSubtotal = 0m)
{
    /// <summary>What the discounts took off: the rest that makes subtotal, delivery and tax add up to the total.</summary>
    public decimal DiscountTotal => SummaryMath.Discount(ItemSubtotal, ShippingSubtotal, TaxTotal, Total);

    public Price Money(decimal amount) => new(amount, CurrencyCode);
}

public static class SummaryMath
{
    /// <summary>The discount row of a summary: what is left between the tax-exclusive rows and the total, when positive.</summary>
    public static decimal Discount(decimal itemSubtotal, decimal delivery, decimal tax, decimal total)
    {
        var rest = itemSubtotal + delivery + tax - total;
        return rest > 0.005m ? rest : 0m;
    }
}

/// <summary>What the cart or checkout needs to send when it sets the contact details and addresses of a cart.</summary>
public sealed record CheckoutDetails(string Email, StoreAddress Address);

public enum CartCallStatus
{
    Success,
    NotConfigured,

    /// <summary>Network error, timeout, 5xx or an unreadable answer. For a write the outcome is unknown.</summary>
    Unavailable,

    /// <summary>The store answered 404: the cart or the entity does not exist (for this store).</summary>
    NotFound,

    /// <summary>400 <c>insufficient_inventory</c>.</summary>
    InsufficientInventory,

    /// <summary>Another 4xx: the store refused the input (for example a country outside the region).</summary>
    Rejected,
}

public sealed record CartCall<T>(CartCallStatus Status, T? Value = default, string? ErrorMessage = null)
{
    public bool IsSuccess => Status == CartCallStatus.Success;

    public CartCall<TOther> As<TOther>() => new(Status, default, ErrorMessage);
}

/// <summary>The outcome of completing a cart: an order, or the store's reason why the cart could not be completed.</summary>
public sealed record CompleteOutcome(string? OrderId, string? FailureMessage);
