using Microsoft.AspNetCore.Http.HttpResults;
using OneBiz.Platform.Auth;
using OneBiz.Platform.Crm;

namespace OneBiz.Platform.Endpoints;

/// <summary>Tenant-scoped Customer 360 endpoints over projected commerce read models.</summary>
internal static class CrmEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;

    public static IEndpointRouteBuilder MapCrmEndpoints(this IEndpointRouteBuilder routes)
    {
        // Customer emails are personal data; restrict CRM read models to tenant administrators.
        var crm = routes.MapGroup("/crm").RequireAuthorization(RealmRoles.TenantAdmin);
        crm.MapGet("/customers", ListCustomersAsync).WithName("GetCrmCustomers");
        crm.MapGet("/customers/{customerId}", GetCustomerAsync).WithName("GetCrmCustomer");
        return routes;
    }

    private static async Task<Results<Ok<CustomerListResponse>, ValidationProblem>> ListCustomersAsync(
        string? segment, int? limit, int? offset, CustomerInsights insights, CancellationToken cancellationToken)
    {
        Dictionary<string, string[]>? errors = null;

        CustomerSegment? segmentFilter = null;
        if (segment is not null)
        {
            if (CustomerSegmentCodec.TryParse(segment, out var parsed))
            {
                segmentFilter = parsed;
            }
            else
            {
                (errors ??= new(StringComparer.Ordinal))["segment"] = ["Segment must be 'new', 'repeat', or 'vip'."];
            }
        }

        var pageLimit = limit ?? DefaultLimit;
        if (pageLimit is < 1 or > MaxLimit)
        {
            (errors ??= new(StringComparer.Ordinal))["limit"] = [$"Limit must be between 1 and {MaxLimit}."];
        }

        var pageOffset = offset ?? 0;
        if (pageOffset < 0)
        {
            (errors ??= new(StringComparer.Ordinal))["offset"] = ["Offset must be 0 or greater."];
        }

        if (errors is not null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var response = await insights.ListCustomersAsync(segmentFilter, pageLimit, pageOffset, cancellationToken);
        return TypedResults.Ok(response);
    }

    private static async Task<Results<Ok<CustomerProfileResponse>, ProblemHttpResult>> GetCustomerAsync(
        string customerId, CustomerInsights insights, CancellationToken cancellationToken)
    {
        var profile = await insights.GetProfileAsync(customerId, cancellationToken);
        if (profile is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Customer not found");
        }

        return TypedResults.Ok(profile);
    }
}
