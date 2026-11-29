using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OneBiz.Platform.Tests;

/// <summary>
/// An in-memory stand-in for the parts of the Keycloak admin REST API the platform uses for site sign-in: the token endpoint,
/// <c>GET /admin/realms/{realm}/clients?clientId=</c> and <c>PUT /admin/realms/{realm}/clients/{id}</c> of the sites client.
/// It keeps a mutable client representation, so tests can see what was registered and simulate a realm re-import.
/// </summary>
internal sealed class FakeKeycloak : HttpMessageHandler
{
    public const string ClientUuid = "11111111-2222-3333-4444-555555555555";
    public const string Realm = "onebiz";

    private readonly object _gate = new();
    private string _clientId = ClientUuid;
    private bool _rotateClientIdAfterNextLookup;
    private JsonObject _client = NewClient(ClientUuid);
    private int _tokenCounter;
    private int _inFlight;
    private readonly List<RecordedCall> _calls = [];
    private readonly HashSet<string> _validTokens = [];
    private readonly Queue<HttpStatusCode> _failures = new();

    public int MaxConcurrentAdminCalls { get; private set; }

    /// <summary>Awaited inside every admin call, before it reads or writes the client (simulates a slow Keycloak).</summary>
    public Func<Task>? AdminCallDelay { get; set; }

    public IReadOnlyList<RecordedCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    public IReadOnlyList<RecordedCall> AdminCalls => [.. Calls.Where(c => c.Path.StartsWith("/admin/", StringComparison.Ordinal))];

    public IReadOnlyList<RecordedCall> Writes => [.. AdminCalls.Where(c => c.Method == HttpMethod.Put)];

    public int TokenRequests => Calls.Count(c => c.Path.EndsWith("/protocol/openid-connect/token", StringComparison.Ordinal));

    public string[] RedirectUris
    {
        get
        {
            lock (_gate)
            {
                return [.. _client["redirectUris"]!.AsArray().Select(n => n!.GetValue<string>())];
            }
        }
    }

    public string[] PostLogoutRedirectUris
    {
        get
        {
            lock (_gate)
            {
                var raw = _client["attributes"]!["post.logout.redirect.uris"]?.GetValue<string>() ?? string.Empty;
                return raw.Split("##", StringSplitOptions.RemoveEmptyEntries);
            }
        }
    }

    /// <summary>
    /// The client exactly as the realm import creates it: no site URIs, and the post-logout attribute at Keycloak's default
    /// <c>+</c> (verified against Keycloak 26.8 in <see cref="KeycloakSiteSsoIntegrationTests"/>).
    /// </summary>
    public void ResetRealm()
    {
        lock (_gate)
        {
            _client = NewClient(_clientId);
        }
    }

    /// <summary>
    /// A realm re-import that lands right after the next client lookup was answered: the lookup returns the current client, then
    /// the realm is imported again, the client gets a new id and the old id is unknown (404) to the following update.
    /// </summary>
    public void ReimportRealmAfterNextClientLookup()
    {
        lock (_gate)
        {
            _rotateClientIdAfterNextLookup = true;
        }
    }

    public void SetPostLogoutAttribute(string value)
    {
        lock (_gate)
        {
            _client["attributes"]!["post.logout.redirect.uris"] = value;
        }
    }

    /// <summary>Forgets every issued token (Keycloak restart): the next call with a cached token gets 401.</summary>
    public void RevokeTokens()
    {
        lock (_gate)
        {
            _validTokens.Clear();
        }
    }

    public void FailNextAdminCall(HttpStatusCode status)
    {
        lock (_gate)
        {
            _failures.Enqueue(status);
        }
    }

    public void RemoveClient()
    {
        lock (_gate)
        {
            _client = [];
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _clientId = ClientUuid;
            _rotateClientIdAfterNextLookup = false;
            _client = NewClient(ClientUuid);
            _calls.Clear();
            _failures.Clear();
            MaxConcurrentAdminCalls = 0;
            AdminCallDelay = null;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        var call = new RecordedCall(request.Method, path, request.RequestUri.Query, request.Headers.Authorization?.ToString(), body);
        lock (_gate)
        {
            _calls.Add(call);
        }

        if (path.EndsWith("/protocol/openid-connect/token", StringComparison.Ordinal))
        {
            return IssueToken();
        }

        var inFlight = Interlocked.Increment(ref _inFlight);
        try
        {
            lock (_gate)
            {
                MaxConcurrentAdminCalls = Math.Max(MaxConcurrentAdminCalls, inFlight);
            }

            return await HandleAdminAsync(request, call);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private HttpResponseMessage IssueToken()
    {
        string token;
        lock (_gate)
        {
            token = $"kc-token-{++_tokenCounter}";
            _validTokens.Add(token);
        }

        return Json(HttpStatusCode.OK, $$"""{"access_token":"{{token}}","expires_in":300,"token_type":"Bearer"}""");
    }

    private async Task<HttpResponseMessage> HandleAdminAsync(HttpRequestMessage request, RecordedCall call)
    {
        var bearer = request.Headers.Authorization?.Parameter;
        lock (_gate)
        {
            if (bearer is null || !_validTokens.Contains(bearer))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
        }

        if (AdminCallDelay is { } delay)
        {
            await delay();
        }

        lock (_gate)
        {
            if (_failures.TryDequeue(out var failure))
            {
                return new HttpResponseMessage(failure);
            }

            var clientsPath = $"/admin/realms/{Realm}/clients";
            if (request.Method == HttpMethod.Get && call.Path == clientsPath)
            {
                if (call.Query != "?clientId=onebiz-sites")
                {
                    return Json(HttpStatusCode.OK, "[]");
                }

                var lookup = Json(HttpStatusCode.OK, _client.Count == 0 ? "[]" : $"[{_client.ToJsonString()}]");
                if (_rotateClientIdAfterNextLookup && _client.Count > 0)
                {
                    _rotateClientIdAfterNextLookup = false;
                    _clientId = Guid.NewGuid().ToString();
                    _client["id"] = _clientId;
                }

                return lookup;
            }

            if (request.Method == HttpMethod.Put && call.Path == $"{clientsPath}/{_clientId}" && _client.Count > 0)
            {
                var incoming = JsonNode.Parse(call.Body)!.AsObject();
                // Keycloak keeps the stored secret when the representation carries none.
                var secret = _client["secret"];
                _client = incoming;
                _client["secret"] = secret?.DeepClone();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static JsonObject NewClient(string id) => JsonNode.Parse($$"""
        {
          "id": "{{id}}",
          "clientId": "onebiz-sites",
          "name": "OneBiz Tenant Websites",
          "enabled": true,
          "secret": "**********",
          "standardFlowEnabled": true,
          "redirectUris": [],
          "webOrigins": [],
          "attributes": { "pkce.code.challenge.method": "S256", "post.logout.redirect.uris": "+" },
          "defaultClientScopes": ["basic", "profile", "email", "roles"]
        }
        """)!.AsObject();

    internal sealed record RecordedCall(HttpMethod Method, string Path, string Query, string? Authorization, string Body);
}
