using Microsoft.Extensions.FileProviders;

namespace OneBiz.Gateway.Shell;

/// <summary>The shell's build output directory, or nothing when <c>Shell:Root</c> is not configured.</summary>
internal sealed class ShellSite : IDisposable
{
    private readonly PhysicalFileProvider? _files;

    public ShellSite(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        // The build watcher fills the directory a moment after the gateway starts.
        Directory.CreateDirectory(root);
        _files = new PhysicalFileProvider(root);
    }

    public IFileProvider? Files => _files;

    public void Dispose() => _files?.Dispose();
}
