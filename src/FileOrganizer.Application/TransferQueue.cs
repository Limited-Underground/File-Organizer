namespace FileOrganizer.Application;

public enum TransferState { Queued, Running, Paused, Conflict, Cancelled, Failed, NeedsAttention, Skipped, Completed }

/// <summary>What to do when the destination name is already taken. There is no silent overwrite.</summary>
public enum ConflictChoice { Ask, Skip, KeepBoth, Replace }

public sealed record TransferRequest(string SourceKey, string DestinationKey, OperationMode Mode,
    ConflictChoice OnConflict = ConflictChoice.Ask);

/// <summary>
/// One queued copy or move. <see cref="OperationId"/> names the journal attempt; a retry after
/// NeedsAttention starts a new attempt and leaves the old evidence in place.
/// </summary>
public sealed record TransferItem(Guid Id, int Ordinal, TransferRequest Request, TransferState State,
    Guid? OperationId = null, OperationPlan? Plan = null, string? FinalDestinationKey = null,
    string? Detail = null, int Attempts = 0, long TransferredBytes = 0, long VerifiedBytes = 0,
    bool RecoveryPending = false)
{
    public const string SourceChangedKey = "transfer.source_changed_during_move";

    /// <summary>English fallback for reports. Recovery can append a location to another detail.</summary>
    public string? DisplayDetail()
    {
        if (Detail is null) return null;
        var location = Detail.IndexOf(" transfer.original_at:", StringComparison.Ordinal);
        if (location < 0) location = Detail.IndexOf(" transfer.original_retained:", StringComparison.Ordinal);
        return location < 0 ? DisplayPart(Detail)
            : DisplayPart(Detail[..location]) + ". " + DisplayPart(Detail[(location + 1)..]);
    }

    private static string DisplayPart(string detail)
    {
        // Split only the key. A path can contain spaces and a drive letter.
        var separator = detail.IndexOf(':');
        var key = separator < 0 ? detail : detail[..separator];
        var message = key switch
        {
            SourceChangedKey => "source changed during the move",
            "transfer.original_missing" => "Original file missing",
            "transfer.original_at" => "Original file is at",
            "transfer.original_retained" => "Original file retained at",
            "transfer.recovery_required" => "Recovery required",
            "transfer.cancelled_partial_kept" => "Cancelled, partial file kept at",
            "transfer.cancelled" => "Cancelled",
            "transfer.paused" => "Paused",
            "transfer.destination_exists" => "Destination already exists",
            "transfer.needs_attention" => "Needs attention",
            "transfer.no_space" => "Not enough free space",
            "transfer.access_denied" => "Access denied",
            "transfer.source_missing" => "Source missing",
            "transfer.locked" => "File is locked",
            "transfer.locked_retrying" => "File is locked, retrying",
            "transfer.io_error" => "File I/O error",
            "transfer.invalid" => "Invalid transfer",
            _ => null
        };
        if (message is null) return detail;
        return separator < 0 ? message : message + " " + detail[(separator + 1)..];
    }
}

public sealed record TransferProgress(Guid ItemId, long TotalBytes, long TransferredBytes, long VerifiedBytes,
    double? BytesPerSecond, TimeSpan? Remaining);

/// <summary>Durable queue state. Save returns only after the item is durable.</summary>
public interface ITransferQueueStore
{
    Task<IReadOnlyList<TransferItem>> LoadAsync(CancellationToken token);
    Task SaveAsync(TransferItem item, CancellationToken token);
    /// <summary>Saves all of the items in one commit, or none of them.</summary>
    Task SaveManyAsync(IReadOnlyList<TransferItem> items, CancellationToken token);
    /// <summary>Takes finished records out in one commit. No file is touched.</summary>
    Task RemoveAsync(IReadOnlyList<Guid> itemIds, CancellationToken token);
}

/// <summary>Bytes written to, and verified in, one operation's partial or destination.</summary>
public sealed record TransferBytes(Guid OperationId, long Written, long Verified);

public enum ReplacementState { OriginalInPlace, Promoted, Retained, OriginalMissing }

/// <summary>The file adapter plus the planning calls the queue needs before an operation starts.</summary>
public interface ITransferFileSystem : IOperationFileSystem
{
    event Action<TransferBytes>? BytesChanged;

