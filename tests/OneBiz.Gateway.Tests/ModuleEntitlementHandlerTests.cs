using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Gateway.Entitlements;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace OneBiz.Gateway.Tests;

public sealed class ModuleEntitlementHandlerTests
{
    private static readonly string AccessToken = EntitlementTestSession.CreateAccessToken(
        """{"organization":["bakery-a"]}""");

    [Theory]
    [InlineData("crm", true)]
    [InlineData("website", false)]
    public async Task SessionTenantDeterminesModuleAccess(string module, bool allowed)
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        var services = new ServiceCollection();
        session.Register(services);
        using var provider = services.BuildServiceProvider();
        var http = session.CreateContext(provider);
        http.Request.Headers["X-Tenant-Id"] = "forged-tenant";
        var source = new FakeSource();
        var requirement = new ModuleEntitlementRequirement(module);
        var context = new AuthorizationHandlerContext([requirement], http.User, http);

        await new ModuleEntitlementHandler(source).HandleAsync(context);

        Assert.Equal(allowed, context.HasSucceeded);
        Assert.Equal(!allowed, context.HasFailed);
        Assert.Equal("bakery-a", source.Tenant);
        Assert.Equal(AccessToken, source.Token);
        Assert.Equal(allowed ? 0 : 1, source.CatalogCalls);
        if (!allowed)
        {
            var denial = Assert.IsType<ModuleDenial>(http.Items[typeof(ModuleDenial)]);
            Assert.Equal("free", denial.CurrentPlan);
            Assert.Equal("growth", denial.UpgradeTo);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("bakery-a", false)]
    public async Task MissingTenantOrTokenFailsWithoutLoadingEntitlements(string? tenant, bool withToken)
    {
        var session = new EntitlementTestSession(tenant, withToken, AccessToken);
        var services = new ServiceCollection();
        session.Register(services);
        using var provider = services.BuildServiceProvider();
        var http = session.CreateContext(provider);
        var source = new FakeSource();
        var context = new AuthorizationHandlerContext([new ModuleEntitlementRequirement("crm")], http.User, http);

        await new ModuleEntitlementHandler(source).HandleAsync(context);

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        Assert.Null(source.Tenant);
    }

    [Fact]
    public async Task UnauthenticatedRequestIsLeftForTheDefaultChallenge()
    {
        var source = new FakeSource();
        var context = new AuthorizationHandlerContext([new ModuleEntitlementRequirement("crm")], new ClaimsPrincipal(), null);

        await new ModuleEntitlementHandler(source).HandleAsync(context);

        Assert.False(context.HasSucceeded);
        Assert.False(context.HasFailed);
        Assert.Null(source.Tenant);
    }

    [Theory]
    [InlineData(null, 503)]
    [InlineData(HttpStatusCode.Unauthorized, 403)]
    [InlineData(HttpStatusCode.Forbidden, 403)]
    [InlineData(HttpStatusCode.InternalServerError, 503)]
    public async Task FailedLookupNeverAllowsAccess(HttpStatusCode? upstreamStatus, int expectedStatus)
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        var services = new ServiceCollection();
        session.Register(services);
        using var provider = services.BuildServiceProvider();
        var http = session.CreateContext(provider);
        var source = new FakeSource { Error = new HttpRequestException("Platform unavailable", null, upstreamStatus) };
        var context = new AuthorizationHandlerContext([new ModuleEntitlementRequirement("crm")], http.User, http);

