using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Primitives;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.Bff;

/// <summary>
/// Server-side tenant precondition for the shell. The selected tenant lives in the session, and the session cookie is
/// shared by every tab of the browser, so a tab that still shows tenant A could read or change tenant B after another
/// tab switched. The shell sends <c>X-OneBiz-Tenant: &lt;slug&gt;</c> on every <c>/api/</c> call; when it differs from the
/// session's selection the gateway answers 409 and does nothing else: no plan lookup, no rate-limit permit, no
/// entitlement call, no proxying. The header is a consistency check, not a credential: the session and the role checks
/// still decide access. Requests without the header (curl, e2e scripts, signup) behave as before.
/// </summary>
internal sealed class TenantPreconditionMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-OneBiz-Tenant";
    public const string MismatchType = "https://onebiz.dev/problems/tenant-mismatch";
    private const int MaxLength = 64;

    public async Task InvokeAsync(HttpContext http)
    {
        if (!http.Request.Headers.TryGetValue(HeaderName, out var values))
        {
            await next(http);
            return;
        }

        // The header never reaches Platform, Medusa, Orchard or any other proxied route, whatever the outcome and
        // whatever the path: it is removed here on every request of the app listener, but checked only under /api/.
        http.Request.Headers.Remove(HeaderName);

        // Only API calls are checked. /bff/* is not: /bff/user is how a tab recovers and /bff/tenant is the switch itself.
        if (!http.Request.Path.StartsWithSegments(BffPaths.Api))
        {
            await next(http);
            return;
        }

        // An anonymous call keeps its 401 from the authorization step; it never gets a 409.
        if (http.User.Identity?.IsAuthenticated != true)
        {
            await next(http);
            return;
        }

        if (!TryGetExpected(values, out var expected))
        {
            await Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid X-OneBiz-Tenant header")
                .ExecuteAsync(http);
            return;
        }

        var auth = await http.AuthenticateAsync();
        var current = auth.Properties is null ? null : TenantSelection.Get(auth.Properties);
        if (string.Equals(current, expected, StringComparison.Ordinal))
        {
            await next(http);
            return;
        }

        http.Response.Headers.CacheControl = "no-store";
        await Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The selected tenant has changed",
            type: MismatchType,
            extensions: new Dictionary<string, object?>
            {
                ["expectedTenant"] = expected,
                ["currentTenant"] = current,
            }).ExecuteAsync(http);
    }

    private static bool TryGetExpected(StringValues values, out string expected)
    {
        expected = string.Empty;
        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Length > MaxLength)
        {
            return false;
        }

        expected = values[0]!;
        return true;
    }
}

internal static class TenantPreconditionExtensions
{
    public static IApplicationBuilder UseTenantPrecondition(this IApplicationBuilder app) =>
        app.UseMiddleware<TenantPreconditionMiddleware>();
}
