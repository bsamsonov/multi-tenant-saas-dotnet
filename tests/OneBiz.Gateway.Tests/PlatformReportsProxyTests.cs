using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OneBiz.Gateway.Entitlements;
using Wolverine;
using Yarp.ReverseProxy.Forwarder;

namespace OneBiz.Gateway.Tests;

public sealed class PlatformReportsProxyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("free")]
    [InlineData("growth")]
    public async Task ReportsRouteDeniesPlansWithoutReportsBeforeForwarding(string plan)
    {
        await using var gateway = GatewayHarness.Create(plan);
        using var client = gateway.CreateClient();
        using var request = CreateRequest("/api/platform/reports/summary?period=2026-11");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        var problem = json.RootElement;
        Assert.Equal("https://onebiz.dev/problems/module-not-in-plan", problem.GetProperty("type").GetString());
        Assert.Equal("Module not in plan", problem.GetProperty("title").GetString());
        Assert.Equal("reports", problem.GetProperty("module").GetString());
        Assert.Equal(plan, problem.GetProperty("currentPlan").GetString());
        Assert.Equal("pro", problem.GetProperty("upgradeTo").GetString());
        Assert.Equal("/api/platform/subscription", problem.GetProperty("upgradeUrl").GetString());
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task ReportsRouteForwardsToPlatformReportsOnProPlan()
    {
        await using var gateway = GatewayHarness.Create("pro");
        using var client = gateway.CreateClient();
        using var request = CreateRequest("/api/platform/reports/summary?period=2026-11");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/api/reports/summary?period=2026-11", forwarded.PathAndQuery);
        Assert.False(forwarded.HasCookie);
        Assert.Equal("bakery-a", forwarded.TenantId);
        Assert.Equal($"Bearer {gateway.AccessToken}", forwarded.Authorization);
    }

    [Fact]
    public async Task NonReportPlatformRouteStillReachesUpstreamOnFreePlan()
    {
        await using var gateway = GatewayHarness.Create("free");
        using var client = gateway.CreateClient();
        using var request = CreateRequest("/api/platform/tenant");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("/api/tenant", forwarded.PathAndQuery);
        Assert.Equal("bakery-a", forwarded.TenantId);
    }

    private static HttpRequestMessage CreateRequest(string pathAndQuery)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Add("Cookie", "__Host-onebiz=session-secret");
        request.Headers.Add("X-Tenant-Id", "forged-tenant");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "browser-token");
        return request;
    }

    private sealed class GatewayHarness : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _root;
        private readonly WebApplicationFactory<Program> _factory;
        private readonly HttpMessageInvoker _invoker;

        private GatewayHarness(
            WebApplicationFactory<Program> root,
            WebApplicationFactory<Program> factory,
            HttpMessageInvoker invoker,
            RecordingPlatformHandler upstream,
            string accessToken)
        {
            _root = root;
            _factory = factory;
            _invoker = invoker;
            Upstream = upstream;
            AccessToken = accessToken;
        }

        public RecordingPlatformHandler Upstream { get; }

        public string AccessToken { get; }

        public static GatewayHarness Create(string plan)
        {
            var token = EntitlementTestSession.CreateAccessToken("""{"organization":["bakery-a"]}""");
            var session = new EntitlementTestSession(accessToken: token);
            var source = new StubEntitlementSource(plan);
            var upstream = new RecordingPlatformHandler();
            var invoker = new HttpMessageInvoker(upstream);
            var root = new WebApplicationFactory<Program>();
            var factory = root.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
                builder.UseSetting("Oidc:Authority", "https://identity.test");
                builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
                builder.UseSetting("Services:platform:http:0", "http://platform.test");
                builder.ConfigureTestServices(services =>
                {
                    services.DisableAllExternalWolverineTransports();
                    services.RemoveAll<IDistributedCache>();
                    services.AddDistributedMemoryCache();
                    session.Register(services);
                    services.AddSingleton<IEntitlementSource>(source);
                    services.RemoveAll<IForwarderHttpClientFactory>();
                    services.AddSingleton<IForwarderHttpClientFactory>(new StubForwarderClientFactory(invoker));
                });
            });
            return new GatewayHarness(root, factory, invoker, upstream, token);
        }

        public HttpClient CreateClient() =>
            _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            await _root.DisposeAsync();
            _invoker.Dispose();
        }
    }

    private sealed class StubEntitlementSource(string plan) : IEntitlementSource
    {
        private static readonly EntitlementPlan[] Catalog =
        [
            new("free", 1, ["crm", "commerce"]),
            new("growth", 2, ["crm", "commerce", "inventory", "website"]),
            new("pro", 3, ["crm", "commerce", "inventory", "website", "integrations", "reports"]),
        ];

        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken)
        {
            string[] modules = plan switch
            {
                "free" => ["crm", "commerce"],
                "growth" => ["crm", "commerce", "inventory", "website"],
                _ => ["crm", "commerce", "inventory", "website", "integrations", "reports"],
            };
            return ValueTask.FromResult(new TenantEntitlements(tenant, plan, new HashSet<string>(modules, StringComparer.Ordinal)));
        }

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Catalog);
    }

    private sealed class StubForwarderClientFactory(HttpMessageInvoker invoker) : IForwarderHttpClientFactory
    {
        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) => invoker;
    }

    private sealed record ForwardedRequest(string? PathAndQuery, bool HasCookie, string? TenantId, string? Authorization);

    private sealed class RecordingPlatformHandler : HttpMessageHandler
    {
        public ConcurrentQueue<ForwardedRequest> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(new ForwardedRequest(
                request.RequestUri?.PathAndQuery,
                request.Headers.Contains("Cookie"),
                request.Headers.TryGetValues("X-Tenant-Id", out var tenants) ? string.Join(",", tenants) : null,
                request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }
    }
}
