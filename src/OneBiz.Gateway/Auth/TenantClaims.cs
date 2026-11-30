using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OneBiz.Contracts;

namespace OneBiz.Gateway.Auth;

/// <summary>
/// Tenants of the logged-in user (aliases from the Keycloak "organization" claim) and the roles the user holds in
/// them. A role counts only in the organization that grants it (<see cref="TenantRoles"/>).
/// </summary>
internal static class TenantClaims
{
    public const string Organization = "organization";

    private static readonly JsonWebTokenHandler TokenHandler = new();

    public static IReadOnlyList<string> Tenants(ClaimsPrincipal? user) =>
        user is null ? [] : Tenants(user.FindAll(Organization));

    public static bool HasMembership(string? accessToken, string tenant)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return false;
        }

        try
        {
            // Keycloak issued this token over TLS on the back channel and the gateway stores it server-side,
            // so reading its claims here does not require another signature validation.
            var token = TokenHandler.ReadJsonWebToken(accessToken);
            if (token.TryGetPayloadValue<JsonElement>(Organization, out var organizations))
            {
                return Aliases(organizations).Contains(tenant, StringComparer.Ordinal);
            }

            return token.TryGetClaim(Organization, out var claim) && claim.ValueType == ClaimValueTypes.String
                && claim.Value == tenant;
        }
        catch (Exception exception) when (exception is ArgumentException or SecurityTokenException or JsonException or FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// True if the stored access token grants <paramref name="role"/> inside the organization <paramref name="tenant"/>.
    /// Read from the token, not from the cookie principal (which keeps only the aliases), so a role removed in Keycloak
    /// disappears with the next token refresh. The top-level <c>realm_access</c> claim is ignored on purpose.
    /// </summary>
    public static bool HasRole(string? accessToken, string? tenant, string role)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(tenant))
        {
            return false;
        }

        try
        {
            // Same trust as HasMembership: the token came from Keycloak over the back channel and is stored server-side.
            var token = TokenHandler.ReadJsonWebToken(accessToken);
            return token.TryGetPayloadValue<JsonElement>(Organization, out var organizations)
                && TenantRoles.HasRole(organizations, tenant, role);
        }
        catch (Exception exception) when (exception is ArgumentException or SecurityTokenException or JsonException or FormatException)
        {
            return false;
        }
    }

    private static List<string> Tenants(IEnumerable<Claim> claims) => claims
        .SelectMany(Aliases)
        .Where(alias => !string.IsNullOrWhiteSpace(alias))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToList();

    private static string[] Aliases(Claim claim)
    {
        if (claim.ValueType is not (JsonClaimValueTypes.Json or JsonClaimValueTypes.JsonArray))
        {
            return claim.ValueType == ClaimValueTypes.String ? [claim.Value] : [];
        }

        try
        {
            using var document = JsonDocument.Parse(claim.Value);
            return Aliases(document.RootElement);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string[] Aliases(JsonElement organizations) => organizations.ValueKind switch
    {
        JsonValueKind.String => [organizations.GetString()!],
        JsonValueKind.Object => organizations.EnumerateObject().Select(p => p.Name).ToArray(),
        JsonValueKind.Array => organizations.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray(),
        _ => [],
    };
}
