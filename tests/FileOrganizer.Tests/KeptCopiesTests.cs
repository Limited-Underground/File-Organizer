using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>The Kept copies page lists kept older copies and puts one back without overwriting anything. All folders are generated test folders.</summary>
[SupportedOSPlatform("windows")]
public sealed class KeptCopiesTests
{
    [Fact]
    public async Task AMovedOriginalAndAReplacedCopyAreListedWithWhereTheyCameFrom()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var moved = t.Source("plan.md", 1200);
        var move = await t.Queue.AddAsync(new(moved, t.Dest("plan.md"), OperationMode.Move));
        var newer = t.Source("report.pdf", 3000);
        var taken = t.Dest("report.pdf");
        File.WriteAllText(taken, "older report");
        var replace = await t.Queue.AddAsync(new(newer, taken, OperationMode.Copy, ConflictChoice.Replace));
        await t.Queue.RunAsync();
        Assert.Equal(TransferState.Completed, t.Item(move.Id).State);
        Assert.Equal(TransferState.Completed, t.Item(replace.Id).State);

        var scan = await Scanner(t.Paths).ScanAsync(CancellationToken.None);

        Assert.Equal(2, scan.RetentionFolders);
        var original = Assert.Single(scan.Copies, c => c.Reason == KeptReason.Moved);
        Assert.Equal(("plan.md", moved, 1200L), (original.Name, original.OriginalPath, original.Bytes));
        Assert.Equal(Path.Combine(t.SourceRoot, LocalFileScope.DefaultRetentionFolder), original.RetentionFolder);
        var older = Assert.Single(scan.Copies, c => c.Reason == KeptReason.Replaced);
        Assert.Equal(("report.pdf", taken), (older.Name, older.OriginalPath));
        Assert.Equal("older report", File.ReadAllText(older.Path));
        Assert.Empty(scan.Problems);
    }

    [Fact]
    public async Task ABackupDestinationIsCheckedEvenWithoutTransferRecords()
    {
        var root = new TestWorkspace().Root;
        var paths = new AppDataPaths(Path.Combine(root, "profile"));
        await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
        var destination = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        var kept = Path.Combine(destination, ".file-organizer-retained", Guid.NewGuid().ToString("N"), "replaced", "notes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        File.WriteAllText(kept, "earlier notes");
        var jobs = new MemoryJobs(new BackupJob("USB", [new("Work", Path.Combine(root, "Work"))], destination));

        var scan = await new KeptCopyScanner(new SqliteTransferQueueStore(paths), jobs).ScanAsync(CancellationToken.None);

        var copy = Assert.Single(scan.Copies);
        Assert.Equal((KeptReason.Replaced, (string?)null, "notes.txt"), (copy.Reason, copy.OriginalPath, copy.Name));
        Assert.Contains("original location not recorded", KeptCopiesViewModel.Details(copy, CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListingChangesNothingAndNeverFollowsALink()
    {
        var root = new TestWorkspace().Root;
        var paths = new AppDataPaths(Path.Combine(root, "profile"));
        await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
        var destination = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        var retention = Directory.CreateDirectory(Path.Combine(destination, ".file-organizer-retained")).FullName;
        var real = Directory.CreateDirectory(Path.Combine(retention, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllText(Path.Combine(real, "kept.txt"), "kept");
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "Elsewhere")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "private.txt"), "not kept");
        TransferQueueTests.MakeJunction(Path.Combine(retention, Guid.NewGuid().ToString("N")), elsewhere);
        Directory.CreateDirectory(Path.Combine(retention, "not-an-id"));
        File.WriteAllText(Path.Combine(retention, "not-an-id", "ignored.txt"), "x");
        var before = Fingerprint(root);

        var scan = await new KeptCopyScanner(new SqliteTransferQueueStore(paths),
            new MemoryJobs(new BackupJob("USB", [new("Work", elsewhere)], destination))).ScanAsync(CancellationToken.None);

        Assert.Equal("kept.txt", Assert.Single(scan.Copies).Name);
        Assert.Equal(before, Fingerprint(root));
    }

    [Fact]
    public async Task ADamagedJobListIsReportedAndTheRecordsAreStillChecked()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var item = await t.Queue.AddAsync(new(t.Source("a.txt", 10), t.Dest("a.txt"), OperationMode.Move));
        await t.Queue.RunAsync();

        var scan = await new KeptCopyScanner(new SqliteTransferQueueStore(t.Paths), new MemoryJobs { Failure = new InvalidDataException() })
            .ScanAsync(CancellationToken.None);

        Assert.Equal("a.txt", Assert.Single(scan.Copies).Name);
        Assert.Contains("backup jobs could not be read", Assert.Single(scan.Problems), StringComparison.Ordinal);
        Assert.Equal(TransferState.Completed, t.Item(item.Id).State);
    }

    [Fact]
    public async Task ThePageSummarisesTheCopiesAndShowsProblemsWithoutDetails()
    {
        var copies = new[]
        {
            new KeptCopy(@"F:\Backup\.file-organizer-retained\a\replaced\x.txt", "x.txt", @"F:\Backup\.file-organizer-retained",
                KeptReason.Replaced, @"F:\Backup\Work\x.txt", new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc), 1536),
            new KeptCopy(@"C:\Work\.file-organizer-retained\b\y.txt", "y.txt", @"C:\Work\.file-organizer-retained",
                KeptReason.Moved, @"C:\Work\y.txt", new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc), 1024),
        };
        var model = new KeptCopiesViewModel(new FakeSource(new KeptCopyScan(copies, 2, false, [])));
        await model.RefreshAsync();
        Assert.Equal("2 kept copies, 2.5 KB in all, in 2 folders.", KeptCopiesViewModel.Describe(new(copies, 2, false, []), CultureInfo.InvariantCulture));
        Assert.Equal(2, model.Copies.Count);
        Assert.False(model.MessageIsProblem);
        Assert.StartsWith("Original of a move · from C:\\Work\\y.txt · kept ", KeptCopiesViewModel.Details(copies[1], CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.EndsWith(" · 1.0 KB", KeptCopiesViewModel.Details(copies[1], CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.StartsWith("No kept copies.", KeptCopiesViewModel.Describe(new([], 0, false, [])), StringComparison.Ordinal);

        var failing = new KeptCopiesViewModel(new FakeSource(null) { Failure = new IOException("PRIVATE PATH") });
        await failing.RefreshAsync();
        Assert.True(failing.MessageIsProblem);
        Assert.DoesNotContain("PRIVATE", failing.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was changed", failing.Message, StringComparison.Ordinal);
    }

    private static KeptCopyScanner Scanner(AppDataPaths paths) => new(new SqliteTransferQueueStore(paths), new MemoryJobs());

    private static string Fingerprint(string root)
    {
        var entries = new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Where(e => !e.FullName.Contains(Path.DirectorySeparatorChar + "profile" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.FullName + "|" + (e is FileInfo f ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.FullName))) : "dir"))
            .Order(StringComparer.Ordinal);
        return string.Join("\n", entries);
    }

    // ---- Put back (#48 part 2) ----

    /// <summary>Moves Left\&lt;relative&gt; to Right through the Files page, leaving a kept original, and lists it.</summary>
    private static async Task<(FilesTransferTests.Folders T, KeptCopy Kept, KeptCopyRestorer Restorer, FilesTransferLedger Ledger)> MovedAsync(string top, string relative)
    {
        var t = await FilesTransferTests.Folders.StartAsync();
        t.Write("Left", relative, "kept version");
        File.SetLastWriteTimeUtc(Path.Combine(t.Left, relative), Then);
        var ledger = new FilesTransferLedger(t.Paths);
        var files = new QueueFileTransferService(t.Paths, t.Lock, ledger);
        var moved = await files.RunAsync(new(OperationMode.Move, t.Left, [top], t.Right), new FilesTransferTests.Recorder([]), CancellationToken.None);
        Assert.Equal(1, moved.Done);
        var scan = await new KeptCopyScanner(new SqliteTransferQueueStore(t.Paths), new MemoryJobs()).ScanAsync(CancellationToken.None);
        var kept = Assert.Single(scan.Copies);
        Assert.Equal(Path.Combine(t.Left, relative), kept.OriginalPath);
        return (t, kept, new KeptCopyRestorer(files), ledger);
    }

    private static readonly DateTime Then = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    private static Task<FileTransferResult> Restore(KeptCopyRestorer restorer, KeptCopy kept) =>
        restorer.RestoreAsync(kept, new FilesTransferTests.Recorder([]), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task PutBackCopiesTheKeptCopyToWhereItCameFromAndKeepsIt()
    {
        var (t, kept, restorer, _) = await MovedAsync("plan.md", "plan.md");
        using var _ = t;

        var result = await Restore(restorer, kept);

        Assert.Equal((1, 0), (result.Done, result.Problems.Count));
        Assert.Equal("kept version", File.ReadAllText(Path.Combine(t.Left, "plan.md")));
        Assert.Equal(Then, File.GetLastWriteTimeUtc(Path.Combine(t.Left, "plan.md")));
        Assert.Equal("kept version", File.ReadAllText(kept.Path));
        Assert.Equal("kept version", File.ReadAllText(Path.Combine(t.Right, "plan.md")));
        Assert.Contains("still here", KeptCopiesViewModel.DescribeRestore(kept, result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PutBackNeverOverwritesAFileAlreadyThereAndWaitsOnTheTransfersPage()
    {
        var (t, kept, restorer, ledger) = await MovedAsync("plan.md", "plan.md");
        using var _ = t;
        t.Write("Left", "plan.md", "newer file");

        var result = await Restore(restorer, kept);

        Assert.Equal(["plan.md"], result.Conflicts);
        Assert.Equal("newer file", File.ReadAllText(Path.Combine(t.Left, "plan.md")));
        Assert.Equal("kept version", File.ReadAllText(kept.Path));
        var waiting = Assert.Single(await new QueueTransfersService(t.Paths, t.Lock, ledger).ListAsync(CancellationToken.None));
        Assert.Equal((TransferState.Conflict, t.Left), (waiting.State, waiting.ToFolder));
        Assert.Contains("Transfers page", KeptCopiesViewModel.DescribeRestore(kept, result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PutBackMakesAGoneFolderAgainButNeverThroughALink()
    {
        var (t, kept, restorer, _) = await MovedAsync("Trip", Path.Combine("Trip", "Day 1", "photo.jpg"));
        using var _ = t;
        Assert.False(Directory.Exists(Path.Combine(t.Left, "Trip"))); // A moved folder is removed once empty.

        var result = await Restore(restorer, kept);
        Assert.Equal(1, result.Done);
        Assert.Equal("kept version", File.ReadAllText(Path.Combine(t.Left, "Trip", "Day 1", "photo.jpg")));

        // Again, with the folder gone and a junction now where "Trip" was: nothing is made or copied outside.
        Directory.Delete(Path.Combine(t.Left, "Trip"), recursive: true);
        var outside = Directory.CreateDirectory(Path.Combine(t.Right, "..", "Outside")).FullName;
        TransferQueueTests.MakeJunction(Path.Combine(t.Left, "Trip"), outside);
        var refused = await Restore(restorer, kept);
        Assert.Equal(0, refused.Done);
        Assert.NotEmpty(refused.Problems);
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public async Task ACopyWithNoRecordedOriginCannotBePutBack()
    {
        var copy = new KeptCopy(@"C:\x\.file-organizer-retained\1\a.txt", "a.txt", @"C:\x\.file-organizer-retained", KeptReason.Moved, null, DateTime.UtcNow, 1);
        var model = new KeptCopiesViewModel(new FakeSource(null), new KeptCopyRestorer(new QueueFileTransferService(new AppDataPaths(@"C:\none"), new TransferLock())));
        Assert.False(model.CanRestore(copy));
        Assert.True(model.CanRestore(copy with { OriginalPath = @"C:\x\a.txt" }));
        Assert.False(new KeptCopiesViewModel(new FakeSource(null)).CanRestore(copy with { OriginalPath = @"C:\x\a.txt" }));
        var result = await new KeptCopyRestorer(new QueueFileTransferService(new AppDataPaths(@"C:\none"), new TransferLock())).RestoreAsync(copy, new FilesTransferTests.Recorder([]), CancellationToken.None);
        Assert.Equal(0, result.Done);
        Assert.Contains("not recorded", Assert.Single(result.Problems), StringComparison.Ordinal);
    }

    private sealed class MemoryJobs(params BackupJob[] jobs) : IBackupJobStore
    {
        public Exception? Failure { get; init; }
        public Task<IReadOnlyList<BackupJob>> LoadAsync(CancellationToken token) =>
            Failure is null ? Task.FromResult<IReadOnlyList<BackupJob>>(jobs) : Task.FromException<IReadOnlyList<BackupJob>>(Failure);
        public Task SaveAsync(IReadOnlyList<BackupJob> updated, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class FakeSource(KeptCopyScan? scan) : IKeptCopySource
    {
        public Exception? Failure { get; init; }
        public Task<KeptCopyScan> ScanAsync(CancellationToken token) =>
            Failure is null ? Task.FromResult(scan!) : Task.FromException<KeptCopyScan>(Failure);
    }
}
