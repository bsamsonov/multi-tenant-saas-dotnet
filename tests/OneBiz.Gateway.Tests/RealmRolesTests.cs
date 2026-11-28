using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.Tests;

public sealed class RealmRolesTests
{
    [Theory]
    [InlineData("""{"realm_access":{"roles":["member","tenant-admin"]}}""", true)]
    [InlineData("""{"realm_access":{"roles":[null,4,{},"tenant-admin"]}}""", true)]
    [InlineData("""{"realm_access":{"roles":["Tenant-Admin"]}}""", false)]
    [InlineData("""{"realm_access":{"roles":"tenant-admin"}}""", false)]
    [InlineData("""{"realm_access":["tenant-admin"]}""", false)]
    [InlineData("""{"realm_access":{}}""", false)]
    [InlineData("""{"resource_access":{"gateway":{"roles":["tenant-admin"]}}}""", false)]
    [InlineData("""{"organization":["bakery-a"]}""", false)]
    public void ReadsOnlyTheRealmRolesOfTheAccessToken(string payload, bool expected) =>
        Assert.Equal(expected, RealmRoles.HasRole(EntitlementTestSession.CreateAccessToken(payload), RealmRoles.TenantAdmin));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    public void MissingOrMalformedTokenGrantsNoRoles(string? token) =>
        Assert.False(RealmRoles.HasRole(token, RealmRoles.TenantAdmin));
}
