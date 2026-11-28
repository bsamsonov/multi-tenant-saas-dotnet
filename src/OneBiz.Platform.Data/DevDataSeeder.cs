using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Data;

/// <summary>
/// Development data: the two tenants that exist as organizations in the local Keycloak realm.
/// Idempotent, safe to run on every start. Production tenants come from sign-up (provisioning, later step).
/// </summary>
public static class DevDataSeeder
{
    public static async Task SeedAsync(PlatformDbContext db, TimeProvider time, CancellationToken cancellationToken)
    {
        await AddTenantAsync(db, "bakery-a", "Bakery A", PlanCatalog.Free, ReleaseChannel.Canary, time, cancellationToken);
        await AddTenantAsync(db, "bakery-b", "Bakery B", PlanCatalog.Growth, ReleaseChannel.Stable, time, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task AddTenantAsync(
        PlatformDbContext db, string slug, string name, string plan, ReleaseChannel channel,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (await db.Tenants.AnyAsync(t => t.Slug == slug, cancellationToken))
        {
            return;
        }

        var now = time.GetUtcNow();
        var tenant = new Tenant { Slug = slug, Name = name, ReleaseChannel = channel, CreatedAt = now };
        tenant.Subscriptions.Add(new Subscription { PlanCode = plan, StartedAt = now });
        db.Tenants.Add(tenant);
    }
}
