using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.MigrationService;

/// <summary>
/// Registers configured tenant commerce stores in the control plane after migrations and seeding.
/// Provisioning stores dynamically for tenants created via self-service signup (the <c>tenant.created</c> consumer)
/// is not part of this step: such tenants have no <c>commerce_stores</c> row and receive 404 from the store proxy.
/// </summary>
internal sealed partial class CommerceStoreRegistrar(
    ICommerceStoreAdmin admin,
    IOptions<CommerceRegistrationOptions> options,
    TimeProvider time,
    ILogger<CommerceStoreRegistrar> logger)
{
    public async Task RegisterAsync(PlatformDbContext db, CancellationToken cancellationToken)
    {
        var stores = options.Value.Stores;
        if (stores.Count == 0)
        {
            LogNoStoresConfigured(logger);
            return;
        }

        foreach (var (slug, store) in stores.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(slug) || store is null || !store.TryGetValidUri(out var storeUri) || !store.IsValid)
            {
                throw new InvalidOperationException(
                    $"Commerce store configuration for tenant '{slug}' is invalid: an absolute http/https Url, AdminEmail and AdminPassword are required.");
            }

            var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Slug == slug, cancellationToken);
            if (tenant is null)
            {
                throw new InvalidOperationException(
                    $"Cannot register commerce store: tenant '{slug}' was not found in the control plane.");
            }

            var publishableKey = await admin.GetPublishableKeyAsync(slug, store, cancellationToken);
            var normalizedUrl = storeUri!.AbsoluteUri.TrimEnd('/');
            var now = time.GetUtcNow();

            // Written directly on the migration service's owner connection (same mechanism as DevDataSeeder).
            // IgnoreQueryFilters is required because this DbContext has no request tenant.
            var existing = await db.CommerceStores
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(s => s.TenantId == tenant.Id, cancellationToken);

            if (existing is null)
            {
                db.CommerceStores.Add(new CommerceStore
                {
                    TenantId = tenant.Id,
                    Url = normalizedUrl,
                    PublishableKey = publishableKey,
                    RegisteredAt = now,
                    UpdatedAt = now,
                });
            }
            else
            {
                existing.Url = normalizedUrl;
                existing.PublishableKey = publishableKey;
                existing.UpdatedAt = now;
            }

            await db.SaveChangesAsync(cancellationToken);
            LogStoreRegistered(logger, slug, normalizedUrl);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "No commerce stores configured to register")]
    private static partial void LogNoStoresConfigured(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered commerce store for tenant {Tenant} at {Url}")]
    private static partial void LogStoreRegistered(ILogger logger, string tenant, string url);
}
