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
/// not copied and wait in the queue for a choice. Folders in the selection are not copied yet.
/// </summary>
internal sealed record FileTransferResult(OperationMode Mode, int Done, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Problems,
    int SkippedFolders, bool Stopped = false);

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
internal sealed class QueueFileTransferService(AppDataPaths paths, TransferLock transfers, FilesTransferLedger? ledger = null) : IFileTransferService
{
    public async Task<FileTransferResult> RunAsync(FileTransferRequest request, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.SourceFolder));
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.DestinationFolder));
        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase))
            return Problem(request, "Both panes show the same folder. Open a different folder in the other pane.");

        var files = new List<string>();
        var folders = 0;
        var problems = new List<string>();
        foreach (var name in request.Names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (name.Length == 0 || name.IndexOfAny(['\\', '/', ':']) >= 0) { problems.Add($"{name}: not a file name in this folder"); continue; }
            var path = Path.Combine(source, name);
            var attributes = File.Exists(path) || Directory.Exists(path) ? File.GetAttributes(path) : (FileAttributes?)null;
            if (attributes is null) problems.Add($"{name}: no longer in this folder");
            else if ((attributes.Value & FileAttributes.ReparsePoint) != 0) problems.Add($"{name}: links are not copied");
            else if ((attributes.Value & FileAttributes.Directory) != 0) folders++;
            else files.Add(name);
        }
        if (files.Count == 0) return new(request.Mode, 0, [], problems, folders);

        progress.Report(new FileTransferProgress(0, files.Count, null, Waiting: transfers.Gate.CurrentCount == 0));
        try { await transfers.Gate.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(request.Mode, 0, [], problems, folders, Stopped: true);
        }
        try { return await RunQueueAsync(request.Mode, source, destination, files, folders, problems, progress, token); }
        finally { transfers.Gate.Release(); }
    }

    private async Task<FileTransferResult> RunQueueAsync(OperationMode mode, string source, string destination, List<string> files, int folders,
        List<string> problems, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        LocalFileScope scope;
        try { scope = new LocalFileScope([source, destination]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(mode, 0, [], [.. problems, "One of the folders is missing, not allowed, or reached through a link."], folders);
        }
        var queue = new TransferQueue(new SqliteTransferQueueStore(paths), new SqliteOperationJournal(paths), new LocalOperationFileSystem(scope));
        await queue.LoadAsync(token);
        var items = new List<(TransferItem Item, string Name)>();
        foreach (var name in files)
        {
            var item = await queue.AddAsync(new TransferRequest(Path.Combine(source, name), Path.Combine(destination, name), mode), token);
            // Recorded at once and before running, so anything left waiting shows on the Transfers page.
            ledger?.Add([item.Id]);
            items.Add((item, name));
        }
        var ids = items.Select(entry => entry.Item.Id).ToHashSet();
        var done = 0;
        void OnChanged(TransferItem item)
        {
            if (!ids.Contains(item.Id)) return;
            if (item.State is TransferState.Completed or TransferState.Conflict or TransferState.Failed or TransferState.NeedsAttention
                or TransferState.Cancelled or TransferState.Skipped) Interlocked.Increment(ref done);
            progress.Report(new FileTransferProgress(Volatile.Read(ref done), ids.Count,
                item.State == TransferState.Running ? Path.GetFileName(item.Request.SourceKey) : null));
        }
        queue.ItemChanged += OnChanged;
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
        foreach (var (planned, name) in items)
        {
            var item = queue.Items.Single(i => i.Id == planned.Id);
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
        return new(mode, finished, conflicts, problems, folders, stopped);
    }

    private static FileTransferResult Problem(FileTransferRequest request, string problem) => new(request.Mode, 0, [], [problem], 0);
}
