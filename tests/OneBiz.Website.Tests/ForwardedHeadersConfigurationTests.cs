using System.Net;
using Microsoft.Extensions.Configuration;
using OneBiz.Website;

namespace OneBiz.Website.Tests;

public sealed class ForwardedHeadersConfigurationTests
{
    [Fact]
    public void KeepsLoopbackDefaultsAndAddsConfiguredProxiesAndNetworks()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ForwardedHeaders:KnownProxies:0"] = "10.0.0.5",
                ["ForwardedHeaders:KnownNetworks:0"] = "172.16.0.0/12",
                ["ForwardedHeaders:KnownNetworks:1"] = "fd00::/8",
            })
            .Build();

        var options = ForwardedHeadersConfiguration.Create(configuration);

        Assert.Contains(IPAddress.IPv6Loopback, options.KnownProxies);
        Assert.Contains(IPAddress.Parse("10.0.0.5"), options.KnownProxies);
        Assert.Contains(System.Net.IPNetwork.Parse("127.0.0.0/8"), options.KnownIPNetworks);
        Assert.Contains(System.Net.IPNetwork.Parse("172.16.0.0/12"), options.KnownIPNetworks);
        Assert.Contains(System.Net.IPNetwork.Parse("fd00::/8"), options.KnownIPNetworks);
    }
}
