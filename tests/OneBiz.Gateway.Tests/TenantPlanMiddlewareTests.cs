using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Options;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.RateLimiting;
using OneBiz.ServiceDefaults;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace OneBiz.Gateway.Tests;

public sealed class TenantPlanMiddlewareTests
{
    private static readonly string AccessToken = EntitlementTestSession.CreateAccessToken(
        """{"organization":["bakery-a"]}""");

    [Theory]
    [InlineData("free")]
    [InlineData("growth")]
    [InlineData(null)]
    public async Task PlanFeatureUsesTheSessionTenantAndToken(string? plan)
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        EnablePolicy(http);
        http.Request.Headers["X-Tenant-Id"] = "forged-tenant";
        var source = new FakeSource { Plan = plan };
        var continued = false;

        await CreateMiddleware(context =>
        {
            var feature = Assert.IsAssignableFrom<ITenantPlanFeature>(context.Features.Get<ITenantPlanFeature>());
            Assert.Equal("bakery-a", feature.Tenant);
            Assert.Equal(plan, feature.PlanCode);
            continued = true;
            return Task.CompletedTask;
        }, provider).InvokeAsync(http, source);

        Assert.True(continued);
        Assert.Equal("bakery-a", source.Tenant);
        Assert.Equal(AccessToken, source.Token);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("json")]
    [InlineData("timeout")]
    [InlineData("circuit")]
    [InlineData("cancellation")]
    [InlineData("unexpected")]
    [InlineData("wrong-tenant")]
    public async Task FailedOrMismatchedLookupKeepsTheTenantAndContinuesWithNoPlan(string failure)
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        EnablePolicy(http);
        var source = new FakeSource
        {
            ResultTenant = failure == "wrong-tenant" ? "bakery-b" : null,
            Error = failure switch
            {
                "http" => new HttpRequestException(),
                "json" => new JsonException(),
                "timeout" => new TimeoutRejectedException(),
                "circuit" => new BrokenCircuitException(),
                "cancellation" => new OperationCanceledException(),
                "unexpected" => new InvalidOperationException(),
                _ => null,
            },
        };
        var continued = false;

        await CreateMiddleware(_ =>
        {
            continued = true;
            return Task.CompletedTask;
        }, provider).InvokeAsync(http, source);

        Assert.True(continued);
        var feature = Assert.IsAssignableFrom<ITenantPlanFeature>(http.Features.Get<ITenantPlanFeature>());
        Assert.Equal("bakery-a", feature.Tenant);
        Assert.Null(feature.PlanCode);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(HttpStatusCode.Forbidden, 403)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 503)]
    public async Task AuthorizationReusesThePlanLookupOutcome(HttpStatusCode? failure, int? expectedStatus)
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        EnablePolicy(http);
        var source = new FakeSource { Error = failure is null ? null : new HttpRequestException(null, null, failure) };
        var authorization = new AuthorizationHandlerContext([new ModuleEntitlementRequirement("crm")], http.User, http);
        var middleware = CreateMiddleware(_ => new ModuleEntitlementHandler(source).HandleAsync(authorization), provider);

        await middleware.InvokeAsync(http, source);

        Assert.Equal(1, source.Calls);
        Assert.Equal(failure is null, authorization.HasSucceeded);
        Assert.Equal(failure is not null, authorization.HasFailed);
        if (expectedStatus is { } status)
        {
            var denial = Assert.IsType<ModuleDenial>(http.Items[typeof(ModuleDenial)]);
            Assert.True(denial.Unavailable);
            Assert.Equal(status, denial.StatusCode);
        }
    }

    [Fact]
    public async Task FailedPlanLookupIsSkippedDuringCooldownAndRetriedAfterward()
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        var clock = new TestClock();
        using var provider = CreateProvider(session, clock);
        var source = new FakeSource { Error = new HttpRequestException() };
        var middleware = CreateMiddleware(_ => Task.CompletedTask, provider);

        var first = session.CreateContext(provider);
        EnablePolicy(first);
        await middleware.InvokeAsync(first, source);
        Assert.Equal(1, source.Calls);
        Assert.Null(first.Features.Get<ITenantPlanFeature>()!.PlanCode);

        source.Error = null;
        clock.UtcNow += TimeSpan.FromSeconds(4);
        var duringCooldown = session.CreateContext(provider);
        EnablePolicy(duringCooldown);
        await middleware.InvokeAsync(duringCooldown, source);
        Assert.Equal(1, source.Calls);
        Assert.Equal(new TenantPlanFeature("bakery-a", null), duringCooldown.Features.Get<ITenantPlanFeature>());

        var authorization = new AuthorizationHandlerContext(
            [new ModuleEntitlementRequirement("crm")], duringCooldown.User, duringCooldown);
        await new ModuleEntitlementHandler(source).HandleAsync(authorization);
        Assert.True(authorization.HasSucceeded);
        Assert.Equal(2, source.Calls);

        clock.UtcNow += TimeSpan.FromSeconds(1);
        var afterCooldown = session.CreateContext(provider);
        EnablePolicy(afterCooldown);
        await middleware.InvokeAsync(afterCooldown, source);
        Assert.Equal(3, source.Calls);
        Assert.Equal("growth", afterCooldown.Features.Get<ITenantPlanFeature>()!.PlanCode);
    }

    [Fact]
    public async Task RequestSpanKeepsTheSessionTenantSlugDuringTheFailureCooldown()
    {
        const string sourceName = "OneBiz.Gateway.Tests.PlanMiddleware";
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var activitySource = new ActivitySource(sourceName);
        var session = new EntitlementTestSession(accessToken: AccessToken);
        using var provider = CreateProvider(session, new TestClock());
        var source = new FakeSource { Error = new HttpRequestException() };
        var middleware = CreateMiddleware(_ => Task.CompletedTask, provider);

        var first = session.CreateContext(provider);
        EnablePolicy(first);
        await middleware.InvokeAsync(first, source);
        Assert.Equal(1, source.Calls);

        var duringCooldown = session.CreateContext(provider);
        EnablePolicy(duringCooldown);
        using var span = activitySource.StartActivity("request");
        await middleware.InvokeAsync(duringCooldown, source);

        Assert.Equal(1, source.Calls);
        Assert.Equal("bakery-a", span?.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Theory]
    [InlineData("/bff/user", null)]
    [InlineData("/health", null)]
    [InlineData("/index.html", null)]
    [InlineData("/apps/crm", null)]
    [InlineData("/api/platform/tenant", null)]
    [InlineData("/apps/crm", "another-policy")]
    public async Task EndpointsWithoutOurPolicyDoNotLookUpPlans(string path, string? policy)
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        http.Request.Path = new PathString(path);
        if (policy is not null)
        {
            EnablePolicy(http, policy);
        }

        var source = new FakeSource();
        var continued = false;
        await CreateMiddleware(_ =>
        {
            continued = true;
            return Task.CompletedTask;
        }, provider).InvokeAsync(http, source);

        Assert.True(continued);
        Assert.Null(source.Tenant);
        Assert.Null(http.Features.Get<ITenantPlanFeature>());
    }

    [Theory]
    [InlineData(false, "bakery-a", true, true)]
    [InlineData(true, null, true, true)]
    [InlineData(true, "bakery-a", false, false)]
    [InlineData(true, "bakery-a", true, false)]
    public async Task MissingIdentityTenantOrMembershipDoesNotUseATenantBucket(
        bool authenticated, string? tenant, bool withToken, bool member)
    {
        var token = member ? AccessToken : EntitlementTestSession.CreateAccessToken("""{"organization":["bakery-b"]}""");
        var session = new EntitlementTestSession(tenant, withToken, token);
        Assert.IsType<ClaimsIdentity>(session.User.Identity).AddClaim(new Claim(TenantClaims.Organization, "bakery-a"));
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        EnablePolicy(http);
        if (!authenticated)
        {
            http.User = new ClaimsPrincipal();
        }

        var source = new FakeSource();
        var continued = false;
        await CreateMiddleware(_ =>
        {
            continued = true;
            return Task.CompletedTask;
        }, provider).InvokeAsync(http, source);

        Assert.True(continued);
        Assert.Null(source.Tenant);
        Assert.Null(http.Features.Get<ITenantPlanFeature>());
        var policy = new TenantPlanRateLimiterPolicy(provider.GetRequiredService<IOptions<RateLimitOptions>>());
        var partition = policy.GetPartition(http);
        Assert.Equal(authenticated ? "user:user-1" : "ip:", partition.PartitionKey);
        using var limiter = partition.Factory(partition.PartitionKey);
        Assert.Equal(30, limiter.GetStatistics()!.CurrentAvailablePermits);
    }

    [Fact]
    public async Task RequestCancellationPropagatesWithoutRunningTheEndpoint()
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        EnablePolicy(http);
        http.RequestAborted = new CancellationToken(canceled: true);
        var source = new FakeSource { Error = new OperationCanceledException(http.RequestAborted) };
        var middleware = CreateMiddleware(_ => throw new InvalidOperationException("Canceled requests must stop."), provider);

        await Assert.ThrowsAsync<OperationCanceledException>(() => middleware.InvokeAsync(http, source));
    }

    private static void EnablePolicy(HttpContext http, string policy = TenantPlanRateLimiterPolicy.Name) =>
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask,
            new EndpointMetadataCollection(new EnableRateLimitingAttribute(policy)), "test"));

    private static TenantPlanMiddleware CreateMiddleware(RequestDelegate next, IServiceProvider provider) =>
        new(next, provider.GetRequiredService<IMemoryCache>(), provider.GetRequiredService<IOptions<RateLimitOptions>>());

    private static ServiceProvider CreateProvider(EntitlementTestSession session, ISystemClock? clock = null)
    {
        var services = new ServiceCollection();
        session.Register(services);
        services.AddMemoryCache(options => options.Clock = clock);
        services.AddOptions<RateLimitOptions>();
        return services.BuildServiceProvider();
    }

    private sealed class TestClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UnixEpoch;
    }

    private sealed class FakeSource : IEntitlementSource
    {
        public string? Plan { get; init; } = "growth";

        public string? ResultTenant { get; init; }

        public Exception? Error { get; set; }

        public string? Tenant { get; private set; }

        public string? Token { get; private set; }

        public int Calls { get; private set; }

        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken)
        {
            Tenant = tenant;
            Token = accessToken;
            Calls++;
            return Error is null
                ? ValueTask.FromResult(new TenantEntitlements(ResultTenant ?? tenant, Plan, new HashSet<string> { "crm" }))
                : ValueTask.FromException<TenantEntitlements>(Error);
        }

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Plan resolution must not load the catalog.");
    }
}
