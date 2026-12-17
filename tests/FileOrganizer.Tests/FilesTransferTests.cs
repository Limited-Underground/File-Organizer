using System.Globalization;
using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using FileOrganizer.Persistence;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>Copy and move on the Files page. Real transfers use generated, disposable test folders only.</summary>
public sealed class FilesTransferTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task CopyPutsCheckedCopiesInTheOtherFolderAndLeavesTheOriginals()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", "alpha");
        t.Write("Left", "b.bin", new string('b', 50_000));

        var result = await t.RunAsync(new(OperationMode.Copy, t.Left, ["a.txt", "b.bin"], t.Right));

        Assert.Equal((2, 0, 0), (result.Done, result.Conflicts.Count, result.Problems.Count));
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(t.Right, "a.txt")));
        Assert.Equal(new string('b', 50_000), File.ReadAllText(Path.Combine(t.Right, "b.bin")));
        Assert.True(File.Exists(Path.Combine(t.Left, "a.txt")));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task MoveKeepsTheOriginalInTheRetentionFolder()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "plan.md", "version one");

        var result = await t.RunAsync(new(OperationMode.Move, t.Left, ["plan.md"], t.Right));

        Assert.Equal(1, result.Done);
        Assert.Equal("version one", File.ReadAllText(Path.Combine(t.Right, "plan.md")));
        Assert.False(File.Exists(Path.Combine(t.Left, "plan.md")));
        var kept = Directory.GetFiles(Path.Combine(t.Left, ".file-organizer-retained"), "plan.md", SearchOption.AllDirectories);
        Assert.Equal("version one", File.ReadAllText(Assert.Single(kept)));
        Assert.Contains("originals are kept", FilesTransferViewModel.Describe(result), StringComparison.Ordinal);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task AnExistingNameIsNeverOverwrittenAndWaitsAsAConflict()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", "new");
        t.Write("Right", "a.txt", "keep me");

        var result = await t.RunAsync(new(OperationMode.Copy, t.Left, ["a.txt"], t.Right));

        Assert.Equal(0, result.Done);
        Assert.Equal(["a.txt"], result.Conflicts);
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(t.Right, "a.txt")));
        var stored = await new SqliteTransferQueueStore(t.Paths).LoadAsync(CancellationToken.None);
        Assert.Equal(TransferState.Conflict, Assert.Single(stored).State);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task FoldersAreSkippedAndMissingNamesAreReported()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", "alpha");
        t.Write("Left", @"Sub\inner.txt", "inner");

        var result = await t.RunAsync(new(OperationMode.Copy, t.Left, ["Sub", "gone.txt", "a.txt"], t.Right));

        Assert.Equal(1, result.Done);
        Assert.Equal(1, result.SkippedFolders);
        Assert.Equal(["gone.txt: no longer in this folder"], result.Problems);
        Assert.False(Directory.Exists(Path.Combine(t.Right, "Sub")));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task TheSameFolderOnBothSidesIsRefused()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", "alpha");

        var result = await t.RunAsync(new(OperationMode.Copy, t.Left, ["a.txt"], t.Left + Path.DirectorySeparatorChar));

        Assert.Equal(0, result.Done);
        Assert.Contains("same folder", Assert.Single(result.Problems), StringComparison.Ordinal);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task StopOnceTheFirstFileHasStartedTakesTheRestOutOfTheQueue()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", new string('a', 300_000));
        t.Write("Left", "b.txt", "bravo");
        using var stop = new CancellationTokenSource();

        var result = await t.RunAsync(new(OperationMode.Copy, t.Left, ["a.txt", "b.txt"], t.Right), stop.Token,
            update => { if (update.CurrentFile is not null) stop.Cancel(); });

        Assert.True(result.Stopped);
        Assert.False(File.Exists(Path.Combine(t.Right, "b.txt")));
        if (File.Exists(Path.Combine(t.Right, "a.txt")))
            Assert.Equal(new string('a', 300_000), File.ReadAllText(Path.Combine(t.Right, "a.txt")));
        var stored = await new SqliteTransferQueueStore(t.Paths).LoadAsync(CancellationToken.None);
        Assert.All(stored, item => Assert.Contains(item.State, new[] { TransferState.Completed, TransferState.Cancelled }));
        Assert.Contains(stored, item => item.State == TransferState.Cancelled);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task StopWhileWaitingForABackupIsAStopNotAProblem()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", "alpha");
        await t.Lock.Gate.WaitAsync();
        using var stop = new CancellationTokenSource();
        try
        {
            var copy = t.RunAsync(new(OperationMode.Copy, t.Left, ["a.txt"], t.Right), stop.Token);
            await Task.Delay(200);
            stop.Cancel();
            var result = await copy;
            Assert.True(result.Stopped);
            Assert.Empty(result.Problems);
            Assert.Empty(Directory.GetFiles(t.Right));
        }
        finally { t.Lock.Gate.Release(); }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ACopyWaitsWhileABackupHoldsTheTransferQueue()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", "alpha");
        await t.Lock.Gate.WaitAsync();
        var updates = new List<FileTransferProgress>();
        var copy = new QueueFileTransferService(t.Paths, t.Lock)
            .RunAsync(new(OperationMode.Copy, t.Left, ["a.txt"], t.Right), new Recorder(updates), CancellationToken.None);

        await Task.Delay(300);
        Assert.False(copy.IsCompleted);
        lock (updates) Assert.Contains(updates, u => u.Waiting);
        t.Lock.Gate.Release();

        Assert.Equal(1, (await copy.WaitAsync(Deadline)).Done);
    }

    [Fact]
    public async Task ThePageCopiesTheSelectionToTheOtherPaneAndReadsBothAgain()
    {
        var reads = new List<string>();
        var (left, right) = await PanesAsync(reads);
        var service = new FakeService(request => new(request.Mode, 1, ["b.txt"], [], 0));
        await using var model = new FilesTransferViewModel(service);

        Assert.False(model.CanTransfer(left, right));
        left.SetSelection(["a.txt", "b.txt"]);
        Assert.True(model.CanTransfer(left, right));
        reads.Clear();
        await model.TransferAsync(OperationMode.Copy, left, right).WaitAsync(Deadline);

        var request = Assert.Single(service.Requests);
        Assert.Equal((OperationMode.Copy, left.Location, right.Location), (request.Mode, request.SourceFolder, request.DestinationFolder));
        Assert.Equal(["a.txt", "b.txt"], request.Names);
        Assert.True(model.MessageIsProblem);
        Assert.Contains("Copied 1 file", model.Message, StringComparison.Ordinal);
        Assert.Equal(["b.txt: already exists in the other folder, so it was not copied."], model.Details);
        Assert.Equal([left.Location, right.Location], reads.Order());
        Assert.False(model.IsRunning);
    }

    [Fact]
    public async Task ThePageRefusesTheSameFolderAndOneTransferAtATime()
    {
        var (left, right) = await PanesAsync([]);
        await right.NavigateAsync(left.Location);
        left.SetSelection(["a.txt"]);
        var release = new TaskCompletionSource<FileTransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var model = new FilesTransferViewModel(new FakeService(_ => throw new InvalidOperationException()) { Wait = release.Task });
        Assert.False(model.CanTransfer(left, right));

        var (other, target) = await PanesAsync([]);
        other.SetSelection(["a.txt"]);
        var first = model.TransferAsync(OperationMode.Move, other, target);
        Assert.True(model.IsRunning);
        Assert.False(model.CanTransfer(other, target));
        release.SetResult(new(OperationMode.Move, 1, [], [], 0));
        await first.WaitAsync(Deadline);
        Assert.Contains("Moved 1 file", model.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopAndCloseEndATransferAndAFailureIsShownNotThrown()
    {
        var (left, right) = await PanesAsync([]);
        left.SetSelection(["a.txt"]);
        var service = new FakeService(_ => new(OperationMode.Copy, 0, [], [], 0)) { WaitForStop = true };
        var model = new FilesTransferViewModel(service);
        _ = model.TransferAsync(OperationMode.Copy, left, right);
        await model.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.True(service.SawStop);

        var failing = new FilesTransferViewModel(new FakeService(_ => throw new NotSupportedException("PRIVATE")));
        await failing.TransferAsync(OperationMode.Copy, left, right).WaitAsync(Deadline);
        Assert.True(failing.MessageIsProblem);
        Assert.DoesNotContain("PRIVATE", failing.Message, StringComparison.Ordinal);
        await failing.DisposeAsync();
    }

    [Fact]
    public void TheResultIsDescribedInPlainWords()
    {
        var text = FilesTransferViewModel.Describe(new(OperationMode.Copy, 3, ["x", "y"], ["z: access denied"], 1, Stopped: true));
        Assert.Equal("Copied 3 files, each checked against the original. Stopped before the rest. " +
            "2 files already exist in the other folder and were left alone; choosing what to do with them comes in a later version. " +
            "1 folder was skipped: only files can be copied for now. 1 file had a problem; see below.", text);
        Assert.Equal("No files were moved.", FilesTransferViewModel.Describe(new(OperationMode.Move, 0, [], [], 0)));
    }

    private static async Task<(PaneViewModel Left, PaneViewModel Right)> PanesAsync(List<string> reads)
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "files-transfer-model", Guid.NewGuid().ToString("N")));
        var state = new DualPaneState(Path.Combine(root, "left"), Path.Combine(root, "right"));
        Task<IReadOnlyList<PaneEntry>> Read(string path, CancellationToken _)
        {
            lock (reads) reads.Add(path);
            return Task.FromResult<IReadOnlyList<PaneEntry>>([new("a.txt", false, false, 5, null), new("b.txt", false, false, 7, null)]);
        }
        var left = new PaneViewModel(state.Left, Read);
        var right = new PaneViewModel(state.Right, Read);
        await left.NavigateAsync(left.Location);
        await right.NavigateAsync(right.Location);
        return (left, right);
    }

    private sealed class FakeService(Func<FileTransferRequest, FileTransferResult> result) : IFileTransferService
    {
        public List<FileTransferRequest> Requests { get; } = [];
        public Task<FileTransferResult>? Wait { get; init; }
        public bool WaitForStop { get; init; }
        public bool SawStop { get; private set; }

        public async Task<FileTransferResult> RunAsync(FileTransferRequest request, IProgress<FileTransferProgress> progress, CancellationToken token)
        {
            Requests.Add(request);
            if (WaitForStop)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { SawStop = true; }
                return result(request) with { Stopped = true };
            }
            if (Wait is not null) return await Wait;
            return result(request);
        }
    }

    private sealed class Recorder(List<FileTransferProgress> updates, Action<FileTransferProgress>? onProgress = null) : IProgress<FileTransferProgress>
    {
        public void Report(FileTransferProgress value)
        {
            lock (updates) updates.Add(value);
            onProgress?.Invoke(value);
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class Folders : IDisposable
    {
        private readonly ProfileLease lease;

        private Folders(string root, AppDataPaths paths, ProfileLease lease)
        {
            Left = Directory.CreateDirectory(Path.Combine(root, "Left")).FullName;
            Right = Directory.CreateDirectory(Path.Combine(root, "Right")).FullName;
            Paths = paths;
            this.lease = lease;
        }

        public string Left { get; }
        public string Right { get; }
        public AppDataPaths Paths { get; }
        public TransferLock Lock { get; } = new();

        public static async Task<Folders> StartAsync()
        {
            var root = new TestWorkspace().Root;
            var paths = new AppDataPaths(Path.Combine(root, "profile"));
            var lease = ProfileLease.Acquire(paths);
            try
            {
                await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
                return new Folders(root, paths, lease);
            }
            catch { lease.Dispose(); throw; }
        }

        public void Write(string side, string relative, string content)
        {
            var path = Path.Combine(side == "Left" ? Left : Right, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        public Task<FileTransferResult> RunAsync(FileTransferRequest request, CancellationToken token = default,
            Action<FileTransferProgress>? onProgress = null) =>
            new QueueFileTransferService(Paths, Lock).RunAsync(request, new Recorder([], onProgress), token).WaitAsync(Deadline);

        public void Dispose() => lease.Dispose();
    }
}
