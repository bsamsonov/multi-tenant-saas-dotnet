using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Bff;
using OneBiz.Gateway.RateLimiting;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;

namespace OneBiz.Gateway.Proxy;

/// <summary>
/// <c>/sites/{slug}/**</c> → Orchard Core website host <c>/{slug}/**</c> with <c>X-Forwarded-Prefix: /sites</c>.
/// Public tenant sites are anonymous and isolated from the BFF session: the gateway session cookie,
/// <c>Authorization</c>, <c>X-Tenant-Id</c>, and <c>X-CSRF</c> are never forwarded, while the website's own cookies
/// remain intact. The host-only Default tenant (<c>/sites/host/**</c>) and bare <c>/sites</c> / <c>/sites/</c> are
/// rejected with 404 before forwarding.
/// </summary>
internal static class WebsiteProxy
{
    public const string Prefix = "/sites";
    private const string RouteId = "website";
    private const string TenantHeader = "X-Tenant-Id";

    public static IReverseProxyBuilder AddWebsiteProxy(this IReverseProxyBuilder proxy)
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
                    ["website"] = new() { Address = "https+http://website" },
                },
            },
        ];

        // Register a dedicated IProxyConfigProvider instance so LoadFromMemory on PlatformProxy is not overwritten.
        proxy.Services.AddSingleton<IProxyConfigProvider>(new InMemoryConfigProvider(routes, clusters));
        proxy.AddTransforms(context =>
            {
                if (context.Route.RouteId != RouteId)
                {
                    return;
                }

                context.UseDefaultForwarders = false;
                context.AddXForwardedFor(action: ForwardedTransformActions.Set);
                context.AddXForwardedProto(action: ForwardedTransformActions.Set);
                context.AddXForwardedHost(action: ForwardedTransformActions.Set);
                context.AddRequestHeader("X-Forwarded-Prefix", Prefix, append: false);
                context.RequestTransforms.Add(new RequestHeaderRemoveTransform("Authorization"));
                context.RequestTransforms.Add(new RequestHeaderRemoveTransform(TenantHeader));
                context.RequestTransforms.Add(new RequestHeaderRemoveTransform(CsrfHeaderMiddleware.HeaderName));
                context.AddRequestTransform(StripGatewaySessionCookieAsync);
            });

        return proxy;
    }

    public static IEndpointRouteBuilder MapWebsiteProxy(this IEndpointRouteBuilder routes)
    {
        // Bare /sites and /sites/ name no tenant; /sites/host/** is the host-only Default tenant and must stay internal.
        // Route matching is case-insensitive and takes precedence over YARP's /sites/{**rest} catch-all.
        routes.Map(Prefix, () => TypedResults.NotFound())
            .AllowAnonymous()
            .RequireRateLimiting(AnonymousRateLimiterPolicy.Name);
        routes.Map($"{Prefix}/host/{{**rest}}", () => TypedResults.NotFound())
            .AllowAnonymous()
            .RequireRateLimiting(AnonymousRateLimiterPolicy.Name);

        return routes;
    }

    internal static RouteConfig[] CreateRoutes() =>
        [
            new()
            {
                RouteId = RouteId,
                ClusterId = RouteId,
                AuthorizationPolicy = "Anonymous",
                RateLimiterPolicy = AnonymousRateLimiterPolicy.Name,
                Match = new RouteMatch { Path = $"{Prefix}/{{**rest}}" },
                Transforms = [new Dictionary<string, string> { ["PathRemovePrefix"] = Prefix }],
            },
        ];

    private static ValueTask StripGatewaySessionCookieAsync(RequestTransformContext transform)
    {
        if (!transform.ProxyRequest.Headers.TryGetValues("Cookie", out var cookieHeaders))
        {
            return ValueTask.CompletedTask;
        }

        List<string>? kept = null;
        var stripped = false;
        foreach (var header in cookieHeaders)
        {
            foreach (var segment in header.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = segment.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                var separator = trimmed.IndexOf('=');
                var name = separator >= 0 ? trimmed[..separator].Trim() : trimmed;
                if (IsGatewaySessionCookie(name))
                {
                    stripped = true;
                    continue;
                }

                (kept ??= []).Add(trimmed);
            }
        }

        if (stripped)
        {
            transform.ProxyRequest.Headers.Remove("Cookie");
            if (kept is { Count: > 0 })
            {
                transform.ProxyRequest.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", kept));
            }
        }

        return ValueTask.CompletedTask;
    }

    private static bool IsGatewaySessionCookie(string name) =>
        name.Equals(BffAuthentication.SessionCookieName, StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith($"{BffAuthentication.SessionCookieName}C", StringComparison.OrdinalIgnoreCase)
            && name.Length > BffAuthentication.SessionCookieName.Length + 1
            && name.AsSpan(BffAuthentication.SessionCookieName.Length + 1).IndexOfAnyExceptInRange('0', '9') < 0);
}
