using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OneBiz.Gateway.Bff;

namespace OneBiz.Gateway.Auth;

internal static class BffAuthentication
{
    // __Host- prefix: the browser accepts the cookie only with Secure, Path=/ and no Domain.
    public const string SessionCookieName = "__Host-onebiz";

    public static WebApplicationBuilder AddBffAuthentication(this WebApplicationBuilder builder)
    {
        var oidc = builder.Configuration.GetSection("Oidc");

        builder.Services.AddSingleton<SessionTenantStore>();
        builder.Services.AddSingleton<DistributedCacheTicketStore>();
        builder.Services.AddSingleton<ITicketStore>(sp => sp.GetRequiredService<DistributedCacheTicketStore>());
        builder.Services.AddSingleton<BackchannelLogoutValidator>();
        builder.Services.AddSingleton<TokenRefresher>();
        builder.Services.AddSingleton(TimeProvider.System);

        builder.Services
            .AddAuthentication(options =>
            {
                // Who are you? Read the session cookie. Not logged in? Send to Keycloak.
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(options =>
            {
                options.Cookie.Name = SessionCookieName;
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = true;

                options.Events.OnValidatePrincipal = context =>
                    context.HttpContext.RequestServices.GetRequiredService<TokenRefresher>().RefreshIfNeededAsync(context);

                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            })
            .AddOpenIdConnect(options =>
            {
                options.Authority = oidc["Authority"]
                    ?? throw new InvalidOperationException("Oidc:Authority is not configured.");
                options.ClientId = oidc["ClientId"];
                options.ClientSecret = oidc["ClientSecret"];

                // Authorization Code flow with PKCE. The code is exchanged for tokens on the back channel,
                // the browser never sees the access token.
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.SaveTokens = true;
                options.GetClaimsFromUserInfoEndpoint = false;
                options.MapInboundClaims = false;
                options.TokenValidationParameters.NameClaimType = "preferred_username";

                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add("profile");
                options.Scope.Add("email");
                // Keycloak Organizations: put every organization (tenant) of the user into the "organization" claim.
                // Plain "organization" would mean "pick one", and with two memberships the claim comes back empty.
                options.Scope.Add("organization:*");

                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    // An API call without a session gets 401, not a redirect to the login page.
                    if (BffPaths.IsApiCall(context.Request))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.HandleResponse();
                    }

                    return Task.CompletedTask;
                };

                options.Events.OnTicketReceived = async context =>
                {
                    if (context.Properties is null)
                    {
                        return;
                    }

                    // The immutable id keys the selection apart from the ticket (SessionTenantStore); every renewal of
                    // the ticket writes the same value back. The id is fresh, so nobody else knows it and the write below
                    // cannot race a switch. It is done here, not in the ticket store: for a re-login on a request that
                    // still carries the old cookie the cookie handler renews instead of storing a new ticket.
                    var sessionId = TenantSelection.NewSessionId();
                    TenantSelection.SetSessionId(context.Properties, sessionId);

                    // Start in the first tenant the user belongs to. The tenant switcher changes it later.
                    var tenants = TenantClaims.Tenants(context.Principal);
                    if (tenants.Count > 0)
                    {
                        await context.HttpContext.RequestServices.GetRequiredService<SessionTenantStore>()
                            .SetAsync(sessionId, tenants[0], context.HttpContext.RequestAborted);
                    }
                };
            });

        // The cookie handler needs the ticket store, which comes from DI.
        builder.Services
            .AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Configure<ITicketStore>((options, store) => options.SessionStore = store);

        return builder;
    }
}
