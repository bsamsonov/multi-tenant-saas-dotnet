using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OneBiz.Platform.Provisioning;

namespace OneBiz.Platform.Tests;

public sealed class KeycloakOrganizationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TokenIsCachedUntilRefreshMarginThenRenewed()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));
        handler.Enqueue(() => TokenResponse("token-2", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache);

        await client.DeleteAsync("org-1", Ct);
        await client.DeleteAsync("org-2", Ct);

        Assert.Equal(3, handler.Requests.Count);
        var tokenRequest = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, tokenRequest.Method);
        Assert.Equal("https://kc.test/realms/onebiz/protocol/openid-connect/token", tokenRequest.Uri?.AbsoluteUri);
        var form = ParseForm(tokenRequest.Body);
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal("onebiz-provisioner", form["client_id"]);
        Assert.Equal("provisioner-secret", form["client_secret"]);
        Assert.Equal("Bearer token-1", handler.Requests[1].Authorization);
        Assert.Equal("Bearer token-1", handler.Requests[2].Authorization);

        time.Advance(TimeSpan.FromSeconds(300) - KeycloakTokenCache.RefreshMargin);
        await client.DeleteAsync("org-3", Ct);

        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal("https://kc.test/realms/onebiz/protocol/openid-connect/token", handler.Requests[3].Uri?.AbsoluteUri);
        Assert.Equal("Bearer token-2", handler.Requests[4].Authorization);
    }

    [Fact]
    public async Task UnauthorizedAdminCallInvalidatesTokenAndRetriesOnce()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("stale-token", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        handler.Enqueue(() => TokenResponse("fresh-token", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache);

        await client.DeleteAsync("org-1", Ct);

        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal("Bearer stale-token", handler.Requests[1].Authorization);
        Assert.Equal("Bearer fresh-token", handler.Requests[3].Authorization);
    }

    [Fact]
    public async Task RepeatedUnauthorizedStopsAfterOneRetry()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        handler.Enqueue(() => TokenResponse("token-2", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache);

        await Assert.ThrowsAsync<OrganizationDirectoryException>(() => client.DeleteAsync("org-1", Ct));
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task CreateSendsExpectedJsonAndParsesIdFromLocation()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Created);
            response.Headers.Location = new Uri("https://kc.test/admin/realms/onebiz/organizations/org-123");
            return response;
        });

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache);

        var id = await client.CreateAsync("acme-coffee", "Acme Coffee", Ct);

        Assert.Equal("org-123", id);
        var request = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://kc.test/admin/realms/onebiz/organizations", request.Uri?.AbsoluteUri);

        using var body = JsonDocument.Parse(request.Body);
        var root = body.RootElement;
        Assert.Equal("acme-coffee", root.GetProperty("name").GetString());
        Assert.Equal("acme-coffee", root.GetProperty("alias").GetString());
        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal("Acme Coffee", root.GetProperty("description").GetString());
    }

    [Fact]
    public async Task CreateConflictThrowsOrganizationExistsException()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Conflict));

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache);

        await Assert.ThrowsAsync<OrganizationExistsException>(() => client.CreateAsync("acme-coffee", "Acme Coffee", Ct));
    }

    [Fact]
    public async Task CreateServerErrorThrowsWithoutLeakingResponseBody()
    {
        const string secretBody = "internal-keycloak-error-detail-xyz";
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(secretBody, Encoding.UTF8, "text/plain"),
        });

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache);

        var error = await Assert.ThrowsAsync<OrganizationDirectoryException>(
            () => client.CreateAsync("acme-coffee", "Acme Coffee", Ct));

        Assert.DoesNotContain(secretBody, error.Message, StringComparison.Ordinal);
        Assert.Contains("500", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateWithoutLocationThrowsOrganizationDirectoryException()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Created));

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache);

        await Assert.ThrowsAsync<OrganizationDirectoryException>(
            () => client.CreateAsync("acme-coffee", "Acme Coffee", Ct));
    }

    [Fact]
    public async Task AddAdminAddsTheMemberCreatesTheGroupMapsTheRoleAndPutsTheUserIntoTheGroupInThatOrder()
    {
        using var handler = new StubHandler();
        EnqueueAdminSteps(handler, upTo: 5);
        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(TimeProvider.System);
        var client = CreateClient(http, cache);

        await client.AddAdminAsync("org-1", "user-42", Ct);

        Assert.Equal(6, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(1), request => Assert.Equal("Bearer token-1", request.Authorization));

        var member = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, member.Method);
        Assert.Equal("https://kc.test/admin/realms/onebiz/organizations/org-1/members", member.Uri?.AbsoluteUri);
        Assert.Equal("\"user-42\"", member.Body);

        // The role is not sent inline: Keycloak ignores it there, it is mapped as its own step.
        var group = handler.Requests[2];
        Assert.Equal(HttpMethod.Post, group.Method);
        Assert.Equal("https://kc.test/admin/realms/onebiz/organizations/org-1/groups", group.Uri?.AbsoluteUri);
        Assert.Equal("""{"name":"admins"}""", group.Body);

        var role = handler.Requests[3];
        Assert.Equal(HttpMethod.Get, role.Method);
        Assert.Equal("https://kc.test/admin/realms/onebiz/roles/tenant-admin", role.Uri?.AbsoluteUri);

        var mapping = handler.Requests[4];
        Assert.Equal(HttpMethod.Post, mapping.Method);
        Assert.Equal(
            "https://kc.test/admin/realms/onebiz/organizations/org-1/groups/group-1/role-mappings/realm", mapping.Uri?.AbsoluteUri);
        Assert.Equal("""[{"id":"role-1","name":"tenant-admin"}]""", mapping.Body);

        var membership = handler.Requests[5];
        Assert.Equal(HttpMethod.Put, membership.Method);
        Assert.Equal(
            "https://kc.test/admin/realms/onebiz/organizations/org-1/groups/group-1/members/user-42", membership.Uri?.AbsoluteUri);
    }

    [Fact]
    public async Task AddAdminTakesTheGroupIdFromLocationWhenTheBodyHasNone()
    {
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));
        handler.Enqueue(() => GroupCreated(body: null, location: "https://kc.test/admin/realms/onebiz/organizations/org-1/groups/group-9"));
        handler.Enqueue(RoleResponse);
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(TimeProvider.System);

        await CreateClient(http, cache).AddAdminAsync("org-1", "user-42", Ct);

        Assert.EndsWith("/groups/group-9/role-mappings/realm", handler.Requests[4].Uri?.AbsolutePath, StringComparison.Ordinal);
        Assert.EndsWith("/groups/group-9/members/user-42", handler.Requests[5].Uri?.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AlreadyBeingAMemberOrAGroupMemberCountsAsSuccess()
    {
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Conflict));
        handler.Enqueue(() => GroupCreated("group-1"));
        handler.Enqueue(RoleResponse);
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));
        // A retried PUT whose first attempt was applied.
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Conflict));
        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(TimeProvider.System);

        await CreateClient(http, cache).AddAdminAsync("org-1", "user-42", Ct);

        Assert.Equal(6, handler.Requests.Count);
    }

    [Theory]
    [InlineData(0, "add organization member")]
    [InlineData(1, "create organization group")]
    [InlineData(2, "read the tenant-admin role")]
    [InlineData(3, "map the tenant-admin role")]
    [InlineData(4, "add the user to the organization group")]
    public async Task FailureAtAnyStepThrowsWithoutLeakingTheResponseBodyAndStopsThere(int failingStep, string operation)
    {
        const string secretBody = "internal-keycloak-error-detail-xyz";
        using var handler = new StubHandler();
        EnqueueAdminSteps(handler, upTo: failingStep);
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(secretBody, Encoding.UTF8, "text/plain"),
        });
        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(TimeProvider.System);

        var error = await Assert.ThrowsAsync<OrganizationDirectoryException>(
            () => CreateClient(http, cache).AddAdminAsync("org-1", "user-42", Ct));

        Assert.Equal(failingStep + 2, handler.Requests.Count);
        Assert.Contains(operation, error.Message, StringComparison.Ordinal);
        Assert.Contains("500", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretBody, error.Message, StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task AddAdminNotAMemberOfTheOrganizationFailsAtTheGroupMemberStep()
    {
        using var handler = new StubHandler();
        EnqueueAdminSteps(handler, upTo: 4);
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadRequest));
        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(TimeProvider.System);

        await Assert.ThrowsAsync<OrganizationDirectoryException>(() => CreateClient(http, cache).AddAdminAsync("org-1", "user-42", Ct));
    }

    [Fact]
    public async Task DuplicateGroupIsAFailureBecauseTheOrganizationIsNew()
    {
        using var handler = new StubHandler();
        EnqueueAdminSteps(handler, upTo: 1);
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.Conflict));
        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(TimeProvider.System);

        await Assert.ThrowsAsync<OrganizationDirectoryException>(() => CreateClient(http, cache).AddAdminAsync("org-1", "user-42", Ct));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData("""{"name":"tenant-admin"}""")]
    [InlineData("""{"id":"role-1"}""")]
    [InlineData("""[]""")]
    [InlineData("not json")]
    public async Task UnusableRoleRepresentationFailsBeforeAnythingIsMapped(string body)
    {
        using var handler = new StubHandler();
        EnqueueAdminSteps(handler, upTo: 2);
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(TimeProvider.System);

        var error = await Assert.ThrowsAsync<OrganizationDirectoryException>(
            () => CreateClient(http, cache).AddAdminAsync("org-1", "user-42", Ct));

        Assert.DoesNotContain(body, error.Message, StringComparison.Ordinal);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("""{"other":1}""", null)]
    [InlineData("not json", null)]
    public async Task GroupWithoutAnIdOrLocationFails(string? body, string? location)
    {
        using var handler = new StubHandler();
        EnqueueAdminSteps(handler, upTo: 1);
        handler.Enqueue(() => GroupCreated(body, location));
        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(TimeProvider.System);

        await Assert.ThrowsAsync<OrganizationDirectoryException>(() => CreateClient(http, cache).AddAdminAsync("org-1", "user-42", Ct));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task AddAdminOfAMissingOrganizationFails()
    {
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(TimeProvider.System);

        await Assert.ThrowsAsync<OrganizationDirectoryException>(() => CreateClient(http, cache).AddAdminAsync("org-1", "user-42", Ct));
    }

    /// <summary>The token response and the successful answers of the first <paramref name="upTo"/> steps of AddAdminAsync.</summary>
    private static void EnqueueAdminSteps(StubHandler handler, int upTo)
    {
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        Func<HttpResponseMessage>[] steps =
        [
            () => new HttpResponseMessage(HttpStatusCode.NoContent),
            () => GroupCreated("group-1"),
            RoleResponse,
            () => new HttpResponseMessage(HttpStatusCode.NoContent),
            () => new HttpResponseMessage(HttpStatusCode.NoContent),
        ];
        foreach (var step in steps.Take(upTo))
        {
            handler.Enqueue(step);
        }
    }

    private static HttpResponseMessage GroupCreated(string? id) =>
        GroupCreated(id is null ? null : $$"""{"id":"{{id}}"}""", $"https://kc.test/admin/realms/onebiz/organizations/org-1/groups/{id}");

    private static HttpResponseMessage GroupCreated(string? body, string? location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Created);
        if (body is not null)
        {
            response.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (location is not null)
        {
            response.Headers.Location = new Uri(location);
        }

        return response;
    }

    // The fields Keycloak returns besides id and name are ignored.
    private static HttpResponseMessage RoleResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            """{"id":"role-1","name":"tenant-admin","description":"Tenant administrator","composite":false,"clientRole":false,"containerId":"onebiz"}""",
            Encoding.UTF8, "application/json"),
    };

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task DeleteAcceptsNoContentAndNotFound(HttpStatusCode status)
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(status));

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache);

        await client.DeleteAsync("org-1", Ct);

        var request = handler.Requests[1];
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("https://kc.test/admin/realms/onebiz/organizations/org-1", request.Uri?.AbsoluteUri);
    }

    [Fact]
    public async Task DeleteServerErrorThrowsOrganizationDirectoryException()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache);

        await Assert.ThrowsAsync<OrganizationDirectoryException>(() => client.DeleteAsync("org-1", Ct));
    }

    [Theory]
    [InlineData("https://kc.test/admin/realms/onebiz/organizations/org-123", "org-123")]
    [InlineData("/admin/realms/onebiz/organizations/org-123", "org-123")]
    [InlineData("https://kc.test/admin/realms/onebiz/organizations/org-123/", "org-123")]
    [InlineData("https://kc.test/admin/realms/onebiz/users/org-123", null)]
    [InlineData("https://kc.test/admin/realms/onebiz/organizations/", null)]
    [InlineData(null, null)]
    public void OrganizationIdExtractsIdOnlyFromOrganizationLocations(string? location, string? expected)
    {
        var uri = location is null ? null : new Uri(location, UriKind.RelativeOrAbsolute);

        Assert.Equal(expected, KeycloakOrganizations.OrganizationId(uri));
    }

    [Fact]
    public async Task AdminUrlWithPathPrefixKeepsThePrefix()
    {
        var time = new AdjustableTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        using var handler = new StubHandler();
        handler.Enqueue(() => TokenResponse("token-1", expiresIn: 300));
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.NoContent));

        using var http = new HttpClient(handler);
        using var cache = new KeycloakTokenCache(time);
        var client = CreateClient(http, cache, adminUrl: "https://kc.test/auth");

        await client.DeleteAsync("org-1", Ct);

        Assert.Equal("https://kc.test/auth/realms/onebiz/protocol/openid-connect/token", handler.Requests[0].Uri?.AbsoluteUri);
        Assert.Equal("https://kc.test/auth/admin/realms/onebiz/organizations/org-1", handler.Requests[1].Uri?.AbsoluteUri);
    }

    private static KeycloakOrganizations CreateClient(
        HttpClient http, KeycloakTokenCache cache, string adminUrl = "https://kc.test") =>
        new(http, cache, Options.Create(new KeycloakProvisionerOptions
        {
            AdminUrl = new Uri(adminUrl),
            Realm = "onebiz",
            ClientId = "onebiz-provisioner",
            ClientSecret = "provisioner-secret",
        }));

    private static HttpResponseMessage TokenResponse(string accessToken, int expiresIn) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { access_token = accessToken, expires_in = expiresIn }),
        };

    private static Dictionary<string, string> ParseForm(string body) =>
        body.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                parts => Uri.UnescapeDataString(parts[0]),
                parts => parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty,
                StringComparer.Ordinal);

    private sealed record RecordedRequest(HttpMethod Method, Uri? Uri, string? Authorization, string Body);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public List<RecordedRequest> Requests { get; } = [];

        public void Enqueue(Func<HttpResponseMessage> factory) => _responses.Enqueue(factory);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method, request.RequestUri, request.Headers.Authorization?.ToString(), body));
            return _responses.Dequeue()();
        }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
