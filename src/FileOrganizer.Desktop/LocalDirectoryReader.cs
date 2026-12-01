using System.IO.Enumeration;

namespace FileOrganizer.Desktop;

internal sealed record PaneEntry(string Name, bool IsDirectory, bool IsReparsePoint, long? Length, DateTimeOffset? ModifiedUtc);

internal sealed class PaneBrowseException(string message) : IOException(message);

internal static class LocalDirectoryReader
{
    private const int MaxEntries = 10_000;

    public static Task<IReadOnlyList<PaneEntry>> ReadAsync(string location, CancellationToken cancellationToken) =>
        ReadAsync(location, MaxEntries, cancellationToken);

    internal static Task<IReadOnlyList<PaneEntry>> ReadAsync(string location, int maxEntries, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<PaneEntry>>(() => Read(location, maxEntries, cancellationToken), cancellationToken);

    private static IReadOnlyList<PaneEntry> Read(string location, int maxEntries, CancellationToken cancellationToken)
    {
        var root = Path.GetPathRoot(location);
        if (!Path.IsPathFullyQualified(location) || root is null)
            throw new PaneBrowseException("Enter a valid absolute folder path.");

        if (OperatingSystem.IsWindows() &&
            (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
             root[2] != Path.DirectorySeparatorChar || location.AsSpan(2).Contains(':') ||
             new DriveInfo(root).DriveType == DriveType.Network))
        {
            throw new PaneBrowseException("Choose a local drive folder. Network and device paths are unavailable.");
        }

        // Check each path segment before browsing. Replacement between the check and open can
        // still redirect a path, so this check applies to stable paths.
        var current = root;
        CheckDirectory(current, cancellationToken);
        foreach (var segment in location[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            CheckDirectory(current, cancellationToken);
        }

        var entries = new FileSystemEnumerable<PaneEntry>(location, static (ref FileSystemEntry entry) =>
        {
            var link = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
            return new PaneEntry(entry.FileName.ToString(), entry.IsDirectory, link,
                entry.IsDirectory || link ? null : entry.Length, link ? null : entry.LastWriteTimeUtc);
        }, new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false });
        var rows = new List<PaneEntry>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rows.Count == maxEntries)
                throw new PaneBrowseException($"This folder has more than {maxEntries:N0} entries. Choose a smaller folder.");

            rows.Add(entry);
        }
        return rows;
    }

    private static void CheckDirectory(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new PaneBrowseException("Links and junctions cannot be opened in Files.");

        if ((attributes & FileAttributes.Directory) == 0)
            throw new PaneBrowseException("That path points to a file. Choose a folder.");
    }
}
