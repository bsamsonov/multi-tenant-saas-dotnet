using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication;
using OneBiz.Gateway.Auth;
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
    private const string TenantHeader = "X-Tenant-Id";

    public static WebApplicationBuilder AddPlatformProxy(this WebApplicationBuilder builder)
    {
        RouteConfig[] routes =
        [
            new()
            {
                RouteId = RouteId,
                ClusterId = RouteId,
                AuthorizationPolicy = "default",
                Match = new RouteMatch { Path = "/api/platform/{**rest}" },
                Transforms = [new Dictionary<string, string> { ["PathPattern"] = "/api/{**rest}" }],
            },
        ];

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
                if (context.Route.RouteId != RouteId)
                {
                    return;
                }

                context.RequestTransforms.Add(new RequestHeaderRemoveTransform("Cookie"));
                context.RequestTransforms.Add(new RequestHeaderRemoveTransform(TenantHeader));
                context.AddRequestTransform(AttachUserContextAsync);
            });

        return builder;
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
