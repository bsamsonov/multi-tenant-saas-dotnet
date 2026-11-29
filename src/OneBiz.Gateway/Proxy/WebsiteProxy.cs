using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using OneBiz.Contracts;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Bff;
using OneBiz.Gateway.RateLimiting;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace OneBiz.Gateway.Proxy;

/// <summary>
/// Configured public origin for tenant websites (<c>Website:PublicOrigin</c>, default <c>https://localhost:7010</c>)
/// and its local listener port (<c>Website:ListenerPort</c>, defaulting to the public origin port).
/// Serving tenant HTML on a separate origin isolates tenant scripts from the BFF's <c>/api/**</c> and <c>/bff/**</c>
/// endpoints under the browser same-origin policy.
/// </summary>
internal sealed class WebsitePublicOrigin
{
    public const string ConfigKey = "Website:PublicOrigin";
    public const string ListenerPortConfigKey = "Website:ListenerPort";
    public const string DefaultOrigin = "https://localhost:7010";

    private readonly string _host;
    private readonly int _port;
    private readonly bool _isDefaultPort;

    public WebsitePublicOrigin(string origin, int? listenerPort = null)
    {
        var raw = string.IsNullOrWhiteSpace(origin) ? DefaultOrigin : origin.Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || (uri.AbsolutePath is not "" and not "/")
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException(
                $"{ConfigKey} must be an absolute http(s) origin without a path, query, or fragment (got '{raw}').");
        }

        if (listenerPort is { } port && port is < 1 or > 65535)
        {
            throw new InvalidOperationException(
                $"{ListenerPortConfigKey} must be a TCP port between 1 and 65535 (got '{port}').");
        }

