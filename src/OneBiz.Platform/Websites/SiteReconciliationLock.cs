using System.Data;
using Npgsql;

namespace OneBiz.Platform.Websites;

/// <summary>
/// Per-tenant PostgreSQL session-level advisory lock (<c>pg_advisory_lock</c> / <c>pg_advisory_unlock</c> on a
/// dedicated connection) that serializes website reconciliation from the database read through the outbound HTTP PUT.
/// </summary>
/// <remarks>
/// Uses a session-level lock rather than a transaction-level lock so the control plane does not hold an open
/// database transaction across outbound HTTP calls to the website host.
/// Key space: <c>hashtextextended("website-reconcile:{tenantId}", 1)</c>, distinct from
/// <see cref="Billing.PlanChangeLock"/> (<c>"plan:{tenantId}"</c>, seed 0) and
/// <see cref="Commerce.CommerceProjection"/> (<c>"{tenantId}:{orderId}"</c>, seed 0).
/// </remarks>
internal sealed class SiteReconciliationLock(IConfiguration configuration)
{
    private const long HashSeed = 1;

    public async Task<IAsyncDisposable> AcquireAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("platformdb")
            ?? throw new InvalidOperationException("Connection string 'platformdb' is not configured.");
        var key = Key(tenantId);

        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await ExecuteAdvisoryLockAsync(connection, "pg_advisory_lock", key, cancellationToken);
            return new Lease(connection, key);
        }
        catch
        {
            await ReleaseAndDisposeAsync(connection, key);
            throw;
        }
    }

    internal static string Key(Guid tenantId) => $"website-reconcile:{tenantId}";

    private static async Task ExecuteAdvisoryLockAsync(
        NpgsqlConnection connection,
        string functionName,
        string key,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {functionName}(hashtextextended(@key, @seed))", connection);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("seed", HashSeed);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ReleaseAndDisposeAsync(NpgsqlConnection connection, string key)
    {
        try
        {
            if (connection.State == ConnectionState.Open)
            {
                await ExecuteAdvisoryLockAsync(connection, "pg_advisory_unlock", key, CancellationToken.None);
            }
        }
        catch
        {
            // If unlocking fails on a broken connection, clear the pool so PostgreSQL closes the backend session
            // and drops any session-level advisory locks held by it.
            NpgsqlConnection.ClearPool(connection);
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    private sealed class Lease(NpgsqlConnection connection, string key) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await ReleaseAndDisposeAsync(connection, key);
        }
    }
}
