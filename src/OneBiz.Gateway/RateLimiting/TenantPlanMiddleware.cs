using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.RateLimiting;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Entitlements;

namespace OneBiz.Gateway.RateLimiting;

/// <summary>Bridges the asynchronous cached plan lookup to the limiter's synchronous partitioner.</summary>
internal sealed class TenantPlanMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, IEntitlementSource source)
    {
        // Endpoint metadata keeps plan lookups aligned with policy opt-ins, including YARP routes.
        if (http.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName
            != TenantPlanRateLimiterPolicy.Name || http.User.Identity?.IsAuthenticated != true)
        {
            await next(http);
            return;
        }

        var auth = await http.AuthenticateAsync();
        var tenant = auth.Properties is null ? null : TenantSelection.Get(auth.Properties);
        if (auth.Succeeded && !string.IsNullOrWhiteSpace(tenant))
        {
            // Keep the tenant even without a token or a successful lookup: its budget must fall back to free.
            http.Features.Set<ITenantPlanFeature>(new TenantPlanFeature(tenant, null));
            var accessToken = auth.Properties?.GetTokenValue("access_token");
            if (!string.IsNullOrWhiteSpace(accessToken))
            {
                try
                {
                    var entitlements = await source.GetAsync(tenant, accessToken, http.RequestAborted);
                    if (entitlements.Tenant == tenant)
                    {
                        http.Features.Set<ITenantPlanFeature>(new TenantPlanFeature(tenant, entitlements.PlanCode));
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException
                    || !http.RequestAborted.IsCancellationRequested)
                {
                    // Authorization or Platform still decides access; an unavailable plan only reduces the budget.
                }
            }
        }

        await next(http);
    }
}

/// <summary>Carries only session-derived tenant data so client headers cannot choose a rate-limit partition.</summary>
internal interface ITenantPlanFeature
{
    string Tenant { get; }

    string? PlanCode { get; }
}

internal sealed record TenantPlanFeature(string Tenant, string? PlanCode) : ITenantPlanFeature;
