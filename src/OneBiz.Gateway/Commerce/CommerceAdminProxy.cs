using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.IdentityModel.JsonWebTokens;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Bff;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.RateLimiting;
using Yarp.ReverseProxy.Forwarder;

namespace OneBiz.Gateway.Commerce;

/// <summary>
/// Single sign-on into the Medusa admin of the selected tenant's store (ADR-009): the logged-in OneBiz tenant admin opens
/// <c>/apps/commerce/app/</c> and gets the admin dashboard without a second login.
/// <list type="bullet">
/// <item><c>/apps/commerce/app/**</c> (GET, HEAD) serves the admin SPA from the store under the same path. It is static,
/// needs no token, and is not rate limited (one page load is dozens of asset requests). Its HTML pages are rewritten to
/// bind the dashboard to the tenant it was opened for (<see cref="CommerceAdminTenantBinding"/>), and the admin API
/// below refuses calls from a dashboard bound to another tenant (409). A document opened with
/// <c>?onebiz-tenant=&lt;slug&gt;</c> is checked against the session's selection first (<see cref="CommerceAdminLaunchMiddleware"/>),
/// and every HTML document of the app is made unframeable (<see cref="CommerceAdminLaunch.ProtectFromFraming"/>).</item>
/// <item><c>/apps/commerce/static/**</c> (GET, HEAD) serves the store's uploaded files (product images) to the storefront
/// under the plan policy only: they are public content, no admin role and no token.</item>
/// <item><c>/apps/commerce/admin/**</c> becomes <c>/admin/**</c> on the store with an <c>Authorization: Bearer</c> that the
/// gateway obtained from the store's single sign-on endpoint for (tenant, user). The Medusa token never reaches the
/// browser, so ending the OneBiz session ends admin access. These are fetch calls: status codes, never redirects.
/// Writes to API keys, invites, password resets and auth providers are refused (403): they would mint credentials that outlive the OneBiz session.</item>
/// <item><c>DELETE /apps/commerce/auth/session</c> is the SPA's "log out of Medusa". The only real session is the
/// OneBiz one (<c>/bff/logout</c>), so it answers 204 without calling the store. Any other Medusa <c>/auth</c> call
/// (login, providers, MFA) is not offered: 404.</item>
/// </list>
/// Who may enter (session, selected tenant, membership, <c>tenant-admin</c> role) is decided by the
/// <c>commerce-admin</c> policy together with the <c>module:commerce</c> plan policy; this class never trusts the browser.
/// </summary>
internal static partial class CommerceAdminProxy
{
    private static readonly PathString AdminPrefix = new("/admin");
    private static readonly PathString AppPrefix = new(BffPaths.CommerceApp);
    private static readonly PathString StaticPrefix = new("/static");

    public static IServiceCollection AddCommerceAdminProxy(this IServiceCollection services)
    {
        services.AddOptions<CommerceSsoOptions>()
            .BindConfiguration("Commerce:Sso")
            .Validate(CommerceSsoOptions.IsValid, "Commerce:Sso:Stores:<tenant>:Secret must not be empty.")
            .ValidateOnStart();
        services.AddMemoryCache();
        // The standard resilience handler that AddServiceDefaults puts on every client is removed here: its circuit
        // breaker is shared by all tenants' stores, it retries the (non-idempotent) POST on 5xx, and its Polly exceptions
        // are not mapped to 502. A failed call surfaces as one CommerceSsoException; the browser simply retries.
        // RemoveAllResilienceHandlers is still flagged as evaluation API (EXTEXP0001).
#pragma warning disable EXTEXP0001
        services.AddHttpClient(MedusaAdminTokenSource.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(5))
            .RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        // A singleton, so the in-flight exchanges that coalesce parallel first calls are shared by all requests.
        services.AddSingleton<ICommerceAdminTokenSource, MedusaAdminTokenSource>();
        services.AddScoped<IAuthorizationHandler, CommerceAdminHandler>();
        services.AddAuthorizationBuilder().AddPolicy(CommerceAdminRequirement.PolicyName, policy => policy
            .RequireAuthenticatedUser().AddRequirements(new CommerceAdminRequirement()));
        return services;
    }

