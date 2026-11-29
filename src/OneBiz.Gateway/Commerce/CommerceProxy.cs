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
/// The Medusa admin (<c>/admin</c>, the SPA) and Medusa's own <c>/auth</c> are never reachable through this route:
/// they are served only by <see cref="CommerceAdminProxy"/>, which signs the tenant admin in on the gateway.
/// </summary>
internal static partial class CommerceProxy
{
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

        if (!TryBuildUpstreamPath(http.Request.Path, out var upstreamPath))
        {
            await TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid commerce store path").ExecuteAsync(http);
            return;
        }

        var target = await ResolveStoreAsync(http, entitlementsSource, destinationResolver, logger, tenant, accessToken);
        if (target is not { } resolved)
        {
            return;
        }

        var destinationUri = RequestUtilities.MakeDestinationAddress(
            resolved.Destination.AbsoluteUri, upstreamPath, http.Request.QueryString);
        if (!IsStorePath(destinationUri.AbsolutePath))
        {
            await TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid commerce store path").ExecuteAsync(http);
            return;
        }

        await SendAsync(
            http, tenant, resolved.Destination, forwarder, forwarderClient,
            new CommerceStoreTransformer(destinationUri, resolved.Store.PublishableKey), logger);
    }

    /// <summary>The tenant's provisioned store and the concrete endpoint it currently resolves to.</summary>
    internal readonly record struct StoreTarget(CommerceStore Store, Uri Destination);

    /// <summary>
    /// Finds the selected tenant's store and its endpoint. Writes the problem response (404 or 503) and returns
    /// <see langword="null"/> when there is nothing to forward to.
    /// </summary>
    internal static async Task<StoreTarget?> ResolveStoreAsync(
        HttpContext http,
        IEntitlementSource entitlementsSource,
        ICommerceDestinationResolver destinationResolver,
        ILogger logger,
        string tenant,
        string accessToken)
    {
        // Already loaded by ModuleEntitlementHandler for this request; RequestTenantEntitlements reuses it.
        var entitlements = await RequestTenantEntitlements.GetAsync(http, entitlementsSource, tenant, accessToken);
        if (entitlements.Tenant != tenant || entitlements.Commerce is not { } store)
        {
            await TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Commerce store is not provisioned",
                extensions: new Dictionary<string, object?> { ["tenant"] = tenant }).ExecuteAsync(http);
            return null;
        }

        var destination = await destinationResolver.ResolveAsync(store.Url, http.RequestAborted);
        if (destination is null)
        {
            LogDestinationUnavailable(logger, tenant, store.Url);
            await TypedResults.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Commerce store unavailable").ExecuteAsync(http);
            return null;
        }

        return new StoreTarget(store, destination);
    }

    /// <summary>Forwards the request; any forwarder failure becomes a uniform 502 problem without upstream details.</summary>
    internal static async Task SendAsync(
        HttpContext http,
        string tenant,
        Uri destination,
        IHttpForwarder forwarder,
        ICommerceForwarderClient forwarderClient,
        HttpTransformer transformer,
        ILogger logger)
    {
        var error = await forwarder.SendAsync(
            http, destination.AbsoluteUri, forwarderClient.Invoker, ForwarderRequestConfig.Empty, transformer);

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

    private static bool TryBuildUpstreamPath(PathString requestPath, out PathString upstreamPath)
    {
        upstreamPath = default;
        if (!requestPath.StartsWithSegments(BffPaths.CommerceStore, out var remaining))
        {
            return false;
        }

        if (remaining.HasValue && HasUnsafePathSegment(remaining.Value))
        {
            return false;
        }

        upstreamPath = remaining.HasValue && remaining.Value != "/"
            ? StorePrefix.Add(remaining)
            : StorePrefix;
        return true;
    }

    internal static bool HasUnsafePathSegment(string path)
    {
        var current = path;
        for (var i = 0; i < 4; i++)
        {
            if (current.Contains('\\', StringComparison.Ordinal))
            {
                return true;
            }

            foreach (var segment in current.Split('/'))
            {
                if (segment is "." or "..")
                {
                    return true;
                }
            }

            var unescaped = Uri.UnescapeDataString(current);
            if (string.Equals(unescaped, current, StringComparison.Ordinal))
            {
                return false;
            }

            current = unescaped;
        }

        // Reject excessively nested percent-encoding so multi-encoded dot segments cannot slip through.
        return true;
    }

    private static bool IsStorePath(string path) =>
        path.Equals(StorePrefix.Value, StringComparison.Ordinal)
        || path.StartsWith("/store/", StringComparison.Ordinal);
}

