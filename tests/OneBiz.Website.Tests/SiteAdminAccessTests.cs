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

    private static readonly string[] BakeryAOnly = ["bakery-a"];
    private static readonly string[] BakeryBOnly = ["bakery-b"];

    /// <summary>The object form Keycloak emits for organization:*: one entry per organization, the role only where it is granted.</summary>
    private static Dictionary<string, object> Organizations(string[] adminOf, params string[] plainMemberOf)
    {
        var organizations = new Dictionary<string, object>();
        foreach (var slug in plainMemberOf)
        {
            organizations[slug] = new Dictionary<string, object> { ["groups"] = Array.Empty<string>() };
        }

        foreach (var slug in adminOf)
        {
            organizations[slug] = new Dictionary<string, object>
            {
                ["realm_access"] = new Dictionary<string, object> { ["roles"] = new[] { "tenant-admin" } },
                ["groups"] = new[] { "/admins" },
            };
        }

        return organizations;
    }

    private static SiteAdminAccessDecision Evaluate(string slug, string token) =>
        SiteAdminAccess.Evaluate(
            slug, token, CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true"));

    [Fact]
    public void AdminOfTheSiteOrganizationWithVerifiedEmailIsAllowed()
    {
        var token = CreateAccessToken(Organizations(adminOf: BakeryBOnly, plainMemberOf: "bakery-a"));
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
        var token = CreateAccessToken(Organizations(adminOf: [], plainMemberOf: "bakery-a"));
        var principal = CreateIdTokenPrincipal(sub: "sub-bob", email: "bob@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-a", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("missing_tenant_admin_role", decision.FailureReason);
    }

    [Fact]
    public void TenantAdminOfAnotherOrganizationIsDenied()
    {
        var token = CreateAccessToken(Organizations(adminOf: BakeryAOnly));
        var principal = CreateIdTokenPrincipal(sub: "sub-alice", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("missing_organization_membership", decision.FailureReason);
    }

    [Fact]
    public void AdminOfOneOrganizationWhoIsAPlainMemberOfAnotherIsAdminOnlyInTheFirst()
    {
        var token = CreateAccessToken(Organizations(adminOf: BakeryAOnly, plainMemberOf: "bakery-b"));

        var inA = Evaluate("bakery-a", token);
        var inB = Evaluate("bakery-b", token);

        Assert.True(inA.Allowed);
        Assert.False(inB.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, inB.Outcome);
        Assert.Equal("missing_tenant_admin_role", inB.FailureReason);
    }

    [Fact]
    public void TopLevelRealmRoleIsIgnoredWithAnyFormOfTheOrganizationClaim()
    {
        string[] topLevel = ["tenant-admin"];
        var objectForm = CreateAccessToken(Organizations(adminOf: [], plainMemberOf: "bakery-b"), topLevel);
        var arrayForm = CreateAccessToken(BakeryBOnly, topLevel);
        var stringForm = CreateAccessToken("bakery-b", topLevel);

        foreach (var token in new[] { objectForm, arrayForm, stringForm })
        {
            var decision = Evaluate("bakery-b", token);

            Assert.False(decision.Allowed);
            Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
            Assert.Equal("missing_tenant_admin_role", decision.FailureReason);
        }
    }

    [Fact]
    public void TopLevelRealmRoleDoesNotHelpAnAdminOfAnotherOrganization()
    {
        var token = CreateAccessToken(Organizations(adminOf: BakeryAOnly, plainMemberOf: "bakery-b"), ["tenant-admin"]);

        var decision = Evaluate("bakery-b", token);

        Assert.Equal("missing_tenant_admin_role", decision.FailureReason);
    }

    [Fact]
    public void ArrayFormCountsAsMembershipWithoutARole()
    {
        var member = Evaluate("bakery-b", CreateAccessToken(BakeryBOnly));
        var nonMember = Evaluate("bakery-b", CreateAccessToken(BakeryAOnly));

        Assert.Equal("missing_tenant_admin_role", member.FailureReason);
        Assert.Equal("missing_organization_membership", nonMember.FailureReason);
    }

    [Fact]
    public void OrganizationClaimAsSingleStringIsMembershipWithoutARole()
    {
        var decision = Evaluate("bakery-b", CreateAccessToken("bakery-b"));

        Assert.False(decision.Allowed);
        Assert.Equal("missing_tenant_admin_role", decision.FailureReason);
    }

    [Theory]
    [InlineData("""{"bakery-b":{"realm_access":{"roles":["tenant-admin"]}}}""", true)]
    [InlineData("""{"bakery-b":{"realm_access":{"roles":["offline_access","tenant-admin"]}}}""", true)]
    [InlineData("""{"bakery-b":{"realm_access":{"roles":["Tenant-Admin"]}}}""", false)]
    [InlineData("""{"bakery-b":{"realm_access":{"roles":"tenant-admin"}}}""", false)]
    [InlineData("""{"bakery-b":{"realm_access":["tenant-admin"]}}""", false)]
    [InlineData("""{"bakery-b":{"realm_access":{}}}""", false)]
    [InlineData("""{"bakery-b":{"roles":["tenant-admin"]}}""", false)]
    [InlineData("""{"bakery-b":["tenant-admin"]}""", false)]
    [InlineData("""{"bakery-b":null}""", false)]
    [InlineData("""{"bakery-b":{"groups":["/tenant-admin"]}}""", false)]
    public void RoleShapeInTheOrganizationEntry(string organization, bool allowed)
    {
        var claims = new Dictionary<string, object> { ["organization"] = System.Text.Json.JsonDocument.Parse(organization).RootElement };
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://idp.test/realms/onebiz",
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(TestKey, SecurityAlgorithms.HmacSha256),
        });

        var decision = Evaluate("bakery-b", token);

        Assert.Equal(allowed, decision.Allowed);
        if (!allowed)
        {
            Assert.Equal("missing_tenant_admin_role", decision.FailureReason);
        }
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
        var token = CreateAccessToken(Organizations(adminOf: BakeryBOnly));
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate(siteSlug: "", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.ProtocolFailure, decision.Outcome);
        Assert.Equal("missing_site_slug", decision.FailureReason);
    }

    [Fact]
    public void UnverifiedEmailIsDenied()
    {
        var token = CreateAccessToken(Organizations(adminOf: BakeryBOnly));
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "false");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("email_not_verified", decision.FailureReason);
    }

    [Fact]
    public void MissingEmailIsDenied()
    {
        var token = CreateAccessToken(Organizations(adminOf: BakeryBOnly));
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: null, emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("missing_email", decision.FailureReason);
    }

    [Fact]
    public void SlugComparisonIsOrdinal()
    {
        var token = CreateAccessToken(Organizations(adminOf: ["Bakery-B"]));
        var principal = CreateIdTokenPrincipal(sub: "sub-1", email: "alice@onebiz.test", emailVerified: "true");

        var decision = SiteAdminAccess.Evaluate("bakery-b", token, principal);

        Assert.False(decision.Allowed);
        Assert.Equal(SiteAdminAccessOutcome.Denied, decision.Outcome);
        Assert.Equal("missing_organization_membership", decision.FailureReason);
    }

    private static string CreateAccessToken(object? organization, string[]? topLevelRoles = null)
    {
        var claims = new Dictionary<string, object>();
        if (organization is not null)
        {
            claims["organization"] = organization;
        }

        if (topLevelRoles is not null)
        {
            // The claim a realm role assigned to the user directly would produce. The site sign-in must ignore it.
            claims["realm_access"] = new Dictionary<string, object>
            {
                ["roles"] = topLevelRoles,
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
