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
            .Validate(options => options.Sites > 0, "RateLimits:Sites must be positive.")
            .Validate(options => options.Billing > 0, "RateLimits:Billing must be positive.")
            .Validate(options => options.FailureCooldown > TimeSpan.Zero, "RateLimits:FailureCooldown must be positive.")
            .ValidateOnStart();
        services.AddMemoryCache();
        services.AddRateLimiter(options => options
            .AddPolicy<string, TenantPlanRateLimiterPolicy>(TenantPlanRateLimiterPolicy.Name)
            .AddPolicy<string, BillingRateLimiterPolicy>(BillingRateLimiterPolicy.Name)
            .AddPolicy<string, SitesRateLimiterPolicy>(SitesRateLimiterPolicy.Name));
        return services;
    }
}
