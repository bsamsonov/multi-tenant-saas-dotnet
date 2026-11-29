namespace OneBiz.Gateway.Shell;

/// <summary>Route constraint <c>shellroute</c>: the SPA fallback only matches client routes (see <see cref="ShellPaths.IsClientRoute"/>).</summary>
internal sealed class ShellRouteConstraint : IRouteConstraint
{
    public const string Name = "shellroute";

    public bool Match(HttpContext? httpContext, IRouter? route, string routeKey, RouteValueDictionary values, RouteDirection routeDirection) =>
        // No request (link generation): nothing to exclude.
        httpContext is null || ShellPaths.IsClientRoute(httpContext.Request.Path);
}
