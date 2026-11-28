namespace OneBiz.Gateway.Bff;

/// <summary>
/// CSRF protection for cookie-authenticated API calls: every call must carry <c>X-CSRF: 1</c>.
/// A cross-site page cannot add a custom header without a CORS preflight, and the gateway allows no CORS,
/// so a forged request from another site never reaches the API with the user's cookie.
/// <para>
/// The Medusa admin SPA is the exception: it is third-party code that cannot send <c>X-CSRF</c>. For its unsafe calls
/// (anything but GET, HEAD and OPTIONS) the gateway requires the browser-supplied <c>Origin</c> to equal the gateway's own
/// origin, or, when the browser sent no <c>Origin</c>, <c>Sec-Fetch-Site: same-origin</c>. A cross-site page cannot forge
/// either header, and the session cookie is <c>SameSite=Lax</c>, so it is not even attached to cross-site POSTs.
/// </para>
/// </summary>
internal static class CsrfHeaderMiddleware
{
    public const string HeaderName = "X-CSRF";

    public static IApplicationBuilder UseBffCsrfHeader(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (BffPaths.RequiresCsrfHeader(context.Request) && context.Request.Headers[HeaderName] != "1")
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync($"Missing {HeaderName} header.");
                return;
            }

            if (BffPaths.IsCommerceAdminApi(context.Request) && !IsSafeMethod(context.Request.Method)
                && !IsSameOrigin(context.Request))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Cross-origin request rejected.");
                return;
            }

            await next(context);
        });

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    private static bool IsSameOrigin(HttpRequest request)
    {
        if (request.Headers.TryGetValue("Origin", out var origin) && origin.Count > 0)
        {
            return origin.Count == 1
                && string.Equals(origin[0], $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
        }

        return request.Headers["Sec-Fetch-Site"] == "same-origin";
    }
}
