using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace OneBiz.Gateway.RateLimiting;

/// <summary>
/// Per-IP budget for public anonymous routes such as tenant websites, without inspecting the BFF session or tenant plan.
/// </summary>
internal sealed class AnonymousRateLimiterPolicy(IOptions<RateLimitOptions> options) : IRateLimiterPolicy<string>
{
    public const string Name = "anonymous";

    private readonly int _limit = options.Value.Anonymous;

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => RejectAsync;

    public RateLimitPartition<string> GetPartition(HttpContext http)
    {
        var key = $"anonymous:ip:{http.Connection.RemoteIpAddress}";
        return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = _limit,
            TokensPerPeriod = TokensPerPeriod(_limit),
            ReplenishmentPeriod = RateLimitOptions.ReplenishmentPeriod,
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    }

    private static int TokensPerPeriod(int limit) => Math.Max(1, limit / 6);

    private ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken) =>
        RateLimitResponse.RejectAsync(context, Name, _limit, RateLimitOptions.ReplenishmentPeriod / TokensPerPeriod(_limit));
}
