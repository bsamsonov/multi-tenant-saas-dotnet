using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OneBiz.Website.Storefront.ViewModels;

namespace OneBiz.Website.Storefront.Controllers;

[ShopNoStore]
public sealed class CartController(CartService cart) : Controller
{
    [AllowAnonymous]
    [HttpGet("cart")]
    public async Task<IActionResult> Index([FromQuery(Name = CartMessages.QueryName)] string? m, CancellationToken cancellationToken)
    {
        var load = await cart.LoadAsync(cancellationToken);
        switch (load.Status)
        {
            case CartLoadStatus.NotConfigured:
                return NotFound();
            case CartLoadStatus.Unavailable:
                return Unavailable();
            case CartLoadStatus.Recovered:
                return ToConfirmation();
            default:
                return View("Index", new CartPageViewModel { Cart = load.Cart, Message = CartMessages.Resolve(m) });
        }
    }

    [AllowAnonymous]
    [HttpPost("cart/items")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Add([FromForm] string? variantId, [FromForm] string? quantity, CancellationToken cancellationToken)
    {
        if (!TryQuantity(quantity, out var count) || variantId is null)
        {
            return Back(CartMessages.Invalid);
        }

        var change = await cart.AddAsync(variantId, count, cancellationToken);
        return Respond(change, CartMessages.Added);
    }

    [AllowAnonymous]
    [HttpPost("cart/items/{id}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Update(string id, [FromForm] string? quantity, CancellationToken cancellationToken)
    {
        if (!TryQuantity(quantity, out var count))
        {
            return Back(CartMessages.Invalid);
        }

        var change = await cart.SetQuantityAsync(id, count, cancellationToken);
        return Respond(change, count == 0 ? CartMessages.Removed : CartMessages.Updated);
    }

    [AllowAnonymous]
    [HttpPost("cart/items/{id}/remove")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Remove(string id, CancellationToken cancellationToken)
    {
        var change = await cart.SetQuantityAsync(id, 0, cancellationToken);
        return Respond(change, CartMessages.Removed);
    }

    private static bool TryQuantity(string? text, out int quantity) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out quantity) && quantity is >= 0 and <= CartService.MaxQuantity;

    private IActionResult Respond(CartChange change, string successCode) => change switch
    {
        CartChange.NotConfigured => NotFound(),
        CartChange.Unavailable => Unavailable(),
        CartChange.Recovered => ToConfirmation(),
        _ => Back(CartMessages.CodeFor(change, successCode)),
    };

    // POST-redirect-GET: 303 sends the browser to the cart with a GET.
    private EmptyResult Back(string code)
    {
        Response.StatusCode = StatusCodes.Status303SeeOther;
        Response.Headers.Location = Url.Content("~/cart") + "?" + CartMessages.QueryName + "=" + code;
        return new EmptyResult();
    }

    // The cart was completed earlier (its answer was lost): the visitor goes to the order, nothing is added or changed.
    private EmptyResult ToConfirmation()
    {
        Response.StatusCode = StatusCodes.Status303SeeOther;
        Response.Headers.Location = Url.Content("~/checkout/confirmation");
        return new EmptyResult();
    }

    private ViewResult Unavailable()
    {
        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return View("Unavailable", new StoreMessageViewModel { Message = StorefrontTexts.Unavailable });
    }
}
