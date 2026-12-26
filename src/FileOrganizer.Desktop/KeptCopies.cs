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
            if (item.Plan?.Replacement is { } replacement) replaced[replacement.SlotId] = item;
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

internal interface IKeptCopyRestorer
{
    Task<FileTransferResult> RestoreAsync(KeptCopy copy, IProgress<FileTransferProgress> progress, CancellationToken token);
}

/// <summary>
/// Puts a kept copy back where it came from by copying it through the checked transfer queue, so
/// the copy is verified, keeps its time, and a file already at that name is never overwritten: it
/// waits on the Transfers page for Skip, Keep both or Replace. The kept copy itself stays where it is.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class KeptCopyRestorer(IFileTransferService files, string retentionFolderName = FileOrganizer.Engines.LocalFileScope.DefaultRetentionFolder)
    : IKeptCopyRestorer
{
    public Task<FileTransferResult> RestoreAsync(KeptCopy copy, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (copy.OriginalPath is null) return Problem("Where this copy came from is not recorded, so it cannot be put back automatically. Use Open folder to copy it yourself.");
        if (!File.Exists(copy.Path)) return Problem("The kept copy is no longer there. Press Refresh.");
        string folder;
        try
        {
            var original = Path.GetFullPath(copy.OriginalPath);
            folder = Path.GetDirectoryName(original)!;
            if (!Path.GetFileName(original).Equals(copy.Name, StringComparison.OrdinalIgnoreCase))
                return Problem("The kept copy's name does not match its record, so it was not put back.");
            if (folder.Split(Path.DirectorySeparatorChar).Any(part => part.Equals(retentionFolderName, StringComparison.OrdinalIgnoreCase)))
                return Problem("The original place is inside a kept-copies folder, so it was not put back.");
            if (!Directory.Exists(folder)) MakeFolder(folder, copy.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Problem("The original folder is missing and could not be made again (it may be on a drive that is not connected, or reached through a link).");
        }
        return files.RunAsync(new FileTransferRequest(FileOrganizer.Application.OperationMode.Copy, Path.GetDirectoryName(copy.Path)!, [copy.Name], folder), progress, token);
    }

    // A moved folder is removed once empty, so its original folder may be gone. It is made again only
    // below an existing folder and never through a link or junction.
    private static void MakeFolder(string folder, string name)
    {
        var existing = Path.GetDirectoryName(folder);
        while (existing is not null && !Directory.Exists(existing)) existing = Path.GetDirectoryName(existing);
        if (existing is null) throw new DirectoryNotFoundException("No part of the original folder exists.");
        new FileOrganizer.Engines.LocalFileScope([existing]).Resolve(Path.Combine(folder, name));
        Directory.CreateDirectory(folder);
    }

    private static Task<FileTransferResult> Problem(string text) =>
        Task.FromResult(new FileTransferResult(FileOrganizer.Application.OperationMode.Copy, 0, [], [text], 0));
}
