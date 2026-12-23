using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;

namespace FileOrganizer.Desktop;

/// <summary>
/// One transfer queue run at a time across the app. Backups and copies from the Files page each open
/// a queue on the same profile database, so they take turns instead of running side by side.
/// </summary>
internal sealed class TransferLock
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

/// <summary>Copy or move the named entries of one folder into another folder.</summary>
internal sealed record FileTransferRequest(OperationMode Mode, string SourceFolder, IReadOnlyList<string> Names, string DestinationFolder);

/// <summary>Where a copy or move is: files finished out of the files queued, and the file in progress.</summary>
internal sealed record FileTransferProgress(int Done, int Total, string? CurrentFile, bool Waiting = false);

/// <summary>
/// What happened. <see cref="Conflicts"/> names files that already exist at the destination: they were
/// not copied and wait in the queue for a choice. <see cref="Folders"/> counts the selected folders, whose
/// files went through the queue one by one. Names are relative to the source folder, for example "Photos\a.jpg".
/// </summary>
internal sealed record FileTransferResult(OperationMode Mode, int Done, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Problems,
    int Folders, bool Stopped = false);

internal interface IFileTransferService
{
    Task<FileTransferResult> RunAsync(FileTransferRequest request, IProgress<FileTransferProgress> progress, CancellationToken token);
}

