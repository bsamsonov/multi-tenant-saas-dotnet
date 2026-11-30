using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using OrchardCore.Entities;
using OrchardCore.Environment.Shell;
using OrchardCore.Settings;

namespace OneBiz.Website.Storefront;

/// <summary>What the shop theme draws around every page: brand, details, categories for the navigation and the cart counter.</summary>
public sealed record ShopChromeModel(
    string BrandName,
    string? Tagline,
    string? About,
    string? Email,
    string? Phone,
    string? Address,
    IReadOnlyList<string> OpeningHours,
    string? Announcement,
    IReadOnlyList<StoreCategory> Categories,
    int CartCount,
    string Palette = ShopPalettes.Default);

/// <summary>
/// Builds <see cref="ShopChromeModel"/> once per request. The categories come from the cached catalog; the layout must never wait
/// long for a store that is down, so a call is bounded to a short time and a failure is remembered for a few seconds.
/// </summary>
public sealed class ShopChrome(
    ISiteService siteService,
    StorefrontCatalog catalog,
    IHttpContextAccessor accessor,
    IMemoryCache cache,
    ShellSettings shellSettings)
{
    public static readonly TimeSpan CategoryBudget = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan FailureMemory = TimeSpan.FromSeconds(10);

    private Task<ShopChromeModel>? _model;

    public Task<ShopChromeModel> GetAsync() => _model ??= BuildAsync();

    private async Task<ShopChromeModel> BuildAsync()
    {
        var site = await siteService.GetSiteSettingsAsync();
        var settings = site.TryGet<ShopSettings>(out var stored) && stored is not null ? stored : new ShopSettings();
        var brand = string.IsNullOrWhiteSpace(settings.BrandName) ? site.SiteName : settings.BrandName.Trim();
        var request = accessor.HttpContext?.Request;

        return new ShopChromeModel(
            string.IsNullOrWhiteSpace(brand) ? "Shop" : brand,
            Clean(settings.Tagline),
            Clean(settings.About),
            Clean(settings.Email),
            Clean(settings.Phone),
            Clean(settings.Address),
            (settings.OpeningHours ?? string.Empty)
                .Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Clean(settings.Announcement),
            await GetCategoriesAsync(),
            request is null ? 0 : ShopCookies.ReadCount(request),
            ShopPalettes.Resolve(settings.Palette));
    }

    private async Task<IReadOnlyList<StoreCategory>> GetCategoriesAsync()
    {
        // An error page (an unknown address, a malformed handle) never calls the store; a redisplayed checkout form does.
        if (accessor.HttpContext?.Response.StatusCode is >= 400 and not (StatusCodes.Status409Conflict or StatusCodes.Status422UnprocessableEntity))
        {
            return [];
        }

        var downKey = "OneBiz.ShopChrome.Down|" + shellSettings.Name;
        if (cache.TryGetValue(downKey, out _))
        {
            return [];
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        budget.CancelAfter(CategoryBudget);
        try
        {
            var result = await catalog.GetAllProductsAsync(budget.Token);
            if (result.Status == StoreResultStatus.Unavailable)
            {
                cache.Set(downKey, true, FailureMemory);
            }

            return result.IsSuccess ? StorefrontCatalog.CategoriesOf(result.Value!) : [];
        }
        catch (OperationCanceledException)
        {
            // Only the budget running out says the store is slow; a visitor who aborts the request says nothing about the store.
            if (RemembersOutage(accessor.HttpContext?.RequestAborted ?? CancellationToken.None))
            {
                cache.Set(downKey, true, FailureMemory);
            }

            return [];
        }
    }

    internal static bool RemembersOutage(CancellationToken requestAborted) => !requestAborted.IsCancellationRequested;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
