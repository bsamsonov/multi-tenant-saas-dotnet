using System.Net;
using System.Net.Http.Json;

namespace OneBiz.Platform.Tests;

public sealed class TenantResolutionTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RequestWithoutTokenIsUnauthorized()
    {
        var response = await factory.CreateClient().GetAsync(new Uri("/api/me", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenForAnotherAudienceIsUnauthorized()
    {
        var client = factory.CreateClientFor(["bakery-a"], audience: "some-other-api");

        var response = await client.GetAsync(new Uri("/api/me", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RequestedTenantIsUsedWhenUserIsMember()
    {
        var client = factory.CreateClientFor(["bakery-a", "bakery-b"]);

        var me = await GetMeAsync(client, tenantHeader: "bakery-b");

        Assert.Equal("bakery-b", me.Tenant);
        Assert.Equal(["bakery-a", "bakery-b"], me.Tenants);
    }

    [Fact]
    public async Task RequestedTenantIsForbiddenWhenUserIsNotMember()
    {
        var client = factory.CreateClientFor(["bakery-a"]);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", "bakery-b");

        var response = await client.GetAsync(new Uri("/api/me", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task SingleMembershipIsUsedWithoutHeader()
    {
        var client = factory.CreateClientFor(["bakery-a"]);

        var me = await GetMeAsync(client, tenantHeader: null);

        Assert.Equal("bakery-a", me.Tenant);
    }

    [Fact]
    public async Task SeveralMembershipsWithoutHeaderIsBadRequest()
    {
        var client = factory.CreateClientFor(["bakery-a", "bakery-b"]);

        var response = await client.GetAsync(new Uri("/api/me", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task NoMembershipIsBadRequest()
    {
        var client = factory.CreateClientFor([]);

        var response = await client.GetAsync(new Uri("/api/me", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task<MeDto> GetMeAsync(HttpClient client, string? tenantHeader)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/me", UriKind.Relative));
        if (tenantHeader is not null)
        {
            request.Headers.Add("X-Tenant-Id", tenantHeader);
        }

        var response = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MeDto>(Ct))!;
    }

    private sealed record MeDto(string UserId, string? UserName, string Tenant, IReadOnlyList<string> Tenants);
}
