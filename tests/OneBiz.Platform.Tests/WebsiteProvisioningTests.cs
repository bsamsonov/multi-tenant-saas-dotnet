using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using OneBiz.Contracts;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Provisioning;
using OneBiz.Platform.Websites;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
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
        _factory.Keycloak.Reset();
        _factory.Organizations.Reset();
        _factory.OnSiteStateReadStarting = null;
    }

    public void Dispose()
    {
        _factory.WebsiteSites.Reset();
        _factory.Keycloak.Reset();
        _factory.Organizations.Reset();
        _factory.OnSiteStateReadStarting = null;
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

        // A 503 is transient: the tenant is retried (4 attempts by default) before the resync gives up on it and moves on.
        var bakeryA = _factory.WebsiteSites.Puts.Where(p => p.Slug == "bakery-a").ToList();
        Assert.Equal(4, bakeryA.Count);
        Assert.All(bakeryA, p => Assert.False(p.Enabled));

        var bakeryB = Assert.Single(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-b");
        Assert.True(bakeryB.Enabled);
    }

    [Fact]
    public async Task SiteResyncServiceDoesNotRetryATenantThatFailsWithA4xxRejection()
    {
        var resync = _factory.Services.GetRequiredService<SiteResyncService>();
        _factory.WebsiteSites.FailureFor = state =>
            state.Slug == "bakery-a"
                ? new WebsiteProvisioningException(HttpStatusCode.BadRequest, "Simulated rejection")
                : null;

        await resync.ResyncAllAsync(Ct);

        Assert.Single(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-a");
        Assert.Single(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-b");
    }

    [Fact]
    public async Task ConcurrentReconciliationsForSameTenantSerializeAndApplyLatestStateLast()
    {
        var tenant = await CreateTenantAsync(PlanCatalog.Free, withStore: false);

        var firstPutEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<string>();
        var inFlight = 0;
        var maxInFlight = 0;
        var putCount = 0;
        var readsStarted = 0;
        var firstPutFinished = 0;
        var secondReadSawFirstPutFinished = false;

        _factory.OnSiteStateReadStarting = tenantId =>
        {
            if (tenantId != tenant.Id)
            {
                return;
            }

            var readNumber = Interlocked.Increment(ref readsStarted);
            events.Enqueue($"read-{readNumber}-started");
            if (readNumber == 2)
            {
                secondReadSawFirstPutFinished = Volatile.Read(ref firstPutFinished) == 1;
            }
        };

        _factory.WebsiteSites.OnPutAsync = async (state, ct) =>
        {
            if (state.Slug != tenant.Slug)
            {
                return;
            }

            var current = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxInFlight, current);
            try
            {
                if (Interlocked.Increment(ref putCount) == 1)
                {
                    firstPutEntered.TrySetResult();
                    await releaseFirstPut.Task.WaitAsync(ct);
                    events.Enqueue("first-put-finished");
                    Volatile.Write(ref firstPutFinished, 1);
                }
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        };

        try
        {
            var reconcileFirst = ReconcileInScopeAsync(tenant.Id, Ct);
            await firstPutEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(1, Volatile.Read(ref readsStarted));

            // Start the second reconciliation BEFORE the upgrade commits; it must block on the advisory lock
            // before calling ReadAsync so it cannot snapshot stale Free state.
            var reconcileSecond = ReconcileInScopeAsync(tenant.Id, Ct);
            await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
            Assert.False(reconcileSecond.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref inFlight));
            Assert.Equal(1, Volatile.Read(ref readsStarted));

            // Commit the upgrade to Growth while the first reconciliation still holds the lock during its PUT.
            await using (var owner = _factory.CreateOwnerContext())
            {
                var activeSub = await owner.Subscriptions.IgnoreQueryFilters()
                    .SingleAsync(s => s.TenantId == tenant.Id && s.Status == SubscriptionStatus.Active, Ct);
                activeSub.Status = SubscriptionStatus.Ended;
                activeSub.EndedAt = PlatformApiFactory.Now.AddMinutes(1);
                owner.Subscriptions.Add(new Subscription
                {
                    TenantId = tenant.Id,
                    PlanCode = PlanCatalog.Growth,
                    Status = SubscriptionStatus.Active,
                    StartedAt = PlatformApiFactory.Now.AddMinutes(1),
                });
                await owner.SaveChangesAsync(Ct);
            }

            Assert.Equal(1, Volatile.Read(ref readsStarted));

            releaseFirstPut.SetResult();
            await Task.WhenAll(reconcileFirst, reconcileSecond);

            Assert.Equal(1, maxInFlight);
            Assert.Equal(2, Volatile.Read(ref readsStarted));
            Assert.True(
                secondReadSawFirstPutFinished,
                $"Expected second ReadAsync to start after the first PUT finished. Events: [{string.Join(", ", events)}]");
            var orderedEvents = events.ToList();
            Assert.True(
                orderedEvents.IndexOf("first-put-finished") < orderedEvents.IndexOf("read-2-started"),
                $"Expected 'first-put-finished' before 'read-2-started'. Events: [{string.Join(", ", orderedEvents)}]");

            var puts = _factory.WebsiteSites.Puts.Where(p => p.Slug == tenant.Slug).ToList();
            Assert.Equal(2, puts.Count);
            Assert.False(puts[0].Enabled);
            Assert.True(puts[1].Enabled);

            // Verify the lock is released on failure so a subsequent reconciliation succeeds without blocking.
            _factory.WebsiteSites.Reset();
            _factory.WebsiteSites.FailureFor = _ => new WebsiteProvisioningException(HttpStatusCode.ServiceUnavailable, "Transient");
            await Assert.ThrowsAsync<WebsiteProvisioningException>(() => ReconcileInScopeAsync(tenant.Id, Ct));

            _factory.WebsiteSites.Reset();
            await ReconcileInScopeAsync(tenant.Id, Ct);
            var recovered = Assert.Single(_factory.WebsiteSites.Puts, p => p.Slug == tenant.Slug);
            Assert.True(recovered.Enabled);
        }
        finally
        {
            _factory.OnSiteStateReadStarting = null;
        }
    }

    [Fact]
    public async Task ReconciliationCompletesWhenMainConnectionPoolIsLimitedToOne()
    {
        var tenant = await CreateTenantAsync(PlanCatalog.Growth, withStore: true);
        var singleConnectionString = new NpgsqlConnectionStringBuilder(_factory.AppConnectionString)
        {
            MaxPoolSize = 1,
            Timeout = 5,
        }.ConnectionString;

        await using var constrainedFactory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:platformdb", singleConnectionString));

        var lockDataSource = constrainedFactory.Services.GetRequiredKeyedService<NpgsqlDataSource>(
            WebsiteProvisioningServices.LockDataSourceKey);
        var lockCsb = new NpgsqlConnectionStringBuilder(lockDataSource.ConnectionString);
        Assert.Equal(SiteReconciliationLock.ApplicationName, lockCsb.ApplicationName);
        Assert.Equal(SiteReconciliationLock.MaxPoolSize, lockCsb.MaxPoolSize);
        Assert.False(lockCsb.Multiplexing);

        await using var scope = constrainedFactory.Services.CreateAsyncScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<ISiteReconciler>();
        await reconciler.ReconcileAsync(tenant.Id, Ct);

        var put = Assert.Single(_factory.WebsiteSites.Puts, p => p.Slug == tenant.Slug);
        Assert.True(put.Enabled);
        Assert.Equal($"http://medusa-{tenant.Slug}", put.Commerce?.StoreUrl);
    }

    [Fact]
    public async Task FailedSitesClientLockAcquireReleasesTheLockTheServerGrantedAndKeepsTheTenantLease()
    {
        var dataSource = _factory.Services.GetRequiredKeyedService<NpgsqlDataSource>(WebsiteProvisioningServices.LockDataSourceKey);
        var reconciliationLock = new SiteReconciliationLock(dataSource)
        {
            // The server has granted the lock when the call fails (here: right after the grant).
            AfterSitesClientLockGranted = _ => throw new IOException("Simulated failure after the grant."),
        };

        await using var lease = await reconciliationLock.AcquireAsync(Guid.NewGuid(), Ct);
        await Assert.ThrowsAsync<IOException>(() => lease.AcquireSitesClientAsync(Ct));

        // Another session can take the sites-client lock although the failed lease still holds its connection.
        Assert.True(await TryLockSitesClientFromAnotherSessionAsync(dataSource));
    }

    [Fact]
    public async Task CancelledSitesClientLockAcquireLeavesTheLockFree()
    {
        var dataSource = _factory.Services.GetRequiredKeyedService<NpgsqlDataSource>(WebsiteProvisioningServices.LockDataSourceKey);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reconciliationLock = new SiteReconciliationLock(dataSource)
        {
            // The server has granted the lock when the token is cancelled right after the grant.
            AfterSitesClientLockGranted = async token =>
            {
                await cancel.CancelAsync();
                token.ThrowIfCancellationRequested();
            },
        };

        await using var lease = await reconciliationLock.AcquireAsync(Guid.NewGuid(), Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lease.AcquireSitesClientAsync(cancel.Token));

        // Another session can take the sites-client lock although the cancelled lease still holds its tenant connection.
        Assert.True(await TryLockSitesClientFromAnotherSessionAsync(dataSource));
    }

    [Fact]
    public async Task CancelledWaitForTheSitesClientLockHeldByAnotherSessionReturnsPromptlyAndLeavesTheLockFree()
    {
        var dataSource = _factory.Services.GetRequiredKeyedService<NpgsqlDataSource>(WebsiteProvisioningServices.LockDataSourceKey);
        var reconciliationLock = new SiteReconciliationLock(dataSource);

        await using var holder = await reconciliationLock.AcquireAsync(Guid.NewGuid(), Ct);
        var holderClient = await holder.AcquireSitesClientAsync(Ct);
        await using var waiter = await reconciliationLock.AcquireAsync(Guid.NewGuid(), Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // The waiter blocks behind the holder's session; cancelling must end the wait, not hang until the holder lets go.
        var wait = waiter.AcquireSitesClientAsync(cancel.Token);
        await WaitUntilAdvisoryLockRequestIsBlockedAsync(dataSource);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(15), Ct));

        // The holder still owns the lock; the cancelled waiter must not have released or taken it.
        Assert.False(await TryLockSitesClientFromAnotherSessionAsync(dataSource));

        await holderClient.DisposeAsync();
        Assert.True(await TryLockSitesClientFromAnotherSessionAsync(dataSource));

        // The waiter's tenant lease stayed open and usable: it takes the sites-client lock now that the holder is gone.
        await using var waiterClient = await waiter.AcquireSitesClientAsync(Ct);
    }

    [Fact]
    public async Task StartupResyncRetriesATenantAfterATransientDatabaseFailureWhileItsLockIsTaken()
    {
        var resync = _factory.Services.GetRequiredService<SiteResyncService>();
        var reconciliationLock = _factory.Services.GetRequiredService<SiteReconciliationLock>();
        var failedTenants = new HashSet<Guid>();
        // Every tenant loses its first lock attempt, whatever the scan order is.
        reconciliationLock.BeforeTenantLockAcquire = (tenantId, _) =>
        {
            if (!failedTenants.Add(tenantId))
            {
                return Task.CompletedTask;
            }

            throw new NpgsqlException("simulated dropped connection", new IOException("connection reset"));
        };

        try
        {
            await resync.ResyncAllAsync(Ct);
        }
        finally
        {
            reconciliationLock.BeforeTenantLockAcquire = null;
        }

        var tenants = await CountTenantsAsync();
        Assert.Equal(tenants, failedTenants.Count);
        Assert.Equal(tenants, _factory.WebsiteSites.Puts.Select(p => p.Slug).Distinct().Count());
        Assert.Contains(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-b" && p.Enabled);
    }

    [Fact]
    public async Task StartupResyncDoesNotRetryANonTransientDatabaseFailure()
    {
        var resync = _factory.Services.GetRequiredService<SiteResyncService>();
        var reconciliationLock = _factory.Services.GetRequiredService<SiteReconciliationLock>();
        var calls = 0;
        reconciliationLock.BeforeTenantLockAcquire = (_, _) =>
        {
            calls++;
            throw new NpgsqlException("simulated permanent failure");
        };

        try
        {
            await resync.ResyncAllAsync(Ct);
        }
        finally
        {
            reconciliationLock.BeforeTenantLockAcquire = null;
        }

        // One attempt per tenant, no retries.
        Assert.Equal(await CountTenantsAsync(), calls);
    }

    [Fact]
    public async Task StartupResyncCapsTheDoubledRetryDelay()
    {
        var reconciliationLock = _factory.Services.GetRequiredService<SiteReconciliationLock>();
        reconciliationLock.BeforeTenantLockAcquire = (_, _) =>
            throw new NpgsqlException("simulated dropped connection", new IOException("connection reset"));
        var timeProvider = new RecordingTimeProvider();
        using var resync = new SiteResyncService(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WebsiteProvisionerOptions
            {
                ClientSecret = "site-provisioner-test-secret",
                ResyncTenantAttempts = 6,
                ResyncTenantRetryDelay = TimeSpan.FromSeconds(40),
            }),
            _factory.Services.GetRequiredService<IHostApplicationLifetime>(),
            timeProvider,
            NullLogger<SiteResyncService>.Instance);

        try
        {
            await resync.ResyncAllAsync(Ct);
        }
        finally
        {
            reconciliationLock.BeforeTenantLockAcquire = null;
        }

        // Per tenant: 40 s, then 80 s capped to one minute and every further retry at the cap (5 retries, 4 of them capped).
        var tenants = await CountTenantsAsync();
        Assert.Equal(5 * tenants, timeProvider.Delays.Count);
        Assert.All(timeProvider.Delays, d => Assert.True(d <= WebsiteProvisionerOptions.MaxResyncTenantRetryDelay));
        Assert.Equal(4 * tenants, timeProvider.Delays.Count(d => d == WebsiteProvisionerOptions.MaxResyncTenantRetryDelay));
    }

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(4, 5, true)]
    [InlineData(WebsiteProvisionerOptions.MaxResyncTenantAttempts, 60, true)]
    [InlineData(0, 5, false)]
    [InlineData(-1, 5, false)]
    [InlineData(WebsiteProvisionerOptions.MaxResyncTenantAttempts + 1, 5, false)]
    [InlineData(4, -1, false)]
    [InlineData(4, 61, false)]
    public void ProvisionerOptionsValidateTheResyncRetrySettings(int attempts, int delaySeconds, bool valid)
    {
        var options = new WebsiteProvisionerOptions
        {
            ClientSecret = "secret",
            ResyncTenantAttempts = attempts,
            ResyncTenantRetryDelay = TimeSpan.FromSeconds(delaySeconds),
        };

        Assert.Equal(valid, options.IsValid);
    }

    [Theory]
    [InlineData(4, 61)]
    [InlineData(4, -1)]
    [InlineData(0, 5)]
    [InlineData(WebsiteProvisionerOptions.MaxResyncTenantAttempts + 1, 5)]
    public void InvalidResyncRetrySettingsFailValidationWithAMessageNamingTheSettingsAndRanges(int attempts, int delaySeconds)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{WebsiteProvisionerOptions.Section}:BaseUrl"] = "https://website.example",
                [$"{WebsiteProvisionerOptions.Section}:ClientSecret"] = "secret",
                [$"{WebsiteProvisionerOptions.Section}:ResyncTenantAttempts"] = attempts.ToString(CultureInfo.InvariantCulture),
                [$"{WebsiteProvisionerOptions.Section}:ResyncTenantRetryDelay"] = TimeSpan.FromSeconds(delaySeconds).ToString("c", CultureInfo.InvariantCulture),
            })
            .Build();
        var services = new ServiceCollection();
        services.AddWebsiteProvisioning(configuration);
        using var provider = services.BuildServiceProvider();

        var failure = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<WebsiteProvisionerOptions>>().Value);

        var message = Assert.Single(failure.Failures);
        Assert.Contains("ResyncTenantAttempts", message);
        Assert.Contains("ResyncTenantRetryDelay", message);
        Assert.Contains($"between 1 and {WebsiteProvisionerOptions.MaxResyncTenantAttempts}", message);
        Assert.Contains(WebsiteProvisionerOptions.MaxResyncTenantRetryDelay.ToString(), message);
        Assert.DoesNotContain("ClientSecret", message);
    }

    [Fact]
    public void ValidResyncRetrySettingsPassValidation()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{WebsiteProvisionerOptions.Section}:BaseUrl"] = "https://website.example",
                [$"{WebsiteProvisionerOptions.Section}:ClientSecret"] = "secret",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddWebsiteProvisioning(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(4, provider.GetRequiredService<IOptions<WebsiteProvisionerOptions>>().Value.ResyncTenantAttempts);
    }

    [Fact]
    public void TheRetryDelayIsClampedSoDoublingCannotOverflow()
    {
        Assert.Equal(TimeSpan.Zero, SiteResyncService.ClampDelay(TimeSpan.FromSeconds(-5)));
        Assert.Equal(TimeSpan.FromSeconds(5), SiteResyncService.ClampDelay(TimeSpan.FromSeconds(5)));
        Assert.Equal(WebsiteProvisionerOptions.MaxResyncTenantRetryDelay, SiteResyncService.ClampDelay(TimeSpan.MaxValue));
    }

    [Fact]
    public void ResyncRetryClassifiesTransientNpgsqlFailuresAsTransient()
    {
        Assert.True(SiteProvisioningHandlers.IsTransient(new NpgsqlException("lost", new IOException())));
        Assert.True(SiteProvisioningHandlers.IsTransient(new NpgsqlException("pool exhausted", new TimeoutException())));
        Assert.False(SiteProvisioningHandlers.IsTransient(new NpgsqlException("bad")));
    }

    [Fact]
    public void IsTransientWalksTheInnerExceptionChain()
    {
        var transient = new NpgsqlException("lost", new IOException());

        // The Aspire-enriched EF context wraps the Npgsql failure once its own retries are exhausted.
        Assert.True(SiteProvisioningHandlers.IsTransient(new RetryLimitExceededException("retries exhausted", transient)));
        Assert.True(SiteProvisioningHandlers.IsTransient(new DbUpdateException("save failed", transient)));
        Assert.True(SiteProvisioningHandlers.IsTransient(new InvalidOperationException("EF wrapper", transient)));
        Assert.True(SiteProvisioningHandlers.IsTransient(
            new InvalidOperationException("outer", new RetryLimitExceededException("retries exhausted", transient))));
        Assert.True(SiteProvisioningHandlers.IsTransient(
            new AggregateException(new InvalidOperationException("bad"), new InvalidOperationException("wrapped", transient))));

        Assert.False(SiteProvisioningHandlers.IsTransient(
            new RetryLimitExceededException("retries exhausted", new NpgsqlException("bad"))));
        Assert.False(SiteProvisioningHandlers.IsTransient(new InvalidOperationException("outer", new InvalidOperationException("inner"))));
        Assert.False(SiteProvisioningHandlers.IsTransient(new AggregateException(new InvalidOperationException("bad"))));
    }

    [Fact]
    public void IsTransientInspectsTheInnerChainOnlyToABoundedDepth()
    {
        Exception chain = new NpgsqlException("lost", new IOException());
        for (var i = 0; i < 4; i++)
        {
            chain = new InvalidOperationException("wrapper", chain);
        }

        Assert.True(SiteProvisioningHandlers.IsTransient(chain));

        for (var i = 0; i < 100; i++)
        {
            chain = new InvalidOperationException("wrapper", chain);
        }

        Assert.False(SiteProvisioningHandlers.IsTransient(chain));
    }

    [Fact]
    public async Task StartupResyncRetriesATenantWhoseStateQueryFailsWithExhaustedDatabaseRetries()
    {
        using var resync = new SiteResyncService(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WebsiteProvisionerOptions { ClientSecret = "site-provisioner-test-secret" }),
            _factory.Services.GetRequiredService<IHostApplicationLifetime>(),
            new RecordingTimeProvider(),
            NullLogger<SiteResyncService>.Instance);
        var failedTenants = new HashSet<Guid>();
        // Every tenant loses its first state read the way the Aspire-enriched EF context reports an outage.
        _factory.OnSiteStateReadStarting = tenantId =>
        {
            if (failedTenants.Add(tenantId))
            {
                throw new RetryLimitExceededException(
                    "The maximum number of retries was exceeded.",
                    new NpgsqlException("simulated dropped connection", new IOException("connection reset")));
            }
        };

        await resync.ResyncAllAsync(Ct);

        var tenants = await CountTenantsAsync();
        Assert.Equal(tenants, failedTenants.Count);
        Assert.Equal(tenants, _factory.WebsiteSites.Puts.Select(p => p.Slug).Distinct().Count());
        Assert.Contains(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-b" && p.Enabled);
    }

    private async Task<int> CountTenantsAsync()
    {
        await using var owner = _factory.CreateOwnerContext();
        return await owner.Tenants.CountAsync(Ct);
    }

    private sealed class RecordingTimeProvider : TimeProvider
    {
        public ConcurrentQueue<TimeSpan> Delays { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Enqueue(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), period);
        }
    }

    // Cancelling earlier could race the lock request to PostgreSQL and pass without exercising a blocked wait.
    private static async Task WaitUntilAdvisoryLockRequestIsBlockedAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted", connection);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((long)(await command.ExecuteScalarAsync(Ct))! == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The waiter never blocked on the advisory lock.");
            await Task.Delay(25, Ct);
        }
    }

    private static async Task<bool> TryLockSitesClientFromAnotherSessionAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_lock(hashtextextended(@key, 1))", connection);
        command.Parameters.AddWithValue("key", SiteReconciliationLock.SitesClientKey);
        var acquired = (bool)(await command.ExecuteScalarAsync(Ct))!;
        if (acquired)
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@key, 1))", connection);
            unlock.Parameters.AddWithValue("key", SiteReconciliationLock.SitesClientKey);
            await unlock.ExecuteNonQueryAsync(Ct);
        }

        return acquired;
    }

    [Fact]
    public async Task SiteResyncServiceRetriesAfterDatabaseFailureAndKeepsHostRunning()
    {
        // Ensure the test host is started so IHostApplicationLifetime.ApplicationStarted is signaled.
        using var client = _factory.CreateClient();
        var interceptor = new FailFirstTenantListInterceptor(failuresToInject: 1);
        _factory.CommandInterceptor = interceptor;

        using var resync = new SiteResyncService(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WebsiteProvisionerOptions
            {
                ResyncOnStartup = true,
                ClientSecret = "site-provisioner-test-secret",
            }),
            _factory.Services.GetRequiredService<IHostApplicationLifetime>(),
            TimeProvider.System,
            NullLogger<SiteResyncService>.Instance)
        {
            RetryDelays =
            [
                TimeSpan.FromMilliseconds(10),
                TimeSpan.FromMilliseconds(10),
                TimeSpan.FromMilliseconds(10),
            ],
        };

        try
        {
            await resync.StartAsync(Ct);
            Assert.NotNull(resync.ExecuteTask);
            await resync.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            Assert.True(resync.ExecuteTask.IsCompletedSuccessfully);
        }
        finally
        {
            _factory.CommandInterceptor = null;
            await resync.StopAsync(Ct);
        }

        Assert.Equal(1, interceptor.FailureCount);
        var bakeryA = Assert.Single(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-a");
        Assert.False(bakeryA.Enabled);
        var bakeryB = Assert.Single(_factory.WebsiteSites.Puts, p => p.Slug == "bakery-b");
        Assert.True(bakeryB.Enabled);

        using var alive = await client.GetAsync("/alive", Ct);
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);

        // Exhausting all retry attempts must also complete cleanly without throwing out of ExecuteAsync.
        _factory.WebsiteSites.Reset();
        var alwaysFail = new FailFirstTenantListInterceptor(failuresToInject: 10);
        _factory.CommandInterceptor = alwaysFail;
        using var exhaustedResync = new SiteResyncService(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new WebsiteProvisionerOptions
            {
                ResyncOnStartup = true,
                ClientSecret = "site-provisioner-test-secret",
            }),
            _factory.Services.GetRequiredService<IHostApplicationLifetime>(),
            TimeProvider.System,
            NullLogger<SiteResyncService>.Instance)
        {
            RetryDelays = [TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)],
        };

        try
        {
            await exhaustedResync.StartAsync(Ct);
            Assert.NotNull(exhaustedResync.ExecuteTask);
            await exhaustedResync.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.True(exhaustedResync.ExecuteTask.IsCompletedSuccessfully);
        }
        finally
        {
            _factory.CommandInterceptor = null;
            await exhaustedResync.StopAsync(Ct);
        }

        Assert.Equal(3, alwaysFail.FailureCount);
        using var aliveAfterExhausted = await client.GetAsync("/alive", Ct);
        Assert.Equal(HttpStatusCode.OK, aliveAfterExhausted.StatusCode);
    }

    [Fact]
    public void HandlerRetryPolicyClassifiesBrokenCircuitAndTimeoutRejectedAsTransient()
    {
        using var warmup = _factory.CreateClient();
        var handlers = _factory.Services.GetRequiredService<HandlerGraph>();
        // Wolverine applies Configure(HandlerChain) when it compiles a chain, which happens lazily on the first message.
        // Compile both chains here so the test does not depend on other tests having sent these messages first.
        Assert.NotNull(handlers.HandlerFor<SubscriptionChanged>());
        Assert.NotNull(handlers.HandlerFor<TenantCreated>());

        var chains = new[]
        {
            handlers.ChainFor<SubscriptionChanged>(),
            handlers.ChainFor<TenantCreated>(),
        };

        foreach (var chain in chains)
        {
            Assert.NotNull(chain);

            var brokenCircuit = new BrokenCircuitException("Circuit is open");
            var brokenCircuitRetry = FindContinuation(chain, brokenCircuit, new Envelope { Attempts = 1 });
            Assert.NotNull(brokenCircuitRetry);
            Assert.Equal("RetryInlineContinuation", brokenCircuitRetry.GetType().Name);
            var brokenCircuitExhausted = FindContinuation(chain, brokenCircuit, new Envelope { Attempts = 4 });
            Assert.NotNull(brokenCircuitExhausted);
            Assert.Equal("MoveToErrorQueue", brokenCircuitExhausted.GetType().Name);

            var timeoutRejected = new TimeoutRejectedException("Request timed out");
            var timeoutRetry = FindContinuation(chain, timeoutRejected, new Envelope { Attempts = 1 });
            Assert.NotNull(timeoutRetry);
            Assert.Equal("RetryInlineContinuation", timeoutRetry.GetType().Name);
            var timeoutExhausted = FindContinuation(chain, timeoutRejected, new Envelope { Attempts = 4 });
            Assert.NotNull(timeoutExhausted);
            Assert.Equal("MoveToErrorQueue", timeoutExhausted.GetType().Name);

            // Contrast with 4xx, which moves straight to the error queue without retrying.
            var clientErrorContinuation = FindContinuation(
                chain,
                new WebsiteProvisioningException(HttpStatusCode.BadRequest, "Invalid request"),
                new Envelope { Attempts = 1 });
            Assert.NotNull(clientErrorContinuation);
            Assert.Equal("MoveToErrorQueue", clientErrorContinuation.GetType().Name);
        }
    }

    private static IContinuation? FindContinuation(HandlerChain chain, Exception exception, Envelope envelope)
    {
        foreach (var rule in chain.Failures)
        {
            if (rule.TryCreateContinuation(exception, envelope, out var continuation))
            {
                return continuation;
            }
        }

        return null;
    }

    private async Task ReconcileInScopeAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<ISiteReconciler>();
        await reconciler.ReconcileAsync(tenantId, cancellationToken);
    }

    private static void InterlockedMax(ref int location, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref location)))
        {
            if (Interlocked.CompareExchange(ref location, value, current) == current)
            {
                return;
            }
        }
    }

    private sealed class FailFirstTenantListInterceptor(int failuresToInject) : DbCommandInterceptor
    {
        private int _attempts;
        private int _failures;

        public int FailureCount => Volatile.Read(ref _failures);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM tenants", StringComparison.OrdinalIgnoreCase)
                && !command.CommandText.Contains("WHERE", StringComparison.OrdinalIgnoreCase))
            {
                if (Interlocked.Increment(ref _attempts) <= failuresToInject)
                {
                    Interlocked.Increment(ref _failures);
                    throw new InvalidOperationException("Simulated tenant list query failure.");
                }
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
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
