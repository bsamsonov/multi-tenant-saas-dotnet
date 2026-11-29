using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Bff;
using OneBiz.Gateway.Commerce;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.Proxy;
using OneBiz.Gateway.RateLimiting;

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

builder.AddPlatformProxy()
    .AddWebsiteProxy();
builder.AddCommerceProxy();
builder.Services.AddCommerceAdminProxy();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// Public tenant websites under /sites and /sites/** are anonymous and must never run BFF CSRF, session
// authentication (which reads Redis), or tenant-plan lookup. UseWhen clones Properties, so mark authentication
// as configured on the root builder to stop WebApplication from auto-prepending a global AuthenticationMiddleware.
((IApplicationBuilder)app).Properties["__AuthenticationMiddlewareSet"] = true;
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments(WebsiteProxy.Prefix, StringComparison.OrdinalIgnoreCase),
    branch =>
    {
        // Reject API calls without the CSRF header before session authentication or tenant rate limiting.
        branch.UseBffCsrfHeader();
        branch.UseAuthentication();
        // Routing has selected endpoint metadata; authentication and the plan feature must precede the limiter.
        // Reject before authorization so exhausted budgets do not trigger another Platform entitlement check.
        branch.UseMiddleware<TenantPlanMiddleware>();
    });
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
