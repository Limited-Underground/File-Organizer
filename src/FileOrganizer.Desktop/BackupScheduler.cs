using FileOrganizer.Application;
using Microsoft.Extensions.Logging;

namespace FileOrganizer.Desktop;

/// <summary>
/// Runs scheduled backup jobs while the app runs, window open or hidden: right after start-up (so a run missed while
/// the app was closed happens once), then every check interval. One backup runs at a time, through
/// the same path as Run now. A scheduled time is marked as used before its run starts, so a crash
/// during a run never makes the app start the same backup again and again.
/// </summary>
internal sealed class BackupScheduler(BackupsViewModel model, IBackupScheduleStore store, TimeProvider? clock = null, TimeSpan? interval = null,
    ILogger? logger = null)
    : IAsyncDisposable
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly TimeSpan every = interval ?? TimeSpan.FromSeconds(30);
    private readonly CancellationTokenSource stop = new();
    private static readonly EventId CheckFailed = new(2001, "backup.schedule.check_failed");
    private IReadOnlyDictionary<string, BackupScheduleMark>? marks;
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
                // Any failure waits for the next check, so one bad check never ends scheduling.
                // The exception is passed so the log can name its type. The app registers only
                // JsonLineLoggerProvider, which writes the event id, the exception type and its HResult,
                // and drops the message, state and stack trace, so no path or file name reaches the log.
                logger?.LogError(CheckFailed, ex, "A scheduled backup check failed.");
            }
            try { await Task.Delay(every, time, stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Starts the most overdue scheduled job, if any. Returns true when a backup ran.</summary>
    internal async Task<bool> CheckAsync(CancellationToken token)
    {
        if (!model.IsLoaded) await model.LoadAsync(token);
        if (!model.IsLoaded) return false;
        if (marks is null)
        {
            marks = await store.LoadAsync(token);
            model.ScheduleMarks = marks;
        }
        var now = time.GetUtcNow();
        var current = BackupScheduling.Reconcile(model.Jobs, marks, now);
        if (!SameMarks(current, marks)) await SaveAsync(current, token);
        if (model.IsRunning) return false;
        var due = BackupScheduling.NextDue(model.Jobs, current, now);
        if (due is null) return false;
        current[due.Name] = current[due.Name] with { Since = now };
        await SaveAsync(current, token);
        return await model.RunScheduledAsync(due);
    }

    private async Task SaveAsync(Dictionary<string, BackupScheduleMark> current, CancellationToken token)
    {
        await store.SaveAsync(current, token);
        marks = current;
        model.ScheduleMarks = current;
    }

    private static bool SameMarks(IReadOnlyDictionary<string, BackupScheduleMark> a, IReadOnlyDictionary<string, BackupScheduleMark> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var other) && other == pair.Value);

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await loop; }
        catch (OperationCanceledException) { }
        stop.Dispose();
    }
}
