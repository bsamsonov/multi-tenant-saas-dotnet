using System.Globalization;
using Microsoft.AspNetCore.Authentication;

namespace OneBiz.Website.Sso;

/// <summary>
/// Helpers for stamping and reading the absolute Keycloak sign-in timestamp stored in
/// authentication ticket properties on site tenants.
/// </summary>
internal static class SiteSsoSession
{
    public const string TimestampPropertyKey = "onebiz_sso_at";

    public static readonly object PendingStampHttpContextKey = new();

    public static void WriteTimestamp(AuthenticationProperties properties, DateTimeOffset utcTimestamp) =>
        properties.Items[TimestampPropertyKey] = utcTimestamp
            .ToUniversalTime()
            .ToString("O", CultureInfo.InvariantCulture);

    public static bool TryReadTimestamp(AuthenticationProperties? properties, out DateTimeOffset utcTimestamp)
    {
        if (properties is not null
            && properties.Items.TryGetValue(TimestampPropertyKey, out var raw)
            && !string.IsNullOrWhiteSpace(raw)
            && DateTimeOffset.TryParseExact(
                raw,
                "O",
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed)
            && parsed.Offset == TimeSpan.Zero)
        {
            utcTimestamp = parsed;
            return true;
        }

        utcTimestamp = default;
        return false;
    }

    /// <summary>
    /// Ticket expiry for a sign-in stamp. Authentication ticket properties serialize ExpiresUtc with
    /// whole-second precision (truncating), so the deadline is rounded up to the next whole second:
    /// the cookie never ends before stamp + lifetime. The precise deadline is enforced from the stamp.
    /// </summary>
    public static DateTimeOffset ComputeExpiry(DateTimeOffset utcStamp, TimeSpan lifetime)
    {
        var deadline = utcStamp.ToUniversalTime() + lifetime;
        var remainder = deadline.Ticks % TimeSpan.TicksPerSecond;
        return remainder == 0 ? deadline : deadline.AddTicks(TimeSpan.TicksPerSecond - remainder);
    }

    public static void RemoveTimestamp(AuthenticationProperties properties) =>
        properties.Items.Remove(TimestampPropertyKey);
}
