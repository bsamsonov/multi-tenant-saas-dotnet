using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace OneBiz.Platform.Tests;

/// <summary>
/// Runs the real Platform pipeline in memory. Keycloak is replaced by a local signing key,
/// so tests mint their own access tokens and no network is needed.
/// </summary>
public sealed class PlatformApiFactory : WebApplicationFactory<Program>
{
    public const string Issuer = "https://keycloak.test/realms/onebiz";
    public const string Audience = "onebiz-platform";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("test-signing-key-that-is-long-enough-for-hs256"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Jwt:Authority", Issuer);
        builder.ConfigureTestServices(services =>
            // Configure (not PostConfigure) runs before the JwtBearer handler builds its metadata manager,
            // so a static configuration here means "do not download keys from the authority".
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                configuration.SigningKeys.Add(SigningKey);
                options.Configuration = configuration;
            }));
    }

    public HttpClient CreateClientFor(string[] tenants, string audience = Audience)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(tenants, audience));
        return client;
    }

    private static string CreateToken(string[] tenants, string audience) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "user-1",
                ["preferred_username"] = "alice",
                ["organization"] = tenants,
            },
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
}
