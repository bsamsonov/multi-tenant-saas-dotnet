using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Messaging;
using OneBiz.Platform.Notifications;
using OneBiz.Platform.Provisioning;
using OneBiz.Platform.Websites;
using Testcontainers.PostgreSql;
using Wolverine;

namespace OneBiz.Platform.Tests;

/// <summary>
/// Runs the real Platform pipeline in memory against a real PostgreSQL in a container.
/// Keycloak is replaced by a local signing key, so tests mint their own access tokens.
/// The schema comes from the same EF Core migrations that run in every environment.
/// </summary>
public class PlatformApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Issuer = "https://keycloak.test/realms/onebiz";
    public const string Audience = "onebiz-platform";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("test-signing-key-that-is-long-enough-for-hs256"));

    private const string AppRolePassword = "app-role-test-password";
    private const string PostgresImage = "postgres:18.6";

    private readonly PostgreSqlContainer _postgres;

    public PlatformApiFactory()
        : this(null)
    {
    }

    protected PlatformApiFactory(Func<PostgreSqlBuilder, PostgreSqlBuilder>? configurePostgres)
    {
        var builder = new PostgreSqlBuilder(PostgresImage);
        _postgres = (configurePostgres is null ? builder : configurePostgres(builder)).Build();
    }

    internal DbCommandInterceptor? CommandInterceptor { get; set; }

    internal DbTransactionInterceptor? TransactionInterceptor { get; set; }

    internal Action<Guid>? OnSiteStateReadStarting { get; set; }

    /// <summary>Stands in for Keycloak's organization API; tests inspect its calls and switch on failures.</summary>
    internal FakeOrganizationDirectory Organizations { get; } = new();

    /// <summary>Stands in for MailPit SMTP delivery; tests inspect sent mails without running an SMTP server.</summary>
    internal FakeOwnerMailer Mailer { get; } = new();

    /// <summary>Stands in for the website host's provisioning API; tests inspect PUT calls and inject failures.</summary>
    internal FakeWebsiteSites WebsiteSites { get; } = new();

    /// <summary>Stands in for Keycloak's token endpoint and the client admin API the platform uses to register site redirect URIs.</summary>
    internal FakeKeycloak Keycloak { get; } = new();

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
    internal string AppConnectionString => new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
    {
        Username = PlatformDbOptions.AppRole,
        Password = AppRolePassword,
    }.ConnectionString;

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Jwt:Authority", Issuer);
        builder.UseSetting("ConnectionStrings:platformdb", AppConnectionString);
        builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
        builder.UseSetting("ConnectionStrings:mailpit", "Endpoint=smtp://localhost:1025");
        // Validated on start; the fake directory and website client below never use them.
        builder.UseSetting("Keycloak:Provisioner:AdminUrl", "https://keycloak.test");
        builder.UseSetting("Keycloak:Provisioner:Realm", "onebiz");
        builder.UseSetting("Keycloak:Provisioner:ClientSecret", "provisioner-test-secret");
        builder.UseSetting("Website:Provisioner:ClientSecret", "site-provisioner-test-secret");
        builder.UseSetting("Website:SitesOrigin", "https://{slug}.dev.localhost:7010");
        builder.UseSetting("Website:Provisioner:ResyncOnStartup", "false");
        // The startup resync retries a tenant after a transient failure; keep the backoff short for tests.
        builder.UseSetting("Website:Provisioner:ResyncTenantRetryDelay", "00:00:00.001");
        builder.ConfigureTestServices(services =>
        {
            services.DisableAllExternalWolverineTransports();
            services.UseWolverineSoloMode();
            services.AddSingleton<TimeProvider>(new FixedTimeProvider());
            services.AddSingleton<IOrganizationDirectory>(Organizations);
            services.AddSingleton<IOwnerMailer>(Mailer);
            services.AddSingleton<IWebsiteSites>(WebsiteSites);
            services.AddSingleton<ISiteSsoRegistry>(sp => new KeycloakSiteSso(
                new HttpClient(Keycloak),
                sp.GetRequiredService<KeycloakTokenCache>(),
                sp.GetRequiredService<IOptions<KeycloakProvisionerOptions>>(),
                sp.GetRequiredService<IOptions<SiteSsoOptions>>()));
            services.AddSingleton<ISiteStateReader>(sp =>
                new ObservingSiteStateReader(sp.GetRequiredService<SiteStateReader>(), () => OnSiteStateReadStarting));
            services.AddDbContext<PlatformDbContext>((_, options) =>
            {
                if (CommandInterceptor is { } interceptor)
                {
                    options.AddInterceptors(interceptor);
                }

                if (TransactionInterceptor is { } transactionInterceptor)
                {
                    options.AddInterceptors(transactionInterceptor);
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

    /// <summary>
    /// A client whose token carries the "organization" claim in the object form Keycloak emits for <c>organization:*</c>:
    /// one entry per tenant, with <c>realm_access.roles = ["tenant-admin"]</c> only in the tenants listed in
    /// <paramref name="adminOf"/> (a tenant not in <paramref name="tenants"/> is added, as membership is implied).
    /// </summary>
    /// <param name="adminOf">Tenants in which the user holds the <c>tenant-admin</c> role.</param>
    /// <param name="topLevelRoles">Roles for the token's top-level <c>realm_access</c>, which the platform must ignore.</param>
    /// <param name="subject">The <c>sub</c> claim; null leaves it out of the token.</param>
    public HttpClient CreateClientFor(
        string[] tenants, string audience = Audience, string[]? adminOf = null, string? subject = "user-1",
        string? email = null, bool? emailVerified = null, string[]? topLevelRoles = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", CreateToken(tenants, audience, adminOf ?? [], topLevelRoles ?? [], subject, email, emailVerified));
        return client;
    }

    private static string CreateToken(
        string[] tenants, string audience, string[] adminOf, string[] topLevelRoles, string? subject, string? email, bool? emailVerified)
    {
        var organizations = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var tenant in tenants.Concat(adminOf).Distinct(StringComparer.Ordinal))
        {
            organizations[tenant] = adminOf.Contains(tenant, StringComparer.Ordinal)
                ? new Dictionary<string, object>
                {
                    ["realm_access"] = new Dictionary<string, object> { ["roles"] = new[] { "tenant-admin" } },
                    ["groups"] = new[] { "/admins" },
                }
                : new Dictionary<string, object> { ["groups"] = Array.Empty<string>() };
        }

        var claims = new Dictionary<string, object>
        {
            ["preferred_username"] = "alice",
            ["organization"] = organizations,
            ["realm_access"] = new Dictionary<string, object> { ["roles"] = topLevelRoles },
        };
        if (subject is not null)
        {
            claims["sub"] = subject;
        }

        if (email is not null)
        {
            claims["email"] = email;
        }

        if (emailVerified is not null)
        {
            claims["email_verified"] = emailVerified.Value;
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ObservingSiteStateReader(
        SiteStateReader inner,
        Func<Action<Guid>?> getOnReadStarting) : ISiteStateReader
    {
        public Task<SiteDesiredState?> ReadAsync(Guid tenantId, CancellationToken cancellationToken)
        {
            getOnReadStarting()?.Invoke(tenantId);
            return inner.ReadAsync(tenantId, cancellationToken);
        }
    }
}

/// <summary>
/// A dedicated <see cref="PlatformApiFactory"/> whose PostgreSQL database uses Turkish ICU collation by default,
/// where <c>UPPER('inr')</c> yields <c>İNR</c> (dotted capital I) unless <c>COLLATE "C"</c> is applied.
/// </summary>
public sealed class TurkishCollationPlatformApiFactory() : PlatformApiFactory(
    builder => builder.WithEnvironment(
        "POSTGRES_INITDB_ARGS",
        "--encoding=UTF8 --locale-provider=icu --icu-locale=tr-TR"));
