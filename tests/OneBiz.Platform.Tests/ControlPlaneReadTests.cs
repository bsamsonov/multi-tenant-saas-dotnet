using System.Net;
using System.Net.Http.Json;

namespace OneBiz.Platform.Tests;

public sealed class ControlPlaneReadTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PlansAreListedInCatalogOrder()
    {
        var client = factory.CreateClientFor(["bakery-a"]);

        var plans = await client.GetFromJsonAsync<List<PlanDto>>(new Uri("/api/plans", UriKind.Relative), Ct);

        Assert.NotNull(plans);
        Assert.Equal(["free", "growth", "pro", "business", "enterprise"], plans.Select(p => p.Code));
        Assert.Equal(["crm", "commerce"], plans[0].Modules);
    }

    [Theory]
    [InlineData("bakery-a", "free", "canary", new[] { "crm", "commerce" })]
    [InlineData("bakery-b", "growth", "stable", new[] { "crm", "commerce", "inventory", "website" })]
    public async Task CurrentTenantShowsItsActivePlan(string slug, string plan, string channel, string[] modules)
    {
        var client = factory.CreateClientFor(["bakery-a", "bakery-b"]);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", slug);

        var tenant = await client.GetFromJsonAsync<TenantDto>(new Uri("/api/tenant", UriKind.Relative), Ct);

        Assert.NotNull(tenant?.Plan);
        Assert.Equal(slug, tenant.Slug);
        Assert.Equal(channel, tenant.ReleaseChannel);
        Assert.Equal(plan, tenant.Plan.Code);
        Assert.Equal(modules, tenant.Plan.Modules);
    }

    [Fact]
    public async Task OrganizationWithoutTenantRowIsNotFound()
    {
        var client = factory.CreateClientFor(["bakery-z"]);

        var response = await client.GetAsync(new Uri("/api/tenant", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed record PlanDto(string Code, IReadOnlyList<string> Modules);

    private sealed record TenantDto(string Slug, string ReleaseChannel, ActivePlanDto? Plan);

    private sealed record ActivePlanDto(string Code, IReadOnlyList<string> Modules);
}
