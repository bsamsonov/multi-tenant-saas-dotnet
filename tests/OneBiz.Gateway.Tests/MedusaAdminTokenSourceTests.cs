using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using OneBiz.Gateway.Commerce;

namespace OneBiz.Gateway.Tests;

public sealed class MedusaAdminTokenSourceTests
{
    private static readonly Uri Store = new("http://store-a.test:9000");
    private static readonly CommerceAdminIdentity Alice = new("sub-alice", "alice@example.test", true, "Alice", null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PostsIdentityWithTheStoreSecretAndOmitsMissingNames()
    {
        var handler = new ScriptedHandler(_ => Json("""{"token":"jwt-1","expires_in":900,"user_id":"user_1"}"""));
        var source = CreateSource(handler, out _);

        var token = await source.GetTokenAsync("bakery-a", Store, Alice, Ct);

        Assert.Equal("jwt-1", token);
        var call = Assert.Single(handler.Calls);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal("http://store-a.test:9000/onebiz/sso/token", call.Uri.AbsoluteUri);
        Assert.Equal("s3cret-a", Assert.Single(call.Headers["x-onebiz-sso-secret"]));
        using var body = JsonDocument.Parse(call.Body);
        Assert.Equal("sub-alice", body.RootElement.GetProperty("subject").GetString());
        Assert.Equal("alice@example.test", body.RootElement.GetProperty("email").GetString());
        Assert.True(body.RootElement.GetProperty("email_verified").GetBoolean());
        Assert.Equal("Alice", body.RootElement.GetProperty("first_name").GetString());
        Assert.False(body.RootElement.TryGetProperty("last_name", out _));
    }

    [Theory]
    [InlineData(900, 600)] // capped at ten minutes
    [InlineData(300, 240)] // expiry minus a minute of margin
    public async Task CachesTheTokenShorterThanItsLifetimeAndAtMostTenMinutes(int expiresIn, int cachedSeconds)
    {
        var handler = new ScriptedHandler(_ => Json($$"""{"token":"jwt","expires_in":{{expiresIn}}}"""));
        var source = CreateSource(handler, out var cache);

        await source.GetTokenAsync("bakery-a", Store, Alice, Ct);
        await source.GetTokenAsync("bakery-a", Store, Alice, Ct);

        Assert.Single(handler.Calls);
        var entry = Assert.Single(cache.Entries);
        Assert.Equal(TimeSpan.FromSeconds(cachedSeconds), entry.AbsoluteExpirationRelativeToNow);
    }

    [Fact]
    public async Task DoesNotCacheATokenThatLivesNoLongerThanTheMargin()
    {
        var handler = new ScriptedHandler(_ => Json("""{"token":"jwt","expires_in":60}"""));
        var source = CreateSource(handler, out _);

        await source.GetTokenAsync("bakery-a", Store, Alice, Ct);
        await source.GetTokenAsync("bakery-a", Store, Alice, Ct);

        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task CachesPerTenantAndSubjectAndInvalidateForgetsTheEntry()
    {
        var handler = new ScriptedHandler(_ => Json("""{"token":"jwt","expires_in":900}"""));
        var source = CreateSource(handler, out _);

        await source.GetTokenAsync("bakery-a", Store, Alice, Ct);
        await source.GetTokenAsync("bakery-b", Store, Alice, Ct);
        await source.GetTokenAsync("bakery-a", Store, Alice with { Subject = "sub-bob" }, Ct);
        Assert.Equal(3, handler.Calls.Count);

        source.Invalidate("bakery-a", "sub-alice");
        await source.GetTokenAsync("bakery-a", Store, Alice, Ct);
        Assert.Equal(4, handler.Calls.Count);
    }

    [Fact]
    public async Task ParallelCallsForTheSameUserReachTheStoreOnce()
    {
        var gate = new TaskCompletionSource();
        var handler = new ScriptedHandler(_ => Json("""{"token":"jwt","expires_in":900}"""), gate.Task);
        var source = CreateSource(handler, out _);

        var calls = Enumerable.Range(0, 5)
            .Select(_ => source.GetTokenAsync("bakery-a", Store, Alice, Ct).AsTask()).ToArray();
        gate.SetResult();
        var tokens = await Task.WhenAll(calls);

        Assert.All(tokens, token => Assert.Equal("jwt", token));
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task ExchangeReusesATokenCachedJustBeforeItStarts()
    {
        var handler = new ScriptedHandler(_ => Json("""{"token":"from-store","expires_in":900}"""));
        var cache = new PopulateOnFirstMissCache("from-peer");
        var options = new CommerceSsoOptions();
        options.Stores["bakery-a"] = new CommerceSsoStore { Secret = "s3cret-a" };
        var source = new MedusaAdminTokenSource(
            new SingleHandlerClientFactory(handler), cache, Options.Create(options));

        var first = await source.GetTokenAsync("bakery-a", Store, Alice, Ct);

        Assert.Equal("from-peer", first);
        Assert.Empty(handler.Calls);

        // The in-flight entry was still removed in finally, so after eviction a new call reaches the store.
        source.Invalidate("bakery-a", Alice.Subject);
        var second = await source.GetTokenAsync("bakery-a", Store, Alice, Ct);
        Assert.Equal("from-store", second);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task AFailingExchangeFailsAllWaitersAndTheNextCallTriesAgain()
    {
        var gate = new TaskCompletionSource();
        var fail = true;
        var handler = new ScriptedHandler(
            _ => fail ? new HttpResponseMessage(HttpStatusCode.BadGateway) : Json("""{"token":"jwt","expires_in":900}"""),
            gate.Task);
        var source = CreateSource(handler, out _);

        var calls = Enumerable.Range(0, 4)
            .Select(_ => source.GetTokenAsync("bakery-a", Store, Alice, Ct).AsTask()).ToArray();
        gate.SetResult();
        foreach (var call in calls)
        {
            await Assert.ThrowsAsync<CommerceSsoException>(async () => await call);
        }

        Assert.Single(handler.Calls);
        fail = false;
        Assert.Equal("jwt", await source.GetTokenAsync("bakery-a", Store, Alice, Ct));
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task AWaiterThatGivesUpDoesNotCancelTheExchangeOfTheOthers()
    {
        var gate = new TaskCompletionSource();
        var handler = new ScriptedHandler(_ => Json("""{"token":"jwt","expires_in":900}"""), gate.Task);
        var source = CreateSource(handler, out _);
        using var cts = new CancellationTokenSource();

        var impatient = source.GetTokenAsync("bakery-a", Store, Alice, cts.Token).AsTask();
        var patient = source.GetTokenAsync("bakery-a", Store, Alice, Ct).AsTask();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await impatient);
        gate.SetResult();

        Assert.Equal("jwt", await patient);
        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task ASlowStoreOfOneTenantDoesNotDelayAnotherTenant()
    {
        var hangA = new TaskCompletionSource();
        var handler = new HostGatedHandler(hangA.Task);
        var options = new CommerceSsoOptions();
        options.Stores["bakery-a"] = new CommerceSsoStore { Secret = "s3cret-a" };
        options.Stores["bakery-b"] = new CommerceSsoStore { Secret = "s3cret-b" };
        var source = new MedusaAdminTokenSource(
            new SingleHandlerClientFactory(handler), new CapturingMemoryCache(), Options.Create(options));

        var slow = source.GetTokenAsync("bakery-a", Store, Alice, Ct).AsTask();
        var fast = await source.GetTokenAsync("bakery-b", new Uri("http://store-b.test:9000"), Alice, Ct)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal("jwt-store-b.test", fast);
        Assert.False(slow.IsCompleted);
        hangA.SetResult();
        Assert.Equal("jwt-store-a.test", await slow);
    }

    /// <summary>Answers at once, except the store of tenant A, which hangs until released.</summary>
    private sealed class HostGatedHandler(Task releaseA) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            if (host == "store-a.test")
            {
                await releaseA;
            }

            return Json($$"""{"token":"jwt-{{host}}","expires_in":900}""");
        }
    }

    [Fact]
    public async Task TenantWithoutASecretFailsBeforeAnyHttpCall()
    {
        var handler = new ScriptedHandler(_ => Json("{}"));
        var source = CreateSource(handler, out _);

        await Assert.ThrowsAsync<CommerceSsoNotConfiguredException>(
            async () => await source.GetTokenAsync("bakery-z", Store, Alice, Ct));
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}")]
    [InlineData(HttpStatusCode.Forbidden, "{\"message\":\"internal-store-detail\"}")]
    [InlineData(HttpStatusCode.InternalServerError, "boom")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "{\"expires_in\":900}")]
    [InlineData(HttpStatusCode.OK, "{\"token\":\"\",\"expires_in\":900}")]
    public async Task StoreFailuresBecomeCommerceSsoExceptionWithoutUpstreamDetails(HttpStatusCode status, string body)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        var source = CreateSource(handler, out var cache);

        var exception = await Assert.ThrowsAsync<CommerceSsoException>(
            async () => await source.GetTokenAsync("bakery-a", Store, Alice, Ct));

        Assert.DoesNotContain("internal-store-detail", exception.Message, StringComparison.Ordinal);
        Assert.Empty(cache.Entries);
    }

    [Fact]
    public async Task ConnectionFailureBecomesCommerceSsoException()
    {
        var source = CreateSource(new ScriptedHandler(_ => throw new HttpRequestException("connection refused")), out _);

        var exception = await Assert.ThrowsAsync<CommerceSsoException>(
            async () => await source.GetTokenAsync("bakery-a", Store, Alice, Ct));
        Assert.IsType<HttpRequestException>(exception.InnerException);
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsAStoreFailure()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var source = CreateSource(new ScriptedHandler(_ => Json("""{"token":"jwt","expires_in":900}""")), out _);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await source.GetTokenAsync("bakery-a", Store, Alice, cts.Token));
    }

