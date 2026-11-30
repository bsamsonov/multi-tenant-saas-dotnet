using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using OneBiz.Website.Storefront.ViewModels;

namespace OneBiz.Website.Storefront.Controllers;

/// <summary>
/// One-page checkout without JavaScript. The POST runs the store steps in order (details, delivery option, payment, complete)
/// and redisplays the form with a generic message when a step fails; nothing is charged before the last step. The cart cookie is
/// kept until the order exists, so a retry after an ambiguous failure completes the same cart again and Medusa returns the same
/// order.
/// </summary>
[ShopNoStore]
public sealed class CheckoutController(CartService cartService, MedusaCartClient client, ShopCookies cookies) : Controller
{
    public const string PayOnDeliveryProvider = "pp_system_default";

    private const string StepFailed = "We could not finish your order yet. Please try again in a moment: the same basket is never ordered twice.";
    private const string NotConfirmed = "We could not confirm your order yet. Please do not order again: press Place order once more to check.";
    private const string NotConfirmedLink = "We could not confirm your order yet. Please do not order again: use the button below to check.";
    private const string NoOptionsForAddress = "We have no delivery option for this address. Please check the country or try another address.";
    private const string DetailsRejected = "The store did not accept these details. Please check the address and country.";
    private const string TotalChanged = "The total has changed. Please review it and place your order again.";
    private const string NoPayment = "No payment method is available right now. Please try again later.";

    [AllowAnonymous]
    [HttpGet("checkout")]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var load = await cartService.LoadAsync(cancellationToken, keepCompleted: true);
        switch (load.Status)
        {
            case CartLoadStatus.NotConfigured:
                return NotFound();
            case CartLoadStatus.Unavailable:
                return Unavailable();
            case CartLoadStatus.Empty:
                return RedirectToCart();
        }

        var cart = load.Cart!;
        var connection = (await cartService.GetConnectionAsync())!;
        if (cart.Completed)
        {
            // The order exists (for example a completion whose answer was lost): completing again returns it.
            return await CompleteAsync(connection, cart, null, cancellationToken);
        }

        if (cart.Items.Count == 0)
        {
            return RedirectToCart();
        }

