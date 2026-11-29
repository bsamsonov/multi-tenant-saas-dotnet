using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Bff;
using OneBiz.Gateway.Commerce;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.Proxy;
using OneBiz.Gateway.RateLimiting;
using OneBiz.Gateway.Shell;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Server-side session storage: the browser keeps only an opaque session id in a cookie,
// the tokens stay in Redis.
builder.AddRedisDistributedCache("redis");

builder.AddBffAuthentication();
builder.Services.AddModuleEntitlements(builder.Configuration);
builder.Services.AddSingleton<IEntitlementGenerations, EntitlementGenerations>();
builder.AddEntitlementMessaging();
builder.Services.AddTenantPlanRateLimiting(builder.Configuration);
builder.Services.AddShell(builder.Configuration);

builder.AddPlatformProxy()
    .AddWebsiteProxy(builder.Configuration);
builder.AddCommerceProxy();
builder.Services.AddCommerceAdminProxy();

var app = builder.Build();
var websiteOrigin = app.Services.GetRequiredService<WebsitePublicOrigin>();

// Sites origin (https://{slug}.dev.localhost:7010): isolated pipeline selected by listener port; the Host header then selects the site.
// Enforced once before static files, routing, BFF CSRF/auth, tenant-plan lookup, or any app-origin endpoints.
app.MapWhen(
    websiteOrigin.IsSitesListener,
    sitesApp => sitesApp.UseWebsiteSitesOrigin(websiteOrigin));

// App listener (e.g. https://localhost:7008): reject requests carrying the sites authority as Host.
app.Use(async (context, next) =>
{
    if (websiteOrigin.IsSitesHost(context.Request))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    await next(context);
});

// App origin: BFF, APIs, apps, static shell, and /sites/{slug} compatibility redirects.
// The shell's production build comes from Shell:Root (not wwwroot) and is served before routing, CSRF and auth.
app.UseShellFiles();
app.UseRouting();
// The SPA index for client routes: only where routing matched no endpoint, so 404/405 answers stay as without the shell.
app.UseShellIndex();

// Reject API calls without the CSRF header before session authentication or tenant rate limiting.
app.UseBffCsrfHeader();
app.UseAuthentication();
// A tab that still shows another tenant than the session's gets 409 before any plan lookup, permit, entitlement call or proxying.
app.UseTenantPrecondition();
// A Medusa admin document opened for another tenant than the session's gets 409 before the plan and role answers (step 6.6).
app.UseCommerceAdminLaunchCheck();
// Routing has selected endpoint metadata; authentication and the plan feature must precede the limiter.
// Reject before authorization so exhausted budgets do not trigger another Platform entitlement check.
app.UseMiddleware<TenantPlanMiddleware>();
app.UseRateLimiter();
app.UseAuthorization();

app.MapDefaultEndpoints();
app.MapBffEndpoints();
app.MapModuleEndpoints();
app.MapCommerceProxy();
app.MapCommerceAdminProxy();
app.MapWebsiteProxy();
app.MapReverseProxy();

app.Run();
