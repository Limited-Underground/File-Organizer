using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using FileOrganizer.Application;
using Microsoft.Win32.SafeHandles;

namespace FileOrganizer.Engines;

/// <summary>
/// Runs one backup job through the verified transfer queue (FO-019, D-121, D-227). The queue's file
/// scope must include every source folder and the destination.
/// <list type="bullet">
/// <item>Files go to &lt;destination&gt;\&lt;source name&gt;\&lt;relative path&gt;.</item>
/// <item>A copy counts as unchanged only when its length and SHA-256 match the source.</item>
/// <item>A changed file either replaces the copy, with the older copy kept in retention, or is
/// reported and left alone (add-only). A file deleted on the source stays at the destination.</item>
/// <item>Links and junctions are not followed. Jobs skip built-in private filenames by default.
/// Explicit job exclusions always apply. Other files may contain sensitive data.</item>
/// <item>Each run writes Runs\&lt;run&gt;-&lt;job&gt;-summary.txt and -files.tsv at the destination.</item>
/// </list>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BackupRunner(TransferQueue queue, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    /// <remarks>The verifyAll argument remains for compatibility. Every run checks content.</remarks>
    public async Task<BackupRunSummary> RunAsync(BackupJob job, bool verifyAll = false, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        job.Validate();
        var started = time.GetUtcNow();
        var runId = time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var counts = new Counts();
        var results = new List<BackupFileResult>();
        var problems = new List<string>();
        var recordName = $"{runId}-{job.Name.Replace(' ', '-')}";
        using var rootPins = new PinnedDirectories();
        string destination;
        try
        {
            destination = LocalFileScope.NormalizePath(job.Destination);
            rootPins.Pin(Path.GetPathRoot(destination)!, destination);
            // Check the receipt folder even when there will be no transfers.
            queue.ResolveDestination(Path.Combine(destination, BackupJob.RunsFolder, recordName + "-summary.txt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            problems.Add($"Destination not available: {job.Destination} ({Short(ex)})");
            return Summarize(job, runId, started, counts, results, problems);
        }

        var planned = new List<(TransferItem Item, string Source, string Destination, DateTime SourceWrite, bool Replacing)>();
        foreach (var source in job.Sources)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Folder));
            if (!Directory.Exists(root)) { problems.Add($"Source {source.Name} not found: {root}"); continue; }
            foreach (var file in Enumerate(job, source, root, counts, problems, token))
            {
                var target = Path.Combine(destination, source.Name, Path.GetRelativePath(root, file.FullName));
                try
                {
                    var replacing = false;
                    using var parents = new PinnedDirectories();
                    var existing = new FileInfo(target);
                    using var pinned = OpenExisting(destination, existing.FullName, parents);
                    if (pinned is not null)
                    {
                        if (existing.Length == file.Length && Sha256(target, token) == Sha256(file.FullName, token))
                        {
                            counts.Unchanged++;
                            continue;
                        }
                        if (job.OnChanged == BackupChangedFile.ReportOnly)
                        {
                            results.Add(new(BackupFileStatus.Differs, file.FullName, target, file.Length, null,
                                "Differs from the source; not overwritten."));
                            continue;
                        }
                        replacing = true;
                    }
                    var item = await queue.AddAsync(new(file.FullName, target, OperationMode.Copy,
                        replacing ? ConflictChoice.Replace : ConflictChoice.Ask), token).ConfigureAwait(false);
                    planned.Add((item, file.FullName, target, file.LastWriteTimeUtc, replacing));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    results.Add(new(BackupFileStatus.Failed, file.FullName, target, 0, null, Short(ex)));
                }
            }
        }

        if (planned.Count > 0)
            await queue.RunItemsAsync(planned.Select(p => p.Item.Id), token).ConfigureAwait(false);
        var final = planned.Count > 0 ? queue.Items.ToDictionary(i => i.Id) : [];
        foreach (var (planItem, source, target, sourceWrite, replacing) in planned)
        {
            var item = final[planItem.Id];
            if (item.State != TransferState.Completed || item.Plan is not { } plan)
            {
                results.Add(new(BackupFileStatus.Failed, source, target, 0, null, $"{item.State}: {item.DisplayDetail() ?? "no detail"}"));
                continue;
            }
            // The folder or file may have changed since the queue finished.
            try
            {
                using var parents = new PinnedDirectories();
                var path = queue.ResolveDestination(target);
                parents.Pin(destination, Path.GetDirectoryName(path)!);
                using var handle = NativeFile.OpenForTimestamp(path);
                File.SetLastWriteTimeUtc(handle, sourceWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                problems.Add($"Could not set the time on {target}: {Short(ex)}");
            }
            counts.Bytes += plan.ExpectedSource.Length;
            results.Add(new(replacing ? BackupFileStatus.Replaced : BackupFileStatus.New, source, target,
                plan.ExpectedSource.Length, plan.ExpectedSource.Sha256));
        }

        var summary = Summarize(job, runId, started, counts, results, problems);
        try { WriteRecords(destination, recordName, summary, results); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            summary = summary with { Problems = [.. summary.Problems, "Could not write the run summary: " + Short(ex)] };
        }
        return summary;
    }

    private static IEnumerable<FileInfo> Enumerate(BackupJob job, BackupSource source, string root, Counts counts,
        List<string> problems, CancellationToken token)
    {
        var folders = new Stack<DirectoryInfo>();
        folders.Push(new DirectoryInfo(root));
        while (folders.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var folder = folders.Pop();
            FileSystemInfo[] entries;
            try { entries = folder.GetFileSystemInfos(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"Could not read folder {folder.FullName}: {Short(ex)}");
                continue;
            }
            var atTop = string.Equals(folder.FullName.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase);
            foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) { counts.Links++; continue; }
                if (entry is DirectoryInfo directory)
                {
                    if (directory.Name.Equals(LocalFileScope.DefaultRetentionFolder, StringComparison.OrdinalIgnoreCase) ||
                        (atTop && BackupJob.Matches(directory.Name, source.ExcludeTopFolders ?? [])) ||
                        BackupJob.Matches(directory.Name, job.ExcludeFolderNames ?? []))
                    {
                        counts.Excluded++;
                        continue;
                    }
                    folders.Push(directory);
                }
                else if (entry is FileInfo file)
                {
                    if (!job.IncludePrivateFiles && counts.SkipPrivateFile(file, source.Name, root)) continue;
                    if (file.Name.StartsWith(".fo-partial-", StringComparison.OrdinalIgnoreCase) ||
                        BackupJob.Matches(file.Name, job.ExcludeFilePatterns ?? [])) counts.Excluded++;
                    else yield return file;
                }
            }
        }
    }

    private BackupRunSummary Summarize(BackupJob job, string runId, DateTimeOffset started, Counts counts,
        List<BackupFileResult> results, List<string> problems) => new(
        job.Name, runId, started, time.GetUtcNow(),
        results.Count(r => r.Status == BackupFileStatus.New), results.Count(r => r.Status == BackupFileStatus.Replaced),
        counts.Unchanged, results.Count(r => r.Status == BackupFileStatus.Differs), results.Count(r => r.Status == BackupFileStatus.Failed),
        counts.Keys, counts.Secrets, counts.Links, counts.Excluded, counts.Bytes, problems.ToArray())
    {
        SkippedPrivateFiles = counts.SkippedPrivateFiles.ToArray(),
        FileProblems = results.Where(r => r.Status is BackupFileStatus.Differs or BackupFileStatus.Failed)
            .Select(r => r.Status == BackupFileStatus.Differs
                ? $"{r.Source}: {r.Detail}"
                : $"{r.Source}: not copied ({r.Detail})").ToArray(),
    };

    private SafeFileHandle? OpenExisting(string destination, string target, PinnedDirectories parents)
    {
        var path = queue.ResolveDestination(target);
        try
        {
            parents.Pin(destination, Path.GetDirectoryName(path)!);
            // A directory opened as a file would otherwise be reported as access denied.
            var kind = File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint);
            if (kind == FileAttributes.Directory)
                throw new DestinationException("A folder uses this name at the destination.");

            // Sharing writes or deletes would allow the file to change during comparison.
            return NativeFile.OpenForComparison(path);
        }
        catch (FileNotFoundException) { return null; }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) // Sharing or lock violation
        {
            throw new DestinationException("destination busy", ex);
        }
    }

    private void WriteRecords(string destination, string name, BackupRunSummary summary, List<BackupFileResult> results)
    {
        var runs = Path.Combine(destination, BackupJob.RunsFolder);
        queue.ResolveDestination(Path.Combine(runs, name + "-summary.txt"));
        Directory.CreateDirectory(runs);
        using var folder = NativeFile.PinDirectory(runs);
        // Use a fresh name for two runs in one second. CreateNew also refuses a late collision.
        var stem = Path.Combine(runs, name);
        for (var number = 2; RecordExists(stem + "-summary.txt") || RecordExists(stem + "-files.tsv"); number++)
            stem = Path.Combine(runs, $"{name}-{number}");
        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"File Organizer backup: {summary.Job}")
            .AppendLine(CultureInfo.InvariantCulture, $"Run {summary.RunId}, {summary.StartedUtc:u} to {summary.FinishedUtc:u}")
            .AppendLine(CultureInfo.InvariantCulture, $"New {summary.New}, replaced {summary.Replaced} (older copies kept), unchanged {summary.Unchanged}, differs {summary.Differs}, failed {summary.Failed}")
            .AppendLine(CultureInfo.InvariantCulture, $"Bytes copied and checked by SHA-256: {summary.BytesCopied}")
            .AppendLine(CultureInfo.InvariantCulture, $"Skipped: {summary.SkippedKeys} key filename matches, {summary.SkippedSecrets} secret filename matches, {summary.SkippedLinks} links, {summary.SkippedExcluded} excluded")
            .AppendLine(CultureInfo.InvariantCulture, $"Exit code {summary.ExitCode}");
        foreach (var path in summary.SkippedPrivateFiles) text.AppendLine("SKIPPED (private filename): " + path);
        foreach (var problem in summary.Problems) text.AppendLine("PROBLEM: " + problem);
        foreach (var result in results.Where(r => r.Status is BackupFileStatus.Differs or BackupFileStatus.Failed))
            text.AppendLine(CultureInfo.InvariantCulture, $"{result.Status.ToString().ToUpperInvariant()}: {result.Destination} ({result.Detail})");
        var files = new StringBuilder("Status\tBytes\tSHA256\tPath\n");
        foreach (var result in results)
            files.Append(CultureInfo.InvariantCulture, $"{result.Status}\t{result.Bytes}\t{result.Sha256}\t{result.Destination}\n");
        WriteDurably(stem + "-files.tsv", files.ToString());
        WriteDurably(stem + "-summary.txt", text.ToString());
    }

    private bool RecordExists(string path)
    {
        var resolved = queue.ResolveDestination(path);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(resolved); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A backup record is a link.");
        return true;
    }

    private static void WriteDurably(string path, string content)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(content));
        stream.Flush(flushToDisk: true);
    }

    private static string Sha256(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed class DestinationException(string message, Exception? inner = null) : IOException(message, inner);

    private static string Short(Exception ex) => ex switch
    {
        DestinationException => ex.Message,
        UnauthorizedAccessException => "access denied",
        ArgumentException => "invalid transfer path",
        FileNotFoundException or DirectoryNotFoundException => "not found",
        _ => "read or write error",
    };

    private sealed class Counts
    {
        public List<string> SkippedPrivateFiles { get; } = [];
        public int Unchanged, Keys, Secrets, Links, Excluded;
        public long Bytes;

        public bool SkipPrivateFile(FileInfo file, string sourceName, string root)
        {
            if (BackupJob.Matches(file.Name, BackupJob.SecretFilePatterns)) Secrets++;
            else if (BackupJob.Matches(file.Name, BackupJob.KeyFilePatterns)) Keys++;
            else return false;

            SkippedPrivateFiles.Add(Path.Combine(sourceName, Path.GetRelativePath(root, file.FullName)));
            return true;
        }
    }
}
