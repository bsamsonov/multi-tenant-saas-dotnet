using Microsoft.Extensions.Caching.Distributed;
using StackExchange.Redis;

namespace OneBiz.Gateway.Entitlements;

/// <summary>Shares cache generations across gateway instances and makes each event ID single-use.</summary>
public interface IEntitlementGenerations
{
    ValueTask<string?> GetAsync(string tenant, CancellationToken cancellationToken);

    ValueTask<string?> AdvanceAsync(string tenant, Guid? eventId, CancellationToken cancellationToken);
}

internal sealed class EntitlementGenerations(IConnectionMultiplexer redis, IDistributedCache legacy) : IEntitlementGenerations
{
    // A client can repopulate an old cache key after it was evicted. Remember applied IDs atomically
    // with the generation write so a redelivery can never reactivate such a key, even out of order.
    private const string Advance = """
        local previous = redis.call('HGET', KEYS[1], 'current') or ''
        if ARGV[2] == '1' then
            local evict = redis.call('HGET', KEYS[1], ARGV[1])
            if evict then return evict end
            redis.call('HSET', KEYS[1], ARGV[1], previous)
        end
        redis.call('HSET', KEYS[1], 'current', ARGV[1])
        return previous
        """;

    public async ValueTask<string?> GetAsync(string tenant, CancellationToken cancellationToken)
    {
        var current = await redis.GetDatabase().HashGetAsync(Key(tenant), "current").WaitAsync(cancellationToken);
        return (string?)current ?? await GetLegacyAsync(tenant, cancellationToken);
    }

    public async ValueTask<string?> AdvanceAsync(string tenant, Guid? eventId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previous = await redis.GetDatabase().ScriptEvaluateAsync(Advance, [Key(tenant)],
            [(eventId ?? Guid.NewGuid()).ToString("N"), eventId.HasValue ? 1 : 0]);
        // Return the same obsolete key on a retry, so a failed eviction can be retried independently.
        return (string?)previous is { Length: > 0 } value ? value : await GetLegacyAsync(tenant, cancellationToken);
    }

    private static string Key(string tenant) => $"entitlements-generations:{tenant}";

    private Task<string?> GetLegacyAsync(string tenant, CancellationToken cancellationToken) =>
        legacy.GetStringAsync($"entitlements-gen:{tenant}", cancellationToken);
}
