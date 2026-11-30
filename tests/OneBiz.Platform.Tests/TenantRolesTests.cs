using System.Text.Json;
using OneBiz.Contracts;

namespace OneBiz.Platform.Tests;

/// <summary>The only parser of tenant roles, shared by the gateway, the platform and the website sign-in.</summary>
public sealed class TenantRolesTests
{
    private const string Admin = """{"realm_access":{"roles":["tenant-admin"]},"groups":["/admins"]}""";

    [Theory]
    // The role in the organization that grants it.
    [InlineData($$"""{"bakery-a":{{Admin}} }""", "bakery-a", "tenant-admin", true)]
    [InlineData($$"""{"bakery-a":{{Admin}},"bakery-b":{"groups":[]} }""", "bakery-a", "tenant-admin", true)]
    [InlineData("""{"bakery-a":{"realm_access":{"roles":["offline_access","tenant-admin"]}}}""", "bakery-a", "tenant-admin", true)]
    [InlineData("""{"bakery-a":{"realm_access":{"roles":[null,4,{},"tenant-admin"]}}}""", "bakery-a", "tenant-admin", true)]
    // The role in another organization, or none.
    [InlineData($$"""{"bakery-a":{{Admin}},"bakery-b":{"groups":[]} }""", "bakery-b", "tenant-admin", false)]
    [InlineData($$"""{"bakery-a":{{Admin}} }""", "bakery-c", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"groups":[]} }""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":{"roles":[]}}}""", "bakery-a", "tenant-admin", false)]
    // Exact, ordinal comparison of the tenant and of the role.
    [InlineData($$"""{"bakery-a":{{Admin}} }""", "Bakery-A", "tenant-admin", false)]
    [InlineData($$"""{"bakery-a":{{Admin}} }""", "bakery-a ", "tenant-admin", false)]
    [InlineData($$"""{"bakery-a":{{Admin}} }""", "bakery-a", "Tenant-Admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":{"roles":["tenant-admin-x"]}}}""", "bakery-a", "tenant-admin", false)]
    // Blank tenant or role.
    [InlineData($$"""{"":{{Admin}} }""", "", "tenant-admin", false)]
    [InlineData($$"""{" ":{{Admin}} }""", " ", "tenant-admin", false)]
    [InlineData($$"""{"bakery-a":{{Admin}} }""", "bakery-a", "", false)]
    // The role only at the top level of the token (a sibling of the organization claim) is not part of this element,
    // and a realm_access placed beside the organizations is not an organization.
    [InlineData("""{"realm_access":{"roles":["tenant-admin"]}}""", "realm_access", "tenant-admin", false)]
    [InlineData("""{"realm_access":{"roles":["tenant-admin"]}}""", "bakery-a", "tenant-admin", false)]
    // Malformed shapes never throw.
    [InlineData("""["bakery-a"]""", "bakery-a", "tenant-admin", false)]
    [InlineData("""[{"bakery-a":{"realm_access":{"roles":["tenant-admin"]}}}]""", "bakery-a", "tenant-admin", false)]
    [InlineData("\"bakery-a\"", "bakery-a", "tenant-admin", false)]
    [InlineData("null", "bakery-a", "tenant-admin", false)]
    [InlineData("true", "bakery-a", "tenant-admin", false)]
    [InlineData("4", "bakery-a", "tenant-admin", false)]
    [InlineData("{}", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":null}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":"tenant-admin"}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":["tenant-admin"]}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":null}}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":["tenant-admin"]}}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":"tenant-admin"}}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":{"roles":"tenant-admin"}}}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":{"roles":{"tenant-admin":true}}}}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":{"roles":null}}}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":{"roles":[["tenant-admin"]]}}}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"realm_access":{"roles":[{"name":"tenant-admin"}]}}}""", "bakery-a", "tenant-admin", false)]
    [InlineData("""{"bakery-a":{"roles":["tenant-admin"]}}""", "bakery-a", "tenant-admin", false)]
    public void RoleCountsOnlyInTheOrganizationThatGrantsIt(string organizations, string tenant, string role, bool expected)
    {
        using var document = JsonDocument.Parse(organizations);

        Assert.Equal(expected, TenantRoles.HasRole(document.RootElement, tenant, role));
    }

    [Fact]
    public void DefaultElementAndNullTenantGrantNothing()
    {
        Assert.False(TenantRoles.HasRole(default, "bakery-a", TenantRoles.TenantAdmin));

        using var document = JsonDocument.Parse($$"""{"bakery-a":{{Admin}} }""");
        Assert.False(TenantRoles.HasRole(document.RootElement, null, TenantRoles.TenantAdmin));
        Assert.False(TenantRoles.HasRole(document.RootElement, "bakery-a", null));
    }

    [Fact]
    public void RoleNameIsAStableContract() => Assert.Equal("tenant-admin", TenantRoles.TenantAdmin);
}
