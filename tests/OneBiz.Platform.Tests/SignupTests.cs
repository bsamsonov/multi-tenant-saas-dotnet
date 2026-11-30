using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using OneBiz.Contracts;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Provisioning;
using Wolverine.Tracking;

namespace OneBiz.Platform.Tests;

public sealed class SignupTests : IClassFixture<PlatformApiFactory>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PlatformApiFactory _factory;

    public SignupTests(PlatformApiFactory factory)
    {
        _factory = factory;
        _factory.Organizations.Reset();
    }

    public void Dispose()
    {
        _factory.Organizations.Reset();
        _factory.Keycloak.Reset();
    }

    public static TheoryData<string?> InvalidSlugs => new()
    {
        "ab",
        "-abc",
        "abc-",
        "a--b",
        "ABC",
        new string('a', 41),
        "abc\n",
        (string?)null,
        "admin",
        "bff",
        "default",
        "host",
        "sites",
        "health",
        "alive",
        "signin-oidc",
        "signout-oidc",
        "signout-callback-oidc",
    };

    public static TheoryData<string?> InvalidNames => new()
    {
        "",
        "   ",
        new string('a', 101),
        (string?)null,
        "Acme\nCoffee",
    };

    [Fact]
    public async Task SignUpCreatesOrganizationTenantSubscriptionAndPublishesEvent()
    {
        var slug = NewSlug();
        using var client = _factory.CreateClientFor(["bakery-a"]);

        var (tracked, result) = await TrackSignUpAsync(client, slug, "  Acme Coffee  ");
        using var response = result;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal($"/api/tenants/{slug}", response.Headers.Location?.OriginalString);

        var body = await response.Content.ReadFromJsonAsync<SignupDto>(Ct);
        Assert.NotNull(body);
        Assert.Equal(7, body.Id.Version);
        Assert.Equal(slug, body.Slug);
        Assert.Equal("Acme Coffee", body.Name);
        Assert.Equal("free", body.Plan);

        await using var db = _factory.CreateOwnerContext();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == body.Id, Ct);
        Assert.Equal(slug, tenant.Slug);
        Assert.Equal("Acme Coffee", tenant.Name);
        Assert.Equal(ReleaseChannel.Stable, tenant.ReleaseChannel);
        Assert.Equal(PlatformApiFactory.Now, tenant.CreatedAt);

        var subscription = Assert.Single(
            await db.Subscriptions.IgnoreQueryFilters().Where(s => s.TenantId == body.Id).ToListAsync(Ct));
        Assert.Equal("free", subscription.PlanCode);
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
        Assert.Equal(PlatformApiFactory.Now, subscription.StartedAt);
        Assert.Null(subscription.EndedAt);

        var org = Assert.Single(_factory.Organizations.Created);
        Assert.Equal(slug, org.Slug);
        Assert.Equal("Acme Coffee", org.Name);
        var admin = Assert.Single(_factory.Organizations.AddedAdmins);
        Assert.Equal(org.Id, admin.OrganizationId);
        Assert.Equal("user-1", admin.UserId);
        Assert.Empty(_factory.Organizations.Deleted);

        var envelope = Assert.Single(tracked.Sent.Envelopes(), e => e.Message is TenantCreated);
        var @event = Assert.IsType<TenantCreated>(envelope.Message);
        Assert.Equal(7, @event.EventId.Version);
        Assert.Equal(body.Id, @event.TenantId);
        Assert.Equal(PlatformApiFactory.Now, @event.OccurredAt);
        Assert.Equal(EventTypes.TenantCreated, envelope.MessageType);
        Assert.Equal(EventTypes.TenantCreated, @event.Type);
        Assert.Equal(new TenantCreatedPayload(slug, "Acme Coffee", "free", "user-1"), @event.Payload);
    }

    [Fact]
    public async Task UserWithoutAnyTenantCanSignUp()
    {
        var slug = NewSlug();
        using var client = _factory.CreateClientFor([]);

        using var response = await SignUpAsync(client, slug, "First Business");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<SignupDto>(Ct);
        Assert.NotNull(body);
        Assert.Equal(slug, body.Slug);
        Assert.Equal("First Business", body.Name);
        Assert.Equal("free", body.Plan);

        await using var db = _factory.CreateOwnerContext();
        Assert.True(await db.Tenants.AnyAsync(t => t.Id == body.Id, Ct));
    }

    [Theory]
    [MemberData(nameof(InvalidSlugs))]
    public async Task InvalidSlugIsRejectedWithoutCallingDirectory(string? slug)
    {
        using var client = _factory.CreateClientFor([]);

        using var response = await SignUpAsync(client, slug, "Valid Name");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty("slug", out _));
        AssertNoDirectoryCalls();

        if (slug is not null)
        {
            await using var db = _factory.CreateOwnerContext();
            Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
        }
    }

    [Theory]
    [MemberData(nameof(InvalidNames))]
    public async Task InvalidNameIsRejectedWithoutCallingDirectory(string? name)
    {
        var slug = NewSlug();
        using var client = _factory.CreateClientFor([]);

        using var response = await SignUpAsync(client, slug, name);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty("name", out _));
        AssertNoDirectoryCalls();

        await using var db = _factory.CreateOwnerContext();
        Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
    }

    [Fact]
    public async Task ExistingTenantSlugReturnsConflictWithoutCallingDirectory()
    {
        using var client = _factory.CreateClientFor([]);

        using var response = await SignUpAsync(client, "bakery-a", "Another Bakery");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Tenant slug is taken", problem.GetProperty("title").GetString());
        AssertNoDirectoryCalls();
    }

    [Fact]
    public async Task DirectoryConflictReturnsConflictWithoutCompensation()
    {
        var slug = NewSlug();
        _factory.Organizations.CreateThrows = new OrganizationExistsException(slug);
        using var client = _factory.CreateClientFor([]);

        var (tracked, result) = await TrackSignUpAsync(client, slug, "Acme Coffee");
        using var response = result;

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Tenant slug is taken", problem.GetProperty("title").GetString());
        AssertNoDirectoryCalls();
        Assert.Empty(tracked.Sent.MessagesOf<TenantCreated>());

        await using var db = _factory.CreateOwnerContext();
        Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
    }

    [Fact]
    public async Task DirectoryCreateFailureReturnsBadGateway()
    {
        var slug = NewSlug();
        _factory.Organizations.CreateThrows = new OrganizationDirectoryException("Keycloak rejected the request");
        using var client = _factory.CreateClientFor([]);

        using var response = await SignUpAsync(client, slug, "Acme Coffee");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        AssertNoDirectoryCalls();

        await using var db = _factory.CreateOwnerContext();
        Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
    }

    [Fact]
    public async Task AddAdminFailureCompensatesOrganizationAndReturnsBadGateway()
    {
        var slug = NewSlug();
        _factory.Organizations.AddAdminThrows = new OrganizationDirectoryException("Keycloak failed to add the admin");
        using var client = _factory.CreateClientFor([]);

        var (tracked, result) = await TrackSignUpAsync(client, slug, "Acme Coffee");
        using var response = result;

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var org = Assert.Single(_factory.Organizations.Created);
        Assert.Empty(_factory.Organizations.AddedAdmins);
        Assert.Equal([org.Id], _factory.Organizations.Deleted);
        Assert.Empty(tracked.Sent.MessagesOf<TenantCreated>());

        await using var db = _factory.CreateOwnerContext();
        Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
    }

    [Fact]
    public async Task DatabaseFailureCompensatesOrganizationAndReturnsInternalServerError()
    {
        var slug = NewSlug();
        using var client = _factory.CreateClientFor([]);
        _factory.CommandInterceptor = new FailingProvisionInterceptor();
        try
        {
            var (tracked, result) = await TrackSignUpAsync(client, slug, "Acme Coffee");
            using var response = result;

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var org = Assert.Single(_factory.Organizations.Created);
            Assert.Equal([org.Id], _factory.Organizations.Deleted);
            Assert.Empty(tracked.Sent.MessagesOf<TenantCreated>());

            await using var db = _factory.CreateOwnerContext();
            Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
        }
        finally
        {
            _factory.CommandInterceptor = null;
        }
    }

    [Fact]
    public async Task SlugRaceInDatabaseCompensatesOrganizationAndReturnsConflict()
    {
        var slug = NewSlug();
        using var client = _factory.CreateClientFor([]);
        _factory.CommandInterceptor = new SlugRaceInterceptor(_factory, slug);
        try
        {
            var (tracked, result) = await TrackSignUpAsync(client, slug, "Acme Coffee");
            using var response = result;

            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal("Tenant slug is taken", problem.GetProperty("title").GetString());

            var org = Assert.Single(_factory.Organizations.Created);
            Assert.Equal([org.Id], _factory.Organizations.Deleted);
            Assert.Empty(tracked.Sent.MessagesOf<TenantCreated>());

            await using var db = _factory.CreateOwnerContext();
            var winner = await db.Tenants.SingleAsync(t => t.Slug == slug, Ct);
            Assert.Equal("Concurrent Winner", winner.Name);
            Assert.Empty(await db.Subscriptions.IgnoreQueryFilters().Where(s => s.TenantId == winner.Id).ToListAsync(Ct));
        }
        finally
        {
            _factory.CommandInterceptor = null;
        }
    }

    [Fact]
    public async Task CompensationFailureStillReturnsBadGatewayWhenAddAdminFails()
    {
        var slug = NewSlug();
        _factory.Organizations.AddAdminThrows = new OrganizationDirectoryException("add admin failed");
        _factory.Organizations.DeleteThrows = new OrganizationDirectoryException("delete failed");
        using var client = _factory.CreateClientFor([]);

        using var response = await SignUpAsync(client, slug, "Acme Coffee");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var org = Assert.Single(_factory.Organizations.Created);
        Assert.Equal([org.Id], _factory.Organizations.Deleted);

        await using var db = _factory.CreateOwnerContext();
        Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
    }

    [Fact]
    public async Task CompensationFailureStillReturnsInternalServerErrorWhenDatabaseFails()
    {
        var slug = NewSlug();
        _factory.Organizations.DeleteThrows = new OrganizationDirectoryException("delete failed");
        using var client = _factory.CreateClientFor([]);
        _factory.CommandInterceptor = new FailingProvisionInterceptor();
        try
        {
            using var response = await SignUpAsync(client, slug, "Acme Coffee");

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var org = Assert.Single(_factory.Organizations.Created);
            Assert.Equal([org.Id], _factory.Organizations.Deleted);

            await using var db = _factory.CreateOwnerContext();
            Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
        }
        finally
        {
            _factory.CommandInterceptor = null;
        }
    }

    [Fact]
    public async Task TokenWithoutSubjectIsForbiddenWithoutCallingDirectory()
    {
        var slug = NewSlug();
        using var client = _factory.CreateClientFor([], subject: null);

        using var response = await SignUpAsync(client, slug, "Acme Coffee");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Signup requires a user identity", problem.GetProperty("title").GetString());
        AssertNoDirectoryCalls();

        await using var db = _factory.CreateOwnerContext();
        Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
    }

    [Fact]
    public async Task SignUpStoresVerifiedEmailAsNotificationEmail()
    {
        var slug = NewSlug();
        using var client = _factory.CreateClientFor([], email: "owner@acme.test", emailVerified: true);

        using var response = await SignUpAsync(client, slug, "Acme Verified");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await using var db = _factory.CreateOwnerContext();
        var email = await db.TenantNotificationSettings.IgnoreQueryFilters()
            .Join(db.Tenants, s => s.TenantId, t => t.Id, (s, t) => new { t.Slug, s.Email })
            .Where(x => x.Slug == slug)
            .Select(x => x.Email)
            .SingleAsync(Ct);
        Assert.Equal("owner@acme.test", email);
    }

    [Fact]
    public async Task SignUpStoresNoNotificationSettingsWhenEmailIsNotVerified()
    {
        var slug = NewSlug();
        using var client = _factory.CreateClientFor([], email: "unverified@acme.test", emailVerified: false);

        using var response = await SignUpAsync(client, slug, "Acme Unverified");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await using var db = _factory.CreateOwnerContext();
        var tenantId = await db.Tenants.Where(t => t.Slug == slug).Select(t => t.Id).SingleAsync(Ct);
        Assert.False(await db.TenantNotificationSettings.IgnoreQueryFilters().AnyAsync(s => s.TenantId == tenantId, Ct));
    }

    [Fact]
    public async Task CreatorBecomesAdminThroughTheAdminsGroupOfTheirOrganizationOnly()
    {
        var slug = NewSlug();
        UseKeycloakDirectory();
        using var client = _factory.CreateClientFor([]);

        var (tracked, result) = await TrackSignUpAsync(client, slug, "Acme Coffee");
        using var response = result;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Single(tracked.Sent.MessagesOf<TenantCreated>());
        var organization = Assert.Single(_factory.Keycloak.Organizations.Values);
        Assert.Equal(slug, organization.Alias);
        Assert.Equal(["user-1"], organization.Members);
        var group = Assert.Single(organization.Groups.Values);
        Assert.Equal("admins", group.Name);
        Assert.Equal(["tenant-admin"], group.RealmRoles);
        Assert.Equal(["user-1"], group.Members);
        Assert.Empty(_factory.Organizations.Deleted);
    }

    public static TheoryData<string, string> FailingAdminSteps => new()
    {
        { "POST", "/members" },
        { "POST", "/groups" },
        { "GET", "/roles/tenant-admin" },
        { "POST", "/role-mappings/realm" },
        { "PUT", "/groups/" },
    };

    [Theory]
    [MemberData(nameof(FailingAdminSteps))]
    public async Task FailureAtAnyAdminStepDeletesTheOrganizationAndReturnsBadGateway(string method, string pathPart)
    {
        var slug = NewSlug();
        UseKeycloakDirectory();
        _factory.Keycloak.FailAdminCalls(
            call => call.Method.Method == method && call.Path.Contains(pathPart, StringComparison.Ordinal),
            HttpStatusCode.InternalServerError);
        using var client = _factory.CreateClientFor([]);

        var (tracked, result) = await TrackSignUpAsync(client, slug, "Acme Coffee");
        using var response = result;

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var created = Assert.Single(_factory.Organizations.Created);
        Assert.Equal([created.Id], _factory.Organizations.Deleted);
        Assert.Empty(_factory.Keycloak.Organizations);
        Assert.Empty(tracked.Sent.MessagesOf<TenantCreated>());
        await using var db = _factory.CreateOwnerContext();
        Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug, Ct));
    }

    [Fact]
    public async Task ConflictOnTheGroupMemberStepCountsAsSuccess()
    {
        var slug = NewSlug();
        UseKeycloakDirectory();
        _factory.Keycloak.FailAdminCalls(
            call => call.Method == HttpMethod.Put && call.Path.Contains("/groups/", StringComparison.Ordinal),
            HttpStatusCode.Conflict);
        using var client = _factory.CreateClientFor([]);

        var (_, result) = await TrackSignUpAsync(client, slug, "Acme Coffee");
        using var response = result;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Empty(_factory.Organizations.Deleted);
    }

    /// <summary>Runs the real Keycloak client against <see cref="FakeKeycloak"/> behind the signup endpoint.</summary>
    private void UseKeycloakDirectory() => _factory.Organizations.Backend = new KeycloakOrganizations(
        new HttpClient(_factory.Keycloak),
        new KeycloakTokenCache(TimeProvider.System),
        Options.Create(new KeycloakProvisionerOptions
        {
            AdminUrl = new Uri("https://keycloak.test"),
            Realm = FakeKeycloak.Realm,
            ClientId = "onebiz-provisioner",
            ClientSecret = "provisioner-test-secret",
        }));

    private void AssertNoDirectoryCalls()
    {
        Assert.Empty(_factory.Organizations.Created);
        Assert.Empty(_factory.Organizations.AddedAdmins);
        Assert.Empty(_factory.Organizations.Deleted);
    }

    private static string NewSlug() => "t-" + Guid.NewGuid().ToString("N")[..10];

    private static Task<HttpResponseMessage> SignUpAsync(HttpClient client, string? slug, string? name) =>
        client.PostAsJsonAsync(new Uri("/api/tenants", UriKind.Relative), new { slug, name }, Ct);

    private async Task<(ITrackedSession Tracked, HttpResponseMessage Response)> TrackSignUpAsync(
        HttpClient client, string slug, string name)
    {
        HttpResponseMessage? response = null;
        try
        {
            var tracked = await _factory.Services.TrackActivity()
                .ExecuteAndWaitAsync(async Task (_) => { response = await SignUpAsync(client, slug, name); });
            return (tracked, response!);
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    private sealed record SignupDto(Guid Id, string Slug, string Name, string Plan);

    private sealed class FailingProvisionInterceptor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("provision_tenant", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Simulated database failure");
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Inserts a competing tenant right before <c>provision_tenant</c> runs, forcing a unique-index race.</summary>
    private sealed class SlugRaceInterceptor(PlatformApiFactory factory, string slug) : DbCommandInterceptor
    {
        private int _inserted;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("provision_tenant", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _inserted, 1) == 0)
            {
                await using var db = factory.CreateOwnerContext();
                db.Tenants.Add(new Tenant { Slug = slug, Name = "Concurrent Winner", CreatedAt = PlatformApiFactory.Now });
                await db.SaveChangesAsync(cancellationToken);
            }

            return result;
        }
    }
}
