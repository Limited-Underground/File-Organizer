using System.Text.Json;
using System.Text.Json.Serialization;
using FileOrganizer.Application;

namespace FileOrganizer.Persistence;

/// <summary>
/// Backup job definitions in &lt;profile&gt;\data\backup-jobs.json. Saves write a new file, flush it and
/// swap it in with File.Replace, keeping the previous list as backup-jobs.json.bak. A damaged file
/// falls back to the .bak copy; if both are damaged, loading fails rather than returning no jobs.
/// </summary>
public sealed class JsonBackupJobStore(AppDataPaths paths) : IBackupJobStore
{
    private const int FormatVersion = 1;
    private const int MaximumBytes = 1_048_576;
    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter() }
    };

    private string FilePath => Path.Combine(paths.DataDirectory, "backup-jobs.json");

    public Task<IReadOnlyList<BackupJob>> LoadAsync(CancellationToken token) => Task.Run<IReadOnlyList<BackupJob>>(() =>
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(FilePath) && !File.Exists(FilePath + ".bak")) return Array.Empty<BackupJob>();
        if (TryRead(FilePath, out var jobs) || TryRead(FilePath + ".bak", out jobs)) return jobs;
        throw new InvalidDataException("The saved backup jobs are damaged and no good earlier copy exists.");
    }, token);

    public Task SaveAsync(IReadOnlyList<BackupJob> jobs, CancellationToken token) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(jobs);
        CheckAll(jobs);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Saved(FormatVersion, jobs.ToArray()), Format);
        if (bytes.Length > MaximumBytes) throw new InvalidOperationException("Too many backup jobs.");
        Directory.CreateDirectory(paths.DataDirectory);
        var temporary = FilePath + $".{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        token.ThrowIfCancellationRequested();
        if (File.Exists(FilePath)) File.Replace(temporary, FilePath, FilePath + ".bak", ignoreMetadataErrors: true);
        else File.Move(temporary, FilePath);
    }, token);

    private static bool TryRead(string path, out IReadOnlyList<BackupJob> jobs)
    {
        jobs = [];
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaximumBytes) return false;
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path), Format);
            if (saved is null || saved.Version != FormatVersion || saved.Jobs is null) return false;
            CheckAll(saved.Jobs);
            jobs = saved.Jobs;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException) { return false; }
    }

    private static void CheckAll(IReadOnlyList<BackupJob> jobs)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            ArgumentNullException.ThrowIfNull(job);
            job.Validate();
            if (!names.Add(job.Name)) throw new ArgumentException($"Two backup jobs are named {job.Name}.");
        }
    }

    private sealed record Saved(int Version, BackupJob[] Jobs);
}
