using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace OneBiz.Gateway.Auth;

/// <summary>
/// Validates an OpenID Connect Back-Channel Logout token (spec section 2.6):
/// signed by our issuer, addressed to our client, carries the back-channel logout event,
/// carries a sid, and has no nonce (so an ID token cannot be replayed as a logout token).
/// </summary>
internal sealed class BackchannelLogoutValidator(IOptionsMonitor<OpenIdConnectOptions> oidcOptions)
{
    public const string LogoutEvent = "http://schemas.openid.net/event/backchannel-logout";

    private static readonly JsonWebTokenHandler Handler = new();

    /// <summary>Returns the Keycloak session id to log out, or null if the token is not a valid logout token.</summary>
    public async Task<string?> ValidateAsync(string logoutToken, CancellationToken cancellationToken)
    {
        var options = oidcOptions.Get(OpenIdConnectDefaults.AuthenticationScheme);
        var configuration = await options.ConfigurationManager!.GetConfigurationAsync(cancellationToken);

        return await ValidateAsync(logoutToken, new TokenValidationParameters
        {
            ValidIssuer = configuration.Issuer,
            ValidAudience = options.ClientId,
            IssuerSigningKeys = configuration.SigningKeys,
            RequireExpirationTime = false,
        });
    }

    internal static async Task<string?> ValidateAsync(string logoutToken, TokenValidationParameters parameters)
    {
        var result = await Handler.ValidateTokenAsync(logoutToken, parameters);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken token)
        {
            return null;
        }

        if (token.TryGetPayloadValue<object>("nonce", out _))
        {
            return null;
        }

        if (!token.TryGetPayloadValue<JsonElement>("events", out var events)
            || events.ValueKind != JsonValueKind.Object
            || !events.TryGetProperty(LogoutEvent, out _))
        {
            return null;
        }

        return token.TryGetPayloadValue<string>(OidcClaims.SessionId, out var sid) && !string.IsNullOrEmpty(sid)
            ? sid
            : null;
    }
}
