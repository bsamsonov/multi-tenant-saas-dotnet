using OneBiz.Platform.Provisioning;

namespace OneBiz.Platform.Websites;

internal static class WebsiteProvisioningServices
{
    public const string TokenCacheKey = "website-provisioner";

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

        services.AddSingleton<SiteReconciliationLock>();
        services.AddSingleton<SiteStateReader>();
        services.AddScoped<ISiteReconciler, SiteReconciler>();
        services.AddSingleton<SiteResyncService>();
        services.AddHostedService(sp => sp.GetRequiredService<SiteResyncService>());
        return services;
    }
}
