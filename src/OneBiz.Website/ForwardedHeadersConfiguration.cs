using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace OneBiz.Website;

/// <summary>
/// Builds <see cref="ForwardedHeadersOptions"/> keeping ASP.NET Core's loopback defaults
/// (<c>127.0.0.0/8</c> and <c>::1</c>) and adding optional trusted proxies/networks from configuration
/// for container deployments.
/// </summary>
internal static class ForwardedHeadersConfiguration
{
    public static ForwardedHeadersOptions Create(IConfiguration configuration)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor
                | ForwardedHeaders.XForwardedProto
                | ForwardedHeaders.XForwardedHost
                | ForwardedHeaders.XForwardedPrefix,
        };

        var section = configuration.GetSection("ForwardedHeaders");

        foreach (var proxy in section.GetSection("KnownProxies").Get<string[]>() ?? [])
        {
            if (!string.IsNullOrWhiteSpace(proxy))
            {
                options.KnownProxies.Add(IPAddress.Parse(proxy.Trim()));
            }
        }

        foreach (var network in section.GetSection("KnownNetworks").Get<string[]>() ?? [])
        {
            if (!string.IsNullOrWhiteSpace(network))
            {
                options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network.Trim()));
            }
        }

        return options;
    }
}
