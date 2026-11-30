using OneBiz.Website.Provisioning;

namespace OneBiz.Website.Storefront;

/// <summary>
/// The texts of one demo shop that provisioning writes for a site listed in <c>OneBiz:DemoShop:Sites</c>. A content set is chosen by
/// name (<see cref="DemoShopNames"/>); <see cref="Find"/> returns a new copy, or null for a name that has no content.
/// </summary>
public sealed class DemoShopContent
{
    public const string ThemeId = "OneBiz.Website.ShopTheme";
    public const string LandingPath = "home";
    public const string PhotoBase = "/OneBiz.Website.ShopTheme/demo/";

    /// <summary>The landing content item id of golden-crust; it must not change, existing sites hold the item under it.</summary>
    public const string GoldenCrustLandingContentItemId = "4onebizdemoshoplanding0001";

    public const string PlumPralineLandingContentItemId = "4onebizdemoshoplanding0002";

    public required string Name { get; init; }

    /// <summary>Fixed per content set, so a site never picks up the landing page of another set.</summary>
    public required string LandingContentItemId { get; init; }

    public required string LandingTitle { get; init; }

    public required ShopSettings Settings { get; init; }

    public required ShopBlockPart Hero { get; init; }

    public required ShopBlockPart Highlights { get; init; }

    public required ShopBlockPart Categories { get; init; }

    public required ShopBlockPart Story { get; init; }

    /// <summary>A closing callout after the story, or null for none.</summary>
    public ShopBlockPart? Callout { get; init; }

    public required string GridHeading { get; init; }

    public int GridLimit { get; init; } = 8;

    public static DemoShopContent? Find(string? name) => name switch
    {
        DemoShopNames.GoldenCrust => GoldenCrust(),
        DemoShopNames.PlumPraline => PlumPraline(),
        _ => null,
    };

    private static DemoShopContent GoldenCrust() => new()
    {
        Name = DemoShopNames.GoldenCrust,
        LandingContentItemId = GoldenCrustLandingContentItemId,
        LandingTitle = "Golden Crust",
        Settings = new ShopSettings
        {
            BrandName = "Golden Crust",
            Tagline = "Artisan bakery",
            About = "A small bakery that bakes to order: slow sourdough, hand-rolled pastry and honest cakes.",
            Email = "hello@goldencrust.example",
            Phone = "+355 4 000 0000",
            Address = "Rruga e Kavajës 18, Tirana",
            OpeningHours = "Mon–Sat 7:00–19:00 / Sun 8:00–14:00",
            Announcement = "Baked at dawn. Same-day courier for €3.",
            Palette = ShopPalettes.Terracotta,
        },
        Hero = new ShopBlockPart
        {
            Eyebrow = "Baked this morning",
            Title = "Slow bread, baked with patience",
            Text = "Sourdough with a 24-hour rise, hand-rolled pastry and honest cakes, delivered the day they leave the oven.",
            ImageUrl = PhotoBase + "hero.jpg",
            ButtonText = "Shop the bakery",
            ButtonUrl = "/products",
            SecondaryButtonText = "Our story",
            SecondaryButtonUrl = "#story",
        },
        Highlights = new ShopBlockPart
        {
            Title = "Why our bread tastes different",
            Items = "Naturally leavened | A 24-hour rise and nothing but flour, water and salt.\n"
                + "Baked every morning | We bake to order, so nothing sits on a shelf overnight.\n"
                + "Same-day courier | Your order leaves the oven and goes straight to your door.",
        },
        Categories = new ShopBlockPart { Title = "Shop by category" },
        Story = new ShopBlockPart
        {
            Title = "A small oven and a lot of time",
            Text = "Golden Crust started with one oven and a jar of starter that we feed every day. "
                + "We would rather bake fewer loaves and give each one the time it needs than hurry it onto a shelf.",
            ImageUrl = PhotoBase + "story.jpg",
            ButtonText = "See what is baking",
            ButtonUrl = "/products",
        },
        GridHeading = "Our bestsellers",
    };

    private static DemoShopContent PlumPraline() => new()
    {
        Name = DemoShopNames.PlumPraline,
        LandingContentItemId = PlumPralineLandingContentItemId,
        LandingTitle = "Plum & Praline",
        Settings = new ShopSettings
        {
            BrandName = "Plum & Praline",
            Tagline = "Patisserie & chocolate",
            About = "A small patisserie making cakes, pralines and breakfast bakes by hand.",
            Email = "hello@plumandpraline.example",
            Phone = "+355 4 000 0001",
            Address = "Rruga Ibrahim Rugova 7, Tirana",
            OpeningHours = "Tue–Sat 9:00–20:00 / Sun 10:00–16:00",
            Announcement = "Cakes travel upright. Same-day courier for €3.",
            Palette = ShopPalettes.Plum,
        },
        Hero = new ShopBlockPart
        {
            Eyebrow = "Made in small batches",
            Title = "Cakes for the table, chocolate for later",
            Text = "Layered cakes, hand-dipped pralines and a short breakfast menu, finished the same day they reach you.",
            ImageUrl = PhotoBase + "plum-praline/hero.jpg",
            ButtonText = "Shop the counter",
            ButtonUrl = "/products",
            SecondaryButtonText = "How we work",
            SecondaryButtonUrl = "#story",
        },
        Highlights = new ShopBlockPart
        {
            Title = "Why it tastes this way",
            Items = "Small batches | We make a few of each cake and start again the next morning.\n"
                + "Chocolate by hand | Pralines are filled, dipped and boxed at the same bench.\n"
                + "Packed with care | Cakes travel in tall boxes, chocolate in cool ones.",
        },
        Categories = new ShopBlockPart { Title = "Pick a counter" },
        Story = new ShopBlockPart
        {
            Title = "One bench, two crafts",
            Text = "Pastry needs a cool hand and chocolate needs a warm one, so our day is split in two. "
                + "Mornings are for sponges, creams and croissants; afternoons are for tempering, dipping and filling boxes.",
            ImageUrl = PhotoBase + "plum-praline/story.jpg",
        },
        Callout = new ShopBlockPart
        {
            Title = "Planning a celebration?",
            Text = "Order a whole cake a day ahead and we will have it boxed and ready.",
            ButtonText = "See the cakes",
            ButtonUrl = "/products?category=cakes-tarts",
        },
        GridHeading = "From the counter",
    };
}
