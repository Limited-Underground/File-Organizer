using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;

namespace FileOrganizer.Desktop;

/// <summary>Where a running backup is. Before copying starts, FilesToCopy is 0 while files are compared.</summary>
internal sealed record BackupRunProgress(int FilesDone, int FilesToCopy, string? CurrentFile);

internal interface IBackupRunService
{
    Task<BackupRunSummary> RunAsync(BackupJob job, IProgress<BackupRunProgress> progress, CancellationToken token);
}

/// <summary>
/// Runs a job through the verified transfer queue on this profile, the same path the engine's own
/// tests use. Each run builds a queue whose file scope is exactly the job's folders.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class QueueBackupRunService(AppDataPaths paths, IVolumeSource? volumes = null, TransferLock? transfers = null) : IBackupRunService
{
    private readonly IVolumeSource drives = volumes ?? new WindowsVolumeSource();

    public async Task<BackupRunSummary> RunAsync(BackupJob job, IProgress<BackupRunProgress> progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(job);
        job.Validate();
        var started = DateTimeOffset.UtcNow;
        if (job.Drive is { } registered)
        {
            // The registered drive may have another letter today; find it by its volume serial number.
            var volume = drives.Current().FirstOrDefault(v => v.Serial.Equals(registered.Serial, StringComparison.OrdinalIgnoreCase));
            if (volume is null)
                return Unavailable(job, started,
                    $"The backup drive {Name(registered)} is not plugged in, or not unlocked yet. Plug it in, unlock it, then run again.");
            job = job.OnDrive(volume.Root);
        }
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(job.Destination));
        if (!Directory.Exists(destination))
            return Unavailable(job, started, $"Backup folder not found: {destination}. If it is on a USB drive, plug it in and unlock it, then run again.");

        // A missing source folder is left out of the scope; the runner then reports it by name.
        var roots = job.Sources.Select(source => Path.GetFullPath(source.Folder)).Where(Directory.Exists).Append(destination);
        LocalFileScope scope;
        try { scope = new LocalFileScope(roots); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Unavailable(job, started, "A folder in this job could not be used: it is missing, not allowed, or reached through a link.");
        }

        // Backups and copies from the Files page take turns on the profile's transfer queue.
        var gate = transfers?.Gate;
        if (gate is not null) await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = new TransferQueue(new SqliteTransferQueueStore(paths), new SqliteOperationJournal(paths), new LocalOperationFileSystem(scope));
            await queue.LoadAsync(token).ConfigureAwait(false);
            var tracker = new Tracker(queue.Items.Select(item => item.Id), progress);
            queue.ItemChanged += tracker.OnItemChanged;
            try
            {
                progress.Report(new BackupRunProgress(0, 0, null));
                return await new BackupRunner(queue).RunAsync(job, token: token).ConfigureAwait(false) with { Destination = job.Destination };
            }
            finally { queue.ItemChanged -= tracker.OnItemChanged; }
        }
        finally { gate?.Release(); }
    }

    private static string Name(BackupDrive drive) =>
        drive.Label.Length > 0 ? $"\"{drive.Label}\" ({drive.DisplaySerial})" : drive.DisplaySerial;

    private static BackupRunSummary Unavailable(BackupJob job, DateTimeOffset started, string problem) =>
        new(job.Name, started.ToLocalTime().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture),
            started, DateTimeOffset.UtcNow, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, [problem]);

    /// <summary>Counts only the items this run adds. Queue events arrive on worker threads.</summary>
    private sealed class Tracker(IEnumerable<Guid> existing, IProgress<BackupRunProgress> progress)
    {
        private readonly HashSet<Guid> earlier = [.. existing];
        private readonly HashSet<Guid> added = [];
        private readonly HashSet<Guid> finished = [];
        private readonly object gate = new();

        public void OnItemChanged(TransferItem item)
        {
            BackupRunProgress update;
            lock (gate)
            {
                if (earlier.Contains(item.Id)) return;
                added.Add(item.Id);
                if (item.State is TransferState.Completed or TransferState.Failed or TransferState.Cancelled
                    or TransferState.Skipped or TransferState.NeedsAttention or TransferState.Conflict)
                    finished.Add(item.Id);
                var current = item.State == TransferState.Running ? Path.GetFileName(item.Request.SourceKey) : null;
                update = new BackupRunProgress(finished.Count, added.Count, current);
            }
            progress.Report(update);
        }
    }
}
