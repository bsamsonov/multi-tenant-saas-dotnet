using Microsoft.Extensions.Diagnostics.HealthChecks;
using OrchardCore.Environment.Shell;

namespace OneBiz.Website;

/// <summary>
/// Readiness check for the Orchard Core host: reports Healthy only once the Default tenant is <c>Running</c>.
/// Registered without the <c>live</c> tag so it gates <c>/health</c> (and Aspire <c>WaitFor</c>) without failing <c>/alive</c>.
/// </summary>
internal sealed class DefaultTenantHealthCheck(IShellHost shellHost) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var settings) && settings.IsRunning())
        {
            return Task.FromResult(HealthCheckResult.Healthy());
        }

        var state = settings?.State.ToString() ?? "Unknown";
        return Task.FromResult(HealthCheckResult.Unhealthy($"Default tenant is not running (state: {state})."));
    }
}
