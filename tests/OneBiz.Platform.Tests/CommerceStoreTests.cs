using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OneBiz.MigrationService;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Tests;

public sealed class MedusaStoreAdminTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PicksActiveStorefrontKeyAmongSeveral()
    {
        using var handler = new StubHandler();
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { token = "admin-jwt-secret" }),
        });
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                api_keys = new object[]
                {
                    new { id = "apk_default", title = "Default Publishable API Key", token = "pk_default", revoked_at = (string?)null },
                    new { id = "apk_revoked", title = "OneBiz storefront", token = "pk_revoked", revoked_at = "2026-11-01T00:00:00Z" },
                    new { id = "apk_active", title = "OneBiz storefront", token = "pk_active_123", revoked_at = (string?)null },
                },
                count = 3,
            }),
        });
        using var http = new HttpClient(handler);
        var admin = new MedusaStoreAdmin(http);

        var key = await admin.GetPublishableKeyAsync("bakery-a", StoreOptions("s3cr3t-pass"), Ct);

        Assert.Equal("pk_active_123", key);
        Assert.Equal(2, handler.Requests.Count);

        var login = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, login.Method);
        Assert.Equal("http://medusa-bakery-a/auth/user/emailpass", login.Uri?.AbsoluteUri);
        using var loginBody = JsonDocument.Parse(login.Body);
        Assert.Equal("admin@bakery-a.onebiz.test", loginBody.RootElement.GetProperty("email").GetString());
        Assert.Equal("s3cr3t-pass", loginBody.RootElement.GetProperty("password").GetString());

        var keys = handler.Requests[1];
        Assert.Equal(HttpMethod.Get, keys.Method);
        Assert.Equal(
            "http://medusa-bakery-a/admin/api-keys?type=publishable&title=OneBiz%20storefront&fields=id,title,token,revoked_at",
            keys.Uri?.AbsoluteUri);
        Assert.Equal("Bearer admin-jwt-secret", keys.Authorization);
    }

    [Fact]
    public async Task LoginUnauthorizedThrowsNamingTenantWithoutLeakingPassword()
    {
        const string secretPassword = "very-secret-admin-password-42";
        using var handler = new StubHandler();
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("Invalid email or password"),
        });
        using var http = new HttpClient(handler);
        var admin = new MedusaStoreAdmin(http);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => admin.GetPublishableKeyAsync("bakery-a", StoreOptions(secretPassword), Ct));

        Assert.Contains("bakery-a", error.Message, StringComparison.Ordinal);
        Assert.Contains("401", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretPassword, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApiKeyHttpFailureThrowsNamingTenantWithoutLeakingAdminToken()
    {
        const string adminToken = "eyJ-super-secret-admin-jwt";
        using var handler = new StubHandler();
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { token = adminToken }),
        });
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var http = new HttpClient(handler);
        var admin = new MedusaStoreAdmin(http);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => admin.GetPublishableKeyAsync("bakery-a", StoreOptions("pw"), Ct));

        Assert.Contains("bakery-a", error.Message, StringComparison.Ordinal);
        Assert.Contains("500", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(adminToken, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"api_keys":[],"count":0}""")]
    [InlineData("""{"api_keys":[{"id":"apk_1","title":"Default Publishable API Key","token":"pk_1","revoked_at":null}],"count":1}""")]
    [InlineData("""{"api_keys":[{"id":"apk_2","title":"OneBiz storefront","token":"pk_2","revoked_at":"2026-11-01T00:00:00Z"}],"count":1}""")]
    public async Task MissingActiveStorefrontKeyThrowsNamingTenant(string keysJson)
    {
        using var handler = new StubHandler();
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { token = "admin-jwt" }),
        });
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(keysJson, System.Text.Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);
        var admin = new MedusaStoreAdmin(http);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => admin.GetPublishableKeyAsync("bakery-a", StoreOptions("pw"), Ct));

        Assert.Contains("bakery-a", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyStoresSectionIsValid()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        using var provider = new ServiceCollection().AddCommerceStoreRegistration(configuration).BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<CommerceRegistrationOptions>>().Value;

        Assert.Empty(options.Stores);
    }

    [Theory]
    [InlineData("/relative", "admin@test", "secret")]
    [InlineData("ftp://medusa-bakery-a", "admin@test", "secret")]
    [InlineData("http://medusa-bakery-a", "", "secret")]
    [InlineData("http://medusa-bakery-a", "admin@test", "   ")]
    public void InvalidStoreEntryFailsOptionsValidation(string url, string email, string password)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Stores:bakery-a:Url"] = url,
            ["Commerce:Stores:bakery-a:AdminEmail"] = email,
            ["Commerce:Stores:bakery-a:AdminPassword"] = password,
        }).Build();
        using var provider = new ServiceCollection().AddCommerceStoreRegistration(configuration).BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<CommerceRegistrationOptions>>().Value);

        Assert.Contains("bakery-a", error.Message, StringComparison.Ordinal);
    }

    private static CommerceStoreOptions StoreOptions(string password) => new()
    {
        Url = "http://medusa-bakery-a",
        AdminEmail = "admin@bakery-a.onebiz.test",
        AdminPassword = password,
    };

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
}

public sealed class CommerceStoreRegistrarTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UpsertIsIdempotentAndUpdatesChangedKeyAndUrl()
    {
        var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero));
        var admin = new StubStoreAdmin { Key = "pk_first" };
        var options = new CommerceRegistrationOptions();
        options.Stores["bakery-a"] = new CommerceStoreOptions
        {
            Url = "http://medusa-bakery-a",
            AdminEmail = "admin@bakery-a.onebiz.test",
            AdminPassword = "secret",
        };
        var registrar = new CommerceStoreRegistrar(admin, Options.Create(options), clock, NullLogger<CommerceStoreRegistrar>.Instance);

        await using (var db = factory.CreateOwnerContext())
        {
            await registrar.RegisterAsync(db, Ct);
        }

        // Repeat with the same values: must stay idempotent.
        clock.Advance(TimeSpan.FromMinutes(5));
        await using (var db = factory.CreateOwnerContext())
        {
            await registrar.RegisterAsync(db, Ct);
            var stored = await db.CommerceStores.IgnoreQueryFilters()
                .SingleAsync(s => s.Tenant!.Slug == "bakery-a", Ct);
            Assert.Equal("http://medusa-bakery-a", stored.Url);
            Assert.Equal("pk_first", stored.PublishableKey);
            Assert.Equal(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero), stored.RegisteredAt);
            Assert.Equal(new DateTimeOffset(2026, 11, 28, 10, 5, 0, TimeSpan.Zero), stored.UpdatedAt);
        }

        // Update key and URL: RegisteredAt stays fixed, UpdatedAt moves forward.
        admin.Key = "pk_rotated";
        options.Stores["bakery-a"].Url = "https://medusa-bakery-a-v2/";
        clock.Advance(TimeSpan.FromMinutes(10));
        await using (var db = factory.CreateOwnerContext())
        {
            await registrar.RegisterAsync(db, Ct);
            var updated = await db.CommerceStores.IgnoreQueryFilters()
                .SingleAsync(s => s.Tenant!.Slug == "bakery-a", Ct);
            Assert.Equal("https://medusa-bakery-a-v2", updated.Url);
            Assert.Equal("pk_rotated", updated.PublishableKey);
            Assert.Equal(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero), updated.RegisteredAt);
            Assert.Equal(new DateTimeOffset(2026, 11, 28, 10, 15, 0, TimeSpan.Zero), updated.UpdatedAt);
        }
    }

    [Fact]
    public async Task UnknownTenantThrowsNamingTenant()
    {
        var admin = new StubStoreAdmin();
        var options = new CommerceRegistrationOptions();
        options.Stores["bakery-unknown"] = new CommerceStoreOptions
        {
            Url = "http://medusa-bakery-unknown",
            AdminEmail = "admin@bakery-unknown.onebiz.test",
            AdminPassword = "secret",
        };
        var registrar = new CommerceStoreRegistrar(
            admin, Options.Create(options), TimeProvider.System, NullLogger<CommerceStoreRegistrar>.Instance);

        await using var db = factory.CreateOwnerContext();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => registrar.RegisterAsync(db, Ct));

        Assert.Contains("bakery-unknown", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, admin.Calls);
    }

    [Fact]
    public async Task EmptyStoresOptionDoesNothing()
    {
        var admin = new StubStoreAdmin();
        var registrar = new CommerceStoreRegistrar(
            admin, Options.Create(new CommerceRegistrationOptions()), TimeProvider.System, NullLogger<CommerceStoreRegistrar>.Instance);

        await using var db = factory.CreateOwnerContext();
        await registrar.RegisterAsync(db, Ct);

        Assert.Equal(0, admin.Calls);
    }

    private sealed class StubStoreAdmin : ICommerceStoreAdmin
    {
        public string Key { get; set; } = "pk_default";

        public int Calls { get; private set; }

        public Task<string> GetPublishableKeyAsync(
            string tenantSlug, CommerceStoreOptions store, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Key);
        }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}

public sealed class CommerceStoreEndpointTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CurrentTenantReturnsOwnCommerceStoreAndNullWhenUnprovisioned()
    {
        await using (var db = factory.CreateOwnerContext())
        {
            var tenantA = await db.Tenants.SingleAsync(t => t.Slug == "bakery-a", Ct);
            var now = TimeProvider.System.GetUtcNow();
            db.CommerceStores.Add(new CommerceStore
            {
                TenantId = tenantA.Id,
                Url = "http://medusa-bakery-a",
                PublishableKey = "pk_bakery_a_storefront",
                RegisteredAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync(Ct);
        }

        var clientA = factory.CreateClientFor(["bakery-a", "bakery-b"]);
        clientA.DefaultRequestHeaders.Add("X-Tenant-Id", "bakery-a");
        var responseA = await clientA.GetFromJsonAsync<TenantDto>(new Uri("/api/tenant", UriKind.Relative), Ct);

        Assert.NotNull(responseA?.Commerce);
        Assert.Equal("bakery-a", responseA.Slug);
        Assert.Equal("http://medusa-bakery-a", responseA.Commerce.Url);
        Assert.Equal("pk_bakery_a_storefront", responseA.Commerce.PublishableKey);
        Assert.Equal("free", responseA.Plan?.Code);

        // Tenant B has no commerce store and must never receive tenant A's store.
        var clientB = factory.CreateClientFor(["bakery-a", "bakery-b"]);
        clientB.DefaultRequestHeaders.Add("X-Tenant-Id", "bakery-b");
        var responseB = await clientB.GetFromJsonAsync<TenantDto>(new Uri("/api/tenant", UriKind.Relative), Ct);

        Assert.NotNull(responseB);
        Assert.Equal("bakery-b", responseB.Slug);
        Assert.Null(responseB.Commerce);
        Assert.Equal("growth", responseB.Plan?.Code);
    }

    private sealed record TenantDto(string Slug, ActivePlanDto? Plan, CommerceDto? Commerce);

    private sealed record ActivePlanDto(string Code);

    private sealed record CommerceDto(string Url, string PublishableKey);
}
