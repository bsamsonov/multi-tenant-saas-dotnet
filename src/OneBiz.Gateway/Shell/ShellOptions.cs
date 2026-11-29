namespace OneBiz.Gateway.Shell;

/// <summary>Where the gateway finds the React shell's production build (Vite output).</summary>
internal sealed class ShellOptions
{
    /// <summary>Absolute path to the build output directory. Not set: the gateway serves no shell.</summary>
    public string? Root { get; set; }

    public static bool IsValid(ShellOptions options) =>
        string.IsNullOrWhiteSpace(options.Root) || Path.IsPathFullyQualified(options.Root);
}
