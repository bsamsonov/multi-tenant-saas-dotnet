using System.Security.Claims;
using System.Text.Json;

namespace OneBiz.Platform.Auth;

/// <summary>Reads Keycloak's nested realm roles without relying on inbound claim mapping.</summary>
internal static class RealmRoles
{
    public const string TenantAdmin = "TenantAdmin";

    public static bool HasRole(ClaimsPrincipal user, string role)
    {
        foreach (var claim in user.FindAll("realm_access"))
        {
            try
            {
                using var json = JsonDocument.Parse(claim.Value);
                if (json.RootElement.ValueKind == JsonValueKind.Object
                    && json.RootElement.TryGetProperty("roles", out var roles)
                    && roles.ValueKind == JsonValueKind.Array
                    && roles.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.String && r.GetString() == role))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // A malformed claim grants no roles; another realm_access claim may still be valid.
            }
        }

        return false;
    }
}
