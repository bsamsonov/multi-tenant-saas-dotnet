using Microsoft.AspNetCore.HttpOverrides;
using OneBiz.Website;
using OrchardCore.Environment.Shell;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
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
// otherwise terminates unmatched requests with the default 200 status when the Default tenant has a prefix).
app.Use(async (context, next) =>
{
    var shellHost = context.RequestServices.GetRequiredService<IShellHost>();
    await shellHost.InitializeAsync();

    var runningShellTable = context.RequestServices.GetRequiredService<IRunningShellTable>();
    if (runningShellTable.Match(context.Request.Host, context.Request.Path, fallbackToDefault: false) is null)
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
