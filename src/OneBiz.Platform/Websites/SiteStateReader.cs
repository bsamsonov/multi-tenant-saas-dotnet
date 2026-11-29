using Microsoft.EntityFrameworkCore;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Tenancy;

namespace OneBiz.Platform.Websites;

public sealed record SiteDesiredState(string Slug, string Name, bool Enabled, SiteCommerce? Commerce);

public sealed record SiteCommerce(string StoreUrl, string PublishableKey);

internal interface ISiteStateReader
{
    Task<SiteDesiredState?> ReadAsync(Guid tenantId, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the current desired state for a tenant website from the control-plane database inside a fresh DI scope
/// with <see cref="TenantContext"/> set so PostgreSQL RLS and EF Core query filters both apply.
/// </summary>
internal sealed class SiteStateReader(IServiceScopeFactory scopeFactory) : ISiteStateReader
{
    public async Task<SiteDesiredState?> ReadAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var tenantContext = scope.ServiceProvider.GetRequiredService<TenantContext>();
        // Set TenantContext before PlatformDbContext opens a connection so TenantConnectionInterceptor
        // binds app.tenant_id for PostgreSQL RLS on subscriptions and commerce_stores.
        tenantContext.Set(tenantId.ToString("N"), tenantId);

        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var row = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new
            {
                t.Slug,
                t.Name,
                ActiveModules = t.Subscriptions
                    .Where(s => s.Status == SubscriptionStatus.Active)
                    .Select(s => s.Plan!.Modules)
                    .FirstOrDefault(),
                Commerce = t.CommerceStore == null
                    ? null
                    : new SiteCommerce(t.CommerceStore.Url, t.CommerceStore.PublishableKey),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        var enabled = row.ActiveModules is { } modules
            && modules.Contains(Modules.Website, StringComparer.Ordinal);
        return new SiteDesiredState(row.Slug, row.Name, enabled, row.Commerce);
    }
}
