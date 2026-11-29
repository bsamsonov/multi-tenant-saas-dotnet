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
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var reconciler = scope.ServiceProvider.GetRequiredService<ISiteReconciler>();
                await reconciler.ReconcileAsync(tenantId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                LogTenantResyncFailed(logger, exception, tenantId);
            }
        }
    }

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

    [LoggerMessage(Level = LogLevel.Error, Message = "Startup website resync failed for tenant {TenantId}; continuing with remaining tenants.")]
    private static partial void LogTenantResyncFailed(ILogger logger, Exception exception, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup website resync attempt {Attempt} failed; retrying in {Delay}.")]
    private static partial void LogStartupResyncRetrying(ILogger logger, Exception exception, int attempt, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Startup website resync failed after {Attempts} attempts; giving up until events or the next startup reconcile.")]
    private static partial void LogStartupResyncGaveUp(ILogger logger, Exception exception, int attempts);
}
