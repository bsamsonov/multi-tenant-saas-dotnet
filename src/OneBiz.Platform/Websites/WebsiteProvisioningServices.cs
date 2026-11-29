using Npgsql;
using OneBiz.Platform.Provisioning;

namespace OneBiz.Platform.Websites;

internal static class WebsiteProvisioningServices
{
    public const string TokenCacheKey = "website-provisioner";
    public const string LockDataSourceKey = "website-reconciliation-lock";

    public static IServiceCollection AddWebsiteProvisioning(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WebsiteProvisionerOptions>()
            .Bind(configuration.GetSection(WebsiteProvisionerOptions.Section))
            .Validate(options => options.IsValid,
                $"{WebsiteProvisionerOptions.Section} needs an absolute BaseUrl, ClientId and ClientSecret.")
            .ValidateOnStart();

        // Dedicated token cache instance so website-audience tokens stay separate from Keycloak admin API tokens.
        services.AddKeyedSingleton<KeycloakTokenCache>(TokenCacheKey);

        // PUT /host/api/onebiz/sites/{slug} is idempotent, so keeping the standard resilience handler with retries
        // from ServiceDefaults is safe here (unlike non-idempotent organization creation POST in ProvisioningServices).
        services.AddHttpClient<IWebsiteSites, WebsiteSitesClient>();

        // Dedicated connection pool for session-level advisory locks so holding a lock never starves the main
        // platformdb pool needed by SiteStateReader.
        services.AddKeyedSingleton<NpgsqlDataSource>(LockDataSourceKey, (sp, _) =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var connectionString = config.GetConnectionString("platformdb")
                ?? throw new InvalidOperationException("Connection string 'platformdb' is not configured.");
            return SiteReconciliationLock.CreateDataSource(connectionString);
        });
        services.AddSingleton<SiteReconciliationLock>();
        services.AddSingleton<SiteStateReader>();
        services.AddSingleton<ISiteStateReader>(sp => sp.GetRequiredService<SiteStateReader>());
        services.AddScoped<ISiteReconciler, SiteReconciler>();
        services.AddSingleton<SiteResyncService>();
        services.AddHostedService(sp => sp.GetRequiredService<SiteResyncService>());
        return services;
    }
}
