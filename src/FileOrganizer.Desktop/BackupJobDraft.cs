using FileOrganizer.Application;

namespace FileOrganizer.Desktop;

/// <summary>
/// What the Backups page lets you edit about a job. Settings the page does not show (per-folder
/// exclusions, file patterns, private files) are carried over unchanged from the saved job. A null
/// <see cref="Schedule"/> also keeps the saved schedule; the page always sets one.
/// </summary>
internal sealed record BackupJobDraft(
    string Name,
    IReadOnlyList<string> Folders,
    string Destination,
    bool KeepOlderCopies = true,
    bool SkipBuildOutput = true,
    BackupSchedule? Schedule = null,
    bool StartWhenPluggedIn = false)
{
    /// <summary>Build output, caches and Git internals, as skipped by the USB backup script.</summary>
    public static IReadOnlyList<string> BuildOutputFolders { get; } =
    [
        ".git", "bin", "obj", "node_modules", "build", ".gradle", ".pio", ".next", ".wrangler", ".vinext",
        ".packages", ".nuget", ".dotnet", "dist", ".kotlin", "__pycache__", ".cache", ".venv", "gradle-home"
    ];

    public static BackupJobDraft Empty { get; } = new(string.Empty, [], string.Empty);

    public static BackupJobDraft From(BackupJob job) => new(
        job.Name,
        job.Sources.Select(source => source.Folder).ToArray(),
        job.Destination,
        job.OnChanged == BackupChangedFile.KeepOldVersion,
        job.ExcludeFolderNames is { Count: > 0 },
        job.Schedule ?? new BackupSchedule(BackupFrequency.Manual),
        job.Drive is not null);

    /// <summary>Builds and checks the job. Throws <see cref="ArgumentException"/> with a plain reason.</summary>
    public BackupJob ToJob(BackupJob? saved = null)
    {
        var folders = Folders.Select(folder => folder.Trim()).Where(folder => folder.Length > 0).ToArray();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<BackupSource>();
        foreach (var folder in folders)
        {
            var previous = saved?.Sources.FirstOrDefault(source => SameFolder(source.Folder, folder));
            var name = previous is not null && used.Add(previous.Name) ? previous.Name : UniqueName(folder, used);
            sources.Add(new BackupSource(name, folder, previous?.ExcludeTopFolders));
        }
        IReadOnlyList<string>? excludeFolders = !SkipBuildOutput ? null
            : saved?.ExcludeFolderNames is { Count: > 0 } kept ? kept : BuildOutputFolders;
        var job = new BackupJob(Name.Trim(), sources, Destination.Trim(),
            KeepOlderCopies ? BackupChangedFile.KeepOldVersion : BackupChangedFile.ReportOnly,
            excludeFolders, saved?.ExcludeFilePatterns,
            Schedule is { Frequency: BackupFrequency.Manual } ? null : Schedule ?? saved?.Schedule)
        {
            IncludePrivateFiles = saved?.IncludePrivateFiles ?? false,
            // Keep an earlier drive registration only while the backup folder stays the same.
            Drive = StartWhenPluggedIn && saved?.Drive is { } drive && SameFolder(saved.Destination, Destination.Trim()) ? drive : null,
        };
        job.Validate();
        return job;
    }

    /// <summary>
    /// A source's name is the folder its files go into at the destination. It comes from the folder's
    /// own name, limited to the characters a job allows, and made unique within the job.
    /// </summary>
    internal static string UniqueName(string folder, ISet<string> used)
    {
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        if (string.IsNullOrEmpty(leaf)) leaf = Path.GetPathRoot(folder)?.TrimEnd('\\', '/', ':') is { Length: > 0 } drive ? "Drive " + drive : "Folder";
        var cleaned = new string(leaf.Select(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '-').ToArray()).Trim();
        if (cleaned.Length == 0 || cleaned.All(c => c == '-')) cleaned = "Folder";
        if (cleaned.Length > 56) cleaned = cleaned[..56].Trim();
        if (cleaned.Equals(BackupJob.RunsFolder, StringComparison.OrdinalIgnoreCase)) cleaned += " folder";
        var name = cleaned;
        for (var number = 2; !used.Add(name); number++) name = $"{cleaned} {number}";
        return name;
    }

    private static bool SameFolder(string a, string b)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
