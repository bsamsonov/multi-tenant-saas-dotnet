using System.Security.Claims;

namespace OneBiz.Gateway.Auth;

/// <summary>Tenants of the logged-in user: aliases from the Keycloak "organization" claim.</summary>
internal static class TenantClaims
{
    public const string Organization = "organization";

    public static IReadOnlyList<string> Tenants(ClaimsPrincipal? user) =>
        user is null
            ? []
            : user.FindAll(Organization)
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
}
