using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
            // Matches Aspire's website-admin-password parameter (32 chars with lower, upper, digit, special).
            builder.UseSetting("OrchardCore:OrchardCore_AutoSetup:Tenants:0:AdminPassword", "OneBizHostAdminPass!1234567890ab");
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
    public async Task HostAutoSetupsAtStartupGatesHealthProtectsForwardedHeadersAndShadowsProxiedHealth()
    {
        using var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var shellHost = _factory.Services.GetRequiredService<IShellHost>();

        // G2: Default tenant auto-setups at startup without any tenant HTTP request; /health is 200 only once Running.
        var stopwatch = Stopwatch.StartNew();
        ShellSettings? defaultSettings = null;
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(60))
        {
            using var healthProbe = await client.GetAsync("/health", Ct);
            var isRunningAfterProbe = shellHost.TryGetSettings(ShellSettings.DefaultShellName, out defaultSettings)
                && defaultSettings.IsRunning();

            if (!isRunningAfterProbe)
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, healthProbe.StatusCode);
                using var aliveProbe = await client.GetAsync("/alive", Ct);
                Assert.Equal(HttpStatusCode.OK, aliveProbe.StatusCode);
                await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
                continue;
            }

            break;
        }

        Assert.NotNull(defaultSettings);
        Assert.Equal(TenantState.Running, defaultSettings.State);
        Assert.Equal("host", defaultSettings.RequestUrlPrefix);

        using var healthReady = await client.GetAsync("/health", Ct);
        Assert.Equal(HttpStatusCode.OK, healthReady.StatusCode);
        Assert.Equal("Healthy", await healthReady.Content.ReadAsStringAsync(Ct));

        // Verify /host/ serves directly after startup auto-setup and unknown tenants still return 404.
        using var hostResponse = await client.GetAsync("/host/", Ct);
        Assert.NotEqual(HttpStatusCode.NotFound, hostResponse.StatusCode);
        Assert.True((int)hostResponse.StatusCode < 500,
            $"Expected non-5xx from /host/ after startup auto-setup, got {(int)hostResponse.StatusCode} ({hostResponse.StatusCode}).");

        using var unknownTenant = await client.GetAsync("/unknown-tenant/", Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknownTenant.StatusCode);

        // G3: From loopback, forwarded headers from the separate sites origin (without X-Forwarded-Prefix) are trusted and applied before Orchard Core.
        var loopbackContext = await _factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Method = HttpMethods.Get;
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost");
            context.Request.Path = "/host/admin";
            context.Request.Headers["X-Forwarded-For"] = "198.51.100.10";
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            context.Request.Headers["X-Forwarded-Host"] = "localhost:7010";
        }, Ct);
        Assert.Equal(StatusCodes.Status302Found, loopbackContext.Response.StatusCode);
        Assert.Equal("/host", loopbackContext.Request.PathBase.Value);
        Assert.True(Uri.TryCreate(loopbackContext.Response.Headers.Location.ToString(), UriKind.Absolute, out var loopbackLocation));
        Assert.Equal("https", loopbackLocation.Scheme);
        Assert.Equal("localhost:7010", loopbackLocation.Authority);
        Assert.StartsWith("/host/", loopbackLocation.AbsolutePath, StringComparison.OrdinalIgnoreCase);

        // G3: From a non-loopback peer, forged forwarded headers are ignored and the original host/scheme/path base stay intact.
        var untrustedContext = await _factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
            context.Request.Method = HttpMethods.Get;
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost");
            context.Request.Path = "/host/admin";
            context.Request.Headers["X-Forwarded-Prefix"] = "/sites";
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            context.Request.Headers["X-Forwarded-Host"] = "evil.example";
        }, Ct);
        Assert.Equal(StatusCodes.Status302Found, untrustedContext.Response.StatusCode);
        Assert.Equal("http", untrustedContext.Request.Scheme);
        Assert.Equal("localhost", untrustedContext.Request.Host.Value);
        // Orchard Core moves the matched tenant prefix ("/host") into PathBase; the forged "/sites" prefix is absent.
        Assert.Equal("/host", untrustedContext.Request.PathBase.Value);
        var untrustedLocationHeader = untrustedContext.Response.Headers.Location.ToString();
        Assert.DoesNotContain("evil.example", untrustedLocationHeader, StringComparison.OrdinalIgnoreCase);
        Assert.True(Uri.TryCreate(untrustedLocationHeader, UriKind.RelativeOrAbsolute, out var untrustedLocation));
        if (untrustedLocation.IsAbsoluteUri)
        {
            Assert.Equal("http", untrustedLocation.Scheme);
            Assert.Equal("localhost", untrustedLocation.Authority);
            Assert.StartsWith("/host/", untrustedLocation.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.StartsWith("/host/", untrustedLocation.OriginalString, StringComparison.OrdinalIgnoreCase);
        }

        // G6: Proxied /health and /alive requests (forwarded from loopback without a path prefix) bypass host endpoints and return 404.
        var proxiedHealth = await _factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Method = HttpMethods.Get;
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost");
            context.Request.Path = "/health";
            context.Request.Headers["X-Forwarded-For"] = "198.51.100.10";
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            context.Request.Headers["X-Forwarded-Host"] = "localhost:7010";
        }, Ct);
        Assert.Equal(StatusCodes.Status404NotFound, proxiedHealth.Response.StatusCode);

        var proxiedAlive = await _factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Method = HttpMethods.Get;
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost");
            context.Request.Path = "/alive";
            context.Request.Headers["X-Forwarded-For"] = "198.51.100.10";
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            context.Request.Headers["X-Forwarded-Host"] = "localhost:7010";
        }, Ct);
        Assert.Equal(StatusCodes.Status404NotFound, proxiedAlive.Response.StatusCode);
    }
}