    /// <summary>Reads the source fully: identity, length and SHA-256 for the operation plan.</summary>
    Task<OperationFile> DescribeSourceAsync(string sourceKey, CancellationToken token);

    /// <summary>Validate a destination against the same roots and folder rules as a transfer.</summary>
    string ResolveDestination(string destinationKey);

    /// <summary>True when the path lies under one of this file system's roots (retention folders included).</summary>
    bool Covers(string key);

    /// <summary>True when any file, folder or link already uses the destination name.</summary>
    Task<bool> DestinationTakenAsync(string destinationKey, CancellationToken token);

    /// <summary>A free sibling name such as "report (2).txt".</summary>
    Task<string> KeepBothNameAsync(string destinationKey, CancellationToken token);

    /// <summary>Describes the old file and a free retention slot without moving anything.</summary>
    Task<ReplacementPlan> PlanReplacementAsync(Guid slotId, string destinationKey, CancellationToken token);

    /// <summary>Restores only the recorded original, and only into a vacant destination.</summary>
    Task<ReplacementState> ReconcileReplacementAsync(OperationPlan plan, OperationFile verifiedPartial, CancellationToken token);

    /// <summary>Where an operation's unfinished partial lives, for reporting what a cancel left behind.</summary>
    string PartialKey(Guid operationId, string destinationKey);
}

/// <summary>Space on the destination is too low to finish; the source is untouched.</summary>
public sealed class TransferSpaceException() : IOException("Not enough free space at the destination.");

/// <summary>
/// Runs queued items one at a time through <see cref="OperationRunner"/>. Pause and cancel are
/// cooperative: they take effect at the adapter's next chunk boundary. Cancel keeps the source and
/// any partial output. A process stop leaves the current item Running; the next run resumes it
/// from its journal.
/// </summary>
public sealed class TransferQueue
{
    /// <summary>How many of the newest finished records that nothing needs any more stay in the queue.</summary>
    public const int FinishedKept = 1_000;
    /// <summary>The most items saved in one commit, so a large batch never holds up other work for long.</summary>
    public const int BatchSize = 500;
    private static readonly TimeSpan ThroughputWindow = TimeSpan.FromSeconds(5);
    private readonly ITransferQueueStore store;
    private readonly ITransferFileSystem files;
    private readonly OperationRunner runner;
    private readonly IOperationJournal journal;
    private readonly TimeProvider clock;
    private readonly IReadOnlyList<TimeSpan> retryDelays;
    private readonly object gate = new();
    private readonly SemaphoreSlim running = new(1, 1);
    // Serialize claiming the next item with cancelling an idle item. Never held during file I/O.
    private readonly SemaphoreSlim dispatch = new(1, 1);
    private readonly Queue<(long Ticks, long Written)> samples = new();
    private List<TransferItem> items = [];
    private Dictionary<Guid, int> positions = [];
    private int nextOrdinal;
    // What the active run can still start. Kept up to date by every change, so nothing is searched per file.
    private ReadyItems? ready;
    private bool loaded;
    private Guid? currentItem;
    private Guid? currentOperation;
    private CancellationTokenSource? currentStop;
    private StopReason currentReason;

    private enum StopReason { None, Pause, Cancel }

