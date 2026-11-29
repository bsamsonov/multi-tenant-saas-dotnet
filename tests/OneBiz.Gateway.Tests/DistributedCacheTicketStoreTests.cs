using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.Tests;

public sealed class DistributedCacheTicketStoreTests
{
    private const string SessionId = "session-1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheStoredTicketCarriesTheSessionIdButNoSelection()
    {
        var fixture = new Fixture();
        await fixture.Tenants.SetAsync(SessionId, "bakery-a", Ct);
        var key = await fixture.Store.StoreAsync(Ticket("bakery-a"));

        var stored = fixture.ReadStoredTicket(key);

        Assert.Equal(SessionId, TenantSelection.GetSessionId(stored.Properties));
        Assert.Null(TenantSelection.Get(stored.Properties));
        Assert.DoesNotContain("bakery-a", fixture.StoredText(key), StringComparison.Ordinal);
        Assert.Equal("bakery-a", await fixture.Tenants.GetAsync(SessionId, Ct));
    }

    [Fact]
    public async Task StoringATicketNeverWritesASelection()
    {
        var fixture = new Fixture();

        await fixture.Store.StoreAsync(Ticket("bakery-a"));

        Assert.Null(await fixture.Tenants.GetAsync(SessionId, Ct));
    }

    [Fact]
    public async Task RetrieveOverlaysTheStoredSelection()
    {
        var fixture = new Fixture();
        var key = await fixture.Store.StoreAsync(Ticket(null));
        await fixture.Tenants.SetAsync(SessionId, "bakery-b", Ct);

        var ticket = await fixture.Store.RetrieveAsync(key);

        Assert.Equal("bakery-b", TenantSelection.Get(ticket!.Properties));
    }

    [Fact]
    public async Task ALateRenewalWithAnOldSnapshotNeverUndoesASwitch()
    {
        var fixture = new Fixture();
        await fixture.Tenants.SetAsync(SessionId, "bakery-a", Ct);
        var key = await fixture.Store.StoreAsync(Ticket(null));

        // Request 1 loads its snapshot (bakery-a) and renews it later; request 2 switches in between.
        var snapshot = await fixture.Store.RetrieveAsync(key);
        Assert.Equal("bakery-a", TenantSelection.Get(snapshot!.Properties));
        await fixture.Tenants.SetAsync(SessionId, "bakery-b", Ct);
        await fixture.Store.RenewAsync(key, snapshot);

        var after = await fixture.Store.RetrieveAsync(key);
        Assert.Equal("bakery-b", TenantSelection.Get(after!.Properties));
    }

    [Fact]
    public async Task ARenewalDoesNotChangeTheCallersProperties()
    {
        var fixture = new Fixture();
        await fixture.Tenants.SetAsync(SessionId, "bakery-a", Ct);
        var key = await fixture.Store.StoreAsync(Ticket(null));
        var snapshot = await fixture.Store.RetrieveAsync(key);

        await fixture.Store.RenewAsync(key, snapshot!);

        Assert.Equal("bakery-a", TenantSelection.Get(snapshot!.Properties));
        Assert.Null(TenantSelection.Get(fixture.ReadStoredTicket(key).Properties));
    }

    [Fact]
    public async Task ARenewalNeverRecreatesASelection()
    {
        var fixture = new Fixture();
        await fixture.Tenants.SetAsync(SessionId, "bakery-a", Ct);
        var key = await fixture.Store.StoreAsync(Ticket(null));
        var snapshot = await fixture.Store.RetrieveAsync(key);
        await fixture.Tenants.RemoveAsync(SessionId, Ct);

        await fixture.Store.RenewAsync(key, snapshot!);

        Assert.Null(await fixture.Tenants.GetAsync(SessionId, Ct));
        Assert.Null(TenantSelection.Get((await fixture.Store.RetrieveAsync(key))!.Properties));
    }

