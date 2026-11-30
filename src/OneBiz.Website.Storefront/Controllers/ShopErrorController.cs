using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using OneBiz.Website.Storefront.ViewModels;

namespace OneBiz.Website.Storefront.Controllers;

/// <summary>The page behind a bodiless error status of a site (404, 403, 400 and others): shown in the site theme with the original status.</summary>
public sealed class ShopErrorController : Controller
{
    public const string RoutePrefix = "shop-error";

    [AllowAnonymous]
    [IgnoreAntiforgeryToken]
    [Route(RoutePrefix + "/{code:int}")]
    public IActionResult Index(int code)
    {
        var status = code is >= 400 and <= 599 ? code : StatusCodes.Status404NotFound;
        Response.StatusCode = status;
        return View("Index", new ShopErrorViewModel { Status = status, Title = TitleFor(status), Message = MessageFor(status) });
    }

    private static string TitleFor(int status) => status switch
    {
        StatusCodes.Status404NotFound => "Page not found",
        StatusCodes.Status403Forbidden or StatusCodes.Status401Unauthorized => "Not allowed",
        StatusCodes.Status400BadRequest => "That did not work",
        _ => "Something went wrong",
    };

    private static string MessageFor(int status) => status switch
    {
        StatusCodes.Status404NotFound => "We could not find the page you were looking for. It may have moved, or the address may be mistyped.",
        StatusCodes.Status403Forbidden or StatusCodes.Status401Unauthorized => "You do not have access to this page.",
        StatusCodes.Status400BadRequest => "The request could not be processed. Please go back and try again.",
        _ => "Please try again in a moment.",
    };
}
