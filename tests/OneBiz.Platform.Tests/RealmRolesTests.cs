using System.Security.Claims;
using OneBiz.Platform.Auth;

namespace OneBiz.Platform.Tests;

public sealed class RealmRolesTests
{
    [Theory]
    [InlineData("{\"roles\":[\"member\",\"tenant-admin\"]}", true)]
    [InlineData("{\"roles\":[\"member\"]}", false)]
    [InlineData("{\"roles\":[null,4,{},\"tenant-admin\"]}", true)]
    [InlineData("{\"roles\":[\"Tenant-Admin\"]}", false)]
    [InlineData("{\"roles\":\"tenant-admin\"}", false)]
    [InlineData("{\"roles\":null}", false)]
    [InlineData("{}", false)]
    [InlineData("null", false)]
    [InlineData("[]", false)]
    [InlineData("invalid JSON", false)]
    public void OnlyAnExactRoleInAnArrayGrantsAccess(string json, bool expected)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("realm_access", json)]));

        Assert.Equal(expected, RealmRoles.HasRole(user, "tenant-admin"));
    }

    [Fact]
    public void MissingClaimGrantsNoRoles() => Assert.False(RealmRoles.HasRole(new ClaimsPrincipal(), "tenant-admin"));

    [Fact]
    public void MalformedClaimDoesNotHideAnotherValidClaim()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("realm_access", "broken"),
            new Claim("realm_access", "{\"roles\":[\"tenant-admin\"]}"),
        ]));

        Assert.True(RealmRoles.HasRole(user, "tenant-admin"));
    }
}
