using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Entitlements;
using Wolverine;

namespace OneBiz.Gateway.Tests;

/// <summary>
/// <c>POST /bff/tenant</c> and the session around it, with the real cookie handler, ticket store and session tenant store
/// over an in-memory cache. "Tabs" are clients that send the same cookie by hand.
/// </summary>
public sealed class TenantSwitchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LoginSelectsTheFirstTenantAndKeepsItOutOfTheStoredTicket()
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();
        var cookie = await SessionGateway.LoginAsync(client, "bakery-b", "bakery-a");

        var user = await SessionGateway.GetUserAsync(client, cookie);

        Assert.Equal("bakery-a", user.GetProperty("tenant").GetString());
        Assert.Equal(["bakery-a", "bakery-b"], user.GetProperty("tenants").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(1, gateway.Cache.Writes("onebiz:session-tenant:"));
    }

    [Fact]
    public async Task UserTellsTheShellWhetherTheUserIsTenantAdminInTheSelectedTenant()
    {
        // The role is granted per organization: admin of bakery-a, plain member of bakery-b.
        var adminOfA = EntitlementTestSession.CreateAccessToken(
            """{"organization":{"bakery-a":{"realm_access":{"roles":["tenant-admin"]},"groups":["/admins"]},"bakery-b":{"groups":[]}}}""");
        var member = EntitlementTestSession.CreateAccessToken("""{"organization":{"bakery-a":{"groups":[]},"bakery-b":{"groups":[]}}}""");
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();

        var adminCookie = await SessionGateway.LoginWithTokenAsync(client, adminOfA, "bakery-a", "bakery-b");
        var memberCookie = await SessionGateway.LoginWithTokenAsync(client, member, "bakery-a", "bakery-b");
        var noTokenCookie = await SessionGateway.LoginAsync(client, "bakery-a");

        Assert.True((await SessionGateway.GetUserAsync(client, adminCookie)).GetProperty("isTenantAdmin").GetBoolean());
        Assert.False((await SessionGateway.GetUserAsync(client, memberCookie)).GetProperty("isTenantAdmin").GetBoolean());
        // A session without a stored access token is no admin (never an error).
        Assert.False((await SessionGateway.GetUserAsync(client, noTokenCookie)).GetProperty("isTenantAdmin").GetBoolean());

        // After a switch the same session answers for the new tenant: the shell has to refetch /bff/user.
        using var switched = await SessionGateway.SwitchAsync(client, adminCookie, "bakery-b");
        Assert.Equal(HttpStatusCode.NoContent, switched.StatusCode);
        var inB = await SessionGateway.GetUserAsync(client, adminCookie);
        Assert.Equal("bakery-b", inB.GetProperty("tenant").GetString());
        Assert.False(inB.GetProperty("isTenantAdmin").GetBoolean());

        using var back = await SessionGateway.SwitchAsync(client, adminCookie, "bakery-a");
        Assert.Equal(HttpStatusCode.NoContent, back.StatusCode);
        Assert.True((await SessionGateway.GetUserAsync(client, adminCookie)).GetProperty("isTenantAdmin").GetBoolean());
    }

    [Theory]
    [InlineData("""{"organization":["bakery-a","bakery-b"],"realm_access":{"roles":["tenant-admin"]}}""")]
    [InlineData("""{"organization":{"bakery-a":{"groups":[]}},"realm_access":{"roles":["tenant-admin"]}}""")]
    public async Task TopLevelRealmRoleDoesNotMakeAnAdminAndNoSelectedTenantMeansNoAdmin(string payload)
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();

        var cookie = await SessionGateway.LoginWithTokenAsync(client, EntitlementTestSession.CreateAccessToken(payload), "bakery-a");
        Assert.False((await SessionGateway.GetUserAsync(client, cookie)).GetProperty("isTenantAdmin").GetBoolean());

        // No tenant selected (no membership in the cookie principal): false, even if the token carries the role.
        var adminToken = EntitlementTestSession.CreateAccessToken(
            """{"organization":{"bakery-a":{"realm_access":{"roles":["tenant-admin"]}}}}""");
        var noTenantCookie = await SessionGateway.LoginWithTokenAsync(client, adminToken);
        var user = await SessionGateway.GetUserAsync(client, noTenantCookie);
        Assert.Equal(JsonValueKind.Null, user.GetProperty("tenant").ValueKind);
        Assert.False(user.GetProperty("isTenantAdmin").GetBoolean());
    }

    [Fact]
    public async Task SwitchSelectsTheTenantWithoutRewritingTheTicket()
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();
        var cookie = await SessionGateway.LoginAsync(client, "bakery-a", "bakery-b");
        var ticketWrites = gateway.Cache.Writes("onebiz:session:");

        using var response = await SessionGateway.SwitchAsync(client, cookie, "bakery-b");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("bakery-b", (await SessionGateway.GetUserAsync(client, cookie)).GetProperty("tenant").GetString());
        Assert.Equal(ticketWrites, gateway.Cache.Writes("onebiz:session:"));
        Assert.Equal(2, gateway.Cache.Writes("onebiz:session-tenant:"));
    }

    [Fact]
    public async Task SwitchingToTheSelectedTenantIsANoOp()
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();
        var cookie = await SessionGateway.LoginAsync(client, "bakery-a", "bakery-b");
        var selectionWrites = gateway.Cache.Writes("onebiz:session-tenant:");

        using var response = await SessionGateway.SwitchAsync(client, cookie, "bakery-a");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(selectionWrites, gateway.Cache.Writes("onebiz:session-tenant:"));
    }

    [Fact]
    public async Task SwitchToATenantTheUserDoesNotBelongToIsForbiddenAndChangesNothing()
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();
        var cookie = await SessionGateway.LoginAsync(client, "bakery-a", "bakery-b");

        using var response = await SessionGateway.SwitchAsync(client, cookie, "bakery-z");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("bakery-a", (await SessionGateway.GetUserAsync(client, cookie)).GetProperty("tenant").GetString());
    }

    [Theory]
    [InlineData("""{"tenant":""}""")]
    [InlineData("""{"tenant":"   "}""")]
    [InlineData("""{"tenant":null}""")]
    [InlineData("{}")]
    public async Task SwitchWithoutATenantIsABadRequest(string body)
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();
        var cookie = await SessionGateway.LoginAsync(client, "bakery-a", "bakery-b");

        using var response = await SessionGateway.SendAsync(client, HttpMethod.Post, "/bff/tenant", cookie,
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bakery-a", (await SessionGateway.GetUserAsync(client, cookie)).GetProperty("tenant").GetString());
    }

    [Fact]
    public async Task SwitchOnASessionWithoutAnIdAsksToLogInAgain()
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();
        var cookie = await SessionGateway.LoginAsync(client, withSessionId: false, "bakery-a", "bakery-b");

        using var response = await SessionGateway.SwitchAsync(client, cookie, "bakery-b");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, gateway.Cache.Writes("onebiz:session-tenant:"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALoginOnARequestThatStillCarriesTheOldCookieStartsInTheFirstTenantOfTheNewLogin(bool oldTicketIsGone)
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();
        var oldCookie = await SessionGateway.LoginAsync(client, "bakery-a", "bakery-b");
        if (oldTicketIsGone)
        {
            // The session expired or was ended elsewhere while the browser kept its cookie.
            Assert.True(await gateway.RemoveSessionAsync("keycloak-sid"));
        }

        // The cookie handler renews the ticket under the old key on such a request (it does not store a new one).
        var newCookie = await SessionGateway.ReLoginAsync(client, oldCookie, "bakery-b");

        var user = await SessionGateway.GetUserAsync(client, newCookie);
        Assert.Equal("bakery-b", user.GetProperty("tenant").GetString());
    }

    [Fact]
    public async Task ASessionWithoutAnIdIsNotAuthenticated()
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();
        var cookie = await SessionGateway.LoginAsync(client, withSessionId: false, "bakery-a");

        using var response = await SessionGateway.SendAsync(client, HttpMethod.Get, "/bff/user", cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task SwitchWithoutASessionIsUnauthorized()
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var client = gateway.CreateClient();

        using var response = await SessionGateway.SwitchAsync(client, cookie: null, "bakery-a");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ASwitchInOneTabIsSeenByTheOtherTab()
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var tabOne = gateway.CreateClient();
        using var tabTwo = gateway.CreateClient();
        var cookie = await SessionGateway.LoginAsync(tabOne, "bakery-a", "bakery-b");

        using var response = await SessionGateway.SwitchAsync(tabOne, cookie, "bakery-b");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("bakery-b", (await SessionGateway.GetUserAsync(tabTwo, cookie)).GetProperty("tenant").GetString());
    }

    [Fact]
    public async Task ALateSlidingRenewalWithAnOldSnapshotDoesNotUndoASwitch()
    {
        await using var gateway = await SessionGateway.CreateAsync();
        using var slowTab = gateway.CreateClient();
        using var switchTab = gateway.CreateClient();
        var cookie = await SessionGateway.LoginAsync(slowTab, "bakery-a", "bakery-b");

        // Past half of the cookie lifetime, so the cookie handler renews the ticket it loads (sliding expiration).
        gateway.Clock.Advance(TimeSpan.FromHours(5));
        var slow = SessionGateway.StartSlowRequestAsync(slowTab, cookie);
        await gateway.SlowRequestLoaded;
        var ticketWrites = gateway.Cache.Writes("onebiz:session:");

        // The switch lands while the slow request holds its bakery-a snapshot.
        using var switched = await SessionGateway.SwitchAsync(switchTab, cookie, "bakery-b");
        Assert.Equal(HttpStatusCode.NoContent, switched.StatusCode);
        gateway.ReleaseSlowRequest();
        using var slowResponse = await slow;

        Assert.Equal(HttpStatusCode.OK, slowResponse.StatusCode);
        Assert.True(gateway.Cache.Writes("onebiz:session:") > ticketWrites, "the slow request must have renewed the ticket");
        Assert.Equal("bakery-b", (await SessionGateway.GetUserAsync(switchTab, cookie)).GetProperty("tenant").GetString());
    }

    private sealed class SessionGateway : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _root;
        private readonly WebApplicationFactory<Program> _factory;
        private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private SessionGateway(WebApplicationFactory<Program> root, Func<SessionGateway, WebApplicationFactory<Program>> build)
        {
            _root = root;
            Cache = new RecordingCache();
            Clock = new OffsetClock();
            _factory = build(this);
        }

        public RecordingCache Cache { get; }

        public OffsetClock Clock { get; }

        public Task SlowRequestLoaded => _loaded.Task;

        public static Task<SessionGateway> CreateAsync()
        {
            var root = new WebApplicationFactory<Program>();
            return Task.FromResult(new SessionGateway(root, self => root.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
                builder.UseSetting("Oidc:Authority", "https://identity.test");
                builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
                builder.ConfigureTestServices(services =>
                {
                    services.DisableAllExternalWolverineTransports();
                    services.RemoveAll<IDistributedCache>();
                    services.AddSingleton<IDistributedCache>(self.Cache);
                    services.AddSingleton<IEntitlementSource, UnusedEntitlements>();
                    services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme,
                        options => options.TimeProvider = self.Clock);
                    services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
                        options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                            new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://identity.test/authorize" }));
                    services.AddSingleton<IStartupFilter>(new TestEndpoints(self._loaded, self._release));
                });
            })));
        }

        public HttpClient CreateClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        public static Task<string> LoginAsync(HttpClient client, params string[] tenants) => LoginAsync(client, true, tenants);

        public static Task<string> LoginAsync(HttpClient client, bool withSessionId, params string[] tenants) =>
            LoginAsync(client, existingCookie: null, withSessionId, tenants);

        /// <summary>A login on a request that carries the cookie of an earlier session.</summary>
        public static Task<string> ReLoginAsync(HttpClient client, string existingCookie, params string[] tenants) =>
            LoginAsync(client, existingCookie, true, tenants);

        /// <summary>A login whose session keeps the given access token server-side.</summary>
        public static Task<string> LoginWithTokenAsync(HttpClient client, string accessToken, params string[] tenants) =>
            LoginAsync(client, existingCookie: null, withSessionId: true, tenants, accessToken);

        private static async Task<string> LoginAsync(
            HttpClient client, string? existingCookie, bool withSessionId, string[] tenants, string? accessToken = null)
        {
            var token = accessToken is null ? string.Empty : $"&token={Uri.EscapeDataString(accessToken)}";
            using var response = await SendAsync(client, HttpMethod.Get,
                $"/test/login?tenants={string.Join(',', tenants)}&id={(withSessionId ? 1 : 0)}{token}", existingCookie);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
            return setCookie[..setCookie.IndexOf(';', StringComparison.Ordinal)];
        }

        public static Task<HttpResponseMessage> SwitchAsync(HttpClient client, string? cookie, string tenant) =>
            SendAsync(client, HttpMethod.Post, "/bff/tenant", cookie, JsonContent.Create(new { tenant }));

        public static async Task<JsonElement> GetUserAsync(HttpClient client, string cookie)
        {
            using var response = await SendAsync(client, HttpMethod.Get, "/bff/user", cookie);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct));
        }

        public static Task<HttpResponseMessage> SendAsync(
            HttpClient client, HttpMethod method, string path, string? cookie, HttpContent? content = null)
        {
            var request = new HttpRequestMessage(method, path) { Content = content };
            request.Headers.Add("X-CSRF", "1");
            if (cookie is not null)
            {
                request.Headers.Add("Cookie", cookie);
            }

            return client.SendAsync(request, Ct);
        }

        public static Task<HttpResponseMessage> StartSlowRequestAsync(HttpClient client, string cookie) =>
            Task.Run(() => SendAsync(client, HttpMethod.Get, "/test/slow", cookie), Ct);

        /// <summary>Deletes the stored ticket and selection of a Keycloak session, as a back-channel logout or an expiry would.</summary>
        public Task<bool> RemoveSessionAsync(string keycloakSessionId) =>
            _factory.Services.GetRequiredService<DistributedCacheTicketStore>()
                .RemoveBySessionIdAsync(keycloakSessionId, Ct);

        public void ReleaseSlowRequest() => _release.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            await _factory.DisposeAsync();
            await _root.DisposeAsync();
        }
    }

    /// <summary>Signs a user in the way the OpenID Connect handler does (including its <c>OnTicketReceived</c> event) and holds a request on demand.</summary>
    private sealed class TestEndpoints(TaskCompletionSource loaded, TaskCompletionSource release) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, nextMiddleware) =>
            {
                if (http.Request.Path == "/test/login")
                {
                    await LoginAsync(http);
                }
                else if (http.Request.Path == "/test/slow")
                {
                    // Loads the session (and so its snapshot of the selection), then waits until the test lets it finish.
                    await http.AuthenticateAsync();
                    loaded.TrySetResult();
                    await release.Task;
                    await http.Response.WriteAsync("done");
                }
                else
                {
                    await nextMiddleware(http);
                }
            });
            next(app);
        };

        private static async Task LoginAsync(HttpContext http)
        {
            var tenants = http.Request.Query["tenants"].ToString().Split(',');
            var organizations = JsonSerializer.Serialize(tenants);
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", "user-1"),
                new Claim("sid", "keycloak-sid"),
                new Claim("organization", organizations, JsonClaimValueTypes.JsonArray),
            ], "test"));
            var properties = new AuthenticationProperties();
            if (http.Request.Query["token"].ToString() is { Length: > 0 } accessToken)
            {
                properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = accessToken }]);
            }

            var options = http.RequestServices.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
                .Get(OpenIdConnectDefaults.AuthenticationScheme);
            var scheme = new AuthenticationScheme(OpenIdConnectDefaults.AuthenticationScheme, null, typeof(OpenIdConnectHandler));
            var received = new TicketReceivedContext(http, scheme, options,
                new AuthenticationTicket(principal, properties, OpenIdConnectDefaults.AuthenticationScheme));
            if (http.Request.Query["id"] == "1")
            {
                await options.Events.OnTicketReceived(received);
            }
            else
            {
                // A session created before the selection moved out of the ticket: no id.
                TenantSelection.Set(properties, tenants[0]);
            }

            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, received.Principal!, received.Properties!);
        }
    }

    /// <summary>Counts the writes per key prefix, to show which parts of a session a request rewrote.</summary>
    private sealed class RecordingCache : IDistributedCache
    {
        private readonly MemoryDistributedCache _inner = new(Options.Create(new MemoryDistributedCacheOptions()));
        private readonly ConcurrentQueue<string> _writes = new();

        public int Writes(string prefix) => _writes.Count(key => key.StartsWith(prefix, StringComparison.Ordinal));

        public byte[]? Get(string key) => _inner.Get(key);

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => _inner.GetAsync(key, token);

        public void Refresh(string key) => _inner.Refresh(key);

        public Task RefreshAsync(string key, CancellationToken token = default) => _inner.RefreshAsync(key, token);

        public void Remove(string key) => _inner.Remove(key);

        public Task RemoveAsync(string key, CancellationToken token = default) => _inner.RemoveAsync(key, token);

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
            _writes.Enqueue(key);
            _inner.Set(key, value, options);
        }

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            _writes.Enqueue(key);
            return _inner.SetAsync(key, value, options, token);
        }
    }

    private sealed class OffsetClock : TimeProvider
    {
        private long _ticks;

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _ticks));
    }

    private sealed class UnusedEntitlements : IEntitlementSource
    {
        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
