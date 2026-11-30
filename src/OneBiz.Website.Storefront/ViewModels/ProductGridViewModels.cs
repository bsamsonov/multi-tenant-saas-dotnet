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

    public string? Category { get; set; }

    public int Limit { get; set; } = ProductGridPart.DefaultLimit;
}

public class ProductPageViewModel
{
    public required StoreProduct Product { get; init; }

    /// <summary>Up to three other products of the same category.</summary>
    public IReadOnlyList<StoreProduct> Related { get; init; } = [];
}

public class StoreMessageViewModel
{
    public required string Message { get; init; }

    /// <summary>An optional link under the message (for example back to the checkout).</summary>
    public string? ActionHref { get; init; }

    public string? ActionText { get; init; }
}

public class ProductListViewModel
{
    public StoreResultStatus Status { get; set; }

    public IReadOnlyList<StoreProduct> Products { get; set; } = [];

    public IReadOnlyList<StoreCategory> Categories { get; set; } = [];

    public StoreCategory? SelectedCategory { get; set; }

    public string? Sort { get; set; }
}

public class CartPageViewModel
{
    public StoreCart? Cart { get; set; }

    public string? Message { get; set; }
}

public class ConfirmationViewModel
{
    public required StoreOrder Order { get; init; }
}

public class ShopErrorViewModel
{
    public int Status { get; init; }

    public required string Title { get; init; }

    public required string Message { get; init; }
}
