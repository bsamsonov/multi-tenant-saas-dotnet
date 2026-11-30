using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OneBiz.Contracts;

namespace OneBiz.Website.Sso;

internal sealed class SiteAdminAccessDeniedException(string reason)
    : Exception($"Access denied: {reason}");

internal sealed class SiteAdminProtocolFailureException(string reason)
    : Exception($"Sign-in protocol failure: {reason}");

internal enum SiteAdminAccessOutcome
{
    Allowed,
    Denied,
    ProtocolFailure,
}

internal readonly record struct SiteAdminAccessDecision(
    SiteAdminAccessOutcome Outcome,
    string? FailureReason,
    string? Subject)
{
    public bool Allowed => Outcome == SiteAdminAccessOutcome.Allowed;

    public static SiteAdminAccessDecision Allow(string? subject) =>
        new(SiteAdminAccessOutcome.Allowed, null, subject);

    public static SiteAdminAccessDecision Deny(string reason, string? subject) =>
        new(SiteAdminAccessOutcome.Denied, reason, subject);

    public static SiteAdminAccessDecision ProtocolFailure(string reason, string? subject) =>
        new(SiteAdminAccessOutcome.ProtocolFailure, reason, subject);
}

/// <summary>
/// Decides whether an externally authenticated Keycloak user may enter the Orchard Core admin of a tenant site.
/// Requires membership in the Keycloak organization whose alias equals the site slug (ordinal), the
/// <c>tenant-admin</c> role granted inside that organization (<c>organization.{slug}.realm_access.roles</c> of the
/// access token; the top-level <c>realm_access</c> claim is ignored), and a verified non-empty e-mail in the ID token.
/// </summary>
internal static class SiteAdminAccess
{
    public const string TenantAdminRole = TenantRoles.TenantAdmin;
    private const string OrganizationClaim = "organization";

    private static readonly JsonWebTokenHandler TokenHandler = new();

    public static SiteAdminAccessDecision Evaluate(
        string? siteSlug,
        string? accessToken,
        ClaimsPrincipal? idTokenPrincipal)
    {
        var subject = idTokenPrincipal?.FindFirst("sub")?.Value;

        if (string.IsNullOrWhiteSpace(siteSlug))
        {
            return SiteAdminAccessDecision.ProtocolFailure("missing_site_slug", subject);
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return SiteAdminAccessDecision.ProtocolFailure("missing_access_token", subject);
        }

        JsonWebToken token;
        try
        {
            // The access token was received directly from the IdP token endpoint over the TLS back channel
            // during the authorization code exchange, so reading its claims does not need a second signature check.
            token = TokenHandler.ReadJsonWebToken(accessToken);
        }
        catch (Exception exception) when (exception is ArgumentException or SecurityTokenException or JsonException or FormatException)
        {
            return SiteAdminAccessDecision.ProtocolFailure("invalid_access_token", subject);
        }

        var email = idTokenPrincipal?.FindFirst("email")?.Value;
        if (string.IsNullOrWhiteSpace(email))
        {
            return SiteAdminAccessDecision.Deny("missing_email", subject);
        }

        var emailVerified = idTokenPrincipal?.FindFirst("email_verified")?.Value;
        if (!string.Equals(emailVerified, "true", StringComparison.OrdinalIgnoreCase))
        {
            return SiteAdminAccessDecision.Deny("email_not_verified", subject);
        }

        if (!HasOrganizationMembership(token, siteSlug, out var organizations))
        {
            return SiteAdminAccessDecision.Deny("missing_organization_membership", subject);
        }

        // The role counts only inside the organization of this site: the object form of the claim carries it per
        // organization, the array form (aliases only) is membership without a role.
        if (!TenantRoles.HasRole(organizations, siteSlug, TenantAdminRole))
        {
            return SiteAdminAccessDecision.Deny("missing_tenant_admin_role", subject);
        }

        return SiteAdminAccessDecision.Allow(subject);
    }

    private static bool HasOrganizationMembership(JsonWebToken token, string siteSlug, out JsonElement organizations)
    {
        if (token.TryGetPayloadValue<JsonElement>(OrganizationClaim, out organizations))
        {
            return ExtractAliases(organizations).Contains(siteSlug, StringComparer.Ordinal);
        }

        organizations = default;
        return token.TryGetClaim(OrganizationClaim, out var claim)
            && claim.ValueType == ClaimValueTypes.String
            && string.Equals(claim.Value, siteSlug, StringComparison.Ordinal);
    }

    private static string[] ExtractAliases(JsonElement organizations) => organizations.ValueKind switch
    {
        JsonValueKind.String => organizations.GetString() is { } single ? [single] : [],
        JsonValueKind.Object => organizations.EnumerateObject().Select(property => property.Name).ToArray(),
        JsonValueKind.Array => organizations.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .ToArray(),
        _ => [],
    };
}
