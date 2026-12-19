using System.Text.Json.Serialization;

namespace FileOrganizer.Application;

/// <summary>What a backup run does when a file it copied before has changed on the source.</summary>
public enum BackupChangedFile
{
    /// <summary>Copy the new version; the older copy is kept in the destination's retention folder.</summary>
    KeepOldVersion,

    /// <summary>Add-only: never touch an existing copy, report it as differing and fail the run.</summary>
    ReportOnly
}

public enum BackupFrequency { Manual, Daily, Weekly }

/// <summary>When a job should run. The app starts it at that time, with its window open or hidden in the background (FO-014).</summary>
public sealed record BackupSchedule(BackupFrequency Frequency, TimeOnly At = default, DayOfWeek? Day = null);

/// <summary>
/// The backup drive a job is registered to. A drive is recognised by its volume serial number, not its
/// drive letter, so the job finds it under whatever letter Windows gives it. <see cref="Folder"/> is
/// the backup folder on that drive, relative to its root ("" for the root itself).
/// </summary>
public sealed record BackupDrive(string Serial, string Label, string Folder)
{
    public void Validate()
    {
        if (Serial is not { Length: 8 } || !Serial.All(char.IsAsciiHexDigit))
            throw new ArgumentException("The registered backup drive has an invalid serial number.");
        if (Label is null || Label.Length > 64 || Label.Any(char.IsControl))
            throw new ArgumentException("The registered backup drive has an invalid name.");
        if (Folder is null || Folder.Length > 240 || Path.IsPathRooted(Folder) || Folder.Contains(':') ||
            Folder.Split('\\', '/').Any(part => part is "." or ".."))
            throw new ArgumentException("The backup folder on the registered drive is invalid.");
    }

    /// <summary>The serial in the form Windows shows it, for example 1A2B-3C4D. Not saved.</summary>
    [JsonIgnore]
    public string DisplaySerial => Serial.Length == 8 ? Serial[..4] + "-" + Serial[4..] : Serial;
}

/// <summary>One folder to back up. Its files go to &lt;destination&gt;\&lt;Name&gt;\...</summary>
public sealed record BackupSource(string Name, string Folder, IReadOnlyList<string>? ExcludeTopFolders = null);

