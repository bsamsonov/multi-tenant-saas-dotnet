using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrchardCore.AutoSetup.Options;
using OrchardCore.AutoSetup.Services;
using OrchardCore.Environment.Shell;
using OrchardCore.Environment.Shell.Builders;
using OrchardCore.Environment.Shell.Descriptor.Models;
using OrchardCore.Environment.Shell.Events;
using OrchardCore.Environment.Shell.Models;
using OrchardCore.Environment.Shell.Scope;
using OrchardCore.Locking;
using OrchardCore.Locking.Distributed;
using OrchardCore.Setup.Services;

namespace OneBiz.Website.Tests;

public sealed class DefaultTenantAutoSetupServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RetriesWithExponentialBackoffAndSucceedsAfterTwoTransientFailures()
    {
        var shellSettings = new ShellSettings { Name = ShellSettings.DefaultShellName, State = TenantState.Uninitialized };
        var shellHost = new FakeShellHost(shellSettings);
        var autoSetup = new FakeAutoSetupService((attempt, _, settings) => attempt switch
        {
            1 => throw new InvalidOperationException("Transient PostgreSQL outage."),
            2 => Task.FromResult((new SetupContext { Errors = { ["DatabaseConnectionString"] = "Connection refused" } }, false)),
            _ => MarkRunningAndSucceed(settings),
        });
        var logger = new RecordingLogger<DefaultTenantAutoSetupService>();
        var delays = new List<TimeSpan>();

        var service = CreateService(
            shellHost,
            autoSetup,
            CreateDefaultAutoSetupOptions(),
            logger,
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        await service.RunAsync(Ct);

        Assert.Equal(3, autoSetup.Calls);
        Assert.Equal(2, shellHost.ReloadCalls);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], delays);
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Error));
        Assert.Equal(TenantState.Running, shellSettings.State);
    }

    [Fact]
    public async Task StopsWithoutRetryingWhenDefaultAutoSetupConfigIsMissing()
    {
        var shellSettings = new ShellSettings { Name = ShellSettings.DefaultShellName, State = TenantState.Uninitialized };
        var shellHost = new FakeShellHost(shellSettings);
        var autoSetup = new FakeAutoSetupService((_, _, _) => throw new InvalidOperationException("Should not run."));
        var logger = new RecordingLogger<DefaultTenantAutoSetupService>();
        var delays = new List<TimeSpan>();

        var service = CreateService(
            shellHost,
            autoSetup,
            new AutoSetupOptions { Tenants = [] },
            logger,
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        await service.RunAsync(Ct);

        Assert.Equal(0, autoSetup.Calls);
        Assert.Equal(0, shellHost.ReloadCalls);
        Assert.Empty(delays);
        var error = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("OrchardCore_AutoSetup:Tenants", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopsImmediatelyWhenReloadedDefaultTenantIsAlreadyRunning()
    {
        var shellSettings = new ShellSettings { Name = ShellSettings.DefaultShellName, State = TenantState.Uninitialized };
        var shellHost = new FakeShellHost(shellSettings, onReload: settings => settings.State = TenantState.Running);
        var autoSetup = new FakeAutoSetupService((_, _, _) =>
            throw new InvalidOperationException("Transient failure before another reload observed Running."));
        var logger = new RecordingLogger<DefaultTenantAutoSetupService>();
        var delays = new List<TimeSpan>();

        var service = CreateService(
            shellHost,
            autoSetup,
            CreateDefaultAutoSetupOptions(),
            logger,
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        await service.RunAsync(Ct);

        Assert.Equal(1, autoSetup.Calls);
        Assert.Equal(1, shellHost.ReloadCalls);
        Assert.Equal([TimeSpan.FromSeconds(2)], delays);
    }

    [Fact]
    public async Task CapsExponentialBackoffAtSixtySecondsAndStopsOnCancellation()
    {
        var shellSettings = new ShellSettings { Name = ShellSettings.DefaultShellName, State = TenantState.Uninitialized };
        var shellHost = new FakeShellHost(shellSettings);
        var autoSetup = new FakeAutoSetupService((_, _, _) =>
            throw new InvalidOperationException("Database still unavailable."));
        var logger = new RecordingLogger<DefaultTenantAutoSetupService>();
        var delays = new List<TimeSpan>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var service = CreateService(
            shellHost,
            autoSetup,
            CreateDefaultAutoSetupOptions(),
            logger,
            (delay, ct) =>
            {
                delays.Add(delay);
                if (delays.Count == 7)
                {
                    cts.Cancel();
                    return Task.FromCanceled(cts.Token);
                }

                return Task.CompletedTask;
            });

        await service.RunAsync(cts.Token);

        Assert.Equal(7, autoSetup.Calls);
        Assert.Equal(
            [
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(4),
                TimeSpan.FromSeconds(8),
                TimeSpan.FromSeconds(16),
                TimeSpan.FromSeconds(32),
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60),
            ],
            delays);
        Assert.Equal(7, logger.Entries.Count(e => e.Level == LogLevel.Error));
    }

    private static Task<(SetupContext, bool)> MarkRunningAndSucceed(ShellSettings settings)
    {
        settings.State = TenantState.Running;
        return Task.FromResult((new SetupContext(), true));
    }

    private static AutoSetupOptions CreateDefaultAutoSetupOptions() => new()
    {
        Tenants =
        [
            new TenantSetupOptions
            {
                ShellName = ShellSettings.DefaultShellName,
                SiteName = "OneBiz Website Host",
                AdminUsername = "host-admin",
                AdminEmail = "host-admin@onebiz.test",
                RecipeName = "SaaS",
                RequestUrlPrefix = "host",
            },
        ],
    };

    private static DefaultTenantAutoSetupService CreateService(
        FakeShellHost shellHost,
        IAutoSetupService autoSetup,
        AutoSetupOptions options,
        ILogger<DefaultTenantAutoSetupService> logger,
        Func<TimeSpan, CancellationToken, Task> delayAsync)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(options));
        services.AddSingleton<IDistributedLock>(new FakeDistributedLock());
        services.AddSingleton<IShellSettingsManager>(new FakeShellSettingsManager(shellHost));
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor());
        services.AddSingleton(autoSetup);
        var provider = services.BuildServiceProvider();

        return new DefaultTenantAutoSetupService(
            shellHost,
            new StartedHostApplicationLifetime(),
            logger,
            delayAsync,
            (_, action) => action(provider));
    }

    private sealed class StartedHostApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted { get; } = new(canceled: true);
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class FakeShellHost(ShellSettings? defaultSettings, Action<ShellSettings>? onReload = null) : IShellHost
    {
        public int ReloadCalls { get; private set; }

        public ShellSettings? CurrentSettings => defaultSettings;

        public bool TryGetSettings(string name, out ShellSettings settings)
        {
            if (name == ShellSettings.DefaultShellName && defaultSettings is not null)
            {
                settings = defaultSettings;
                return true;
            }

            settings = null!;
            return false;
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task ReloadShellContextAsync(ShellSettings settings, bool eventSource = true)
        {
            ReloadCalls++;
            onReload?.Invoke(settings);
            return Task.CompletedTask;
        }

        public ShellsEvent LoadingAsync { get; set; } = () => Task.CompletedTask;
        public ShellEvent ReleasingAsync { get; set; } = _ => Task.CompletedTask;
        public ShellEvent ReloadingAsync { get; set; } = _ => Task.CompletedTask;
        public ShellEvent RemovingAsync { get; set; } = _ => Task.CompletedTask;
        public Task ChangedAsync(ShellDescriptor descriptor, ShellSettings settings) => throw new NotSupportedException();
        public Task<ShellContext> GetOrCreateShellContextAsync(ShellSettings settings) => throw new NotSupportedException();
        public Task<ShellScope> GetScopeAsync(ShellSettings settings) => throw new NotSupportedException();
        public Task UpdateShellSettingsAsync(ShellSettings settings) => throw new NotSupportedException();
        public Task ReleaseShellContextAsync(ShellSettings settings, bool eventSource = true) => throw new NotSupportedException();
        public IEnumerable<ShellContext> ListShellContexts() => throw new NotSupportedException();
        public bool TryGetShellContext(string name, out ShellContext shellContext) => throw new NotSupportedException();
        public IEnumerable<ShellSettings> GetAllSettings() => throw new NotSupportedException();
        public Task RemoveShellSettingsAsync(ShellSettings settings) => throw new NotSupportedException();
        public Task RemoveShellContextAsync(ShellSettings settings, bool eventSource = true) => throw new NotSupportedException();
    }

    private sealed class FakeAutoSetupService(Func<int, TenantSetupOptions, ShellSettings, Task<(SetupContext, bool)>> handler)
        : IAutoSetupService
    {
        public int Calls { get; private set; }

        public Task<(SetupContext, bool)> SetupTenantAsync(TenantSetupOptions setupOptions, ShellSettings shellSettings)
        {
            Calls++;
            return handler(Calls, setupOptions, shellSettings);
        }

        public Task<ShellSettings> CreateTenantSettingsAsync(TenantSetupOptions setupOptions) =>
            throw new NotSupportedException();

        public Task<SetupContext> GetSetupContextAsync(TenantSetupOptions setupOptions, ShellSettings shellSettings) =>
            throw new NotSupportedException();
    }

    private sealed class FakeDistributedLock : IDistributedLock
    {
        public Task<(ILocker locker, bool locked)> TryAcquireLockAsync(string key, TimeSpan timeout, TimeSpan? expiration = null) =>
            Task.FromResult<(ILocker, bool)>((new NoopLocker(), true));

        public Task<ILocker> AcquireLockAsync(string key, TimeSpan? expiration = null) =>
            Task.FromResult<ILocker>(new NoopLocker());

        public Task<bool> IsLockAcquiredAsync(string key) =>
            Task.FromResult(false);

        private sealed class NoopLocker : ILocker
        {
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeShellSettingsManager(FakeShellHost shellHost) : IShellSettingsManager
    {
        public ShellSettings CreateDefaultSettings() => throw new NotSupportedException();

        public Task<IEnumerable<ShellSettings>> LoadSettingsAsync() => throw new NotSupportedException();

        public Task<ShellSettings> LoadSettingsAsync(string tenant)
        {
            var current = shellHost.CurrentSettings ?? throw new InvalidOperationException("Default settings missing.");
            return Task.FromResult(new ShellSettings { Name = current.Name, State = current.State });
        }

        public Task<IEnumerable<string>> LoadSettingsNamesAsync() => throw new NotSupportedException();

        public Task RemoveSettingsAsync(ShellSettings settings) => throw new NotSupportedException();

        public Task SaveSettingsAsync(ShellSettings settings) => throw new NotSupportedException();
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NoopScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));

        private sealed class NoopScope : IDisposable
        {
            public static readonly NoopScope Instance = new();
            public void Dispose() { }
        }
    }
}
