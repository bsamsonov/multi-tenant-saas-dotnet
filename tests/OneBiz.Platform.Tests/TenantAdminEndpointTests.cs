using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace OneBiz.Platform.Tests;

/// <summary>
/// The tenant-admin role counts only in the tenant the request resolved to: the tenant of the X-Tenant-Id header, which is also
/// the tenant row level security uses. Parametrised over every endpoint that needs the role.
/// </summary>
public sealed class TenantAdminEndpointTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Routes that need the role (crm, commerce, billing, reports, subscription). The subscription call carries an unknown plan
    /// code, so an admin gets a validation error and no plan changes.
    /// </summary>
    private static readonly (string Method, string Path)[] AdminRoutes =
    [
        ("GET", "/api/crm/customers"),
        ("GET", "/api/crm/customers/unknown-customer"),
        ("GET", "/api/commerce/orders"),
        ("GET", "/api/commerce/customers"),
        ("GET", "/api/billing/statement"),
        ("GET", "/api/reports/summary"),
        ("POST", "/api/subscription"),
    ];

    public static TheoryData<string, string> AdminEndpoints => [.. AdminRoutes];

    /// <summary>Routes a plain member may call. Anything else in the API needs the role; see the enumeration test.</summary>
    private static readonly HashSet<string> MemberLevelRoutes = new(StringComparer.Ordinal)
    {
        "GET /api/me",
        "GET /api/tenant",
    };

    /// <summary>Routes outside the tenant filter altogether: signup (the caller has no tenant yet) and the public plan catalog.</summary>
    private static readonly HashSet<string> TenantlessRoutes = new(StringComparer.Ordinal)
    {
        "GET /api/plans",
        "POST /api/tenants",
    };

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task AdminOfOneTenantIsAdminThereAndOnlyAMemberInTheOther(string method, string path)
    {
        using var client = factory.CreateClientFor(["bakery-a", "bakery-b"], adminOf: ["bakery-a"]);

        using var inB = await SendAsync(client, method, path, "bakery-b");
        using var inA = await SendAsync(client, method, path, "bakery-a");

        Assert.Equal(HttpStatusCode.Forbidden, inB.StatusCode);
        await AssertAdminRoleRequiredAsync(inB);
        Assert.NotEqual(HttpStatusCode.Forbidden, inA.StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, inA.StatusCode);
    }

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task AdminOfTheOtherTenantIsNotAdminHere(string method, string path)
    {
        using var client = factory.CreateClientFor(["bakery-a", "bakery-b"], adminOf: ["bakery-b"]);

        using var inA = await SendAsync(client, method, path, "bakery-a");

        Assert.Equal(HttpStatusCode.Forbidden, inA.StatusCode);
        await AssertAdminRoleRequiredAsync(inA);
    }

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task TopLevelRealmRoleDoesNotMakeAnAdmin(string method, string path)
    {
        using var client = factory.CreateClientFor(["bakery-a"], topLevelRoles: ["tenant-admin"]);

        using var response = await SendAsync(client, method, path, "bakery-a");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertAdminRoleRequiredAsync(response);
    }

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task TopLevelRealmRoleOfAnAdminOfAnotherTenantStillDoesNotHelp(string method, string path)
    {
        using var client = factory.CreateClientFor(
            ["bakery-a", "bakery-b"], adminOf: ["bakery-a"], topLevelRoles: ["tenant-admin"]);

        using var inB = await SendAsync(client, method, path, "bakery-b");

        Assert.Equal(HttpStatusCode.Forbidden, inB.StatusCode);
    }

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task SingleMembershipWithoutHeaderUsesThatTenantForTheRoleToo(string method, string path)
    {
        using var admin = factory.CreateClientFor(["bakery-a"], adminOf: ["bakery-a"]);
        using var member = factory.CreateClientFor(["bakery-a"]);

        using var adminResponse = await SendAsync(admin, method, path, tenant: null);
        using var memberResponse = await SendAsync(member, method, path, tenant: null);

        Assert.NotEqual(HttpStatusCode.Forbidden, adminResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, memberResponse.StatusCode);
    }

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task ExistingStatusesOfTheTenantFilterComeBeforeTheRoleCheck(string method, string path)
    {
        // Several memberships and no header: 400, not the 403 of a role check that has no tenant to look at.
        using var twoTenants = factory.CreateClientFor(["bakery-a", "bakery-b"], adminOf: ["bakery-a"]);
        using var needsTenant = await SendAsync(twoTenants, method, path, tenant: null);
        Assert.Equal(HttpStatusCode.BadRequest, needsTenant.StatusCode);

        // A header for an organization the token does not list: 403 "not a member", whatever role is in the token.
        using var notMember = await SendAsync(twoTenants, method, path, "bakery-c");
        Assert.Equal(HttpStatusCode.Forbidden, notMember.StatusCode);
        using var notMemberProblem = JsonDocument.Parse(await notMember.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Not a member of this tenant", notMemberProblem.RootElement.GetProperty("title").GetString());

        // An admin of an organization that has no tenant row: 404, not provisioned.
        using var ghostAdmin = factory.CreateClientFor(["ghost-bakery"], adminOf: ["ghost-bakery"]);
        using var notProvisioned = await SendAsync(ghostAdmin, method, path, "ghost-bakery");
        Assert.Equal(HttpStatusCode.NotFound, notProvisioned.StatusCode);

        // A plain member of an organization that has no tenant row: also 404, which shows the role check runs after resolution.
        using var ghostMember = factory.CreateClientFor(["ghost-bakery"]);
        using var ghostMemberResponse = await SendAsync(ghostMember, method, path, "ghost-bakery");
        Assert.Equal(HttpStatusCode.NotFound, ghostMemberResponse.StatusCode);
    }

    [Theory]
    [MemberData(nameof(AdminEndpoints))]
    public async Task AnonymousCallerIsUnauthorized(string method, string path)
    {
        using var client = factory.CreateClient();

        using var response = await SendAsync(client, method, path, "bakery-a");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task EveryTenantEndpointOutsideTheMemberLevelListNeedsTheRole()
    {
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/", StringComparison.Ordinal) == true)
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => (Method: method, Pattern: endpoint.RoutePattern)))
            .ToList();
        var checkedRoutes = new List<string>();

        using var member = factory.CreateClientFor(["bakery-a"]);
        foreach (var (method, pattern) in endpoints)
        {
            var key = $"{method} {pattern.RawText}";
            if (MemberLevelRoutes.Contains(key) || TenantlessRoutes.Contains(key))
            {
                continue;
            }

            using var response = await SendAsync(member, method, Concrete(pattern), "bakery-a");

            Assert.True(
                response.StatusCode == HttpStatusCode.Forbidden,
                $"{key} answered {(int)response.StatusCode} to a plain member. Add RequireTenantAdmin() to it, or list it as member-level.");
            await AssertAdminRoleRequiredAsync(response);
            checkedRoutes.Add(key);
        }

        // The routes of this test's theory data are all found by the enumeration, so a renamed route cannot silently leave the check empty.
        foreach (var (method, path) in AdminRoutes)
        {
            Assert.Contains(checkedRoutes, route => route.StartsWith($"{method} ", StringComparison.Ordinal)
                && Matches(route[(method.Length + 1)..], path));
        }

        // Every listed exception still exists; a stale entry would hide a missing filter on a route that came back.
        var found = endpoints.Select(e => $"{e.Method} {e.Pattern.RawText}").ToHashSet(StringComparer.Ordinal);
        Assert.All(MemberLevelRoutes.Concat(TenantlessRoutes), route => Assert.Contains(route, found));
    }

    [Fact]
    public async Task MemberLevelRoutesStayOpenToAPlainMember()
    {
        using var member = factory.CreateClientFor(["bakery-a"]);

        using var me = await SendAsync(member, "GET", "/api/me", "bakery-a");
        using var tenant = await SendAsync(member, "GET", "/api/tenant", "bakery-a");

        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal(HttpStatusCode.OK, tenant.StatusCode);
    }

    private static string Concrete(RoutePattern pattern) =>
        "/" + string.Join('/', pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternParameterPart => "unknown",
            _ => string.Empty,
        }))));

    private static bool Matches(string pattern, string concretePath) =>
        pattern.Split('/').Length == concretePath.Split('/').Length
        && pattern.Split('/').Zip(concretePath.Split('/'))
            .All(pair => pair.First.StartsWith('{') || string.Equals(pair.First, pair.Second, StringComparison.Ordinal));

    private static async Task AssertAdminRoleRequiredAsync(HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("Tenant admin role required", problem.RootElement.GetProperty("title").GetString());
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path, string? tenant)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (tenant is not null)
        {
            request.Headers.Add("X-Tenant-Id", tenant);
        }

        if (method is "POST" or "PUT" or "PATCH")
        {
            // Bound before the endpoint filters run, so it has to be valid: a plan code that does not exist.
            request.Content = JsonContent.Create(new { planCode = "no-such-plan" });
        }

        return await client.SendAsync(request, Ct);
    }
}
