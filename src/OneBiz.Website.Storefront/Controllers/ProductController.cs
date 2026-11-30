using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OneBiz.Website.Storefront.ViewModels;

namespace OneBiz.Website.Storefront.Controllers;

public sealed class ProductController(StorefrontCatalog catalog) : Controller
{
    public const int MaxHandleLength = StorefrontHandles.MaxLength;
    public const int RelatedCount = 3;

    [AllowAnonymous]
    [HttpGet("products")]
    public async Task<IActionResult> Index(string? category, string? sort, CancellationToken cancellationToken)
    {
        if (category is not null && !IsValidHandle(category))
        {
            return NotFound();
        }

        var result = await catalog.GetAllProductsAsync(cancellationToken);
        switch (result.Status)
        {
            case StoreResultStatus.NotConfigured:
                return NotFound();
            case StoreResultStatus.Unavailable:
                Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return View("Unavailable", new StoreMessageViewModel { Message = StorefrontTexts.Unavailable });
        }

        var all = result.Value!;
        var categories = StorefrontCatalog.CategoriesOf(all);
        StoreCategory? selected = null;
        if (category is not null)
        {
            selected = categories.FirstOrDefault(c => string.Equals(c.Handle, category, StringComparison.Ordinal));
            if (selected is null)
            {
                return NotFound();
            }
        }

        var sorted = StorefrontCatalog.Sort(StorefrontCatalog.InCategory(all, selected?.Handle), sort);
        return View("Index", new ProductListViewModel
        {
            Status = result.Status,
            Products = sorted,
            Categories = categories,
            SelectedCategory = selected,
            Sort = sort is "price-asc" or "price-desc" or "name" ? sort : null,
        });
    }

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
                if (result.Value is not { } product)
                {
                    return NotFound();
                }

                return View("Details", new ProductPageViewModel { Product = product, Related = await GetRelatedAsync(product, cancellationToken) });
        }
    }

    // A failure of the related list never fails the product page.
    private async Task<IReadOnlyList<StoreProduct>> GetRelatedAsync(StoreProduct product, CancellationToken cancellationToken)
    {
        if (product.Categories.Count == 0)
        {
            return [];
        }

        var all = await catalog.GetAllProductsAsync(cancellationToken);
        if (!all.IsSuccess)
        {
            return [];
        }

        var handles = product.Categories.Select(c => c.Handle).ToHashSet(StringComparer.Ordinal);
        return all.Value!
            .Where(p => p.Id != product.Id && p.Categories.Any(c => handles.Contains(c.Handle)))
            .Take(RelatedCount)
            .ToList();
    }

    internal static bool IsValidHandle(string? handle) => StorefrontHandles.IsValid(handle);
}
