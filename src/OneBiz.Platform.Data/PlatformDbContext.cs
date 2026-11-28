using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Data.Messaging;
using OneBiz.Platform.Data.Tenancy;
using Wolverine.EntityFrameworkCore;

namespace OneBiz.Platform.Data;

public sealed class PlatformDbContext(DbContextOptions<PlatformDbContext> options, ICurrentTenant? currentTenant = null)
    : DbContext(options)
{
    public DbSet<Plan> Plans => Set<Plan>();

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<Subscription> Subscriptions => Set<Subscription>();

    public DbSet<CommerceStore> CommerceStores => Set<CommerceStore>();

    public DbSet<InboxEvent> InboxEvents => Set<InboxEvent>();

    public DbSet<CommerceOrder> CommerceOrders => Set<CommerceOrder>();

    public DbSet<CommerceCustomer> CommerceCustomers => Set<CommerceCustomer>();

    public DbSet<CommercePendingCapture> CommercePendingCaptures => Set<CommercePendingCapture>();

    public DbSet<CommissionEntry> CommissionEntries => Set<CommissionEntry>();

    public DbSet<TenantNotificationSettings> TenantNotificationSettings => Set<TenantNotificationSettings>();

    // Read by the query filters below. EF evaluates it per query, for this context instance.
    private Guid? CurrentTenantId => currentTenant?.TenantId;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PlatformDbContext).Assembly);

        // Wolverine excludes these mappings from EF migrations. The owner provisions them separately.
        modelBuilder.MapWolverineEnvelopeStorage(WolverineStorage.Schema);

        // Second line of defence after PostgreSQL RLS: EF adds "WHERE tenant_id = @current" itself.
        // The first line is the database, which also covers raw SQL and IgnoreQueryFilters().
        modelBuilder.Entity<Subscription>().HasQueryFilter(s => s.TenantId == CurrentTenantId);
        modelBuilder.Entity<CommerceStore>().HasQueryFilter(s => s.TenantId == CurrentTenantId);
        modelBuilder.Entity<InboxEvent>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<CommerceOrder>().HasQueryFilter(o => o.TenantId == CurrentTenantId);
        modelBuilder.Entity<CommerceCustomer>().HasQueryFilter(c => c.TenantId == CurrentTenantId);
        modelBuilder.Entity<CommercePendingCapture>().HasQueryFilter(c => c.TenantId == CurrentTenantId);
        modelBuilder.Entity<CommissionEntry>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<TenantNotificationSettings>().HasQueryFilter(s => s.TenantId == CurrentTenantId);
    }
}
