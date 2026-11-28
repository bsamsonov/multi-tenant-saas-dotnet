using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace OneBiz.IsolationTests;

/// <summary>
/// Proves that the database, not the application code, keeps tenants apart.
/// Every test runs as the application role (onebiz_app). Remove the RLS policy and these tests fail.
/// </summary>
public sealed class RowLevelSecurityTests(IsolationDatabase database) : IClassFixture<IsolationDatabase>
{
    private const string InsufficientPrivilege = "42501";
    private const string InvalidParameterValue = "22023";
    private const string UniqueViolation = "23505";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string?, string?, string?> InvalidProvisionArguments => new()
    {
        { "ab", "Valid Name", "free" },
        { "-abc", "Valid Name", "free" },
        { "abc-", "Valid Name", "free" },
        { "a--b", "Valid Name", "free" },
        { "ABC", "Valid Name", "free" },
        { new string('a', 41), "Valid Name", "free" },
        { null, "Valid Name", "free" },
        { "valid-slug", "Valid Name", "unknown-plan" },
        { "valid-slug", "  Untrimmed  ", "free" },
        { "valid-slug", "   ", "free" },
        { "valid-slug", "", "free" },
        { "valid-slug", new string('a', 101), "free" },
        { "valid-slug", null, "free" },
    };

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

    [Fact]
    public async Task CommerceStoresAreIsolatedByTenantAndHiddenWithoutTenant()
    {
        await using (var withoutTenant = await database.OpenAppConnectionAsync(tenant: null))
        {
            Assert.Equal(0L, await CountAsync(withoutTenant, "SELECT count(*) FROM commerce_stores"));
        }

        await using (var tenantB = await database.OpenAppConnectionAsync(database.TenantB))
        {
            Assert.Equal(1L, await CountAsync(tenantB, "SELECT count(*) FROM commerce_stores"));
            Assert.Equal(0L, await CountAsync(tenantB, $"SELECT count(*) FROM commerce_stores WHERE tenant_id = '{database.TenantA}'"));
        }

        await using var db = database.CreateAppContext(database.TenantB);
        var visibleTenants = await db.CommerceStores.IgnoreQueryFilters().Select(s => s.TenantId).ToListAsync(Ct);
        Assert.Equal([database.TenantB], visibleTenants);
    }

