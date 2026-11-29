using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OneBiz.Platform.Auth;
using OneBiz.Platform.Billing;
using OneBiz.Platform.Commerce;
using OneBiz.Platform.Crm;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Tenancy;
using OneBiz.Platform.Endpoints;
using OneBiz.Platform.Messaging;
using OneBiz.Platform.Notifications;
using OneBiz.Platform.Provisioning;
using OneBiz.Platform.Reports;
using OneBiz.Platform.Tenancy;
using OneBiz.Platform.Websites;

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
builder.Services.AddAuthorization(options => options.AddPolicy(RealmRoles.TenantAdmin, policy =>
    policy.RequireAuthenticatedUser().RequireAssertion(context => RealmRoles.HasRole(context.User, "tenant-admin"))));
builder.Services.TryAddSingleton(TimeProvider.System);

// Connects as the least-privilege role onebiz_app (see the AppHost), so PostgreSQL RLS applies.
// The interceptor is scoped like the request: it reads this request's TenantContext.
builder.Services.AddScoped<TenantContext>();
builder.Services.AddScoped<ICurrentTenant>(sp => sp.GetRequiredService<TenantContext>());
builder.Services.AddScoped<TenantConnectionInterceptor>();
builder.Services.AddDbContext<PlatformDbContext>((sp, options) => options
    .UsePlatformDb(builder.Configuration.GetConnectionString("platformdb")
        ?? throw new InvalidOperationException("Connection string 'platformdb' is not configured."))
    .AddInterceptors(sp.GetRequiredService<TenantConnectionInterceptor>()));
builder.EnrichNpgsqlDbContext<PlatformDbContext>();
builder.Services.AddScoped<ICommerceProjection, CommerceProjection>();
builder.Services.AddScoped<ICommissionLedger, CommissionLedger>();
builder.Services.AddSingleton<IValidateOptions<CrmOptions>, CrmOptionsValidator>();
builder.Services.AddOptions<CrmOptions>()
    .BindConfiguration(CrmOptions.Section)
    .ValidateOnStart();
builder.Services.AddScoped<CustomerInsights>();
builder.Services.AddScoped<ReportSummaryQuery>();
builder.Services.AddOrderNotifications();
builder.AddPlatformMessaging();
builder.Services.AddTenantProvisioning(builder.Configuration);
builder.Services.AddWebsiteProvisioning(builder.Configuration);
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
// Signup runs before the caller has a tenant, so it sits outside the tenant filter.
api.MapSignupEndpoints();

// Everything below runs inside a tenant. The filter rejects the request before the handler
// if the tenant is missing or the caller is not a member of it.
var tenantApi = api.MapGroup("").AddEndpointFilter<TenantResolutionFilter>();
tenantApi.MapMeEndpoints();
tenantApi.MapTenantEndpoints();
tenantApi.MapSubscriptionEndpoints();
tenantApi.MapCommerceEndpoints();
tenantApi.MapBillingEndpoints();
tenantApi.MapCrmEndpoints();
tenantApi.MapReportEndpoints();

app.Run();
