using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace OneBiz.IsolationTests;

/// <summary>
/// Proves that the database, not the application code, keeps tenants apart.
/// Every test runs as the application role (onebiz_app). Remove the RLS policy and these tests fail.
/// </summary>
public sealed class RowLevelSecurityTests(IsolationDatabase database) : IClassFixture<IsolationDatabase>
{
    private const string InsufficientPrivilege = "42501";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithoutTenantNoRowsAreVisible()
    {
        await using var connection = await database.OpenAppConnectionAsync(tenant: null);

        Assert.Equal(0L, await CountAsync(connection, "SELECT count(*) FROM subscriptions"));
    }

    [Fact]
    public async Task TenantSeesOnlyItsOwnRowsEvenWithoutWhereClause()
    {
        await using var connection = await database.OpenAppConnectionAsync(database.TenantA);

        Assert.Equal(1L, await CountAsync(connection, "SELECT count(*) FROM subscriptions"));
        Assert.Equal(0L, await CountAsync(connection, $"SELECT count(*) FROM subscriptions WHERE tenant_id = '{database.TenantB}'"));
    }

    [Fact]
    public async Task InsertingARowForAnotherTenantIsRejected()
    {
        await using var connection = await database.OpenAppConnectionAsync(database.TenantA);

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            $"""
            INSERT INTO subscriptions (id, tenant_id, plan_code, status, started_at)
            VALUES ('{Guid.CreateVersion7()}', '{database.TenantB}', 'pro', 'Ended', now())
            """));

        Assert.Equal(InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task MovingARowToAnotherTenantIsRejected()
    {
        await using var connection = await database.OpenAppConnectionAsync(database.TenantA);

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            $"UPDATE subscriptions SET tenant_id = '{database.TenantB}'"));

        Assert.Equal(InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task EfCoreWithoutQueryFiltersIsStillIsolatedByTheDatabase()
    {
        await using var db = database.CreateAppContext(database.TenantA);

        var tenants = await db.Subscriptions.IgnoreQueryFilters().Select(s => s.TenantId).Distinct().ToListAsync(Ct);

        Assert.Equal([database.TenantA], tenants);
    }

    [Fact]
    public async Task EfCoreRawSqlIsStillIsolatedByTheDatabase()
    {
        await using var db = database.CreateAppContext(database.TenantB);

        var count = await db.Database.SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM subscriptions").SingleAsync(Ct);

        Assert.Equal(1L, count);
    }

    [Fact]
    public async Task ApplicationRoleCannotChangeReferenceData()
    {
        await using var connection = await database.OpenAppConnectionAsync(database.TenantA);

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            "UPDATE plans SET monthly_price = 0"));

        Assert.Equal(InsufficientPrivilege, error.SqlState);
    }

    /// <summary>tenants has no RLS; a delete would cascade into another tenant's subscriptions past their policy.</summary>
    [Theory]
    [InlineData("DELETE FROM tenants")]
    [InlineData("UPDATE tenants SET name = 'taken over'")]
    [InlineData("INSERT INTO tenants (id, slug, name, created_at) VALUES (gen_random_uuid(), 'rogue', 'Rogue', now())")]
    public async Task ApplicationRoleCannotChangeTheTenantCatalog(string sql)
    {
        await using var connection = await database.OpenAppConnectionAsync(database.TenantA);

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, sql));

        Assert.Equal(InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task ApplicationRoleCannotChangeTheSchema()
    {
        await using var connection = await database.OpenAppConnectionAsync(database.TenantA);

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            "ALTER TABLE subscriptions DISABLE ROW LEVEL SECURITY"));

        Assert.Equal(InsufficientPrivilege, error.SqlState);
    }

    /// <summary>Guard for future migrations: a table with a tenant_id column must have forced RLS and a policy.</summary>
    [Fact]
    public async Task EveryTenantOwnedTableHasForcedRowLevelSecurity()
    {
        await using var connection = await database.OpenAppConnectionAsync(tenant: null);
        await using var command = new NpgsqlCommand(
            """
            SELECT c.relname
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace AND n.nspname = 'public'
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'tenant_id' AND NOT a.attisdropped
            WHERE c.relkind = 'r'
              AND NOT (c.relrowsecurity AND c.relforcerowsecurity
                       AND EXISTS (SELECT 1 FROM pg_policies p WHERE p.schemaname = 'public' AND p.tablename = c.relname))
            """, connection);

        var unprotected = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            unprotected.Add(reader.GetString(0));
        }

        Assert.Empty(unprotected);
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