        return await RenderAsync(connection, cart, new CheckoutForm { Email = cart.Email }, null, null, cancellationToken);
    }

    [AllowAnonymous]
    [HttpPost("checkout")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Place([FromForm] CheckoutForm form, CancellationToken cancellationToken)
    {
        var connection = await cartService.GetConnectionAsync();
        if (connection is null)
        {
            return NotFound();
        }

        var load = await cartService.LoadAsync(cancellationToken, keepCompleted: true);
        if (load.Status == CartLoadStatus.Unavailable)
        {
            return Unavailable();
        }

        if (load.Status != CartLoadStatus.Loaded)
        {
            // A second submit after success has no cart any more but has the order cookie.
            return cookies.ReadOrderId() is not null ? RedirectToConfirmation() : RedirectToCart(CartMessages.Gone);
        }

        var cart = load.Cart!;
        if (cart.Completed)
        {
            // The same form was posted twice: completing again returns the order that exists.
            return await CompleteAsync(connection, cart, null, cancellationToken);
        }

        if (cart.Items.Count == 0)
        {
            return RedirectToCart();
        }

        Normalize(form);
        var errors = FieldErrors(ModelState);
        var region = await client.GetRegionAsync(connection, cancellationToken);
        if (!region.IsSuccess)
        {
            return Unavailable();
        }

        if (form.CountryCode is not null && region.Value!.Countries.All(c => c.Code != form.CountryCode))
        {
            errors[nameof(CheckoutForm.CountryCode)] = "We do not deliver to that country.";
        }

        if (errors.Count > 0)
        {
            return await RenderAsync(connection, cart, form, errors, null, cancellationToken, StatusCodes.Status422UnprocessableEntity);
        }

        // Step 1: contact details and addresses.
        var details = new CheckoutDetails(
            form.Email!,
            new StoreAddress(form.FirstName!, form.LastName!, form.Address1!, form.City!, form.PostalCode!, form.CountryCode!, form.Phone));
        var updated = await client.UpdateCartAsync(connection, cart.Id, details, cancellationToken);
        if (updated.Status is CartCallStatus.NotFound or CartCallStatus.Rejected or CartCallStatus.Unavailable
            && await TryFinishCompletedAsync(connection, cart.Id, cancellationToken) is { } finished)
        {
            return finished;
        }

        switch (updated.Status)
        {
            case CartCallStatus.NotFound:
                cookies.ClearCart();
                return RedirectToCart(CartMessages.Gone);
            case CartCallStatus.Success:
                break;
            case CartCallStatus.InsufficientInventory:
                return RedirectToCart(CartMessages.OutOfStock);
            default:
                return await RenderAsync(
                    connection,
                    cart,
                    form,
                    null,
                    updated.Status == CartCallStatus.Rejected ? DetailsRejected : StepFailed,
                    cancellationToken,
                    updated.Status == CartCallStatus.Rejected ? StatusCodes.Status422UnprocessableEntity : StatusCodes.Status503ServiceUnavailable);
        }

        // Step 2: the options depend on the address, so they are listed again now that it is saved.
        var options = await client.GetShippingOptionsAsync(connection, cart.Id, cancellationToken);
        if (!options.IsSuccess)
        {
            return await FailedStepAsync(connection, cart, form, options.Status, cancellationToken);
        }

        var chosen = options.Value!.FirstOrDefault(o => string.Equals(o.Id, form.ShippingOptionId, StringComparison.Ordinal));
        if (chosen is null)
        {
            // The address is saved by now. Without any option the visitor can change the address (country) and submit again; with
            // options the form comes back to choose one.
            errors[nameof(CheckoutForm.ShippingOptionId)] = options.Value!.Count == 0
                ? NoOptionsForAddress
                : string.IsNullOrEmpty(form.ShippingOptionId)
                    ? "Choose a delivery option."
                    : "That delivery option is not available for your address. Please choose another.";
            return await RenderAsync(connection, updated.Value!, form, errors, null, cancellationToken, StatusCodes.Status422UnprocessableEntity);
        }

        // Step 3: the delivery option, then the cart as the store now prices it.
        var withShipping = await client.AddShippingMethodAsync(connection, cart.Id, chosen.Id, cancellationToken);
        if (!withShipping.IsSuccess)
        {
            return await FailedStepAsync(connection, cart, form, withShipping.Status, cancellationToken);
        }

        var fresh = await client.GetCartAsync(connection, cart.Id, cancellationToken);
        if (!fresh.IsSuccess)
        {
            return await FailedStepAsync(connection, cart, form, fresh.Status, cancellationToken);
        }

        var current = fresh.Value!;
        if (!MatchesSeenTotal(form, current, options.Value!, chosen))
        {
            form.ExpectedTotal = null;
            return await RenderAsync(connection, current, form, null, TotalChanged, cancellationToken, StatusCodes.Status409Conflict);
        }

        // Step 4: payment. Only what the store offers can be chosen.
        var providers = await client.GetPaymentProvidersAsync(connection, current.RegionId ?? region.Value!.Id, cancellationToken);
        if (!providers.IsSuccess)
        {
            return await FailedStepAsync(connection, current, form, providers.Status, cancellationToken);
        }

        if (providers.Value!.All(p => !string.Equals(p.Id, form.PaymentProviderId, StringComparison.Ordinal)))
        {
            errors[nameof(CheckoutForm.PaymentProviderId)] = "That payment method is not available. Please choose another.";
            return await RenderAsync(connection, current, form, errors, null, cancellationToken, StatusCodes.Status422UnprocessableEntity);
        }

        var session = await client.StartPaymentSessionAsync(connection, current, form.PaymentProviderId!, cancellationToken);
        if (!session.IsSuccess)
        {
            return await FailedStepAsync(connection, current, form, session.Status, cancellationToken);
        }

        // Step 5: place the order.
        return await CompleteAsync(connection, current, form, cancellationToken);
    }

    [AllowAnonymous]
    [HttpGet("checkout/confirmation")]
    public async Task<IActionResult> Confirmation(CancellationToken cancellationToken)
    {
        var orderId = cookies.ReadOrderId();
        if (orderId is null)
        {
            return Redirect(Url.Content("~/"));
        }

        var connection = await cartService.GetConnectionAsync();
        if (connection is null)
        {
            return NotFound();
        }

        var order = await client.GetOrderAsync(connection, orderId, cancellationToken);
        switch (order.Status)
        {
            case CartCallStatus.Success:
                return View("Confirmation", new ConfirmationViewModel { Order = order.Value! });
            case CartCallStatus.NotFound:
            case CartCallStatus.Rejected:
                cookies.ClearOrder();
                return Redirect(Url.Content("~/"));
            default:
                return Unavailable();
        }
    }

    private async Task<IActionResult> CompleteAsync(
        StoreConnection connection, StoreCart cart, CheckoutForm? form, CancellationToken cancellationToken)
    {
        var completed = await client.CompleteAsync(connection, cart.Id, cancellationToken);
        if (completed.Status == CartCallStatus.Success && completed.Value!.OrderId is { } orderId)
        {
            cookies.ClearCart();
            cookies.SetOrder(orderId);
            return RedirectToConfirmation();
        }

        if (form is null && completed.Status == CartCallStatus.Unavailable)
        {
            // The order may exist: keep the cart cookie, so that the next try shows its confirmation.
            return NotConfirmedPage();
        }

        if (form is not null && completed.Status == CartCallStatus.Unavailable)
        {
            // The order may exist although the answer did not come: never say that nothing was placed.
            return await RenderAsync(
                connection, cart, form, null, NotConfirmed, cancellationToken, StatusCodes.Status503ServiceUnavailable, unconfirmedOrder: true);
        }

        if (completed.Status == CartCallStatus.NotFound || form is null)
        {
            // The cart is gone (or was completed without an order we can find): the visitor starts again from the cart.
            cookies.ClearCart();
            return RedirectToCart(CartMessages.Gone);
        }

        return await FailedStepAsync(connection, cart, form, completed.Status, cancellationToken);
    }

    // A failed step: the form comes back with a generic message and the cart cookie stays.
    private async Task<IActionResult> FailedStepAsync(
        StoreConnection connection, StoreCart cart, CheckoutForm form, CartCallStatus status, CancellationToken cancellationToken)
    {
        if (status is CartCallStatus.NotFound or CartCallStatus.Rejected or CartCallStatus.Unavailable
            && await TryFinishCompletedAsync(connection, cart.Id, cancellationToken) is { } finished)
        {
            return finished;
        }

        if (status == CartCallStatus.NotFound)
        {
            cookies.ClearCart();
            return RedirectToCart(CartMessages.Gone);
        }

        if (status == CartCallStatus.InsufficientInventory)
        {
            // The stock ran out after the item was added: the cart page shows it, the cart cookie stays.
            return RedirectToCart(CartMessages.OutOfStock);
        }

        return await RenderAsync(connection, cart, form, null, StepFailed, cancellationToken, StatusCodes.Status503ServiceUnavailable);
    }

    // A concurrent submit may have placed the order already: the store then refuses changes to the completed cart (or answers 409
    // while it is busy with the other submit), and completing it again returns that order.
    private async Task<IActionResult?> TryFinishCompletedAsync(StoreConnection connection, string cartId, CancellationToken cancellationToken)
    {
        var again = await client.GetCartAsync(connection, cartId, cancellationToken);
        if (again.Status is CartCallStatus.Unavailable or CartCallStatus.NotConfigured)
        {
            // The cart cannot be read, so it is not known whether the order exists: never say that nothing was charged.
            return NotConfirmedPage();
        }

        return again.IsSuccess && again.Value!.Completed
            ? await CompleteAsync(connection, again.Value, null, cancellationToken)
            : null;
    }

    private async Task<IActionResult> RenderAsync(
        StoreConnection connection,
        StoreCart cart,
        CheckoutForm form,
        Dictionary<string, string>? errors,
        string? formError,
        CancellationToken cancellationToken,
        int statusCode = StatusCodes.Status200OK,
        bool unconfirmedOrder = false)
    {
        var region = await client.GetRegionAsync(connection, cancellationToken);
        var options = await client.GetShippingOptionsAsync(connection, cart.Id, cancellationToken);
        var providers = region.IsSuccess
            ? await client.GetPaymentProvidersAsync(connection, cart.RegionId ?? region.Value!.Id, cancellationToken)
            : region.As<IReadOnlyList<StorePaymentProvider>>();
        if (unconfirmedOrder && !(region.IsSuccess && options.IsSuccess && providers.IsSuccess))
        {
            // The form cannot be shown; an order that may exist must still be reported as unconfirmed, and its cart cookie stays.
            return NotConfirmedPage();
        }

        if (options.Status == CartCallStatus.NotFound)
        {
            cookies.ClearCart();
            return RedirectToCart(CartMessages.Gone);
        }

        if (!region.IsSuccess || !options.IsSuccess || !providers.IsSuccess)
        {
            return Unavailable();
        }

        var optionList = options.Value!;
        if (optionList.All(o => !string.Equals(o.Id, form.ShippingOptionId, StringComparison.Ordinal)))
        {
            form.ShippingOptionId = (optionList.Count > 0 ? optionList[0].Id : null);
        }

        var providerList = providers.Value!;
        if (providerList.All(p => !string.Equals(p.Id, form.PaymentProviderId, StringComparison.Ordinal)))
        {
            form.PaymentProviderId = (providerList.Count > 0 ? providerList[0].Id : null);
        }

        if (string.IsNullOrEmpty(form.CountryCode) || region.Value!.Countries.All(c => c.Code != form.CountryCode))
        {
            form.CountryCode = (region.Value!.Countries.Count > 0 ? region.Value!.Countries[0].Code : null);
        }

        var selected = optionList.FirstOrDefault(o => o.Id == form.ShippingOptionId);
        // When the selected option is the cart's shipping method the cart's own total already has its price, tax and discounts;
        // only another option is estimated from its list price.
        var onCart = selected is not null && string.Equals(selected.Id, cart.ShippingOptionId, StringComparison.Ordinal);
        // The rows are tax-exclusive and add up to the total: subtotal + delivery + tax - discount. The delivery of a cart's shipping method
        // is its shipping subtotal (its tax is part of the tax row); an option that is only estimated is its list price, and the tax row
        // then leaves out the tax of the shipping method that the option replaces.
        var total = onCart ? cart.Total : cart.Total - cart.ShippingTotal + (selected?.Amount ?? 0m);
        var delivery = onCart ? cart.ShippingSubtotal : selected?.Amount;
        var tax = onCart ? cart.TaxTotal : cart.TaxTotal - cart.ShippingTaxTotal;
        var discount = SummaryMath.Discount(cart.ItemSubtotal, delivery ?? 0m, tax, total);
        form.ExpectedTotal = total.ToString("0.00", CultureInfo.InvariantCulture);
        form.ExpectedOptionId = selected?.Id;

        var providerMissing = providerList.Count == 0;
        Response.StatusCode = statusCode;
        return View("Index", new CheckoutPageViewModel
        {
            Cart = cart,
            Form = form,
            Countries = region.Value!.Countries,
            Options = optionList,
            Providers = providerList,
            Errors = errors ?? new Dictionary<string, string>(),
            FormError = providerMissing && formError is null ? NoPayment : formError,
            DisplayTotal = total,
            DisplayShipping = delivery,
            DisplayTax = tax,
            DisplayDiscount = discount,
        });
    }

    // The total the visitor saw must equal what the store now charges. When the visitor picked another option than the one included
    // in the shown total, the difference of the two (listed) option prices is applied first.
    internal static bool MatchesSeenTotal(CheckoutForm form, StoreCart current, IReadOnlyList<StoreShippingOption> options, StoreShippingOption chosen)
    {
        if (!decimal.TryParse(form.ExpectedTotal, NumberStyles.Number, CultureInfo.InvariantCulture, out var seen))
        {
            return false;
        }

        if (!string.Equals(form.ExpectedOptionId, chosen.Id, StringComparison.Ordinal))
        {
            var seenOption = options.FirstOrDefault(o => string.Equals(o.Id, form.ExpectedOptionId, StringComparison.Ordinal));
            seen = seenOption is null ? seen : seen - seenOption.Amount + chosen.Amount;
        }

        return Math.Abs(seen - current.Total) < 0.005m;
    }

    private static void Normalize(CheckoutForm form)
    {
        form.Email = form.Email?.Trim();
        form.FirstName = form.FirstName?.Trim();
        form.LastName = form.LastName?.Trim();
        form.Phone = form.Phone?.Trim();
        form.Address1 = form.Address1?.Trim();
        form.City = form.City?.Trim();
        form.PostalCode = form.PostalCode?.Trim();
        form.CountryCode = form.CountryCode?.Trim().ToLowerInvariant();
    }

    private static Dictionary<string, string> FieldErrors(ModelStateDictionary state)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, entry) in state)
        {
            var message = entry.Errors.FirstOrDefault()?.ErrorMessage;
            if (!string.IsNullOrEmpty(message))
            {
                errors[key] = message;
            }
        }

        return errors;
    }

    private RedirectResult RedirectToCart(string? code = null) =>
        Redirect(Url.Content("~/cart") + (code is null ? string.Empty : "?" + CartMessages.QueryName + "=" + code));

    private EmptyResult RedirectToConfirmation()
    {
        Response.StatusCode = StatusCodes.Status303SeeOther;
        Response.Headers.Location = Url.Content("~/checkout/confirmation");
        return new EmptyResult();
    }

    // The static page for an unknown outcome of the last step: it does not depend on any further store call.
    private ViewResult NotConfirmedPage()
    {
        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return View("Unavailable", new StoreMessageViewModel { Message = NotConfirmedLink, ActionHref = "~/checkout", ActionText = "Check my order" });
    }

    private ViewResult Unavailable()
    {
        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return View("Unavailable", new StoreMessageViewModel { Message = StorefrontTexts.Unavailable });
    }
}
