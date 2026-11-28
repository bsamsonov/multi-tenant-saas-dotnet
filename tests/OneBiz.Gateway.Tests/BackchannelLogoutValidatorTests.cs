using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.Tests;

public sealed class BackchannelLogoutValidatorTests
{
    private const string Issuer = "https://keycloak.test/realms/onebiz";
    private const string ClientId = "onebiz-gateway";

    private static readonly SymmetricSecurityKey Key = new(Encoding.UTF8.GetBytes("gateway-test-key-that-is-long-enough-for-hs256"));
    private static readonly SymmetricSecurityKey OtherKey = new(Encoding.UTF8.GetBytes("another-key-that-is-also-long-enough-for-hs256"));

    private static readonly TokenValidationParameters Parameters = new()
    {
        ValidIssuer = Issuer,
        ValidAudience = ClientId,
        IssuerSigningKey = Key,
        RequireExpirationTime = false,
    };

    [Fact]
    public async Task ValidLogoutTokenReturnsSid()
    {
        var sid = await BackchannelLogoutValidator.ValidateAsync(CreateToken(), Parameters);

        Assert.Equal("session-1", sid);
    }

    [Fact]
    public async Task TokenSignedWithAnotherKeyIsRejected() =>
        Assert.Null(await BackchannelLogoutValidator.ValidateAsync(CreateToken(signingKey: OtherKey), Parameters));

    [Fact]
    public async Task TokenForAnotherClientIsRejected() =>
        Assert.Null(await BackchannelLogoutValidator.ValidateAsync(CreateToken(audience: "other-client"), Parameters));

    [Fact]
    public async Task TokenWithoutLogoutEventIsRejected() =>
        Assert.Null(await BackchannelLogoutValidator.ValidateAsync(CreateToken(withEvent: false), Parameters));

    [Fact]
    public async Task TokenWithNonceIsRejected() =>
        Assert.Null(await BackchannelLogoutValidator.ValidateAsync(
            CreateToken(extra: new Dictionary<string, object> { ["nonce"] = "abc" }), Parameters));

    [Fact]
    public async Task TokenWithoutSidIsRejected() =>
        Assert.Null(await BackchannelLogoutValidator.ValidateAsync(CreateToken(sid: null), Parameters));

    private static string CreateToken(
        SymmetricSecurityKey? signingKey = null,
        string audience = ClientId,
        bool withEvent = true,
        string? sid = "session-1",
        Dictionary<string, object>? extra = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = "user-1", ["jti"] = Guid.NewGuid().ToString() };
        if (withEvent)
        {
            claims["events"] = new Dictionary<string, object> { [BackchannelLogoutValidator.LogoutEvent] = new Dictionary<string, object>() };
        }

        if (sid is not null)
        {
            claims["sid"] = sid;
        }

        foreach (var (name, value) in extra ?? [])
        {
            claims[name] = value;
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            IssuedAt = DateTime.UtcNow,
            Claims = claims,
            SigningCredentials = new SigningCredentials(signingKey ?? Key, SecurityAlgorithms.HmacSha256),
        });
    }
}
