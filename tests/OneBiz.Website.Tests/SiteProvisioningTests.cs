using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OneBiz.Website.Provisioning;
using OrchardCore.Environment.Extensions;
using OrchardCore.Environment.Shell;
using OrchardCore.Environment.Shell.Descriptor;
using OrchardCore.Environment.Shell.Models;
using OrchardCore.Setup.Events;
using OrchardCore.Setup.Services;
using Testcontainers.PostgreSql;

namespace OneBiz.Website.Tests;

public sealed class SiteProvisioningFixture : IAsyncLifetime
{
    private const string PostgresImage = "postgres:18.6";
    public const string Issuer = "https://keycloak.test/realms/onebiz";
    public const string Audience = "onebiz-website";
    public const string ClientId = "onebiz-site-provisioner";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("website-provisioning-test-signing-key-hs256"));

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(PostgresImage)
        .WithDatabase("website")
        .Build();

    private readonly string _appDataPath = Path.Combine(
        Path.GetTempPath(), $"onebiz-website-prov-tests-{Guid.NewGuid():N}");

    private WebApplicationFactory<Program>? _root;
    private WebApplicationFactory<Program>? _factory;

    public WebApplicationFactory<Program> Factory =>
        _factory ?? throw new InvalidOperationException("Fixture not initialized.");

    internal TestSetupFaultInjector SetupFaults { get; } = new();

    internal TestTablePrefixGenerator TablePrefixes { get; } = new();

    public async Task CreateDocumentTableAsync(string tablePrefix, CancellationToken cancellationToken)
    {
        var result = await _postgres.ExecScriptAsync(
            $"""CREATE TABLE IF NOT EXISTS "{tablePrefix}_Document" ("Id" bigint PRIMARY KEY, "Type" varchar(255), "Content" text, "Version" bigint);""",
            cancellationToken);
        Assert.True(result.ExitCode == 0, $"Failed to create document table for prefix '{tablePrefix}': {result.Stderr}");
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
            builder.UseSetting("OrchardCore:OrchardCore_AutoSetup:Tenants:0:AdminPassword", "OneBizHostAdminPass!1234567890ab");
            builder.UseSetting("OneBiz:Provisioning:Authority", Issuer);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ISetupEventHandler>(SetupFaults);
                services.AddSingleton<ITablePrefixGenerator>(TablePrefixes);
                services.PostConfigure<ShellOptions>(options => options.ShellsApplicationDataPath = _appDataPath);
                // Configure (not PostConfigure) supplies a static OIDC config before JwtBearer builds its metadata manager.
                services.Configure<JwtBearerOptions>("OneBizProvisioning", options =>
                {
                    var config = new OpenIdConnectConfiguration { Issuer = Issuer };
                    config.SigningKeys.Add(SigningKey);
                    options.Configuration = config;
                });
            });
        });

        _root = root;
        _factory = factory;

        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var shellHost = _factory.Services.GetRequiredService<IShellHost>();
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var defaultSettings)
                && defaultSettings.IsRunning())
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        Assert.True(
            shellHost.TryGetSettings(ShellSettings.DefaultShellName, out var ready) && ready.IsRunning(),
            "Default tenant did not reach Running state within 60 seconds.");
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

    public HttpClient CreateAuthenticatedClient(string audience = Audience, string azp = ClientId)
    {
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", CreateToken(audience, azp));
        return client;
    }

    /// <summary>The absolute URL of a path on one site's own origin ({slug}.dev.localhost:7010).</summary>
    public static string SiteUrl(string slug, string path) => $"https://{slug}.dev.localhost:7010{path}";

    public HttpClient CreateAnonymousClient() =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static string CreateToken(string audience, string azp)
    {
        var claims = new Dictionary<string, object>
        {
            ["azp"] = azp,
            ["sub"] = "service-account-onebiz-site-provisioner",
        };

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        });
    }
}

