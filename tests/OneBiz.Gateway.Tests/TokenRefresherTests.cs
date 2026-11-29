using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.Tests;

public sealed class TokenRefresherTests
{
    [Theory]
    [InlineData("bakery-b", null)]
    [InlineData("bakery-a", "bakery-a")]
    public async Task RefreshClearsTheSelectionOnlyWhenMembershipIsGone(string membership, string? expectedTenant)
    {
        var tenants = new SessionTenantStore(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var context = await RefreshAsync(membership, tenants, storedSelection: "bakery-a");

        Assert.Equal(expectedTenant, TenantSelection.Get(context.Properties));
        Assert.Equal(expectedTenant, await tenants.GetAsync("session-1", TestContext.Current.CancellationToken));
        Assert.True(context.ShouldRenew);
    }

    [Fact]
    public async Task RevocationKeepsASelectionSwitchedMeanwhile()
    {
        var tenants = new SessionTenantStore(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));

        // This request loaded bakery-a; another tab switched to bakery-c before the refresh finished.
        var context = await RefreshAsync("bakery-b", tenants, storedSelection: "bakery-c");

        Assert.Null(TenantSelection.Get(context.Properties));
        Assert.Equal("bakery-c", await tenants.GetAsync("session-1", TestContext.Current.CancellationToken));
    }

    private static async Task<CookieValidatePrincipalContext> RefreshAsync(
        string membership, SessionTenantStore tenants, string storedSelection)
    {
        var token = EntitlementTestSession.CreateAccessToken($$"""{"organization":["{{membership}}"]}""");
        using var handler = new RefreshHandler(token);
        using var backchannel = new HttpClient(handler);
        var services = new ServiceCollection();
        services.AddOptions<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme).Configure(options =>
        {
            options.ClientId = "gateway";
            options.ClientSecret = "secret";
            options.Backchannel = backchannel;
            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(new()
            {
                TokenEndpoint = "https://keycloak.test/token",
            });
        });
        using var provider = services.BuildServiceProvider();
        var refresher = new TokenRefresher(provider.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>(),
            tenants, TimeProvider.System, NullLogger<TokenRefresher>.Instance);
        var session = new EntitlementTestSession();
        TenantSelection.SetSessionId(session.Properties, "session-1");
        await tenants.SetAsync("session-1", storedSelection, TestContext.Current.CancellationToken);
        session.Properties.StoreTokens(
        [
            new AuthenticationToken { Name = "access_token", Value = "expired" },
            new AuthenticationToken { Name = "refresh_token", Value = "refresh" },
            new AuthenticationToken { Name = "expires_at", Value = DateTimeOffset.UnixEpoch.ToString("o", CultureInfo.InvariantCulture) },
        ]);
        var http = new DefaultHttpContext { RequestAborted = TestContext.Current.CancellationToken };
        var scheme = new AuthenticationScheme("test", null, typeof(CookieAuthenticationHandler));
        var context = new CookieValidatePrincipalContext(http, scheme, new CookieAuthenticationOptions(),
            new AuthenticationTicket(session.User, session.Properties, scheme.Name));

        await refresher.RefreshIfNeededAsync(context);

        Assert.Equal(token, context.Properties.GetTokenValue("access_token"));
        Assert.Same(session.User, context.Principal);
        return context;
    }

    private sealed class RefreshHandler(string token) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { access_token = token, expires_in = 300 }),
            });
    }
}
