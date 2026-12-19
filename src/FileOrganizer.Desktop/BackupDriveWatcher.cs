using FileOrganizer.Application;
using Microsoft.Extensions.Logging;

namespace FileOrganizer.Desktop;

/// <summary>
/// Starts a backup job when its registered drive is plugged in, while the app runs (window open or hidden). Every check
/// interval it lists the readable drives; a registered drive that was not readable at the previous
/// check (just plugged in, or just unlocked in Windows' own BitLocker window) queues its jobs. Drives
/// already readable when the app starts do not start a backup. Jobs run one at a time through the
/// same path as Run now; a queued job waits while another backup runs, and is dropped if its drive
/// is removed before it starts.
/// </summary>
internal sealed class BackupDriveWatcher(BackupsViewModel model, IVolumeSource volumes, TimeProvider? clock = null,
    TimeSpan? interval = null, ILogger? logger = null) : IAsyncDisposable
{
    private static readonly EventId CheckFailed = new(2002, "backup.drive.check_failed");
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly TimeSpan every = interval ?? TimeSpan.FromSeconds(5);
    private readonly CancellationTokenSource stop = new();
    private readonly List<string> waiting = [];
    private HashSet<string>? present;
    private Task loop = Task.CompletedTask;

    public void Start() => loop = LoopAsync();

    private async Task LoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try { await CheckAsync(stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // One failed check never ends watching; the log records only the event and exception type.
                logger?.LogError(CheckFailed, ex, "A backup drive check failed.");
            }
            try { await Task.Delay(every, time, stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Notices plugged-in drives and starts the next waiting job. Returns true when a backup ran.</summary>
    internal async Task<bool> CheckAsync(CancellationToken token)
    {
        if (!model.IsLoaded) await model.LoadAsync(token);
        if (!model.IsLoaded) return false;
        var mounted = volumes.Current();
        var now = new HashSet<string>(mounted.Select(volume => volume.Serial), StringComparer.OrdinalIgnoreCase);
        if (present is not null)
        {
            foreach (var job in model.Jobs)
                if (job.Drive is { } drive && now.Contains(drive.Serial) && !present.Contains(drive.Serial) &&
                    !waiting.Contains(job.Name, StringComparer.OrdinalIgnoreCase))
                    waiting.Add(job.Name);
        }
        present = now;
        // Forget jobs whose drive went away again, or that were deleted or unregistered meanwhile.
        waiting.RemoveAll(name => Find(name) is not { Drive: { } drive } || !now.Contains(drive.Serial));
        if (waiting.Count == 0 || model.IsRunning) return false;
        var next = Find(waiting[0])!;
        waiting.RemoveAt(0);
        var label = next.Drive!.Label.Length > 0 ? $"\"{next.Drive.Label}\"" : next.Drive.DisplaySerial;
        return await model.RunAutomaticAsync(next,
            $"Backup drive {label} plugged in: backing up {next.Name}. You can keep using the app; Stop ends the backup safely.");
    }

    private BackupJob? Find(string name) => model.Jobs.FirstOrDefault(job => job.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await loop; }
        catch (OperationCanceledException) { }
        stop.Dispose();
    }
}
