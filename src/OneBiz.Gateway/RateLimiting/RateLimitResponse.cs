using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace OneBiz.Gateway.RateLimiting;

internal static class RateLimitResponse
{
    public static async ValueTask RejectAsync(OnRejectedContext context, string plan, int limit, TimeSpan timePerToken)
    {
        var http = context.HttpContext;
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? retry : timePerToken;
        http.Response.Headers.RetryAfter = Math.Max(1, Math.Ceiling(retryAfter.TotalSeconds))
            .ToString(CultureInfo.InvariantCulture);
        await TypedResults.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            type: "https://onebiz.dev/problems/rate-limited",
            title: "Too many requests",
            extensions: new Dictionary<string, object?>
            {
                ["plan"] = plan,
                ["limit"] = limit,
            }).ExecuteAsync(http);
    }
}
