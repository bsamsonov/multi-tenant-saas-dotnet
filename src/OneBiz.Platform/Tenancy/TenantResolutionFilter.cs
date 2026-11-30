using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data;
using OneBiz.ServiceDefaults;

namespace OneBiz.Platform.Tenancy;

/// <summary>
/// Resolves the tenant for the request from the <c>X-Tenant-Id</c> header and checks it against
/// the tenants in the access token. The header only says which tenant the caller wants;
/// the token says which tenants the caller may use. A forged header cannot widen access.
/// Then maps the organization alias to the tenant row (the tenants catalog has no RLS).
/// </summary>
internal sealed class TenantResolutionFilter : IEndpointFilter
{
    public const string HeaderName = "X-Tenant-Id";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var memberships = TenantClaims.Tenants(http.User);
        string? requested = http.Request.Headers[HeaderName];

        if (string.IsNullOrWhiteSpace(requested))
        {
            if (memberships.Count != 1)
            {
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Tenant is required",
                    detail: $"Send the {HeaderName} header with one of your tenants.");
            }

            requested = memberships[0];
        }
        else if (!memberships.Contains(requested, StringComparer.Ordinal))
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Not a member of this tenant");
        }

        var db = http.RequestServices.GetRequiredService<PlatformDbContext>();
        var tenantId = await db.Tenants
            .Where(t => t.Slug == requested)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(http.RequestAborted);
        if (tenantId is null)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Tenant is not provisioned",
                detail: $"The organization '{requested}' exists in the identity provider but not in the control plane.");
        }

        http.RequestServices.GetRequiredService<TenantContext>().Set(requested, tenantId.Value);
        // The id comes from the registry row found by the slug that the token's memberships confirmed.
        TenantTelemetry.Tag(Activity.Current, tenantId.Value, requested);
        return await next(context);
    }
}
