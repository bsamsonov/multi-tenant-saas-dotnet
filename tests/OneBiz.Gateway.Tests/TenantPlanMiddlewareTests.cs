using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.RateLimiting;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace OneBiz.Gateway.Tests;

public sealed class TenantPlanMiddlewareTests
{
    [Theory]
    [InlineData("free")]
    [InlineData("growth")]
    [InlineData(null)]
    public async Task PlanFeatureUsesTheSessionTenantAndToken(string? plan)
    {
        var session = new EntitlementTestSession();
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        EnablePolicy(http);
        http.Request.Headers["X-Tenant-Id"] = "forged-tenant";
        var source = new FakeSource { Plan = plan };
        var continued = false;

        await new TenantPlanMiddleware(context =>
        {
            var feature = Assert.IsAssignableFrom<ITenantPlanFeature>(context.Features.Get<ITenantPlanFeature>());
            Assert.Equal("bakery-a", feature.Tenant);
            Assert.Equal(plan, feature.PlanCode);
            continued = true;
            return Task.CompletedTask;
        }).InvokeAsync(http, source);

        Assert.True(continued);
        Assert.Equal("bakery-a", source.Tenant);
        Assert.Equal("access-token", source.Token);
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
        var session = new EntitlementTestSession();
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

        await new TenantPlanMiddleware(_ =>
        {
            continued = true;
            return Task.CompletedTask;
        }).InvokeAsync(http, source);

        Assert.True(continued);
        var feature = Assert.IsAssignableFrom<ITenantPlanFeature>(http.Features.Get<ITenantPlanFeature>());
        Assert.Equal("bakery-a", feature.Tenant);
        Assert.Null(feature.PlanCode);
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
        var session = new EntitlementTestSession();
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        http.Request.Path = new PathString(path);
        if (policy is not null)
        {
            EnablePolicy(http, policy);
        }

        var source = new FakeSource();
        var continued = false;
        await new TenantPlanMiddleware(_ =>
        {
            continued = true;
            return Task.CompletedTask;
        }).InvokeAsync(http, source);

        Assert.True(continued);
        Assert.Null(source.Tenant);
        Assert.Null(http.Features.Get<ITenantPlanFeature>());
    }

    [Theory]
    [InlineData(false, "bakery-a", true)]
    [InlineData(true, null, true)]
    [InlineData(true, "bakery-a", false)]
    public async Task MissingIdentityTenantOrTokenDoesNotLookUpPlans(bool authenticated, string? tenant, bool withToken)
    {
        var session = new EntitlementTestSession(tenant, withToken);
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        EnablePolicy(http);
        if (!authenticated)
        {
            http.User = new ClaimsPrincipal();
        }

        var source = new FakeSource();
        var continued = false;
        await new TenantPlanMiddleware(_ =>
        {
            continued = true;
            return Task.CompletedTask;
        }).InvokeAsync(http, source);

        Assert.True(continued);
        Assert.Null(source.Tenant);
        var feature = http.Features.Get<ITenantPlanFeature>();
        if (authenticated && tenant is not null)
        {
            Assert.NotNull(feature);
            Assert.Equal(tenant, feature.Tenant);
            Assert.Null(feature.PlanCode);
        }
        else
        {
            Assert.Null(feature);
        }
    }

    [Fact]
    public async Task RequestCancellationPropagatesWithoutRunningTheEndpoint()
    {
        var session = new EntitlementTestSession();
        using var provider = CreateProvider(session);
        var http = session.CreateContext(provider);
        EnablePolicy(http);
        http.RequestAborted = new CancellationToken(canceled: true);
        var source = new FakeSource { Error = new OperationCanceledException(http.RequestAborted) };
        var middleware = new TenantPlanMiddleware(_ => throw new InvalidOperationException("Canceled requests must stop."));

        await Assert.ThrowsAsync<OperationCanceledException>(() => middleware.InvokeAsync(http, source));
    }

    private static void EnablePolicy(HttpContext http, string policy = TenantPlanRateLimiterPolicy.Name) =>
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask,
            new EndpointMetadataCollection(new EnableRateLimitingAttribute(policy)), "test"));

    private static ServiceProvider CreateProvider(EntitlementTestSession session)
    {
        var services = new ServiceCollection();
        session.Register(services);
        return services.BuildServiceProvider();
    }

    private sealed class FakeSource : IEntitlementSource
    {
        public string? Plan { get; init; } = "growth";

        public string? ResultTenant { get; init; }

        public Exception? Error { get; init; }

        public string? Tenant { get; private set; }

        public string? Token { get; private set; }

        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken)
        {
            Tenant = tenant;
            Token = accessToken;
            return Error is null
                ? ValueTask.FromResult(new TenantEntitlements(ResultTenant ?? tenant, Plan, new HashSet<string>()))
                : ValueTask.FromException<TenantEntitlements>(Error);
        }

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Plan resolution must not load the catalog.");
    }
}
