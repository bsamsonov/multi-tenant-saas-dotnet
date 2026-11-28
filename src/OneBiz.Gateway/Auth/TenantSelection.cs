using Microsoft.AspNetCore.Authentication;

namespace OneBiz.Gateway.Auth;

/// <summary>The tenant the user is working in now. Lives in the session (AuthenticationProperties), not in a token.</summary>
internal static class TenantSelection
{
    private const string Key = "onebiz.tenant";

    public static string? Get(AuthenticationProperties properties) =>
        properties.Items.TryGetValue(Key, out var tenant) ? tenant : null;

    public static void Set(AuthenticationProperties properties, string tenant) => properties.Items[Key] = tenant;

    public static void Clear(AuthenticationProperties properties) => properties.Items.Remove(Key);
}
