using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OneBiz.Gateway.RateLimiting;

namespace OneBiz.Gateway.Tests;

public sealed class TenantPlanRateLimiterPolicyTests
{
    [Theory]
    [InlineData("free", "free", 60)]
    [InlineData("growth", "growth", 300)]
    [InlineData("pro", "pro", 1200)]
    [InlineData("business", "business", 3000)]
    [InlineData("enterprise", "enterprise", 10000)]
    [InlineData("unknown", "free", 60)]
    [InlineData("anonymous", "free", 60)]
    [InlineData(null, "free", 60)]
    public void TenantPlanSelectsTheKeyAndBudget(string? plan, string effectivePlan, int limit)
    {
        var http = CreateContext();
        http.Features.Set<ITenantPlanFeature>(new TenantPlanFeature("bakery-a", plan));
        var policy = new TenantPlanRateLimiterPolicy(Options.Create(new RateLimitOptions()));

        var partition = policy.GetPartition(http);

        Assert.Equal($"tenant:bakery-a:{effectivePlan}", partition.PartitionKey);
        using var limiter = partition.Factory(partition.PartitionKey);
        Assert.IsType<TokenBucketRateLimiter>(limiter);
        using var allowed = limiter.AttemptAcquire(limit);
        using var denied = limiter.AttemptAcquire();
        Assert.True(allowed.IsAcquired);
        Assert.False(denied.IsAcquired);
        Assert.True(denied.TryGetMetadata(MetadataName.RetryAfter, out var retry));
        Assert.True(retry > TimeSpan.Zero);
    }

    [Fact]
    [Trait("Category", "Timing")]
    public async Task PartitionedBucketRefillsBeforeTheTenSecondPeriod()
    {
        var http = CreateContext();
        http.Features.Set<ITenantPlanFeature>(new TenantPlanFeature("bakery-a", "free"));
        var policy = new TenantPlanRateLimiterPolicy(Options.Create(new RateLimitOptions()));
        using var limiter = PartitionedRateLimiter.Create<HttpContext, string>(policy.GetPartition);
        using var drained = limiter.AttemptAcquire(http, 60);
        using var denied = limiter.AttemptAcquire(http);
        Assert.True(drained.IsAcquired);
        Assert.False(denied.IsAcquired);

        var ct = TestContext.Current.CancellationToken;
        await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
        var available = limiter.GetStatistics(http)!.CurrentAvailablePermits;
        Assert.True(available > 0);
        using var drainedAgain = limiter.AttemptAcquire(http, (int)available);
        Assert.True(drainedAgain.IsAcquired);

        await Task.Delay(TimeSpan.FromSeconds(10.5), ct);
        using var refilled = limiter.AttemptAcquire(http, 10);
        Assert.True(refilled.IsAcquired);
    }

    [Theory]
    [InlineData(true, "user-1", "user:user-1")]
    [InlineData(true, "user-2", "user:user-2")]
    [InlineData(true, null, "ip:192.0.2.1")]
    [InlineData(false, "user-1", "ip:192.0.2.1")]
    public void WithoutATenantTheAnonymousBudgetIsPerUserOrIp(bool authenticated, string? subject, string key)
    {
        var http = CreateContext(authenticated, subject);
        if (!authenticated)
        {
            http.Features.Set<ITenantPlanFeature>(new TenantPlanFeature("bakery-a", "enterprise"));
        }

        var policy = new TenantPlanRateLimiterPolicy(Options.Create(new RateLimitOptions()));
        var partition = policy.GetPartition(http);

        Assert.Equal(key, partition.PartitionKey);
        using var limiter = partition.Factory(partition.PartitionKey);
        Assert.Equal(30, limiter.GetStatistics()!.CurrentAvailablePermits);
    }

    [Theory]
    [InlineData(true, "3")]
    [InlineData(false, "5")]
    public async Task RejectionUsesLeaseRetryMetadataOrTimeToRefillOneToken(bool withMetadata, string expectedRetry)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        using var provider = services.BuildServiceProvider();
        var http = CreateContext();
        http.RequestServices = provider;
        http.Response.Body = new MemoryStream();
        http.Features.Set<ITenantPlanFeature>(new TenantPlanFeature("bakery-a", "unknown"));
        var policy = new TenantPlanRateLimiterPolicy(Options.Create(new RateLimitOptions { Free = 12 }));
        using var lease = new RejectedLease(withMetadata);

        await policy.OnRejected!(new OnRejectedContext { HttpContext = http, Lease = lease }, TestContext.Current.CancellationToken);

        Assert.Equal(429, http.Response.StatusCode);
        Assert.Equal(expectedRetry, http.Response.Headers.RetryAfter.ToString());
        Assert.StartsWith("application/problem+json", http.Response.ContentType, StringComparison.Ordinal);
        http.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(http.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("https://onebiz.dev/problems/rate-limited", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("Too many requests", json.RootElement.GetProperty("title").GetString());
        Assert.Equal("free", json.RootElement.GetProperty("plan").GetString());
        Assert.Equal(12, json.RootElement.GetProperty("limit").GetInt32());
    }

    [Theory]
    [InlineData("Free", 0)]
    [InlineData("Growth", 0)]
    [InlineData("Pro", 0)]
    [InlineData("Business", 0)]
    [InlineData("Enterprise", 0)]
    [InlineData("Anonymous", 0)]
    [InlineData("Billing", 0)]
    [InlineData("Sites", 0)]
    [InlineData("Free", -1)]
    [InlineData("Growth", -1)]
    [InlineData("Pro", -1)]
    [InlineData("Business", -1)]
    [InlineData("Enterprise", -1)]
    [InlineData("Anonymous", -1)]
    [InlineData("Billing", -1)]
    public async Task NonpositiveConfiguredLimitsFailAtStartup(string plan, int limit)
    {
        // These in-memory hosts do not need file watchers or configuration reloads.
        var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"RateLimits:{plan}"] = limit.ToString(CultureInfo.InvariantCulture),
        });
        builder.Services.AddTenantPlanRateLimiting(builder.Configuration);
        await using var app = builder.Build();

        await Assert.ThrowsAsync<OptionsValidationException>(() => app.StartAsync(TestContext.Current.CancellationToken));
    }

    private static DefaultHttpContext CreateContext(bool authenticated = true, string? subject = "user-1") => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(subject is null ? [] : [new Claim("sub", subject)],
            authenticated ? "test" : null)),
        Connection = { RemoteIpAddress = IPAddress.Parse("192.0.2.1") },
    };

    private sealed class RejectedLease(bool withMetadata) : RateLimitLease
    {
        public override bool IsAcquired => false;

        public override IEnumerable<string> MetadataNames => withMetadata ? [MetadataName.RetryAfter.Name] : [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = withMetadata && metadataName == MetadataName.RetryAfter.Name ? TimeSpan.FromSeconds(2.2) : null;
            return metadata is not null;
        }
    }
}
