namespace OneBiz.Gateway.Bff;

/// <summary>
/// CSRF protection for cookie-authenticated API calls: every call must carry <c>X-CSRF: 1</c>.
/// A cross-site page cannot add a custom header without a CORS preflight, and the gateway allows no CORS,
/// so a forged request from another site never reaches the API with the user's cookie.
/// </summary>
internal static class CsrfHeaderMiddleware
{
    public const string HeaderName = "X-CSRF";

    public static IApplicationBuilder UseBffCsrfHeader(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (BffPaths.IsApiCall(context.Request) && context.Request.Headers[HeaderName] != "1")
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync($"Missing {HeaderName} header.");
                return;
            }

            await next(context);
        });
}
