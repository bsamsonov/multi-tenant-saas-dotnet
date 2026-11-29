namespace OneBiz.Platform.Websites;

public interface ISiteReconciler
{
    Task ReconcileAsync(Guid tenantId, CancellationToken cancellationToken);
}

internal sealed partial class SiteReconciler(
    SiteReconciliationLock reconciliationLock,
    ISiteStateReader stateReader,
    IWebsiteSites sites,
    ILogger<SiteReconciler> logger) : ISiteReconciler
{
    public async Task ReconcileAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var _ = await reconciliationLock.AcquireAsync(tenantId, cancellationToken);

        var desired = await stateReader.ReadAsync(tenantId, cancellationToken);
        if (desired is null)
        {
            LogUnknownTenant(logger, tenantId);
            return;
        }

        await sites.PutAsync(desired, cancellationToken);
        LogReconciled(logger, tenantId, desired.Slug, desired.Enabled);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping website reconciliation for unknown tenant {TenantId}.")]
    private static partial void LogUnknownTenant(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconciled website desired state for tenant {TenantId} ({Slug}, enabled={Enabled}).")]
    private static partial void LogReconciled(ILogger logger, Guid tenantId, string slug, bool enabled);
}
