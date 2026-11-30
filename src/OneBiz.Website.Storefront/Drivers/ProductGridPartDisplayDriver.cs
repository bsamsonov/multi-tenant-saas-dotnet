using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Localization;
using OneBiz.Website.Storefront.ViewModels;
using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.ContentManagement.Display.Models;
using OrchardCore.DisplayManagement.Views;

namespace OneBiz.Website.Storefront.Drivers;

public sealed class ProductGridPartDisplayDriver(
    StorefrontCatalog catalog,
    IHttpContextAccessor httpContextAccessor,
    IStringLocalizer<ProductGridPartDisplayDriver> S) : ContentPartDisplayDriver<ProductGridPart>
{
    public override IDisplayResult Display(ProductGridPart part, BuildPartDisplayContext context) =>
        Initialize<ProductGridViewModel>(GetDisplayShapeType(context), async model =>
        {
            var limit = NormalizeLimit(part.Limit);
            var category = StorefrontHandles.IsValid(part.Category) ? part.Category : null;
            var cancellationToken = httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;

            // A category needs the categories of the products, so the filter runs over the whole (cached) catalog.
            var result = category is null
                ? await catalog.GetProductsAsync(limit, cancellationToken)
                : await catalog.GetAllProductsAsync(cancellationToken);

            model.Heading = part.Heading;
            model.Status = result.Status;
            model.Products = result.IsSuccess && category is not null
                ? StorefrontCatalog.InCategory(result.Value!, category).Take(limit).ToList()
                : result.Value ?? [];
        }).Location("Detail", "Content:5");

    public override IDisplayResult Edit(ProductGridPart part, BuildPartEditorContext context) =>
        Initialize<ProductGridPartEditViewModel>(GetEditorShapeType(context), model =>
        {
            model.Heading = part.Heading;
            model.Limit = part.Limit;
            model.Category = part.Category;
        });

    public override async Task<IDisplayResult> UpdateAsync(ProductGridPart part, UpdatePartEditorContext context)
    {
        var model = new ProductGridPartEditViewModel();
        await context.Updater.TryUpdateModelAsync(model, Prefix);

        foreach (var error in ProductGridPartValidator.Validate(model.Heading, model.Limit, model.Category))
        {
            context.Updater.ModelState.AddModelError($"{Prefix}.{error.Field}", S[error.Message].Value);
        }

        part.Heading = string.IsNullOrWhiteSpace(model.Heading) ? null : model.Heading.Trim();
        part.Limit = model.Limit;
        part.Category = string.IsNullOrWhiteSpace(model.Category) ? null : model.Category.Trim();

        return Edit(part, context);
    }

    // Stored data can predate validation or be edited elsewhere: the grid always renders a valid limit.
    internal static int NormalizeLimit(int limit) =>
        limit is >= 1 and <= MedusaStoreClient.MaxLimit ? limit : ProductGridPart.DefaultLimit;
}

public readonly record struct ProductGridPartError(string Field, string Message);

public static class ProductGridPartValidator
{
    public static IReadOnlyList<ProductGridPartError> Validate(string? heading, int limit, string? category = null)
    {
        var errors = new List<ProductGridPartError>();
        if (heading is not null && heading.Trim().Length > ProductGridPart.MaxHeadingLength)
        {
            errors.Add(new(nameof(ProductGridPart.Heading), "The heading must be at most 100 characters long."));
        }

        if (limit is < 1 or > MedusaStoreClient.MaxLimit)
        {
            errors.Add(new(nameof(ProductGridPart.Limit), "The limit must be between 1 and 50."));
        }

        if (!string.IsNullOrWhiteSpace(category) && !StorefrontHandles.IsValid(category.Trim()))
        {
            errors.Add(new(nameof(ProductGridPart.Category), "The category must be a handle such as bread or cakes-cookies."));
        }

        return errors;
    }
}