    public static IEndpointRouteBuilder MapCommerceAdminProxy(this IEndpointRouteBuilder routes)
    {
        var modulePolicy = ModuleRoutes.Policy("commerce");

        // The literal segments take precedence over the placeholder GET /apps/commerce/{**rest}.
        string[] readMethods = [HttpMethods.Get, HttpMethods.Head];
        routes.MapMethods(BffPaths.CommerceApp, readMethods, ForwardAppAsync)
            .RequireAuthorization(modulePolicy, CommerceAdminRequirement.PolicyName);
        routes.MapMethods($"{BffPaths.CommerceApp}/{{**rest}}", readMethods, ForwardAppAsync)
            .RequireAuthorization(modulePolicy, CommerceAdminRequirement.PolicyName);

        // Product images of the store (uploaded in the admin): public storefront content, so the plan policy is enough.
        routes.MapMethods($"{BffPaths.CommerceStatic}/{{**rest}}", readMethods, ForwardStaticAsync)
            .RequireAuthorization(modulePolicy);

        routes.Map($"{BffPaths.CommerceAdmin}/{{**rest}}", ForwardAdminAsync)
            .RequireAuthorization(modulePolicy, CommerceAdminRequirement.PolicyName)
            .RequireRateLimiting(TenantPlanRateLimiterPolicy.Name);

        // The dashboard's logout calls this; there is no Medusa session to end, so nothing goes upstream.
        routes.MapDelete($"{BffPaths.CommerceAuth}/session", () => TypedResults.NoContent());
        routes.Map($"{BffPaths.CommerceAuth}/{{**rest}}", () => TypedResults.Problem(
            statusCode: StatusCodes.Status404NotFound, title: "Commerce admin sign-in is handled by OneBiz"));
        return routes;
    }

    private static Task ForwardAppAsync(
        HttpContext http,
        IEntitlementSource entitlementsSource,
        ICommerceDestinationResolver destinationResolver,
        ICommerceForwarderClient forwarderClient,
        IHttpForwarder forwarder,
        ILogger<CommerceProxyLog> logger) =>
        ForwardAsync(
            http, entitlementsSource, destinationResolver, forwarderClient, forwarder, logger,
            tokenSource: null, BffPaths.CommerceApp, AppPrefix, IsAppPath);

    private static Task ForwardStaticAsync(
        HttpContext http,
        IEntitlementSource entitlementsSource,
        ICommerceDestinationResolver destinationResolver,
        ICommerceForwarderClient forwarderClient,
        IHttpForwarder forwarder,
        ILogger<CommerceProxyLog> logger) =>
        ForwardAsync(
            http, entitlementsSource, destinationResolver, forwarderClient, forwarder, logger,
            tokenSource: null, BffPaths.CommerceStatic, StaticPrefix, IsStaticPath);

    private static Task ForwardAdminAsync(
        HttpContext http,
        IEntitlementSource entitlementsSource,
        ICommerceDestinationResolver destinationResolver,
        ICommerceForwarderClient forwarderClient,
        IHttpForwarder forwarder,
        ICommerceAdminTokenSource tokenSource,
        ILogger<CommerceProxyLog> logger) =>
        ForwardAsync(
            http, entitlementsSource, destinationResolver, forwarderClient, forwarder, logger,
            tokenSource, BffPaths.CommerceAdmin, AdminPrefix, IsAdminPath);

    private static async Task ForwardAsync(
        HttpContext http,
        IEntitlementSource entitlementsSource,
        ICommerceDestinationResolver destinationResolver,
        ICommerceForwarderClient forwarderClient,
        IHttpForwarder forwarder,
        ILogger<CommerceProxyLog> logger,
        ICommerceAdminTokenSource? tokenSource,
        string gatewayPrefix,
        PathString upstreamPrefix,
        Func<string, bool> isAllowedPath)
    {
        var auth = await http.AuthenticateAsync();
        var tenant = auth.Properties is null ? null : TenantSelection.Get(auth.Properties);
        var accessToken = auth.Properties?.GetTokenValue("access_token");
        if (!auth.Succeeded || string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(accessToken))
        {
            await TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(http);
            return;
        }

        var isAdminApi = gatewayPrefix == BffPaths.CommerceAdmin;
        if (isAdminApi && !CommerceAdminTenantBinding.Matches(http.Request, tenant))
        {
            // The dashboard was opened for another tenant than the one selected now (for example in a second tab).
            await TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "The selected tenant changed; reload the commerce admin",
                extensions: new Dictionary<string, object?> { ["tenant"] = tenant }).ExecuteAsync(http);
            return;
        }

