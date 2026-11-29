using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using OneBiz.Gateway.Entitlements;
using OneBiz.ServiceDefaults;

namespace OneBiz.Gateway.Tests;

public sealed class TenantTelemetryTests
{
    private const string SourceName = "OneBiz.Gateway.Tests";

    private static readonly ActivitySource Source = new(SourceName);

    [Fact]
    public async Task RequestSpanIsTaggedWithTheSessionTenantSlugOnly()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var http = new DefaultHttpContext();
        // A forged header must not reach the span: the tenant comes from the caller's session.
        http.Request.Headers["X-Tenant-Id"] = "bakery-b";
        http.Request.Headers["baggage"] = "onebiz.tenant_slug=bakery-b";

        using var span = Source.StartActivity("request");
        await RequestTenantEntitlements.GetAsync(http, new StubSource(), "bakery-a", "token");

        Assert.Equal("bakery-a", span?.GetTagItem(TenantTelemetry.TenantSlugAttribute));
        Assert.Null(span?.GetTagItem(TenantTelemetry.TenantIdAttribute));
    }

    private sealed class StubSource : IEntitlementSource
    {
        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new TenantEntitlements(tenant, "growth", new HashSet<string>()));

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Not used.");
    }
}