        await new ModuleEntitlementHandler(source).HandleAsync(context);

        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);
        var denial = Assert.IsType<ModuleDenial>(http.Items[typeof(ModuleDenial)]);
        Assert.True(denial.Unavailable);
        Assert.Equal(expectedStatus, denial.StatusCode);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("timeout")]
    [InlineData("circuit")]
    [InlineData("cancellation")]
    public async Task InvalidResponsesAndResilienceFailuresReturnAServiceUnavailableProblem(string failure)
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        var services = new ServiceCollection();
        session.Register(services);
        using var provider = services.BuildServiceProvider();
        var http = session.CreateContext(provider);
        Exception error = failure switch
        {
            "json" => new JsonException(),
            "timeout" => new TimeoutRejectedException(),
            "circuit" => new BrokenCircuitException(),
            _ => new OperationCanceledException(),
        };
        var requirement = new ModuleEntitlementRequirement("crm");
        var context = new AuthorizationHandlerContext([requirement], http.User, http);
        await new ModuleEntitlementHandler(new FakeSource { Error = error }).HandleAsync(context);
        Assert.False(context.HasSucceeded);
        Assert.True(context.HasFailed);

        await new ModuleAuthorizationResultHandler().HandleAsync(
            _ => throw new InvalidOperationException("Denied endpoint must not run."), http,
            new AuthorizationPolicyBuilder().AddRequirements(requirement).Build(),
            PolicyAuthorizationResult.Forbid(AuthorizationFailure.Failed(context.FailureReasons)));

        Assert.Equal(503, http.Response.StatusCode);
        Assert.StartsWith("application/problem+json", http.Response.ContentType, StringComparison.Ordinal);
        http.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(http.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Entitlements unavailable", json.RootElement.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData(null, "growth")]
    [InlineData("http", null)]
    [InlineData("unexpected", null)]
    public async Task DenialProducesAnUpgradeProblem(string? catalogFailure, string? expectedUpgrade)
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        var services = new ServiceCollection();
        session.Register(services);
        using var provider = services.BuildServiceProvider();
        var http = session.CreateContext(provider);
        var requirement = new ModuleEntitlementRequirement("website");
        var context = new AuthorizationHandlerContext([requirement], http.User, http);
        var source = new FakeSource
        {
            CatalogError = catalogFailure switch
            {
                "http" => new HttpRequestException(),
                "unexpected" => new InvalidOperationException(),
                _ => null,
            },
        };
        await new ModuleEntitlementHandler(source).HandleAsync(context);
        var failure = AuthorizationFailure.Failed(context.FailureReasons);
        var policy = new AuthorizationPolicyBuilder().AddRequirements(requirement).Build();

        await new ModuleAuthorizationResultHandler().HandleAsync(
            _ => throw new InvalidOperationException("Denied endpoint must not run."), http, policy,
            PolicyAuthorizationResult.Forbid(failure));

        Assert.Equal(403, http.Response.StatusCode);
        Assert.StartsWith("application/problem+json", http.Response.ContentType, StringComparison.Ordinal);
        http.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(http.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        var problem = json.RootElement;
        Assert.Equal("https://onebiz.dev/problems/module-not-in-plan", problem.GetProperty("type").GetString());
        Assert.Equal("Module not in plan", problem.GetProperty("title").GetString());
        Assert.Equal("website", problem.GetProperty("module").GetString());
        Assert.Equal("free", problem.GetProperty("currentPlan").GetString());
        Assert.Equal(expectedUpgrade, problem.GetProperty("upgradeTo").GetString());
        Assert.Equal("/api/platform/subscription", problem.GetProperty("upgradeUrl").GetString());
        Assert.Equal(1, source.CatalogCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OtherAuthorizationResultsUseTheDefaultHandler(bool challenge)
    {
        var session = new EntitlementTestSession();
        var services = new ServiceCollection();
        session.Register(services);
        using var provider = services.BuildServiceProvider();
        var http = session.CreateContext(provider);
        var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();

        await new ModuleAuthorizationResultHandler().HandleAsync(_ => Task.CompletedTask, http, policy,
            challenge ? PolicyAuthorizationResult.Challenge() : PolicyAuthorizationResult.Forbid());

        Assert.Equal(challenge, session.Challenged);
        Assert.Equal(!challenge, session.Forbidden);
    }

    [Theory]
    [InlineData("free", false)]
    [InlineData("growth", false)]
    [InlineData("pro", true)]
    public async Task ReportsModuleIsGrantedOnlyOnProAndOtherPlansGetTheUpgradeProblem(string plan, bool allowed)
    {
        var session = new EntitlementTestSession(accessToken: AccessToken);
        var services = new ServiceCollection();
        session.Register(services);
        using var provider = services.BuildServiceProvider();
        var http = session.CreateContext(provider);
        var modules = plan switch
        {
            "free" => new[] { "crm", "commerce" },
            "growth" => ["crm", "commerce", "inventory", "website"],
            _ => ["crm", "commerce", "inventory", "website", "integrations", "reports"],
        };
        var requirement = new ModuleEntitlementRequirement("reports");
        var context = new AuthorizationHandlerContext([requirement], http.User, http);
        var source = new FakeSource
        {
            PlanCode = plan,
            Modules = modules,
            Plans = [new("growth", 2, ["website"]), new("pro", 3, ["website", "reports"])],
        };

        await new ModuleEntitlementHandler(source).HandleAsync(context);

        Assert.Equal(allowed, context.HasSucceeded);
        if (allowed)
        {
            return;
        }

        await new ModuleAuthorizationResultHandler().HandleAsync(
            _ => throw new InvalidOperationException("Denied endpoint must not run."), http,
            new AuthorizationPolicyBuilder().AddRequirements(requirement).Build(),
            PolicyAuthorizationResult.Forbid(AuthorizationFailure.Failed(context.FailureReasons)));

        Assert.Equal(403, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(http.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        var problem = json.RootElement;
        Assert.Equal("https://onebiz.dev/problems/module-not-in-plan", problem.GetProperty("type").GetString());
        Assert.Equal("reports", problem.GetProperty("module").GetString());
        Assert.Equal(plan, problem.GetProperty("currentPlan").GetString());
        Assert.Equal("pro", problem.GetProperty("upgradeTo").GetString());
        Assert.Equal("/api/platform/subscription", problem.GetProperty("upgradeUrl").GetString());
    }

    private sealed class FakeSource : IEntitlementSource
    {
        public string PlanCode { get; init; } = "free";

        public string[] Modules { get; init; } = ["crm", "commerce"];

        public EntitlementPlan[] Plans { get; init; } = [new("growth", 2, ["website"])];

        public Exception? Error { get; init; }

        public Exception? CatalogError { get; init; }

        public string? Tenant { get; private set; }

        public string? Token { get; private set; }

        public int CatalogCalls { get; private set; }

        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken)
        {
            Tenant = tenant;
            Token = accessToken;
            return Error is null
                ? ValueTask.FromResult(new TenantEntitlements(tenant, PlanCode, new HashSet<string>(Modules)))
                : ValueTask.FromException<TenantEntitlements>(Error);
        }

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken)
        {
            CatalogCalls++;
            return CatalogError is null
                ? ValueTask.FromResult(Plans)
                : ValueTask.FromException<EntitlementPlan[]>(CatalogError);
        }
    }
}
