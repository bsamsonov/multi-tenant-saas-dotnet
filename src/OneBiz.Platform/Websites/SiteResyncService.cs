using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OneBiz.Platform.Data;

namespace OneBiz.Platform.Websites;

/// <summary>
/// Reconciles every platform tenant website once after startup so seeded tenants get their site and any
/// events missed while the platform or website host was unavailable heal automatically.
/// </summary>
internal sealed partial class SiteResyncService(
    IServiceScopeFactory scopeFactory,
    IOptions<WebsiteProvisionerOptions> options,
    IHostApplicationLifetime applicationLifetime,
    TimeProvider timeProvider,
    ILogger<SiteResyncService> logger) : BackgroundService
{
    internal static readonly TimeSpan[] DefaultRetryDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(60),
    ];

    internal IReadOnlyList<TimeSpan> RetryDelays { get; set; } = DefaultRetryDelays;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.ResyncOnStartup)
        {
            return;
        }

        if (!await WaitForApplicationStartedAsync(stoppingToken))
        {
            return;
        }

        var delays = RetryDelays;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ResyncAllAsync(stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (attempt > delays.Count)
                {
                    LogStartupResyncGaveUp(logger, exception, attempt);
                    return;
                }

                var delay = delays[attempt - 1];
                LogStartupResyncRetrying(logger, exception, attempt, delay);
                try
                {
                    await Task.Delay(delay, timeProvider, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }

    internal async Task ResyncAllAsync(CancellationToken cancellationToken)
    {
        List<Guid> tenantIds;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            tenantIds = await db.Tenants
                .AsNoTracking()
                .OrderBy(t => t.CreatedAt)
                .Select(t => t.Id)
                .ToListAsync(cancellationToken);
        }

        foreach (var tenantId in tenantIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ResyncTenantAsync(tenantId, cancellationToken);
        }
    }

    /// <summary>
    /// Keycloak imports the realm file on every start and the sites client loses its site URIs, so a tenant skipped after a
    /// transient failure (Keycloak or the website host still starting) would have no working admin sign-in until another event.
    /// Retries it with exponential backoff; the reconcile takes its lock per attempt, so no lock is held while waiting.
    /// After the last attempt the failure is logged and the next tenant goes on.
    /// </summary>
    private async Task ResyncTenantAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var attempts = Math.Max(1, options.Value.ResyncTenantAttempts);
        var delay = ClampDelay(options.Value.ResyncTenantRetryDelay);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var reconciler = scope.ServiceProvider.GetRequiredService<ISiteReconciler>();
                await reconciler.ReconcileAsync(tenantId, cancellationToken);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (attempt >= attempts || !SiteProvisioningHandlers.IsTransient(exception))
                {
                    LogTenantResyncFailed(logger, exception, tenantId);
                    return;
                }

                LogTenantResyncRetrying(logger, exception, tenantId, attempt, delay);
            }

            await Task.Delay(delay, timeProvider, cancellationToken);
            delay = ClampDelay(delay + delay);
        }
    }

    /// <summary>Clamps a retry delay to [0, <see cref="WebsiteProvisionerOptions.MaxResyncTenantRetryDelay"/>] so doubling can never overflow or go negative.</summary>
    internal static TimeSpan ClampDelay(TimeSpan delay) =>
        delay < TimeSpan.Zero ? TimeSpan.Zero
        : delay > WebsiteProvisionerOptions.MaxResyncTenantRetryDelay ? WebsiteProvisionerOptions.MaxResyncTenantRetryDelay
        : delay;

    private async Task<bool> WaitForApplicationStartedAsync(CancellationToken stoppingToken)
    {
        if (applicationLifetime.ApplicationStarted.IsCancellationRequested)
        {
            return !stoppingToken.IsCancellationRequested;
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var startedRegistration = applicationLifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await using var stoppingRegistration = stoppingToken.Register(() => started.TrySetCanceled(stoppingToken));

        try
        {
            await started.Task;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Startup website resync failed for tenant {TenantId} (giving up on it); continuing with remaining tenants.")]
    private static partial void LogTenantResyncFailed(ILogger logger, Exception exception, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup website resync of tenant {TenantId} failed on attempt {Attempt}; retrying in {Delay}.")]
    private static partial void LogTenantResyncRetrying(ILogger logger, Exception exception, Guid tenantId, int attempt, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup website resync attempt {Attempt} failed; retrying in {Delay}.")]
    private static partial void LogStartupResyncRetrying(ILogger logger, Exception exception, int attempt, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Startup website resync failed after {Attempts} attempts; giving up until events or the next startup reconcile.")]
    private static partial void LogStartupResyncGaveUp(ILogger logger, Exception exception, int attempts);
}