        var query = http.Request.QueryString;
        if (gatewayPrefix == BffPaths.CommerceApp)
        {
            // The launch check (middleware) and this snapshot must agree on the tenant; if they ever differ the page is not served.
            if (http.Items.TryGetValue(CommerceAdminLaunch.CheckedTenantItem, out var launched)
                && launched is string checkedTenant
                && !string.Equals(checkedTenant, tenant, StringComparison.Ordinal))
            {
                await CommerceAdminLaunch.WriteMismatchAsync(http, checkedTenant, tenant);
                return;
            }

            // The launch parameter is a gateway matter and never reaches the store.
            query = CommerceAdminLaunch.Parse(query).Rest;
        }

        if (!TryBuildUpstreamPath(http.Request.Path, gatewayPrefix, upstreamPrefix, out var upstreamPath))
        {
            await InvalidPathAsync(http);
            return;
        }

        if (isAdminApi && !IsSafeMethod(http.Request.Method) && IsOneBizManagedPath(upstreamPath.Value!))
        {
            await TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Managed by OneBiz").ExecuteAsync(http);
            return;
        }

        var target = await CommerceProxy.ResolveStoreAsync(
            http, entitlementsSource, destinationResolver, logger, tenant, accessToken);
        if (target is not { } resolved)
        {
            return;
        }

        var destinationUri = RequestUtilities.MakeDestinationAddress(
            resolved.Destination.AbsoluteUri, upstreamPath, query);
        if (!isAllowedPath(destinationUri.AbsolutePath))
        {
            await InvalidPathAsync(http);
            return;
        }

        string? bearer = null;
        Action<HttpStatusCode>? onResponse = null;
        if (tokenSource is not null)
        {
            if (ToIdentity(auth.Principal, accessToken) is not { } identity)
            {
                await TypedResults.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Commerce admin identity is incomplete").ExecuteAsync(http);
                return;
            }

            try
            {
                bearer = await tokenSource.GetTokenAsync(tenant, resolved.Destination, identity, http.RequestAborted);
            }
            catch (CommerceSsoNotConfiguredException)
            {
                LogSsoNotConfigured(logger, tenant);
                await TypedResults.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Commerce admin single sign-on is not configured").ExecuteAsync(http);
                return;
            }
            catch (CommerceSsoException exception)
            {
                LogSsoFailed(logger, tenant, exception);
                await TypedResults.Problem(
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "Commerce admin single sign-on failed").ExecuteAsync(http);
                return;
            }

            // The store rejected a token we still had cached (rotated secret, expired early): fetch a new one next time.
            // A single in-request retry is not possible for requests with bodies, which cannot be replayed.
            onResponse = status =>
            {
                if (status == HttpStatusCode.Unauthorized)
                {
                    tokenSource.Invalidate(tenant, identity.Subject);
                }
            };
        }

