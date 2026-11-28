using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.Tests;

/// <summary>A server-side session without cookies, Redis or an identity provider.</summary>
internal sealed class EntitlementTestSession : IAuthenticationService
{
    public ClaimsPrincipal User { get; } = new(new ClaimsIdentity([new Claim("sub", "user-1")], "test"));

    public AuthenticationProperties Properties { get; } = new();

    public bool Challenged { get; private set; }

    public bool Forbidden { get; private set; }

    public EntitlementTestSession(string? tenant = "bakery-a", bool withToken = true, string accessToken = "access-token")
    {
        if (tenant is not null)
        {
            TenantSelection.Set(Properties, tenant);
        }

        if (withToken)
        {
            Properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = accessToken }]);
        }
    }

    public static string CreateAccessToken(string payload) => new JsonWebTokenHandler().CreateToken(payload);

    public DefaultHttpContext CreateContext(IServiceProvider services) => new()
    {
        User = User,
        RequestServices = services,
        Response = { Body = new MemoryStream() },
        RequestAborted = TestContext.Current.CancellationToken,
    };

    public void Register(IServiceCollection services)
    {
        services.AddLogging();
        services.AddSingleton<IAuthenticationService>(this);
    }

    public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
        Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(User, Properties, "test")));

    public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
    {
        Challenged = true;
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
    {
        Forbidden = true;
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) =>
        throw new NotSupportedException();

    public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) =>
        throw new NotSupportedException();
}
