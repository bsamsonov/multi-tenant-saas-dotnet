using Microsoft.Extensions.Localization;
using Microsoft.AspNetCore.Routing;
using OrchardCore.Navigation;

namespace OneBiz.Website.Storefront.Settings;

/// <summary>Adds Configuration, Settings, Shop to the admin menu.</summary>
public sealed class ShopAdminMenu(IStringLocalizer<ShopAdminMenu> S) : AdminNavigationProvider
{
    private static readonly RouteValueDictionary Route = new()
    {
        { "area", "OrchardCore.Settings" },
        { "groupId", ShopSettingsDisplayDriver.GroupId },
    };

    protected override ValueTask BuildAsync(NavigationBuilder builder)
    {
        builder
            .Add(S["Configuration"], configuration => configuration
                .Add(S["Settings"], settings => settings
                    .Add(S["Shop"], S["Shop"].PrefixPosition(), entry => entry
                        .AddClass("shop").Id("shop")
                        .Action("Index", "Admin", Route)
                        .Permission(OrchardCore.Settings.SettingsPermissions.ManageSettings)
                        .LocalNav())));

        return ValueTask.CompletedTask;
    }
}
