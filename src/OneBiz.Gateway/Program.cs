using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Bff;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.Proxy;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Server-side session storage: the browser keeps only an opaque session id in a cookie,
// the tokens stay in Redis.
builder.AddRedisDistributedCache("redis");

builder.AddBffAuthentication();
builder.Services.AddModuleEntitlements(builder.Configuration);

builder.AddPlatformProxy();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();
app.UseBffCsrfHeader();

app.MapDefaultEndpoints();
app.MapBffEndpoints();
app.MapModuleEndpoints();
app.MapReverseProxy();

app.Run();
