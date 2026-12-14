using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FileOrganizer.Engines;

/// <summary>Keep every checked folder in place until the caller finishes using its children.</summary>
[SupportedOSPlatform("windows")]
internal sealed class PinnedDirectories : IDisposable
{
    private readonly List<SafeFileHandle> handles = [];

    public void Pin(string root, string directory)
    {
        if (directory.Equals(root, StringComparison.OrdinalIgnoreCase)) return;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The path is outside the backup destination.");

        var current = root;
        foreach (var part in directory[prefix.Length..].Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            handles.Add(NativeFile.PinDirectory(current));
        }
    }

    public void Dispose()
    {
        foreach (var handle in handles) handle.Dispose();
    }
}
