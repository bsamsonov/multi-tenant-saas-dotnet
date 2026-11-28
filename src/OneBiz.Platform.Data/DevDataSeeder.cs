using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data;

/// <summary>
/// Development data: the two tenants that exist as organizations in the local Keycloak realm.
/// Idempotent, safe to run on every start. Production tenants come from sign-up (provisioning, later step).
/// </summary>
public static class DevDataSeeder
{
    private const string DefaultOwnerEmail = "alice@onebiz.test";

    public static async Task SeedAsync(PlatformDbContext db, TimeProvider time, CancellationToken cancellationToken)
    {
        await AddTenantAsync(db, "bakery-a", "Bakery A", PlanCatalog.Free, ReleaseChannel.Canary, DefaultOwnerEmail, time, cancellationToken);
        await AddTenantAsync(db, "bakery-b", "Bakery B", PlanCatalog.Growth, ReleaseChannel.Stable, DefaultOwnerEmail, time, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task AddTenantAsync(
        PlatformDbContext db, string slug, string name, string plan, ReleaseChannel channel,
        string notificationEmail, TimeProvider time, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var existing = await db.Tenants.SingleOrDefaultAsync(t => t.Slug == slug, cancellationToken);
        if (existing is not null)
        {
            // Backfill dev databases created before notification settings existed; an existing row is never overwritten.
            // The settings table has forced RLS; the seeder's connection bypasses RLS (as for subscriptions), so the lookup is by explicit tenant id.
            var hasSettings = await db.TenantNotificationSettings
                .IgnoreQueryFilters()
                .AnyAsync(s => s.TenantId == existing.Id, cancellationToken);
            if (!hasSettings)
            {
                db.TenantNotificationSettings.Add(new TenantNotificationSettings
                {
                    TenantId = existing.Id,
                    Email = notificationEmail,
                    UpdatedAt = now,
                });
            }

            return;
        }

        var tenant = new Tenant
        {
            Slug = slug,
            Name = name,
            ReleaseChannel = channel,
            CreatedAt = now,
        };
        tenant.Subscriptions.Add(new Subscription { PlanCode = plan, StartedAt = now });
        db.Tenants.Add(tenant);
        db.TenantNotificationSettings.Add(new TenantNotificationSettings
        {
            TenantId = tenant.Id,
            Email = notificationEmail,
            UpdatedAt = now,
        });
    }
}