    private static MedusaAdminTokenSource CreateSource(
        ScriptedHandler handler, out CapturingMemoryCache cache)
    {
        var options = new CommerceSsoOptions();
        options.Stores["bakery-a"] = new CommerceSsoStore { Secret = "s3cret-a" };
        options.Stores["bakery-b"] = new CommerceSsoStore { Secret = "s3cret-b" };
        cache = new CapturingMemoryCache();
        return new MedusaAdminTokenSource(new SingleHandlerClientFactory(handler), cache, Options.Create(options));
    }

    /// <summary>The registrations of the real gateway for the commerce single sign-on, on top of the ServiceDefaults resilience.</summary>
    private static ServiceProvider BuildRealContainer(ScriptedHandler handler)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Sso:Stores:bakery-a:Secret"] = "s3cret-a",
        }).Build());
        // What AddServiceDefaults adds to every client in the gateway.
        services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler());
        services.AddCommerceAdminProxy();
        services.AddHttpClient(MedusaAdminTokenSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task TheSourceIsASingletonSoParallelCallsFromDifferentRequestsReachTheStoreOnce()
    {
        var gate = new TaskCompletionSource();
        var handler = new ScriptedHandler(_ => Json("""{"token":"jwt","expires_in":900}"""), gate.Task);
        await using var provider = BuildRealContainer(handler);

        var calls = Enumerable.Range(0, 6).Select(_ =>
        {
            using var scope = provider.CreateScope();
            return scope.ServiceProvider.GetRequiredService<ICommerceAdminTokenSource>()
                .GetTokenAsync("bakery-a", Store, Alice, Ct).AsTask();
        }).ToArray();
        gate.SetResult();
        var tokens = await Task.WhenAll(calls);

        Assert.All(tokens, token => Assert.Equal("jwt", token));
        Assert.Single(handler.Calls);
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        Assert.Same(
            first.ServiceProvider.GetRequiredService<ICommerceAdminTokenSource>(),
            second.ServiceProvider.GetRequiredService<ICommerceAdminTokenSource>());
    }

    [Fact]
    public async Task AFailingStoreIsCalledExactlyOnceWithoutRetriesOrCircuitBreaking()
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await using var provider = BuildRealContainer(handler);
        var source = provider.GetRequiredService<ICommerceAdminTokenSource>();

        await Assert.ThrowsAsync<CommerceSsoException>(async () => await source.GetTokenAsync("bakery-a", Store, Alice, Ct));

        Assert.Single(handler.Calls);
    }

    private sealed class SingleHandlerClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed record Call(HttpMethod Method, Uri Uri, Dictionary<string, string[]> Headers, string Body);

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond, Task? gate = null)
        : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Calls)
            {
                Calls.Add(new Call(
                    request.Method,
                    request.RequestUri!,
                    request.Headers.ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase),
                    body));
            }

            if (gate is not null)
            {
                await gate;
            }

            return respond(request);
        }
    }

    /// <summary>Records what the token source stores, so the test can assert the expiry it chose.</summary>
    private sealed class CapturingMemoryCache : IMemoryCache
    {
        private readonly Dictionary<object, CapturedEntry> _entries = [];

        public IReadOnlyCollection<CapturedEntry> Entries => _entries.Values;

        public ICacheEntry CreateEntry(object key) => new CapturedEntry(key, _entries);

        public bool TryGetValue(object key, out object? value)
        {
            lock (_entries)
            {
                var found = _entries.TryGetValue(key, out var entry);
                value = entry?.Value;
                return found;
            }
        }

        public void Remove(object key)
        {
            lock (_entries)
            {
                _entries.Remove(key);
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class CapturedEntry(object key, Dictionary<object, CapturedEntry> owner) : ICacheEntry
    {
        public object Key { get; } = key;

        public object? Value { get; set; }

        public DateTimeOffset? AbsoluteExpiration { get; set; }

        public TimeSpan? AbsoluteExpirationRelativeToNow { get; set; }

        public TimeSpan? SlidingExpiration { get; set; }

        public IList<IChangeToken> ExpirationTokens { get; } = [];

        public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks { get; } = [];

        public CacheItemPriority Priority { get; set; }

        public long? Size { get; set; }

        public void Dispose()
        {
            lock (owner)
            {
                owner[Key] = this;
            }
        }
    }

    /// <summary>
    /// Simulates a concurrent exchange populating the cache right after the first miss, before this call starts its own exchange.
    /// </summary>
    private sealed class PopulateOnFirstMissCache(string peerToken) : IMemoryCache
    {
        private readonly CapturingMemoryCache _inner = new();
        private bool _populated;

        public ICacheEntry CreateEntry(object key) => _inner.CreateEntry(key);

        public bool TryGetValue(object key, out object? value)
        {
            if (_inner.TryGetValue(key, out value))
            {
                return true;
            }

            if (!_populated)
            {
                _populated = true;
                _inner.Set(key, peerToken);
            }

            return false;
        }

        public void Remove(object key) => _inner.Remove(key);

        public void Dispose() => _inner.Dispose();
    }
}