public sealed class SiteProvisioningTests(SiteProvisioningFixture fixture) : IClassFixture<SiteProvisioningFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PutProvisionsUpdatesDisablesReenablesAndRestrictsModuleToDefaultTenant()
    {
        const string slug = "bakery-beta";
        const string expectedShellName = "bakery_beta";
        using var authed = fixture.CreateAuthenticatedClient();
        using var anonymous = fixture.CreateAnonymousClient();

        // 1. Create a running tenant with commerce settings.
        var initialPayload = new
        {
            name = "Bakery Beta",
            enabled = true,
            commerce = new
            {
                store_url = "http://medusa-bakery-beta",
                publishable_key = "pk_beta_123",
            },
        };
        using var createResponse = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", initialPayload, Ct);
        var createBody = await createResponse.Content.ReadAsStringAsync(Ct);
        Assert.True(createResponse.StatusCode == HttpStatusCode.OK,
            $"Expected 200 OK, got {(int)createResponse.StatusCode} ({createResponse.StatusCode}): {createBody}");
        var created = JsonSerializer.Deserialize<JsonElement>(createBody);
        Assert.Equal(slug, created.GetProperty("slug").GetString());
        Assert.Equal("Bakery Beta", created.GetProperty("name").GetString());
        Assert.Equal("running", created.GetProperty("state").GetString());
        Assert.True(created.GetProperty("created").GetBoolean());

        // Verify shell name mapping, random table prefix, shell setup secret, and vetted-only features.
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        Assert.True(shellHost.TryGetSettings(expectedShellName, out var tenantSettings));
        Assert.Equal($"{slug}.dev.localhost", tenantSettings.RequestUrlHost);
        Assert.True(string.IsNullOrEmpty(tenantSettings.RequestUrlPrefix));
        Assert.Equal(slug, tenantSettings["OneBizSlug"]);
        Assert.Matches("^t_[0-9a-f]{10}$", tenantSettings["TablePrefix"] ?? string.Empty);
        Assert.False(string.IsNullOrWhiteSpace(tenantSettings["Secret"]));

        var tenantScope = await shellHost.GetScopeAsync(expectedShellName);
        HashSet<string> enabledFeatures = [];
        await tenantScope.UsingAsync(async scope =>
        {
            var descriptorManager = scope.ServiceProvider.GetRequiredService<IShellDescriptorManager>();
            var descriptor = await descriptorManager.GetShellDescriptorAsync();
            enabledFeatures = descriptor.Features.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        });
        Assert.Contains("OrchardCore.Contents", enabledFeatures);
        Assert.Contains("TheTheme", enabledFeatures);
        Assert.DoesNotContain("OneBiz.Website.Provisioning", enabledFeatures);
        Assert.DoesNotContain("OrchardCore.Tenants", enabledFeatures);
        Assert.DoesNotContain("OrchardCore.Workflows", enabledFeatures);
        Assert.DoesNotContain("OrchardCore.Scripting.JavaScript", enabledFeatures);
        Assert.DoesNotContain("OrchardCore.Deployment", enabledFeatures);
        Assert.DoesNotContain("OrchardCore.Deployment.Remote", enabledFeatures);
        Assert.DoesNotContain("OrchardCore.OpenId.Server", enabledFeatures);
        Assert.DoesNotContain("OrchardCore.Apis.GraphQL", enabledFeatures);
        Assert.DoesNotContain("OrchardCore.Queries", enabledFeatures);
        Assert.DoesNotContain("OrchardCore.Queries.Sql", enabledFeatures);

        // Public home page renders 200 with site name and recipe Welcome page.
        using var homeResponse = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/"), Ct);
        Assert.Equal(HttpStatusCode.OK, homeResponse.StatusCode);
        var homeHtml = await homeResponse.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Bakery Beta", homeHtml, StringComparison.Ordinal);
        Assert.Contains("Welcome", homeHtml, StringComparison.Ordinal);

        // GET API returns running state and commerce details.
        using var getResponse = await authed.GetAsync($"/host/api/onebiz/sites/{slug}", Ct);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var status = await getResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(slug, status.GetProperty("slug").GetString());
        Assert.Equal("Bakery Beta", status.GetProperty("name").GetString());
        Assert.Equal("running", status.GetProperty("state").GetString());
        Assert.Equal("http://medusa-bakery-beta", status.GetProperty("commerce").GetProperty("store_url").GetString());
        Assert.Equal("pk_beta_123", status.GetProperty("commerce").GetProperty("publishable_key").GetString());

        // Provisioning endpoints are NOT available on site tenants.
        using var siteTenantApiPut = await authed.PutAsJsonAsync(SiteProvisioningFixture.SiteUrl(slug, "/api/onebiz/sites/other"), initialPayload, Ct);
        Assert.Equal(HttpStatusCode.NotFound, siteTenantApiPut.StatusCode);
        using var siteTenantApiGet = await authed.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/api/onebiz/sites/other"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, siteTenantApiGet.StatusCode);

        // 2. Identical PUT is idempotent and reports created: false.
        using var repeatResponse = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", initialPayload, Ct);
        Assert.Equal(HttpStatusCode.OK, repeatResponse.StatusCode);
        var repeated = await repeatResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("running", repeated.GetProperty("state").GetString());
        Assert.False(repeated.GetProperty("created").GetBoolean());

        // 3. PUT with a new name and commerce null updates site name and clears commerce.
        var updatedPayload = new
        {
            name = "Bakery Beta Renamed",
            enabled = true,
            commerce = (object?)null,
        };
        using var updateResponse = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", updatedPayload, Ct);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await updateResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Bakery Beta Renamed", updated.GetProperty("name").GetString());
        Assert.Equal("running", updated.GetProperty("state").GetString());
        Assert.False(updated.GetProperty("created").GetBoolean());

        using var getUpdated = await authed.GetAsync($"/host/api/onebiz/sites/{slug}", Ct);
        Assert.Equal(HttpStatusCode.OK, getUpdated.StatusCode);
        var updatedStatus = await getUpdated.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Bakery Beta Renamed", updatedStatus.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, updatedStatus.GetProperty("commerce").ValueKind);

        using var renamedHome = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/"), Ct);
        Assert.Equal(HttpStatusCode.OK, renamedHome.StatusCode);
        var renamedHtml = await renamedHome.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Bakery Beta Renamed", renamedHtml, StringComparison.Ordinal);

        // 4. Disable tenant: public site returns 404, API reports disabled (data kept).
        var disablePayload = new
        {
            name = "Bakery Beta Renamed",
            enabled = false,
            commerce = (object?)null,
        };
        using var disableResponse = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", disablePayload, Ct);
        Assert.Equal(HttpStatusCode.OK, disableResponse.StatusCode);
        var disabled = await disableResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("disabled", disabled.GetProperty("state").GetString());
        Assert.False(disabled.GetProperty("created").GetBoolean());

        using var disabledPage = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, disabledPage.StatusCode);

        using var getDisabled = await authed.GetAsync($"/host/api/onebiz/sites/{slug}", Ct);
        Assert.Equal(HttpStatusCode.OK, getDisabled.StatusCode);
        var disabledStatus = await getDisabled.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("disabled", disabledStatus.GetProperty("state").GetString());
        Assert.Equal("Bakery Beta Renamed", disabledStatus.GetProperty("name").GetString());

        // 5. Re-enable tenant: running again, public site 200, recipe Welcome page preserved.
        using var reenableResponse = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", updatedPayload, Ct);
        Assert.Equal(HttpStatusCode.OK, reenableResponse.StatusCode);
        var reenabled = await reenableResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("running", reenabled.GetProperty("state").GetString());
        Assert.False(reenabled.GetProperty("created").GetBoolean());

        using var restoredHome = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/"), Ct);
        Assert.Equal(HttpStatusCode.OK, restoredHome.StatusCode);
        var restoredHtml = await restoredHome.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Bakery Beta Renamed", restoredHtml, StringComparison.Ordinal);
        Assert.Contains("Welcome", restoredHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PutDisabledForUnknownSlugReturnsAbsentWithoutCreatingTenant()
    {
        const string slug = "never-created";
        using var authed = fixture.CreateAuthenticatedClient();

        using var putResponse = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", new
        {
            name = "Never Created",
            enabled = false,
            commerce = (object?)null,
        }, Ct);

        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        var body = await putResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(slug, body.GetProperty("slug").GetString());
        Assert.Equal("absent", body.GetProperty("state").GetString());
        Assert.False(body.GetProperty("created").GetBoolean());

        using var getResponse = await authed.GetAsync($"/host/api/onebiz/sites/{slug}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);

        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        Assert.False(shellHost.TryGetSettings("never_created", out _));
    }

    [Fact]
    public async Task AuthenticationRejectsMissingWrongAudienceAndWrongAzpTokens()
    {
        var payload = new { name = "Auth Check", enabled = false, commerce = (object?)null };

        using var unauthenticated = fixture.CreateAnonymousClient();
        using var noToken = await unauthenticated.PutAsJsonAsync("/host/api/onebiz/sites/auth-check", payload, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);

        using var wrongAudClient = fixture.CreateAuthenticatedClient(audience: "onebiz-platform", azp: SiteProvisioningFixture.ClientId);
        using var wrongAud = await wrongAudClient.PutAsJsonAsync("/host/api/onebiz/sites/auth-check", payload, Ct);
        Assert.True(wrongAud.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 for wrong audience, got {(int)wrongAud.StatusCode}.");

        using var wrongAzpClient = fixture.CreateAuthenticatedClient(audience: SiteProvisioningFixture.Audience, azp: "onebiz-provisioner");
        using var wrongAzp = await wrongAzpClient.PutAsJsonAsync("/host/api/onebiz/sites/auth-check", payload, Ct);
        Assert.True(wrongAzp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Expected 401/403 for wrong azp, got {(int)wrongAzp.StatusCode}.");
    }

    [Theory]
    [InlineData("ab", "Valid Name")]
    [InlineData("host", "Valid Name")]
    [InlineData("default", "Valid Name")]
    [InlineData("signin-oidc", "Valid Name")]
    [InlineData("a--b", "Valid Name")]
    [InlineData("Upper", "Valid Name")]
    [InlineData("valid-slug", "   ")]
    [InlineData("valid-slug", "")]
    public async Task PutRejectsInvalidSlugsAndBlankNamesWithValidationProblem(string slug, string name)
    {
        using var authed = fixture.CreateAuthenticatedClient();
        using var response = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", new
        {
            name,
            enabled = true,
            commerce = (object?)null,
        }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("ftp://medusa-shop", "pk_123")]
    [InlineData("not-a-url", "pk_123")]
    [InlineData("http://medusa-shop", "   ")]
    public async Task PutRejectsInvalidCommerceSettingsWithValidationProblem(string storeUrl, string publishableKey)
    {
        using var authed = fixture.CreateAuthenticatedClient();
        using var response = await authed.PutAsJsonAsync("/host/api/onebiz/sites/commerce-check", new
        {
            name = "Commerce Check",
            enabled = true,
            commerce = new
            {
                store_url = storeUrl,
                publishable_key = publishableKey,
            },
        }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ConcurrentPutsForSameNewSlugCreateOneTenantAndBothSucceed()
    {
        const string slug = "concurrent-shop";
        using var clientA = fixture.CreateAuthenticatedClient();
        using var clientB = fixture.CreateAuthenticatedClient();

        var payload = new
        {
            name = "Concurrent Shop",
            enabled = true,
            commerce = new
            {
                store_url = "http://medusa-concurrent-shop",
                publishable_key = "pk_concurrent_1",
            },
        };

        var taskA = clientA.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", payload, Ct);
        var taskB = clientB.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", payload, Ct);
        var responses = await Task.WhenAll(taskA, taskB);

        try
        {
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<JsonElement>(Ct)));
            Assert.All(bodies, b => Assert.Equal("running", b.GetProperty("state").GetString()));
            Assert.Equal(1, bodies.Count(b => b.GetProperty("created").GetBoolean()));
            Assert.Equal(1, bodies.Count(b => !b.GetProperty("created").GetBoolean()));
        }
        finally
        {
            foreach (var r in responses)
            {
                r.Dispose();
            }
        }
    }

    [Fact]
    public async Task DefaultTenantExposesProvisioningFeatureEvenWhenOmittedFromDescriptor()
    {
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
        var extensionManager = fixture.Factory.Services.GetRequiredService<IExtensionManager>();
        var feature = extensionManager.GetFeatures().FirstOrDefault(f => f.Id == "OneBiz.Website.Provisioning");
        Assert.NotNull(feature);
        Assert.True(feature.DefaultTenantOnly);
        Assert.True(feature.IsAlwaysEnabled);

        var defaultScope = await shellHost.GetScopeAsync(ShellSettings.DefaultShellName);
        await defaultScope.UsingAsync(async scope =>
        {
            var descriptorManager = scope.ServiceProvider.GetRequiredService<IShellDescriptorManager>();
            var descriptor = await descriptorManager.GetShellDescriptorAsync();
            Assert.Contains(descriptor.Features, f => f.Id == "OneBiz.Website.Provisioning");

            // Simulate an existing Default tenant whose persisted descriptor predates this module.
            var withoutProvisioning = descriptor.Features
                .Where(f => !string.Equals(f.Id, "OneBiz.Website.Provisioning", StringComparison.Ordinal))
                .ToList();
            await descriptorManager.UpdateShellDescriptorAsync(descriptor.SerialNumber, withoutProvisioning);
        });

        await shellHost.ReloadShellContextAsync(shellHost.GetSettings(ShellSettings.DefaultShellName));

        using var authed = fixture.CreateAuthenticatedClient();
        using var response = await authed.PutAsJsonAsync("/host/api/onebiz/sites/still-active-check", new
        {
            name = "Still Active",
            enabled = false,
            commerce = (object?)null,
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("absent", body.GetProperty("state").GetString());
    }

    [Fact]
    public async Task PutWithoutEnabledReturnsValidationProblemAndLeavesRunningSiteUnchanged()
    {
        const string slug = "enabled-required-shop";
        using var authed = fixture.CreateAuthenticatedClient();
        using var anonymous = fixture.CreateAnonymousClient();

        using var createResponse = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", new
        {
            name = "Enabled Required Shop",
            enabled = true,
            commerce = (object?)null,
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);

        using var initialPage = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/"), Ct);
        Assert.Equal(HttpStatusCode.OK, initialPage.StatusCode);

        // PUT omitting "enabled" must fail validation and never disable the running site.
        using var missingEnabledContent = new StringContent(
            """{"name":"Enabled Required Shop","commerce":null}""",
            Encoding.UTF8,
            "application/json");
        using var missingEnabledResponse = await authed.PutAsync($"/host/api/onebiz/sites/{slug}", missingEnabledContent, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missingEnabledResponse.StatusCode);
        Assert.Equal("application/problem+json", missingEnabledResponse.Content.Headers.ContentType?.MediaType);
        var problem = await missingEnabledResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty("enabled", out _));

        using var pageAfterInvalidPut = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/"), Ct);
        Assert.Equal(HttpStatusCode.OK, pageAfterInvalidPut.StatusCode);

        using var statusResponse = await authed.GetAsync($"/host/api/onebiz/sites/{slug}", Ct);
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        var status = await statusResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("running", status.GetProperty("state").GetString());
    }

    [Fact]
    public async Task FailedSetupLeavesUninitializedShellUnroutableWithSecretEvenAfterDisablePut()
    {
        const string slug = "failed-setup-shop";
        const string shellName = "failed_setup_shop";
        using var authed = fixture.CreateAuthenticatedClient();
        using var anonymous = fixture.CreateAnonymousClient();

        fixture.SetupFaults.Enqueue(slug, ctx => ctx.Errors["TestFault"] = "Simulated setup failure");
        try
        {
            using var failedPut = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", new
            {
                name = "Failed Setup Shop",
                enabled = true,
                commerce = (object?)null,
            }, Ct);
            Assert.Equal(HttpStatusCode.InternalServerError, failedPut.StatusCode);

            var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();
            Assert.True(shellHost.TryGetSettings(shellName, out var shellSettings));
            Assert.True(shellSettings.IsUninitialized());
            Assert.False(string.IsNullOrWhiteSpace(shellSettings["Secret"]));

            // Uninitialized shell must never expose Orchard's interactive setup wizard.
            using var rootGet = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/"), Ct);
            Assert.Equal(HttpStatusCode.NotFound, rootGet.StatusCode);
            var rootBody = await rootGet.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("setup", rootBody, StringComparison.OrdinalIgnoreCase);

            using var queryGet = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/?token=anything"), Ct);
            Assert.Equal(HttpStatusCode.NotFound, queryGet.StatusCode);
            var queryBody = await queryGet.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("setup", queryBody, StringComparison.OrdinalIgnoreCase);

            // Even with a valid time-limited setup token for the shell's Secret (created the same way as
            // OrchardCore.Tenants), the non-running-shell guard in Program.cs must still return 404.
            var validSetupToken = await CreateValidSetupTokenAsync(shellHost, shellSettings["Secret"]!);
            using var validTokenGet = await anonymous.GetAsync(
                SiteProvisioningFixture.SiteUrl(slug, $"/?token={Uri.EscapeDataString(validSetupToken)}"), Ct);
            Assert.Equal(HttpStatusCode.NotFound, validTokenGet.StatusCode);
            var validTokenBody = await validTokenGet.Content.ReadAsStringAsync(Ct);
            Assert.DoesNotContain("setup", validTokenBody, StringComparison.OrdinalIgnoreCase);

            // Disabling the uninitialized shell must still leave it 404 publicly.
            using var disablePut = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{slug}", new
            {
                name = "Failed Setup Shop",
                enabled = false,
                commerce = (object?)null,
            }, Ct);
            Assert.Equal(HttpStatusCode.OK, disablePut.StatusCode);
            var disabledBody = await disablePut.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal("disabled", disabledBody.GetProperty("state").GetString());

            using var afterDisableGet = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/"), Ct);
            Assert.Equal(HttpStatusCode.NotFound, afterDisableGet.StatusCode);
            using var afterDisableQuery = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(slug, "/?anything"), Ct);
            Assert.Equal(HttpStatusCode.NotFound, afterDisableQuery.StatusCode);
            using var afterDisableValidToken = await anonymous.GetAsync(
                SiteProvisioningFixture.SiteUrl(slug, $"/?token={Uri.EscapeDataString(validSetupToken)}"), Ct);
            Assert.Equal(HttpStatusCode.NotFound, afterDisableValidToken.StatusCode);
        }
        finally
        {
            fixture.SetupFaults.Clear(slug);
        }
    }

    [Fact]
    public async Task RandomTablePrefixesDifferAcrossSlugsAndRetriedSetupSucceedsWithFreshPrefix()
    {
        using var authed = fixture.CreateAuthenticatedClient();
        using var anonymous = fixture.CreateAnonymousClient();
        var shellHost = fixture.Factory.Services.GetRequiredService<IShellHost>();

        // 1. Two slugs receive distinct random t_<10 hex> table prefixes.
        using var alphaResponse = await authed.PutAsJsonAsync("/host/api/onebiz/sites/prefix-alpha", new
        {
            name = "Prefix Alpha",
            enabled = true,
            commerce = (object?)null,
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, alphaResponse.StatusCode);

        using var betaResponse = await authed.PutAsJsonAsync("/host/api/onebiz/sites/prefix-beta", new
        {
            name = "Prefix Beta",
            enabled = true,
            commerce = (object?)null,
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, betaResponse.StatusCode);

        Assert.True(shellHost.TryGetSettings("prefix_alpha", out var alphaSettings));
        Assert.True(shellHost.TryGetSettings("prefix_beta", out var betaSettings));
        var alphaPrefix = alphaSettings["TablePrefix"] ?? string.Empty;
        var betaPrefix = betaSettings["TablePrefix"] ?? string.Empty;
        Assert.Matches("^t_[0-9a-f]{10}$", alphaPrefix);
        Assert.Matches("^t_[0-9a-f]{10}$", betaPrefix);
        Assert.NotEqual(alphaPrefix, betaPrefix);

        // 2. A retried setup after a forced failure allocates a fresh prefix and succeeds.
        const string retrySlug = "retry-prefix-shop";
        const string retryShellName = "retry_prefix_shop";
        fixture.SetupFaults.Enqueue(retrySlug, ctx => ctx.Errors["TestFault"] = "Simulated mid-setup failure");
        try
        {
            using var firstPut = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{retrySlug}", new
            {
                name = "Retry Prefix Shop",
                enabled = true,
                commerce = (object?)null,
            }, Ct);
            Assert.Equal(HttpStatusCode.InternalServerError, firstPut.StatusCode);

            Assert.True(shellHost.TryGetSettings(retryShellName, out var failedSettings));
            Assert.True(failedSettings.IsUninitialized());
            var firstPrefix = failedSettings["TablePrefix"] ?? string.Empty;
            Assert.Matches("^t_[0-9a-f]{10}$", firstPrefix);

            using var retryPut = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{retrySlug}", new
            {
                name = "Retry Prefix Shop",
                enabled = true,
                commerce = (object?)null,
            }, Ct);
            var retryBody = await retryPut.Content.ReadAsStringAsync(Ct);
            Assert.True(retryPut.StatusCode == HttpStatusCode.OK,
                $"Expected 200 OK on setup retry, got {(int)retryPut.StatusCode}: {retryBody}");
            var retryJson = JsonSerializer.Deserialize<JsonElement>(retryBody);
            Assert.Equal("running", retryJson.GetProperty("state").GetString());
            Assert.True(retryJson.GetProperty("created").GetBoolean());

            Assert.True(shellHost.TryGetSettings(retryShellName, out var succeededSettings));
            Assert.True(succeededSettings.IsRunning());
            var secondPrefix = succeededSettings["TablePrefix"] ?? string.Empty;
            Assert.Matches("^t_[0-9a-f]{10}$", secondPrefix);
            Assert.NotEqual(firstPrefix, secondPrefix);

            using var page = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(retrySlug, "/"), Ct);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync(Ct);
            Assert.Contains("Retry Prefix Shop", html, StringComparison.Ordinal);
        }
        finally
        {
            fixture.SetupFaults.Clear(retrySlug);
        }

        // 3. When a generated prefix already has a Document table in PostgreSQL, IDbConnectionValidator
        //    reports DocumentTableFound before setup runs, and provisioning regenerates a fresh prefix.
        const string collisionSlug = "collision-retry-shop";
        const string collisionShellName = "collision_retry_shop";
        const string collidingPrefix = "t_deadbeef01";
        await fixture.CreateDocumentTableAsync(collidingPrefix, Ct);
        fixture.TablePrefixes.Enqueue(collidingPrefix);
        try
        {
            using var collisionPut = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{collisionSlug}", new
            {
                name = "Collision Retry Shop",
                enabled = true,
                commerce = (object?)null,
            }, Ct);
            var collisionBody = await collisionPut.Content.ReadAsStringAsync(Ct);
            Assert.True(collisionPut.StatusCode == HttpStatusCode.OK,
                $"Expected 200 OK after prefix collision retry, got {(int)collisionPut.StatusCode}: {collisionBody}");

            Assert.True(shellHost.TryGetSettings(collisionShellName, out var collisionSettings));
            Assert.True(collisionSettings.IsRunning());
            var regeneratedPrefix = collisionSettings["TablePrefix"] ?? string.Empty;
            Assert.Matches("^t_[0-9a-f]{10}$", regeneratedPrefix);
            Assert.NotEqual(collidingPrefix, regeneratedPrefix);

            using var collisionPage = await anonymous.GetAsync(SiteProvisioningFixture.SiteUrl(collisionSlug, "/"), Ct);
            Assert.Equal(HttpStatusCode.OK, collisionPage.StatusCode);
        }
        finally
        {
            fixture.TablePrefixes.Clear();
        }

        // 4. Exhausting all 3 prefix allocation attempts returns 500 without creating a shell.
        const string exhaustedSlug = "collision-exhausted-shop";
        const string exhaustedShellName = "collision_exhausted_shop";
        const string collidingPrefix2 = "t_deadbeef02";
        const string collidingPrefix3 = "t_deadbeef03";
        await fixture.CreateDocumentTableAsync(collidingPrefix2, Ct);
        await fixture.CreateDocumentTableAsync(collidingPrefix3, Ct);
        fixture.TablePrefixes.Enqueue(collidingPrefix, collidingPrefix2, collidingPrefix3);
        try
        {
            using var exhaustedPut = await authed.PutAsJsonAsync($"/host/api/onebiz/sites/{exhaustedSlug}", new
            {
                name = "Collision Exhausted Shop",
                enabled = true,
                commerce = (object?)null,
            }, Ct);
            Assert.Equal(HttpStatusCode.InternalServerError, exhaustedPut.StatusCode);
            Assert.False(shellHost.TryGetSettings(exhaustedShellName, out _));
        }
        finally
        {
            fixture.TablePrefixes.Clear();
        }
    }

    private static async Task<string> CreateValidSetupTokenAsync(IShellHost shellHost, string secret)
    {
        var defaultScope = await shellHost.GetScopeAsync(ShellSettings.DefaultShellName);
        string? token = null;
        await defaultScope.UsingAsync(scope =>
        {
            var dataProtectionProvider = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
            var dataProtector = dataProtectionProvider.CreateProtector("Tokens").ToTimeLimitedDataProtector();
            token = dataProtector.Protect(secret, TimeSpan.FromMinutes(10));
            return Task.CompletedTask;
        });

        Assert.False(string.IsNullOrWhiteSpace(token));
        return token!;
    }
}

