using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OneBiz.Website.Storefront.ViewModels;

namespace OneBiz.Website.Storefront.Controllers;

public sealed class ProductController(StorefrontCatalog catalog) : Controller
{
    public const int MaxHandleLength = StorefrontHandles.MaxLength;

    [AllowAnonymous]
    [HttpGet("products/{handle}")]
    public async Task<IActionResult> Details(string handle, CancellationToken cancellationToken)
    {
        if (!IsValidHandle(handle))
        {
            return NotFound();
        }

        var result = await catalog.GetProductAsync(handle, cancellationToken);
        switch (result.Status)
        {
            case StoreResultStatus.NotConfigured:
                return NotFound();
            case StoreResultStatus.Unavailable:
                Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return View("Unavailable", new StoreMessageViewModel { Message = StorefrontTexts.Unavailable });
            default:
                return result.Value is { } product
                    ? View("Details", new ProductPageViewModel { Product = product })
                    : NotFound();
        }
    }

    internal static bool IsValidHandle(string? handle) => StorefrontHandles.IsValid(handle);
}
