using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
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
            TimeProvider.System, NullLogger<TokenRefresher>.Instance);
        var session = new EntitlementTestSession();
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
        Assert.Equal(expectedTenant, TenantSelection.Get(context.Properties));
        Assert.True(context.ShouldRenew);
        Assert.Same(session.User, context.Principal);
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
