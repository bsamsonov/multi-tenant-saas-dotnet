namespace OneBiz.Gateway.Bff;

internal static class BffPaths
{
    public const string Api = "/api";
    public const string Bff = "/bff";
    public const string CommerceStore = "/apps/commerce/store";
    public const string CommerceAdmin = "/apps/commerce/admin";
    public const string CommerceAuth = "/apps/commerce/auth";
    public const string CommerceApp = "/apps/commerce/app";
    public const string CommerceStatic = "/apps/commerce/static";
    public const string Login = "/bff/login";
    public const string Logout = "/bff/logout";
    public const string BackchannelLogout = "/bff/backchannel-logout";

    /// <summary>
    /// Calls made by the frontend with fetch: they get status codes, never redirects.
    /// Login and logout are browser navigations; the back-channel logout is a server-to-server call from Keycloak.
    /// The Medusa admin API and its <c>/auth</c> calls are fetch calls of the Medusa SPA; the SPA's own pages
    /// (<see cref="CommerceApp"/>) are navigations and still redirect to login.
    /// </summary>
    public static bool IsApiCall(HttpRequest request) =>
        request.Path.StartsWithSegments(Api)
        || request.Path.StartsWithSegments(CommerceStore)
        || IsCommerceAdminApi(request)
        || (request.Path.StartsWithSegments(Bff)
            && !request.Path.StartsWithSegments(Login)
            && !request.Path.StartsWithSegments(Logout)
            && !request.Path.StartsWithSegments(BackchannelLogout));

    /// <summary>
    /// Calls made by the Medusa admin SPA. It cannot send <c>X-CSRF</c>, so these calls are protected by an
    /// <c>Origin</c> check instead (see <see cref="CsrfHeaderMiddleware"/>).
    /// </summary>
    public static bool IsCommerceAdminApi(HttpRequest request) =>
        request.Path.StartsWithSegments(CommerceAdmin) || request.Path.StartsWithSegments(CommerceAuth);

    /// <summary>API calls that must carry the custom <c>X-CSRF</c> header.</summary>
    public static bool RequiresCsrfHeader(HttpRequest request) => IsApiCall(request) && !IsCommerceAdminApi(request);
}
