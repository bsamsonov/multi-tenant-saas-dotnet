using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OneBiz.Website.Sso;

namespace OneBiz.Website.Tests;

public sealed class SiteSsoOptionsTests
{
    [Fact]
    public void DefaultSessionLifetimeIsThirtyMinutes()
    {
        var options = new SiteSsoOptions();

        Assert.Equal(TimeSpan.FromMinutes(30), options.SessionLifetime);
        options.Validate();
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:01:00")]
    public void NonPositiveSessionLifetimeFailsValidation(string configuredLifetime)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{SiteSsoOptions.SectionName}:SessionLifetime"] = configuredLifetime,
            })
            .Build();

        var bound = new SiteSsoOptions();
        config.GetSection(SiteSsoOptions.SectionName).Bind(bound);
        Assert.Throws<OptionsValidationException>(() => bound.Validate());

        var services = new ServiceCollection();
        services.AddOptions<SiteSsoOptions>()
            .Bind(config.GetSection(SiteSsoOptions.SectionName))
            .Validate(
                o => o.SessionLifetime > TimeSpan.Zero,
                $"{SiteSsoOptions.SectionName}:SessionLifetime must be greater than zero.");

        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<SiteSsoOptions>>().Value);
    }

    [Fact]
    public void PositiveSessionLifetimePassesValidation()
    {
        var options = new SiteSsoOptions
        {
            SessionLifetime = TimeSpan.FromSeconds(1),
        };

        options.Validate();
        Assert.Equal(TimeSpan.FromSeconds(1), options.SessionLifetime);
    }
}
