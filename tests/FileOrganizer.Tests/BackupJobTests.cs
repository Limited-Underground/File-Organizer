using System.Runtime.Versioning;
using System.Security.Cryptography;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>
/// FO-019: backup jobs on the FO-008 queue, checked against the rules of the reference scripts
/// D:\LimitedUnderground\Backup-To-USB.ps1 (keep older copies) and Backup-To-OneDrive.ps1 (add-only).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BackupJobTests
{
    [Fact]
    public async Task FirstRunCopiesAndChecksEverythingExceptKeysSecretsLinksAndExclusions()
    {
        using var t = await Harness.StartAsync();
        t.Write("Projects", "readme.md", "hello");
        t.Write("Projects", @"app\src\main.cs", "code");
        t.Write("Projects", @"app\bin\Debug\app.dll", "build output");
        t.Write("Projects", @"app\.git\HEAD", "ref");
        t.Write("Projects", @"keys\release.key.pem", "never read");
        t.Write("Projects", @"site\.env", "secret");
        t.Write("Projects", @"site\.env.local", "secret");
        t.Write("Projects", @"tmp\scratch.txt", "top-level exclusion");
        t.Write("Notes", @"deep\a\b\c\note.txt", new string('x', 20_000));
        TransferQueueTests.MakeJunction(Path.Combine(t.Folder("Projects"), "link"), t.Folder("Notes"));

        var summary = await t.RunAsync(t.Job());

        Assert.Equal(0, summary.ExitCode);
        Assert.Equal(3, summary.New);
        Assert.Equal(1, summary.SkippedKeys);
        Assert.Equal(2, summary.SkippedSecrets);
        Assert.Equal(1, summary.SkippedLinks);
        Assert.Equal(3, summary.SkippedExcluded); // bin, .git, top-level tmp
        Assert.Equal(t.Hash(t.Folder("Projects"), "readme.md"), t.Hash(t.Destination, @"Projects\readme.md"));
        Assert.Equal(t.Hash(t.Folder("Notes"), @"deep\a\b\c\note.txt"), t.Hash(t.Destination, @"Notes\deep\a\b\c\note.txt"));
        Assert.False(File.Exists(Path.Combine(t.Destination, @"Projects\keys\release.key.pem")));
        Assert.False(Directory.Exists(Path.Combine(t.Destination, @"Projects\app\bin")));
        Assert.False(Directory.Exists(Path.Combine(t.Destination, @"Projects\link")));
        var runs = Directory.GetFiles(Path.Combine(t.Destination, "Runs"));
        Assert.Contains(runs, f => f.EndsWith("-Nightly-summary.txt", StringComparison.Ordinal));
        var tsv = File.ReadAllLines(Assert.Single(runs, f => f.EndsWith("-files.tsv", StringComparison.Ordinal)));
        Assert.Equal("Status\tBytes\tSHA256\tPath", tsv[0]);
        Assert.Equal(4, tsv.Length);
        Assert.All(tsv.Skip(1), line => Assert.Matches("^New\t\\d+\t[0-9A-F]{64}\t", line));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(t.Folder("Projects"), "readme.md")),
            File.GetLastWriteTimeUtc(Path.Combine(t.Destination, @"Projects\readme.md")));
    }

    [Fact]
    public async Task ASecondRunLeavesUnchangedCopiesAloneAndNeverRemovesFilesDeletedAtTheSource()
    {
        using var t = await Harness.StartAsync();
        t.Write("Projects", "a.txt", "one");
        t.Write("Projects", "b.txt", "two");
        await t.RunAsync(t.Job());
        File.Delete(Path.Combine(t.Folder("Projects"), "b.txt"));
        t.Clock.Advance(TimeSpan.FromMinutes(1));

        var second = await t.RunAsync(t.Job());

        Assert.Equal(0, second.ExitCode);
        Assert.Equal(0, second.New + second.Replaced);
        Assert.Equal(1, second.Unchanged);
        Assert.Equal("two", File.ReadAllText(Path.Combine(t.Destination, @"Projects\b.txt")));
    }

    [Fact]
    public async Task AChangedFileReplacesTheCopyAndTheOlderCopyIsKept()
    {
        using var t = await Harness.StartAsync();
        t.Write("Projects", "plan.md", "version one");
        await t.RunAsync(t.Job());
        t.Write("Projects", "plan.md", "version two, longer");
        t.Clock.Advance(TimeSpan.FromMinutes(1));

        var summary = await t.RunAsync(t.Job());

        Assert.Equal(0, summary.ExitCode);
        Assert.Equal(1, summary.Replaced);
        Assert.Equal("version two, longer", File.ReadAllText(Path.Combine(t.Destination, @"Projects\plan.md")));
        var older = Directory.GetFiles(Path.Combine(t.Destination, LocalFileScope.DefaultRetentionFolder), "plan.md", SearchOption.AllDirectories);
        Assert.Equal("version one", File.ReadAllText(Assert.Single(older)));
    }

    [Fact]
    public async Task AddOnlyJobsReportAChangedFileAndNeverOverwriteIt()
    {
        using var t = await Harness.StartAsync();
        t.Write("Projects", "ledger.csv", "1,2,3");
        await t.RunAsync(t.Job(BackupChangedFile.ReportOnly));
        t.Write("Projects", "ledger.csv", "9,9,9");
        File.SetLastWriteTimeUtc(Path.Combine(t.Folder("Projects"), "ledger.csv"),
            File.GetLastWriteTimeUtc(Path.Combine(t.Destination, @"Projects\ledger.csv")));
        t.Clock.Advance(TimeSpan.FromMinutes(1));

        var summary = await t.RunAsync(t.Job(BackupChangedFile.ReportOnly));

        Assert.Equal(1, summary.ExitCode);
        Assert.Equal(1, summary.Differs);
        Assert.Equal(0, summary.Unchanged);
        Assert.Equal("1,2,3", File.ReadAllText(Path.Combine(t.Destination, @"Projects\ledger.csv")));
        var text = File.ReadAllText(Directory.GetFiles(Path.Combine(t.Destination, "Runs"), $"{summary.RunId}-*-summary.txt").Single());
        Assert.Contains("DIFFERS", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADamagedCopyWithTheSameSizeAndTimeIsAlwaysReplaced(bool verifyAll)
    {
        using var t = await Harness.StartAsync();
        t.Write("Projects", "photo.raw", "ABCDEFGH");
        await t.RunAsync(t.Job());
        var copy = Path.Combine(t.Destination, @"Projects\photo.raw");
        var stamp = File.GetLastWriteTimeUtc(copy);
        File.WriteAllText(copy, "ABCDEFGX");
        File.SetLastWriteTimeUtc(copy, stamp);
        t.Clock.Advance(TimeSpan.FromMinutes(1));

        var checkedRun = await t.RunAsync(t.Job(), verifyAll);

        Assert.Equal(0, checkedRun.ExitCode);
        Assert.Equal(0, checkedRun.Unchanged);
        Assert.Equal(1, checkedRun.Replaced);
        Assert.Equal("ABCDEFGH", File.ReadAllText(copy));
        var retained = Directory.GetFiles(Path.Combine(t.Destination, LocalFileScope.DefaultRetentionFolder),
            "photo.raw", SearchOption.AllDirectories);
        Assert.Equal("ABCDEFGX", File.ReadAllText(Assert.Single(retained)));
    }

    [Fact]
    public async Task AnUnreadableCopyWithMatchingMetadataFailsVerification()
    {
        using var t = await Harness.StartAsync();
        t.Write("Projects", "photo.raw", "ABCDEFGH");
        await t.RunAsync(t.Job());
        var copy = Path.Combine(t.Destination, @"Projects\photo.raw");
        using var held = File.Open(copy, FileMode.Open, FileAccess.Read, FileShare.None);

        var summary = await t.RunAsync(t.Job());

        Assert.Equal(1, summary.ExitCode);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(0, summary.Unchanged + summary.Replaced);
    }

    [Fact]
    public async Task AMissingDestinationStopsTheRunWithoutTouchingAnything()
    {
        using var t = await Harness.StartAsync();
        t.Write("Projects", "a.txt", "one");
        var job = t.Job() with { Destination = Path.Combine(t.Destination, "unplugged-drive") };

        var summary = await t.RunAsync(job);

        Assert.Equal(1, summary.ExitCode);
        Assert.Contains("Destination not available", Assert.Single(summary.Problems));
        Assert.Empty(t.Queue.Items);
    }

    [Fact]
    public async Task JobsAreSavedAtomicallyAndADamagedFileFallsBackToTheEarlierCopy()
    {
        using var t = await Harness.StartAsync();
        var store = new JsonBackupJobStore(t.Paths);
        Assert.Empty(await store.LoadAsync(default));
        var first = t.Job() with { Schedule = new(BackupFrequency.Weekly, new TimeOnly(2, 30), DayOfWeek.Sunday) };
        await store.SaveAsync([first], default);
        await store.SaveAsync([first, t.Job() with { Name = "Second" }], default);
        Assert.Equal(new[] { "Nightly", "Second" }, (await store.LoadAsync(default)).Select(j => j.Name));

        File.WriteAllText(Path.Combine(t.Paths.DataDirectory, "backup-jobs.json"), "{ damaged");
        var recovered = await store.LoadAsync(default);
        Assert.Equal("Nightly", Assert.Single(recovered).Name);
        Assert.Equal(DayOfWeek.Sunday, recovered[0].Schedule!.Day);

        File.WriteAllText(Path.Combine(t.Paths.DataDirectory, "backup-jobs.json.bak"), "also damaged");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(default));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync([first, first], default));
    }

    [Theory]
    [InlineData(@"C:\Data\Projects", @"C:\Data")]            // a source inside the destination
    [InlineData(@"C:\Data", @"C:\Data\Backup")]              // the destination inside a source
    [InlineData(@"C:\Data", @"c:\data")]                     // the same folder, different letter case
    [InlineData(@"C:\Data\Projects", @"c:\DATA")]            // a source inside the destination, different case
    [InlineData(@"c:\data", @"C:\DATA\backup")]              // the destination inside a source, different case
    [InlineData(@"C:\Data\", @"C:\Data")]                    // a trailing separator
    [InlineData(@"C:\Data\..\Data\Projects", @"C:\Data")]   // a path with ..
    [InlineData(@"F:\Photos", @"F:\")]                      // a folder on the drive used as the whole destination
    public void ASourceAndTheDestinationMayNotOverlapInEitherDirectionOrCase(string source, string destination)
    {
        var job = new BackupJob("Nightly", [new("Projects", source)], destination);

        var error = Assert.Throws<ArgumentException>(job.Validate);
        Assert.Equal("Projects and the destination overlap.", error.Message);
    }

    [Theory]
    [InlineData(@"C:\Data", @"C:\Database")]
    [InlineData(@"C:\Database", @"C:\Data")]
    [InlineData(@"C:\Data\Projects", @"D:\Data\Projects")]
    [InlineData(@"C:\Photos", @"F:\")]                      // a whole backup drive as the destination
    public void FoldersThatOnlyShareANamePrefixDoNotOverlap(string source, string destination) =>
        new BackupJob("Nightly", [new("Projects", source)], destination).Validate();

    [Fact]
    public void JobValidationRefusesOverlapsReservedNamesAndBadSchedules()
    {
        var job = new BackupJob("Nightly", [new("Projects", @"C:\Data\Projects")], @"F:\Backup");
        job.Validate();
        Assert.Throws<ArgumentException>(() => (job with { Destination = @"C:\Data\Projects\copy" }).Validate());
        Assert.Throws<ArgumentException>(() => (job with { Destination = @"C:\Data" }).Validate());
        Assert.Throws<ArgumentException>(() => (job with { Sources = [new("Runs", @"C:\Data\Runs")] }).Validate());
        Assert.Throws<ArgumentException>(() => (job with { Sources = [new("A", @"C:\A"), new("a", @"C:\B")] }).Validate());
        Assert.Throws<ArgumentException>(() => (job with { Name = "bad/name" }).Validate());
        Assert.Throws<ArgumentException>(() => (job with { ExcludeFolderNames = [@"a\b"] }).Validate());
        Assert.Throws<ArgumentException>(() => (job with { Schedule = new(BackupFrequency.Weekly, new TimeOnly(3, 0)) }).Validate());
        Assert.Throws<ArgumentException>(() => (job with { Destination = "relative" }).Validate());
    }

    [Fact]
    public void NextRunFollowsTheScheduleInLocalTime()
    {
        var job = new BackupJob("Nightly", [new("P", @"C:\P")], @"F:\B");
        var monday = new DateTime(2026, 11, 30, 10, 0, 0); // a Monday
        Assert.Null(job.NextRun(monday));
        Assert.Equal(new DateTime(2026, 12, 1, 2, 30, 0),
            (job with { Schedule = new(BackupFrequency.Daily, new TimeOnly(2, 30)) }).NextRun(monday));
        Assert.Equal(new DateTime(2026, 11, 30, 22, 0, 0),
            (job with { Schedule = new(BackupFrequency.Daily, new TimeOnly(22, 0)) }).NextRun(monday));
        Assert.Equal(new DateTime(2026, 12, 6, 3, 0, 0),
            (job with { Schedule = new(BackupFrequency.Weekly, new TimeOnly(3, 0), DayOfWeek.Sunday) }).NextRun(monday));
        Assert.Equal(new DateTime(2026, 12, 7, 9, 0, 0),
            (job with { Schedule = new(BackupFrequency.Weekly, new TimeOnly(9, 0), DayOfWeek.Monday) }).NextRun(monday));
    }

    private sealed class Harness : IDisposable
    {
        private readonly TransferQueueTests.Harness inner;

        private Harness(TransferQueueTests.Harness inner, string root, TransferQueueTests.ManualClock clock)
        {
            this.inner = inner;
            Root = root;
            Clock = clock;
            Destination = inner.DestinationRoot;
        }

        public string Root { get; }
        public string Destination { get; }
        public TransferQueueTests.ManualClock Clock { get; }
        public AppDataPaths Paths => inner.Paths;
        public TransferQueue Queue => inner.Queue;

        public static async Task<Harness> StartAsync()
        {
            var root = new TestWorkspace().Root;
            Directory.CreateDirectory(Path.Combine(root, "source", "Projects"));
            Directory.CreateDirectory(Path.Combine(root, "source", "Notes"));
            var clock = new TransferQueueTests.ManualClock();
            var inner = await TransferQueueTests.Harness.OpenAsync(root, clock);
            return new Harness(inner, root, clock);
        }

        public string Folder(string name) => Path.Combine(inner.SourceRoot, name);

        public void Write(string source, string relative, string content)
        {
            var path = Path.Combine(Folder(source), relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public string Hash(string root, string relative) =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, relative))));

        public BackupJob Job(BackupChangedFile onChanged = BackupChangedFile.KeepOldVersion) => new(
            "Nightly",
            [new("Projects", Folder("Projects"), ["tmp"]), new("Notes", Folder("Notes"))],
            Destination, onChanged, ExcludeFolderNames: [".git", "bin", "obj"]);

        public Task<BackupRunSummary> RunAsync(BackupJob job, bool verifyAll = false) =>
            new BackupRunner(Queue, Clock).RunAsync(job, verifyAll);

        public void Dispose() => inner.Dispose();
    }
}
