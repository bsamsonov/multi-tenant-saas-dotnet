namespace OneBiz.Website.Storefront;

/// <summary>The texts of the demo shop (a bakery) that provisioning writes for the sites listed in <c>OneBiz:DemoShop:Sites</c>.</summary>
public static class DemoShopContent
{
    public const string ThemeId = "OneBiz.Website.ShopTheme";
    public const string LandingContentItemId = "4onebizdemoshoplanding0001";
    public const string LandingPath = "home";
    public const string LandingTitle = "Golden Crust";
    public const string PhotoBase = "/OneBiz.Website.ShopTheme/demo/";

    public static ShopSettings Settings() => new()
    {
        BrandName = "Golden Crust",
        Tagline = "Artisan bakery",
        About = "A small bakery that bakes to order: slow sourdough, hand-rolled pastry and honest cakes.",
        Email = "hello@goldencrust.example",
        Phone = "+355 4 000 0000",
        Address = "Rruga e Kavajës 18, Tirana",
        OpeningHours = "Mon–Sat 7:00–19:00 / Sun 8:00–14:00",
        Announcement = "Baked at dawn. Same-day courier for €3.",
    };

    public static ShopBlockPart Hero() => new()
    {
        Eyebrow = "Baked this morning",
        Title = "Slow bread, baked with patience",
        Text = "Sourdough with a 24-hour rise, hand-rolled pastry and honest cakes, delivered the day they leave the oven.",
        ImageUrl = PhotoBase + "hero.jpg",
        ButtonText = "Shop the bakery",
        ButtonUrl = "/products",
        SecondaryButtonText = "Our story",
        SecondaryButtonUrl = "#story",
    };

    public static ShopBlockPart Highlights() => new()
    {
        Title = "Why our bread tastes different",
        Items = "Naturally leavened | A 24-hour rise and nothing but flour, water and salt.\n"
            + "Baked every morning | We bake to order, so nothing sits on a shelf overnight.\n"
            + "Same-day courier | Your order leaves the oven and goes straight to your door.",
    };

    public static ShopBlockPart Categories() => new() { Title = "Shop by category" };

    public static ShopBlockPart Story() => new()
    {
        Title = "A small oven and a lot of time",
        Text = "Golden Crust started with one oven and a jar of starter that we feed every day. "
            + "We would rather bake fewer loaves and give each one the time it needs than hurry it onto a shelf.",
        ImageUrl = PhotoBase + "story.jpg",
        ButtonText = "See what is baking",
        ButtonUrl = "/products",
    };

    public const string GridHeading = "Our bestsellers";
    public const int GridLimit = 8;
}
