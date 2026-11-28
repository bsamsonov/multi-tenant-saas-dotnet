using Microsoft.Extensions.Http.Resilience;

namespace OneBiz.Platform.Provisioning;

internal static class ProvisioningServices
{
    public static IServiceCollection AddTenantProvisioning(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<KeycloakProvisionerOptions>()
            .Bind(configuration.GetSection(KeycloakProvisionerOptions.Section))
            .Validate(options => options.IsValid,
                $"{KeycloakProvisionerOptions.Section} needs an absolute AdminUrl, Realm, ClientId and ClientSecret.")
            .ValidateOnStart();
        services.AddSingleton<KeycloakTokenCache>();

        // Replace the default resilience pipeline from ServiceDefaults with one that never retries POST.
        // Creating an organization is not idempotent: if a first attempt succeeds but its response is lost, a retry
        // gets 409 and the caller would be told the slug is taken by their own organization. A failed POST surfaces
        // as 502 instead and the user can try again. GET and DELETE (compensation) keep the standard retries.
        // RemoveAllResilienceHandlers is the documented way to override ConfigureHttpClientDefaults for one client;
        // it is still flagged as evaluation API (EXTEXP0001).
#pragma warning disable EXTEXP0001
        services.AddHttpClient<IOrganizationDirectory, KeycloakOrganizations>()
            .RemoveAllResilienceHandlers()
            .AddStandardResilienceHandler(options => options.Retry.DisableFor(HttpMethod.Post));
#pragma warning restore EXTEXP0001
        return services;
    }
}
