using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OrchardCore.Modules;
using OrchardCore.Setup;

namespace OneBiz.Website.Provisioning;

internal static class ProvisioningAuthentication
{
    public const string Scheme = "OneBizProvisioning";
    public const string Policy = "OneBizProvisioning";
    public const string DefaultAudience = "onebiz-website";
    public const string DefaultClientId = "onebiz-site-provisioner";
}

public sealed class Startup(IConfiguration configuration) : StartupBase
{
    public override void ConfigureServices(IServiceCollection services)
    {
        var section = configuration.GetSection("OneBiz:Provisioning");
        var authority = section["Authority"]?.Trim();
        var audience = section["Audience"]?.Trim();
        if (string.IsNullOrWhiteSpace(audience))
        {
            audience = ProvisioningAuthentication.DefaultAudience;
        }

        var clientId = section["ClientId"]?.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            clientId = ProvisioningAuthentication.DefaultClientId;
        }

        var hasAuthority = !string.IsNullOrWhiteSpace(authority);

        services.AddSetup();
        services.TryAddSingleton<ITablePrefixGenerator, RandomTablePrefixGenerator>();
        services.TryAddSingleton<IDemoShopRunner, DemoShopRunner>();
        services.AddScoped<SiteProvisioningService>();
        services.AddSingleton<MissingAuthorityWarning>();

        // Register the JWT bearer scheme without changing Orchard's default cookie scheme.
        // Do not overwrite options.Configuration or replace TokenValidationParameters so host-level
        // test overrides (services.Configure<JwtBearerOptions>("OneBizProvisioning", ...)) stay intact.
        services.AddAuthentication()
            .AddJwtBearer(ProvisioningAuthentication.Scheme, options =>
            {
                if (hasAuthority)
                {
                    options.Authority = authority;
                }

                options.Audience = audience;
                options.MapInboundClaims = false;

                var existingOnMessageReceived = options.Events?.OnMessageReceived;
                options.Events ??= new JwtBearerEvents();
                options.Events.OnMessageReceived = async context =>
                {
                    if (!hasAuthority)
                    {
                        context.HttpContext.RequestServices
                            .GetRequiredService<MissingAuthorityWarning>()
                            .LogOnce();
                        context.Fail("Provisioning authentication authority is not configured.");
                        return;
                    }

                    if (existingOnMessageReceived is not null)
                    {
                        await existingOnMessageReceived(context);
                    }
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(ProvisioningAuthentication.Policy, policy =>
            {
                policy.AddAuthenticationSchemes(ProvisioningAuthentication.Scheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context =>
                    hasAuthority
                    && string.Equals(context.User.FindFirst("azp")?.Value, clientId, StringComparison.Ordinal));
            });
    }

    public override void Configure(IApplicationBuilder app, IEndpointRouteBuilder routes, IServiceProvider serviceProvider) =>
        routes.MapSiteProvisioningEndpoints();
}

internal sealed partial class MissingAuthorityWarning(ILogger<MissingAuthorityWarning> logger)
{
    private int _logged;

    public void LogOnce()
    {
        if (Interlocked.Exchange(ref _logged, 1) == 0)
        {
            LogMissingAuthority(logger);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "OneBiz:Provisioning:Authority is not configured; all website provisioning API requests will be rejected.")]
    private static partial void LogMissingAuthority(ILogger logger);
}
