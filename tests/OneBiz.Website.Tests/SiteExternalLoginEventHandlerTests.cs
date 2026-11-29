using OneBiz.Website.Sso;
using OrchardCore.Users.Models;

namespace OneBiz.Website.Tests;

public sealed class SiteExternalLoginEventHandlerTests
{
    private const string DefaultAllowed = IdentityUserSettings.DefaultAllowedUserNameCharacters;

    [Fact]
    public async Task PlainPreferredUsernameIsKeptUnchanged()
    {
        var name = await SiteExternalLoginEventHandler.GenerateUserNameAsync(
            preferredUsername: "alice",
            subject: "11111111-1111-4111-8111-111111111111",
            allowedCharacters: DefaultAllowed,
            isTakenAsync: _ => Task.FromResult(false));

        Assert.Equal("alice", name);
    }

    [Fact]
    public async Task DisallowedCharactersAreStripped()
    {
        var name = await SiteExternalLoginEventHandler.GenerateUserNameAsync(
            preferredUsername: "alice @bakery/one!",
            subject: "11111111-1111-4111-8111-111111111111",
            allowedCharacters: DefaultAllowed,
            isTakenAsync: _ => Task.FromResult(false));

        Assert.Equal("alicebakeryone", name);
    }

    [Theory]
    [InlineData("site-admin")]
    [InlineData("Site-Admin")]
    public async Task LocalAdminCollisionAppendsShortSubHash(string preferredUsername)
    {
        const string subject = "11111111-1111-4111-8111-111111111111";
        var expectedSuffix = SiteExternalLoginEventHandler.ShortSubjectHash(subject);

        var name = await SiteExternalLoginEventHandler.GenerateUserNameAsync(
            preferredUsername: preferredUsername,
            subject: subject,
            allowedCharacters: DefaultAllowed,
            isTakenAsync: _ => Task.FromResult(false));

        Assert.Equal($"{preferredUsername}-{expectedSuffix}", name);
        Assert.Matches("^[A-Za-z-]+-[0-9a-f]{6}$", name);
    }

    [Fact]
    public async Task TakenUserNameAppendsShortSubHash()
    {
        const string subject = "22222222-2222-4222-8222-222222222222";
        var expectedSuffix = SiteExternalLoginEventHandler.ShortSubjectHash(subject);

        var name = await SiteExternalLoginEventHandler.GenerateUserNameAsync(
            preferredUsername: "alice",
            subject: subject,
            allowedCharacters: DefaultAllowed,
            isTakenAsync: candidate => Task.FromResult(string.Equals(candidate, "alice", StringComparison.OrdinalIgnoreCase)));

        Assert.Equal($"alice-{expectedSuffix}", name);
    }
}
