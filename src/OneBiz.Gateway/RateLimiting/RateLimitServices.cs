namespace OneBiz.Gateway.RateLimiting;

internal static class RateLimitServices
{
    public static IServiceCollection AddTenantPlanRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RateLimitOptions>()
            .Bind(configuration.GetSection("RateLimits"))
            .Validate(options => options.Free > 0 && options.Growth > 0 && options.Pro > 0
                && options.Business > 0 && options.Enterprise > 0 && options.Anonymous > 0,
                "RateLimits must be positive requests per minute for every plan and anonymous callers.")
            .ValidateOnStart();
        services.AddRateLimiter(options => options.AddPolicy<string, TenantPlanRateLimiterPolicy>(TenantPlanRateLimiterPolicy.Name));
        return services;
    }
}
