using OneBiz.Contracts;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.Tests;

/// <summary>The gateway helper that reads a tenant role from the stored access token.</summary>
public sealed class TenantRoleClaimsTests
{
    [Theory]
    [InlineData("""{"organization":{"bakery-a":{"realm_access":{"roles":["tenant-admin"]}}}}""", "bakery-a", true)]
    [InlineData("""{"organization":{"bakery-a":{"realm_access":{"roles":[null,4,{},"tenant-admin"]}}}}""", "bakery-a", true)]
    [InlineData("""{"organization":{"bakery-a":{"realm_access":{"roles":["tenant-admin"]}},"bakery-b":{"groups":[]}}}""", "bakery-b", false)]
    [InlineData("""{"organization":{"bakery-a":{"realm_access":{"roles":["tenant-admin"]}}}}""", "Bakery-A", false)]
    [InlineData("""{"organization":{"bakery-a":{"realm_access":{"roles":["Tenant-Admin"]}}}}""", "bakery-a", false)]
    [InlineData("""{"organization":["bakery-a"],"realm_access":{"roles":["tenant-admin"]}}""", "bakery-a", false)]
    [InlineData("""{"organization":{"bakery-a":{"groups":[]}},"realm_access":{"roles":["tenant-admin"]}}""", "bakery-a", false)]
    [InlineData("""{"organization":"bakery-a","realm_access":{"roles":["tenant-admin"]}}""", "bakery-a", false)]
    [InlineData("""{"realm_access":{"roles":["tenant-admin"]}}""", "bakery-a", false)]
    [InlineData("""{"organization":{"bakery-a":{"realm_access":{"roles":["tenant-admin"]}}}}""", "", false)]
    public void RoleCountsOnlyInTheOrganizationThatGrantsIt(string payload, string tenant, bool expected) =>
        Assert.Equal(expected, TenantClaims.HasRole(EntitlementTestSession.CreateAccessToken(payload), tenant, TenantRoles.TenantAdmin));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    public void MissingOrMalformedTokenGrantsNoRoles(string? token) =>
        Assert.False(TenantClaims.HasRole(token, "bakery-a", TenantRoles.TenantAdmin));
}
