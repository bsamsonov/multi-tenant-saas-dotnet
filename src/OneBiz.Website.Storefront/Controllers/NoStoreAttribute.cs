using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;

namespace OneBiz.Website.Storefront.Controllers;

/// <summary>Pages that show cart or order data must never be stored by a browser or a shared cache.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ShopNoStoreAttribute : ActionFilterAttribute
{
    public override void OnResultExecuting(ResultExecutingContext context)
    {
        var response = context.HttpContext.Response;
        // Set when the headers are sent so that no later component replaces the value.
        response.OnStarting(static state =>
        {
            var r = (HttpResponse)state;
            r.Headers[HeaderNames.CacheControl] = "no-store";
            r.Headers.Pragma = "no-cache";
            return Task.CompletedTask;
        }, response);
    }
}