        await CommerceProxy.SendAsync(
            http, tenant, resolved.Destination, forwarder, forwarderClient,
            new CommerceStoreTransformer(
                destinationUri,
                bearerToken: bearer,
                onResponse: onResponse,
                bindHtmlToTenant: gatewayPrefix == BffPaths.CommerceApp ? tenant : null,
                sandboxUploads: gatewayPrefix == BffPaths.CommerceStatic),
            logger);
    }

    private static Task InvalidPathAsync(HttpContext http) => TypedResults.Problem(
        statusCode: StatusCodes.Status400BadRequest,
        title: "Invalid commerce admin path").ExecuteAsync(http);

    private static bool TryBuildUpstreamPath(
        PathString requestPath, string gatewayPrefix, PathString upstreamPrefix, out PathString upstreamPath)
    {
        upstreamPath = default;
        if (!requestPath.StartsWithSegments(gatewayPrefix, out var remaining))
        {
            return false;
        }

        if (remaining.HasValue && CommerceProxy.HasUnsafePathSegment(remaining.Value))
        {
            return false;
        }

        upstreamPath = remaining.HasValue && remaining.Value != "/" ? upstreamPrefix.Add(remaining) : upstreamPrefix;
        if (upstreamPath == upstreamPrefix && requestPath.Value!.EndsWith('/') && gatewayPrefix == BffPaths.CommerceApp)
        {
            // The SPA root is requested with its trailing slash: keep it, the store's static handler treats both alike.
            upstreamPath = new PathString($"{upstreamPrefix.Value}/");
        }

        return true;
    }

    private static bool IsAdminPath(string path) =>
        path.Equals(AdminPrefix.Value, StringComparison.Ordinal)
        || path.StartsWith("/admin/", StringComparison.Ordinal);

    private static bool IsStaticPath(string path) =>
        path.StartsWith("/static/", StringComparison.Ordinal);

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    /// <summary>
    /// API keys, invites, and the password-reset and auth-provider endpoints of a user mint credentials that work directly against the store and would outlive the OneBiz session
    /// (revoking a user's role would not revoke a secret key they created), so they are managed by OneBiz, not in the
    /// Medusa admin. Reads stay allowed. The path is the upstream path after dot-segment checks; it is compared per segment,
    /// case-insensitively and after percent-decoding, so encoding or casing cannot slip past the check.
    /// </summary>
    internal static bool IsOneBizManagedPath(string upstreamPath)
    {
        var segments = Uri.UnescapeDataString(Uri.UnescapeDataString(upstreamPath))
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2
            && segments[0].Equals("admin", StringComparison.OrdinalIgnoreCase)
            && (segments[1].Equals("api-keys", StringComparison.OrdinalIgnoreCase)
                || segments[1].Equals("invites", StringComparison.OrdinalIgnoreCase)
                || (segments.Length >= 4
                    && segments[1].Equals("users", StringComparison.OrdinalIgnoreCase)
                    && (segments[3].Equals("reset-password", StringComparison.OrdinalIgnoreCase)
                        || segments[3].Equals("auth-providers", StringComparison.OrdinalIgnoreCase))));
    }

    private static bool IsAppPath(string path) =>
        path.Equals(AppPrefix.Value, StringComparison.Ordinal)
        || path.StartsWith($"{AppPrefix.Value}/", StringComparison.Ordinal);

    /// <summary>
    /// The user's claims for the store's just-in-time user: the OIDC principal holds the ID token claims; a claim missing
    /// there (the profile scope is optional in some realms) is read from the access token.
    /// </summary>
    internal static CommerceAdminIdentity? ToIdentity(ClaimsPrincipal? principal, string accessToken)
    {
        var token = TryRead(accessToken);
        string? Claim(string type) => principal?.FindFirstValue(type)
            ?? (token is not null && token.TryGetClaim(type, out var claim) ? claim.Value : null);

        var subject = Claim(OidcClaims.Subject);
        var email = Claim(OidcClaims.Email);
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var verified = bool.TryParse(Claim(OidcClaims.EmailVerified), out var value) && value;
        return new CommerceAdminIdentity(
            subject, email, verified, NullIfEmpty(Claim(OidcClaims.GivenName)), NullIfEmpty(Claim(OidcClaims.FamilyName)));

        static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static JsonWebToken? TryRead(string accessToken)
    {
        try
        {
            return new JsonWebTokenHandler().ReadJsonWebToken(accessToken);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Commerce admin single sign-on is not configured for tenant {Tenant}")]
    private static partial void LogSsoNotConfigured(ILogger logger, string tenant);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Commerce admin single sign-on failed for tenant {Tenant}")]
    private static partial void LogSsoFailed(ILogger logger, string tenant, Exception exception);
}
