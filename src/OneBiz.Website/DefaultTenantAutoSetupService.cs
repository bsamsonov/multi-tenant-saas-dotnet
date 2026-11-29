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
/// Retries transient failures with exponential backoff while the host runs and exits without modifying
/// shell settings once Default is <see cref="OrchardCore.Environment.Shell.Models.TenantState.Running"/>.
/// </summary>
internal sealed partial class DefaultTenantAutoSetupService : BackgroundService
{
    internal static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);

    private readonly IShellHost _shellHost;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly ILogger<DefaultTenantAutoSetupService> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<ShellSettings, Func<IServiceProvider, Task<AttemptOutcome>>, Task<AttemptOutcome>>? _runInScopeAsync;

    [ActivatorUtilitiesConstructor]
    public DefaultTenantAutoSetupService(
        IShellHost shellHost,
        IHostApplicationLifetime applicationLifetime,
        ILogger<DefaultTenantAutoSetupService> logger)
        : this(shellHost, applicationLifetime, logger, static (delay, ct) => Task.Delay(delay, ct), runInScopeAsync: null)
    {
    }

    internal DefaultTenantAutoSetupService(
        IShellHost shellHost,
        IHostApplicationLifetime applicationLifetime,
        ILogger<DefaultTenantAutoSetupService> logger,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        Func<ShellSettings, Func<IServiceProvider, Task<AttemptOutcome>>, Task<AttemptOutcome>>? runInScopeAsync = null)
    {
        _shellHost = shellHost;
        _applicationLifetime = applicationLifetime;
        _logger = logger;
        _delayAsync = delayAsync;
        _runInScopeAsync = runInScopeAsync;
    }

    internal Task RunAsync(CancellationToken stoppingToken) => ExecuteAsync(stoppingToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await WaitForApplicationStartedAsync(stoppingToken))
        {
            return;
        }

        var delay = InitialRetryDelay;
        var attempt = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            attempt++;
            AttemptOutcome outcome;
            try
            {
                outcome = await ExecuteAttemptAsync(attempt);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host is shutting down.
                return;
            }
            catch (Exception exception)
            {
                LogAutoSetupException(_logger, exception);
                outcome = AttemptOutcome.TransientFailure;
            }

            if (outcome is AttemptOutcome.Succeeded or AttemptOutcome.PermanentFailure)
            {
                return;
            }

            LogRetryScheduled(_logger, attempt, delay.TotalSeconds);
            try
            {
                await _delayAsync(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host is shutting down.
                return;
            }

            delay = NextRetryDelay(delay);
        }
    }

    private async Task<AttemptOutcome> ExecuteAttemptAsync(int attempt)
    {
        await _shellHost.InitializeAsync();

        if (!_shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var defaultSettings))
        {
            LogDefaultSettingsMissing(_logger);
            return AttemptOutcome.PermanentFailure;
        }

        if (defaultSettings.IsRunning())
        {
            return AttemptOutcome.Succeeded;
        }

        if (attempt > 1)
        {
            await _shellHost.ReloadShellContextAsync(defaultSettings);
            if (!_shellHost.TryGetSettings(ShellSettings.DefaultShellName, out defaultSettings))
            {
                LogDefaultSettingsMissing(_logger);
                return AttemptOutcome.PermanentFailure;
            }

            if (defaultSettings.IsRunning())
            {
                return AttemptOutcome.Succeeded;
            }
        }

        if (!defaultSettings.IsUninitialized())
        {
            LogDefaultTenantUnexpectedState(_logger, defaultSettings.State.ToString());
            return defaultSettings.IsInitializing()
                ? AttemptOutcome.TransientFailure
                : AttemptOutcome.PermanentFailure;
        }

        return await RunInShellScopeAsync(defaultSettings, async serviceProvider =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<AutoSetupOptions>>().Value;
            var tenantOptions = options.Tenants.FirstOrDefault(t => t.IsDefault);
            if (tenantOptions is null)
            {
                LogDefaultAutoSetupOptionsMissing(_logger);
                return AttemptOutcome.PermanentFailure;
            }

            var distributedLock = serviceProvider.GetRequiredService<IDistributedLock>();
            var (locker, isLocked) = await distributedLock.TryAcquireAutoSetupLockAsync(options.LockOptions);
            if (!isLocked)
            {
                LogLockFailed(_logger, tenantOptions.ShellName);
                return AttemptOutcome.TransientFailure;
            }

            await using var _ = locker;

            var shellSettingsManager = serviceProvider.GetRequiredService<IShellSettingsManager>();
            using var loadedSettings = (await shellSettingsManager.LoadSettingsAsync(defaultSettings.Name)).AsDisposable();
            if (!loadedSettings.IsUninitialized())
            {
                await _shellHost.ReloadShellContextAsync(defaultSettings);
                if (loadedSettings.IsRunning())
                {
                    return AttemptOutcome.Succeeded;
                }

                LogDefaultTenantUnexpectedState(_logger, loadedSettings.State.ToString());
                return loadedSettings.IsInitializing()
                    ? AttemptOutcome.TransientFailure
                    : AttemptOutcome.PermanentFailure;
            }

            // SetupService stores RecipeEnvironmentFeature on HttpContext.Features; provide an async-local
            // HttpContext because startup runs outside an HTTP request.
            var httpContextAccessor = serviceProvider.GetRequiredService<IHttpContextAccessor>();
            var previousHttpContext = httpContextAccessor.HttpContext;
            httpContextAccessor.HttpContext = new DefaultHttpContext
            {
                RequestServices = serviceProvider,
            };
            try
            {
                var autoSetupService = serviceProvider.GetRequiredService<IAutoSetupService>();
                var (setupContext, isSuccess) = await autoSetupService.SetupTenantAsync(tenantOptions, defaultSettings);
                if (!isSuccess)
                {
                    var errorSummary = string.Join("; ", setupContext.Errors.Select(e => $"{e.Key}: {e.Value}"));
                    LogAutoSetupFailed(_logger, errorSummary);
                    return AttemptOutcome.TransientFailure;
                }

                return AttemptOutcome.Succeeded;
            }
            finally
            {
                httpContextAccessor.HttpContext = previousHttpContext;
            }
        });
    }

    private async Task<AttemptOutcome> RunInShellScopeAsync(
        ShellSettings defaultSettings,
        Func<IServiceProvider, Task<AttemptOutcome>> action)
    {
        if (_runInScopeAsync is not null)
        {
            return await _runInScopeAsync(defaultSettings, action);
        }

        var shellScope = await _shellHost.GetScopeAsync(defaultSettings);
        var outcome = AttemptOutcome.TransientFailure;
        await shellScope.UsingAsync(async scope =>
        {
            outcome = await action(scope.ServiceProvider);
        });
        return outcome;
    }

    private static TimeSpan NextRetryDelay(TimeSpan current)
    {
        var doubled = TimeSpan.FromTicks(current.Ticks * 2);
        return doubled > MaxRetryDelay ? MaxRetryDelay : doubled;
    }

    private async Task<bool> WaitForApplicationStartedAsync(CancellationToken stoppingToken)
    {
        if (_applicationLifetime.ApplicationStarted.IsCancellationRequested)
        {
            return !stoppingToken.IsCancellationRequested;
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var startedRegistration = _applicationLifetime.ApplicationStarted.Register(() => started.TrySetResult());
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

    internal enum AttemptOutcome
    {
        Succeeded,
        TransientFailure,
        PermanentFailure,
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup auto-setup attempt {Attempt} failed; retrying in {DelaySeconds} seconds.")]
    private static partial void LogRetryScheduled(ILogger logger, int attempt, double delaySeconds);
}