    [Fact]
    public async Task ATicketWithoutASessionIdIsNotRetrieved()
    {
        var fixture = new Fixture();
        var key = await fixture.Store.StoreAsync(Ticket("bakery-a", withSessionId: false));
        await fixture.Tenants.SetAsync(SessionId, "bakery-b", Ct);

        Assert.Null(await fixture.Store.RetrieveAsync(key));
    }

    [Fact]
    public async Task ASessionWithoutASelectionHasNone()
    {
        var fixture = new Fixture();
        var key = await fixture.Store.StoreAsync(Ticket(null));

        Assert.Null(await fixture.Tenants.GetAsync(SessionId, Ct));
        Assert.Null(TenantSelection.Get((await fixture.Store.RetrieveAsync(key))!.Properties));
    }

    [Fact]
    public async Task RemoveClearsTheSelection()
    {
        var fixture = new Fixture();
        await fixture.Tenants.SetAsync(SessionId, "bakery-a", Ct);
        var key = await fixture.Store.StoreAsync(Ticket(null));

        await fixture.Store.RemoveAsync(key);

        Assert.Null(await fixture.Store.RetrieveAsync(key));
        Assert.Null(await fixture.Tenants.GetAsync(SessionId, Ct));
    }

    [Fact]
    public async Task RemoveBySessionIdClearsTheSelection()
    {
        var fixture = new Fixture();
        await fixture.Tenants.SetAsync(SessionId, "bakery-a", Ct);
        var key = await fixture.Store.StoreAsync(Ticket(null));

        Assert.True(await fixture.Store.RemoveBySessionIdAsync("keycloak-sid", Ct));

        Assert.Null(await fixture.Store.RetrieveAsync(key));
        Assert.Null(await fixture.Tenants.GetAsync(SessionId, Ct));
    }

    [Fact]
    public async Task ClearIfRemovesOnlyTheExpectedSelection()
    {
        var fixture = new Fixture();
        await fixture.Tenants.SetAsync(SessionId, "bakery-b", Ct);

        await fixture.Tenants.ClearIfAsync(SessionId, "bakery-a", Ct);
        Assert.Equal("bakery-b", await fixture.Tenants.GetAsync(SessionId, Ct));

        await fixture.Tenants.ClearIfAsync(SessionId, "bakery-b", Ct);
        Assert.Null(await fixture.Tenants.GetAsync(SessionId, Ct));
    }

    private static AuthenticationTicket Ticket(string? tenant, bool withSessionId = true)
    {
        var properties = new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8) };
        if (withSessionId)
        {
            TenantSelection.SetSessionId(properties, SessionId);
        }

        if (tenant is not null)
        {
            TenantSelection.Set(properties, tenant);
        }

        var identity = new ClaimsIdentity([new Claim("sub", "user-1"), new Claim("sid", "keycloak-sid")], "test");
        return new AuthenticationTicket(new ClaimsPrincipal(identity), properties, "Cookies");
    }

    private sealed class Fixture
    {
        private const string Purpose = "OneBiz.Gateway.Session";

        private readonly MemoryDistributedCache _cache = new(Options.Create(new MemoryDistributedCacheOptions()));
        private readonly IDataProtector _protector;

        public Fixture()
        {
            var provider = new EphemeralDataProtectionProvider();
            _protector = provider.CreateProtector(Purpose);
            Tenants = new SessionTenantStore(_cache);
            Store = new DistributedCacheTicketStore(_cache, provider, Tenants);
        }

        public DistributedCacheTicketStore Store { get; }

        public SessionTenantStore Tenants { get; }

        public AuthenticationTicket ReadStoredTicket(string key) =>
            TicketSerializer.Default.Deserialize(Unprotected(key))!;

        public string StoredText(string key) => Encoding.UTF8.GetString(Unprotected(key));

        private byte[] Unprotected(string key) =>
            _protector.Unprotect(_cache.Get("onebiz:session:" + key) ?? throw new InvalidOperationException("No stored ticket."));
    }
}
