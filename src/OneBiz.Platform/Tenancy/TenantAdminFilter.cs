using OneBiz.Contracts;

namespace OneBiz.Platform.Tenancy;

/// <summary>
/// Requires the <c>tenant-admin</c> role in the organization that <see cref="TenantResolutionFilter"/> resolved for this
/// request, the same tenant the database layer uses for RLS. The role is read from the object form of the
/// "organization" claim, so being an admin of one organization says nothing about another. Must run after the
/// resolution filter; if no tenant is resolved the request is rejected (fail closed).
/// </summary>
internal sealed class TenantAdminFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var tenant = http.RequestServices.GetRequiredService<TenantContext>();
        if (!tenant.IsResolved || !TenantClaims.HasRole(http.User, tenant.Slug, TenantRoles.TenantAdmin))
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Tenant admin role required");
        }

        return await next(context);
    }
}

internal static class TenantAdminFilterExtensions
{
    /// <summary>Adds <see cref="TenantAdminFilter"/>; the builder must already sit behind <see cref="TenantResolutionFilter"/>.</summary>
    public static TBuilder RequireTenantAdmin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter<TBuilder, TenantAdminFilter>();
}
