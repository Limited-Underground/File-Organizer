using System.ComponentModel;
using System.Globalization;
using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>
/// The Backups page: saved jobs, editing them, and running one job at a time. Closing the window
/// stops a running backup and waits for it before the profile is released.
/// </summary>
internal sealed class BackupsViewModel(IBackupJobStore store, IBackupRunService runner, IVolumeSource? volumes = null)
    : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly Dictionary<string, BackupReport> reports = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<BackupJob> jobs = [];
    private BackupJob? selected;
    private CancellationTokenSource? stop;
    private Task running = Task.CompletedTask;
    private bool isRunning;
    private bool isLoaded;
    private bool disposed;
    private string message = string.Empty;
    private bool messageIsProblem;
    private string progressText = string.Empty;
    private double? progressFraction;
    private BackupReport? report;
    private IReadOnlyDictionary<string, BackupScheduleMark> scheduleMarks = new Dictionary<string, BackupScheduleMark>();

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<BackupJob> Jobs => jobs;
    public BackupJob? SelectedJob => selected;
    public bool IsRunning => isRunning;
    public bool IsLoaded => isLoaded;
    public bool CanRun => isLoaded && !isRunning && selected is not null;
    public bool CanEdit => isLoaded && !isRunning;
    public string Message => message;
    public bool MessageIsProblem => messageIsProblem;
    public string ProgressText => progressText;

    /// <summary>Share of files copied, or null while files are still being compared.</summary>
    public double? ProgressFraction => progressFraction;

    /// <summary>The last report for the selected job in this session, if it ran.</summary>
    public BackupReport? Report => report;

    /// <summary>The scheduler's marks, used to show each job's next scheduled run.</summary>
    public IReadOnlyDictionary<string, BackupScheduleMark> ScheduleMarks
    {
        get => scheduleMarks;
        set { scheduleMarks = value; Changed(nameof(ScheduleMarks)); }
    }

    /// <summary>The next scheduled start of <paramref name="job"/> in local time, or null if it only runs on demand.</summary>
    public DateTime? NextScheduledRun(BackupJob job, DateTimeOffset now) => BackupScheduling.NextRun(job, scheduleMarks, now);

    public async Task LoadAsync(CancellationToken token = default)
    {
        if (disposed || isRunning) return;
        try
        {
            jobs = (await store.LoadAsync(token)).OrderBy(job => job.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            isLoaded = true;
            Select(selected is null ? jobs.FirstOrDefault() : jobs.FirstOrDefault(job => Same(job.Name, selected.Name)) ?? jobs.FirstOrDefault());
            Say(jobs.Count == 0 ? "No backup jobs yet. Fill in the form and choose Save job." : string.Empty);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            isLoaded = false;
            Say("The saved backup jobs could not be read. Nothing was changed. " + Reason(ex), problem: true);
        }
        Changed(nameof(Jobs), nameof(IsLoaded), nameof(CanRun), nameof(CanEdit));
    }

    public void Select(BackupJob? job)
    {
        selected = job;
        report = job is not null && reports.TryGetValue(job.Name, out var last) ? last : null;
        if (!isRunning) { progressText = string.Empty; progressFraction = null; }
        Changed(nameof(SelectedJob), nameof(Report), nameof(CanRun), nameof(ProgressText), nameof(ProgressFraction));
    }

    /// <summary>Saves a new job (original is null) or replaces the one named <paramref name="original"/>.</summary>
    public async Task<bool> SaveAsync(BackupJobDraft draft, string? original, CancellationToken token = default)
    {
        if (!CanEdit) return false;
        BackupJob job;
        var saved = original is null ? null : jobs.FirstOrDefault(j => Same(j.Name, original));
        try { job = draft.ToJob(saved); }
        catch (ArgumentException ex)
        {
            Say(ex.Message, problem: true);
            return false;
        }
        if (draft.StartWhenPluggedIn)
        {
            // Register the drive the backup folder is on now, by its volume serial number. If it is not
            // plugged in, keep an earlier registration for the same folder, or ask for the drive.
            var volume = volumes is null ? null : MountedVolumes.Containing(volumes.Current(), job.Destination);
            if (volume is not null) job = job with { Drive = MountedVolumes.DriveFor(volume, job.Destination) };
            else if (job.Drive is null)
            {
                Say("Plug in and unlock the backup drive, then save again, so File Organizer can recognise it.", problem: true);
                return false;
            }
        }
        if (jobs.Any(j => Same(j.Name, job.Name) && !ReferenceEquals(j, saved)))
        {
            Say($"Another job is already called {job.Name}. Choose a different name.", problem: true);
            return false;
        }
        var updated = jobs.Where(j => !ReferenceEquals(j, saved)).Append(job)
            .OrderBy(j => j.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (!await WriteAsync(updated, token)) return false;
        if (saved is not null && !Same(saved.Name, job.Name) && reports.Remove(saved.Name, out var moved)) reports[job.Name] = moved;
        Select(job);
        Say($"Saved {job.Name}.");
        return true;
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken token = default)
    {
        if (!CanEdit) return false;
        var updated = jobs.Where(j => !Same(j.Name, name)).ToArray();
        if (updated.Length == jobs.Count) return false;
        if (!await WriteAsync(updated, token)) return false;
        reports.Remove(name);
        Select(updated.FirstOrDefault());
        Say($"Deleted the job {name}. Files already backed up were not touched.");
        return true;
    }

    /// <summary>Runs the selected job. Returns when the run has finished or stopped.</summary>
    public Task RunSelectedAsync() => !CanRun ? Task.CompletedTask : RunJobAsync(selected!, scheduled: false);

    /// <summary>
    /// Runs <paramref name="job"/> now, as Run now does, unless another backup is running. Returns
    /// false without running when it cannot start.
    /// </summary>
    public Task<bool> RunScheduledAsync(BackupJob job) =>
        RunAutomaticAsync(job, $"Scheduled backup: {job.Name}. You can keep using the app; Stop ends the backup safely.");

    /// <summary>
    /// Runs <paramref name="job"/> because something other than Run now started it (a schedule or a
    /// plugged-in drive), with <paramref name="reason"/> as the page message. Returns false without
    /// running when another backup is running.
    /// </summary>
    public async Task<bool> RunAutomaticAsync(BackupJob job, string reason)
    {
        if (disposed || !isLoaded || isRunning) return false;
        await RunJobAsync(job, reason);
        return true;
    }

    private Task RunJobAsync(BackupJob job, bool scheduled) =>
        RunJobAsync(job, scheduled
            ? $"Scheduled backup: {job.Name}. You can keep using the app; Stop ends the backup safely."
            : $"Backing up {job.Name}. You can keep using the app; Stop ends the backup safely.");

    private Task RunJobAsync(BackupJob job, string reason)
    {
        if (disposed || isRunning) return Task.CompletedTask;
        stop = new CancellationTokenSource();
        isRunning = true;
        if (selected is not null && Same(selected.Name, job.Name)) report = null;
        progressText = "Comparing files with the backup…";
        progressFraction = null;
        Say(reason);
        Changed(nameof(IsRunning), nameof(CanRun), nameof(CanEdit), nameof(Report), nameof(ProgressText), nameof(ProgressFraction));
        running = RunCoreAsync(job, stop.Token);
        return running;
    }

    public void Stop()
    {
        if (!isRunning) return;
        stop?.Cancel();
        progressText = "Stopping after the current file…";
        Changed(nameof(ProgressText));
    }

    private async Task RunCoreAsync(BackupJob job, CancellationToken token)
    {
        var progress = new Progress<BackupRunProgress>(OnProgress);
        try
        {
            var summary = await runner.RunAsync(job, progress, token);
            var result = BackupReport.From(summary, summary.Destination ?? job.Destination);
            reports[job.Name] = result;
            if (selected is not null && Same(selected.Name, job.Name)) report = result;
            Say(string.Empty);
        }
        catch (OperationCanceledException)
        {
            Say("Backup stopped. Files already copied are kept and checked. Run it again to finish.");
        }
        catch (Exception ex)
        {
            // Report every failure on the page instead of closing the app; copied files stay checked.
            Say("The backup stopped because of a problem. Files already copied are kept. " + Reason(ex), problem: true);
        }
        finally
        {
            isRunning = false;
            progressText = string.Empty;
            progressFraction = null;
            stop?.Dispose();
            stop = null;
            Changed(nameof(IsRunning), nameof(CanRun), nameof(CanEdit), nameof(Report), nameof(ProgressText), nameof(ProgressFraction));
        }
    }

    private void OnProgress(BackupRunProgress update)
    {
        if (!isRunning || stop?.IsCancellationRequested == true) return;
        if (update.FilesToCopy == 0 || (update.FilesDone == 0 && update.CurrentFile is null))
        {
            progressText = update.FilesToCopy == 0
                ? "Comparing files with the backup…"
                : $"Comparing files with the backup… {Count(update.FilesToCopy)} to copy so far.";
            progressFraction = null;
        }
        else
        {
            progressText = $"Copying file {Math.Min(update.FilesDone + 1, update.FilesToCopy).ToString("N0", CultureInfo.CurrentCulture)} of {update.FilesToCopy.ToString("N0", CultureInfo.CurrentCulture)}"
                + (update.CurrentFile is null ? "…" : $": {update.CurrentFile}");
            progressFraction = (double)update.FilesDone / update.FilesToCopy;
        }
        Changed(nameof(ProgressText), nameof(ProgressFraction));
    }

    private async Task<bool> WriteAsync(IReadOnlyList<BackupJob> updated, CancellationToken token)
    {
        try
        {
            await store.SaveAsync(updated, token);
            jobs = updated;
            Changed(nameof(Jobs));
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Say("The jobs could not be saved. The previous list is unchanged. " + Reason(ex), problem: true);
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        stop?.Cancel();
        try { await running; }
        catch (OperationCanceledException) { }
    }

    private static string Reason(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Windows denied access.",
        InvalidDataException => "The saved file is damaged.",
        ArgumentException => ex.Message,
        IOException => "A file could not be read or written.",
        _ => $"Unexpected error ({ex.GetType().Name}).",
    };

    private static string Count(int files) => files.ToString("N0", CultureInfo.CurrentCulture) + (files == 1 ? " file" : " files");

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void Say(string text, bool problem = false)
    {
        message = text;
        messageIsProblem = problem;
        Changed(nameof(Message), nameof(MessageIsProblem));
    }

    private void Changed(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