/// <summary>
/// Copies or moves files through the verified transfer queue: every copy is checked against its
/// source, a move removes the source only after that check and keeps the original in the hidden
/// retention folder, and a name that already exists is never overwritten.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class QueueFileTransferService(AppDataPaths paths, TransferLock transfers, FilesTransferLedger? ledger = null,
    int maximumFiles = QueueFileTransferService.MaximumFiles) : IFileTransferService
{
    /// <summary>The most files one copy or move takes, folders included.</summary>
    public const int MaximumFiles = 20_000;
    private const int MaximumProblems = 200;

    /// <summary>Runs off the UI thread: walking a large folder and the bookkeeping never freeze the window.</summary>
    public Task<FileTransferResult> RunAsync(FileTransferRequest request, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => RunCoreAsync(request, progress, token), CancellationToken.None);
    }

    private async Task<FileTransferResult> RunCoreAsync(FileTransferRequest request, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.SourceFolder));
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.DestinationFolder));
        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase))
            return Problem(request, "Both panes show the same folder. Open a different folder in the other pane.");

        var files = new List<string>();
        var folders = new List<string>();
        var emptyFolders = new List<string>();
        var problems = new List<string>();
        foreach (var name in request.Names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(['\\', '/', ':']) >= 0) { problems.Add($"{name}: not a file name in this folder"); continue; }
            var path = Path.Combine(source, name);
            var attributes = File.Exists(path) || Directory.Exists(path) ? File.GetAttributes(path) : (FileAttributes?)null;
            if (attributes is null) problems.Add($"{name}: no longer in this folder");
            else if ((attributes.Value & FileAttributes.ReparsePoint) != 0) problems.Add($"{name}: links are not copied");
            else if ((attributes.Value & FileAttributes.Directory) == 0) files.Add(name);
            else if (name.Equals(LocalFileScope.DefaultRetentionFolder, StringComparison.OrdinalIgnoreCase))
                problems.Add($"{name}: the kept-copies folder is not copied or moved");
            else if (destination.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                destination.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                problems.Add($"{name}: a folder cannot go into itself");
            else
            {
                folders.Add(name);
                if (!Walk(source, name, files, emptyFolders, problems, token)) break;
            }
            if (files.Count + emptyFolders.Count > maximumFiles) break;
        }
        if (files.Count + emptyFolders.Count > maximumFiles)
            return Problem(request, $"The selection holds more than {maximumFiles.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)} files and folders. Choose fewer files or smaller folders.");
        if (problems.Count > MaximumProblems)
            problems = [.. problems.Take(MaximumProblems), $"… and {(problems.Count - MaximumProblems).ToString("N0", System.Globalization.CultureInfo.CurrentCulture)} more."];
        if (token.IsCancellationRequested) return new(request.Mode, 0, [], problems, folders.Count, Stopped: true);
        if (files.Count == 0 && emptyFolders.Count == 0) return new(request.Mode, 0, [], problems, folders.Count);

        progress.Report(new FileTransferProgress(0, files.Count, null, Waiting: transfers.Gate.CurrentCount == 0));
        try { await transfers.Gate.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(request.Mode, 0, [], problems, folders.Count, Stopped: true);
        }
        try { return await RunQueueAsync(request.Mode, source, destination, files, folders, emptyFolders, problems, progress, token); }
        finally { transfers.Gate.Release(); }
    }

    /// <summary>
    /// Lists every file under a selected folder (relative to <paramref name="source"/>), and the folders
    /// with nothing in them. Links are never followed, and kept-copies folders and unfinished partial
    /// files are left out.
    /// </summary>
    /// Returns false when it stopped early: the budget (one over the limit) ran out, or Stop was pressed.
    private bool Walk(string source, string top, List<string> files, List<string> emptyFolders, List<string> problems, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(top);
        while (pending.TryPop(out var relative))
        {
            if (token.IsCancellationRequested || files.Count + emptyFolders.Count > maximumFiles) return false;
            var empty = true;
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(Path.Combine(source, relative)).EnumerateFileSystemInfos().ToArray(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{relative}: could not be read, so it was left out");
                continue;
            }
            foreach (var entry in entries)
            {
                empty = false;
                var child = Path.Combine(relative, entry.Name);
                if (files.Count + emptyFolders.Count > maximumFiles) return false;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) problems.Add($"{child}: links are not copied");
                else if ((entry.Attributes & FileAttributes.Directory) == 0)
                {
                    if (!entry.Name.StartsWith(".fo-partial-", StringComparison.OrdinalIgnoreCase)) files.Add(child);
                }
                else if (entry.Name.Equals(LocalFileScope.DefaultRetentionFolder, StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{child}: kept copies are not copied or moved");
                else pending.Push(child);
            }
            if (empty) emptyFolders.Add(relative);
        }
        return true;
    }

    private async Task<FileTransferResult> RunQueueAsync(OperationMode mode, string source, string destination, List<string> files,
        List<string> folders, List<string> emptyFolders, List<string> problems, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        LocalFileScope scope;
        try { scope = new LocalFileScope([source, destination]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(mode, 0, [], [.. problems, "One of the folders is missing, not allowed, or reached through a link."], folders.Count);
        }
        // Empty folders are made at the destination too. The scope check refuses a path through a link.
        foreach (var relative in emptyFolders)
        {
            try
            {
                scope.Resolve(Path.Combine(destination, relative, "folder"));
                Directory.CreateDirectory(Path.Combine(destination, relative));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                problems.Add($"{relative}: the empty folder could not be made");
            }
        }
        var queue = new TransferQueue(new SqliteTransferQueueStore(paths), new SqliteOperationJournal(paths), new LocalOperationFileSystem(scope));
        // Queueing is never cut off half-way by the token: Stop is checked between items, and the items
        // already queued are then taken out again below, like any other unstarted item.
        await queue.LoadAsync(CancellationToken.None);
        var items = new List<(TransferItem Item, string Name)>();
        var unrecorded = new List<Guid>();
        foreach (var name in files)
        {
            if (token.IsCancellationRequested) break;
            var item = await queue.AddAsync(new TransferRequest(Path.Combine(source, name), Path.Combine(destination, name), mode), CancellationToken.None);
            items.Add((item, name));
            unrecorded.Add(item.Id);
            // Recorded in batches and before running, so anything left waiting shows on the Transfers page.
            if (unrecorded.Count >= 500) { ledger?.Add(unrecorded); unrecorded.Clear(); }
        }
        if (unrecorded.Count > 0) ledger?.Add(unrecorded);
        var ids = items.Select(entry => entry.Item.Id).ToHashSet();
        var done = 0;
        void OnChanged(TransferItem item)
        {
            if (!ids.Contains(item.Id)) return;
            if (item.State is TransferState.Completed or TransferState.Conflict or TransferState.Failed or TransferState.NeedsAttention
                or TransferState.Cancelled or TransferState.Skipped) Interlocked.Increment(ref done);
            progress.Report(new FileTransferProgress(Volatile.Read(ref done), ids.Count,
                item.State == TransferState.Running ? Path.GetRelativePath(source, item.Request.SourceKey) : null));
        }
        queue.ItemChanged += OnChanged;
        var times = TransferTimes.Read(items.Select(entry => entry.Item));
        // Stop pauses the queue at the next chunk boundary instead of cancelling the run mid-file;
        // the paused and unstarted files are then taken out of the queue below.
        using (token.Register(queue.Pause))
        {
            try { await queue.RunItemsAsync(ids, CancellationToken.None); }
            finally { queue.ItemChanged -= OnChanged; }
        }
        var stopped = token.IsCancellationRequested;

        var finished = 0;
        var conflicts = new List<string>();
        var final = queue.Items.ToDictionary(i => i.Id);
        var untimed = TransferTimes.Apply(scope, items.Select(entry => final[entry.Item.Id]), times);
        if (untimed > 0) problems.Add($"{untimed} file(s) arrived, but the original \"last changed\" time could not be kept on {(untimed == 1 ? "it" : "them")}.");
        foreach (var (planned, name) in items)
        {
            var item = final[planned.Id];
            switch (item.State)
            {
                case TransferState.Completed: finished++; break;
                case TransferState.Conflict: conflicts.Add(name); break;
                case TransferState.Queued or TransferState.Paused when stopped:
                    // Not finished before Stop: take it out of the queue so it does not linger.
                    await queue.CancelAsync(item.Id, CancellationToken.None);
                    break;
                default: problems.Add($"{name}: {item.DisplayDetail() ?? item.State.ToString()}"); break;
            }
        }
        // A moved folder goes away once nothing is left in it: remove only folders now completely empty,
        // deepest first. A folder still holding a file (a conflict, a problem, or Stop) stays.
        if (mode == OperationMode.Move)
            foreach (var top in folders)
                RemoveEmptyFolders(Path.Combine(source, top));
        return new(mode, finished, conflicts, problems, folders.Count, stopped);
    }

    private static void RemoveEmptyFolders(string folder)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (var child in info.EnumerateDirectories())
                if ((child.Attributes & FileAttributes.ReparsePoint) == 0) RemoveEmptyFolders(child.FullName);
            if (!info.EnumerateFileSystemInfos().Any()) info.Delete(recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static FileTransferResult Problem(FileTransferRequest request, string problem) => new(request.Mode, 0, [], [problem], 0);
}
