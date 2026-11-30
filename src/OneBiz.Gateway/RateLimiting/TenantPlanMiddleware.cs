using System.Diagnostics;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Entitlements;
using OneBiz.ServiceDefaults;

namespace OneBiz.Gateway.RateLimiting;

/// <summary>Bridges the asynchronous cached plan lookup to the limiter's synchronous partitioner.</summary>
internal sealed class TenantPlanMiddleware(RequestDelegate next, IMemoryCache cache, IOptions<RateLimitOptions> options)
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
        var accessToken = auth.Properties?.GetTokenValue("access_token");
        if (auth.Succeeded && !string.IsNullOrWhiteSpace(tenant) && accessToken is not null
            && TenantClaims.HasMembership(accessToken, tenant))
        {
            // The membership check above confirmed the session tenant, so the span carries it even during the cooldown.
            TenantTelemetry.Tag(Activity.Current, null, tenant);
            string? planCode = null;
            var failureKey = (typeof(TenantPlanMiddleware), tenant);
            // During the cooldown, authorization can still look up entitlements if the request passes the limiter.
            if (!cache.TryGetValue(failureKey, out _))
            {
                try
                {
                    var entitlements = await RequestTenantEntitlements.GetAsync(http, source, tenant, accessToken);
                    if (entitlements.Tenant == tenant)
                    {
                        planCode = entitlements.PlanCode;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException
                    || !http.RequestAborted.IsCancellationRequested)
                {
                    cache.Set(failureKey, true, options.Value.FailureCooldown);
                }
            }

            http.Features.Set<ITenantPlanFeature>(new TenantPlanFeature(tenant, planCode));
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
