using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace OneBiz.Gateway.RateLimiting;

/// <summary>
/// Per-IP budgets of the tenant sites, without inspecting the BFF session or tenant plan. Reads (<c>RateLimits:Sites</c>)
/// are wide because one shop page is a document plus its styles and photos; every other method (cart, checkout, sign-in
/// forms) keeps the narrow anonymous budget (<c>RateLimits:Anonymous</c>) in a bucket of its own.
/// </summary>
internal sealed class SitesRateLimiterPolicy(IOptions<RateLimitOptions> options) : IRateLimiterPolicy<string>
{
    public const string Name = "sites";

    private readonly int _readLimit = options.Value.Sites;
    private readonly int _writeLimit = options.Value.Anonymous;

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected => RejectAsync;

    public RateLimitPartition<string> GetPartition(HttpContext http)
    {
        var limit = LimitFor(http);
        var key = $"{(IsRead(http) ? "sites" : "sites-write")}:ip:{http.Connection.RemoteIpAddress}";
        return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = limit,
            TokensPerPeriod = TokensPerPeriod(limit),
            ReplenishmentPeriod = RateLimitOptions.ReplenishmentPeriod,
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    }

    private int LimitFor(HttpContext http) => IsRead(http) ? _readLimit : _writeLimit;

    private static bool IsRead(HttpContext http) =>
        HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method);

    private static int TokensPerPeriod(int limit) => Math.Max(1, limit / 6);

    private ValueTask RejectAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var limit = LimitFor(context.HttpContext);
        return RateLimitResponse.RejectAsync(
            context, Name, limit, RateLimitOptions.ReplenishmentPeriod / TokensPerPeriod(limit));
    }
}
