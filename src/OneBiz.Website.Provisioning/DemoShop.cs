using Microsoft.Extensions.DependencyInjection;
using OrchardCore.Entities;
using OrchardCore.Environment.Shell;
using OrchardCore.Settings;

namespace OneBiz.Website.Provisioning;

/// <summary>
/// Site settings marker: once <see cref="Applied"/> is true the demo shop content was written and is never written again, so
/// edits of the site owner are not overwritten by later provisioning calls.
/// </summary>
public sealed class OneBizDemoShopSettings
{
    public bool Applied { get; set; }
}

/// <summary>The names of the demo content sets. The storefront module owns the texts; a test keeps both sides in step.</summary>
public static class DemoShopNames
{
    public const string GoldenCrust = "golden-crust";
    public const string PlumPraline = "plum-praline";

    public static IReadOnlyList<string> All { get; } = [GoldenCrust, PlumPraline];

    public static bool IsKnown(string? name) => name is not null && All.Contains(name, StringComparer.Ordinal);

    public static string Describe() => string.Join(", ", All);
}

/// <summary>
/// Writes the named demo shop (shop settings, landing page, home page, site theme) into the tenant it runs in. Implemented by the
/// storefront module, resolved from the tenant container; provisioning enables the theme feature before it calls this.
/// </summary>
public interface IDemoShopSeeder
{
    Task ApplyAsync(string demoShop);
}

/// <summary>
/// Applies the demo shop to one running site shell: enables the shop theme, then calls the tenant's <see cref="IDemoShopSeeder"/>.
/// A seam so that tests can make an attempt fail; the default does the real work. An unknown demo shop name throws before
/// anything is written.
/// </summary>
internal interface IDemoShopRunner
{
    Task ApplyAsync(string shellName, string demoShop);
}

internal sealed class DemoShopRunner(IShellHost shellHost) : IDemoShopRunner
{
    public const string ShopThemeFeatureId = "OneBiz.Website.ShopTheme";

    public async Task ApplyAsync(string shellName, string demoShop)
    {
        if (!DemoShopNames.IsKnown(demoShop))
        {
            throw new InvalidOperationException($"Unknown demo shop '{demoShop}' for shell '{shellName}'. Known names: {DemoShopNames.Describe()}.");
        }

        var applied = false;
        var shellScope = await shellHost.GetScopeAsync(shellName);
        await shellScope.UsingAsync(async scope =>
        {
            var site = await scope.ServiceProvider.GetRequiredService<ISiteService>().GetSiteSettingsAsync();
            applied = site.TryGet<OneBizDemoShopSettings>(out var marker) && marker is { Applied: true };
        });
        if (applied)
        {
            return;
        }

        shellScope = await shellHost.GetScopeAsync(shellName);
        await shellScope.UsingAsync(async scope =>
        {
            var features = scope.ServiceProvider.GetRequiredService<IShellFeaturesManager>();
            if ((await features.GetEnabledFeaturesAsync()).Any(f => string.Equals(f.Id, ShopThemeFeatureId, StringComparison.Ordinal)))
            {
                return;
            }

            var wanted = (await features.GetAvailableFeaturesAsync())
                .Where(f => string.Equals(f.Id, ShopThemeFeatureId, StringComparison.Ordinal))
                .ToArray();
            if (wanted.Length == 0)
            {
                throw new InvalidOperationException($"Feature '{ShopThemeFeatureId}' is not available for shell '{shellName}'.");
            }

            await features.EnableFeaturesAsync(wanted, force: true);
        });

        // A new scope: enabling the theme reloaded the shell.
        var afterReload = await shellHost.GetScopeAsync(shellName);
        await afterReload.UsingAsync(async scope =>
        {
            var seeder = scope.ServiceProvider.GetService<IDemoShopSeeder>()
                ?? throw new InvalidOperationException($"The demo shop seeder is not available for shell '{shellName}'.");
            await seeder.ApplyAsync(demoShop);
        });
    }
}
