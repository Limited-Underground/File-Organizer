using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using FileOrganizer.Persistence;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>D-311 step 1: the Backups page's job editing, run handling, report wording and real runs.</summary>
public sealed class BackupsPageTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    [Fact]
    public void DraftNamesEachSourceAfterItsFolderAndKeepsThemUnique()
    {
        var job = new BackupJobDraft("USB backup", [@"C:\Work\Photos", @"D:\Old\Photos", @"D:\Runs", @"E:\my.notes (2024)"], @"F:\Backup").ToJob();
        Assert.Equal(["Photos", "Photos 2", "Runs folder", "my-notes -2024-"], job.Sources.Select(s => s.Name));
        Assert.Equal(BackupChangedFile.KeepOldVersion, job.OnChanged);
        Assert.Equal(BackupJobDraft.BuildOutputFolders, job.ExcludeFolderNames);
        Assert.False(job.IncludePrivateFiles);
    }

    [Fact]
    public void DraftKeepsSettingsThePageDoesNotShow()
    {
        var saved = new BackupJob("Nightly", [new("Code", @"C:\Code", ["tmp"])], @"F:\Backup", BackupChangedFile.KeepOldVersion,
            ["only-this"], ["*.iso"], new BackupSchedule(BackupFrequency.Daily, new TimeOnly(2, 0))) { IncludePrivateFiles = true };
        var edited = (BackupJobDraft.From(saved) with { Folders = [@"C:\Code", @"C:\Notes"], KeepOlderCopies = false }).ToJob(saved);

        Assert.Equal("Code", edited.Sources[0].Name);
        Assert.Equal(["tmp"], edited.Sources[0].ExcludeTopFolders);
        Assert.Equal("Notes", edited.Sources[1].Name);
        Assert.Equal(["only-this"], edited.ExcludeFolderNames);
        Assert.Equal(["*.iso"], edited.ExcludeFilePatterns);
        Assert.Equal(BackupFrequency.Daily, edited.Schedule?.Frequency);
        Assert.True(edited.IncludePrivateFiles);
        Assert.Equal(BackupChangedFile.ReportOnly, edited.OnChanged);
        Assert.Null((BackupJobDraft.From(saved) with { SkipBuildOutput = false }).ToJob(saved).ExcludeFolderNames);
    }

    [Theory]
    [InlineData("", @"C:\A", @"F:\B", "short name")]
    [InlineData("Job", "", @"F:\B", "at least one folder")]
    [InlineData("Job", @"C:\A", "", "destination folder needs a full path")]
    [InlineData("Job", @"C:\A", @"C:\A\Backup", "overlap")]
    public void DraftExplainsWhatIsMissing(string name, string folder, string destination, string expected)
    {
        var error = Assert.Throws<ArgumentException>(() => new BackupJobDraft(name, [folder], destination).ToJob());
        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReportForACleanRunSaysEverythingIsBackedUp()
    {
        var report = BackupReport.From(Summary(newFiles: 3, replaced: 1, unchanged: 40, bytes: 5_400_000, keys: 1, secrets: 1, links: 1, excluded: 3),
            @"F:\Backup", Invariant);

        Assert.False(report.HasProblems);
        Assert.Contains("Every file is backed up and checked", report.Headline, StringComparison.Ordinal);
        Assert.Equal("Copied: 4 files (5.1 MB), each checked against the original. 1 changed file replaced an older copy, which is kept.", report.Lines[0]);
        Assert.Equal("Already backed up and unchanged: 40 files.", report.Lines[1]);
        Assert.Equal("Skipped: 2 private files (keys or passwords), 1 link (not followed), 3 excluded folders or files.", report.Lines[2]);
        Assert.Equal(@"The full record of this run is in F:\Backup\Runs.", report.Lines[^1]);
        Assert.Empty(report.Problems);
    }

    [Fact]
    public void ReportListsEveryKindOfProblemAndCapsTheList()
    {
        var fileProblems = Enumerable.Range(1, 60).Select(i => $@"C:\A\file{i}.txt: not copied (access denied)").ToArray();
        var report = BackupReport.From(Summary(failed: 60, problems: ["Source Photos not found: C:\\Photos"]) with { FileProblems = fileProblems },
            @"F:\Backup", Invariant);

        Assert.True(report.HasProblems);
        Assert.Contains("with 61 problems", report.Headline, StringComparison.Ordinal);
        Assert.Equal("Copied: nothing new to copy.", report.Lines[0]);
        Assert.Contains("Not copied: 60 files.", report.Lines);
        Assert.Equal("Source Photos not found: C:\\Photos", report.Problems[0]);
        Assert.Equal(BackupReport.MaximumProblemsShown + 1, report.Problems.Count);
        Assert.Equal("…and 11 more in the full record.", report.Problems[^1]);
    }

    [Theory]
    [InlineData(0, "0 bytes")]
    [InlineData(1, "1 byte")]
    [InlineData(1023, "1,023 bytes")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(250L * 1024 * 1024, "250 MB")]
    [InlineData(3L * 1024 * 1024 * 1024, "3.0 GB")]
    public void SizesAreShownInPlainUnits(long bytes, string expected) => Assert.Equal(expected, BackupReport.Size(bytes, Invariant));

    [Fact]
    public async Task SavingANewJobStoresItAndSelectsIt()
    {
        var store = new MemoryStore();
        await using var model = new BackupsViewModel(store, new FakeRunner());
        await model.LoadAsync();
        Assert.Contains("No backup jobs yet", model.Message, StringComparison.Ordinal);

        Assert.True(await model.SaveAsync(new BackupJobDraft("USB", [@"C:\Work"], @"F:\Backup"), null));

        Assert.Equal("USB", Assert.Single(store.Jobs).Name);
        Assert.Equal("USB", model.SelectedJob?.Name);
        Assert.True(model.CanRun);
    }

    [Fact]
    public async Task ADuplicateOrInvalidJobIsNotSavedAndSaysWhy()
    {
        var store = new MemoryStore(Job("USB"));
        await using var model = new BackupsViewModel(store, new FakeRunner());
        await model.LoadAsync();

        Assert.False(await model.SaveAsync(new BackupJobDraft("usb", [@"C:\Other"], @"G:\Backup"), null));
        Assert.Contains("already called usb", model.Message, StringComparison.Ordinal);
        Assert.False(await model.SaveAsync(new BackupJobDraft("Second", [], @"G:\Backup"), null));
        Assert.Contains("Add at least one folder", model.Message, StringComparison.Ordinal);
        Assert.True(model.MessageIsProblem);
        Assert.Single(store.Jobs);
    }

    [Fact]
    public async Task RenamingAJobReplacesItAndDeletingLeavesBackedUpFilesAlone()
    {
        var store = new MemoryStore(Job("USB"), Job("Cloud"));
        await using var model = new BackupsViewModel(store, new FakeRunner());
        await model.LoadAsync();

        Assert.True(await model.SaveAsync(new BackupJobDraft("USB drive", [@"C:\Work"], @"F:\Backup"), "USB"));
        Assert.Equal(["Cloud", "USB drive"], store.Jobs.Select(j => j.Name).Order());
        Assert.True(await model.DeleteAsync("Cloud"));
        Assert.Equal("USB drive", Assert.Single(store.Jobs).Name);
        Assert.Contains("Files already backed up were not touched", model.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADamagedJobListIsReportedNotTreatedAsEmpty()
    {
        await using var model = new BackupsViewModel(new MemoryStore { LoadFailure = new InvalidDataException() }, new FakeRunner());
        await model.LoadAsync();

        Assert.False(model.IsLoaded);
        Assert.False(model.CanEdit);
        Assert.True(model.MessageIsProblem);
        Assert.Contains("could not be read", model.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunNowShowsTheReportAndBlocksEditingWhileRunning()
    {
        var release = new TaskCompletionSource<BackupRunSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner { Run = (_, _, _) => release.Task };
        await using var model = new BackupsViewModel(new MemoryStore(Job("USB")), runner);
        await model.LoadAsync();

        var run = model.RunSelectedAsync();
        Assert.True(model.IsRunning);
        Assert.False(model.CanRun);
        Assert.False(model.CanEdit);
        Assert.False(await model.SaveAsync(new BackupJobDraft("Other", [@"C:\A"], @"F:\B"), null));
        release.SetResult(Summary(newFiles: 2, bytes: 10));
        await run.WaitAsync(Deadline);

        Assert.False(model.IsRunning);
        Assert.True(model.CanRun);
        Assert.NotNull(model.Report);
        Assert.False(model.Report!.HasProblems);
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task StopEndsTheRunAndSaysCopiedFilesAreKept()
    {
        var runner = new FakeRunner { Run = async (_, _, token) => { await Task.Delay(Timeout.Infinite, token); return Summary(); } };
        await using var model = new BackupsViewModel(new MemoryStore(Job("USB")), runner);
        await model.LoadAsync();

        var run = model.RunSelectedAsync();
        model.Stop();
        await run.WaitAsync(Deadline);

        Assert.False(model.IsRunning);
        Assert.Null(model.Report);
        Assert.Contains("Backup stopped. Files already copied are kept", model.Message, StringComparison.Ordinal);
        Assert.False(model.MessageIsProblem);
    }

    [Fact]
    public async Task AnUnexpectedFailureIsShownOnThePage()
    {
        var runner = new FakeRunner { Run = (_, _, _) => throw new NotSupportedException("PRIVATE DETAIL") };
        await using var model = new BackupsViewModel(new MemoryStore(Job("USB")), runner);
        await model.LoadAsync();

        await model.RunSelectedAsync().WaitAsync(Deadline);

        Assert.True(model.MessageIsProblem);
        Assert.Contains("The backup stopped because of a problem", model.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", model.Message, StringComparison.Ordinal);
        Assert.False(model.IsRunning);
    }

    [Fact]
    public async Task ClosingStopsARunningBackupAndWaitsForIt()
    {
        var stopped = false;
        var runner = new FakeRunner
        {
            Run = async (_, _, token) =>
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { await Task.Delay(50, CancellationToken.None); stopped = true; }
                return Summary();
            },
        };
        var model = new BackupsViewModel(new MemoryStore(Job("USB")), runner);
        await model.LoadAsync();
        _ = model.RunSelectedAsync();

        await model.DisposeAsync().AsTask().WaitAsync(Deadline);

        Assert.True(stopped);
        Assert.False(model.IsRunning);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ARealRunCopiesChecksAndReportsProgress()
    {
        var root = new TestWorkspace().Root;
        var paths = new AppDataPaths(Path.Combine(root, "profile"));
        using var lease = ProfileLease.Acquire(paths);
        await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
        var photos = Directory.CreateDirectory(Path.Combine(root, "Photos")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        File.WriteAllText(Path.Combine(photos, "a.jpg"), "one");
        Directory.CreateDirectory(Path.Combine(photos, "trip"));
        File.WriteAllText(Path.Combine(photos, "trip", "b.jpg"), "two");
        Directory.CreateDirectory(Path.Combine(photos, "bin"));
        File.WriteAllText(Path.Combine(photos, "bin", "skip.dll"), "build output");
        var job = new BackupJobDraft("Pictures", [photos], destination).ToJob();
        var updates = new List<BackupRunProgress>();
        var progress = new Recorder(updates);
        var service = new QueueBackupRunService(paths);

        var first = await service.RunAsync(job, progress, CancellationToken.None).WaitAsync(Deadline);
        var second = await service.RunAsync(job, progress, CancellationToken.None).WaitAsync(Deadline);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(2, first.New);
        Assert.Equal(1, first.SkippedExcluded);
        Assert.Equal("two", File.ReadAllText(Path.Combine(destination, "Photos", "trip", "b.jpg")));
        Assert.False(File.Exists(Path.Combine(destination, "Photos", "bin", "skip.dll")));
        Assert.Equal(2, second.Unchanged);
        Assert.Equal(0, second.New);
        lock (updates)
        {
            Assert.Contains(updates, u => u.FilesToCopy == 2 && u.FilesDone == 2);
            Assert.All(updates, u => Assert.InRange(u.FilesDone, 0, u.FilesToCopy));
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task AMissingBackupDriveOrFolderIsAPlainProblemNotACrash()
    {
        var root = new TestWorkspace().Root;
        var paths = new AppDataPaths(Path.Combine(root, "profile"));
        using var lease = ProfileLease.Acquire(paths);
        await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
        var photos = Directory.CreateDirectory(Path.Combine(root, "Photos")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        File.WriteAllText(Path.Combine(photos, "a.jpg"), "one");
        var service = new QueueBackupRunService(paths);

        var noDrive = await service.RunAsync(new BackupJobDraft("Pictures", [photos], Path.Combine(root, "Unplugged")).ToJob(),
            new Recorder([]), CancellationToken.None).WaitAsync(Deadline);
        var noSource = await service.RunAsync(new BackupJobDraft("Pictures", [photos, Path.Combine(root, "Gone")], destination).ToJob(),
            new Recorder([]), CancellationToken.None).WaitAsync(Deadline);

        Assert.Equal(1, noDrive.ExitCode);
        Assert.Contains("plug it in and unlock it", Assert.Single(noDrive.Problems), StringComparison.Ordinal);
        Assert.Equal(1, noSource.New);
        Assert.Contains(noSource.Problems, p => p.Contains("Gone not found", StringComparison.Ordinal));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task KeepingOlderCopiesLeavesEachReplacedVersionRecoverableByteForByte()
    {
        var root = new TestWorkspace().Root;
        var paths = new AppDataPaths(Path.Combine(root, "profile"));
        using var lease = ProfileLease.Acquire(paths);
        await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
        var photos = Directory.CreateDirectory(Path.Combine(root, "Photos")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        var file = Path.Combine(photos, "portrait.raw");
        byte[] Version(int seed, int length)
        {
            var bytes = new byte[length];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }
        var first = Version(1, 300_000);
        var second = Version(2, 280_000);
        var third = Version(3, 310_000);
        var job = new BackupJobDraft("Pictures", [photos], destination).ToJob();
        Assert.Equal(BackupChangedFile.KeepOldVersion, job.OnChanged);
        var service = new QueueBackupRunService(paths);

        File.WriteAllBytes(file, first);
        await service.RunAsync(job, new Recorder([]), CancellationToken.None).WaitAsync(Deadline);
        File.WriteAllBytes(file, second);
        var replacedOnce = await service.RunAsync(job, new Recorder([]), CancellationToken.None).WaitAsync(Deadline);
        File.WriteAllBytes(file, third);
        var replacedTwice = await service.RunAsync(job, new Recorder([]), CancellationToken.None).WaitAsync(Deadline);

        Assert.Equal((0, 1), (replacedOnce.ExitCode, replacedOnce.Replaced));
        Assert.Equal((0, 1), (replacedTwice.ExitCode, replacedTwice.Replaced));
        Assert.Equal(SHA256.HashData(third), SHA256.HashData(File.ReadAllBytes(Path.Combine(destination, "Photos", "portrait.raw"))));
        var kept = Directory.GetFiles(Path.Combine(destination, ".file-organizer-retained"), "portrait.raw", SearchOption.AllDirectories)
            .Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).Order().ToArray();
        Assert.Equal(new[] { Convert.ToHexString(SHA256.HashData(first)), Convert.ToHexString(SHA256.HashData(second)) }.Order(), kept);
        Assert.Contains("replaced an older copy, which is kept", BackupReport.From(replacedTwice, destination, Invariant).Lines[0], StringComparison.Ordinal);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task AFileLeftAloneByAnAddOnlyJobIsNamedInTheReport()
    {
        var root = new TestWorkspace().Root;
        var paths = new AppDataPaths(Path.Combine(root, "profile"));
        using var lease = ProfileLease.Acquire(paths);
        await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
        var notes = Directory.CreateDirectory(Path.Combine(root, "Notes")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        var file = Path.Combine(notes, "plan.txt");
        File.WriteAllText(file, "version one");
        var job = new BackupJobDraft("Notes", [notes], destination, KeepOlderCopies: false).ToJob();
        var service = new QueueBackupRunService(paths);
        await service.RunAsync(job, new Recorder([]), CancellationToken.None).WaitAsync(Deadline);
        File.WriteAllText(file, "version two");

        var summary = await service.RunAsync(job, new Recorder([]), CancellationToken.None).WaitAsync(Deadline);
        var report = BackupReport.From(summary, destination, Invariant);

        Assert.Equal(1, summary.Differs);
        Assert.Equal("version one", File.ReadAllText(Path.Combine(destination, "Notes", "plan.txt")));
        Assert.Contains(report.Problems, p => p.StartsWith(file + ":", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.StartsWith("Left alone: 1 file", StringComparison.Ordinal));
    }

    private static BackupJob Job(string name) => new(name, [new("Work", @"C:\Work")], @"F:\Backup");

    private static BackupRunSummary Summary(int newFiles = 0, int replaced = 0, int unchanged = 0, int differs = 0, int failed = 0,
        long bytes = 0, int keys = 0, int secrets = 0, int links = 0, int excluded = 0, string[]? problems = null) =>
        new("USB", "20261216-120000", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, newFiles, replaced, unchanged, differs, failed,
            keys, secrets, links, excluded, bytes, problems ?? []);

    private sealed class MemoryStore(params BackupJob[] jobs) : IBackupJobStore
    {
        public List<BackupJob> Jobs { get; } = [.. jobs];
        public Exception? LoadFailure { get; init; }

        public Task<IReadOnlyList<BackupJob>> LoadAsync(CancellationToken token) =>
            LoadFailure is null ? Task.FromResult<IReadOnlyList<BackupJob>>(Jobs.ToArray()) : Task.FromException<IReadOnlyList<BackupJob>>(LoadFailure);

        public Task SaveAsync(IReadOnlyList<BackupJob> jobs, CancellationToken token)
        {
            Jobs.Clear();
            Jobs.AddRange(jobs);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRunner : IBackupRunService
    {
        public Func<BackupJob, IProgress<BackupRunProgress>, CancellationToken, Task<BackupRunSummary>> Run { get; init; } =
            (_, _, _) => Task.FromResult(Summary());
        public int Calls { get; private set; }

        public Task<BackupRunSummary> RunAsync(BackupJob job, IProgress<BackupRunProgress> progress, CancellationToken token)
        {
            Calls++;
            return Run(job, progress, token);
        }
    }

    /// <summary>Records progress synchronously, unlike Progress&lt;T&gt;, so the test sees every update.</summary>
    private sealed class Recorder(List<BackupRunProgress> updates) : IProgress<BackupRunProgress>
    {
        public void Report(BackupRunProgress value) { lock (updates) updates.Add(value); }
    }
}
