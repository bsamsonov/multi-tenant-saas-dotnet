using Microsoft.Extensions.Diagnostics.HealthChecks;
using OrchardCore.Environment.Shell;
using OrchardCore.Environment.Shell.Builders;
using OrchardCore.Environment.Shell.Descriptor.Models;
using OrchardCore.Environment.Shell.Events;
using OrchardCore.Environment.Shell.Models;
using OrchardCore.Environment.Shell.Scope;

namespace OneBiz.Website.Tests;

public sealed class DefaultTenantHealthCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(TenantState.Uninitialized)]
    [InlineData(TenantState.Initializing)]
    [InlineData(TenantState.Disabled)]
    [InlineData(TenantState.Invalid)]
    public async Task ReportsUnhealthyUntilDefaultTenantIsRunning(TenantState state)
    {
        var settings = new ShellSettings { Name = ShellSettings.DefaultShellName, State = state };
        var check = new DefaultTenantHealthCheck(new StubShellHost(settings));

        var result = await check.CheckHealthAsync(new HealthCheckContext(), Ct);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task ReportsUnhealthyWhenDefaultTenantSettingsAreMissing()
    {
        var check = new DefaultTenantHealthCheck(new StubShellHost(null));

        var result = await check.CheckHealthAsync(new HealthCheckContext(), Ct);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task ReportsHealthyWhenDefaultTenantIsRunning()
    {
        var settings = new ShellSettings { Name = ShellSettings.DefaultShellName, State = TenantState.Running };
        var check = new DefaultTenantHealthCheck(new StubShellHost(settings));

        var result = await check.CheckHealthAsync(new HealthCheckContext(), Ct);

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    private sealed class StubShellHost(ShellSettings? defaultSettings) : IShellHost
    {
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

        public ShellsEvent LoadingAsync { get; set; } = () => Task.CompletedTask;
        public ShellEvent ReleasingAsync { get; set; } = _ => Task.CompletedTask;
        public ShellEvent ReloadingAsync { get; set; } = _ => Task.CompletedTask;
        public ShellEvent RemovingAsync { get; set; } = _ => Task.CompletedTask;
        public Task ChangedAsync(ShellDescriptor descriptor, ShellSettings settings) => throw new NotSupportedException();
        public Task InitializeAsync() => Task.CompletedTask;
        public Task<ShellContext> GetOrCreateShellContextAsync(ShellSettings settings) => throw new NotSupportedException();
        public Task<ShellScope> GetScopeAsync(ShellSettings settings) => throw new NotSupportedException();
        public Task UpdateShellSettingsAsync(ShellSettings settings) => throw new NotSupportedException();
        public Task ReloadShellContextAsync(ShellSettings settings, bool eventSource = true) => throw new NotSupportedException();
        public Task ReleaseShellContextAsync(ShellSettings settings, bool eventSource = true) => throw new NotSupportedException();
        public IEnumerable<ShellContext> ListShellContexts() => throw new NotSupportedException();
        public bool TryGetShellContext(string name, out ShellContext shellContext) => throw new NotSupportedException();
        public IEnumerable<ShellSettings> GetAllSettings() => throw new NotSupportedException();
        public Task RemoveShellSettingsAsync(ShellSettings settings) => throw new NotSupportedException();
        public Task RemoveShellContextAsync(ShellSettings settings, bool eventSource = true) => throw new NotSupportedException();
    }
}