        Origin = uri.GetLeftPart(UriPartial.Authority);
        _host = uri.Host;
        _port = uri.Port;
        _isDefaultPort = uri.IsDefaultPort;
        ListenerPort = listenerPort ?? uri.Port;
    }

    public static WebsitePublicOrigin FromConfiguration(IConfiguration configuration)
    {
        int? listenerPort = null;
        var rawListenerPort = configuration[ListenerPortConfigKey];
        if (!string.IsNullOrWhiteSpace(rawListenerPort))
        {
            if (!int.TryParse(rawListenerPort.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                || parsed is < 1 or > 65535)
            {
                throw new InvalidOperationException(
                    $"{ListenerPortConfigKey} must be a TCP port between 1 and 65535 (got '{rawListenerPort}').");
            }

            listenerPort = parsed;
        }

        return new(configuration[ConfigKey] ?? DefaultOrigin, listenerPort);
    }

    public string Origin { get; }

    public int ListenerPort { get; }

    public bool IsSitesListener(HttpContext context) =>
        context.Connection.LocalPort == ListenerPort;

    public bool IsSitesHost(HttpRequest request)
    {
        if (!request.Host.HasValue)
        {
            return false;
        }

        if (!string.Equals(request.Host.Host, _host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return _isDefaultPort
            ? request.Host.Port is null || request.Host.Port == _port
            : request.Host.Port == _port;
    }

    public string TenantAdminUrl(string tenantSlug) =>
        $"{Origin}/{Uri.EscapeDataString(tenantSlug)}/admin";
}

/// <summary>
/// On the sites origin (<see cref="WebsitePublicOrigin"/>), runs an isolated pipeline that forwards <c>/{slug}/**</c>
/// unchanged to the Orchard Core website host with <c>X-Forwarded-Host</c> and <c>X-Forwarded-Proto</c> (dropping
/// <c>X-Forwarded-Prefix</c>). Public tenant sites are anonymous and isolated from the BFF session: the gateway
/// session cookie, <c>Authorization</c>, <c>X-Tenant-Id</c>, and <c>X-CSRF</c> are never forwarded (cookies are not
/// port-isolated), while the website's own cookies remain intact.
/// On the app origin, <c>/sites/{slug}/{**rest}</c> issues a 302 compatibility redirect to the sites origin, while
/// <c>/sites</c>, <c>/sites/</c>, and <c>/sites/host/**</c> return 404.
/// </summary>
internal static class WebsiteProxy
{
    public const string Prefix = "/sites";
    private const string ClusterId = "website";
    private const string TenantHeader = "X-Tenant-Id";
    private static readonly string CorrelationCookiePrefix = $"{CookieAuthenticationDefaults.CookiePrefix}Correlation.";
    private const string AntiforgeryCookiePrefix = ".AspNetCore.Antiforgery.";

    private static readonly WebsiteForwardTransformer Transformer = new();

    public static IReverseProxyBuilder AddWebsiteProxy(this IReverseProxyBuilder proxy, IConfiguration configuration)
    {
        var origin = WebsitePublicOrigin.FromConfiguration(configuration);
        proxy.Services.AddSingleton(origin);

        // Register only the website cluster (no route in the app-origin YARP routing table) so the sites-origin
        // catch-all never interferes with app-origin routing (e.g. 405 Method Not Allowed on read-only endpoints).
        ClusterConfig[] clusters =
        [
            new()
            {
                ClusterId = ClusterId,
                // Resolved by Aspire service discovery: prefer https, fall back to http.
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["website"] = new() { Address = "https+http://website" },
                },
            },
        ];

        // Register a dedicated IProxyConfigProvider instance so LoadFromMemory on PlatformProxy is not overwritten.
        proxy.Services.AddSingleton<IProxyConfigProvider>(new InMemoryConfigProvider([], clusters));
        return proxy;
    }

    public static void UseWebsiteSitesOrigin(this IApplicationBuilder sitesApp, WebsitePublicOrigin websiteOrigin)
    {
        sitesApp.Use(async (context, next) =>
        {
            if (!websiteOrigin.IsSitesHost(context.Request))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (IsBlockedOnSitesOrigin(context.Request.Path))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context);
        });

        sitesApp.UseRouting();
        sitesApp.UseRateLimiter();
        sitesApp.UseEndpoints(endpoints =>
        {
            endpoints.Map("/{**rest}", ForwardWebsiteAsync)
                .AllowAnonymous()
                .RequireRateLimiting(AnonymousRateLimiterPolicy.Name);
        });
    }

    public static IEndpointRouteBuilder MapWebsiteProxy(this IEndpointRouteBuilder routes)
    {
        // App-origin compatibility routes: bare /sites, /sites/, and /sites/host/** stay 404;
        // /sites/{slug}/{**rest} redirects (302) to the separate sites origin. Nothing is proxied from the app origin.
        routes.Map(Prefix, () => TypedResults.NotFound())
            .AllowAnonymous();
        routes.Map($"{Prefix}/host/{{**rest}}", () => TypedResults.NotFound())
            .AllowAnonymous();
        routes.Map($"{Prefix}/{{slug}}/{{**rest}}", RedirectToPublicOrigin)
            .AllowAnonymous();

        return routes;
    }

    internal static bool IsBlockedOnSitesOrigin(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value) || value == "/")
        {
            return true;
        }

        if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        var slash = value.IndexOf('/', 1);
        var firstSegment = slash < 0 ? value.AsSpan(1) : value.AsSpan(1, slash - 1);
        if (firstSegment.IsEmpty || firstSegment.Contains('.'))
        {
            return true;
        }

        return ReservedTenantSlugs.Contains(firstSegment);
    }

    private static async Task ForwardWebsiteAsync(
        HttpContext http,
        IProxyStateLookup proxyLookup,
        IHttpForwarder forwarder)
    {
        if (!proxyLookup.TryGetCluster(ClusterId, out var cluster)
            || cluster.DestinationsState.AvailableDestinations is not [var destination, ..])
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        await forwarder.SendAsync(
            http,
            destination.Model.Config.Address,
            cluster.Model.HttpClient,
            cluster.Model.Config.HttpRequest ?? ForwarderRequestConfig.Empty,
            Transformer);
    }

    private static IResult RedirectToPublicOrigin(
        HttpContext http,
        WebsitePublicOrigin origin,
        string slug,
        string? rest)
    {
        if (string.IsNullOrWhiteSpace(slug)
            || string.Equals(slug, "host", StringComparison.OrdinalIgnoreCase))
        {
            return TypedResults.NotFound();
        }

        var target = BuildPublicSiteUrl(origin, slug, rest, http.Request.Path, http.Request.QueryString);
        return TypedResults.Redirect(target, permanent: false);
    }

    internal static string BuildPublicSiteUrl(
        WebsitePublicOrigin origin,
        string slug,
        string? rest,
        PathString requestPath,
        QueryString queryString)
    {
        var builder = new StringBuilder(origin.Origin)
            .Append('/')
            .Append(Uri.EscapeDataString(slug));

        if (!string.IsNullOrEmpty(rest))
        {
            foreach (var segment in rest.Split('/'))
            {
                builder.Append('/').Append(Uri.EscapeDataString(segment));
            }

            if (requestPath.Value?.EndsWith('/') == true && !rest.EndsWith('/'))
            {
                builder.Append('/');
            }
        }
        else if (requestPath.Value?.EndsWith('/') == true)
        {
            builder.Append('/');
        }

        if (queryString.HasValue)
        {
            builder.Append(queryString.Value);
        }

        return builder.ToString();
    }

    private sealed class WebsiteForwardTransformer : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(
            HttpContext httpContext,
            HttpRequestMessage proxyRequest,
            string destinationPrefix,
            CancellationToken cancellationToken)
        {
            await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);

            // Let SocketsHttpHandler set Host from the resolved destination instead of forwarding the public authority.
            proxyRequest.Headers.Host = null;

            proxyRequest.Headers.Remove("X-Forwarded-For");
            if (httpContext.Connection.RemoteIpAddress is { } remoteIp)
            {
                var normalizedIp = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
                proxyRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", normalizedIp.ToString());
            }

            proxyRequest.Headers.Remove("X-Forwarded-Proto");
            proxyRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", httpContext.Request.Scheme);

            proxyRequest.Headers.Remove("X-Forwarded-Host");
            if (httpContext.Request.Host.HasValue)
            {
                proxyRequest.Headers.TryAddWithoutValidation("X-Forwarded-Host", httpContext.Request.Host.ToUriComponent());
            }

            proxyRequest.Headers.Remove("X-Forwarded-Prefix");
            proxyRequest.Headers.Remove("Authorization");
            proxyRequest.Headers.Remove(TenantHeader);
            proxyRequest.Headers.Remove(CsrfHeaderMiddleware.HeaderName);
            StripGatewayRequestCookies(proxyRequest);
        }

        public override async ValueTask<bool> TransformResponseAsync(
            HttpContext httpContext,
            HttpResponseMessage? proxyResponse,
            CancellationToken cancellationToken)
        {
            var copy = await base.TransformResponseAsync(httpContext, proxyResponse, cancellationToken);
            if (copy)
            {
                // Production uses a separate registrable domain (ADR-012); this is the dev-origin safeguard
                // because browsers scope cookies by host rather than port.
                StripGatewayResponseCookies(httpContext.Response);
            }

            return copy;
        }
    }

    private static void StripGatewayRequestCookies(HttpRequestMessage proxyRequest)
    {
        if (!proxyRequest.Headers.TryGetValues("Cookie", out var cookieHeaders))
        {
            return;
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
                var name = separator >= 0 ? trimmed.AsSpan(0, separator).Trim() : trimmed.AsSpan();
                if (IsGatewayCookie(name))
                {
                    stripped = true;
                    continue;
                }

                (kept ??= []).Add(trimmed);
            }
        }

        if (stripped)
        {
            proxyRequest.Headers.Remove("Cookie");
            if (kept is { Count: > 0 })
            {
                proxyRequest.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", kept));
            }
        }
    }

    private static void StripGatewayResponseCookies(HttpResponse response)
    {
        var setCookies = response.Headers.SetCookie;
        if (setCookies.Count == 0)
        {
            return;
        }

        List<string>? kept = null;
        var stripped = false;
        for (var i = 0; i < setCookies.Count; i++)
        {
            var header = setCookies[i];
            if (string.IsNullOrEmpty(header))
            {
                continue;
            }

            if (IsGatewayCookie(ExtractSetCookieName(header)))
            {
                stripped = true;
                continue;
            }

            (kept ??= []).Add(header);
        }

        if (stripped)
        {
            if (kept is { Count: > 0 })
            {
                response.Headers.SetCookie = new StringValues([.. kept]);
            }
            else
            {
                response.Headers.Remove(HeaderNames.SetCookie);
            }
        }
    }

    private static ReadOnlySpan<char> ExtractSetCookieName(string setCookieHeader)
    {
        var semicolon = setCookieHeader.IndexOf(';');
        var nameValue = semicolon >= 0 ? setCookieHeader.AsSpan(0, semicolon) : setCookieHeader.AsSpan();
        var equals = nameValue.IndexOf('=');
        var name = equals >= 0 ? nameValue[..equals] : nameValue;
        return name.Trim();
    }

    private static bool IsGatewayCookie(ReadOnlySpan<char> name) =>
        IsGatewaySessionCookie(name)
        || name.StartsWith(CorrelationCookiePrefix, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(OpenIdConnectDefaults.CookieNoncePrefix, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(AntiforgeryCookiePrefix, StringComparison.OrdinalIgnoreCase);

    private static bool IsGatewaySessionCookie(ReadOnlySpan<char> name) =>
        name.Equals(BffAuthentication.SessionCookieName, StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith($"{BffAuthentication.SessionCookieName}C", StringComparison.OrdinalIgnoreCase)
            && name.Length > BffAuthentication.SessionCookieName.Length + 1
            && name[(BffAuthentication.SessionCookieName.Length + 1)..].IndexOfAnyExceptInRange('0', '9') < 0);
}
