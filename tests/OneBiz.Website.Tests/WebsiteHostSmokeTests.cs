using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OrchardCore.Environment.Shell;
using OrchardCore.Environment.Shell.Models;
using Testcontainers.PostgreSql;

namespace OneBiz.Website.Tests;

public sealed class WebsiteHostSmokeTests : IAsyncLifetime
{
    private const string PostgresImage = "postgres:18.6";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(PostgresImage)
        .WithDatabase("website")
        .Build();

    private readonly string _appDataPath = Path.Combine(
        Path.GetTempPath(), $"onebiz-website-tests-{Guid.NewGuid():N}");

    private WebApplicationFactory<Program>? _root;
    private WebApplicationFactory<Program>? _factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [ModuleInitializer]
    internal static void ConfigureFileWatching()
    {
        // Avoid exhausting Linux inotify instance limits when Orchard Core watches module file providers in tests.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER")))
        {
            Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "1");
        }
    }

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();

        var root = new WebApplicationFactory<Program>();
        var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
            builder.UseSetting("ConnectionStrings:websitedb", _postgres.GetConnectionString());
            // Matches Aspire's Secret(...) format (32 alphanumeric chars, Special = false).
            builder.UseSetting("OrchardCore:OrchardCore_AutoSetup:Tenants:0:AdminPassword", "OneBizHostAdminPass1234567890abc");
            builder.ConfigureServices(services =>
                services.PostConfigure<ShellOptions>(options => options.ShellsApplicationDataPath = _appDataPath));
        });

        _root = root;
        _factory = factory;
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_root is not null)
        {
            await _root.DisposeAsync();
        }

        await _postgres.DisposeAsync();

        if (Directory.Exists(_appDataPath))
        {
            Directory.Delete(_appDataPath, recursive: true);
        }
    }

    [Fact]
    public async Task HostAutoSetupsToRunningUnknownTenantReturns404AndHealthReturns200()
    {
        using var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var health = await client.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("Healthy", await health.Content.ReadAsStringAsync(Ct));

        using var unknownBefore = await client.GetAsync("/unknown-tenant/", Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknownBefore.StatusCode);

        // First request to /host/ triggers AutoSetup for the Default tenant.
        using var setupResponse = await client.GetAsync("/host/", Ct);
        Assert.NotEqual(HttpStatusCode.NotFound, setupResponse.StatusCode);
        Assert.True((int)setupResponse.StatusCode < 500,
            $"Expected non-5xx from /host/ during auto-setup, got {(int)setupResponse.StatusCode} ({setupResponse.StatusCode}).");

        // Follow up on /host/ once setup has completed.
        using var hostResponse = await client.GetAsync("/host/", Ct);
        Assert.NotEqual(HttpStatusCode.NotFound, hostResponse.StatusCode);
        Assert.True((int)hostResponse.StatusCode < 500,
            $"Expected non-5xx from /host/ after auto-setup, got {(int)hostResponse.StatusCode} ({hostResponse.StatusCode}).");

        var shellHost = _factory.Services.GetRequiredService<IShellHost>();
        var defaultSettings = shellHost.GetSettings(ShellSettings.DefaultShellName);
        Assert.Equal(TenantState.Running, defaultSettings.State);
        Assert.Equal("host", defaultSettings.RequestUrlPrefix);

        // Verify forwarded headers (including X-Forwarded-Prefix) are applied before UseOrchardCore so generated URLs carry /sites.
        using var prefixedRequest = new HttpRequestMessage(HttpMethod.Get, "/host/admin");
        prefixedRequest.Headers.Add("X-Forwarded-Prefix", "/sites");
        prefixedRequest.Headers.Add("X-Forwarded-Proto", "https");
        prefixedRequest.Headers.Add("X-Forwarded-Host", "localhost:7008");
        using var prefixedResponse = await client.SendAsync(prefixedRequest, Ct);
        Assert.Equal(HttpStatusCode.Found, prefixedResponse.StatusCode);
        Assert.NotNull(prefixedResponse.Headers.Location);
        Assert.Equal("https", prefixedResponse.Headers.Location.Scheme);
        Assert.Equal("localhost:7008", prefixedResponse.Headers.Location.Authority);
        Assert.StartsWith("/sites/host/", prefixedResponse.Headers.Location.AbsolutePath, StringComparison.OrdinalIgnoreCase);

        using var unknownAfter = await client.GetAsync("/unknown-tenant/", Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknownAfter.StatusCode);

        using var healthAfter = await client.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.OK, healthAfter.StatusCode);
        Assert.Equal("Healthy", await healthAfter.Content.ReadAsStringAsync(Ct));
    }
}