    /// <summary>The API only reads commerce_stores; provisioning writes them with owner rights.</summary>
    [Theory]
    [InlineData("DELETE FROM commerce_stores")]
    [InlineData("UPDATE commerce_stores SET url = 'http://evil.test'")]
    public async Task ApplicationRoleCannotModifyCommerceStores(string sql)
    {
        await using var connection = await database.OpenAppConnectionAsync(database.TenantA);

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, sql));

        Assert.Equal(InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task ApplicationRoleCannotInsertIntoCommerceStores()
    {
        await using var connection = await database.OpenAppConnectionAsync(database.TenantA);

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            $"""
            INSERT INTO commerce_stores (tenant_id, url, publishable_key, registered_at, updated_at)
            VALUES ('{database.TenantA}', 'http://evil.test', 'pk_evil', now(), now())
            """));

        Assert.Equal(InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task TenantNotificationSettingsAreIsolatedByTenantAndCrossTenantWritesAreRejected()
    {
        await using (var withoutTenant = await database.OpenAppConnectionAsync(tenant: null))
        {
            Assert.Equal(0L, await CountAsync(withoutTenant, "SELECT count(*) FROM tenant_notification_settings"));
        }

        await using (var tenantA = await database.OpenAppConnectionAsync(database.TenantA))
        {
            Assert.Equal(1L, await CountAsync(tenantA, "SELECT count(*) FROM tenant_notification_settings"));
            Assert.Equal(0L, await CountAsync(tenantA, $"SELECT count(*) FROM tenant_notification_settings WHERE tenant_id = '{database.TenantB}'"));

            // A cross-tenant UPDATE matches no visible row, so it changes nothing instead of failing.
            await using (var update = new NpgsqlCommand(
                $"UPDATE tenant_notification_settings SET email = 'evil@example.test' WHERE tenant_id = '{database.TenantB}'", tenantA))
            {
                Assert.Equal(0, await update.ExecuteNonQueryAsync(Ct));
            }

            var moveOther = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(tenantA,
                $"UPDATE tenant_notification_settings SET tenant_id = '{database.TenantB}'"));
            Assert.Equal(InsufficientPrivilege, moveOther.SqlState);
        }

        await using (var tenantA = await database.OpenAppConnectionAsync(database.TenantA))
        {
            var insertOther = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(tenantA,
                $"""
                INSERT INTO tenant_notification_settings (tenant_id, email, updated_at)
                VALUES ('{database.TenantB}', 'forged@example.test', now())
                """));
            Assert.Equal(InsufficientPrivilege, insertOther.SqlState);
        }

        await using var db = database.CreateAppContext(database.TenantB);
        var visible = await db.TenantNotificationSettings.IgnoreQueryFilters().ToListAsync(Ct);
        var own = Assert.Single(visible);
        Assert.Equal(database.TenantB, own.TenantId);
        Assert.Equal("alice@onebiz.test", own.Email);
    }

    [Fact]
    public async Task CommerceOrdersAreIsolatedByTenantAndCrossTenantWritesAreRejected()
    {
        await using (var withoutTenant = await database.OpenAppConnectionAsync(tenant: null))
        {
            Assert.Equal(0L, await CountAsync(withoutTenant, "SELECT count(*) FROM commerce_orders"));
        }

        await using (var tenantA = await database.OpenAppConnectionAsync(database.TenantA))
        {
            Assert.Equal(1L, await CountAsync(tenantA, "SELECT count(*) FROM commerce_orders"));
            Assert.Equal(0L, await CountAsync(tenantA, $"SELECT count(*) FROM commerce_orders WHERE tenant_id = '{database.TenantB}'"));

            var insertOther = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(tenantA,
                $"""
                INSERT INTO commerce_orders (tenant_id, order_id, display_id, currency_code, total, payment_status, placed_at, updated_at)
                VALUES ('{database.TenantB}', 'ord_forged', 99, 'eur', 1.0, 'awaiting', now(), now())
                """));
            Assert.Equal(InsufficientPrivilege, insertOther.SqlState);

            var moveOther = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(tenantA,
                $"UPDATE commerce_orders SET tenant_id = '{database.TenantB}'"));
            Assert.Equal(InsufficientPrivilege, moveOther.SqlState);
        }

        await using var db = database.CreateAppContext(database.TenantB);
        var visibleTenants = await db.CommerceOrders.IgnoreQueryFilters().Select(o => o.TenantId).ToListAsync(Ct);
        Assert.Equal([database.TenantB], visibleTenants);
    }

    [Fact]
    public async Task CommissionEntriesAreIsolatedByTenantAndCrossTenantInsertsAreRejected()
    {
        await using (var withoutTenant = await database.OpenAppConnectionAsync(tenant: null))
        {
            Assert.Equal(0L, await CountAsync(withoutTenant, "SELECT count(*) FROM commission_entries"));
        }

        await using (var tenantA = await database.OpenAppConnectionAsync(database.TenantA))
        {
            Assert.Equal(1L, await CountAsync(tenantA, "SELECT count(*) FROM commission_entries"));
            Assert.Equal(0L, await CountAsync(tenantA, $"SELECT count(*) FROM commission_entries WHERE tenant_id = '{database.TenantB}'"));

            var insertOther = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(tenantA,
                $"""
                INSERT INTO commission_entries
                    (id, tenant_id, source_event_id, payment_id, order_id, currency_code,
                     captured_amount, plan_code, rate_percent, commission_amount, period, captured_at, recorded_at)
                VALUES
                    ('{Guid.CreateVersion7()}', '{database.TenantB}', '{Guid.CreateVersion7()}',
                     'pay_forged', 'ord_forged', 'eur', 10.00, 'free', 1.00, 0.10, DATE '2026-11-01', now(), now())
                """));
            Assert.Equal(InsufficientPrivilege, insertOther.SqlState);
        }

        await using var db = database.CreateAppContext(database.TenantB);
        var visibleTenants = await db.CommissionEntries.IgnoreQueryFilters().Select(e => e.TenantId).ToListAsync(Ct);
        Assert.Equal([database.TenantB], visibleTenants);
    }

    /// <summary>The commission ledger is append-only for onebiz_app; corrections are new entries.</summary>
    [Theory]
    [InlineData("UPDATE commission_entries SET commission_amount = 0")]
    [InlineData("DELETE FROM commission_entries")]
    public async Task ApplicationRoleCannotUpdateOrDeleteCommissionEntries(string sql)
    {
        await using var connection = await database.OpenAppConnectionAsync(database.TenantA);

        var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, sql));

        Assert.Equal(InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task ApplicationRoleCanProvisionATenantThroughTheFunction()
    {
        var tenantId = Guid.CreateVersion7();
        var slug = "iso-" + Guid.NewGuid().ToString("N")[..10];
        var createdAt = DateTimeOffset.UtcNow;

        await using (var connection = await database.OpenAppConnectionAsync(tenant: null))
        {
            var returnedId = await ProvisionTenantAsync(connection, tenantId, slug, "Iso Bakery", "free", createdAt);
            Assert.Equal(tenantId, returnedId);

            await using var tenantCheck = new NpgsqlCommand(
                "SELECT slug, name, release_channel FROM tenants WHERE id = @id", connection);
            tenantCheck.Parameters.AddWithValue("id", tenantId);
            await using var reader = await tenantCheck.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal(slug, reader.GetString(0));
            Assert.Equal("Iso Bakery", reader.GetString(1));
            Assert.Equal("Stable", reader.GetString(2));
        }

        await using var tenantConnection = await database.OpenAppConnectionAsync(tenantId);
        await using var subCheck = new NpgsqlCommand(
            "SELECT plan_code, status, ended_at FROM subscriptions", tenantConnection);
        await using var subReader = await subCheck.ExecuteReaderAsync(Ct);
        Assert.True(await subReader.ReadAsync(Ct));
        Assert.Equal("free", subReader.GetString(0));
        Assert.Equal("Active", subReader.GetString(1));
        Assert.True(await subReader.IsDBNullAsync(2, Ct));
        Assert.False(await subReader.ReadAsync(Ct));
    }

    [Theory]
    [MemberData(nameof(InvalidProvisionArguments))]
    public async Task ProvisionTenantRejectsInvalidArguments(string? slug, string? name, string? plan)
    {
        await using var connection = await database.OpenAppConnectionAsync(tenant: null);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            ProvisionTenantAsync(connection, Guid.CreateVersion7(), slug, name, plan, DateTimeOffset.UtcNow));

        Assert.Equal(InvalidParameterValue, error.SqlState);
    }

    [Fact]
    public async Task ProvisionTenantRejectsDuplicateSlug()
    {
        await using var connection = await database.OpenAppConnectionAsync(tenant: null);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            ProvisionTenantAsync(connection, Guid.CreateVersion7(), "bakery-a", "Duplicate Bakery", "free", DateTimeOffset.UtcNow));

        Assert.Equal(UniqueViolation, error.SqlState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProvisionTenantDoesNotLeakTenantSetting(bool hasPreviousTenant)
    {
        var previousTenant = hasPreviousTenant ? database.TenantA : (Guid?)null;
        var expectedSetting = previousTenant?.ToString() ?? string.Empty;
        var newTenantId = Guid.CreateVersion7();
        var slug = "iso-" + Guid.NewGuid().ToString("N")[..10];

        await using var connection = await database.OpenAppConnectionAsync(previousTenant);
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await ProvisionTenantAsync(connection, newTenantId, slug, "No Leak Bakery", "free", DateTimeOffset.UtcNow, transaction);

            var insideSetting = await CurrentTenantSettingAsync(connection, transaction);
            Assert.NotEqual(newTenantId.ToString(), insideSetting);
            Assert.Equal(expectedSetting, insideSetting);

            await using var insideSubCheck = new NpgsqlCommand(
                "SELECT count(*) FROM subscriptions WHERE tenant_id = @id", connection, transaction);
            insideSubCheck.Parameters.AddWithValue("id", newTenantId);
            Assert.Equal(0L, (long)(await insideSubCheck.ExecuteScalarAsync(Ct))!);

            await transaction.CommitAsync(Ct);
        }

        var afterCommitSetting = await CurrentTenantSettingAsync(connection);
        Assert.NotEqual(newTenantId.ToString(), afterCommitSetting);
        Assert.Equal(expectedSetting, afterCommitSetting);

        await using var afterSubCheck = new NpgsqlCommand(
            "SELECT count(*) FROM subscriptions WHERE tenant_id = @id", connection);
        afterSubCheck.Parameters.AddWithValue("id", newTenantId);
        Assert.Equal(0L, (long)(await afterSubCheck.ExecuteScalarAsync(Ct))!);
    }

    private static async Task<Guid> ProvisionTenantAsync(
        NpgsqlConnection connection, Guid id, string? slug, string? name, string? plan, DateTimeOffset createdAt,
        NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(
            "SELECT provision_tenant(@id, @slug, @name, @plan, @created_at)", connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.Add(new NpgsqlParameter("slug", NpgsqlDbType.Text) { Value = (object?)slug ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = (object?)name ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("plan", NpgsqlDbType.Text) { Value = (object?)plan ?? DBNull.Value });
        command.Parameters.AddWithValue("created_at", createdAt);
        return (Guid)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<string?> CurrentTenantSettingAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand("SELECT current_setting('app.tenant_id', true)", connection, transaction);
        var value = await command.ExecuteScalarAsync(Ct);
        return value is DBNull ? null : (string?)value;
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