    public TransferQueue(ITransferQueueStore store, IOperationJournal journal, ITransferFileSystem files,
        TimeProvider? clock = null, IReadOnlyList<TimeSpan>? retryDelays = null)
    {
        this.store = store;
        this.files = files;
        this.journal = journal;
        runner = new OperationRunner(journal, files);
        this.clock = clock ?? TimeProvider.System;
        this.retryDelays = retryDelays ?? [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10)];
        files.BytesChanged += OnBytes;
    }

    public event Action<TransferItem>? ItemChanged;
    public event Action<TransferProgress>? ProgressChanged;

    public bool IsPaused { get; private set; }

    public string ResolveDestination(string destinationKey) => files.ResolveDestination(destinationKey);

    public IReadOnlyList<TransferItem> Items
    {
        get { lock (gate) return items.ToArray(); }
    }

    public async Task LoadAsync(CancellationToken token = default)
    {
        // Loading can restore a displaced file. It must not overlap the runner's promotion.
        await running.WaitAsync(token).ConfigureAwait(false);
        try { await LoadExclusiveAsync(token).ConfigureAwait(false); }
        finally { running.Release(); }
    }

    private async Task LoadExclusiveAsync(CancellationToken token)
    {
        var stored = (await store.LoadAsync(token).ConfigureAwait(false)).OrderBy(item => item.Ordinal).ToList();
        for (var i = 0; i < stored.Count; i++)
        {
            var item = stored[i];
            if (item.Plan?.Replacement is not { } replacement || (item.State != TransferState.Running && !item.RecoveryPending)) continue;
            // The queue is shared (backups, other folder pairs). Recover only what this queue's roots cover;
            // anything else is left untouched for a queue opened on its own folders (I-424).
            if (!files.Covers(item.Plan.DestinationKey) || !files.Covers(replacement.RetentionKey)) continue;
            var recovered = await ReconcileAsync(item, token).ConfigureAwait(false);
            if (recovered == item) continue;
            await store.SaveAsync(recovered, token).ConfigureAwait(false);
            stored[i] = recovered;
        }
        // Trim only when well over the limit, so that not every load writes. The newest records stay,
        // which also keeps the ordinals rising.
        var finished = stored.Where(NothingNeeds).ToList();
        if (finished.Count > 2 * FinishedKept)
        {
            var leaving = finished.SkipLast(FinishedKept).Select(item => item.Id).ToHashSet();
            await store.RemoveAsync([.. leaving], token).ConfigureAwait(false);
            stored.RemoveAll(item => leaving.Contains(item.Id));
        }
        lock (gate)
        {
            items = stored;
            positions = new Dictionary<Guid, int>(stored.Count);
            for (var i = 0; i < stored.Count; i++) positions.Add(stored[i].Id, i);
            nextOrdinal = stored.Count == 0 ? 0 : stored[^1].Ordinal + 1;
            loaded = true;
        }
    }

    /// <summary>
    /// True for a finished item whose record has no further use. A record stays when it may be the only
    /// thing that says where a kept original came from (moves, replacements, and anything attempted more
    /// than once) or where a partial file was left.
    /// </summary>
    private static bool NothingNeeds(TransferItem item) => !item.RecoveryPending && item.Plan?.Replacement is null && item.State switch
    {
        TransferState.Completed => item.Request.Mode == OperationMode.Copy && item.Attempts <= 1,
        TransferState.Skipped or TransferState.Cancelled => item.Attempts == 0 && item.OperationId is null,
        _ => false,
    };

    public async Task<TransferItem> AddAsync(TransferRequest request, CancellationToken token = default)
    {
        Check(request);
        EnsureLoaded();
        var item = Create(request);
        await SaveAsync(item, token).ConfigureAwait(false);
        return item;
    }

    /// <summary>Queues the requests in order, saving up to <see cref="BatchSize"/> of them per commit.</summary>
    public async Task<IReadOnlyList<TransferItem>> AddManyAsync(IReadOnlyList<TransferRequest> requests, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        foreach (var request in requests) Check(request);
        EnsureLoaded();
        var added = requests.Select(Create).ToArray();
        await SaveManyAsync(added, token).ConfigureAwait(false);
        return added;
    }

    private TransferItem Create(TransferRequest request)
    {
        lock (gate) return new(Guid.NewGuid(), nextOrdinal++, request, TransferState.Queued);
    }

    private static void Check(TransferRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Mode) || !Enum.IsDefined(request.OnConflict) ||
            string.IsNullOrWhiteSpace(request.SourceKey) || string.IsNullOrWhiteSpace(request.DestinationKey))
            throw new ArgumentException("Invalid transfer request.", nameof(request));
    }

    /// <summary>Answers a Conflict (or changes the choice of a queued item).</summary>
    public Task ResolveConflictAsync(Guid itemId, ConflictChoice choice, CancellationToken token = default)
    {
        if (choice == ConflictChoice.Ask || !Enum.IsDefined(choice))
            throw new ArgumentException("Choose skip, keep both or replace.", nameof(choice));
        var item = Find(itemId);
        if (item.State is not (TransferState.Conflict or TransferState.Queued))
            throw new InvalidOperationException("Only a conflict or a queued item can take a conflict choice.");
        return SaveAsync(item with { State = TransferState.Queued, Request = item.Request with { OnConflict = choice }, Detail = null }, token);
    }

    /// <summary>Stops at the next chunk boundary. The current item becomes Paused; nothing else starts.</summary>
    public void Pause()
    {
        lock (gate)
        {
            IsPaused = true;
            if (currentStop is not null && currentReason == StopReason.None)
            {
                currentReason = StopReason.Pause;
                currentStop.Cancel();
            }
        }
    }

    /// <summary>Paused items go back in line. Call <see cref="RunAsync"/> to continue.</summary>
    public Task ResumeAsync(CancellationToken token = default) => ResumeCoreAsync(null, token);

    /// <summary>
    /// Like <see cref="ResumeAsync"/>, but only these paused items go back in line; other paused items
    /// (for example a stopped backup's) stay paused. Call <see cref="RunItemsAsync"/> to continue.
    /// </summary>
    public Task ResumeItemsAsync(IEnumerable<Guid> itemIds, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        return ResumeCoreAsync(itemIds.ToHashSet(), token);
    }

    private Task ResumeCoreAsync(HashSet<Guid>? ids, CancellationToken token)
    {
        lock (gate) IsPaused = false;
        return SaveManyAsync([.. Items.Where(i => i.State == TransferState.Paused && (ids is null || ids.Contains(i.Id)))
            .Select(i => i with { State = TransferState.Queued, Detail = null })], token);
    }

    /// <summary>Cancels one item. Source and any partial output stay; the item records where the partial is.</summary>
    public Task CancelAsync(Guid itemId, CancellationToken token = default) => CancelItemsAsync([itemId], token);

    /// <summary>Cancels these items as <see cref="CancelAsync"/> does, saving up to <see cref="BatchSize"/> per commit.</summary>
    public async Task CancelItemsAsync(IEnumerable<Guid> itemIds, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        foreach (var batch in itemIds.Distinct().Chunk(BatchSize))
        {
            var cancelled = new List<TransferItem>(batch.Length);
            await dispatch.WaitAsync(token).ConfigureAwait(false);
            try
            {
                foreach (var itemId in batch)
                {
                    lock (gate)
                    {
                        if (currentItem == itemId && currentStop is not null)
                        {
                            // The runner owns the two renames and any recovery after ApplyAsync exits.
                            currentReason = StopReason.Cancel;
                            currentStop.Cancel();
                            continue;
                        }
                    }
                    var item = Find(itemId);
                    if (item.State is TransferState.Queued or TransferState.Paused or TransferState.Conflict or TransferState.Failed)
                        cancelled.Add(item with { State = TransferState.Cancelled, Detail = CancelDetail(item) });
                }
                await PersistManyAsync(cancelled, token).ConfigureAwait(false);
            }
            finally { dispatch.Release(); }
            foreach (var item in cancelled) ItemChanged?.Invoke(item);
        }
    }

    /// <summary>Puts a Failed or NeedsAttention item back in line. NeedsAttention starts a new attempt.</summary>
    public Task RetryAsync(Guid itemId, CancellationToken token = default)
    {
        var item = Find(itemId);
        if (item.RecoveryPending)
            throw new InvalidOperationException("Resolve the pending replacement before retrying.");
        return item.State switch
        {
            TransferState.Failed => SaveAsync(item with { State = TransferState.Queued, Detail = null }, token),
            TransferState.NeedsAttention => SaveAsync(item with
            {
                State = TransferState.Queued, OperationId = null, Plan = null, FinalDestinationKey = null, Detail = null,
                TransferredBytes = 0, VerifiedBytes = 0
            }, token),
            _ => throw new InvalidOperationException("Only failed items or items that need attention can be retried."),
        };
    }

    /// <summary>
    /// Processes items in order until none can run or the queue is paused. Items left Running by a
    /// stopped process are resumed first. The token is for shutdown: the current item stays Running.
    /// </summary>
    public Task RunAsync(CancellationToken token = default) => RunCoreAsync(null, token);

    /// <summary>
    /// Processes only these item IDs, including when resuming interrupted work. Capture the
    /// selection before waiting for the runner so other queue additions cannot expand it.
    /// </summary>
    public Task RunItemsAsync(IEnumerable<Guid> itemIds, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        return RunCoreAsync(itemIds.ToHashSet(), token);
    }

    private async Task RunCoreAsync(HashSet<Guid>? itemIds, CancellationToken token)
    {
        EnsureLoaded();
        await running.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (gate) ready = new ReadyItems(itemIds, items);
            while (!token.IsCancellationRequested)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                TransferItem next;
                await dispatch.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    lock (gate)
                    {
                        if (IsPaused) return;
                        if (ready.Next() is not { } nextId) return;
                        next = items[positions[nextId]];
                        currentItem = next.Id;
                        currentStop = stop;
                        currentReason = StopReason.None;
                        samples.Clear();
                    }
                }
                finally { dispatch.Release(); }
                await RunItemAsync(next, stop).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (gate) ready = null;
            running.Release();
        }
    }

    private async Task RunItemAsync(TransferItem item, CancellationTokenSource stop)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    item = await StepAsync(item, stop.Token).ConfigureAwait(false);
                    return;
                }
                catch (IOException ex) when (IsLocked(ex) && attempt < retryDelays.Count && !stop.IsCancellationRequested)
                {
                    item = Find(item.Id);
                    await SaveAsync(item with { Detail = "transfer.locked_retrying" }, CancellationToken.None).ConfigureAwait(false);
                    await Task.Delay(retryDelays[attempt], clock, stop.Token).ConfigureAwait(false);
                    item = Find(item.Id);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            StopReason reason;
            lock (gate) reason = currentReason;
            item = Find(item.Id);
            if (reason == StopReason.Pause)
                await SaveStoppedAsync(item with { State = TransferState.Paused, Detail = "transfer.paused" }, CancellationToken.None).ConfigureAwait(false);
            else if (reason == StopReason.Cancel)
                await SaveStoppedAsync(item with { State = TransferState.Cancelled, Detail = CancelDetail(item) }, CancellationToken.None).ConfigureAwait(false);
            else
            {
                // A shutdown may have interrupted the two renames. Recover before propagating it.
                if (item.Plan?.Replacement is not null)
                    await SaveStoppedAsync(item, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            item = Find(item.Id);
            await SaveStoppedAsync(item with { State = TransferState.Failed, Detail = FailureCode(ex) }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                currentItem = null;
                currentOperation = null;
                currentStop = null;
                currentReason = StopReason.None;
            }
        }
    }

    private async Task<TransferItem> StepAsync(TransferItem item, CancellationToken token)
    {
        if (item.OperationId is null || item.Plan is null)
        {
            var destination = item.Request.DestinationKey;
            var replace = false;
            if (await files.DestinationTakenAsync(destination, token).ConfigureAwait(false))
            {
                switch (item.Request.OnConflict)
                {
                    case ConflictChoice.Ask:
                        return await SaveAsync(item with { State = TransferState.Conflict, Detail = "transfer.destination_exists" }, token).ConfigureAwait(false);
                    case ConflictChoice.Skip:
                        return await SaveAsync(item with { State = TransferState.Skipped, Detail = "transfer.destination_exists" }, token).ConfigureAwait(false);
                    case ConflictChoice.KeepBoth:
                        destination = await files.KeepBothNameAsync(destination, token).ConfigureAwait(false);
                        break;
                    case ConflictChoice.Replace:
                        replace = true;
                        break;
                }
            }
            var source = await files.DescribeSourceAsync(item.Request.SourceKey, token).ConfigureAwait(false);
            var replacement = replace
                ? await files.PlanReplacementAsync(item.Id, destination, token).ConfigureAwait(false)
                : null;
            var plan = new OperationPlan(item.Request.SourceKey, destination, item.Request.Mode,
                source.ForMode(item.Request.Mode), replacement);
            item = await SaveAsync(item with
            {
                State = TransferState.Running, OperationId = Guid.NewGuid(), Plan = plan, FinalDestinationKey = destination,
                Attempts = item.Attempts + 1, Detail = null, TransferredBytes = 0, VerifiedBytes = 0
            }, token).ConfigureAwait(false);
        }
        else if (item.State != TransferState.Running)
        {
            item = await SaveAsync(item with { State = TransferState.Running, Detail = null }, token).ConfigureAwait(false);
        }

        lock (gate) currentOperation = item.OperationId;
        var outcome = await runner.RunAsync(item.OperationId!.Value, item.Plan!, token).ConfigureAwait(false);
        item = Find(item.Id);
        return outcome == OperationOutcome.Completed
            ? await SaveAsync(item with
            {
                State = TransferState.Completed,
                Detail = item.Plan!.Replacement is { } replaced ? "transfer.original_retained:" + replaced.RetentionKey : null,
                TransferredBytes = item.Plan!.ExpectedSource.Length, VerifiedBytes = item.Plan.ExpectedSource.Length
            }, token).ConfigureAwait(false)
            : await SaveStoppedAsync(item with
            {
                State = TransferState.NeedsAttention,
                Detail = await runner.AttentionDetailAsync(item.OperationId!.Value, item.Plan!, token).ConfigureAwait(false)
            }, token).ConfigureAwait(false);
    }

    private void OnBytes(TransferBytes bytes)
    {
        TransferItem? item;
        TransferProgress progress;
        lock (gate)
        {
            if (currentOperation != bytes.OperationId || currentItem is not { } id) return;
            if (!positions.TryGetValue(id, out var index) || items[index].Plan is not { } plan) return;
            item = items[index] = items[index] with
            {
                TransferredBytes = Math.Max(items[index].TransferredBytes, bytes.Written),
                VerifiedBytes = Math.Max(items[index].VerifiedBytes, bytes.Verified)
            };
            var now = clock.GetTimestamp();
            samples.Enqueue((now, item.TransferredBytes));
            while (samples.Count > 1 && clock.GetElapsedTime(samples.Peek().Ticks, now) > ThroughputWindow)
                samples.Dequeue();
            var (firstTicks, firstWritten) = samples.Peek();
            var span = clock.GetElapsedTime(firstTicks, now);
            double? rate = span >= TimeSpan.FromSeconds(1) ? (item.TransferredBytes - firstWritten) / span.TotalSeconds : null;
            TimeSpan? remaining = rate is > 0
                ? TimeSpan.FromSeconds((plan.ExpectedSource.Length - item.TransferredBytes) / rate.Value) : null;
            progress = new(id, plan.ExpectedSource.Length, item.TransferredBytes, item.VerifiedBytes, rate, remaining);
        }
        ProgressChanged?.Invoke(progress);
    }

    private string? CancelDetail(TransferItem item)
    {
        if (item.OperationId is not { } operation || item.FinalDestinationKey is not { } destination) return "transfer.cancelled";
        try { return "transfer.cancelled_partial_kept:" + files.PartialKey(operation, destination); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The folder is gone or now a link. Name the folder instead; one bad path must not stop a batch.
            return "transfer.cancelled_partial_kept:" + (Path.GetDirectoryName(destination) ?? destination);
        }
    }

    private static bool IsLocked(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33; // sharing or lock violation

    private static string FailureCode(Exception ex) => ex switch
    {
        TransferSpaceException => "transfer.no_space",
        UnauthorizedAccessException => "transfer.access_denied",
        FileNotFoundException or DirectoryNotFoundException => "transfer.source_missing",
        IOException io when IsLocked(io) => "transfer.locked",
        IOException => "transfer.io_error",
        _ => "transfer.invalid",
    };

    private TransferItem Find(Guid id)
    {
        lock (gate)
            return positions.TryGetValue(id, out var index) ? items[index] : throw new InvalidOperationException("Unknown transfer item.");
    }

    private async Task<TransferItem> ReconcileAsync(TransferItem item, CancellationToken token)
    {
        var plan = item.Plan!;
        var replacement = plan.Replacement!;
        try
        {
            var history = await journal.ReadAsync(item.OperationId!.Value, token).ConfigureAwait(false);
            var intent = history.FirstOrDefault(r => r is { Kind: OperationRecordKind.Intent, Boundary: OperationBoundary.Promote });
            if (intent is null) return item; // No displacement was authorized.
            if (history[0].Plan != plan || intent.Observation?.Destination != replacement.Original ||
                intent.Observation.Partial is not { } partial ||
                intent.Observation.Source?.ForMode(plan.Mode) != plan.ExpectedSource.ForMode(plan.Mode))
                throw new InvalidOperationException("Replacement evidence does not match the queue.");

            // A committed promotion is final. Never undo it because of a later source retirement issue.
            var state = history.Any(r => r is { Kind: OperationRecordKind.Result, Boundary: OperationBoundary.Promote })
                ? ReplacementState.Promoted
                : await files.ReconcileReplacementAsync(plan, partial, token).ConfigureAwait(false);
            if (state == ReplacementState.OriginalMissing)
                return item with
                {
                    State = TransferState.NeedsAttention, RecoveryPending = false,
                    Detail = $"transfer.original_missing:{replacement.RetentionKey} -> {plan.DestinationKey}"
                };
            if (item.State == TransferState.Running && state == ReplacementState.Promoted) return item;

            var location = state == ReplacementState.OriginalInPlace
                ? "transfer.original_at:" + plan.DestinationKey
                : "transfer.original_retained:" + replacement.RetentionKey;
            var detail = item.State == TransferState.Cancelled && state == ReplacementState.Promoted
                ? "transfer.cancelled" : item.Detail;
            return item with
            {
                State = item.State == TransferState.Running ? TransferState.NeedsAttention : item.State,
                Detail = (detail is null || item.RecoveryPending ? "" : detail + " ") + location,
                RecoveryPending = false
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            // Preserve both names for review and retry recovery at the next load, even if the
            // original transfer was cancelled. Never start a new attempt over unresolved evidence.
            return item with
            {
                State = TransferState.NeedsAttention, RecoveryPending = true,
                Detail = $"transfer.recovery_required:{replacement.RetentionKey} -> {plan.DestinationKey}"
            };
        }
    }

    // Only the runner calls this, after the awaited file operation has returned or thrown.
    private async Task<TransferItem> SaveStoppedAsync(TransferItem item, CancellationToken token)
    {
        if (item.Plan?.Replacement is not null)
            item = await ReconcileAsync(item, CancellationToken.None).ConfigureAwait(false);
        return await SaveAsync(item, token).ConfigureAwait(false);
    }

    private async Task<TransferItem> SaveAsync(TransferItem item, CancellationToken token)
    {
        await PersistAsync(item, token).ConfigureAwait(false);
        ItemChanged?.Invoke(item);
        return item;
    }

    private async Task PersistAsync(TransferItem item, CancellationToken token)
    {
        await store.SaveAsync(item, token).ConfigureAwait(false);
        lock (gate) Put(item);
    }

    private async Task SaveManyAsync(IReadOnlyList<TransferItem> changed, CancellationToken token)
    {
        foreach (var batch in changed.Chunk(BatchSize))
        {
            await PersistManyAsync(batch, token).ConfigureAwait(false);
            foreach (var item in batch) ItemChanged?.Invoke(item);
        }
    }

    private async Task PersistManyAsync(IReadOnlyList<TransferItem> batch, CancellationToken token)
    {
        if (batch.Count == 0) return;
        await store.SaveManyAsync(batch, token).ConfigureAwait(false);
        lock (gate)
            foreach (var item in batch) Put(item);
    }

    // Every change of state in memory goes through here. The caller holds the gate.
    private void Put(TransferItem item)
    {
        if (positions.TryGetValue(item.Id, out var index)) items[index] = item;
        else
        {
            positions.Add(item.Id, items.Count);
            items.Add(item);
        }
        ready?.Update(item);
    }

    /// <summary>The items one run may start, in order: interrupted ones first, then the ones in line.</summary>
    private sealed class ReadyItems
    {
        private readonly HashSet<Guid>? selection;
        private readonly SortedSet<(int Ordinal, Guid Id)> interrupted = [];
        private readonly SortedSet<(int Ordinal, Guid Id)> queued = [];

        public ReadyItems(HashSet<Guid>? selection, IEnumerable<TransferItem> items)
        {
            this.selection = selection;
            foreach (var item in items) Update(item);
        }

        public void Update(TransferItem item)
        {
            if (selection is not null && !selection.Contains(item.Id)) return;
            var key = (item.Ordinal, item.Id);
            if (item.State == TransferState.Running) interrupted.Add(key); else interrupted.Remove(key);
            if (item.State == TransferState.Queued) queued.Add(key); else queued.Remove(key);
        }

        public Guid? Next() => interrupted.Count > 0 ? interrupted.Min.Id : queued.Count > 0 ? queued.Min.Id : null;
    }

    private void EnsureLoaded()
    {
        lock (gate)
            if (!loaded) throw new InvalidOperationException("Load the queue first.");
    }
}
