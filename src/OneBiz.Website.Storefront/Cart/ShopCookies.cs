using System.Globalization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using OrchardCore.Environment.Shell;

namespace OneBiz.Website.Storefront;

/// <summary>
/// The three cookies of the shop: <c>__Host-onebiz-shop-cart</c> (the protected cart id), <c>__Host-onebiz-shop-count</c> (digits,
/// display only, so the header counter costs no store call) and <c>__Host-onebiz-shop-order</c> (the protected id of the order just
/// placed, valid for one hour). All are HttpOnly, Secure, SameSite=Lax, Path=/ without Domain, and carry the <c>__Host-</c> prefix,
/// so a browser refuses to store them from a sibling site of the same parent domain and a planted cookie of another name is ignored. The protectors are the tenant's own, with a purpose per cookie, so
/// another site's cookie value does not unprotect here. None of these names starts with <c>.AspNetCore.</c> (the gateway strips
/// those), and the antiforgery cookie of a tenant has a different name.
/// </summary>
public sealed class ShopCookies
{
    public const string CartCookie = "__Host-onebiz-shop-cart";
    public const string CartCountCookie = "__Host-onebiz-shop-count";
    public const string OrderCookie = "__Host-onebiz-shop-order";
    public const int MaxCount = 9999;

    public static readonly TimeSpan CartLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan OrderLifetime = TimeSpan.FromHours(1);

    private readonly IHttpContextAccessor _accessor;
    private readonly IDataProtector _cartProtector;
    private readonly IDataProtector _orderProtector;

    public ShopCookies(IHttpContextAccessor accessor, IDataProtectionProvider provider, ShellSettings shellSettings)
    {
        _accessor = accessor;
        _cartProtector = provider.CreateProtector("OneBiz.Storefront.Cart", shellSettings.Name);
        _orderProtector = provider.CreateProtector("OneBiz.Storefront.Order", shellSettings.Name);
    }

    private HttpContext Context => _accessor.HttpContext ?? throw new InvalidOperationException("No HTTP context.");

    /// <summary>The cart id of the request, or null when there is no cookie, it cannot be unprotected or its content is not a cart id.</summary>
    public string? ReadCartId()
    {
        var value = Context.Request.Cookies[CartCookie];
        if (string.IsNullOrEmpty(value) || value.Length > 1024)
        {
            return null;
        }

        try
        {
            var id = _cartProtector.Unprotect(value);
            return StoreIds.IsCartId(id) ? id : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Remembers the cart and rewrites the display counter from it.</summary>
    public void SetCart(StoreCart cart)
    {
        Context.Response.Cookies.Append(CartCookie, _cartProtector.Protect(cart.Id), Options(CartLifetime));
        SetCount(cart.ItemCount);
    }

    public void SetCount(int count) =>
        Context.Response.Cookies.Append(
            CartCountCookie,
            Math.Clamp(count, 0, MaxCount).ToString(CultureInfo.InvariantCulture),
            Options(CartLifetime));

    public void ClearCart()
    {
        Context.Response.Cookies.Delete(CartCookie, DeleteOptions());
        Context.Response.Cookies.Delete(CartCountCookie, DeleteOptions());
    }

    public string? ReadOrderId()
    {
        var value = Context.Request.Cookies[OrderCookie];
        if (string.IsNullOrEmpty(value) || value.Length > 1024)
        {
            return null;
        }

        try
        {
            var id = TimeLimited(_orderProtector).Unprotect(value);
            return StoreIds.IsValid(id) ? id : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    public void SetOrder(string orderId) =>
        Context.Response.Cookies.Append(OrderCookie, TimeLimited(_orderProtector).Protect(orderId, OrderLifetime), Options(OrderLifetime));

    public void ClearOrder() => Context.Response.Cookies.Delete(OrderCookie, DeleteOptions());

    /// <summary>The counter for the header: digits only, 0 when absent or malformed.</summary>
    public static int ReadCount(HttpRequest request)
    {
        var value = request.Cookies[CartCountCookie];
        return value is { Length: > 0 and <= 4 }
            && value.All(char.IsAsciiDigit)
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                ? count
                : 0;
    }

    private static ITimeLimitedDataProtector TimeLimited(IDataProtector protector) => protector.ToTimeLimitedDataProtector();

    private static CookieOptions Options(TimeSpan lifetime) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = lifetime,
        IsEssential = true,
    };

    private static CookieOptions DeleteOptions() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        IsEssential = true,
    };
}
