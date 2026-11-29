using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.ServiceDiscovery;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Bff;
using OneBiz.Gateway.Commerce;
using OneBiz.Gateway.Entitlements;
using Wolverine;

namespace OneBiz.Gateway.Tests;

public sealed class CommerceProxyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ForwardsPathQueryKeyAndPostBodyWhileStrippingBrowserHeadersAndStoreCookies()
    {
        await using var storeA = await StartFakeStoreAsync("bakery-a");
        using var invoker = new HttpMessageInvoker(storeA.GetTestServer().CreateHandler());
        var session = CreateSession("bakery-a", ["bakery-a", "bakery-b"]);
        var source = new StubEntitlementSource
        {
            Stores = { ["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a") },
        };
        var resolver = new StubDestinationResolver
        {
            Destinations = { ["http://medusa-bakery-a"] = new Uri("http://store-a.test") },
        };

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var getRequest = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/store/products?limit=5&q=loaf");
        getRequest.Headers.Add("X-CSRF", "1");
        getRequest.Headers.Add("Cookie", "__Host-onebiz=session-secret");
        getRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "browser-jwt");
        getRequest.Headers.Add("X-Tenant-Id", "bakery-b");
        getRequest.Headers.Add("x-publishable-api-key", "pk_forged");

        using var getResponse = await client.SendAsync(getRequest, Ct);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.False(getResponse.Headers.Contains("Set-Cookie"));

        using var getJson = await JsonDocument.ParseAsync(await getResponse.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal("bakery-a", getJson.RootElement.GetProperty("store").GetString());
        Assert.Equal("GET", getJson.RootElement.GetProperty("method").GetString());
        Assert.Equal("/store/products", getJson.RootElement.GetProperty("path").GetString());
        Assert.Equal("?limit=5&q=loaf", getJson.RootElement.GetProperty("query").GetString());
        Assert.Equal("pk_bakery_a", getJson.RootElement.GetProperty("publishableKey").GetString());
        Assert.False(getJson.RootElement.GetProperty("hasCookie").GetBoolean());
        Assert.False(getJson.RootElement.GetProperty("hasAuthorization").GetBoolean());
        Assert.False(getJson.RootElement.GetProperty("hasCsrf").GetBoolean());
        Assert.False(getJson.RootElement.GetProperty("hasTenantHeader").GetBoolean());

        // Root /apps/commerce/store and /apps/commerce/store/ rewrite to /store.
        foreach (var rootPath in new[] { "/apps/commerce/store", "/apps/commerce/store/" })
        {
            using var rootRequest = new HttpRequestMessage(HttpMethod.Get, rootPath);
            rootRequest.Headers.Add("X-CSRF", "1");
            using var rootResponse = await client.SendAsync(rootRequest, Ct);
            Assert.Equal(HttpStatusCode.OK, rootResponse.StatusCode);
            using var rootJson = await JsonDocument.ParseAsync(await rootResponse.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
            Assert.Equal("/store", rootJson.RootElement.GetProperty("path").GetString());
        }

        // POST body is forwarded intact.
        using var postRequest = new HttpRequestMessage(HttpMethod.Post, "/apps/commerce/store/carts")
        {
            Content = new StringContent("""{"region_id":"reg_eur"}""", Encoding.UTF8, "application/json"),
        };
        postRequest.Headers.Add("X-CSRF", "1");
        using var postResponse = await client.SendAsync(postRequest, Ct);
        Assert.Equal(HttpStatusCode.Created, postResponse.StatusCode);
        Assert.False(postResponse.Headers.Contains("Set-Cookie"));
        using var postJson = await JsonDocument.ParseAsync(await postResponse.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal("POST", postJson.RootElement.GetProperty("method").GetString());
        Assert.Equal("/store/carts", postJson.RootElement.GetProperty("path").GetString());
        Assert.Equal("""{"region_id":"reg_eur"}""", postJson.RootElement.GetProperty("body").GetString());
        Assert.Equal("pk_bakery_a", postJson.RootElement.GetProperty("publishableKey").GetString());

        // Placeholder /apps/commerce/ remains reachable without CSRF (used by e2e checks).
        using var placeholder = await client.GetAsync("/apps/commerce/", Ct);
        Assert.Equal(HttpStatusCode.OK, placeholder.StatusCode);
        using var placeholderJson = await JsonDocument.ParseAsync(await placeholder.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal("placeholder", placeholderJson.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task TheTenantPreconditionHeaderNeverReachesTheStoreOnANonApiRoute()
    {
        await using var storeA = await StartFakeStoreAsync("bakery-a");
        using var invoker = new HttpMessageInvoker(storeA.GetTestServer().CreateHandler());
        var session = CreateSession("bakery-a", ["bakery-a", "bakery-b"]);
        var source = new StubEntitlementSource
        {
            Stores = { ["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a") },
        };
        var resolver = new StubDestinationResolver
        {
            Destinations = { ["http://medusa-bakery-a"] = new Uri("http://store-a.test") },
        };

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // The header is only checked under /api/, but it must not travel on any other proxied route either.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/store/products");
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Add("X-OneBiz-Tenant", "bakery-b");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal("bakery-a", json.RootElement.GetProperty("store").GetString());
        Assert.False(json.RootElement.GetProperty("hasPreconditionHeader").GetBoolean());
    }

    [Fact]
    public async Task SwitchingTenantsRoutesToTheOtherTenantsStore()
    {
        await using var storeA = await StartFakeStoreAsync("bakery-a");
        await using var storeB = await StartFakeStoreAsync("bakery-b");
        using var router = new HostRoutingHandler(new Dictionary<string, HttpMessageHandler>(StringComparer.OrdinalIgnoreCase)
        {
            ["store-a.test"] = storeA.GetTestServer().CreateHandler(),
            ["store-b.test"] = storeB.GetTestServer().CreateHandler(),
        });
        using var invoker = new HttpMessageInvoker(router);

        var session = CreateSession("bakery-a", ["bakery-a", "bakery-b"]);
        var source = new StubEntitlementSource
        {
            Stores =
            {
                ["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a"),
                ["bakery-b"] = new CommerceStore(new Uri("http://medusa-bakery-b"), "pk_bakery_b"),
            },
        };
        var resolver = new StubDestinationResolver
        {
            Destinations =
            {
                ["http://medusa-bakery-a"] = new Uri("http://store-a.test"),
                ["http://medusa-bakery-b"] = new Uri("http://store-b.test"),
            },
        };

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);
        using var client = host.CreateClient();

        using var reqA = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/store/products");
        reqA.Headers.Add("X-CSRF", "1");
        using var resA = await client.SendAsync(reqA, Ct);
        using var jsonA = await JsonDocument.ParseAsync(await resA.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal("bakery-a", jsonA.RootElement.GetProperty("store").GetString());
        Assert.Equal("pk_bakery_a", jsonA.RootElement.GetProperty("publishableKey").GetString());

        // Switch the session's selected tenant to bakery-b.
        TenantSelection.Set(session.Properties, "bakery-b");

        using var reqB = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/store/products");
        reqB.Headers.Add("X-CSRF", "1");
        using var resB = await client.SendAsync(reqB, Ct);
        using var jsonB = await JsonDocument.ParseAsync(await resB.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal("bakery-b", jsonB.RootElement.GetProperty("store").GetString());
        Assert.Equal("pk_bakery_b", jsonB.RootElement.GetProperty("publishableKey").GetString());
    }

    [Fact]
    public async Task MissingStoreReturnsNotFoundProblemWithTenant()
    {
        var session = CreateSession("bakery-a", ["bakery-a"]);
        var source = new StubEntitlementSource();
        var resolver = new StubDestinationResolver();
        using var invoker = new HttpMessageInvoker(new FailingHandler());

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);
        using var client = host.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/store/products");
        request.Headers.Add("X-CSRF", "1");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        Assert.Equal("Commerce store is not provisioned", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal("bakery-a", problem.RootElement.GetProperty("tenant").GetString());
    }

    [Fact]
    public async Task UnresolvedDestinationReturnsServiceUnavailableProblem()
    {
        var session = CreateSession("bakery-a", ["bakery-a"]);
        var source = new StubEntitlementSource
        {
            Stores = { ["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a") },
        };
        var resolver = new StubDestinationResolver();
        using var invoker = new HttpMessageInvoker(new FailingHandler());

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);
        using var client = host.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/store/products");
        request.Headers.Add("X-CSRF", "1");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ForwarderErrorReturnsBadGatewayProblemWithoutUpstreamDetails()
    {
        var session = CreateSession("bakery-a", ["bakery-a"]);
        var source = new StubEntitlementSource
        {
            Stores = { ["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a") },
        };
        var resolver = new StubDestinationResolver
        {
            Destinations = { ["http://medusa-bakery-a"] = new Uri("http://store-a.test") },
        };
        using var invoker = new HttpMessageInvoker(new FailingHandler("internal-upstream-socket-detail"));

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);
        using var client = host.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/store/products");
        request.Headers.Add("X-CSRF", "1");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("internal-upstream-socket-detail", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingCsrfHeaderIsRejectedLikeOtherApiCalls()
    {
        var session = CreateSession("bakery-a", ["bakery-a"]);
        var source = new StubEntitlementSource
        {
            Stores = { ["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a") },
        };
        var resolver = new StubDestinationResolver
        {
            Destinations = { ["http://medusa-bakery-a"] = new Uri("http://store-a.test") },
        };
        using var invoker = new HttpMessageInvoker(new FailingHandler());

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);
        using var client = host.CreateClient();

        using var response = await client.GetAsync("/apps/commerce/store/products", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Missing X-CSRF header.", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(0, source.Calls);
    }

    [Theory]
    [InlineData("/apps/commerce/store/..%2Fadmin/users")]
    [InlineData("/apps/commerce/store/%2e%2e/admin")]
    [InlineData("/apps/commerce/store/%2e%2e%2fadmin/users")]
    [InlineData("/apps/commerce/store/%2e%2e")]
    [InlineData("/apps/commerce/store/products/%2e%2e/%2e%2e/admin")]
    [InlineData("/apps/commerce/store/..%5Cadmin")]
    [InlineData("/apps/commerce/store/%2e%2e%5cadmin")]
    [InlineData("/apps/commerce/store//admin")]
    [InlineData("/apps/commerce/store//%2e%2e/%2e%2e/admin")]
    [InlineData("/apps/commerce/store/%252e%252e/admin")]
    public async Task TrickyPathsNeverForwardOutsideStore(string requestPath)
    {
        await using var storeA = await StartFakeStoreAsync("bakery-a");
        using var recorder = new RecordingHandler(storeA.GetTestServer().CreateHandler());
        using var invoker = new HttpMessageInvoker(recorder);
        var session = CreateSession("bakery-a", ["bakery-a"]);
        var source = new StubEntitlementSource
        {
            Stores = { ["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a") },
        };
        var resolver = new StubDestinationResolver
        {
            Destinations = { ["http://medusa-bakery-a"] = new Uri("http://store-a.test") },
        };

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(requestPath, UriKind.Relative));
        request.Headers.Add("X-CSRF", "1");
        using var response = await client.SendAsync(request, Ct);

        if (recorder.ForwardedUris.Count == 0)
        {
            // Either CommerceProxy rejected the path (400) or client-side URI normalization resolved it outside
            // /apps/commerce/store (matching the gateway placeholder); in either case nothing reached the store.
            Assert.Empty(recorder.ForwardedUris);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var placeholderJson = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
                Assert.Equal("placeholder", placeholderJson.RootElement.GetProperty("status").GetString());
            }
            else
            {
                // 403: the normalized path is /apps/commerce/admin, which this non-admin session may not enter.
                Assert.True(
                    response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Forbidden,
                    $"Unexpected status {(int)response.StatusCode} for unforwarded request '{requestPath}'.");
            }

            return;
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        var receivedPath = json.RootElement.GetProperty("path").GetString();

        foreach (var forwarded in recorder.ForwardedUris)
        {
            AssertUnderStore(forwarded.AbsolutePath, requestPath);
            AssertUnderStore(Uri.UnescapeDataString(forwarded.AbsolutePath), requestPath);
        }

        Assert.NotNull(receivedPath);
        AssertUnderStore(receivedPath, requestPath);
    }

    [Theory]
    [InlineData("/apps/commerce/store/../admin")]
    [InlineData("/apps/commerce/store/..%2Fadmin/users")]
    [InlineData("/apps/commerce/store/%2e%2e/admin")]
    [InlineData("/apps/commerce/store/..")]
    [InlineData("/apps/commerce/store/products/../../admin")]
    [InlineData("/apps/commerce/store/..\\admin")]
    [InlineData("/apps/commerce/store/%2e%2e%5cadmin")]
    [InlineData("/apps/commerce/store/%252e%252e/admin")]
    public async Task RawTraversalPathsAreRejectedBeforeForwarding(string rawPath)
    {
        await using var storeA = await StartFakeStoreAsync("bakery-a");
        using var recorder = new RecordingHandler(storeA.GetTestServer().CreateHandler());
        using var invoker = new HttpMessageInvoker(recorder);
        var session = CreateSession("bakery-a", ["bakery-a"]);
        var source = new StubEntitlementSource
        {
            Stores = { ["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a") },
        };
        var resolver = new StubDestinationResolver
        {
            Destinations = { ["http://medusa-bakery-a"] = new Uri("http://store-a.test") },
        };

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);

        // Bypass HttpClient URI normalization to simulate raw HTTP requests (such as curl --path-as-is).
        var context = await host.Server.SendAsync(c =>
        {
            c.Request.Method = HttpMethods.Get;
            c.Request.Path = new PathString(rawPath);
            c.Request.Headers["X-CSRF"] = "1";
        }, Ct);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Empty(recorder.ForwardedUris);
    }

    [Fact]
    public async Task DoubleSlashPathStillForwardsUnderStore()
    {
        await using var storeA = await StartFakeStoreAsync("bakery-a");
        using var recorder = new RecordingHandler(storeA.GetTestServer().CreateHandler());
        using var invoker = new HttpMessageInvoker(recorder);
        var session = CreateSession("bakery-a", ["bakery-a"]);
        var source = new StubEntitlementSource
        {
            Stores = { ["bakery-a"] = new CommerceStore(new Uri("http://medusa-bakery-a"), "pk_bakery_a") },
        };
        var resolver = new StubDestinationResolver
        {
            Destinations = { ["http://medusa-bakery-a"] = new Uri("http://store-a.test") },
        };

        await using var host = await StartGatewayAsync(session, source, resolver, invoker);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/apps/commerce/store//admin");
        request.Headers.Add("X-CSRF", "1");
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(recorder.ForwardedUris);
        AssertUnderStore(forwarded.AbsolutePath, "/apps/commerce/store//admin");
        Assert.Equal("/store//admin", forwarded.AbsolutePath);
    }

    private static void AssertUnderStore(string path, string originalRequest)
    {
        var isUnderStore = path.Equals("/store", StringComparison.Ordinal)
            || path.StartsWith("/store/", StringComparison.Ordinal);
        Assert.True(isUnderStore, $"Upstream path '{path}' for '{originalRequest}' escaped /store.");
        Assert.DoesNotContain("/../", path, StringComparison.Ordinal);
        Assert.False(path.EndsWith("/..", StringComparison.Ordinal), $"Upstream path '{path}' for '{originalRequest}' contains trailing '..'.");
        Assert.DoesNotContain("\\", path, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/apps/commerce/store", true)]
    [InlineData("/apps/commerce/store/products", true)]
    [InlineData("/apps/commerce/", false)]
    [InlineData("/apps/commerce/storefront", false)]
    [InlineData("/apps/crm", false)]
    [InlineData("/api/platform/tenant", true)]
    [InlineData("/bff/user", true)]
    [InlineData("/bff/login", false)]
    [InlineData("/bff/logout", false)]
    [InlineData("/bff/backchannel-logout", false)]
    public void BffPathsTreatsCommerceStoreAsApiCallWithoutChangingOtherPaths(string path, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;

        Assert.Equal(expected, BffPaths.IsApiCall(context.Request));
    }

    [Fact]
    public async Task ServiceDiscoveryDestinationResolverResolvesConfiguredServiceAndReturnsNullWhenMissing()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Services:medusa-bakery-a:http:0"] = "http://127.0.0.1:9001",
        }).Build());
        services.AddServiceDiscoveryCore().AddConfigurationServiceEndpointProvider();
        await using var provider = services.BuildServiceProvider();
        var resolver = new ServiceDiscoveryCommerceDestinationResolver(
            provider.GetRequiredService<ServiceEndpointResolver>());

        var resolved = await resolver.ResolveAsync(new Uri("http://medusa-bakery-a"), Ct);
        var missing = await resolver.ResolveAsync(new Uri("http://medusa-bakery-z"), Ct);

        Assert.Equal(new Uri("http://127.0.0.1:9001"), resolved);
        Assert.Null(missing);
    }

    private static EntitlementTestSession CreateSession(string selectedTenant, string[] organizations) =>
        new(
            tenant: selectedTenant,
            withToken: true,
            accessToken: EntitlementTestSession.CreateAccessToken(
                JsonSerializer.Serialize(new { organization = organizations })));

    private static async Task<WebApplication> StartFakeStoreAsync(string storeName)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.Map("{**path}", async (HttpContext http) =>
        {
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(http.RequestAborted);
            http.Response.Headers.Append("Set-Cookie", "connect.sid=medusa-cookie; Path=/; HttpOnly");
            http.Response.StatusCode = HttpMethods.IsPost(http.Request.Method)
                ? StatusCodes.Status201Created
                : StatusCodes.Status200OK;
            await http.Response.WriteAsJsonAsync(new
            {
                store = storeName,
                method = http.Request.Method,
                path = http.Request.Path.Value,
                query = http.Request.QueryString.Value,
                publishableKey = http.Request.Headers["x-publishable-api-key"].ToString(),
                hasCookie = http.Request.Headers.ContainsKey("Cookie"),
                hasAuthorization = http.Request.Headers.ContainsKey("Authorization"),
                hasCsrf = http.Request.Headers.ContainsKey("X-CSRF"),
                hasTenantHeader = http.Request.Headers.ContainsKey("X-Tenant-Id"),
                hasPreconditionHeader = http.Request.Headers.ContainsKey("X-OneBiz-Tenant"),
                body,
            }, http.RequestAborted);
        });
        await app.StartAsync(Ct);
        return app;
    }

    private static Task<WebApplicationFactory<Program>> StartGatewayAsync(
        EntitlementTestSession session,
        IEntitlementSource source,
        ICommerceDestinationResolver resolver,
        HttpMessageInvoker invoker)
    {
        var root = new WebApplicationFactory<Program>();
        var gateway = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
            builder.UseSetting("Oidc:Authority", "https://identity.test");
            builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
            builder.ConfigureTestServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.RemoveAll<IDistributedCache>();
                services.AddDistributedMemoryCache();
                session.Register(services);
                services.AddSingleton(source);
                services.AddSingleton(resolver);
                services.AddSingleton<ICommerceForwarderClient>(new StubForwarderClient(invoker));
            });
        });
        return Task.FromResult(gateway);
    }

    private sealed class StubEntitlementSource : IEntitlementSource
    {
        public int Calls { get; private set; }

        public Dictionary<string, CommerceStore> Stores { get; } = new(StringComparer.Ordinal);

        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult(new TenantEntitlements(
                tenant,
                "free",
                new HashSet<string>(StringComparer.Ordinal) { "crm", "commerce" },
                Stores.GetValueOrDefault(tenant)));
        }

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<EntitlementPlan[]>([]);
    }

    private sealed class StubDestinationResolver : ICommerceDestinationResolver
    {
        public Dictionary<string, Uri> Destinations { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ValueTask<Uri?> ResolveAsync(Uri storeUrl, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Destinations.GetValueOrDefault(storeUrl.AbsoluteUri.TrimEnd('/')));
    }

    private sealed class StubForwarderClient(HttpMessageInvoker invoker) : ICommerceForwarderClient
    {
        public HttpMessageInvoker Invoker { get; } = invoker;
    }

    private sealed class FailingHandler(string message = "Upstream refused connection") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException(message);
    }

    private sealed class RecordingHandler(HttpMessageHandler inner) : HttpMessageHandler
    {
        public List<Uri> ForwardedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not null)
            {
                ForwardedUris.Add(request.RequestUri);
            }

            using var invoker = new HttpMessageInvoker(inner, disposeHandler: false);
            return invoker.SendAsync(request, cancellationToken);
        }
    }

    private sealed class HostRoutingHandler(IReadOnlyDictionary<string, HttpMessageHandler> routes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri?.Host ?? string.Empty;
            var target = routes[host];
            using var invoker = new HttpMessageInvoker(target, disposeHandler: false);
            return invoker.SendAsync(request, cancellationToken);
        }
    }
}
