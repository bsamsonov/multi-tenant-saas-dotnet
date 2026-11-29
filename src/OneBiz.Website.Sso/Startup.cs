using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OrchardCore.Environment.Shell;
using OrchardCore.Modules;
using OrchardCore.Users.Handlers;

namespace OneBiz.Website.Sso;

public sealed class Startup(
    IConfiguration configuration,
    ShellSettings shellSettings,
    IShellHost shellHost,
    ILogger<Startup> logger) : StartupBase
{
    private const string AccessDeniedHtml =
        """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <title>Access denied</title>
        </head>
        <body>
            <h1>Access denied</h1>
            <p>You do not have access to the admin of this site.</p>
        </body>
        </html>
        """;

    private static readonly ConditionalWeakTable<IShellHost, StrongBox<int>> MissingConfigWarnings = [];

    public override void ConfigureServices(IServiceCollection services)
    {
        if (shellSettings.IsDefaultShell())
        {
            return;
        }

        var ssoOptions = new SiteSsoOptions();
        configuration.GetSection(SiteSsoOptions.SectionName).Bind(ssoOptions);

        if (!ssoOptions.IsConfigured)
        {
            var gate = MissingConfigWarnings.GetOrCreateValue(shellHost);
            if (Interlocked.Exchange(ref gate.Value, 1) == 0)
            {
                SiteSsoLog.MissingConfiguration(logger);
            }

            return;
        }

        var siteSlug = shellSettings.RequestUrlPrefix ?? string.Empty;

        services.AddScoped<IExternalLoginEventHandler, SiteExternalLoginEventHandler>();

        // Register the site admin OIDC scheme without overwriting Orchard's default cookie schemes or
        // pre-configured test metadata/handlers (e.g., BackchannelHttpHandler or Configuration).
        services.AddAuthentication()
            .AddOpenIdConnect(SiteSsoOptions.Scheme, SiteSsoOptions.DisplayName, options =>
            {
                options.Authority = ssoOptions.Authority!.Trim();
                options.ClientId = ssoOptions.ClientId!.Trim();
                options.ClientSecret = ssoOptions.ClientSecret!.Trim();
                options.RequireHttpsMetadata = ssoOptions.RequireHttpsMetadata;

                options.SignInScheme = IdentityConstants.ExternalScheme;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.CallbackPath = "/signin-oidc";
                options.SignedOutCallbackPath = "/signout-callback-oidc";
                options.MapInboundClaims = false;
                options.SaveTokens = false;
                options.GetClaimsFromUserInfoEndpoint = false;
                options.TokenValidationParameters.NameClaimType = "preferred_username";

                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add("profile");
                options.Scope.Add("email");
                // Plain "organization" returns an empty claim when a user belongs to multiple organizations.
                options.Scope.Add("organization:*");

                // The gateway's sites pipeline strips .AspNetCore.Correlation.* and .AspNetCore.OpenIdConnect.Nonce.*
                // cookies in both directions to isolate the BFF login flow, so tenant SSO uses distinct cookie names.
                options.CorrelationCookie.Name = SiteSsoOptions.CorrelationCookieName;
                options.CorrelationCookie.HttpOnly = true;
                options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
                options.CorrelationCookie.SameSite = SameSiteMode.None;

                options.NonceCookie.Name = SiteSsoOptions.NonceCookieName;
                options.NonceCookie.HttpOnly = true;
                options.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;
                options.NonceCookie.SameSite = SameSiteMode.None;

                var existingOnTokenValidated = options.Events?.OnTokenValidated;
                var existingOnRemoteFailure = options.Events?.OnRemoteFailure;
                options.Events ??= new OpenIdConnectEvents();

                options.Events.OnTokenValidated = async context =>
                {
                    if (existingOnTokenValidated is not null)
                    {
                        await existingOnTokenValidated(context);
                    }

                    var decision = SiteAdminAccess.Evaluate(
                        siteSlug,
                        context.TokenEndpointResponse?.AccessToken,
                        context.Principal);

                    if (!decision.Allowed)
                    {
                        var eventLogger = context.HttpContext.RequestServices
                            .GetRequiredService<ILogger<Startup>>();
                        SiteSsoLog.AccessDenied(
                            eventLogger,
                            siteSlug,
                            decision.Subject ?? "(missing)",
                            decision.FailureReason ?? "denied");
                        context.Fail($"Access denied: {decision.FailureReason}");
                    }
                };

                options.Events.OnRemoteFailure = async context =>
                {
                    if (existingOnRemoteFailure is not null)
                    {
                        await existingOnRemoteFailure(context);
                        if (context.Result?.Handled == true)
                        {
                            return;
                        }
                    }

                    var eventLogger = context.HttpContext.RequestServices
                        .GetRequiredService<ILogger<Startup>>();
                    SiteSsoLog.RemoteFailure(
                        eventLogger,
                        siteSlug,
                        context.Failure?.Message ?? "Remote authentication failed.");

                    context.HandleResponse();
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    context.Response.ContentType = "text/html; charset=utf-8";
                    await context.Response.WriteAsync(AccessDeniedHtml, context.HttpContext.RequestAborted);
                };
            });
    }
}

internal static class SiteSsoLog
{
    private static readonly Action<ILogger, Exception?> MissingConfigurationMessage =
        LoggerMessage.Define(
            LogLevel.Warning,
            new EventId(1, nameof(MissingConfiguration)),
            "OneBiz:SiteSso is not fully configured (Authority, ClientId, and ClientSecret are required); tenant admin single sign-on is disabled.");

    private static readonly Action<ILogger, string, string, string, Exception?> AccessDeniedMessage =
        LoggerMessage.Define<string, string, string>(
            LogLevel.Warning,
            new EventId(2, nameof(AccessDenied)),
            "Denied site admin SSO for tenant {Slug} (sub {Subject}): {Reason}.");

    private static readonly Action<ILogger, string, string, Exception?> RemoteFailureMessage =
        LoggerMessage.Define<string, string>(
            LogLevel.Warning,
            new EventId(3, nameof(RemoteFailure)),
            "Site admin SSO failed for tenant {Slug}: {Reason}.");

    public static void MissingConfiguration(ILogger logger) =>
        MissingConfigurationMessage(logger, null);

    public static void AccessDenied(ILogger logger, string slug, string subject, string reason) =>
        AccessDeniedMessage(logger, slug, subject, reason, null);

    public static void RemoteFailure(ILogger logger, string slug, string reason) =>
        RemoteFailureMessage(logger, slug, reason, null);
}
