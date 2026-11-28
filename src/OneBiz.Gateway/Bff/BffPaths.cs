namespace OneBiz.Gateway.Bff;

internal static class BffPaths
{
    public const string Api = "/api";
    public const string Bff = "/bff";
    public const string CommerceStore = "/apps/commerce/store";
    public const string Login = "/bff/login";
    public const string Logout = "/bff/logout";
    public const string BackchannelLogout = "/bff/backchannel-logout";

    /// <summary>
    /// Calls made by the frontend with fetch: they get status codes, never redirects, and need the CSRF header.
    /// Login and logout are browser navigations; the back-channel logout is a server-to-server call from Keycloak.
    /// </summary>
    public static bool IsApiCall(HttpRequest request) =>
        request.Path.StartsWithSegments(Api)
        || request.Path.StartsWithSegments(CommerceStore)
        || (request.Path.StartsWithSegments(Bff)
            && !request.Path.StartsWithSegments(Login)
            && !request.Path.StartsWithSegments(Logout)
            && !request.Path.StartsWithSegments(BackchannelLogout));
}
