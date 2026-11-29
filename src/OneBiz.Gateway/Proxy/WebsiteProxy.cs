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
/// Configured public origin for tenant websites (<c>Website:PublicOrigin</c>, default <c>https://localhost:7010</c>),
/// its local listener port (<c>Website:ListenerPort</c>, defaulting to the public origin port) and the domain whose
/// sub-domains are the sites (<c>Website:SitesDomain</c>, default <c>dev.localhost</c>).
/// Every site has its own browser origin <c>{scheme}://{slug}.{domain}:{port}</c>: tenant scripts are neither same-origin
/// with the BFF's <c>/api/**</c> and <c>/bff/**</c> endpoints nor with another site's admin.
/// The configured origin itself (bare host) is only a landing that redirects legacy <c>/{slug}/**</c> links.
/// </summary>
internal sealed class WebsitePublicOrigin
{
    public const string ConfigKey = "Website:PublicOrigin";
    public const string ListenerPortConfigKey = "Website:ListenerPort";
    public const string SitesDomainConfigKey = "Website:SitesDomain";
    public const string DefaultOrigin = "https://localhost:7010";

    private readonly string _scheme;
    private readonly string _host;
    private readonly int _port;
    private readonly bool _isDefaultPort;

    public WebsitePublicOrigin(string origin, int? listenerPort = null, string? sitesDomain = null)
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
        SitesDomain = SiteHosts.NormalizeDomain(sitesDomain, SitesDomainConfigKey);
        _scheme = uri.Scheme;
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

        return new(configuration[ConfigKey] ?? DefaultOrigin, listenerPort, configuration[SitesDomainConfigKey]);
    }

    /// <summary>The bare origin (scheme, host, port), e.g. <c>https://localhost:7010</c>.</summary>
    public string Origin { get; }

    public int ListenerPort { get; }

    public string SitesDomain { get; }

    public bool IsSitesListener(HttpContext context) =>
        context.Connection.LocalPort == ListenerPort;

    /// <summary>Classifies the request authority against the sites origin; see <see cref="SitesHostKind"/>.</summary>
    public SitesHostMatch Match(HostString host)
    {
        if (!host.HasValue || !PortMatches(host))
        {
            return new(SitesHostKind.Foreign, null);
        }

        if (string.Equals(host.Host, _host, StringComparison.OrdinalIgnoreCase))
        {
            return new(SitesHostKind.Landing, null);
        }

        if (SiteHosts.TryGetSlug(host.Host, SitesDomain, out var slug))
        {
            return new(SitesHostKind.Site, slug);
        }

        return SiteHosts.IsInDomain(host.Host, SitesDomain)
            ? new(SitesHostKind.NotASite, null)
            : new(SitesHostKind.Foreign, null);
    }

    /// <summary>True for any authority served by the sites listener (landing, a site, or an in-domain name that is no site).</summary>
    public bool IsSitesHost(HttpRequest request) => Match(request.Host).Kind != SitesHostKind.Foreign;

    /// <summary>The origin of one site, e.g. <c>https://bakery-a.dev.localhost:7010</c>. The slug must be valid.</summary>
    public string SiteOrigin(string slug)
    {
        if (!SiteHosts.IsValidSlug(slug))
        {
            throw new ArgumentException("Not a valid site slug.", nameof(slug));
        }

        return $"{_scheme}://{SiteHosts.HostFor(slug, SitesDomain)}{(_isDefaultPort ? string.Empty : $":{_port.ToString(CultureInfo.InvariantCulture)}")}";
    }

    /// <summary>The site admin entry point, or null when the tenant slug cannot be a site host name.</summary>
    public string? TenantAdminUrl(string tenantSlug) =>
        SiteHosts.IsValidSlug(tenantSlug) ? $"{SiteOrigin(tenantSlug)}/admin" : null;

    /// <summary>
    /// Site URL for a path below the old <c>/{slug}</c> prefix. <paramref name="pathAfterSlug"/> is the decoded remainder
    /// (empty or starting with <c>/</c>); every segment is escaped again and the query is kept.
    /// </summary>
    public string SiteUrl(string slug, string pathAfterSlug, QueryString query)
    {
        var builder = new StringBuilder(SiteOrigin(slug));
        if (string.IsNullOrEmpty(pathAfterSlug))
        {
            builder.Append('/');
        }
        else
        {
            foreach (var segment in pathAfterSlug.Split('/').Skip(1))
            {
                builder.Append('/').Append(Uri.EscapeDataString(segment));
            }
        }

        if (query.HasValue)
        {
            builder.Append(query.Value);
        }

        return builder.ToString();
    }

    private bool PortMatches(HostString host) =>
        _isDefaultPort
            ? host.Port is null || host.Port == _port
            : host.Port == _port;
}