public sealed record BackupJob(
    string Name,
    IReadOnlyList<BackupSource> Sources,
    string Destination,
    BackupChangedFile OnChanged = BackupChangedFile.KeepOldVersion,
    IReadOnlyList<string>? ExcludeFolderNames = null,
    IReadOnlyList<string>? ExcludeFilePatterns = null,
    BackupSchedule? Schedule = null)
{
    /// <summary>Allow files matching the built-in key and credential names. Explicit job exclusions still apply.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludePrivateFiles { get; init; }

    /// <summary>
    /// The registered backup drive, or null. When set, the job starts when this drive is plugged in
    /// and readable, and every run backs up to <see cref="BackupDrive.Folder"/> on that drive.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BackupDrive? Drive { get; init; }

    /// <summary>This job pointed at its registered drive mounted at <paramref name="root"/>.</summary>
    public BackupJob OnDrive(string root) =>
        Drive is null ? this : this with { Destination = Path.Combine(root, Drive.Folder) };

    /// <summary>Common identity and key store names excluded by default before opening file contents.</summary>
    public static IReadOnlyList<string> KeyFilePatterns { get; } =
    [
        "*.pem", "*.key", "*.ppk", "*.p12", "*.jks", "*.pfx", "*.dpapi", "*.keystore", "*.snk",
        "id_rsa", "id_dsa", "id_ecdsa", "id_ecdsa_sk", "id_ed25519", "id_ed25519_sk"
    ];

    /// <summary>Common settings and credential names. Review each source for other sensitive files.</summary>
    public static IReadOnlyList<string> SecretFilePatterns { get; } =
    [
        ".dev.vars", ".env", ".env.*", ".git-credentials", ".netrc", ".npmrc", ".pypirc",
        "credentials", "credentials.json", "secrets.json", "application_default_credentials.json",
        "client_secret_*.json", "service-account*.json"
    ];

    /// <summary>Folder under the destination that holds each run's summary and file list.</summary>
    public const string RunsFolder = "Runs";

    /// <summary>Checks names and paths. Throws <see cref="ArgumentException"/> with a short reason.</summary>
    public void Validate()
    {
        if (!ValidName(Name)) throw new ArgumentException("Give the job a short name (letters, digits, space, - or _).");
        if (Sources is not { Count: > 0 }) throw new ArgumentException("Add at least one folder to back up.");
        if (!Enum.IsDefined(OnChanged)) throw new ArgumentException("Unknown changed-file rule.");
        Drive?.Validate();
        var destination = FullFolder(Destination, "destination");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in Sources)
        {
            if (source is null || !ValidName(source.Name)) throw new ArgumentException("Each source needs a short name.");
            if (!names.Add(source.Name)) throw new ArgumentException($"Two sources are named {source.Name}.");
            if (source.Name.Equals(RunsFolder, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{RunsFolder} is kept for run summaries; choose another source name.");
            var folder = FullFolder(source.Folder, source.Name);
            if (Inside(destination, folder) || Inside(folder, destination))
                throw new ArgumentException($"{source.Name} and the destination overlap.");
            foreach (var top in source.ExcludeTopFolders ?? []) if (!ValidPattern(top)) throw new ArgumentException("Invalid folder exclusion.");
        }
        foreach (var name in ExcludeFolderNames ?? []) if (!ValidPattern(name)) throw new ArgumentException("Invalid folder exclusion.");
        foreach (var pattern in ExcludeFilePatterns ?? []) if (!ValidPattern(pattern)) throw new ArgumentException("Invalid file exclusion.");
        if (Schedule is { } schedule &&
            (!Enum.IsDefined(schedule.Frequency) || (schedule.Frequency == BackupFrequency.Weekly) != (schedule.Day is not null)))
            throw new ArgumentException("A weekly schedule needs a day; other schedules do not.");
    }

    /// <summary>Next start after <paramref name="after"/> (local time), or null for manual jobs.</summary>
    public DateTime? NextRun(DateTime after)
    {
        if (Schedule is not { Frequency: not BackupFrequency.Manual } schedule) return null;
        var candidate = after.Date + schedule.At.ToTimeSpan();
        if (schedule.Frequency == BackupFrequency.Daily)
            return candidate > after ? candidate : candidate.AddDays(1);
        var days = ((int)schedule.Day!.Value - (int)after.DayOfWeek + 7) % 7;
        candidate = candidate.AddDays(days);
        return candidate > after ? candidate : candidate.AddDays(7);
    }

    public static bool Matches(string fileName, IEnumerable<string> patterns) =>
        patterns.Any(pattern => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, fileName, ignoreCase: true));

    private static bool ValidName(string? name) => name is { Length: > 0 and <= 64 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_') && name.Trim() == name;

    private static bool ValidPattern(string? value) => value is { Length: > 0 and <= 128 } &&
        value.IndexOfAny(['\\', '/', ':']) < 0 && !value.Any(char.IsControl);

    private static string FullFolder(string? path, string what)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException($"The {what} folder needs a full path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool Inside(string parent, string child) =>
        child.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
        child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}

public enum BackupFileStatus { New, Replaced, Unchanged, Differs, Failed }

public sealed record BackupFileResult(BackupFileStatus Status, string Source, string Destination, long Bytes, string? Sha256, string? Detail = null);

public sealed record BackupRunSummary(
    string Job, string RunId, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc,
    int New, int Replaced, int Unchanged, int Differs, int Failed,
    int SkippedKeys, int SkippedSecrets, int SkippedLinks, int SkippedExcluded, long BytesCopied,
    IReadOnlyList<string> Problems)
{
    /// <summary>Each file skipped by the built-in name filters, relative to its named source.</summary>
    public IReadOnlyList<string> SkippedPrivateFiles { get; init; } = [];

    /// <summary>One line per file that failed or differs from its backup copy, naming the source file and the reason.</summary>
    public IReadOnlyList<string> FileProblems { get; init; } = [];

    /// <summary>The backup folder this run used, when the caller recorded it (a registered drive may change letter).</summary>
    public string? Destination { get; init; }

    /// <summary>0 when every included file was copied and verified or matched by SHA-256. Any difference or failure returns 1.</summary>
    public int ExitCode => Differs + Failed + Problems.Count == 0 ? 0 : 1;
}

/// <summary>Saved job definitions. Replace is atomic: a crash leaves the old or the new list, never half.</summary>
public interface IBackupJobStore
{
    Task<IReadOnlyList<BackupJob>> LoadAsync(CancellationToken token);
    Task SaveAsync(IReadOnlyList<BackupJob> jobs, CancellationToken token);
}
