using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OneBiz.Gateway.Entitlements;
using OneBiz.Gateway.Shell;
using Wolverine;

namespace OneBiz.Gateway.Tests;

public sealed class ShellTests
{
    private const string IndexMarker = "<!-- shell-index -->";

    private const string ExpectedCsp =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; "
        + "connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    public async Task RootAndIndexServeHtmlWithTheSecurityHeaders(string path)
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();

        using var response = await client.GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Contains(IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        AssertHtmlHeaders(response);
    }

    [Fact]
    public async Task HeadOnIndexReturnsTheHeadersWithoutABody()
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();

        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/index.html"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));
        AssertHtmlHeaders(response);
    }

    [Fact]
    public async Task FingerprintedAssetsAreImmutableAndCarryTheSecurityHeaders()
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();

        using var response = await client.GetAsync("/assets/app-abc.js", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl?.ToString());
        Assert.Equal("console.log(1)", await response.Content.ReadAsStringAsync(Ct));
        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task OtherRootFilesAreRevalidatedOnEveryUse()
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();

        using var response = await client.GetAsync("/favicon.svg", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        AssertSecurityHeaders(response);
    }

    [Theory]
    [InlineData("/customers", "text/html")]
    [InlineData("/customers/42/orders", "text/html,application/xhtml+xml;q=0.9,*/*;q=0.8")]
    [InlineData("/customers/", "TEXT/HTML")]
    [InlineData("/apiary", "text/html")]
    [InlineData("/APIARY/x", "text/html")]
    public async Task ClientRoutesOpenedByABrowserGetTheIndex(string path, string accept)
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Accept", accept);

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        AssertHtmlHeaders(response);
    }

    [Fact]
    public async Task HeadOnAClientRouteReturnsTheIndexHeadersWithoutABody()
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Head, "/customers");
        request.Headers.Accept.ParseAdd("text/html");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));
        AssertHtmlHeaders(response);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("*/*")]
    [InlineData(null)]
    public async Task ClientRouteWithoutAnHtmlAcceptHeaderIsAPlain404(string? accept)
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/customers");
        if (accept is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        using var response = await client.SendAsync(request, Ct);

        await AssertNotTheShellAsync(response, HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("application/json, text/html;q=0")]
    [InlineData("text/html;q=0, */*")]
    [InlineData("text/html;q=0.0")]
    [InlineData("text/html;q=abc")]
    [InlineData("text/html;;;,,")]
    [InlineData("not a media type")]
    [InlineData("text/html, invalid-value")]
    [InlineData("text/html;q=0.5;q=broken")]
    [InlineData("text/html;q=0.5;q=0")]
    public async Task AnAcceptHeaderThatRefusesOrBreaksHtmlIsAPlain404(string accept)
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/customers");
        request.Headers.TryAddWithoutValidation("Accept", accept);

        using var response = await client.SendAsync(request, Ct);

        await AssertNotTheShellAsync(response, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AnAcceptHeaderWithALowButPositiveQualityForHtmlGetsTheIndex()
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/customers");
        request.Headers.TryAddWithoutValidation("Accept", "text/html;q=0.5");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostToAnExistingBffRouteKeepsItsMethodNotAllowedAnswer()
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/bff/user") { Content = new StringContent("{}") };
        request.Headers.Accept.ParseAdd("text/html");
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(["GET"], response.Content.Headers.Allow.Order());
        Assert.DoesNotContain(IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task UnsafeMethodsOnAClientRouteDoNotGetTheIndex(string method)
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), "/customers") { Content = new StringContent("{}") };
        request.Headers.Accept.ParseAdd("text/html");

        using var response = await client.SendAsync(request, Ct);

        // No endpoint matches, so the answer is the same 404 as before the shell existed (not a 405).
        await AssertNotTheShellAsync(response, HttpStatusCode.NotFound);
        Assert.Empty(response.Content.Headers.Allow);
    }

    [Fact]
    public async Task GetOnAPostOnlyBffRouteKeepsItsMethodNotAllowedAnswer()
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/bff/tenant");
        request.Headers.Accept.ParseAdd("text/html");
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(["POST"], response.Content.Headers.Allow.Order());
        Assert.DoesNotContain(IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostToAFileLikePathIsA404NotA405()
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/customers.json") { Content = new StringContent("{}") };

        using var response = await client.SendAsync(request, Ct);

        await AssertNotTheShellAsync(response, HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/customers.json")]
    [InlineData("/assets/missing.js")]
    [InlineData("/x.png")]
    [InlineData("/customers/report.pdf")]
    public async Task UnknownFilesAreAPlain404EvenForABrowser(string path)
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd("text/html");

        using var response = await client.SendAsync(request, Ct);

        await AssertNotTheShellAsync(response, HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/api/unknown", true)]
    [InlineData("/API/unknown", true)]
    [InlineData("/bff/nope", true)]
    [InlineData("/apps/nope", false)]
    [InlineData("/apps", false)]
    [InlineData("/sites", false)]
    [InlineData("/sites/bakery-a", false)]
    [InlineData("/health", false)]
    [InlineData("/alive", false)]
    [InlineData("/assets/nope", false)]
    [InlineData("/signin-oidc/x", false)]
    public async Task ReservedPathsNeverGetTheIndex(string path, bool withCsrf)
    {
        using var shell = TempShell.Create();
        // Production: the health endpoints are not mapped, so /health is a genuinely unmatched path.
        await using var host = ShellHost.Create(shell.Root, environment: "Production");
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd("text/html");
        if (withCsrf)
        {
            request.Headers.Add("X-CSRF", "1");
        }

        using var response = await client.SendAsync(request, Ct);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("/api/x.js", "api/x.js")]
    [InlineData("/bff/x.js", "bff/x.js")]
    [InlineData("/apps/x.js", "apps/x.js")]
    [InlineData("/sites/x.js", "sites/x.js")]
    [InlineData("/health/x.js", "health/x.js")]
    [InlineData("/API/x.js", "API/x.js")]
    public async Task AFileUnderAReservedPrefixIsNotServedEvenIfItExistsInTheRoot(string url, string relativeFile)
    {
        using var shell = TempShell.Create();
        shell.Add(relativeFile, "console.log('secret')");
        await using var host = ShellHost.Create(shell.Root, environment: "Production");
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-CSRF", "1");

        using var response = await client.SendAsync(request, Ct);

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("secret", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnonymousApiCallsStillGetTheEmpty401WithoutTheShellHeaders()
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/platform/me");
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Accept.ParseAdd("text/html");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));
        Assert.Null(response.Headers.Location);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    public async Task BffEndpointsDoNotCarryTheShellHeaders(bool authenticated, HttpStatusCode expected)
    {
        using var shell = TempShell.Create();
        await using var host = ShellHost.Create(shell.Root, authenticated: authenticated);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/bff/user");
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Accept.ParseAdd("text/html");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(expected, response.StatusCode);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
        Assert.False(response.Headers.Contains("X-Frame-Options"));
        Assert.False(response.Headers.Contains("Referrer-Policy"));
    }

    [Fact]
    public async Task MissingIndexAnswers503WithRetryAfter()
    {
        using var shell = TempShell.Create(withIndex: false);
        await using var host = ShellHost.Create(shell.Root);
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/customers");
        request.Headers.Accept.ParseAdd("text/html");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("2", Assert.Single(response.Headers.GetValues("Retry-After")));
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Shell is not built yet.", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task MissingRootDirectoryIsCreatedAndTheShellComesUpWhenTheBuildArrives()
    {
        var root = Path.Combine(Path.GetTempPath(), "onebiz-shell-" + Guid.NewGuid().ToString("N"), "dist");
        try
        {
            await using var host = ShellHost.Create(root);
            using var client = host.CreateClient();
            using var unbuilt = await client.SendAsync(Page("/customers"), Ct);
            Assert.True(Directory.Exists(root));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unbuilt.StatusCode);

            await File.WriteAllTextAsync(Path.Combine(root, "index.html"), IndexMarker, Ct);
            using var built = await client.SendAsync(Page("/customers"), Ct);
            Assert.Equal(HttpStatusCode.OK, built.StatusCode);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(root)!, recursive: true);
        }
    }

    [Theory]
    [InlineData("dist")]
    [InlineData("./dist")]
    [InlineData("../web/shell/dist")]
    public void ARelativeShellRootFailsStartupValidation(string root)
    {
        using var host = ShellHost.Create(root);

        var failure = Assert.ThrowsAny<Exception>(() => host.CreateClient());

        Assert.Contains("Shell:Root must be an absolute path", Flatten(failure), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAShellRootTheGatewayServesNoShellAndNothingElseChanges()
    {
        await using var host = ShellHost.Create(root: null, authenticated: true);
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (var path in new[] { "/", "/index.html", "/customers", "/assets/app-abc.js" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Accept.ParseAdd("text/html");
            using var response = await client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.False(response.Headers.Contains("Content-Security-Policy"));
        }

        using var user = new HttpRequestMessage(HttpMethod.Get, "/bff/user");
        user.Headers.Add("X-CSRF", "1");
        using var userResponse = await client.SendAsync(user, Ct);
        Assert.Equal(HttpStatusCode.OK, userResponse.StatusCode);
    }

    [Fact]
    public void ShellSiteWithoutARootServesNothing()
    {
        using var site = new ShellSite(null);

        Assert.Null(site.Files);
    }

    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api/", true)]
    [InlineData("/api/platform/me", true)]
    [InlineData("/API/x", true)]
    [InlineData("/Bff/user", true)]
    [InlineData("/apps/commerce", true)]
    [InlineData("/sites", true)]
    [InlineData("/signin-oidc", true)]
    [InlineData("/signout-callback-oidc", true)]
    [InlineData("/health", true)]
    [InlineData("/alive", true)]
    [InlineData("/assets/app.js", true)]
    [InlineData("//api/x.js", true)]
    [InlineData("///bff", true)]
    [InlineData("api", true)]
    [InlineData("/apiary", false)]
    [InlineData("/apps2", false)]
    [InlineData("/application", false)]
    [InlineData("/sites-admin", false)]
    [InlineData("/healthy", false)]
    [InlineData("/assetsx", false)]
    [InlineData("/customers/api", false)]
    [InlineData("/customers/bff/x", false)]
    [InlineData("/", false)]
    [InlineData("", false)]
    public void ReservedPrefixesAreMatchedByWholeSegment(string path, bool reserved)
    {
        Assert.Equal(reserved, ShellPaths.IsReserved(new PathString(path.Length > 0 && path[0] != '/' ? "/" + path : path)));
    }

    [Theory]
    [InlineData("/customers", true)]
    [InlineData("/customers/42", true)]
    [InlineData("/customers/", true)]
    [InlineData("/v1.2/customers", true)]
    [InlineData("/", true)]
    [InlineData("/customers.json", false)]
    [InlineData("/customers/report.pdf", false)]
    [InlineData("/favicon.ico", false)]
    [InlineData("/api/x", false)]
    [InlineData("/assets/app", false)]
    public void ClientRoutesHaveNoExtensionAndAreNotReserved(string path, bool expected)
    {
        Assert.Equal(expected, ShellPaths.IsClientRoute(new PathString(path)));
    }

    [Theory]
    [InlineData("/index.html", true)]
    [InlineData("/favicon.svg", true)]
    [InlineData("/assets/app-abc.js", true)]
    [InlineData("/Assets/app-abc.js", true)]
    [InlineData("/api/x.js", false)]
    [InlineData("/bff/x.js", false)]
    [InlineData("//apps/x.js", false)]
    [InlineData("/apiary/x.js", true)]
    public void OnlyTheBuildsAssetsMayBeServedFromBelowAReservedPrefix(string path, bool servable)
    {
        Assert.Equal(servable, ShellPaths.CanServeFile(new PathString(path)));
    }

    [Fact]
    public void TheShellPolicyIsTheOneFromTheDecision()
    {
        Assert.Equal(ExpectedCsp, ShellEndpoints.ContentSecurityPolicy);
    }

    private static HttpRequestMessage Page(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd("text/html");
        return request;
    }

    private static string Flatten(Exception exception)
    {
        var text = new System.Text.StringBuilder();
        for (var e = exception; e is not null; e = e.InnerException)
        {
            text.AppendLine(e.Message);
        }

        return text.ToString();
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        Assert.Equal(ExpectedCsp, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
    }

    private static void AssertHtmlHeaders(HttpResponseMessage response)
    {
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        AssertSecurityHeaders(response);
    }

    private static async Task AssertNotTheShellAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain(IndexMarker, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.NotEqual("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    private sealed class TempShell : IDisposable
    {
        private TempShell(string root) => Root = root;

        public string Root { get; }

        public static TempShell Create(bool withIndex = true)
        {
            var root = Path.Combine(Path.GetTempPath(), "onebiz-shell-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var shell = new TempShell(root);
            if (withIndex)
            {
                shell.Add("index.html", $"<!doctype html>{IndexMarker}");
            }

            shell.Add("assets/app-abc.js", "console.log(1)");
            shell.Add("favicon.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
            return shell;
        }

        public void Add(string relativePath, string content)
        {
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    /// <summary>The shell never asks for entitlements; this only keeps the Platform client (and its Redis) out of the host.</summary>
    private sealed class NoEntitlements : IEntitlementSource
    {
        public ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ShellHost : IAsyncDisposable, IDisposable
    {
        private readonly WebApplicationFactory<Program> _root;
        private readonly WebApplicationFactory<Program> _factory;

        private ShellHost(WebApplicationFactory<Program> root, WebApplicationFactory<Program> factory)
        {
            _root = root;
            _factory = factory;
        }

        public static ShellHost Create(string? root, bool authenticated = false, string environment = "Development")
        {
            var session = authenticated
                ? new EntitlementTestSession(accessToken: EntitlementTestSession.CreateAccessToken("""{"organization":["bakery-a"]}"""))
                : null;
            var rootFactory = new WebApplicationFactory<Program>();
            var factory = rootFactory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(environment);
                builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
                builder.UseSetting("Oidc:Authority", "https://identity.test");
                builder.UseSetting("ConnectionStrings:rabbitmq", "amqp://guest:guest@localhost");
                if (root is not null)
                {
                    builder.UseSetting("Shell:Root", root);
                }

                builder.ConfigureTestServices(services =>
                {
                    services.DisableAllExternalWolverineTransports();
                    services.RemoveAll<IDistributedCache>();
                    services.AddDistributedMemoryCache();
                    services.AddSingleton<IEntitlementSource, NoEntitlements>();
                    if (session is not null)
                    {
                        session.Register(services);
                    }
                    else
                    {
                        // The real cookie and OIDC handlers, without a discovery document to download.
                        services.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
                            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                                new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://identity.test/authorize" }));
                    }
                });
            });
            return new ShellHost(rootFactory, factory);
        }

        public HttpClient CreateClient(WebApplicationFactoryClientOptions? options = null) =>
            _factory.CreateClient(options ?? new WebApplicationFactoryClientOptions());

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            await _root.DisposeAsync();
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
