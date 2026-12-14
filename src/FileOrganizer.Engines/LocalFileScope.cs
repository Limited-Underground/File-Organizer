namespace FileOrganizer.Engines;

/// <summary>
/// The folders a transfer may read from or write to. Keys are full local paths inside one of these
/// roots. Network, device and alternate-stream paths, links and junctions are refused. Moved sources
/// and replaced destinations are kept under a retention folder in the same root, so the guarded
/// rename that puts them there never leaves the volume.
/// </summary>
public sealed class LocalFileScope
{
    public const string DefaultRetentionFolder = ".file-organizer-retained";
    private readonly string[] roots;

    public LocalFileScope(IEnumerable<string> roots, string retentionFolderName = DefaultRetentionFolder)
    {
        ArgumentNullException.ThrowIfNull(roots);
        if (string.IsNullOrWhiteSpace(retentionFolderName) || retentionFolderName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Invalid retention folder name.", nameof(retentionFolderName));
        RetentionFolderName = retentionFolderName;
        this.roots = roots.Select(NormalizeRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (this.roots.Length == 0) throw new ArgumentException("At least one root is required.", nameof(roots));
        foreach (var root in this.roots)
        {
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException("A transfer root does not exist.");
            CheckNoLinks(Path.GetPathRoot(root)!, root, includeLast: true);
        }
    }

    public string RetentionFolderName { get; }
    public IReadOnlyList<string> Roots => roots;

    /// <summary>Validates a key and returns its normalized full path.</summary>
    public string Resolve(string key)
    {
        var path = NormalizePath(key);
        var root = RootOf(path);
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A transfer names a file inside a root, not the root itself.", nameof(key));
        var relative = path[Prefix(root).Length..];
        if (relative.Split(Path.DirectorySeparatorChar)[0].Equals(RetentionFolderName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The retention folder is not a transfer source or destination.", nameof(key));
        // Every folder between the root and the file must be a real folder, not a link or junction.
        CheckNoLinks(root, Path.GetDirectoryName(path)!, includeLast: true);
        return path;
    }

    public string RootOf(string path)
    {
        foreach (var root in roots.OrderByDescending(r => r.Length))
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(Prefix(root), StringComparison.OrdinalIgnoreCase))
                return root;
        throw new UnauthorizedAccessException("The path is outside the transfer roots.");
    }

    public string PartialPath(Guid operationId, string destinationPath) =>
        Path.Combine(Path.GetDirectoryName(destinationPath)!, $".fo-partial-{operationId:N}");

    public string RetainedSourcePath(Guid operationId, string sourcePath) =>
        Path.Combine(RootOf(sourcePath), RetentionFolderName, operationId.ToString("N"), Path.GetFileName(sourcePath));

    public string DisplacedDestinationPath(Guid itemId, string destinationPath) =>
        Path.Combine(RootOf(destinationPath), RetentionFolderName, itemId.ToString("N"), "replaced", Path.GetFileName(destinationPath));

    private static string Prefix(string root) =>
        Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;

    internal static void CheckNoLinks(string from, string to, bool includeLast)
    {
        var current = from;
        var segments = to.Length > from.Length
            ? to[from.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries) : [];
        for (var index = 0; index < segments.Length; index++)
        {
            current = Path.Combine(current, segments[index]);
            if (!includeLast && index == segments.Length - 1) break;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Links and junctions are not followed by transfers.");
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("A path segment is a file, not a folder.");
        }
    }

    private static string NormalizeRoot(string root)
    {
        var path = NormalizePath(root);
        return Path.TrimEndingDirectorySeparator(path);
    }

    internal static string NormalizePath(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Transfers run on Windows.");
        if (!Path.IsPathFullyQualified(value) || value.Any(char.IsControl))
            throw new ArgumentException("A full local path is required.", nameof(value));
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        var root = Path.GetPathRoot(path);
        if (root is null || root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' ||
            root[2] != Path.DirectorySeparatorChar || path.AsSpan(2).Contains(':') ||
            new DriveInfo(root).DriveType == DriveType.Network)
            throw new ArgumentException("Choose a local drive path. Network and device paths are not supported.", nameof(value));
        return path;
    }
}