internal enum SitesHostKind
{
    /// <summary>Not an authority of the sites origin.</summary>
    Foreign,

    /// <summary>The bare configured origin (<c>localhost:7010</c>): no site, only legacy-link redirects.</summary>
    Landing,

    /// <summary>A name below the sites domain whose first label is no valid, non-reserved slug.</summary>
    NotASite,

    /// <summary><c>{slug}.{domain}</c> with a valid, non-reserved slug.</summary>
    Site,
}

internal readonly record struct SitesHostMatch(SitesHostKind Kind, string? Slug);

/// <summary>
/// On the sites listener, selects the site by <c>Host</c> (<c>{slug}.{domain}</c>) and forwards the request path unchanged
/// to the Orchard Core website host with <c>X-Forwarded-Host</c> (the site host) and <c>X-Forwarded-Proto</c>, dropping
/// <c>X-Forwarded-Prefix</c>. Public tenant sites are anonymous and isolated from the BFF session: the gateway
/// session cookie, <c>Authorization</c>, <c>X-Tenant-Id</c>, <c>X-OneBiz-Tenant</c>, and <c>X-CSRF</c> are never forwarded (cookies are not
/// port-isolated), while the website's own cookies remain intact.
/// The bare origin answers 404, except that legacy <c>/{slug}/{rest}</c> links get a 302 to the site's own origin.
/// On the app origin, <c>/sites/{slug}/{rest}</c> issues the same 302, while <c>/sites</c>, <c>/sites/</c>, and
/// <c>/sites/host/**</c> return 404.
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
            var match = websiteOrigin.Match(context.Request.Host);
            switch (match.Kind)
            {
                case SitesHostKind.Site when !IsBlockedOnSite(context.Request.Path):
                    if (IsFrameProtectedPath(context.Request.Path))
                    {
                        ProtectFromFramingOnStarting(context.Response);
                    }

                    await next(context);
                    return;

                case SitesHostKind.Landing when TryParseLegacyPath(context.Request.Path, out var slug, out var rest):
                    context.Response.Redirect(
                        websiteOrigin.SiteUrl(slug, rest, context.Request.QueryString), permanent: false);
                    return;

                case SitesHostKind.Foreign:
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;

                default:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
            }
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
        // /sites/{slug}/{**rest} redirects (302) to the site's own origin. Nothing is proxied from the app origin.
        routes.Map(Prefix, () => TypedResults.NotFound())
            .AllowAnonymous();
        routes.Map($"{Prefix}/host/{{**rest}}", () => TypedResults.NotFound())
            .AllowAnonymous();
        routes.Map($"{Prefix}/{{slug}}/{{**rest}}", RedirectToSiteOrigin)
            .AllowAnonymous();

        return routes;
    }

    /// <summary>
    /// Paths a site host never forwards: the website host's own endpoints (<c>/host/**</c>, health) and the BFF namespace.
    /// Everything else, including <c>/admin</c> and <c>/signin-oidc</c>, belongs to the site.
    /// </summary>
    internal static bool IsBlockedOnSite(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        var slash = value.IndexOf('/', 1);
        var firstSegment = slash < 0 ? value.AsSpan(1) : value.AsSpan(1, slash - 1);
        return firstSegment.Equals("host", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("health", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("alive", StringComparison.OrdinalIgnoreCase)
            || firstSegment.Equals("bff", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The paths whose responses must never be framed: the site admin and the pages of its sign-in and sign-out (the Orchard
    /// login page and its external-login actions, the callbacks of the site's OpenID Connect handler, Orchard's account
    /// pages under <c>Users/*</c> such as <c>Users/LogOff</c>, and the error pages such as <c>Error/403</c>). The first
    /// segment decides, case-insensitively like Orchard's routing. Storefront pages are not listed on purpose: they are
    /// public content that a tenant may embed.
    /// </summary>
    internal static bool IsFrameProtectedPath(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value) || !value.StartsWith('/'))
        {
            return false;
        }

        var slash = value.IndexOf('/', 1);
        var firstSegment = slash < 0 ? value.AsSpan(1) : value.AsSpan(1, slash - 1);
        foreach (var protectedSegment in FrameProtectedSegments)
        {
            if (firstSegment.Equals(protectedSegment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // "admin"; the site SSO callbacks (SiteSsoOptions.SigninPath / SignoutCallbackPath of the platform, Startup of OneBiz.Website.Sso);
    // Orchard's own sign-in routes (Login, its two-factor and recovery steps, ExternalLogin(s), LogOff, AccessDenied),
    // the Orchard account pages (Users/*, including Users/LogOff) and the error pages (Error/*, including Error/403).
    private static readonly string[] FrameProtectedSegments =
    [
        "admin",
        "signin-oidc",
        "signout-callback-oidc",
        "Login",
        "LoginWithTwoFactorAuthentication",
        "LoginWithRecoveryCode",
        "ExternalLogin",
        "ExternalLogins",
        "ExternalLoginCallback",
        "LogOff",
        "AccessDenied",
        "Users",
        "Error",
    ];

    /// <summary>
    /// <c>X-Frame-Options: DENY</c> and an additional <c>frame-ancestors 'none'</c> policy on the response, whoever produced
    /// it (the site, a redirect, an error page or the gateway's own 429/503). Applied when the response starts, so it wins
    /// over what the site sent, while a site policy stays next to it.
    /// </summary>
    private static void ProtectFromFramingOnStarting(HttpResponse response) =>
        response.OnStarting(static state =>
        {
            var headers = ((HttpResponse)state).Headers;
            headers.XFrameOptions = "DENY";
            headers.Append(HeaderNames.ContentSecurityPolicy, "frame-ancestors 'none'");
            return Task.CompletedTask;
        }, response);

    /// <summary>Splits <c>/{slug}/{rest}</c> of a legacy link; the slug must be valid and not reserved.</summary>
    internal static bool TryParseLegacyPath(PathString path, out string slug, out string rest)
    {
        slug = string.Empty;
        rest = string.Empty;
        var value = path.Value;
        if (string.IsNullOrEmpty(value) || !value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        var slash = value.IndexOf('/', 1);
        var candidate = slash < 0 ? value[1..] : value[1..slash];
        if (!SiteHosts.IsValidSlug(candidate))
        {
            return false;
        }

        slug = candidate;
        rest = slash < 0 ? string.Empty : value[slash..];
        return true;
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

    private static IResult RedirectToSiteOrigin(HttpContext http, WebsitePublicOrigin origin, string slug)
    {
        // The slug becomes a host name: anything that is not a valid, non-reserved slug has no site origin.
        if (!SiteHosts.IsValidSlug(slug))
        {
            return TypedResults.NotFound();
        }

        // /sites/{slug}{rest}: the decoded path after the two leading segments.
        var path = http.Request.Path.Value ?? string.Empty;
        var afterPrefix = path.IndexOf('/', 1);
        var afterSlug = afterPrefix < 0 ? -1 : path.IndexOf('/', afterPrefix + 1);
        var rest = afterSlug < 0 ? string.Empty : path[afterSlug..];
        return TypedResults.Redirect(origin.SiteUrl(slug, rest, http.Request.QueryString), permanent: false);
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
                // Host names are case-insensitive; Orchard Core matches the site's RequestUrlHost, so forward it lowercase.
                proxyRequest.Headers.TryAddWithoutValidation(
                    "X-Forwarded-Host", httpContext.Request.Host.ToUriComponent().ToLowerInvariant());
            }

            proxyRequest.Headers.Remove("X-Forwarded-Prefix");
            proxyRequest.Headers.Remove("Authorization");
            proxyRequest.Headers.Remove(TenantHeader);
            proxyRequest.Headers.Remove(CsrfHeaderMiddleware.HeaderName);
            // The sites listener branches off before the tenant precondition, so the shell's selection header is not consumed here.
            proxyRequest.Headers.Remove(TenantPreconditionMiddleware.HeaderName);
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
