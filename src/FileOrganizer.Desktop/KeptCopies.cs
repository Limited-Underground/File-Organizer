using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>Why File Organizer kept a file: the original of a move, or a copy that a newer version replaced.</summary>
internal enum KeptReason { Moved, Replaced }

/// <summary>
/// One kept older copy in a hidden .file-organizer-retained folder. <see cref="OriginalPath"/> comes from
/// the transfer records and is null when no record names it.
/// </summary>
internal sealed record KeptCopy(string Path, string Name, string RetentionFolder, KeptReason Reason, string? OriginalPath,
    DateTime KeptUtc, long Bytes);

internal sealed record KeptCopyScan(IReadOnlyList<KeptCopy> Copies, int RetentionFolders, bool Truncated, IReadOnlyList<string> Problems);

internal interface IKeptCopySource
{
    Task<KeptCopyScan> ScanAsync(CancellationToken token);
}

/// <summary>
/// Finds kept older copies without changing anything. A retention folder sits at the top of each folder
/// a transfer used, so the folders to check are found by walking up from every file in the transfer
/// records and from every backup job's folders. Inside it, &lt;id&gt;\&lt;file&gt; is the original of a move
/// and &lt;id&gt;\replaced\&lt;file&gt; is a copy that a newer version replaced; the id links it to its record.
/// Links and junctions are never followed.
/// </summary>
internal sealed class KeptCopyScanner(ITransferQueueStore transfers, IBackupJobStore jobs, string retentionFolderName = ".file-organizer-retained")
    : IKeptCopySource
{
    public const int MaximumCopies = 5000;

    public async Task<KeptCopyScan> ScanAsync(CancellationToken token)
    {
        var problems = new List<string>();
        var items = await transfers.LoadAsync(token);
        IReadOnlyList<BackupJob> backupJobs = [];
        try { backupJobs = await jobs.LoadAsync(token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            problems.Add("The saved backup jobs could not be read, so their folders were not checked.");
        }
        return await Task.Run(() => Scan(items, backupJobs, problems, token), token);
    }

    private KeptCopyScan Scan(IReadOnlyList<TransferItem> items, IReadOnlyList<BackupJob> backupJobs, List<string> problems, CancellationToken token)
    {
        var starts = new List<string>();
        foreach (var item in items)
        {
            starts.Add(Parent(item.Request.SourceKey));
            starts.Add(Parent(item.Request.DestinationKey));
        }
        foreach (var job in backupJobs)
        {
            starts.Add(job.Destination);
            starts.AddRange(job.Sources.Select(source => source.Folder));
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var start in starts)
        {
            token.ThrowIfCancellationRequested();
            for (var folder = Full(start); folder is not null && visited.Add(folder); folder = Path.GetDirectoryName(folder))
            {
                var retention = Path.Combine(folder, retentionFolderName);
                if (IsRealFolder(retention)) folders.Add(retention);
            }
        }

        var moved = new Dictionary<Guid, TransferItem>();
        var replaced = new Dictionary<Guid, TransferItem>();
        foreach (var item in items)
        {
            replaced[item.Id] = item;
            if (item.OperationId is { } operation) moved[operation] = item;
        }

        var copies = new List<KeptCopy>();
        var truncated = false;
        foreach (var retention in folders)
        {
            try
            {
                foreach (var entry in new DirectoryInfo(retention).EnumerateDirectories())
                {
                    token.ThrowIfCancellationRequested();
                    if (!Guid.TryParseExact(entry.Name, "N", out var id) || IsLink(entry)) continue;
                    var kept = entry.CreationTimeUtc;
                    truncated |= Add(copies, entry, retention, KeptReason.Moved, moved.TryGetValue(id, out var m) ? m.Request.SourceKey : null, kept);
                    var replacedFolder = new DirectoryInfo(Path.Combine(entry.FullName, "replaced"));
                    if (replacedFolder.Exists && !IsLink(replacedFolder))
                        truncated |= Add(copies, replacedFolder, retention, KeptReason.Replaced,
                            replaced.TryGetValue(id, out var r) ? r.Request.DestinationKey : null, kept);
                    if (truncated) break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"Could not read {retention} ({(ex is UnauthorizedAccessException ? "access denied" : "read error")}).");
            }
            if (truncated) break;
        }
        return new KeptCopyScan(copies.OrderBy(c => c.RetentionFolder, StringComparer.OrdinalIgnoreCase).ThenByDescending(c => c.KeptUtc).ToArray(),
            folders.Count, truncated, problems);
    }

    /// <summary>Adds the files directly in <paramref name="folder"/>. Returns true when the limit is reached.</summary>
    private static bool Add(List<KeptCopy> copies, DirectoryInfo folder, string retention, KeptReason reason, string? original, DateTime kept)
    {
        foreach (var file in folder.EnumerateFiles())
        {
            if (IsLink(file)) continue;
            if (copies.Count >= MaximumCopies) return true;
            copies.Add(new KeptCopy(file.FullName, file.Name, retention, reason,
                original is not null && Path.GetFileName(original).Equals(file.Name, StringComparison.OrdinalIgnoreCase) ? original : null,
                kept, file.Length));
        }
        return false;
    }

    private static string Parent(string path) => Path.GetDirectoryName(path) ?? path;

    private static string? Full(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static bool IsRealFolder(string path)
    {
        try { return Directory.Exists(path) && !IsLink(new DirectoryInfo(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsLink(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;
}
