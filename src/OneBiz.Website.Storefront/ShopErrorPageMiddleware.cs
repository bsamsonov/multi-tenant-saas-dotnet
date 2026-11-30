using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using OneBiz.Website.Storefront.Controllers;

namespace OneBiz.Website.Storefront;

/// <summary>
/// Gives a response that ends with 400, 403 or 404 and no body a page in the site theme. The tenant pipeline routes a request
/// before module middleware runs and cannot route again, so a status page cannot re-execute the request; this middleware runs the
/// endpoint of <see cref="ShopErrorController"/> itself. Responses with a body (a view, JSON, a redirect) are never touched.
/// </summary>
public sealed class ShopErrorPageMiddleware(RequestDelegate next, IEndpointRouteBuilder routes)
{
    private const string HandledKey = "OneBiz.ShopErrorPage";
    private RouteEndpoint? _endpoint;

    public async Task Invoke(HttpContext context)
    {
        await next(context);

        var response = context.Response;
        var status = response.StatusCode;
        if (response.HasStarted
            || status is not (StatusCodes.Status400BadRequest or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound)
            || response.ContentLength is not null
            || !string.IsNullOrEmpty(response.ContentType)
            || context.Items.ContainsKey(HandledKey)
            || !AcceptsHtml(context.Request)
            || FindEndpoint() is not { RequestDelegate: { } handler } endpoint)
        {
            return;
        }

        context.Items[HandledKey] = true;
        var values = new RouteValueDictionary(endpoint.RoutePattern.Defaults);
        foreach (var required in endpoint.RoutePattern.RequiredValues)
        {
            values[required.Key] = required.Value;
        }

        values["code"] = status;
        context.Request.RouteValues = values;
        context.SetEndpoint(endpoint);
        await handler(context);
    }

    // A client that asks for something else (a JSON API client) keeps the bare status; no Accept header or a browser gets the page.
    private static bool AcceptsHtml(HttpRequest request)
    {
        var accept = request.Headers.Accept.ToString();
        return accept.Length == 0
            || accept.Contains("html", StringComparison.OrdinalIgnoreCase)
            || accept.Contains("*/*", StringComparison.Ordinal);
    }

    private RouteEndpoint? FindEndpoint() =>
        _endpoint ??= routes.DataSources
            .SelectMany(d => d.Endpoints)
            .OfType<RouteEndpoint>()
            .FirstOrDefault(e => string.Equals(e.RoutePattern.RawText, ShopErrorController.RoutePrefix + "/{code:int}", StringComparison.Ordinal));
}
