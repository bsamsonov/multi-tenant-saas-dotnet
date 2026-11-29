using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OneBiz.Website.Storefront.Drivers;
using OrchardCore.ContentManagement;
using OrchardCore.ContentManagement.Display.ContentDisplay;
using OrchardCore.Data.Migration;
using OrchardCore.Environment.Shell;
using OrchardCore.Modules;

namespace OneBiz.Website.Storefront;

public sealed class Startup(IConfiguration configuration, ShellSettings shellSettings) : StartupBase
{
    /// <summary>Upper bound of one store call, including the host's standard resilience retries.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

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
        // a tenant-registered client. Calls are bounded by RequestTimeout instead and failures are never cached.
        services.AddHttpClient<MedusaStoreClient>(client => client.Timeout = RequestTimeout)
            .AddServiceDiscovery();
        services.AddScoped<StorefrontCatalog>();

        services.AddContentPart<ProductGridPart>()
            .UseDisplayDriver<ProductGridPartDisplayDriver>();
        services.AddDataMigration<Migrations>();
    }
}
