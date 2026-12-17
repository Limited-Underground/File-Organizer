using System.Globalization;
using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using FileOrganizer.Persistence;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>
/// Backup jobs registered to a drive: recognised by volume serial under any letter, and started when the
/// drive is plugged in. Every drive here is simulated by a test folder; no real drive is touched.
/// </summary>
public sealed class BackupDriveTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly BackupDrive UsbDrive = new("1A2B3C4D", "LU-BACKUP-1", "LimitedUnderground");

    private static BackupJob Job(string name, BackupDrive? drive) =>
        new BackupJob(name, [new("Work", @"C:\Work")], @"F:\LimitedUnderground") { Drive = drive };

    [Theory]
    [InlineData("1A2B3C4D", "LU-BACKUP-1", "Backup", true)]
    [InlineData("1a2b3c4d", "", "", true)]
    [InlineData("1A2B3C4", "x", "", false)]
    [InlineData("1A2B3C4G", "x", "", false)]
    [InlineData("1A2B3C4D", "x", @"C:\Backup", false)]
    [InlineData("1A2B3C4D", "x", @"..\Backup", false)]
    [InlineData("1A2B3C4D", "x", "a:b", false)]
    public void ARegisteredDriveMustBeWellFormed(string serial, string label, string folder, bool valid)
    {
        var drive = new BackupDrive(serial, label, folder);
        if (valid) drive.Validate();
        else Assert.Throws<ArgumentException>(drive.Validate);
    }

    [Fact]
    public void AJobOnItsDriveBacksUpToTheFolderOnThatDriveWhateverTheLetter()
    {
        Assert.Equal(@"G:\LimitedUnderground", Job("USB", UsbDrive).OnDrive(@"G:\").Destination);
        Assert.Equal(@"F:\LimitedUnderground", Job("USB", null).OnDrive(@"G:\").Destination);
        Assert.Equal("1A2B-3C4D", UsbDrive.DisplaySerial);
    }

    [Fact]
    public async Task ARegisteredDriveIsSavedAndLoadedWithTheJobAndItsDisplayFormIsNotSaved()
    {
        var paths = new AppDataPaths(Path.Combine(new TestWorkspace().Root, "profile"));
        var store = new JsonBackupJobStore(paths);
        await store.SaveAsync([Job("USB", UsbDrive), Job("Plain", null)], CancellationToken.None);

        var text = File.ReadAllText(Path.Combine(paths.DataDirectory, "backup-jobs.json"));
        var loaded = await new JsonBackupJobStore(paths).LoadAsync(CancellationToken.None);

        Assert.DoesNotContain("DisplaySerial", text, StringComparison.Ordinal);
        Assert.Equal(1, text.Split("\"Drive\"").Length - 1);
        Assert.Equal(UsbDrive, loaded.Single(j => j.Name == "USB").Drive);
        Assert.Null(loaded.Single(j => j.Name == "Plain").Drive);
    }

    [Fact]
    public void TheDriveOfABackupFolderIsTheLongestMatchingRoot()
    {
        MountedVolume[] volumes = [new(@"C:\", "11111111", "OS"), new(@"C:\Mounts\Usb\", "22222222", "USB"), new(@"F:\", "33333333", "")];

        Assert.Equal("22222222", MountedVolumes.Containing(volumes, @"C:\Mounts\Usb\Backup")?.Serial);
        Assert.Equal("33333333", MountedVolumes.Containing(volumes, @"f:\")?.Serial);
        Assert.Null(MountedVolumes.Containing(volumes, @"Q:\Backup"));
        Assert.Equal(new BackupDrive("22222222", "USB", "Backup"), MountedVolumes.DriveFor(volumes[1], @"C:\Mounts\Usb\Backup"));
        Assert.Equal(new BackupDrive("33333333", "", ""), MountedVolumes.DriveFor(volumes[2], @"F:\"));
    }

    [Fact]
    public void TheDraftKeepsARegistrationOnlyWhileTheBackupFolderStaysTheSame()
    {
        var saved = Job("USB", UsbDrive);
        var draft = BackupJobDraft.From(saved);
        Assert.True(draft.StartWhenPluggedIn);

        Assert.Equal(UsbDrive, draft.ToJob(saved).Drive);
        Assert.Null((draft with { Destination = @"G:\Elsewhere" }).ToJob(saved).Drive);
        Assert.Null((draft with { StartWhenPluggedIn = false }).ToJob(saved).Drive);
    }

    [Fact]
    public async Task SavingRegistersThePluggedInDriveAndAsksForItWhenItIsMissing()
    {
        var volumes = new FakeVolumes();
        var store = new MemoryJobs();
        await using var model = new BackupsViewModel(store, new FakeRunner(), volumes);
        await model.LoadAsync();
        var draft = new BackupJobDraft("USB", [@"C:\Work"], @"F:\LimitedUnderground", StartWhenPluggedIn: true);

        Assert.False(await model.SaveAsync(draft, null));
        Assert.Contains("Plug in and unlock the backup drive", model.Message, StringComparison.Ordinal);
        Assert.Empty(store.Jobs);

        volumes.Plug(new(@"F:\", "1A2B3C4D", "LU-BACKUP-1"));
        Assert.True(await model.SaveAsync(draft, null));
        Assert.Equal(UsbDrive, Assert.Single(store.Jobs).Drive);

        volumes.Unplug("1A2B3C4D");
        Assert.True(await model.SaveAsync(BackupJobDraft.From(store.Jobs[0]) with { KeepOlderCopies = false }, "USB"));
        Assert.Equal(UsbDrive, Assert.Single(store.Jobs).Drive);
    }

    [Fact]
    public async Task APluggedInDriveStartsItsJobOnceAndAgainAfterBeingPluggedInAgain()
    {
        var volumes = new FakeVolumes(new MountedVolume(@"C:\", "11111111", "OS"));
        var events = new List<string>();
        await using var model = new BackupsViewModel(new MemoryJobs(Job("USB", UsbDrive), Job("Other", new("99999999", "", ""))), new FakeRunner(events), volumes);
        await using var watcher = new BackupDriveWatcher(model, volumes);
        var messages = new List<string>();
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.Message)) messages.Add(model.Message); };

        Assert.False(await watcher.CheckAsync(CancellationToken.None));
        volumes.Plug(new(@"G:\", "1A2B3C4D", "LU-BACKUP-1"));
        Assert.True(await watcher.CheckAsync(CancellationToken.None).WaitAsync(Deadline));
        Assert.Contains(messages, m => m.StartsWith("Backup drive \"LU-BACKUP-1\" plugged in: backing up USB.", StringComparison.Ordinal));
        Assert.False(await watcher.CheckAsync(CancellationToken.None).WaitAsync(Deadline));

        volumes.Unplug("1A2B3C4D");
        Assert.False(await watcher.CheckAsync(CancellationToken.None));
        volumes.Plug(new(@"H:\", "1A2B3C4D", "LU-BACKUP-1"));
        Assert.True(await watcher.CheckAsync(CancellationToken.None).WaitAsync(Deadline));

        Assert.Equal(["run USB", "run USB"], events);
    }

    [Fact]
    public async Task ADriveAlreadyInWhenTheAppStartsDoesNotStartABackup()
    {
        var volumes = new FakeVolumes(new MountedVolume(@"G:\", "1A2B3C4D", "LU-BACKUP-1"));
        var events = new List<string>();
        await using var model = new BackupsViewModel(new MemoryJobs(Job("USB", UsbDrive)), new FakeRunner(events), volumes);
        await using var watcher = new BackupDriveWatcher(model, volumes);

        Assert.False(await watcher.CheckAsync(CancellationToken.None));
        Assert.False(await watcher.CheckAsync(CancellationToken.None));
        Assert.Empty(events);
    }

    [Fact]
    public async Task AJobWaitsWhileAnotherBackupRunsAndIsDroppedIfItsDriveIsRemovedFirst()
    {
        var volumes = new FakeVolumes();
        var events = new List<string>();
        var release = new TaskCompletionSource<BackupRunSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner(events) { Wait = release.Task };
        var manual = new BackupJob("Manual", [new("Work", @"C:\Work")], @"D:\Backup");
        await using var model = new BackupsViewModel(new MemoryJobs(manual, Job("USB", UsbDrive)), runner, volumes);
        await using var watcher = new BackupDriveWatcher(model, volumes);
        Assert.False(await watcher.CheckAsync(CancellationToken.None));

        model.Select(model.Jobs.Single(j => j.Name == "Manual"));
        var running = model.RunSelectedAsync();
        volumes.Plug(new(@"G:\", "1A2B3C4D", "LU-BACKUP-1"));
        Assert.False(await watcher.CheckAsync(CancellationToken.None));
        release.SetResult(Summary());
        await running.WaitAsync(Deadline);
        Assert.True(await watcher.CheckAsync(CancellationToken.None).WaitAsync(Deadline));
        Assert.Equal(["run Manual", "run USB"], events);

        volumes.Unplug("1A2B3C4D");
        await watcher.CheckAsync(CancellationToken.None);
        var blocker = new TaskCompletionSource<BackupRunSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Wait = blocker.Task;
        var second = model.RunSelectedAsync();
        volumes.Plug(new(@"G:\", "1A2B3C4D", "LU-BACKUP-1"));
        Assert.False(await watcher.CheckAsync(CancellationToken.None));
        volumes.Unplug("1A2B3C4D");
        Assert.False(await watcher.CheckAsync(CancellationToken.None));
        blocker.SetResult(Summary());
        await second.WaitAsync(Deadline);
        Assert.False(await watcher.CheckAsync(CancellationToken.None));
        Assert.Equal(["run Manual", "run USB", "run Manual"], events);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ARealRunFindsTheRegisteredDriveUnderANewLetterOrSaysItIsMissing()
    {
        var root = new TestWorkspace().Root;
        var paths = new AppDataPaths(Path.Combine(root, "profile"));
        using var lease = ProfileLease.Acquire(paths);
        await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
        var work = Directory.CreateDirectory(Path.Combine(root, "Work")).FullName;
        File.WriteAllText(Path.Combine(work, "notes.txt"), "hello");
        var driveRoot = Directory.CreateDirectory(Path.Combine(root, "simulated-drive")).FullName + Path.DirectorySeparatorChar;
        var job = new BackupJob("USB", [new("Work", work)], @"Q:\LimitedUnderground") { Drive = UsbDrive };
        var volumes = new FakeVolumes();
        var service = new QueueBackupRunService(paths, volumes);

        var missing = await service.RunAsync(job, new Recorder(), CancellationToken.None).WaitAsync(Deadline);
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("\"LU-BACKUP-1\" (1A2B-3C4D) is not plugged in, or not unlocked yet", Assert.Single(missing.Problems), StringComparison.Ordinal);

        Directory.CreateDirectory(Path.Combine(driveRoot, "LimitedUnderground"));
        volumes.Plug(new(driveRoot, "1A2B3C4D", "LU-BACKUP-1"));
        var summary = await service.RunAsync(job, new Recorder(), CancellationToken.None).WaitAsync(Deadline);

        Assert.Equal(0, summary.ExitCode);
        Assert.Equal(Path.Combine(driveRoot, "LimitedUnderground"), summary.Destination);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(driveRoot, "LimitedUnderground", "Work", "notes.txt")));
        Assert.Contains(Path.Combine(driveRoot, "LimitedUnderground", "Runs"),
            BackupReport.From(summary, summary.Destination!, CultureInfo.InvariantCulture).Lines[^1], StringComparison.Ordinal);
    }

    private static BackupRunSummary Summary() =>
        new("USB", "20261216-090000", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []);

    private sealed class FakeVolumes(params MountedVolume[] initial) : IVolumeSource
    {
        private readonly List<MountedVolume> volumes = [.. initial];
        public IReadOnlyList<MountedVolume> Current() { lock (volumes) return [.. volumes]; }
        public void Plug(MountedVolume volume) { lock (volumes) volumes.Add(volume); }
        public void Unplug(string serial) { lock (volumes) volumes.RemoveAll(v => v.Serial == serial); }
    }

    private sealed class MemoryJobs(params BackupJob[] jobs) : IBackupJobStore
    {
        public List<BackupJob> Jobs { get; } = [.. jobs];
        public Task<IReadOnlyList<BackupJob>> LoadAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<BackupJob>>(Jobs.ToArray());

        public Task SaveAsync(IReadOnlyList<BackupJob> updated, CancellationToken token)
        {
            Jobs.Clear();
            Jobs.AddRange(updated);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRunner(List<string>? events = null) : IBackupRunService
    {
        public Task<BackupRunSummary>? Wait { get; set; }

        public Task<BackupRunSummary> RunAsync(BackupJob job, IProgress<BackupRunProgress> progress, CancellationToken token)
        {
            if (events is not null) lock (events) events.Add("run " + job.Name);
            var wait = Wait;
            Wait = null;
            return wait ?? Task.FromResult(Summary());
        }
    }

    private sealed class Recorder : IProgress<BackupRunProgress>
    {
        public void Report(BackupRunProgress value) { }
    }
}
