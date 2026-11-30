using System.Text.Json;

namespace OneBiz.Contracts;

/// <summary>
/// Reads tenant roles from the Keycloak <c>organization</c> claim in its object form
/// (<c>{"bakery-a":{"realm_access":{"roles":["tenant-admin"]},"groups":["/admins"]}}</c>), which Keycloak emits for the
/// scope <c>organization:*</c> with the organization group membership mapper. A role counts only in the organization
/// that grants it; the top-level <c>realm_access</c> claim is never consulted. Shared by the gateway, the platform and
/// the website SSO so there is exactly one parser.
/// </summary>
public static class TenantRoles
{
    public const string TenantAdmin = "tenant-admin";

    /// <summary>
    /// True only if <paramref name="organizations"/> is an object with the exact (ordinal) property <paramref name="tenant"/>,
    /// that is an object with <c>realm_access.roles</c>, an array containing the exact string <paramref name="role"/>.
    /// Any other shape yields false; never throws.
    /// </summary>
    public static bool HasRole(JsonElement organizations, string? tenant, string? role)
    {
        if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(role)
            || organizations.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var organization in organizations.EnumerateObject())
        {
            if (!string.Equals(organization.Name, tenant, StringComparison.Ordinal))
            {
                continue;
            }

            if (organization.Value.ValueKind == JsonValueKind.Object
                && organization.Value.TryGetProperty("realm_access", out var access)
                && access.ValueKind == JsonValueKind.Object
                && access.TryGetProperty("roles", out var roles)
                && roles.ValueKind == JsonValueKind.Array
                && roles.EnumerateArray().Any(item =>
                    item.ValueKind == JsonValueKind.String && string.Equals(item.GetString(), role, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }
}
