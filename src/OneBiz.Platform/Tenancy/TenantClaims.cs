using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using OneBiz.Contracts;

namespace OneBiz.Platform.Tenancy;

/// <summary>
/// Reads tenant membership and tenant roles from the access token. Keycloak Organizations puts the user's organizations
/// into the "organization" claim; one organization is one tenant. With the scope <c>organization:*</c> and the organization
/// group membership mapper the claim is an object keyed by alias, and each value carries the roles granted in that
/// organization (<see cref="TenantRoles"/>). The array form (aliases only, no roles) is still accepted for membership.
/// </summary>
internal static class TenantClaims
{
    public const string Organization = "organization";

    public static IReadOnlyList<string> Tenants(ClaimsPrincipal user) =>
        user.FindAll(Organization)
            .SelectMany(Aliases)
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>True if the user holds <paramref name="role"/> in the organization <paramref name="tenant"/> (and nowhere else counts).</summary>
    public static bool HasRole(ClaimsPrincipal user, string? tenant, string role)
    {
        foreach (var claim in user.FindAll(Organization))
        {
            if (claim.ValueType != JsonClaimValueTypes.Json)
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(claim.Value);
                if (TenantRoles.HasRole(document.RootElement, tenant, role))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // A malformed claim grants no roles.
            }
        }

        return false;
    }

    // Decided by the claim's value type, never by the look of the value: a string that contains JSON is just a string.
    private static string[] Aliases(Claim claim)
    {
        if (claim.ValueType != JsonClaimValueTypes.Json)
        {
            return [claim.Value];
        }

        try
        {
            using var document = JsonDocument.Parse(claim.Value);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject().Select(property => property.Name).ToArray()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
