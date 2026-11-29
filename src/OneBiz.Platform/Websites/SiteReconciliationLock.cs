using System.Data;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace OneBiz.Platform.Websites;

/// <summary>
/// Per-tenant PostgreSQL session-level advisory lock (<c>pg_advisory_lock</c> / <c>pg_advisory_unlock</c> on a
/// dedicated connection) that serializes website reconciliation from the database read through the outbound HTTP PUT.
/// </summary>
/// <remarks>
/// Uses a session-level lock rather than a transaction-level lock so the control plane does not hold an open
/// database transaction across outbound HTTP calls to the website host.
/// Uses a dedicated <see cref="NpgsqlDataSource"/> so holding advisory locks cannot starve the main
/// <c>platformdb</c> connection pool used by <see cref="SiteStateReader"/>.
/// A held lease can also take the global <see cref="SitesClientKey"/> lock on the same connection, which serializes
/// read-modify-write of the shared Keycloak client of all sites across tenants without needing a second pooled connection
/// (a second connection per reconcile could exhaust the small pool while every connection holds a tenant lock).
/// Key space: <c>hashtextextended("website-reconcile:{tenantId}", 1)</c>, distinct from
/// <see cref="Billing.PlanChangeLock"/> (<c>"plan:{tenantId}"</c>, seed 0) and
/// <see cref="Commerce.CommerceProjection"/> (<c>"{tenantId}:{orderId}"</c>, seed 0).
/// </remarks>
internal sealed class SiteReconciliationLock(
    [FromKeyedServices(WebsiteProvisioningServices.LockDataSourceKey)] NpgsqlDataSource dataSource)
{
    private const long HashSeed = 1;
    internal const int MaxPoolSize = 10;
    internal const string ApplicationName = "onebiz-platform-site-lock";

    /// <summary>Key of the lock around the Keycloak client shared by all sites; always taken after a tenant lock.</summary>
    internal const string SitesClientKey = "website-sso-sites-client";

    /// <summary>Test seam: runs right after the server granted the sites-client lock, to simulate a failure at that moment.</summary>
    internal Func<CancellationToken, Task>? AfterSitesClientLockGranted { get; set; }

    /// <summary>Test seam: runs before a tenant lock is taken (before the connection is opened), to simulate a database failure at that moment.</summary>
    internal Func<Guid, CancellationToken, Task>? BeforeTenantLockAcquire { get; set; }

    internal static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = MaxPoolSize,
            ApplicationName = ApplicationName,
            Multiplexing = false,
        };

        return new NpgsqlDataSourceBuilder(builder.ConnectionString).Build();
    }

    public async Task<Lease> AcquireAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var key = Key(tenantId);

        if (BeforeTenantLockAcquire is { } before)
        {
            await before(tenantId, cancellationToken);
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await ExecuteAdvisoryLockAsync(connection, "pg_advisory_lock", key, cancellationToken);
            return new Lease(dataSource, connection, key, this);
        }
        catch
        {
            await ReleaseAndDisposeAsync(dataSource, connection, key);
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

    private static async Task ReleaseAndDisposeAsync(NpgsqlDataSource dataSource, NpgsqlConnection connection, string key)
    {
        try
        {
            await UnlockOrClearAsync(dataSource, connection, key);
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    private static async Task UnlockOrClearAsync(NpgsqlDataSource dataSource, NpgsqlConnection connection, string key)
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
            // If unlocking fails on a broken connection, clear the lock pool so PostgreSQL closes the backend
            // session and drops any session-level advisory locks held by it.
            dataSource.Clear();
        }
    }

    internal sealed class Lease(
        NpgsqlDataSource dataSource, NpgsqlConnection connection, string key, SiteReconciliationLock owner) : IAsyncDisposable
    {
        private int _disposed;

        /// <summary>Takes the global Keycloak sites-client lock on this lease's connection; dispose the result to release it.</summary>
        public async Task<IAsyncDisposable> AcquireSitesClientAsync(CancellationToken cancellationToken)
        {
            try
            {
                await ExecuteAdvisoryLockAsync(connection, "pg_advisory_lock", SitesClientKey, cancellationToken);
                if (owner.AfterSitesClientLockGranted is { } afterGranted)
                {
                    await afterGranted(cancellationToken);
                }
            }
            catch
            {
                // The server may have granted the lock before the call failed or was cancelled; the caller never gets a
                // ClientLease to release it, and the tenant lease keeps the connection (and the lock) alive. Release it here
                // (or clear the pool when that fails), as AcquireAsync does. Unlocking a lock that was never granted is harmless.
                await UnlockOrClearAsync(dataSource, connection, SitesClientKey);
                throw;
            }

            return new ClientLease(dataSource, connection);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await ReleaseAndDisposeAsync(dataSource, connection, key);
        }
    }

    private sealed class ClientLease(NpgsqlDataSource dataSource, NpgsqlConnection connection) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await UnlockOrClearAsync(dataSource, connection, SitesClientKey);
        }
    }
}
