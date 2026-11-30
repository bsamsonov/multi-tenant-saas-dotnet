using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OneBiz.Website.Provisioning;
using OneBiz.Website.Storefront.Drivers;
using OneBiz.Website.Storefront.Settings;
using OrchardCore.DisplayManagement.Handlers;
using OrchardCore.Navigation;
using OrchardCore.Settings;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.Data.Migration;
using OrchardCore.Environment.Shell;
using OrchardCore.Modules;

namespace OneBiz.Website.Storefront;

public sealed class Startup(IConfiguration configuration, ShellSettings shellSettings) : StartupBase
{
    public override void ConfigureServices(IServiceCollection services)
    {
        // The Default tenant is the internal host tenant: it has no storefront.
        if (shellSettings.IsDefaultShell())
        {
            return;
        }

        services.Configure<StorefrontOptions>(configuration.GetSection(StorefrontOptions.SectionName));

        // A tenant container does not inherit the host's ConfigureHttpClientDefaults, so service discovery
        // (http://medusa-<tenant> resolves from services:<name>:http:0) is added to this client explicitly. The host's
        // standard resilience handler cannot be added here: its pipeline registry is a host singleton that does not know
        // a tenant-registered client. A tenant-local retry (two retries on transient errors) runs inside the overall
        // StorefrontOptions.RequestTimeout budget instead, and failures are never cached. The retry is registered first so
        // that every attempt resolves the service-discovery name again.
        services.AddHttpClient<MedusaStoreClient>((provider, client) =>
                client.Timeout = provider.GetRequiredService<IOptions<StorefrontOptions>>().Value.EffectiveRequestTimeout)
            .AddHttpMessageHandler(() => new TransientRetryHandler())
            .AddServiceDiscovery();
        services.AddScoped<StorefrontCatalog>();

        // Cart and checkout writes use their own client: writes are never retried (the retry handler only repeats GETs).
        // The client itself has no overall timeout: MedusaCartClient bounds every call with its own budget (the order-placing
        // call has a longer one than the rest).
        services.AddHttpClient<MedusaCartClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(() => new TransientRetryHandler())
            .AddServiceDiscovery();
        services.AddScoped<ShopCookies>();
        services.AddScoped<CartService>();
        services.AddScoped<ShopChrome>();
        services.AddScoped<IDemoShopSeeder, DemoShopSeeder>();

        services.AddScoped<IDisplayDriver<ISite>, ShopSettingsDisplayDriver>();
        services.AddNavigationProvider<ShopAdminMenu>();

        services.AddContentPart<ProductGridPart>()
            .UseDisplayDriver<ProductGridPartDisplayDriver>();
        services.AddContentPart<ShopBlockPart>()
            .UseDisplayDriver<ShopBlockPartDisplayDriver>();
        services.AddDataMigration<Migrations>();
    }

    public override void Configure(IApplicationBuilder app, IEndpointRouteBuilder routes, IServiceProvider serviceProvider)
    {
        if (shellSettings.IsDefaultShell())
        {
            return;
        }

        // A bodiless error status (a 404 for an unknown address, a 400 for a missing antiforgery token) gets a page in the site
        // theme; the status code stays the original one. Responses that already have a body are left alone.
        app.UseMiddleware<ShopErrorPageMiddleware>(routes);
    }
}
