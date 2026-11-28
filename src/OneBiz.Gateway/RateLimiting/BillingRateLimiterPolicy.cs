using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.RateLimiting;

internal sealed class BillingRateLimiterPolicy(IOptions<RateLimitOptions> options) : IRateLimiterPolicy<string>
{
    public const string Name = "billing";

    private static readonly TimeSpan ReplenishmentPeriod = TimeSpan.FromMinutes(1);
    private readonly int _limit = options.Value.Billing;

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => RejectAsync;

    public RateLimitPartition<string> GetPartition(HttpContext http)
    {
        var key = http.User.Identity?.IsAuthenticated == true
            && http.User.FindFirstValue(OidcClaims.Subject) is { Length: > 0 } subject
            ? $"billing:user:{subject}"
            : $"billing:ip:{http.Connection.RemoteIpAddress}";

        // Partitioned token buckets replenish proportionally to elapsed time.
        return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = _limit,
            TokensPerPeriod = _limit,
            ReplenishmentPeriod = ReplenishmentPeriod,
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    }

    private ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken) =>
        RateLimitResponse.RejectAsync(context, Name, _limit, ReplenishmentPeriod / _limit);
}
