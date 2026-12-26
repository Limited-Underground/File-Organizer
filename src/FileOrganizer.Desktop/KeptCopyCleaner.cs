using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;

namespace FileOrganizer.Desktop;

/// <summary>What a clean-up did. <see cref="Problems"/> says, in plain words, why copies were left where they are.</summary>
internal sealed record KeptCopyCleanResult(int Recycled, long Bytes, IReadOnlyList<string> Problems, bool Stopped = false);

internal interface IKeptCopyCleaner
{
    Task<KeptCopyCleanResult> CleanAsync(IReadOnlyList<KeptCopy> copies, IProgress<FileTransferProgress> progress, CancellationToken token);
}

/// <summary>
/// Moves chosen kept copies to the Windows Recycle Bin, never deleting one permanently (D-341). It takes
/// turns with backups and transfers, and leaves a copy that an unfinished transfer may still need.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class KeptCopyCleaner(ITransferQueueStore transfers, TransferLock turns, Func<IRecycleBin>? openBin = null,
    string retentionFolderName = LocalFileScope.DefaultRetentionFolder) : IKeptCopyCleaner
{
    public async Task<KeptCopyCleanResult> CleanAsync(IReadOnlyList<KeptCopy> copies, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(copies);
        progress.Report(new FileTransferProgress(0, copies.Count, null, Waiting: turns.Gate.CurrentCount == 0));
        await turns.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var needed = new HashSet<Guid>();
            foreach (var item in await transfers.LoadAsync(token).ConfigureAwait(false))
            {
                if (item.State is TransferState.Completed or TransferState.Skipped or TransferState.Cancelled && !item.RecoveryPending) continue;
                needed.Add(item.Id);
                if (item.OperationId is { } operation) needed.Add(operation);
                // A retried Replace can keep the old file under a new id, recorded only in its plan.
                if (item.Plan?.Replacement is { } replacement) needed.Add(replacement.SlotId);
            }
            return await RunStaAsync(() => Clean(copies, needed, progress, token)).ConfigureAwait(false);
        }
        finally { turns.Gate.Release(); }
    }

    private KeptCopyCleanResult Clean(IReadOnlyList<KeptCopy> copies, HashSet<Guid> needed, IProgress<FileTransferProgress> progress, CancellationToken token)
    {
        var bin = openBin?.Invoke() ?? new RecycleBin();
        var left = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void Leave(string reason) => left[reason] = left.GetValueOrDefault(reason) + 1;
        int recycled = 0, done = 0;
        long bytes = 0;
        foreach (var copy in copies)
        {
            if (token.IsCancellationRequested) break;
            progress.Report(new FileTransferProgress(done++, copies.Count, copy.Name));
            try
            {
                if (Id(copy) is not { } id) { Leave("not in a kept-copies folder"); continue; }
                if (needed.Contains(id)) { Leave("still needed by a transfer that is not finished; finish it on the Transfers page or run the backup again"); continue; }
                var file = new FileInfo(copy.Path);
                if (!file.Exists) { Leave("no longer there"); continue; }
                if (file.Length != copy.Bytes) { Leave("changed since the list was made; press Refresh"); continue; }
                switch (bin.Recycle(copy.Path).Outcome)
                {
                    case RecycleOutcome.Recycled:
                        recycled++;
                        bytes += copy.Bytes;
                        RemoveEmptyFolders(copy);
                        break;
                    case RecycleOutcome.NoRecycleBin: Leave("on a drive without a Recycle Bin, so removing it would be permanent"); break;
                    case RecycleOutcome.NotEnoughRoom: Leave("too big for the space left in the Recycle Bin; empty the bin first"); break;
                    case RecycleOutcome.Unconfirmed: 
                        // Never risk the rest: something about this drive's bin is not as expected.
                        Leave($"{copy.Name} was removed by Windows, but not confirmed to be in the Recycle Bin; please check the bin. The clean-up stopped there and left the rest alone");
                        return Result(stopped: true);
                    default: Leave("in use or not allowed to be moved"); break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                Leave("in use, not allowed to be moved, or reached through a link");
            }
        }
        return Result(token.IsCancellationRequested);

        KeptCopyCleanResult Result(bool stopped) => new(recycled, bytes, [.. left.Select(pair => $"{pair.Value} {(pair.Value == 1 ? "file" : "files")}: {pair.Key}.")], stopped);
    }

    /// <summary>The id in retention\id\file or retention\id\replaced\file; null for any other place.</summary>
    private Guid? Id(KeptCopy copy)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(copy.Path));
        if (Path.GetFileName(folder) == "replaced") folder = Path.GetDirectoryName(folder);
        var retention = Path.GetDirectoryName(folder);
        return string.Equals(Path.GetFileName(retention), retentionFolderName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(retention, copy.RetentionFolder, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(Path.GetFileName(folder), "N", out var id) ? id : null;
    }

    // Only folders with nothing in them go; Windows makes them again if the file is restored from the bin.
    private static void RemoveEmptyFolders(KeptCopy copy)
    {
        for (var folder = Path.GetDirectoryName(copy.Path)!; !folder.Equals(copy.RetentionFolder, StringComparison.OrdinalIgnoreCase); folder = Path.GetDirectoryName(folder)!)
        {
            try { Directory.Delete(folder, recursive: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        }
    }

    /// <summary>The Windows shell needs a single-threaded apartment, which pool threads are not.</summary>
    private static Task<KeptCopyCleanResult> RunStaAsync(Func<KeptCopyCleanResult> work)
    {
        var completion = new TaskCompletionSource<KeptCopyCleanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(work()); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "Kept copies clean-up" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}