internal sealed class TestTablePrefixGenerator : ITablePrefixGenerator
{
    private readonly ConcurrentQueue<string> _queued = new();

    public void Enqueue(params string[] prefixes)
    {
        foreach (var prefix in prefixes)
        {
            _queued.Enqueue(prefix);
        }
    }

    public void Clear()
    {
        while (_queued.TryDequeue(out _))
        {
        }
    }

    public string Next(string? avoid = null) =>
        _queued.TryDequeue(out var next)
            ? next
            : SiteProvisioningService.GenerateTablePrefix(avoid);
}

internal sealed class TestSetupFaultInjector : ISetupEventHandler
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<Action<SetupContext>>> _faults = new(StringComparer.OrdinalIgnoreCase);

    public void Enqueue(string slug, Action<SetupContext> fault) =>
        _faults.GetOrAdd(slug, _ => new ConcurrentQueue<Action<SetupContext>>()).Enqueue(fault);

    public void Clear(string slug) => _faults.TryRemove(slug, out _);

    public Task SetupAsync(SetupContext context)
    {
        var slug = context.ShellSettings?["OneBizSlug"];
        if (!string.IsNullOrEmpty(slug)
            && _faults.TryGetValue(slug, out var queue)
            && queue.TryDequeue(out var fault))
        {
            fault(context);
        }

        return Task.CompletedTask;
    }

    public Task FailedAsync(SetupContext context) => Task.CompletedTask;

    public Task SucceededAsync() => Task.CompletedTask;
}
