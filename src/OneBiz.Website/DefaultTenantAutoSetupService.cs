using Microsoft.Extensions.Options;
using OrchardCore.AutoSetup.Extensions;
using OrchardCore.AutoSetup.Options;
using OrchardCore.AutoSetup.Services;
using OrchardCore.Environment.Shell;
using OrchardCore.Locking.Distributed;

namespace OneBiz.Website;

/// <summary>
/// Bootstraps the host-only Default tenant automatically after startup using Orchard Core's AutoSetup
/// configuration so the host does not stay uninitialized until an HTTP request reaches <c>/host/</c>.
/// Idempotent across restarts: once Default is <see cref="OrchardCore.Environment.Shell.Models.TenantState.Running"/>,
/// it exits without modifying shell settings.
/// </summary>
internal sealed partial class DefaultTenantAutoSetupService(
    IShellHost shellHost,
    IHostApplicationLifetime applicationLifetime,
    ILogger<DefaultTenantAutoSetupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await WaitForApplicationStartedAsync(stoppingToken))
        {
            return;
        }

        try
        {
            await shellHost.InitializeAsync();

            if (!shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var defaultSettings))
            {
                LogDefaultSettingsMissing(logger);
                return;
            }

            if (defaultSettings.IsRunning())
            {
                return;
            }

            if (!defaultSettings.IsUninitialized())
            {
                LogDefaultTenantUnexpectedState(logger, defaultSettings.State.ToString());
                return;
            }

            var shellScope = await shellHost.GetScopeAsync(defaultSettings);
            await shellScope.UsingAsync(async scope =>
            {
                var options = scope.ServiceProvider.GetRequiredService<IOptions<AutoSetupOptions>>().Value;
                var tenantOptions = options.Tenants.FirstOrDefault(t => t.IsDefault);
                if (tenantOptions is null)
                {
                    LogDefaultAutoSetupOptionsMissing(logger);
                    return;
                }

                var distributedLock = scope.ServiceProvider.GetRequiredService<IDistributedLock>();
                var (locker, isLocked) = await distributedLock.TryAcquireAutoSetupLockAsync(options.LockOptions);
                if (!isLocked)
                {
                    LogLockFailed(logger, tenantOptions.ShellName);
                    return;
                }

                await using var _ = locker;

                var shellSettingsManager = scope.ServiceProvider.GetRequiredService<IShellSettingsManager>();
                using var loadedSettings = (await shellSettingsManager.LoadSettingsAsync(defaultSettings.Name)).AsDisposable();
                if (!loadedSettings.IsUninitialized())
                {
                    await shellHost.ReloadShellContextAsync(defaultSettings);
                    return;
                }

                // SetupService stores RecipeEnvironmentFeature on HttpContext.Features; provide an async-local
                // HttpContext because startup runs outside an HTTP request.
                var httpContextAccessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
                var previousHttpContext = httpContextAccessor.HttpContext;
                httpContextAccessor.HttpContext = new DefaultHttpContext
                {
                    RequestServices = scope.ServiceProvider,
                };
                try
                {
                    var autoSetupService = scope.ServiceProvider.GetRequiredService<IAutoSetupService>();
                    var (setupContext, isSuccess) = await autoSetupService.SetupTenantAsync(tenantOptions, defaultSettings);
                    if (!isSuccess)
                    {
                        var errorSummary = string.Join("; ", setupContext.Errors.Select(e => $"{e.Key}: {e.Value}"));
                        LogAutoSetupFailed(logger, errorSummary);
                    }
                }
                finally
                {
                    httpContextAccessor.HttpContext = previousHttpContext;
                }
            });
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is shutting down.
        }
        catch (Exception exception)
        {
            LogAutoSetupException(logger, exception);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Default Orchard Core shell settings were not found during startup auto-setup.")]
    private static partial void LogDefaultSettingsMissing(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping startup auto-setup because the Default tenant is in state {State}.")]
    private static partial void LogDefaultTenantUnexpectedState(ILogger logger, string state);

    [LoggerMessage(Level = LogLevel.Error, Message = "No Default tenant entry was found under OrchardCore:OrchardCore_AutoSetup:Tenants.")]
    private static partial void LogDefaultAutoSetupOptionsMissing(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to acquire the auto-setup lock for tenant {ShellName}.")]
    private static partial void LogLockFailed(ILogger logger, string shellName);

    [LoggerMessage(Level = LogLevel.Error, Message = "Startup auto-setup of the Default tenant failed: {Errors}")]
    private static partial void LogAutoSetupFailed(ILogger logger, string errors);

    [LoggerMessage(Level = LogLevel.Error, Message = "Startup auto-setup of the Default tenant threw an unexpected exception.")]
    private static partial void LogAutoSetupException(ILogger logger, Exception exception);
}
