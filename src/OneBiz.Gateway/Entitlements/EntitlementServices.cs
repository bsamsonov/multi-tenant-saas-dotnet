using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace OneBiz.Gateway.Entitlements;

internal static class EntitlementServices
{
    public static IServiceCollection AddModuleEntitlements(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<EntitlementOptions>()
            .Bind(configuration.GetSection("Entitlements"))
            .Validate(options => options.GenerationRetention > TimeSpan.Zero
                && options.GenerationRetention > options.Expiration && options.GenerationRetention > options.LocalExpiration,
                "Entitlements:GenerationRetention must be positive and exceed both Expiration and LocalExpiration.")
            .ValidateOnStart();
        services.AddHybridCache();
        services.AddHttpClient<IEntitlementSource, PlatformEntitlementClient>(http =>
            http.BaseAddress = new Uri("https+http://platform"));
        services.AddScoped<IAuthorizationHandler, ModuleEntitlementHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, ModuleAuthorizationResultHandler>();
        services.AddAuthorization(options =>
        {
            // The module set is small and static; named policies also work on future YARP routes.
            foreach (var module in ModuleRoutes.Map.Values.Distinct(StringComparer.Ordinal))
            {
                options.AddPolicy(ModuleRoutes.Policy(module), policy => policy
                    .RequireAuthenticatedUser().AddRequirements(new ModuleEntitlementRequirement(module)));
            }
        });
        return services;
    }
}
