using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.ServiceDiscovery;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Bff;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.RateLimiting;
using Yarp.ReverseProxy.Forwarder;

namespace OneBiz.Gateway.Commerce;

/// <summary>
/// Resolves a tenant's logical commerce store URL (such as <c>http://medusa-bakery-a</c>) to a concrete HTTP endpoint.
/// Isolated behind an interface so tests can point forwarding at in-process upstreams.
/// </summary>
internal interface ICommerceDestinationResolver
{
    ValueTask<Uri?> ResolveAsync(Uri storeUrl, CancellationToken cancellationToken);
}

internal sealed class ServiceDiscoveryCommerceDestinationResolver(ServiceEndpointResolver resolver)
    : ICommerceDestinationResolver
{
    public async ValueTask<Uri?> ResolveAsync(Uri storeUrl, CancellationToken cancellationToken)
    {
        var result = await resolver.GetEndpointsAsync(storeUrl.GetLeftPart(UriPartial.Authority), cancellationToken);
        foreach (var endpoint in result.Endpoints)
        {
            if (ToDestinationUri(endpoint.EndPoint, storeUrl.Scheme) is { } destination)
            {
                return destination;
            }
        }

        return null;
    }

    internal static Uri? ToDestinationUri(EndPoint endPoint, string fallbackScheme) => endPoint switch
    {
        UriEndPoint { Uri: { IsAbsoluteUri: true } uri }
            when uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps => uri,
        IPEndPoint ip => new UriBuilder(fallbackScheme, ip.Address.ToString(), ip.Port).Uri,
        DnsEndPoint dns => dns.Port > 0
            ? new UriBuilder(fallbackScheme, dns.Host, dns.Port).Uri
            : new UriBuilder(fallbackScheme, dns.Host).Uri,
        _ => null,
    };
}

/// <summary>Holds the single shared <see cref="HttpMessageInvoker"/> used to forward requests to tenant commerce stores.</summary>
internal interface ICommerceForwarderClient
{
    HttpMessageInvoker Invoker { get; }
}

internal sealed class CommerceForwarderClient : ICommerceForwarderClient, IDisposable
{
    public HttpMessageInvoker Invoker { get; } = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
    });

    public void Dispose() => Invoker.Dispose();
}

/// <summary>
/// Forwards <c>/apps/commerce/store/**</c> to the selected tenant's Medusa silo (<c>/store/**</c>) and injects
/// that tenant's publishable API key.
/// Medusa admin (<c>/admin</c>) and <c>/auth</c> are intentionally NOT reachable through the gateway in this step;
/// single sign-on into the store admin is a later step.
/// </summary>
internal static partial class CommerceProxy
{
    private const string PublishableKeyHeader = "x-publishable-api-key";
    private const string TenantHeader = "X-Tenant-Id";
    private static readonly PathString StorePrefix = new("/store");

    public static WebApplicationBuilder AddCommerceProxy(this WebApplicationBuilder builder)
    {
        builder.Services.AddHttpForwarder();
        builder.Services.AddSingleton<ICommerceForwarderClient, CommerceForwarderClient>();
        builder.Services.AddSingleton<ICommerceDestinationResolver, ServiceDiscoveryCommerceDestinationResolver>();
        return builder;
    }

    public static IEndpointRouteBuilder MapCommerceProxy(this IEndpointRouteBuilder routes)
    {
        // Literal "store" segment takes precedence over the placeholder GET /apps/commerce/{**rest}.
        routes.Map("/apps/commerce/store/{**rest}", ForwardAsync)
            .RequireAuthorization(ModuleRoutes.Policy("commerce"))
            .RequireRateLimiting(TenantPlanRateLimiterPolicy.Name);
        return routes;
    }

