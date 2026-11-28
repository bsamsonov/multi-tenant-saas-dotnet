using Microsoft.EntityFrameworkCore;
using Npgsql;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Data.Tenancy;
using Testcontainers.PostgreSql;

namespace OneBiz.IsolationTests;

/// <summary>PostgreSQL with the real migrations and the two development tenants.</summary>
public sealed class IsolationDatabase : IAsyncLifetime
{
    private const string AppRolePassword = "isolation-test-password";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18.6").Build();

    public Guid TenantA { get; private set; }

    public Guid TenantB { get; private set; }

    public string AppConnectionString => new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
    {
        Username = PlatformDbOptions.AppRole,
        Password = AppRolePassword,
    }.ConnectionString;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();
        await using var db = CreateContext(_postgres.GetConnectionString(), tenant: null);
        await db.Database.MigrateAsync();
        await AppRoleLogin.EnableAsync(db, AppRolePassword, CancellationToken.None);
        await DevDataSeeder.SeedAsync(db, TimeProvider.System, CancellationToken.None);

        TenantA = await db.Tenants.Where(t => t.Slug == "bakery-a").Select(t => t.Id).SingleAsync();
        TenantB = await db.Tenants.Where(t => t.Slug == "bakery-b").Select(t => t.Id).SingleAsync();

        var now = TimeProvider.System.GetUtcNow();
        db.CommerceStores.AddRange(
            new CommerceStore
            {
                TenantId = TenantA,
                Url = "http://medusa-bakery-a",
                PublishableKey = "pk_bakery_a",
                RegisteredAt = now,
                UpdatedAt = now,
            },
            new CommerceStore
            {
                TenantId = TenantB,
                Url = "http://medusa-bakery-b",
                PublishableKey = "pk_bakery_b",
                RegisteredAt = now,
                UpdatedAt = now,
            });
        db.CommerceOrders.AddRange(
            new CommerceOrder
            {
                TenantId = TenantA,
                OrderId = "ord_iso_a",
                DisplayId = 1,
                Email = "a@example.test",
                CurrencyCode = "eur",
                Total = 12.5m,
                PaymentStatus = CommercePaymentStatus.Awaiting,
                PlacedAt = now,
                UpdatedAt = now,
            },
            new CommerceOrder
            {
                TenantId = TenantB,
                OrderId = "ord_iso_b",
                DisplayId = 1,
                Email = "b@example.test",
                CurrencyCode = "eur",
                Total = 8.0m,
                PaymentStatus = CommercePaymentStatus.Awaiting,
                PlacedAt = now,
                UpdatedAt = now,
            });
        var period = new DateOnly(now.UtcDateTime.Year, now.UtcDateTime.Month, 1);
        db.CommissionEntries.AddRange(
            new CommissionEntry
            {
                TenantId = TenantA,
                SourceEventId = Guid.CreateVersion7(),
                PaymentId = "pay_iso_a",
                OrderId = "ord_iso_a",
                CurrencyCode = "eur",
                CapturedAmount = 12.50m,
                PlanCode = PlanCatalog.Free,
                RatePercent = 1.00m,
                CommissionAmount = 0.13m,
                Period = period,
                CapturedAt = now,
                RecordedAt = now,
            },
            new CommissionEntry
            {
                TenantId = TenantB,
                SourceEventId = Guid.CreateVersion7(),
                PaymentId = "pay_iso_b",
                OrderId = "ord_iso_b",
                CurrencyCode = "eur",
                CapturedAmount = 20.00m,
                PlanCode = PlanCatalog.Growth,
                RatePercent = 0.50m,
                CommissionAmount = 0.10m,
                Period = period,
                CapturedAt = now,
                RecordedAt = now,
            });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await _postgres.DisposeAsync();

    /// <summary>An application connection with <c>app.tenant_id</c> set (or cleared when <paramref name="tenant"/> is null).</summary>
    public async Task<NpgsqlConnection> OpenAppConnectionAsync(Guid? tenant)
    {
        var connection = new NpgsqlConnection(AppConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT set_config('app.tenant_id', @tenant, false)", connection);
        command.Parameters.AddWithValue("tenant", tenant?.ToString() ?? string.Empty);
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    /// <summary>The same wiring as the API: application role + tenant interceptor.</summary>
    public PlatformDbContext CreateAppContext(Guid? tenant) => CreateContext(AppConnectionString, tenant);

    private static PlatformDbContext CreateContext(string connectionString, Guid? tenant)
    {
        var current = new FixedTenant(tenant);
        var options = new DbContextOptionsBuilder<PlatformDbContext>();
        options.UsePlatformDb(connectionString).AddInterceptors(new TenantConnectionInterceptor(current));
        return new PlatformDbContext(options.Options, current);
    }

    private sealed class FixedTenant(Guid? tenantId) : ICurrentTenant
    {
        public Guid? TenantId => tenantId;
    }
}
