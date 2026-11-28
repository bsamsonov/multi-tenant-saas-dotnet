using System.Security.Claims;

namespace OneBiz.Platform.Tenancy;

/// <summary>
/// Reads tenant membership from the access token. Keycloak Organizations puts the aliases
/// of the user's organizations into the "organization" claim; one organization is one tenant.
/// </summary>
internal static class TenantClaims
{
    public const string Organization = "organization";

    public static IReadOnlyList<string> Tenants(ClaimsPrincipal user) =>
        user.FindAll(Organization)
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
}