    private static async Task ForwardAsync(
        HttpContext http,
        IEntitlementSource entitlementsSource,
        ICommerceDestinationResolver destinationResolver,
        ICommerceForwarderClient forwarderClient,
        IHttpForwarder forwarder,
        ILogger<CommerceProxyLog> logger)
    {
        var auth = await http.AuthenticateAsync();
        var tenant = auth.Properties is null ? null : TenantSelection.Get(auth.Properties);
        var accessToken = auth.Properties?.GetTokenValue("access_token");
        if (!auth.Succeeded || string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(accessToken))
        {
            await TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(http);
            return;
        }

        // Already loaded by ModuleEntitlementHandler for this request; RequestTenantEntitlements reuses it.
        var entitlements = await RequestTenantEntitlements.GetAsync(http, entitlementsSource, tenant, accessToken);
        if (entitlements.Tenant != tenant || entitlements.Commerce is not { } store)
        {
            await TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Commerce store is not provisioned",
                extensions: new Dictionary<string, object?> { ["tenant"] = tenant }).ExecuteAsync(http);
            return;
        }

        var destination = await destinationResolver.ResolveAsync(store.Url, http.RequestAborted);
        if (destination is null)
        {
            LogDestinationUnavailable(logger, tenant, store.Url);
            await TypedResults.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Commerce store unavailable").ExecuteAsync(http);
            return;
        }

        var error = await forwarder.SendAsync(
            http,
            destination.AbsoluteUri,
            forwarderClient.Invoker,
            ForwarderRequestConfig.Empty,
            new CommerceStoreTransformer(store.PublishableKey));

        if (error != ForwarderError.None)
        {
            LogForwardFailed(logger, tenant, error);
            if (!http.Response.HasStarted && !http.RequestAborted.IsCancellationRequested)
            {
                // Replace any status code YARP set (for example 504) with a uniform 502 problem without upstream details.
                http.Response.Clear();
                await TypedResults.Problem(
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "Commerce store request failed").ExecuteAsync(http);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "No endpoint resolved for commerce store of tenant {Tenant} ({StoreUrl})")]
    private static partial void LogDestinationUnavailable(ILogger logger, string tenant, Uri storeUrl);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Forwarding commerce store request for tenant {Tenant} failed: {Error}")]
    private static partial void LogForwardFailed(ILogger logger, string tenant, ForwarderError error);

    private sealed class CommerceStoreTransformer(string publishableKey) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(
            HttpContext httpContext, HttpRequestMessage proxyRequest, string destinationPrefix, CancellationToken cancellationToken)
        {
            await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);

            var upstreamPath = httpContext.Request.Path.StartsWithSegments(BffPaths.CommerceStore, out var remaining)
                && remaining.HasValue && remaining.Value != "/"
                ? StorePrefix.Add(remaining)
                : StorePrefix;

            proxyRequest.RequestUri = RequestUtilities.MakeDestinationAddress(
                destinationPrefix, upstreamPath, httpContext.Request.QueryString);

            // Let SocketsHttpHandler set Host from the resolved store endpoint instead of forwarding the gateway's Host.
            proxyRequest.Headers.Host = null;
            proxyRequest.Headers.Remove("Cookie");
            proxyRequest.Headers.Remove("Authorization");
            proxyRequest.Headers.Remove(CsrfHeaderMiddleware.HeaderName);
            proxyRequest.Headers.Remove(TenantHeader);
            proxyRequest.Headers.Remove(PublishableKeyHeader);
            proxyRequest.Headers.TryAddWithoutValidation(PublishableKeyHeader, publishableKey);
        }

        public override async ValueTask<bool> TransformResponseAsync(
            HttpContext httpContext, HttpResponseMessage? proxyResponse, CancellationToken cancellationToken)
        {
            var copy = await base.TransformResponseAsync(httpContext, proxyResponse, cancellationToken);
            if (copy)
            {
                // Store cookies must never land on the gateway origin.
                httpContext.Response.Headers.Remove("Set-Cookie");
            }

            return copy;
        }
    }
}

/// <summary>Logger category for <see cref="CommerceProxy"/> (static classes cannot be generic type arguments).</summary>
internal sealed class CommerceProxyLog;
