using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Messaging;
using Testcontainers.PostgreSql;
using Wolverine;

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

    private const string AppRolePassword = "app-role-test-password";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18.6").Build();

    internal DbCommandInterceptor? CommandInterceptor { get; set; }

    internal static DateTimeOffset Now { get; } = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    internal PlatformDbContext CreateOwnerContext()
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>();
        options.UsePlatformDb(_postgres.GetConnectionString());
        return new PlatformDbContext(options.Options);
    }

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();

        // Use the same schema and grants as the migration service before starting the API.
        var options = new DbContextOptionsBuilder<PlatformDbContext>();
        options.UsePlatformDb(_postgres.GetConnectionString());
        await using var db = new PlatformDbContext(options.Options);
        await db.Database.MigrateAsync();
        await AppRoleLogin.EnableAsync(db, AppRolePassword, CancellationToken.None);
        await WolverineStorage.ProvisionAsync(db, CancellationToken.None);
        await DevDataSeeder.SeedAsync(db, TimeProvider.System, CancellationToken.None);
    }

    /// <summary>The API runs as the application role, exactly like in the AppHost, so RLS is part of every test.</summary>
    private string AppConnectionString => new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
    {
        Username = PlatformDbOptions.AppRole,
        Password = AppRolePassword,
    }.ConnectionString;

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Jwt:Authority", Issuer);
        builder.UseSetting("ConnectionStrings:platformdb", AppConnectionString);
        builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
        builder.ConfigureTestServices(services =>
        {
            services.DisableAllExternalWolverineTransports();
            services.UseWolverineSoloMode();
            services.AddSingleton<TimeProvider>(new FixedTimeProvider());
            services.AddDbContext<PlatformDbContext>((_, options) =>
            {
                if (CommandInterceptor is { } interceptor)
                {
                    options.AddInterceptors(interceptor);
                }
            });
            // Configure (not PostConfigure) runs before the JwtBearer handler builds its metadata manager,
            // so a static configuration here means "do not download keys from the authority".
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                configuration.SigningKeys.Add(SigningKey);
                options.Configuration = configuration;
            });
        });
    }

    public HttpClient CreateClientFor(string[] tenants, string audience = Audience, string[]? roles = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(tenants, audience, roles ?? []));
        return client;
    }

    private static string CreateToken(string[] tenants, string audience, string[] roles) =>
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
                ["realm_access"] = new Dictionary<string, object> { ["roles"] = roles },
            },
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
