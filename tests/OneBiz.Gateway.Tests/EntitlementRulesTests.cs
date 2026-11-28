using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.Proxy;
using OneBiz.Gateway.RateLimiting;

namespace OneBiz.Gateway.Tests;

public sealed class EntitlementRulesTests
{
    [Fact]
    public void ModuleEntryPointsUseStableModuleIds()
    {
        Assert.Equal(5, ModuleRoutes.Map.Count);
        Assert.Equal("website", ModuleRoutes.Map["storefront"]);
        Assert.Equal("commerce", ModuleRoutes.Map["commerce"]);
        Assert.Equal("crm", ModuleRoutes.Map["crm"]);
        Assert.Equal("inventory", ModuleRoutes.Map["inventory"]);
        Assert.Equal("reports", ModuleRoutes.Map["reports"]);
        Assert.False(ModuleRoutes.Map.ContainsKey("unknown"));
    }

    [Fact]
    public async Task EveryModuleRouteRequiresItsNamedPolicy()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddModuleEntitlements(builder.Configuration);
        await using var app = builder.Build();
        app.MapModuleEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).Cast<RouteEndpoint>().ToList();
        Assert.Equal(ModuleRoutes.Map.Count, endpoints.Count);
        foreach (var (segment, module) in ModuleRoutes.Map)
        {
            var endpoint = Assert.Single(endpoints, e => e.RoutePattern.RawText == $"/apps/{segment}/{{**rest}}");
            Assert.Equal(ModuleRoutes.Policy(module), Assert.Single(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()).Policy);
            Assert.Equal(TenantPlanRateLimiterPolicy.Name, endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);
            var policy = await app.Services.GetRequiredService<IAuthorizationPolicyProvider>().GetPolicyAsync(ModuleRoutes.Policy(module));
            Assert.NotNull(policy);
            Assert.Equal(module, Assert.Single(policy.Requirements.OfType<ModuleEntitlementRequirement>()).Module);
        }
    }

    [Fact]
    public void OnlyThePlatformReportsRoutesRequireTheReportsModule()
    {
        var routes = PlatformProxy.CreateRoutes();

        var reports = Assert.Single(routes, r => r.AuthorizationPolicy == ModuleRoutes.Policy("reports"));
        Assert.Equal("/api/platform/reports/{**rest}", reports.Match.Path);
        Assert.Equal(TenantPlanRateLimiterPolicy.Name, reports.RateLimiterPolicy);
        Assert.Equal("/api/reports/{**rest}", Assert.Single(reports.Transforms!)["PathPattern"]);
        Assert.All(routes.Where(r => r.RouteId != reports.RouteId), r => Assert.Equal("default", r.AuthorizationPolicy));
        Assert.Contains(routes, r => r.Match.Path == "/api/platform/{**rest}");
    }

    [Theory]
    [InlineData("crm", true)]
    [InlineData("website", false)]
    [InlineData("CRM", false)]
    public void EntitlementsRequireAnExactModule(string module, bool expected)
    {
        var entitlements = new TenantEntitlements("bakery-a", "free", new HashSet<string> { "crm", "commerce" });

        Assert.Equal(expected, EntitlementRules.HasModule(entitlements, module));
    }

    [Theory]
    [InlineData("website", "growth")]
    [InlineData("reports", "pro")]
    [InlineData("missing", null)]
    public void UpgradeUsesCatalogSortOrderRatherThanInputOrderOrCustomPricing(string module, string? expected)
    {
        EntitlementPlan[] plans =
        [
            new("enterprise", 5, ["website", "reports"]),
            new("pro", 3, ["website", "reports"]),
            new("growth", 2, ["website"]),
            new("free", 1, ["crm"]),
        ];

        Assert.Equal(expected, EntitlementRules.UpgradeTo(plans, module));
        Assert.Null(EntitlementRules.UpgradeTo([], module));
    }
}
