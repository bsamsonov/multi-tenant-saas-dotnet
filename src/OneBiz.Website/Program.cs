using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using OrchardCore.Environment.Shell;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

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
    .AddSetupFeatures("OrchardCore.AutoSetup")
    // Aspire generates alphanumeric secrets (Special = false); allow them for the host admin password.
    .ConfigureServices(services =>
        services.Configure<IdentityOptions>(options => options.Password.RequireNonAlphanumeric = false));

var app = builder.Build();

// Process forwarded headers (including X-Forwarded-Prefix from the gateway) before Orchard Core
// resolves tenants and builds URLs under /sites/{slug}/.
var forwardedHeaders = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost
        | ForwardedHeaders.XForwardedPrefix,
};
// The website host is internal behind the gateway; trust forwarded headers from gateway endpoints.
forwardedHeaders.KnownIPNetworks.Clear();
forwardedHeaders.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeaders);

// Map Aspire /health and /alive before Orchard Core's tenant middleware so health checks are never
// routed into a tenant or swallowed when no shell matches.
app.UseRouting();
app.MapDefaultEndpoints();
app.Use(async (context, next) =>
{
    if (context.GetEndpoint() is { RequestDelegate: { } endpoint })
    {
        await endpoint(context);
        return;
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
