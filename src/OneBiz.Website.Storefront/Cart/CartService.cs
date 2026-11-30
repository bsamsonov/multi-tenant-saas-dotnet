namespace OneBiz.Website.Storefront;

public enum CartLoadStatus
{
    NotConfigured,
    Unavailable,

    /// <summary>No cart: no cookie, an unreadable cookie, or a cart that is gone or already completed (the cookies are cleared).</summary>
    Empty,

    Loaded,
}

public sealed record CartLoad(CartLoadStatus Status, StoreCart? Cart = null);

public enum CartChange
{
    Done,
    NotConfigured,
    Unavailable,
    OutOfStock,
    Invalid,
}

/// <summary>
/// Reads and changes the visitor's cart. The cart id lives in the protected cookie only; the cart itself is read from the
/// store on every request that needs it and is never cached.
/// </summary>
public sealed class CartService(StorefrontCatalog catalog, MedusaCartClient client, ShopCookies cookies)
{
    public const int MaxQuantity = 99;

    public Task<StoreConnection?> GetConnectionAsync() => catalog.GetConnectionAsync();

    /// <param name="keepCompleted">
    /// When true a completed cart is returned as it is (checkout needs it to find the order of a double submit); otherwise it is
    /// forgotten like a missing cart.
    /// </param>
    public async Task<CartLoad> LoadAsync(CancellationToken cancellationToken, bool keepCompleted = false)
    {
        var connection = await catalog.GetConnectionAsync();
        if (connection is null)
        {
            return new CartLoad(CartLoadStatus.NotConfigured);
        }

        var id = cookies.ReadCartId();
        if (id is null)
        {
            return new CartLoad(CartLoadStatus.Empty);
        }

        var result = await client.GetCartAsync(connection, id, cancellationToken);
        switch (result.Status)
        {
            case CartCallStatus.Success when !result.Value!.Completed:
                cookies.SetCart(result.Value);
                return new CartLoad(CartLoadStatus.Loaded, result.Value);
            case CartCallStatus.Success when keepCompleted:
                return new CartLoad(CartLoadStatus.Loaded, result.Value);
            case CartCallStatus.Success:
            case CartCallStatus.NotFound:
            case CartCallStatus.Rejected:
                cookies.ClearCart();
                return new CartLoad(CartLoadStatus.Empty);
            default:
                return new CartLoad(CartLoadStatus.Unavailable);
        }
    }

    public async Task<CartChange> AddAsync(string variantId, int quantity, CancellationToken cancellationToken)
    {
        if (!StoreIds.IsValid(variantId) || quantity is < 1 or > MaxQuantity)
        {
            return CartChange.Invalid;
        }

        var connection = await catalog.GetConnectionAsync();
        if (connection is null)
        {
            return CartChange.NotConfigured;
        }

        var id = cookies.ReadCartId();
        if (id is not null)
        {
            var added = await client.AddItemAsync(connection, id, variantId, quantity, cancellationToken);
            if (added.Status is CartCallStatus.NotFound or CartCallStatus.Rejected)
            {
                // The cart may be gone or completed: when it is, start a new one; otherwise the variant itself was refused.
                var state = await LoadAsync(cancellationToken);
                if (state.Status == CartLoadStatus.Loaded)
                {
                    return added.Status == CartCallStatus.NotFound ? CartChange.Invalid : Map(added);
                }

                if (state.Status == CartLoadStatus.Unavailable)
                {
                    return CartChange.Unavailable;
                }

            }
            else
            {
                return Map(added);
            }
        }

        var region = await client.GetRegionAsync(connection, cancellationToken);
        if (!region.IsSuccess)
        {
            return region.Status == CartCallStatus.NotConfigured ? CartChange.NotConfigured : CartChange.Unavailable;
        }

        var created = await client.CreateCartAsync(connection, region.Value!.Id, cancellationToken);
        if (!created.IsSuccess)
        {
            return Map(created);
        }

        var first = await client.AddItemAsync(connection, created.Value!.Id, variantId, quantity, cancellationToken);
        if (!first.IsSuccess)
        {
            // The empty cart is remembered so that a retry does not create another one.
            cookies.SetCart(created.Value);
        }

        return Map(first);
    }

    public async Task<CartChange> SetQuantityAsync(string itemId, int quantity, CancellationToken cancellationToken)
    {
        if (!StoreIds.IsValid(itemId) || quantity is < 0 or > MaxQuantity)
        {
            return CartChange.Invalid;
        }

        var connection = await catalog.GetConnectionAsync();
        if (connection is null)
        {
            return CartChange.NotConfigured;
        }

        var id = cookies.ReadCartId();
        if (id is null)
        {
            return CartChange.Invalid;
        }

        var result = quantity == 0
            ? await client.RemoveItemAsync(connection, id, itemId, cancellationToken)
            : await client.UpdateItemAsync(connection, id, itemId, quantity, cancellationToken);
        if (result.Status == CartCallStatus.NotFound)
        {
            // Either the cart or the line is gone: reload to find out (a gone cart clears the cookies).
            var state = await LoadAsync(cancellationToken);
            return state.Status == CartLoadStatus.Unavailable ? CartChange.Unavailable : CartChange.Invalid;
        }

        return Map(result);
    }

    private CartChange Map(CartCall<StoreCart> result)
    {
        switch (result.Status)
        {
            case CartCallStatus.Success:
                cookies.SetCart(result.Value!);
                return CartChange.Done;
            case CartCallStatus.NotConfigured:
                return CartChange.NotConfigured;
            case CartCallStatus.InsufficientInventory:
                return CartChange.OutOfStock;
            case CartCallStatus.Unavailable:
                return CartChange.Unavailable;
            default:
                return CartChange.Invalid;
        }
    }
}
