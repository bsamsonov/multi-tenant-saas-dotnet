using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using OneBiz.Platform.Data;
using OneBiz.Platform.Endpoints;
using OneBiz.Platform.Tenancy;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// The platform trusts only access tokens issued by Keycloak for the "onebiz-platform" audience.
// The gateway gets them through the OIDC login and forwards them as a Bearer header.
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = builder.Configuration["Jwt:Authority"]
            ?? throw new InvalidOperationException("Jwt:Authority is not configured.");
        options.Audience = builder.Configuration["Jwt:Audience"];
        options.MapInboundClaims = false;
        options.TokenValidationParameters.NameClaimType = "preferred_username";
    });
builder.Services.AddAuthorization();

builder.Services.AddDbContext<PlatformDbContext>(options =>
    options.UsePlatformDb(builder.Configuration.GetConnectionString("platformdb")
        ?? throw new InvalidOperationException("Connection string 'platformdb' is not configured.")));
builder.EnrichNpgsqlDbContext<PlatformDbContext>();

builder.Services.AddScoped<TenantContext>();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower)));

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

app.UseAuthentication();
app.UseAuthorization();

app.MapDefaultEndpoints();

app.MapGet("/", () => "OneBiz.Platform is running");

var api = app.MapGroup("/api").RequireAuthorization();
api.MapPlanEndpoints();

// Everything below runs inside a tenant. The filter rejects the request before the handler
// if the tenant is missing or the caller is not a member of it.
var tenantApi = api.MapGroup("").AddEndpointFilter<TenantResolutionFilter>();
tenantApi.MapMeEndpoints();
tenantApi.MapTenantEndpoints();

app.Run();
