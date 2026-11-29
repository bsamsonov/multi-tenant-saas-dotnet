using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace OneBiz.Website.Provisioning;

internal static class SiteProvisioningEndpoints
{
    public static IEndpointRouteBuilder MapSiteProvisioningEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/onebiz/sites")
            .RequireAuthorization(ProvisioningAuthentication.Policy);

        group.MapPut("/{slug}", PutSiteAsync);
        group.MapGet("/{slug}", GetSiteAsync);

        return routes;
    }

    private static async Task<Results<Ok<SiteProvisioningResponse>, ValidationProblem, ProblemHttpResult>> PutSiteAsync(
        string slug,
        SiteDesiredStateRequest request,
        SiteProvisioningService service,
        HttpContext httpContext)
    {
        var errors = SiteValidation.ValidatePut(slug, request, out var normalizedName, out var enabled, out var commerce);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var outcome = await service.ApplyAsync(slug, normalizedName, enabled, commerce);
        if (outcome.IsBusy)
        {
            httpContext.Response.Headers.RetryAfter = "5";
            return TypedResults.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Site provisioning is busy");
        }

        if (outcome.IsFailure || outcome.Response is null)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: "Site provisioning failed");
        }

        return TypedResults.Ok(outcome.Response);
    }

    private static async Task<Results<Ok<SiteStatusResponse>, NotFound>> GetSiteAsync(
        string slug,
        SiteProvisioningService service)
    {
        var status = await service.GetAsync(slug);
        return status is null ? TypedResults.NotFound() : TypedResults.Ok(status);
    }
}
