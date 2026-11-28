using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Caching.Hybrid;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.RateLimiting;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;

namespace OneBiz.Gateway.Proxy;

/// <summary>
/// /api/platform/** → Platform /api/**. The gateway swaps the session cookie for the user's access token
/// and adds the selected tenant. Whatever the browser sent in Authorization or X-Tenant-Id is dropped.
/// </summary>
internal static class PlatformProxy
{
    private const string RouteId = "platform";
    private const string BillingRouteId = "platform-billing";
    private const string ReportsRouteId = "platform-reports";
    private const string TenantHeader = "X-Tenant-Id";

    public static WebApplicationBuilder AddPlatformProxy(this WebApplicationBuilder builder)
    {
        var routes = CreateRoutes();

        ClusterConfig[] clusters =
        [
            new()
            {
                ClusterId = RouteId,
                // Resolved by Aspire service discovery: prefer https, fall back to http.
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["platform"] = new() { Address = "https+http://platform" },
                },
            },
        ];

        builder.Services.AddReverseProxy()
            .LoadFromMemory(routes, clusters)
            .AddServiceDiscoveryDestinationResolver()
            .AddTransforms(context =>
            {
                if (context.Route.RouteId is not (RouteId or BillingRouteId or ReportsRouteId))
                {
                    return;
                }

                context.RequestTransforms.Add(new RequestHeaderRemoveTransform("Cookie"));
                context.RequestTransforms.Add(new RequestHeaderRemoveTransform(TenantHeader));
                context.AddRequestTransform(AttachUserContextAsync);
                context.AddResponseTransform(InvalidateEntitlementsAsync);
            });

        return builder;
    }

    internal static RouteConfig[] CreateRoutes() =>
        [
            new()
            {
                RouteId = RouteId,
                ClusterId = RouteId,
                AuthorizationPolicy = "default",
                RateLimiterPolicy = TenantPlanRateLimiterPolicy.Name,
                Match = new RouteMatch { Path = "/api/platform/{**rest}" },
                Transforms = [new Dictionary<string, string> { ["PathPattern"] = "/api/{**rest}" }],
            },
            new()
            {
                // Put billing before the catch-all so upgrades stay reachable after the tenant spends its budget.
                // The billing policy bounds abuse per user.
                Order = -1,
                RouteId = BillingRouteId,
                ClusterId = RouteId,
                AuthorizationPolicy = "default",
                RateLimiterPolicy = BillingRateLimiterPolicy.Name,
                Match = new RouteMatch { Path = "/api/platform/subscription", Methods = ["POST"] },
                Transforms = [new Dictionary<string, string> { ["PathPattern"] = "/api/subscription" }],
            },
            new()
            {
                // Reports are a plan module: the module policy returns the standard upgrade problem when the plan lacks it.
                Order = -1,
                RouteId = ReportsRouteId,
                ClusterId = RouteId,
                AuthorizationPolicy = ModuleRoutes.Policy("reports"),
                RateLimiterPolicy = TenantPlanRateLimiterPolicy.Name,
                Match = new RouteMatch { Path = "/api/platform/reports/{**rest}" },
                Transforms = [new Dictionary<string, string> { ["PathPattern"] = "/api/reports/{**rest}" }],
            },
        ];

    internal static async ValueTask InvalidateEntitlementsAsync(ResponseTransformContext transform)
    {
        var http = transform.HttpContext;
        if (!HttpMethods.IsPost(http.Request.Method)
            || !string.Equals(http.Request.Path.Value?.TrimEnd('/'), "/api/platform/subscription", StringComparison.OrdinalIgnoreCase)
            || transform.ProxyResponse?.IsSuccessStatusCode != true)
        {
            return;
        }

        var auth = await http.AuthenticateAsync();
        if (auth.Properties is not null && TenantSelection.Get(auth.Properties) is { } tenant)
        {
            // Invalidate before replying for read-your-writes, even if the browser disconnects.
            // The event also covers other gateway instances and changes made directly on Platform.
            await PlatformEntitlementClient.InvalidateAsync(tenant,
                http.RequestServices.GetRequiredService<HybridCache>(),
                http.RequestServices.GetRequiredService<IEntitlementGenerations>(), CancellationToken.None);
        }
    }

    private static async ValueTask AttachUserContextAsync(RequestTransformContext transform)
    {
        var auth = await transform.HttpContext.AuthenticateAsync();
        var accessToken = auth.Properties?.GetTokenValue("access_token");
        if (accessToken is not null)
        {
            transform.ProxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        if (auth.Properties is not null && TenantSelection.Get(auth.Properties) is { } tenant)
        {
            transform.ProxyRequest.Headers.Add(TenantHeader, tenant);
        }
    }
}
