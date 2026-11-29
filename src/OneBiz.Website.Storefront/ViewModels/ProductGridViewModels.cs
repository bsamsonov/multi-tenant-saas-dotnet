using OrchardCore.DisplayManagement.Views;

namespace OneBiz.Website.Storefront.ViewModels;

public class ProductGridViewModel : ShapeViewModel
{
    public string? Heading { get; set; }

    public StoreResultStatus Status { get; set; }

    public IReadOnlyList<StoreProduct> Products { get; set; } = [];
}

public class ProductGridPartEditViewModel
{
    public string? Heading { get; set; }

    public int Limit { get; set; } = ProductGridPart.DefaultLimit;
}

public class ProductPageViewModel
{
    public required StoreProduct Product { get; init; }
}

public class StoreMessageViewModel
{
    public required string Message { get; init; }
}
