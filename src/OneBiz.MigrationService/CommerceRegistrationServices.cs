using Microsoft.Extensions.Options;

namespace OneBiz.MigrationService;

internal static class CommerceRegistrationServices
{
    public static IServiceCollection AddCommerceStoreRegistration(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<CommerceRegistrationOptions>, CommerceRegistrationOptionsValidator>();
        services.AddOptions<CommerceRegistrationOptions>()
            .Configure(options => configuration.GetSection(CommerceRegistrationOptions.Section).Bind(options.Stores))
            .ValidateOnStart();

        // Service discovery and standard resilience come from AddServiceDefaults().
        services.AddHttpClient<ICommerceStoreAdmin, MedusaStoreAdmin>();
        services.AddScoped<CommerceStoreRegistrar>();
        return services;
    }
}
