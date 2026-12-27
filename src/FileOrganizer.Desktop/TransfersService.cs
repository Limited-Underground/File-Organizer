using System.Runtime.Versioning;
using System.Text.Json;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;

namespace FileOrganizer.Desktop;

/// <summary>
/// The IDs of the queue items the Files page created. Backups share the same queue; only items listed
/// here are shown on the Transfers page. Kept in its own file so older builds, which reject unknown
/// fields in queue items, still read the queue.
/// </summary>
internal sealed class FilesTransferLedger(AppDataPaths paths)
{
    private const int MaximumIds = 100_000;
    private readonly object gate = new();

    private string File => Path.Combine(paths.DataDirectory, "files-transfers.json");

    public IReadOnlySet<Guid> Load()
    {
        lock (gate) return Read();
    }

    public void Add(IEnumerable<Guid> ids)
    {
        lock (gate)
        {
            var all = Read();
            all.UnionWith(ids);
            Write(all);
        }
    }

    /// <summary>
    /// Forgets only these IDs: items seen finished. An ID added meanwhile (a copy just starting) is never
    /// dropped just because an older listing did not include it yet.
    /// </summary>
    public void Forget(IEnumerable<Guid> finished)
    {
        lock (gate)
        {
            var all = Read();
            var removed = false;
            foreach (var id in finished) removed |= all.Remove(id);
            if (removed) Write(all);
        }
    }

    private HashSet<Guid> Read()
    {
        if (!System.IO.File.Exists(File)) return [];
        try
        {
            if (new FileInfo(File).Length <= MaximumIds * 40L)
                return [.. JsonSerializer.Deserialize<Guid[]>(System.IO.File.ReadAllBytes(File)) ?? []];
        }
        catch (JsonException) { }
        // Damaged or oversized: set it aside rather than overwrite it, then start a new list.
        System.IO.File.Move(File, File + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture), overwrite: true);
        return [];
    }

    private void Write(HashSet<Guid> ids)
    {
        Directory.CreateDirectory(paths.DataDirectory);
        var temp = File + ".tmp";
        System.IO.File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(ids.Take(MaximumIds).ToArray()));
        System.IO.File.Move(temp, File, overwrite: true);
    }
}

/// <summary>A copy or move from the Files page that has not finished and may need a choice.</summary>
internal sealed record WaitingTransfer(Guid Id, OperationMode Mode, string Name, string FromFolder, string ToFolder,
    TransferState State, string? Detail, bool RecoveryPending)
{
    public bool CanChoose => State == TransferState.Conflict;
    public bool CanRetry => State is TransferState.Failed || (State is TransferState.NeedsAttention && !RecoveryPending);
    public bool CanContinue => State is TransferState.Paused or TransferState.Queued or TransferState.Running;
    public bool CanRemove => State is TransferState.Conflict or TransferState.Failed or TransferState.Paused or TransferState.Queued;
}

internal enum TransferAction { Skip, KeepBoth, Replace, Retry, Continue, Remove }

/// <summary>What one action did, counted over the items it touched.</summary>
internal sealed record TransferActionResult(int Done, int Skipped, int Removed, int StillWaiting, int Problems, bool Paused, int TimesNotKept = 0);

internal interface ITransfersService
{
    Task<IReadOnlyList<WaitingTransfer>> ListAsync(CancellationToken token);
    Task<TransferActionResult> ActAsync(TransferAction action, IReadOnlyList<Guid> ids, IProgress<FileTransferProgress> progress, CancellationToken token);
    /// <summary>Pauses a running action at the next chunk boundary; its unfinished items stay, paused.</summary>
    void Pause();
}

/// <summary>Lists and acts on the Files page's waiting items through the verified transfer queue.</summary>
[SupportedOSPlatform("windows")]
internal sealed class QueueTransfersService(AppDataPaths paths, TransferLock transfers, FilesTransferLedger ledger) : ITransfersService
{
    private static readonly TransferState[] Waiting =
        [TransferState.Queued, TransferState.Running, TransferState.Paused, TransferState.Conflict, TransferState.Failed, TransferState.NeedsAttention];
    private readonly object gate = new();
    private TransferQueue? current;
    private bool pauseRequested;

    public async Task<IReadOnlyList<WaitingTransfer>> ListAsync(CancellationToken token)
    {
        var mine = ledger.Load();
        var busy = transfers.Gate.CurrentCount == 0;
        var items = (await new SqliteTransferQueueStore(paths).LoadAsync(token)).Where(item => mine.Contains(item.Id)).ToList();
        // The list was read before the queue, and an item is queued before it is listed, so a listed item
        // the queue no longer has was finished and has left it.
        ledger.Forget(mine.Except(items.Where(item => Waiting.Contains(item.State)).Select(item => item.Id)));
        // While a copy, move or backup runs, its Running items are in progress, not interrupted.
        return [.. items.Where(item => Waiting.Contains(item.State) && !(busy && item.State == TransferState.Running))
            .OrderBy(item => item.Ordinal).Select(Describe)];
    }

    internal static WaitingTransfer Describe(TransferItem item) => new(item.Id, item.Request.Mode, Path.GetFileName(item.Request.SourceKey),
        Path.GetDirectoryName(item.Request.SourceKey) ?? item.Request.SourceKey, Path.GetDirectoryName(item.Request.DestinationKey) ?? item.Request.DestinationKey,
        item.State, item.DisplayDetail(), item.RecoveryPending);

    public void Pause()
    {
        lock (gate)
        {
            pauseRequested = true;
            current?.Pause();
        }
    }

