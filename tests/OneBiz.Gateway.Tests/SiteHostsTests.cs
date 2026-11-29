using OneBiz.Contracts;

namespace OneBiz.Gateway.Tests;

public sealed class SiteHostsTests
{
    [Theory]
    [InlineData("bakery-a.dev.localhost", "dev.localhost", "bakery-a")]
    [InlineData("BAKERY-A.DEV.LOCALHOST", "dev.localhost", "bakery-a")]
    [InlineData("a1b.dev.localhost", "dev.localhost", "a1b")]
    [InlineData("shop.sites.example.com", "sites.example.com", "shop")]
    public void TryGetSlugReadsTheSingleLabelBelowTheDomain(string host, string domain, string expected)
    {
        Assert.True(SiteHosts.TryGetSlug(host, domain, out var slug));
        Assert.Equal(expected, slug);
    }

    [Theory]
    [InlineData("dev.localhost")]
    [InlineData(".dev.localhost")]
    [InlineData("x.bakery.dev.localhost")]
    [InlineData("host.dev.localhost")]
    [InlineData("ab.dev.localhost")]
    [InlineData("-ab.dev.localhost")]
    [InlineData("bakery--a.dev.localhost")]
    [InlineData("bakery.dev.localhost.evil.example")]
    [InlineData("evildev.localhost")]
    [InlineData("bakery.localhost")]
    [InlineData("")]
    public void TryGetSlugRejectsAnythingThatIsNoSiteHost(string host)
    {
        Assert.False(SiteHosts.TryGetSlug(host, "dev.localhost", out _));
    }

    [Theory]
    [InlineData("dev.localhost", true)]
    [InlineData("a.dev.localhost", true)]
    [InlineData("A.Dev.Localhost", true)]
    [InlineData("localhost", false)]
    [InlineData("evildev.localhost", false)]
    [InlineData("dev.localhost.evil", false)]
    public void IsInDomainMatchesTheDomainAndItsSubdomainsOnly(string host, bool expected)
    {
        Assert.Equal(expected, SiteHosts.IsInDomain(host, "dev.localhost"));
    }

    [Theory]
    [InlineData("dev.localhost", true)]
    [InlineData("localhost", true)]
    [InlineData("a-b.c1.example.com", true)]
    [InlineData("Dev.Localhost", false)]
    [InlineData("", false)]
    [InlineData("a..b", false)]
    [InlineData("-a.b", false)]
    [InlineData("a-.b", false)]
    [InlineData("a_b.c", false)]
    [InlineData("a.b:7010", false)]
    [InlineData("a b", false)]
    public void IsValidDomainAcceptsDnsLabelsOnly(string domain, bool expected)
    {
        Assert.Equal(expected, SiteHosts.IsValidDomain(domain));
    }

    [Fact]
    public void IsValidDomainRejectsLabelsOver63CharactersAndNamesLeavingNoRoomForTheSlug()
    {
        Assert.True(SiteHosts.IsValidDomain(new string('a', 63) + ".com"));
        Assert.False(SiteHosts.IsValidDomain(new string('a', 64) + ".com"));
        Assert.False(SiteHosts.IsValidDomain(string.Join('.', Enumerable.Repeat(new string('a', 30), 8))));
    }

    [Fact]
    public void NormalizeDomainDefaultsLowercasesAndRejects()
    {
        Assert.Equal("dev.localhost", SiteHosts.NormalizeDomain(null, "x"));
        Assert.Equal("dev.localhost", SiteHosts.NormalizeDomain("  ", "x"));
        Assert.Equal("a.b", SiteHosts.NormalizeDomain(" A.B ", "x"));
        var failure = Assert.Throws<InvalidOperationException>(() => SiteHosts.NormalizeDomain("a_b", "Some:Key"));
        Assert.Contains("Some:Key", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveSlugPrefersTheStoredSlugAndFallsBackToTheFormerPrefix()
    {
        Assert.Equal("bakery-a", SiteHosts.ResolveSlug("bakery-a", ""));
        Assert.Equal("bakery-a", SiteHosts.ResolveSlug("bakery-a", "other"));
        Assert.Equal("bakery-a", SiteHosts.ResolveSlug(null, "bakery-a"));
        Assert.Equal("bakery-a", SiteHosts.ResolveSlug("  ", "bakery-a"));
        Assert.Equal(string.Empty, SiteHosts.ResolveSlug(null, null));
    }

    [Fact]
    public void ExpandOriginTemplateSubstitutesAValidSlugOnly()
    {
        Assert.Equal(
            "https://bakery-a.dev.localhost:7010",
            SiteHosts.ExpandOriginTemplate("https://{slug}.dev.localhost:7010", "bakery-a"));
        Assert.Throws<ArgumentException>(() => SiteHosts.ExpandOriginTemplate("https://{slug}.dev.localhost:7010", "evil.com/x"));
    }
}
