using Microsoft.AspNetCore.Http;
using OrchardCore.Environment.Shell;

namespace OneBiz.Website;

/// <summary>
/// Decides whether a request may reach the Orchard shell that the running shell table matched.
/// </summary>
internal static class SiteShellAccess
{
    private static readonly char[] HostSeparators = [',', ';'];

    /// <summary>
    /// The Default shell is always served as matched. Any other shell is served only when it is running, bound to at least one
    /// host, and the request host is one of those hosts (case-insensitive, port ignored). A running shell matched only by its
    /// URL prefix (a site created before sites had their own host) is not served until its next provisioning PUT moves it to
    /// its host; otherwise two such sites would share one browser origin.
    /// </summary>
    public static bool IsServable(ShellSettings shell, HostString requestHost)
    {
        if (shell.IsDefaultShell())
        {
            return true;
        }

        if (!shell.IsRunning() || string.IsNullOrWhiteSpace(shell.RequestUrlHost))
        {
            return false;
        }

        var host = requestHost.Host;
        foreach (var candidate in shell.RequestUrlHost.Split(HostSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(HostWithoutPort(candidate), host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string HostWithoutPort(string authority) => new HostString(authority).Host;
}