/// <summary>
/// Request and response rules shared by every route into a tenant's store. The browser's identity (cookie, bearer,
/// CSRF header, tenant header, key, single sign-on secret) is always stripped and never trusted; the gateway adds back
/// only what the route is entitled to: the tenant's publishable key for <c>/store</c>, or the tenant admin's Medusa
/// token for <c>/admin</c>. Store cookies never reach the gateway origin.
/// <para>
/// With <paramref name="sandboxUploads"/> (tenant-uploaded files) every response gets a sandboxing CSP and
/// <c>nosniff</c>, and is a download unless it is a raster image (except <c>304 Not Modified</c>, which carries no
/// <c>Content-Type</c> and leaves <c>Content-Disposition</c> untouched): an uploaded HTML or SVG would otherwise run
/// script on the gateway origin with the viewer's OneBiz session.
/// </para>
/// <para>
/// With <paramref name="bindHtmlToTenant"/> (the admin SPA route) the HTML pages of the dashboard are rewritten to carry
/// the tenant binding script (<see cref="CommerceAdminTenantBinding"/>). To be able to rewrite them, <c>Accept-Encoding</c>
/// is not forwarded on that route: the assets then travel uncompressed between the gateway and the store, which is
/// acceptable on the dev network.
/// </para>
/// </summary>
internal sealed class CommerceStoreTransformer(
    Uri destinationUri,
    string? publishableKey = null,
    string? bearerToken = null,
    Action<HttpStatusCode>? onResponse = null,
    string? bindHtmlToTenant = null,
    bool sandboxUploads = false)
    : HttpTransformer
{
    private static readonly string[] ConditionalAndRangeHeaders =
        ["If-None-Match", "If-Modified-Since", "If-Match", "If-Unmodified-Since", "If-Range", "Range"];

    private static readonly HashSet<string> InlineImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/avif",
    };

    private const string PublishableKeyHeader = "x-publishable-api-key";
    private const string TenantHeader = "X-Tenant-Id";

    public override async ValueTask TransformRequestAsync(
        HttpContext httpContext, HttpRequestMessage proxyRequest, string destinationPrefix, CancellationToken cancellationToken)
    {
        await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);

        proxyRequest.RequestUri = destinationUri;

        // Let SocketsHttpHandler set Host from the resolved store endpoint instead of forwarding the gateway's Host.
        proxyRequest.Headers.Host = null;
        proxyRequest.Headers.Remove("Cookie");
        proxyRequest.Headers.Remove("Authorization");
        proxyRequest.Headers.Remove(CsrfHeaderMiddleware.HeaderName);
        proxyRequest.Headers.Remove(TenantHeader);
        proxyRequest.Headers.Remove(PublishableKeyHeader);
        proxyRequest.Headers.Remove(MedusaAdminTokenSource.SecretHeader);
        proxyRequest.Headers.Remove(CommerceAdminTenantBinding.HeaderName);
        if (bindHtmlToTenant is not null)
        {
            proxyRequest.Headers.Remove("Accept-Encoding");
            // A 304 or 206 would bypass HTML rewriting and serve a page without the tenant binding; always fetch it in full.
            foreach (var header in ConditionalAndRangeHeaders)
            {
                proxyRequest.Headers.Remove(header);
            }
        }
        if (publishableKey is not null)
        {
            proxyRequest.Headers.TryAddWithoutValidation(PublishableKeyHeader, publishableKey);
        }

        if (bearerToken is not null)
        {
            proxyRequest.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearerToken}");
        }
    }

    public override async ValueTask<bool> TransformResponseAsync(
        HttpContext httpContext, HttpResponseMessage? proxyResponse, CancellationToken cancellationToken)
    {
        var copy = await base.TransformResponseAsync(httpContext, proxyResponse, cancellationToken);
        if (proxyResponse is not null)
        {
            onResponse?.Invoke(proxyResponse.StatusCode);
        }

        if (copy)
        {
            // Store cookies must never land on the gateway origin.
            httpContext.Response.Headers.Remove("Set-Cookie");
        }

        if (copy && sandboxUploads && proxyResponse is not null)
        {
            var headers = httpContext.Response.Headers;
            headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self'; sandbox";
            headers.XContentTypeOptions = "nosniff";
            if (proxyResponse.StatusCode != HttpStatusCode.NotModified)
            {
                var mediaType = proxyResponse.Content.Headers.ContentType?.MediaType;
                if (mediaType is null || !InlineImageTypes.Contains(mediaType))
                {
                    headers.ContentDisposition = "attachment";
                }
                else
                {
                    headers.Remove("Content-Disposition");
                }
            }
        }

        if (copy && proxyResponse is not null && bindHtmlToTenant is not null
            && string.Equals(proxyResponse.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            // Every HTML document of the admin app, rewritten or not, whatever its status: the admin must not be framed.
            CommerceAdminLaunch.ProtectFromFraming(httpContext.Response.Headers);
        }

        if (copy && proxyResponse is not null && bindHtmlToTenant is not null && IsRewritableHtml(httpContext, proxyResponse))
        {
            var html = CommerceAdminTenantBinding.Inject(
                await proxyResponse.Content.ReadAsStringAsync(cancellationToken), bindHtmlToTenant);
            var bytes = CommerceAdminTenantBinding.Encode(html);
            var response = httpContext.Response;
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength = bytes.Length;
            response.Headers.CacheControl = "no-store";
            response.Headers.Remove("ETag");
            response.Headers.Remove("Last-Modified");
            await response.Body.WriteAsync(bytes, cancellationToken);
            return false;
        }

        return copy;
    }

    private static bool IsRewritableHtml(HttpContext httpContext, HttpResponseMessage proxyResponse) =>
        HttpMethods.IsGet(httpContext.Request.Method)
        && proxyResponse.StatusCode == HttpStatusCode.OK
        && proxyResponse.Content.Headers.ContentEncoding.Count == 0
        && string.Equals(proxyResponse.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Logger category for <see cref="CommerceProxy"/> (static classes cannot be generic type arguments).</summary>
internal sealed class CommerceProxyLog;
