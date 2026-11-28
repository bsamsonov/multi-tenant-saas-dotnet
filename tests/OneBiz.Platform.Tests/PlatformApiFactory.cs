using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OneBiz.Platform.Data;
using Testcontainers.PostgreSql;

namespace OneBiz.Platform.Tests;

/// <summary>
/// Runs the real Platform pipeline in memory against a real PostgreSQL in a container.
/// Keycloak is replaced by a local signing key, so tests mint their own access tokens.
/// The schema comes from the same EF Core migrations that run in every environment.
/// </summary>
public sealed class PlatformApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Issuer = "https://keycloak.test/realms/onebiz";
    public const string Audience = "onebiz-platform";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("test-signing-key-that-is-long-enough-for-hs256"));

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18.6").Build();

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();

        var options = new DbContextOptionsBuilder<PlatformDbContext>();
        options.UsePlatformDb(_postgres.GetConnectionString());
        await using var db = new PlatformDbContext(options.Options);
        await db.Database.MigrateAsync();
        await DevDataSeeder.SeedAsync(db, TimeProvider.System, CancellationToken.None);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Jwt:Authority", Issuer);
        builder.UseSetting("ConnectionStrings:platformdb", _postgres.GetConnectionString());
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
