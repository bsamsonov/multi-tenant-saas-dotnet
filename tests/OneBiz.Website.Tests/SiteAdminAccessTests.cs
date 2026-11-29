using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OneBiz.Website.Sso;

namespace OneBiz.Website.Tests;

public sealed class SiteAdminAccessTests
{
    private static readonly SymmetricSecurityKey TestKey =
        new(Encoding.UTF8.GetBytes("site-admin-access-unit-test-key-hs256"));

    private static readonly string[] BothBakeries = ["bakery-a", "bakery-b"];
    private static readonly string[] BakeryAOnly = ["bakery-a"];
    private static readonly string[] BakeryBOnly = ["bakery-b"];
    private static readonly string[] UpperBakeryB = ["Bakery-B"];

    [Fact]
    public void MemberWithTenantAdminAndVerifiedEmailIsAllowed()
    {
        var token = CreateAccessToken(
            organization: BothBakeries,
            roles: ["tenant-admin"]);
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.True(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Allowed, decision.Outcome);
        Assert.Null(decision.FailureReason);
        Assert.Equal("sub-1", decision.Subject);
    }

    [Fact]
    public void MemberWithoutTenantAdminRoleIsDenied()
    {
        var token = CreateAccessToken(
            organization: BakeryAOnly,
            roles: ["member"]);
        var principal = CreateIdTokenPrincipal(sub: "sub-bob", email: "bob@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-a", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("missing_tenant_admin_role", decision.FailureReason);
    }

    [Fact]
    public void TenantAdminOfAnotherOrganizationIsDenied()
    {
        var token = CreateAccessToken(
            organization: BakeryAOnly,
            roles: ["tenant-admin"]);
        var principal = CreateIdTokenPrincipal(sub: "sub-alice", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("missing_organization_membership", decision.FailureReason);
    }

    [Fact]
    public void OrganizationClaimAsSingleStringIsAccepted()
    {
        var token = CreateAccessToken(
            organization: "bakery-b",
            roles: ["tenant-admin"]);
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void OrganizationClaimAsObjectKeyedByAliasIsAccepted()
    {
        var token = CreateAccessToken(
            organization: new Dictionary<string, object>
            {
                ["bakery-a"] = new Dictionary<string, object> { ["id"] = "org-a" },
                ["bakery-b"] = new Dictionary<string, object> { ["id"] = "org-b" },
            },
            roles: ["tenant-admin"]);
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void MissingAccessTokenIsDenied()
    {
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", accessToken: null, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.ProtocolFailure, decision.Outcome);
        Assert.Equal("missing_access_token", decision.FailureReason);
    }

    [Fact]
    public void UnreadableAccessTokenIsProtocolFailure()
    {
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", accessToken: "not-a-jwt", principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.ProtocolFailure, decision.Outcome);
        Assert.Equal("invalid_access_token", decision.FailureReason);
    }

    [Fact]
    public void MissingSiteSlugIsProtocolFailure()
    {
        var token = CreateAccessToken(
            organization: BakeryBOnly,
            roles: ["tenant-admin"]);
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate(siteSlug: "", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.ProtocolFailure, decision.Outcome);
        Assert.Equal("missing_site_slug", decision.FailureReason);
    }

    [Fact]
    public void UnverifiedEmailIsDenied()
    {
        var token = CreateAccessToken(
            organization: BakeryBOnly,
            roles: ["tenant-admin"]);
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "false");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("email_not_verified", decision.FailureReason);
    }

    [Fact]
    public void MissingEmailIsDenied()
    {
        var token = CreateAccessToken(
            organization: BakeryBOnly,
            roles: ["tenant-admin"]);
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: null, emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("missing_email", decision.FailureReason);
    }

    [Fact]
    public void SlugComparisonIsOrdinal()
    {
        var token = CreateAccessToken(
            organization: UpperBakeryB,
            roles: ["tenant-admin"]);
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("missing_organization_membership", decision.FailureReason);
    }

    private static string CreateAccessToken(object? organization, string[]? roles)
    {
        var claims = new Dictionary<string, object>();
        if (organization is not null)
        {
            claims["organization"] = organization;
        }

        if (roles is not null)
        {
            claims["realm_access"] = new Dictionary<string, object>
            {
                ["roles"] = roles,
            };
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://idp.test/realms/onebiz",
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(TestKey, SecurityAlgorithms.HmacSha256),
        });
    }

    private static ClaimsPrincipal CreateIdTokenPrincipal(string? sub, string? email, string? emailVerified)
    {
        var claims = new List<Claim>();
        if (sub is not null)
        {
            claims.Add(new Claim("sub", sub));
        }

        if (email is not null)
        {
            claims.Add(new Claim("email", email));
        }

        if (emailVerified is not null)
        {
            claims.Add(new Claim("email_verified", emailVerified));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "OneBiz"));
    }
}
