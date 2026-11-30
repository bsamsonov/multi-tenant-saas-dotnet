using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Localization;
using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.ContentManagement.Display.Models;
using OrchardCore.DisplayManagement.Views;

namespace OneBiz.Website.Storefront.Drivers;

public sealed record ShopCategoryTile(StoreCategory Category, string? PhotoUrl);

/// <summary>The shape of one block: the encoded-on-render texts, URLs that already passed <see cref="ShopBlocks.SafeUrl"/>, and the tiles.</summary>
public class ShopBlockViewModel : ShapeViewModel
{
    public string Kind { get; set; } = string.Empty;

    public string? Eyebrow { get; set; }

    public string? Title { get; set; }

    public string? Text { get; set; }

    public string? ImageUrl { get; set; }

    public string? ButtonText { get; set; }

    public string? ButtonUrl { get; set; }

    public string? SecondaryButtonText { get; set; }

    public string? SecondaryButtonUrl { get; set; }

    public IReadOnlyList<ShopHighlight> Highlights { get; set; } = [];

    public IReadOnlyList<ShopCategoryTile> Tiles { get; set; } = [];

    public StoreResultStatus Status { get; set; }
}

public class ShopBlockEditViewModel
{
    public string Kind { get; set; } = string.Empty;

    public IReadOnlyList<string> Fields { get; set; } = [];

    public string? Eyebrow { get; set; }

    public string? Title { get; set; }

    public string? Text { get; set; }

    public string? ImageUrl { get; set; }

    public string? ButtonText { get; set; }

    public string? ButtonUrl { get; set; }

    public string? SecondaryButtonText { get; set; }

    public string? SecondaryButtonUrl { get; set; }

    public string? Items { get; set; }
}

public sealed class ShopBlockPartDisplayDriver(
    StorefrontCatalog catalog,
    IHttpContextAccessor httpContextAccessor,
    IStringLocalizer<ShopBlockPartDisplayDriver> S) : ContentPartDisplayDriver<ShopBlockPart>
{
    public override IDisplayResult Display(ShopBlockPart part, BuildPartDisplayContext context)
    {
        var kind = part.ContentItem.ContentType;
        if (!ShopBlocks.Types.Contains(kind))
        {
            return Combine();
        }

        return Initialize<ShopBlockViewModel>("ShopBlock_" + kind, async model =>
        {
            model.Kind = kind;
            model.Eyebrow = part.Eyebrow;
            model.Title = part.Title;
            model.Text = part.Text;
            model.ImageUrl = ShopBlocks.SafeUrl(part.ImageUrl);
            model.ButtonText = part.ButtonText;
            model.ButtonUrl = ShopBlocks.SafeUrl(part.ButtonUrl);
            model.SecondaryButtonText = part.SecondaryButtonText;
            model.SecondaryButtonUrl = ShopBlocks.SafeUrl(part.SecondaryButtonUrl);
            model.Highlights = kind == ShopBlocks.Highlights ? ShopBlocks.ParseHighlights(part.Items) : [];
            if (kind == ShopBlocks.Categories)
            {
                var result = await catalog.GetAllProductsAsync(httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None);
                model.Status = result.Status;
                model.Tiles = result.IsSuccess
                    ? StorefrontCatalog.CategoriesOf(result.Value!)
                        .Select(c => new ShopCategoryTile(c, StorefrontCatalog.InCategory(result.Value!, c.Handle).Select(p => p.PhotoUrl).FirstOrDefault(u => u is not null)))
                        .ToList()
                    : [];
            }
        }).Location("Detail", "Content:5");
    }

    public override IDisplayResult Edit(ShopBlockPart part, BuildPartEditorContext context)
    {
        var kind = part.ContentItem.ContentType;
        return Initialize<ShopBlockEditViewModel>("ShopBlockPart_Edit", model =>
        {
            model.Kind = kind;
            model.Fields = ShopBlocks.FieldsOf(kind);
            model.Eyebrow = part.Eyebrow;
            model.Title = part.Title;
            model.Text = part.Text;
            model.ImageUrl = part.ImageUrl;
            model.ButtonText = part.ButtonText;
            model.ButtonUrl = part.ButtonUrl;
            model.SecondaryButtonText = part.SecondaryButtonText;
            model.SecondaryButtonUrl = part.SecondaryButtonUrl;
            model.Items = part.Items;
        });
    }

    public override async Task<IDisplayResult> UpdateAsync(ShopBlockPart part, UpdatePartEditorContext context)
    {
        var kind = part.ContentItem.ContentType;
        var model = new ShopBlockEditViewModel();
        await context.Updater.TryUpdateModelAsync(model, Prefix);

        var fields = ShopBlocks.FieldsOf(kind);
        foreach (var error in ShopBlockValidator.Validate(model, fields))
        {
            context.Updater.ModelState.AddModelError($"{Prefix}.{error.Field}", S[error.Message].Value);
        }

        part.Eyebrow = Pick(fields, nameof(part.Eyebrow), model.Eyebrow);
        part.Title = Pick(fields, nameof(part.Title), model.Title);
        part.Text = Pick(fields, nameof(part.Text), model.Text);
        part.ImageUrl = Pick(fields, nameof(part.ImageUrl), model.ImageUrl);
        part.ButtonText = Pick(fields, nameof(part.ButtonText), model.ButtonText);
        part.ButtonUrl = Pick(fields, nameof(part.ButtonUrl), model.ButtonUrl);
        part.SecondaryButtonText = Pick(fields, nameof(part.SecondaryButtonText), model.SecondaryButtonText);
        part.SecondaryButtonUrl = Pick(fields, nameof(part.SecondaryButtonUrl), model.SecondaryButtonUrl);
        part.Items = Pick(fields, nameof(part.Items), model.Items);

        return Edit(part, context);
    }

    private static string? Pick(IReadOnlyList<string> fields, string name, string? value) =>
        fields.Contains(name) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}

public readonly record struct ShopBlockError(string Field, string Message);

public static class ShopBlockValidator
{
    public static IReadOnlyList<ShopBlockError> Validate(ShopBlockEditViewModel model, IReadOnlyList<string> fields)
    {
        var errors = new List<ShopBlockError>();
        foreach (var field in fields)
        {
            var value = (string?)typeof(ShopBlockEditViewModel).GetProperty(field)?.GetValue(model);
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (value.Trim().Length > ShopBlocks.MaxLengthOf(field))
            {
                errors.Add(new ShopBlockError(field, $"The value must be at most {ShopBlocks.MaxLengthOf(field)} characters long."));
            }
            else if (ShopBlocks.IsUrlField(field) && ShopBlocks.SafeUrl(value) is null)
            {
                errors.Add(new ShopBlockError(
                    field,
                    "Use a site-relative address starting with a single / (and for buttons a #anchor), or a full http(s) address."));
            }
        }

        return errors;
    }
}
