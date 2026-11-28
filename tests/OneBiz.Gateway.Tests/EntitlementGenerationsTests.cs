using Microsoft.Extensions.Options;
using OneBiz.Gateway.Entitlements;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace OneBiz.Gateway.Tests;

public sealed class EntitlementGenerationsTests(EntitlementRedis redis) : IClassFixture<EntitlementRedis>
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);
    private readonly EntitlementGenerations _generations = new(redis.Connection,
        Options.Create(new EntitlementOptions { GenerationRetention = Retention }));
    private readonly string _tenant = Guid.NewGuid().ToString("N");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Key => $"entitlements-generations:{_tenant}";

    [Fact]
    public async Task FirstEventAdvancesAnEmptyHash()
    {
        var eventId = Guid.CreateVersion7();

        Assert.Null(await _generations.GetAsync(_tenant, Ct));
        Assert.Null(await _generations.AdvanceAsync(_tenant, eventId, Ct));
        var current = await _generations.GetAsync(_tenant, Ct);
        Assert.NotNull(current);

        Assert.Null(await _generations.AdvanceAsync(_tenant, eventId, Ct));
        Assert.Equal(current, await _generations.GetAsync(_tenant, Ct));
    }

    [Fact]
    public async Task AdvancesWithoutEventIdsUseFreshGenerations()
    {
        Assert.Null(await _generations.AdvanceAsync(_tenant, null, Ct));
        var first = await _generations.GetAsync(_tenant, Ct);
        Assert.True(Guid.TryParseExact(first, "N", out _));

        Assert.Equal(first, await _generations.AdvanceAsync(_tenant, null, Ct));
        var second = await _generations.GetAsync(_tenant, Ct);
        Assert.True(Guid.TryParseExact(second, "N", out _));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task DuplicateEventReturnsTheSamePreviousGeneration()
    {
        await _generations.AdvanceAsync(_tenant, null, Ct);
        var previous = await _generations.GetAsync(_tenant, Ct);
        var eventId = Guid.CreateVersion7();

        Assert.Equal(previous, await _generations.AdvanceAsync(_tenant, eventId, Ct));
        var current = await _generations.GetAsync(_tenant, Ct);
        Assert.NotNull(current);
        Assert.NotEqual(previous, current);

        Assert.Equal(previous, await _generations.AdvanceAsync(_tenant, eventId, Ct));
        Assert.Equal(current, await _generations.GetAsync(_tenant, Ct));
    }

    [Fact]
    public async Task OutOfOrderRedeliveryKeepsTheNewerGeneration()
    {
        var older = Guid.CreateVersion7();
        await _generations.AdvanceAsync(_tenant, older, Ct);
        var evicted = await _generations.GetAsync(_tenant, Ct);
        Assert.Equal(evicted, await _generations.AdvanceAsync(_tenant, Guid.CreateVersion7(), Ct));
        var current = await _generations.GetAsync(_tenant, Ct);
        Assert.NotNull(current);
        Assert.NotEqual(evicted, current);

        Assert.Null(await _generations.AdvanceAsync(_tenant, older, Ct));
        Assert.Equal(current, await _generations.GetAsync(_tenant, Ct));
    }

    [Fact]
    public async Task EveryAdvanceRefreshesTheHashExpiration()
    {
        var db = redis.Connection.GetDatabase();
        var eventId = Guid.CreateVersion7();

        await _generations.AdvanceAsync(_tenant, null, Ct);
        await AssertRetentionAsync(db);

        // Shorten the TTL directly so the test can check the refresh without waiting.
        Assert.True(await db.KeyExpireAsync(Key, TimeSpan.FromMinutes(1)));
        await _generations.AdvanceAsync(_tenant, eventId, Ct);
        await AssertRetentionAsync(db);

        Assert.True(await db.KeyExpireAsync(Key, TimeSpan.FromMinutes(1)));
        await _generations.AdvanceAsync(_tenant, eventId, Ct);
        await AssertRetentionAsync(db);
    }

    [Fact]
    public async Task RedeliveryAfterExpiryUsesAFreshGeneration()
    {
        var eventId = Guid.CreateVersion7();
        await _generations.AdvanceAsync(_tenant, eventId, Ct);
        var expired = await _generations.GetAsync(_tenant, Ct);
        Assert.True(await redis.Connection.GetDatabase().KeyExpireAsync(Key, TimeSpan.Zero));
        Assert.Null(await _generations.GetAsync(_tenant, Ct));

        Assert.Null(await _generations.AdvanceAsync(_tenant, eventId, Ct));
        var current = await _generations.GetAsync(_tenant, Ct);
        Assert.NotNull(current);
        Assert.NotEqual(expired, current);
    }

    private async Task AssertRetentionAsync(IDatabase db)
    {
        var ttl = await db.KeyTimeToLiveAsync(Key);
        Assert.NotNull(ttl);
        Assert.InRange(ttl.Value, Retention - TimeSpan.FromMinutes(1), Retention);
    }
}

public sealed class EntitlementRedis : IAsyncLifetime
{
    private readonly RedisContainer _redis = new RedisBuilder("redis:8.10").Build();

    internal ConnectionMultiplexer Connection { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _redis.StartAsync();
        Connection = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString());
    }

    public async ValueTask DisposeAsync()
    {
        if (Connection is not null)
        {
            await Connection.DisposeAsync();
        }

        await _redis.DisposeAsync();
    }
}
