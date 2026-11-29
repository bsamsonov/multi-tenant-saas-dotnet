using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;

namespace OneBiz.Gateway.Auth;

/// <summary>
/// The tenant the user is working in now, and the immutable session id that keys it in <see cref="SessionTenantStore"/>.
/// Both live in the session's <see cref="AuthenticationProperties"/> while a request runs. The ticket store keeps the
/// selection out of the stored ticket (it owns the overlay), so the cookie ticket and the selection are written apart.
/// The one place that knows the item names.
/// </summary>
internal static class TenantSelection
{
    private const string Key = "onebiz.tenant";
    private const string SessionIdKey = "onebiz.session-id";

    public static string? Get(AuthenticationProperties properties) =>
        properties.Items.TryGetValue(Key, out var tenant) ? tenant : null;

    public static void Set(AuthenticationProperties properties, string tenant) => properties.Items[Key] = tenant;

    public static void Clear(AuthenticationProperties properties) => properties.Items.Remove(Key);

    /// <summary>The random id given at login; it never changes, so every renewal of the ticket writes the same value back.</summary>
    public static string? GetSessionId(AuthenticationProperties properties) =>
        properties.Items.TryGetValue(SessionIdKey, out var id) && !string.IsNullOrEmpty(id) ? id : null;

    public static void SetSessionId(AuthenticationProperties properties, string sessionId) =>
        properties.Items[SessionIdKey] = sessionId;

    public static string NewSessionId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
