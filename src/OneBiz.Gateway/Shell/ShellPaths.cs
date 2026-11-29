namespace OneBiz.Gateway.Shell;

/// <summary>
/// The URL space that never belongs to the shell. One list for the static file guard and the SPA fallback,
/// so a client route can never shadow a gateway, API or proxied path.
/// </summary>
internal static class ShellPaths
{
    /// <summary>The Vite output folder with fingerprinted files; the only reserved prefix that static files may serve.</summary>
    public const string Assets = "/assets";

    private static readonly string[] Reserved =
    [
        "api", "bff", "apps", "sites", "signin-oidc", "signout-callback-oidc", "health", "alive", "assets",
    ];

    /// <summary>True when the first path segment (case-insensitive) is a reserved prefix: <c>/api</c> and <c>/API/x</c>, not <c>/apiary</c>.</summary>
    public static bool IsReserved(PathString path)
    {
        // Leading slashes are skipped the way a file provider skips them, so "//api/x" cannot slip past.
        var value = path.Value.AsSpan().TrimStart('/');
        var end = value.IndexOf('/');
        var first = end < 0 ? value : value[..end];
        foreach (var prefix in Reserved)
        {
            if (first.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsAssets(PathString path) => path.StartsWithSegments(Assets, StringComparison.OrdinalIgnoreCase);

    /// <summary>Files are served from the root, except below a reserved prefix. <c>/assets/**</c> is the build output itself.</summary>
    public static bool CanServeFile(PathString path) => !IsReserved(path) || IsAssets(path);

    /// <summary>A client route: no file extension in the last segment and not reserved.</summary>
    public static bool IsClientRoute(PathString path)
    {
        if (IsReserved(path))
        {
            return false;
        }

        var value = path.Value.AsSpan();
        var lastSlash = value.LastIndexOf('/');
        return !Path.HasExtension(value[(lastSlash + 1)..]);
    }
}
