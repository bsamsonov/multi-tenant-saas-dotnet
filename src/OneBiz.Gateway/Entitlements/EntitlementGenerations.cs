using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace OneBiz.Gateway.Entitlements;

/// <summary>Shares cache generations across gateway instances and deduplicates events during retention.</summary>
public interface IEntitlementGenerations
{
    ValueTask<string?> GetAsync(string tenant, CancellationToken cancellationToken);

    ValueTask<string?> AdvanceAsync(string tenant, Guid? eventId, CancellationToken cancellationToken);
}

internal sealed class EntitlementGenerations(IConnectionMultiplexer redis, IOptions<EntitlementOptions> options) : IEntitlementGenerations
{
    // Retention outlasts cache entries from older generations, including generation "0", which
    // is used when current is missing. A late redelivery after expiry gets a fresh generation:
    // the last active generation can still have live entries written shortly before expiry.
    private const string Advance = """
        local previous = redis.call('HGET', KEYS[1], 'current') or ''
        local evict = ARGV[2] ~= '' and redis.call('HGET', KEYS[1], ARGV[2])
        if not evict then
            if ARGV[2] ~= '' then
                redis.call('HSET', KEYS[1], ARGV[2], previous)
            end
            redis.call('HSET', KEYS[1], 'current', ARGV[1])
        end
        redis.call('PEXPIRE', KEYS[1], ARGV[3])
        return evict or previous
        """;

    public async ValueTask<string?> GetAsync(string tenant, CancellationToken cancellationToken)
    {
        var current = await redis.GetDatabase().HashGetAsync(Key(tenant), "current").WaitAsync(cancellationToken);
        return (string?)current;
    }

    public async ValueTask<string?> AdvanceAsync(string tenant, Guid? eventId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var retention = (long)Math.Ceiling(options.Value.GenerationRetention.TotalMilliseconds);
        var previous = await redis.GetDatabase().ScriptEvaluateAsync(Advance, [Key(tenant)],
            [Guid.NewGuid().ToString("N"), eventId?.ToString("N") ?? string.Empty, retention]);
        // Return the same obsolete key on a retry, so a failed eviction can be retried independently.
        return (string?)previous is { Length: > 0 } value ? value : null;
    }

    private static string Key(string tenant) => $"entitlements-generations:{tenant}";
}
