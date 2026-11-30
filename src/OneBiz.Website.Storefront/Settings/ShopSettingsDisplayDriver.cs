using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Localization;
using OrchardCore.DisplayManagement.Entities;
using OrchardCore.Entities;
using OrchardCore.DisplayManagement.Handlers;
using OrchardCore.DisplayManagement.Views;
using OrchardCore.Settings;

namespace OneBiz.Website.Storefront.Settings;

public sealed class ShopSettingsViewModel
{
    public string? BrandName { get; set; }

    public string? Tagline { get; set; }

    public string? About { get; set; }

    public string? Email { get; set; }

    public string? Phone { get; set; }

    public string? Address { get; set; }

    public string? OpeningHours { get; set; }

    public string? Announcement { get; set; }

    public string? Palette { get; set; }
}

/// <summary>The "Shop" group of the site settings (Configuration, Settings, Shop). Needs the permission to manage settings.</summary>
public sealed class ShopSettingsDisplayDriver(
    IHttpContextAccessor httpContextAccessor,
    IAuthorizationService authorizationService,
    IStringLocalizer<ShopSettingsDisplayDriver> S) : SiteDisplayDriver<ShopSettings>
{
    public const string GroupId = "shop";

    protected override string SettingsGroupId => GroupId;

    public override async Task<IDisplayResult?> EditAsync(ISite site, ShopSettings settings, BuildEditorContext context)
    {
        if (!await IsAuthorizedAsync())
        {
            return null;
        }

        return Initialize<ShopSettingsViewModel>("ShopSettings_Edit", model =>
        {
            model.BrandName = settings.BrandName;
            model.Tagline = settings.Tagline;
            model.About = settings.About;
            model.Email = settings.Email;
            model.Phone = settings.Phone;
            model.Address = settings.Address;
            model.OpeningHours = settings.OpeningHours;
            model.Announcement = settings.Announcement;
            model.Palette = ShopPalettes.Resolve(settings.Palette);
        }).Location("Content:3").OnGroup(SettingsGroupId);
    }

    public override async Task<IDisplayResult?> UpdateAsync(ISite site, ShopSettings settings, UpdateEditorContext context)
    {
        if (!context.GroupId.Equals(SettingsGroupId, StringComparison.OrdinalIgnoreCase) || !await IsAuthorizedAsync())
        {
            return null;
        }

        var model = new ShopSettingsViewModel();
        await context.Updater.TryUpdateModelAsync(model, Prefix);

        foreach (var error in ShopSettingsValidator.Validate(model))
        {
            context.Updater.ModelState.AddModelError($"{Prefix}.{error.Field}", S[error.Message].Value);
        }

        settings.BrandName = Clean(model.BrandName);
        settings.Tagline = Clean(model.Tagline);
        settings.About = Clean(model.About);
        settings.Email = Clean(model.Email);
        settings.Phone = Clean(model.Phone);
        settings.Address = Clean(model.Address);
        settings.OpeningHours = Clean(model.OpeningHours);
        settings.Announcement = Clean(model.Announcement);
        settings.Palette = ShopPalettes.Resolve(model.Palette);
        site.Put(settings);

        return await EditAsync(site, settings, context);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<bool> IsAuthorizedAsync()
    {
        var user = httpContextAccessor.HttpContext?.User;
        return user is not null && await authorizationService.AuthorizeAsync(user, SettingsPermissions.ManageSettings);
    }
}

public readonly record struct ShopSettingsError(string Field, string Message);

public static class ShopSettingsValidator
{
    public static IReadOnlyList<ShopSettingsError> Validate(ShopSettingsViewModel model)
    {
        var errors = new List<ShopSettingsError>();
        Check(errors, nameof(model.BrandName), model.BrandName, ShopSettings.MaxShort);
        Check(errors, nameof(model.Tagline), model.Tagline, ShopSettings.MaxShort);
        Check(errors, nameof(model.About), model.About, ShopSettings.MaxLong);
        Check(errors, nameof(model.Email), model.Email, ShopSettings.MaxShort);
        Check(errors, nameof(model.Phone), model.Phone, ShopSettings.MaxShort);
        Check(errors, nameof(model.Address), model.Address, ShopSettings.MaxShort * 2);
        Check(errors, nameof(model.OpeningHours), model.OpeningHours, ShopSettings.MaxShort * 2);
        Check(errors, nameof(model.Announcement), model.Announcement, ShopSettings.MaxShort * 2);
        if (!string.IsNullOrWhiteSpace(model.Palette) && !ShopPalettes.IsListed(model.Palette))
        {
            errors.Add(new ShopSettingsError(nameof(model.Palette), "Choose one of the listed palettes."));
        }

        return errors;
    }

    private static void Check(List<ShopSettingsError> errors, string field, string? value, int max)
    {
        if (value is not null && value.Trim().Length > max)
        {
            errors.Add(new ShopSettingsError(field, $"The value must be at most {max} characters long."));
        }
    }
}
