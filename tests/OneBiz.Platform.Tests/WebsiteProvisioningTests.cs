using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OneBiz.Contracts;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Provisioning;
using OneBiz.Platform.Websites;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace OneBiz.Platform.Tests;

public sealed class WebsiteProvisioningTests : IClassFixture<PlatformApiFactory>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PlatformApiFactory _factory;

    public WebsiteProvisioningTests(PlatformApiFactory factory)
    {
        _factory = factory;
        _factory.WebsiteSites.Reset();
        _factory.Organizations.Reset();
    }

    public void Dispose()
    {
        _factory.WebsiteSites.Reset();
        _factory.Organizations.Reset();
    }

    [Fact]
    public async Task SiteStateReaderComputesDesiredStateAcrossPlansAndEnforcesRls()
    {
        var reader = _factory.Services.GetRequiredService<SiteStateReader>();

        var freeTenant = await CreateTenantAsync(PlanCatalog.Free, withStore: false);
        var growthWithStore = await CreateTenantAsync(PlanCatalog.Growth, withStore: true);
        var growthNoStore = await CreateTenantAsync(PlanCatalog.Growth, withStore: false);
        var proTenant = await CreateTenantAsync(PlanCatalog.Pro, withStore: false);
        var noSubTenant = await CreateTenantAsync(planCode: null, withStore: false);

        var freeState = await reader.ReadAsync(freeTenant.Id, Ct);
        Assert.NotNull(freeState);
        Assert.Equal(freeTenant.Slug, freeState.Slug);
        Assert.Equal(freeTenant.Name, freeState.Name);
        Assert.False(freeState.Enabled);
        Assert.Null(freeState.Commerce);

        var growthStoreState = await reader.ReadAsync(growthWithStore.Id, Ct);
        Assert.NotNull(growthStoreState);
        Assert.True(growthStoreState.Enabled);
        Assert.Equal(new SiteCommerce($"http://medusa-{growthWithStore.Slug}", $"pk_{growthWithStore.Slug}"), growthStoreState.Commerce);

        // RLS: reading a tenant without a store never returns another tenant's store.
        var growthNoStoreState = await reader.ReadAsync(growthNoStore.Id, Ct);
        Assert.NotNull(growthNoStoreState);
        Assert.True(growthNoStoreState.Enabled);
        Assert.Null(growthNoStoreState.Commerce);

        var proState = await reader.ReadAsync(proTenant.Id, Ct);
        Assert.NotNull(proState);
        Assert.True(proState.Enabled);

        var noSubState = await reader.ReadAsync(noSubTenant.Id, Ct);
        Assert.NotNull(noSubState);
        Assert.False(noSubState.Enabled);

        Assert.Null(await reader.ReadAsync(Guid.CreateVersion7(), Ct));
    }

    [Fact]
    public async Task WebsiteSitesClientSendsSnakeCasePutWithTokenRefreshesOn401AndThrowsOn503()
    {
        var time = new AdjustableTimeProvider(PlatformApiFactory.Now);
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("tok-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        handler.Enqueue(() => TokenResponse("tok-2", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = new WebsiteSitesClient(
            http,
            cache,
            Options.Create(new WebsiteProvisionerOptions
            {
                BaseUrl = new Uri("https://website.test"),
                ClientId = "onebiz-site-provisioner",
                ClientSecret = "site-secret",
            }),
            Options.Create(new KeycloakProvisionerOptions
            {
                AdminUrl = new Uri("https://kc.test"),
                Realm = "onebiz",
                ClientId = "onebiz-provisioner",
                ClientSecret = "org-secret",
            }));

        var desired = new SiteDesiredState(
            "bakery-b",
            "Bakery B",
            Enabled: true,
            new SiteCommerce("http://medusa-bakery-b", "pk_bakery_b"));

        await client.PutAsync(desired, Ct);

        // Token request used onebiz-site-provisioner credentials.
        var tokenRequest = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, tokenRequest.Method);
        Assert.Equal("https://kc.test/realms/onebiz/protocol/openid-connect/token", tokenRequest.Uri?.AbsoluteUri);
        var form = ParseForm(tokenRequest.Body);
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal("onebiz-site-provisioner", form["client_id"]);
        Assert.Equal("site-secret", form["client_secret"]);

        // PUT request used /host/api/onebiz/sites/{slug}, Bearer token, and snake_case JSON body.
        var putRequest = handler.Requests[1];
        Assert.Equal(HttpMethod.Put, putRequest.Method);
        Assert.Equal("https://website.test/host/api/onebiz/sites/bakery-b", putRequest.Uri?.AbsoluteUri);
        Assert.Equal("Bearer tok-1", putRequest.Authorization);
        using var body = JsonDocument.Parse(putRequest.Body);
        Assert.Equal("Bakery B", body.RootElement.GetProperty("name").GetString());
        Assert.True(body.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal("http://medusa-bakery-b", body.RootElement.GetProperty("commerce").GetProperty("store_url").GetString());
        Assert.Equal("pk_bakery_b", body.RootElement.GetProperty("commerce").GetProperty("publishable_key").GetString());

        // 401 invalidates cached token, fetches tok-2, and retries once.
        await client.PutAsync(desired with { Commerce = null }, Ct);
        Assert.Equal("Bearer tok-1", handler.Requests[2].Authorization);
        Assert.Equal("https://kc.test/realms/onebiz/protocol/openid-connect/token", handler.Requests[3].Uri?.AbsoluteUri);
        Assert.Equal("Bearer tok-2", handler.Requests[4].Authorization);

        // 503 throws WebsiteProvisioningException with status code.
        var error = await Assert.ThrowsAsync<WebsiteProvisioningException>(() => client.PutAsync(desired, Ct));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
    }

    [Fact]
    public async Task EventHandlersReconcileFromDatabaseAndIgnoreUnknownTenants()
    {
        var tenant = await CreateTenantAsync(PlanCatalog.Growth, withStore: true);

        await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(
                new SubscriptionChanged(
                    Guid.CreateVersion7(),
                    tenant.Id,
                    PlatformApiFactory.Now,
                    new SubscriptionChangedPayload(tenant.Slug, PlanCatalog.Growth, PlanCatalog.Free, Guid.CreateVersion7())),
                Ct));

        var subPut = Assert.Single(_factory.WebsiteSites.Puts);
        Assert.Equal(tenant.Slug, subPut.Slug);
        Assert.True(subPut.Enabled);
        Assert.Equal($"http://medusa-{tenant.Slug}", subPut.Commerce?.StoreUrl);

        _factory.WebsiteSites.Reset();

        await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(
                new TenantCreated(
                    Guid.CreateVersion7(),
                    tenant.Id,
                    PlatformApiFactory.Now,
                    new TenantCreatedPayload(tenant.Slug, tenant.Name, PlanCatalog.Free, "user-1")),
                Ct));

        // Event payload said "free", but handler re-reads DB where the tenant is on Growth.
        var createdPut = Assert.Single(_factory.WebsiteSites.Puts);
        Assert.Equal(tenant.Slug, createdPut.Slug);
        Assert.True(createdPut.Enabled);

        _factory.WebsiteSites.Reset();

        await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(
                new SubscriptionChanged(
                    Guid.CreateVersion7(),
                    Guid.CreateVersion7(),
                    PlatformApiFactory.Now,
                    new SubscriptionChangedPayload("missing-tenant", PlanCatalog.Growth, PlanCatalog.Free, Guid.CreateVersion7())),
                Ct));

        Assert.Empty(_factory.WebsiteSites.Puts);
    }

    [Fact]
    public async Task PublishingSubscriptionChangedAndTenantCreatedRoutesOnlyToRabbitMqNotLocally()
    {
        // Force host startup so Wolverine routing tables are initialized.
        using var warmup = _factory.CreateClient();
        var runtime = _factory.Services.GetRequiredService<IWolverineRuntime>();

        // 1. Inspect compiled Wolverine routing: explicit RabbitMQ routing rules suppress local auto-routing.
        var subEnvelopes = runtime.RoutingFor(typeof(SubscriptionChanged)).RouteForPublish(
            new SubscriptionChanged(
                Guid.CreateVersion7(),
                Guid.CreateVersion7(),
                PlatformApiFactory.Now,
                new SubscriptionChangedPayload("bakery-a", PlanCatalog.Growth, PlanCatalog.Free, Guid.CreateVersion7())),
            null);
        var subEnvelope = Assert.Single(subEnvelopes);
        Assert.NotNull(subEnvelope.Destination);
        Assert.DoesNotContain("local://", subEnvelope.Destination.ToString(), StringComparison.OrdinalIgnoreCase);

        var tenantEnvelopes = runtime.RoutingFor(typeof(TenantCreated)).RouteForPublish(
            new TenantCreated(
                Guid.CreateVersion7(),
                Guid.CreateVersion7(),
                PlatformApiFactory.Now,
                new TenantCreatedPayload("bakery-a", "Bakery A", PlanCatalog.Free, "user-1")),
            null);
        var tenantEnvelope = Assert.Single(tenantEnvelopes);
        Assert.NotNull(tenantEnvelope.Destination);
        Assert.DoesNotContain("local://", tenantEnvelope.Destination.ToString(), StringComparison.OrdinalIgnoreCase);

        // 2. End-to-end proof via HTTP endpoints: publishing does not execute SiteProvisioningHandlers in-process.
        var tenant = await CreateTenantAsync(PlanCatalog.Free, withStore: false);
        using var adminClient = _factory.CreateClientFor([tenant.Slug], roles: ["tenant-admin"]);
        adminClient.DefaultRequestHeaders.Add("X-Tenant-Id", tenant.Slug);

        var subTracked = await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (_) =>
            {
                using var response = await adminClient.PostAsJsonAsync("/api/subscription", new { planCode = PlanCatalog.Growth }, Ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            });
        Assert.Single(subTracked.Sent.MessagesOf<SubscriptionChanged>());
        Assert.Empty(subTracked.Executed.MessagesOf<SubscriptionChanged>());
        Assert.Empty(_factory.WebsiteSites.Puts);

        var signupSlug = "route-" + Guid.NewGuid().ToString("N")[..8];
        using var signupClient = _factory.CreateClientFor(["bakery-a"]);
        var signupTracked = await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (_) =>
            {
                using var response = await signupClient.PostAsJsonAsync("/api/tenants", new { slug = signupSlug, name = "Route Proof" }, Ct);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            });
        Assert.Single(signupTracked.Sent.MessagesOf<TenantCreated>());
        Assert.Empty(signupTracked.Executed.MessagesOf<TenantCreated>());
        Assert.Empty(_factory.WebsiteSites.Puts);
    }

    [Fact]
    public async Task SiteResyncServiceReconcilesAllSeededTenantsAndContinuesAfterOneFailure()
    {
        var resync = _factory.Services.GetRequiredService<SiteResyncService>();

        // Inject a failure on bakery-a and verify bakery-b is still reconciled.
        _factory.WebsiteSites.FailureFor = state =>
            state.Slug == "bakery-a"
                ? new WebsiteProvisioningException(HttpStatusCode.ServiceUnavailable, "Simulated failure")
                : null;

        await resync.ResyncAllAsync(Ct);

        var bakeryA = Assert.Single(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-a");
        Assert.False(bakeryA.Enabled);

        var bakeryB = Assert.Single(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-b");
        Assert.True(bakeryB.Enabled);
    }

    private async Task<Tenant> CreateTenantAsync(string? planCode, bool withStore)
    {
        var slug = "site-" + Guid.NewGuid().ToString("N")[..8];
        var tenant = new Tenant
        {
            Slug = slug,
            Name = $"Tenant {slug}",
            CreatedAt = PlatformApiFactory.Now,
        };
        if (planCode is not null)
        {
            tenant.Subscriptions.Add(new Subscription
            {
                PlanCode = planCode,
                StartedAt = PlatformApiFactory.Now,
            });
        }

        if (withStore)
        {
            tenant.CommerceStore = new CommerceStore
            {
                Url = $"http://medusa-{slug}",
                PublishableKey = $"pk_{slug}",
                RegisteredAt = PlatformApiFactory.Now,
                UpdatedAt = PlatformApiFactory.Now,
            };
        }

        await using var owner = _factory.CreateOwnerContext();
        owner.Tenants.Add(tenant);
        await owner.SaveChangesAsync(Ct);
        return tenant;
    }

    private static HttpResponseMessage TokenResponse(string accessToken, int expiresIn) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { access_token = accessToken, expires_in = expiresIn }),
        };

    private static Dictionary<string, string> ParseForm(string body) =>
        body.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                parts => Uri.UnescapeDataString(parts[0]),
                parts => parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty,
                StringComparer.Ordinal);

    private sealed record RecordedRequest(HttpMethod Method, Uri? Uri, string? Authorization, string Body);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public List<RecordedRequest> Requests { get; } = [];

        public void Enqueue(Func<HttpResponseMessage> factory) => _responses.Enqueue(factory);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method, request.RequestUri, request.Headers.Authorization?.ToString(), body));
            return _responses.Dequeue()();
        }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }
}