    public Task<TransferActionResult> ActAsync(TransferAction action, IReadOnlyList<Guid> ids, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        // Before leaving the caller's thread, so a Pause pressed right after this is not lost.
        lock (gate) pauseRequested = false;
        // Off the window's thread: closing the database can wait for the disk.
        return Task.Run(() => ActCoreAsync(action, ids, progress, token), CancellationToken.None);
    }

    private async Task<TransferActionResult> ActCoreAsync(TransferAction action, IReadOnlyList<Guid> ids, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        var mine = ledger.Load();
        var chosen = ids.Where(mine.Contains).ToHashSet();
        if (chosen.Count == 0) return new(0, 0, 0, 0, 0, false);

        progress.Report(new FileTransferProgress(0, chosen.Count, null, Waiting: transfers.Gate.CurrentCount == 0));
        await transfers.Gate.WaitAsync(token);
        try
        {
            // Pause pressed while waiting for the queue: change nothing.
            lock (gate) if (pauseRequested) return new(0, 0, 0, chosen.Count, 0, true);
            var stored = (await new SqliteTransferQueueStore(paths).LoadAsync(token)).Where(item => chosen.Contains(item.Id)).ToList();
            int done = 0, skipped = 0, removed = 0, waiting = 0, problems = 0, untimed = 0;
            var paused = false;
            var finished = 0;
            // One queue per folder pair: the file scope is exactly the folders involved.
            foreach (var group in stored.GroupBy(item => (From: Path.GetDirectoryName(item.Request.SourceKey)!, To: Path.GetDirectoryName(item.Request.DestinationKey)!)))
            {
                if (token.IsCancellationRequested || paused) { waiting += group.Count(); continue; }
                LocalFileScope scope;
                try { scope = new LocalFileScope([group.Key.From, group.Key.To]); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    problems += group.Count();
                    continue;
                }
                using var open = new OpenTransferQueue(paths, scope);
                var queue = open.Queue;
                await queue.LoadAsync(token);
                var groupIds = group.Select(item => item.Id).ToHashSet();
                var run = new HashSet<Guid>();
                var cancel = new List<Guid>();
                var refused = new HashSet<Guid>();
                foreach (var item in queue.Items.Where(item => groupIds.Contains(item.Id)))
                {
                    try
                    {
                        switch (action)
                        {
                            case TransferAction.Remove when item.State is TransferState.Conflict or TransferState.Failed or TransferState.Paused or TransferState.Queued:
                            // Skip never runs the item: if the existing file vanished meanwhile, running it would copy after all.
                            case TransferAction.Skip when item.State == TransferState.Conflict:
                                cancel.Add(item.Id);
                                break;
                            case TransferAction.KeepBoth or TransferAction.Replace when item.State == TransferState.Conflict:
                                await queue.ResolveConflictAsync(item.Id, action switch
                                {
                                    TransferAction.KeepBoth => ConflictChoice.KeepBoth,
                                    _ => ConflictChoice.Replace,
                                }, token);
                                run.Add(item.Id);
                                break;
                            case TransferAction.Retry when item.State is TransferState.Failed or TransferState.NeedsAttention && !item.RecoveryPending:
                                await queue.RetryAsync(item.Id, token);
                                run.Add(item.Id);
                                break;
                            case TransferAction.Continue when item.State is TransferState.Paused or TransferState.Queued or TransferState.Running:
                                run.Add(item.Id);
                                break;
                        }
                    }
                    catch (InvalidOperationException) { refused.Add(item.Id); }
                }
                await queue.CancelItemsAsync(cancel, token);
                if (run.Count > 0)
                {
                    await queue.ResumeItemsAsync(run, token);
                    void OnChanged(TransferItem item)
                    {
                        if (!run.Contains(item.Id)) return;
                        if (item.State is not (TransferState.Queued or TransferState.Running or TransferState.Paused)) Interlocked.Increment(ref finished);
                        progress.Report(new FileTransferProgress(Volatile.Read(ref finished), chosen.Count,
                            item.State == TransferState.Running ? Path.GetFileName(item.Request.SourceKey) : null));
                    }
                    queue.ItemChanged += OnChanged;
                    var times = TransferTimes.Read(queue.Items.Where(item => run.Contains(item.Id)));
                    lock (gate)
                    {
                        current = queue;
                        if (pauseRequested) queue.Pause();
                    }
                    // Closing the app pauses at the next chunk boundary instead of cutting a file off.
                    using (token.Register(queue.Pause))
                    {
                        try { await queue.RunItemsAsync(run, CancellationToken.None); }
                        finally
                        {
                            queue.ItemChanged -= OnChanged;
                            lock (gate) current = null;
                        }
                    }
                    paused = queue.IsPaused;
                    untimed += TransferTimes.Apply(scope, queue.Items.Where(item => run.Contains(item.Id)), times);
                }
                foreach (var item in queue.Items.Where(item => groupIds.Contains(item.Id)))
                {
                    if (refused.Contains(item.Id)) { problems++; continue; }
                    switch (item.State)
                    {
                        case TransferState.Completed: done++; break;
                        case TransferState.Skipped: skipped++; break;
                        case TransferState.Cancelled when action == TransferAction.Skip: skipped++; break;
                        case TransferState.Cancelled: removed++; break;
                        case TransferState.Failed or TransferState.NeedsAttention when run.Contains(item.Id): problems++; break;
                        default: waiting++; break;
                    }
                }
            }
            return new(done, skipped, removed, waiting, problems, paused, untimed);
        }
        finally { transfers.Gate.Release(); }
    }
}
