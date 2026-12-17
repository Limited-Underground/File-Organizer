using System.Text.Json;
using System.Text.Json.Serialization;
using FileOrganizer.Application;

namespace FileOrganizer.Persistence;

/// <summary>
/// Scheduler marks in &lt;profile&gt;\data\backup-schedule.json, saved the same way as the job list:
/// a new file is flushed and swapped in with File.Replace, keeping the previous copy as .bak.
/// A damaged or unreadable file loads as empty, so each schedule counts from now again: a missed
/// run may be skipped once, but no backup starts unexpectedly.
/// </summary>
public sealed class JsonBackupScheduleStore(AppDataPaths paths) : IBackupScheduleStore
{
    private const int FormatVersion = 1;
    private const int MaximumBytes = 262_144;
    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };

    private string FilePath => Path.Combine(paths.DataDirectory, "backup-schedule.json");

    /// <summary>Test hook: runs after the new file is written and before it is swapped in.</summary>
    internal Action? BeforeSwap { get; init; }

    public Task<IReadOnlyDictionary<string, BackupScheduleMark>> LoadAsync(CancellationToken token) =>
        Task.Run<IReadOnlyDictionary<string, BackupScheduleMark>>(() =>
        {
            token.ThrowIfCancellationRequested();
            return TryRead(FilePath) ?? TryRead(FilePath + ".bak") ?? new Dictionary<string, BackupScheduleMark>();
        }, token);

    public Task SaveAsync(IReadOnlyDictionary<string, BackupScheduleMark> marks, CancellationToken token) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(marks);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Saved(FormatVersion, marks.ToDictionary(pair => pair.Key, pair => pair.Value)), Format);
        if (bytes.Length > MaximumBytes) throw new InvalidOperationException("Too many scheduled backup jobs.");
        Directory.CreateDirectory(paths.DataDirectory);
        var temporary = FilePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            BeforeSwap?.Invoke();
            token.ThrowIfCancellationRequested();
            if (File.Exists(FilePath)) File.Replace(temporary, FilePath, FilePath + ".bak", ignoreMetadataErrors: true);
            else File.Move(temporary, FilePath);
        }
        finally
        {
            // After a successful swap the temporary file no longer exists; otherwise remove it.
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }, token);

    private static Dictionary<string, BackupScheduleMark>? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaximumBytes) return null;
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path), Format);
            if (saved is null || saved.Version != FormatVersion || saved.Marks is null) return null;
            return new Dictionary<string, BackupScheduleMark>(saved.Marks.Where(pair => pair.Value?.Schedule is not null),
                StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }

    private sealed record Saved(int Version, Dictionary<string, BackupScheduleMark> Marks);
}
