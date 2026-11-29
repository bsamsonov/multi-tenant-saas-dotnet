using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OneBiz.Contracts;
using OrchardCore.Environment.Shell;
using OrchardCore.Modules;
using OrchardCore.Users;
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

        var ssoSection = configuration.GetSection(SiteSsoOptions.SectionName);
        var ssoOptions = new SiteSsoOptions();
        ssoSection.Bind(ssoOptions);
        ssoOptions.Validate();

        services.AddOptions<SiteSsoOptions>()
            .Bind(ssoSection)
            .Validate(
                options => options.SessionLifetime > TimeSpan.Zero,
                $"{SiteSsoOptions.SectionName}:SessionLifetime must be greater than zero.");

        // Enforce SSO-only sign-in and bounded non-persistent admin sessions on every site tenant,
        // independent of Orchard's LoginSettings.DisableLocalLogin setting or OIDC configuration state.
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<SecurityStampValidatorOptions>()
            .Configure<TimeProvider>((options, timeProvider) => options.TimeProvider ??= timeProvider);
        services.Replace(ServiceDescriptor.Scoped<SignInManager<IUser>, SiteSignInManager>());
        services.AddSingleton<IPostConfigureOptions<CookieAuthenticationOptions>, SiteCookieAuthenticationPostConfigure>();

        if (!ssoOptions.IsConfigured)
        {
            var gate = MissingConfigWarnings.GetOrCreateValue(shellHost);
            if (Interlocked.Exchange(ref gate.Value, 1) == 0)
            {
                SiteSsoLog.MissingConfiguration(logger);
            }

            return;
        }

        // The slug is persisted in the shell settings; shells not yet migrated to host-based sites still carry it as their prefix.
        var siteSlug = SiteHosts.ResolveSlug(shellSettings[SiteHosts.SlugSettingKey], shellSettings.RequestUrlPrefix);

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
                // Each site is served at the root of its own host ({slug}.{domain}), so these paths carry no tenant prefix.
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
                        var reason = decision.FailureReason ?? "denied";
                        if (decision.Outcome == SiteAdminAccessOutcome.Denied)
                        {
                            var eventLogger = context.HttpContext.RequestServices
                                .GetRequiredService<ILogger<Startup>>();
                            SiteSsoLog.AccessDenied(
                                eventLogger,
                                siteSlug,
                                decision.Subject ?? "(missing)",
                                reason);
                            context.Fail(new SiteAdminAccessDeniedException(reason));
                            return;
                        }

                        context.Fail(new SiteAdminProtocolFailureException(reason));
                        return;
                    }

                    var clock = context.HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
                    context.Properties ??= new AuthenticationProperties();
                    SiteSsoSession.WriteTimestamp(context.Properties, clock.GetUtcNow());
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
                    context.Response.ContentType = "text/html; charset=utf-8";

                    if (IsAccessDeniedFailure(context.Failure))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await context.Response.WriteAsync(AccessDeniedHtml, context.HttpContext.RequestAborted);
                        return;
                    }

                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync(BuildSignInFailedHtml(context.Request.PathBase), context.HttpContext.RequestAborted);
                };
            });
    }

    private static bool IsAccessDeniedFailure(Exception? failure) =>
        failure is SiteAdminAccessDeniedException
        || failure?.InnerException is SiteAdminAccessDeniedException;

    /// <summary>Sites live at the root of their host, so the PathBase is empty except for a shell not yet migrated from a URL prefix.</summary>
    private static string BuildSignInFailedHtml(PathString pathBase)
    {
        var adminPath = System.Net.WebUtility.HtmlEncode($"{pathBase.Value}/admin");

        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <title>Sign-in failed</title>
            </head>
            <body>
                <h1>Sign-in failed</h1>
                <p>Sign-in failed. Please try again.</p>
                <p><a href="{{adminPath}}">Return to admin sign-in</a></p>
            </body>
            </html>
            """;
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
