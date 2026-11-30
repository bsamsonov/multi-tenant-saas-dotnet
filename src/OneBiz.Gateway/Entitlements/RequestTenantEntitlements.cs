using System.Diagnostics;
using OneBiz.ServiceDefaults;

namespace OneBiz.Gateway.Entitlements;

/// <summary>Shares the entitlement lookup result or exception within the current request.</summary>
internal sealed class RequestTenantEntitlements(string tenant, string accessToken, Task<TenantEntitlements> result)
{
    private readonly string _tenant = tenant;
    private readonly string _accessToken = accessToken;
    private readonly Task<TenantEntitlements> _result = result;

    public static Task<TenantEntitlements> GetAsync(
        HttpContext http, IEntitlementSource source, string tenant, string accessToken)
    {
        // Callers verify membership first; TenantPlanMiddleware tags too, because it skips this lookup during the
        // failure cooldown. The gateway only knows the slug; Platform spans carry the id.
        TenantTelemetry.Tag(Activity.Current, null, tenant);

        if (http.Features.Get<RequestTenantEntitlements>() is { } lookup
            && lookup._tenant == tenant && lookup._accessToken == accessToken)
        {
            return lookup._result;
        }

        var result = FetchAsync(source, tenant, accessToken, http.RequestAborted);
        http.Features.Set(new RequestTenantEntitlements(tenant, accessToken, result));
        return result;
    }

    private static async Task<TenantEntitlements> FetchAsync(
        IEntitlementSource source, string tenant, string accessToken, CancellationToken cancellationToken) =>
        await source.GetAsync(tenant, accessToken, cancellationToken);
}
