using System.Security.Claims;
using Microsoft.IdentityModel.JsonWebTokens;
using OneBiz.Contracts;
using OneBiz.Platform.Tenancy;

namespace OneBiz.Platform.Tests;

/// <summary>
/// The "organization" claim as the platform receives it: <see cref="JsonWebToken"/> yields one claim of value type
/// <see cref="JsonClaimValueTypes.Json"/> for the object form and one string claim per alias for the array form.
/// </summary>
public sealed class TenantClaimsTests
{
    private static ClaimsPrincipal FromToken(string payload) =>
        new(new ClaimsIdentity(new JsonWebToken(new JsonWebTokenHandler().CreateToken(payload)).Claims));

    [Fact]
    public void ObjectFormYieldsTheOrganizationAliasesAndTheirRoles()
    {
        var user = FromToken(
            """{"organization":{"bakery-b":{"realm_access":{"roles":["tenant-admin"]},"groups":["/admins"]},"bakery-a":{"groups":[]}}}""");

        Assert.Equal("organization", Assert.Single(user.Claims, c => c.Type == "organization").Type);
        Assert.Equal(JsonClaimValueTypes.Json, Assert.Single(user.FindAll("organization")).ValueType);
        Assert.Equal(["bakery-a", "bakery-b"], TenantClaims.Tenants(user));
        Assert.True(TenantClaims.HasRole(user, "bakery-b", TenantRoles.TenantAdmin));
        Assert.False(TenantClaims.HasRole(user, "bakery-a", TenantRoles.TenantAdmin));
        Assert.False(TenantClaims.HasRole(user, "bakery-c", TenantRoles.TenantAdmin));
    }

    [Fact]
    public void ArrayFormIsMembershipWithoutRoles()
    {
        var user = FromToken("""{"organization":["bakery-b","bakery-a"],"realm_access":{"roles":["tenant-admin"]}}""");

        Assert.Equal(["bakery-a", "bakery-b"], TenantClaims.Tenants(user));
        Assert.False(TenantClaims.HasRole(user, "bakery-a", TenantRoles.TenantAdmin));
    }

    [Fact]
    public void SingleStringIsOneTenantWithoutRoles()
    {
        var user = FromToken("""{"organization":"bakery-a"}""");

        Assert.Equal(["bakery-a"], TenantClaims.Tenants(user));
        Assert.False(TenantClaims.HasRole(user, "bakery-a", TenantRoles.TenantAdmin));
    }

    [Fact]
    public void StringThatLooksLikeJsonIsNeverParsed()
    {
        // The value type decides, not the look of the value: a string claim is an alias, whatever it contains.
        const string lookalike = """{"bakery-a":{"realm_access":{"roles":["tenant-admin"]}}}""";
        var user = FromToken($$"""{"organization":{{System.Text.Json.JsonSerializer.Serialize(lookalike)}}}""");

        var claim = Assert.Single(user.FindAll("organization"));
        Assert.Equal(ClaimValueTypes.String, claim.ValueType);
        Assert.DoesNotContain("bakery-a", TenantClaims.Tenants(user));
        Assert.False(TenantClaims.HasRole(user, "bakery-a", TenantRoles.TenantAdmin));

        var handBuilt = new ClaimsPrincipal(new ClaimsIdentity([new Claim("organization", lookalike)]));
        Assert.DoesNotContain("bakery-a", TenantClaims.Tenants(handBuilt));
        Assert.False(TenantClaims.HasRole(handBuilt, "bakery-a", TenantRoles.TenantAdmin));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[\"bakery-a\"]")]
    [InlineData("\"bakery-a\"")]
    [InlineData("42")]
    public void MalformedOrNonObjectJsonYieldsNoTenantsAndNoRoles(string value)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("organization", value, JsonClaimValueTypes.Json)]));

        Assert.Empty(TenantClaims.Tenants(user));
        Assert.False(TenantClaims.HasRole(user, "bakery-a", TenantRoles.TenantAdmin));
    }

    [Fact]
    public void NoClaimMeansNoTenantsAndNoRoles()
    {
        Assert.Empty(TenantClaims.Tenants(new ClaimsPrincipal()));
        Assert.False(TenantClaims.HasRole(new ClaimsPrincipal(), "bakery-a", TenantRoles.TenantAdmin));
    }

    [Fact]
    public void MalformedClaimDoesNotHideAnotherValidOne()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("organization", "{broken", JsonClaimValueTypes.Json),
            new Claim("organization", """{"bakery-a":{"realm_access":{"roles":["tenant-admin"]}}}""", JsonClaimValueTypes.Json),
        ]));

        Assert.Equal(["bakery-a"], TenantClaims.Tenants(user));
        Assert.True(TenantClaims.HasRole(user, "bakery-a", TenantRoles.TenantAdmin));
    }
}
