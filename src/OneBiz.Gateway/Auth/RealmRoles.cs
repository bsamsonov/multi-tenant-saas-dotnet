using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace OneBiz.Gateway.Auth;

/// <summary>
/// Reads Keycloak's nested realm roles (<c>realm_access.roles</c>) from the session's access token. The roles are
/// read from the token, not from the cookie principal, so a role removed in Keycloak disappears with the next token refresh.
/// </summary>
internal static class RealmRoles
{
    public const string TenantAdmin = "tenant-admin";

    private static readonly JsonWebTokenHandler TokenHandler = new();

    public static bool HasRole(string? accessToken, string role)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return false;
        }

        try
        {
            // The gateway stores this token server-side after receiving it from Keycloak on the back channel,
            // so reading its claims does not require another signature validation (same as TenantClaims).
            var token = TokenHandler.ReadJsonWebToken(accessToken);
            return token.TryGetPayloadValue<JsonElement>("realm_access", out var access)
                && access.ValueKind == JsonValueKind.Object
                && access.TryGetProperty("roles", out var roles)
                && roles.ValueKind == JsonValueKind.Array
                && roles.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.String && r.GetString() == role);
        }
        catch (Exception exception) when (exception is ArgumentException or SecurityTokenException or JsonException or FormatException)
        {
            return false;
        }
    }
}
