using Microsoft.AspNetCore.HttpOverrides;
using OneBiz.Contracts;
using OneBiz.Website;
using OrchardCore.Environment.Shell;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Fail fast on a malformed sites domain: every site shell is bound to {slug}.{domain}.
SiteHosts.NormalizeDomain(builder.Configuration["OneBiz:Sites:Domain"], "OneBiz:Sites:Domain");
builder.Services.AddHealthChecks()
    .AddCheck<DefaultTenantHealthCheck>("default-tenant");

// Bridge Aspire's websitedb connection string into Orchard Core's shared database and AutoSetup config.
var connectionString = builder.Configuration.GetConnectionString("websitedb");
if (!string.IsNullOrWhiteSpace(connectionString))
{
    if (string.IsNullOrWhiteSpace(builder.Configuration["OrchardCore:ConnectionString"]))
    {
        builder.Configuration["OrchardCore:ConnectionString"] = connectionString;
    }

    if (string.IsNullOrWhiteSpace(builder.Configuration["OrchardCore:OrchardCore_AutoSetup:Tenants:0:DatabaseConnectionString"]))
    {
        builder.Configuration["OrchardCore:OrchardCore_AutoSetup:Tenants:0:DatabaseConnectionString"] = connectionString;
    }
}

builder.Services
    .AddOrchardCms()
    .AddSetupFeatures("OrchardCore.AutoSetup");

builder.Services.AddHostedService<DefaultTenantAutoSetupService>();

var app = builder.Build();

// Process forwarded headers from the gateway before Orchard Core resolves tenants and builds URLs
// on the public sites origin. Trust loopback by default plus configured peers.
app.UseForwardedHeaders(ForwardedHeadersConfiguration.Create(builder.Configuration));

// Map Aspire /health and /alive before Orchard Core's tenant middleware so direct health probes are never
// routed into a tenant. Proxied requests (detected from the X-Original-* headers recorded by
// ForwardedHeadersMiddleware or a forwarded PathBase) must bypass host endpoints and go through tenant matching.
app.UseRouting();
app.MapDefaultEndpoints();
app.Use(async (context, next) =>
{
    var isProxied = IsProxiedRequest(context.Request);
    if (!isProxied && context.GetEndpoint() is { RequestDelegate: { } endpoint })
    {
        await endpoint(context);
        return;
    }

    if (isProxied && context.GetEndpoint() is not null)
    {
        context.SetEndpoint(null);
    }

    await next(context);
});

app.UseStaticFiles();

// Return 404 when no Orchard Core tenant matches the request prefix (Orchard's container middleware
// otherwise terminates unmatched requests with the default 200 status when the Default tenant has a prefix),
// or when a matched non-Default shell is not Running (uninitialized, initializing, or disabled) so Orchard's
// interactive setup wizard is never publicly routable. A non-Default shell is also served only on its own host: a shell
// matched only by its URL prefix (not yet moved to its host) would put two sites on one browser origin.
// Keep the Default tenant's own behavior unchanged.
app.Use(async (context, next) =>
{
    var shellHost = context.RequestServices.GetRequiredService<IShellHost>();
    await shellHost.InitializeAsync();

    var runningShellTable = context.RequestServices.GetRequiredService<IRunningShellTable>();
    var matchedShell = runningShellTable.Match(context.Request.Host, context.Request.Path, fallbackToDefault: false);
    if (matchedShell is null || !SiteShellAccess.IsServable(matchedShell, context.Request.Host))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next(context);
});

app.UseOrchardCore();

app.Run();

static bool IsProxiedRequest(HttpRequest request) =>
    request.PathBase.HasValue
    || request.Headers.ContainsKey(ForwardedHeadersDefaults.XOriginalHostHeaderName)
    || request.Headers.ContainsKey(ForwardedHeadersDefaults.XOriginalForHeaderName)
    || request.Headers.ContainsKey(ForwardedHeadersDefaults.XOriginalProtoHeaderName);
