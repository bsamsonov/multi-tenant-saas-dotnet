using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.RateLimiting;

/// <summary>
/// Shares a tenant's budget across users on this gateway instance. Multiple instances need a distributed or edge limiter.
/// </summary>
internal sealed class TenantPlanRateLimiterPolicy(IOptions<RateLimitOptions> options) : IRateLimiterPolicy<string>
{
    public const string Name = "tenant-plan";

    private readonly RateLimitOptions _options = options.Value;

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => RejectAsync;

    public RateLimitPartition<string> GetPartition(HttpContext http)
    {
        var (key, _, limit) = Resolve(http);
        return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = limit,
            TokensPerPeriod = TokensPerPeriod(limit),
            ReplenishmentPeriod = RateLimitOptions.ReplenishmentPeriod,
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    }

    private (string Key, string Plan, int Limit) Resolve(HttpContext http)
    {
        if (http.User.Identity?.IsAuthenticated == true)
        {
            if (http.Features.Get<ITenantPlanFeature>() is { Tenant.Length: > 0 } feature)
            {
                var (plan, limit) = _options.Resolve(feature.PlanCode);
                // A plan change switches the tenant to that plan's bucket at once.
                return ($"tenant:{feature.Tenant}:{plan}", plan, limit);
            }

            if (http.User.FindFirstValue(OidcClaims.Subject) is { Length: > 0 } subject)
            {
                return ($"user:{subject}", "anonymous", _options.Anonymous);
            }
        }

        return ($"ip:{http.Connection.RemoteIpAddress}", "anonymous", _options.Anonymous);
    }

    // Round the refill rate down, with at least one token per period so small budgets can recover.
    private static int TokensPerPeriod(int limit) => Math.Max(1, limit / 6);

    private ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var (_, plan, limit) = Resolve(context.HttpContext);
        return RateLimitResponse.RejectAsync(context, plan, limit, RateLimitOptions.ReplenishmentPeriod / TokensPerPeriod(limit));
    }
}
