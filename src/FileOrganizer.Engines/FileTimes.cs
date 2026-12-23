using System.Runtime.Versioning;

namespace FileOrganizer.Engines;

/// <summary>Sets a finished copy's "last changed" time, as backups already do.</summary>
[SupportedOSPlatform("windows")]
public static class FileTimes
{
    /// <summary>
    /// Sets the time on a file inside the scope. Every folder on the way is checked and held in place,
    /// and a link is refused, so the time never lands on a file outside the scope. With an expected
    /// length, a file of another size (replaced meanwhile by something else) is left alone.
    /// </summary>
    /// <returns>False when the file is not the expected size; nothing was changed.</returns>
    public static bool SetLastWrite(LocalFileScope scope, string key, DateTime utc, long? expectedLength = null)
    {
        var path = scope.Resolve(key);
        using var parents = new PinnedDirectories();
        parents.Pin(scope.RootOf(path), Path.GetDirectoryName(path)!);
        using var handle = NativeFile.OpenForTimestamp(path);
        if (expectedLength is { } length && RandomAccess.GetLength(handle) != length) return false;
        File.SetLastWriteTimeUtc(handle, utc);
        return true;
    }
}
