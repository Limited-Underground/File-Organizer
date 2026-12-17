using System.Globalization;

namespace FileOrganizer.Application;

/// <summary>
/// What the scheduler remembers about one job: the schedule it last saw, and the moment from which
/// the next scheduled run is counted (the last scheduled run, or when the schedule was first seen).
/// </summary>
public sealed record BackupScheduleMark(string Schedule, DateTimeOffset Since);

/// <summary>Saved scheduler marks. A damaged file loads as empty, so schedules count from now again.</summary>
public interface IBackupScheduleStore
{
    Task<IReadOnlyDictionary<string, BackupScheduleMark>> LoadAsync(CancellationToken token);
    Task SaveAsync(IReadOnlyDictionary<string, BackupScheduleMark> marks, CancellationToken token);
}

/// <summary>
/// Decides which scheduled backup is due. A run that was missed while the app was closed is due once
/// when the app next checks; it is not repeated for every missed time. A new or changed schedule
/// counts from the moment it is first seen, so turning a schedule on never starts a run at once.
/// </summary>
public static class BackupScheduling
{
    /// <summary>A stable text form of a schedule, used to notice that a job's schedule changed.</summary>
    public static string Key(BackupSchedule? schedule) => schedule is not { Frequency: not BackupFrequency.Manual } s
        ? nameof(BackupFrequency.Manual)
        : string.Create(CultureInfo.InvariantCulture, $"{s.Frequency}|{s.At:HH\\:mm}|{s.Day}");

    /// <summary>
    /// Returns marks for exactly the scheduled jobs. A job seen for the first time, or whose schedule
    /// changed, starts counting from <paramref name="now"/>. Manual and removed jobs are dropped.
    /// </summary>
    public static Dictionary<string, BackupScheduleMark> Reconcile(
        IReadOnlyList<BackupJob> jobs, IReadOnlyDictionary<string, BackupScheduleMark> marks, DateTimeOffset now)
    {
        var result = new Dictionary<string, BackupScheduleMark>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            var key = Key(job.Schedule);
            if (key == nameof(BackupFrequency.Manual)) continue;
            result[job.Name] = marks.TryGetValue(job.Name, out var mark) && mark.Schedule == key && mark.Since <= now
                ? mark
                : new BackupScheduleMark(key, now);
        }
        return result;
    }

    /// <summary>The next scheduled start of <paramref name="job"/> in local time, or null if it has none.</summary>
    public static DateTime? NextRun(BackupJob job, IReadOnlyDictionary<string, BackupScheduleMark> marks, DateTimeOffset now)
    {
        if (Key(job.Schedule) == nameof(BackupFrequency.Manual)) return null;
        var since = marks.TryGetValue(job.Name, out var mark) && mark.Schedule == Key(job.Schedule) ? mark.Since : now;
        return job.NextRun(since.ToLocalTime().DateTime);
    }

    /// <summary>The job whose scheduled time passed longest ago, or null if none is due.</summary>
    public static BackupJob? NextDue(IReadOnlyList<BackupJob> jobs, IReadOnlyDictionary<string, BackupScheduleMark> marks, DateTimeOffset now)
    {
        var local = now.ToLocalTime().DateTime;
        return jobs
            .Select(job => (Job: job, At: NextRun(job, marks, now)))
            .Where(item => item.At is { } at && at <= local)
            .OrderBy(item => item.At)
            .ThenBy(item => item.Job.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Job)
            .FirstOrDefault();
    }

    /// <summary>A plain description such as "Every day at 02:00" or "Only when you press Run now".</summary>
    public static string Describe(BackupSchedule? schedule, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var at = schedule?.At.ToString("t", culture);
        return schedule switch
        {
            { Frequency: BackupFrequency.Daily } => $"Every day at {at}",
            { Frequency: BackupFrequency.Weekly, Day: { } day } =>
                $"Every {CultureInfo.GetCultureInfo("en-US").DateTimeFormat.GetDayName(day)} at {at}",
            _ => "Only when you press Run now",
        };
    }
}
