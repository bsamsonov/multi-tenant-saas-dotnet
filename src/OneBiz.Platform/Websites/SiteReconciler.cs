using System.Diagnostics;
using OneBiz.ServiceDefaults;

namespace OneBiz.Platform.Websites;

public interface ISiteReconciler
{
    Task ReconcileAsync(Guid tenantId, CancellationToken cancellationToken);
}

internal sealed partial class SiteReconciler(
    SiteReconciliationLock reconciliationLock,
    ISiteStateReader stateReader,
    IWebsiteSites sites,
    ISiteSsoRegistry siteSso,
    ILogger<SiteReconciler> logger) : ISiteReconciler
{
    public async Task ReconcileAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var lease = await reconciliationLock.AcquireAsync(tenantId, cancellationToken);

        var desired = await stateReader.ReadAsync(tenantId, cancellationToken);
        if (desired is null)
        {
            LogUnknownTenant(logger, tenantId);
            return;
        }

        // The tenant comes from the registry row, not from the triggering message.
        TenantTelemetry.Tag(Activity.Current, tenantId, desired.Slug);

        if (desired.Enabled)
        {
            // Before the site goes (or stays) live, so its admin sign-in works from the first request. Registrations are
            // never removed: a disabled site keeps its URIs. Re-registering on every reconcile heals a realm re-import.
            await using (await lease.AcquireSitesClientAsync(cancellationToken))
            {
                await siteSso.EnsureRegisteredAsync(desired.Slug, cancellationToken);
            }
        }

        await sites.PutAsync(desired, cancellationToken);
        LogReconciled(logger, tenantId, desired.Slug, desired.Enabled);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping website reconciliation for unknown tenant {TenantId}.")]
    private static partial void LogUnknownTenant(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconciled website desired state for tenant {TenantId} ({Slug}, enabled={Enabled}).")]
    private static partial void LogReconciled(ILogger logger, Guid tenantId, string slug, bool enabled);
}
