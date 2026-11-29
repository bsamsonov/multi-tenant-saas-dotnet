using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OneBiz.Website.Storefront.ViewModels;

namespace OneBiz.Website.Storefront.Controllers;

public sealed partial class ProductController(StorefrontCatalog catalog) : Controller
{
    public const int MaxHandleLength = 100;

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

    internal static bool IsValidHandle(string? handle) =>
        handle is { Length: > 0 and <= MaxHandleLength } && HandlePattern().IsMatch(handle);

    // \z, not $: a trailing newline must not pass.
    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex HandlePattern();
}
