using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;
using Xunit;

namespace FileOrganizer.Tests;

[SupportedOSPlatform("windows")]
public sealed class ReplacementTests
{
    private static readonly byte[] Original = [0, 255, 20, 0, 99, 1];

    [Theory]
    [InlineData("before-planning")]
    [InlineData("partial-created")]
    public async Task MissingSourceCannotHideTheOriginal(string when)
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (source, destination, id) = await PrepareAsync(t);
        if (when == "before-planning") File.Move(source, source + ".away");
        t.Files.Fault = (point, _) =>
        {
            if (point == when) File.Move(source, source + ".away");
        };

        await t.Queue.RunAsync();

        Assert.True(File.Exists(source + ".away"));
        Assert.Equal(Original, File.ReadAllBytes(destination));
        Assert.False(Directory.Exists(Path.Combine(t.DestinationRoot, LocalFileScope.DefaultRetentionFolder)));
        Assert.Equal(when == "before-planning" ? TransferState.Failed : TransferState.NeedsAttention, t.Item(id).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationOrFailureBetweenRenamesRestoresTheExactOriginal(bool cancel)
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (_, destination, id) = await PrepareAsync(t);
        t.Files.Fault = (point, _) =>
        {
            if (point != "after-displace") return;
            Assert.False(File.Exists(destination));
            if (!cancel) throw new IOException("Interrupted promotion");
            t.Queue.CancelAsync(id).GetAwaiter().GetResult();
        };

        await t.Queue.RunAsync();

        var item = t.Item(id);
        Assert.Equal(cancel ? TransferState.Cancelled : TransferState.Failed, item.State);
        Assert.Equal(Original, File.ReadAllBytes(destination));
        Assert.Contains("transfer.original_at:" + destination, item.Detail);
        Assert.False(File.Exists(item.Plan!.Replacement!.RetentionKey));
        Assert.True(File.Exists(t.Files.PartialKey(item.OperationId!.Value, destination)));
    }

    [Fact]
    public async Task RetryAfterFailureBetweenRenamesCompletesAndRetainsTheRestoredOriginal()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (source, destination, id) = await PrepareAsync(t);
        var replacement = File.ReadAllBytes(source);
        var interrupted = false;
        t.Files.Fault = (point, _) =>
        {
            if (point != "after-displace") return;
            interrupted = true;
            Assert.False(File.Exists(destination));
            throw new IOException("Interrupted promotion");
        };

        await t.Queue.RunAsync();

        Assert.True(interrupted);
        var failed = t.Item(id);
        Assert.Equal(TransferState.Failed, failed.State);
        Assert.False(failed.RecoveryPending);
        Assert.Equal(Original, File.ReadAllBytes(destination));
        var retained = failed.Plan!.Replacement!.RetentionKey;
        var partial = t.Files.PartialKey(failed.OperationId!.Value, destination);
        Assert.False(File.Exists(retained));
        Assert.Equal(replacement, File.ReadAllBytes(partial));

        t.Files.Fault = null;
        await t.Queue.RetryAsync(id);
        await t.Queue.RunAsync();

        var completed = t.Item(id);
        Assert.Equal(TransferState.Completed, completed.State);
        Assert.Equal(failed.OperationId, completed.OperationId);
        Assert.Equal(replacement, File.ReadAllBytes(destination));
        Assert.Equal(Original, File.ReadAllBytes(retained));
        Assert.False(File.Exists(partial));
    }

    [Fact]
    public async Task CancellationOnAnotherThreadWaitsForApplyToExitBeforeRestoring()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (_, destination, id) = await PrepareAsync(t);
        var displaced = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(20);
        t.Files.Fault = (point, _) =>
        {
            if (point != "after-displace") return;
            displaced.SetResult(Environment.CurrentManagedThreadId);
            if (!resume.Wait(timeout)) throw new TimeoutException("Cancellation never released promotion.");
        };

        var run = t.Queue.RunAsync();
        try
        {
            var worker = await displaced.Task.WaitAsync(timeout);
            Assert.NotEqual(worker, Environment.CurrentManagedThreadId);
            await t.Queue.CancelAsync(id).WaitAsync(timeout);
            // Apply is still between the two renames. Only the worker may restore the original.
            Assert.Equal(TransferState.Running, t.Item(id).State);
            Assert.False(File.Exists(destination));
            Assert.Equal(Original, File.ReadAllBytes(t.Item(id).Plan!.Replacement!.RetentionKey));
        }
        finally
        {
            resume.Set();
            await run.WaitAsync(timeout);
        }

        var cancelled = t.Item(id);
        Assert.Equal(TransferState.Cancelled, cancelled.State);
        Assert.False(cancelled.RecoveryPending);
        Assert.Contains("transfer.original_at:" + destination, cancelled.Detail);
        Assert.Equal(Original, File.ReadAllBytes(destination));
        Assert.False(File.Exists(cancelled.Plan!.Replacement!.RetentionKey));
        Assert.Equal(cancelled, Assert.Single(await new SqliteTransferQueueStore(t.Paths).LoadAsync(default)));
    }

    [Fact]
    public async Task MissingRetainedOriginalReportsBothPathsAndAllowsExplicitRetry()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (source, destination, id) = await PrepareAsync(t);
        t.Files.Fault = (point, _) =>
        {
            if (point == "after-displace") throw new SimulatedExit();
        };
        await Assert.ThrowsAsync<SimulatedExit>(() => t.Queue.RunAsync());
        var retained = t.Item(id).Plan!.Replacement!.RetentionKey;
        File.Move(retained, retained + ".away");

        await t.RestartAsync();
        var interrupted = t.Item(id);
        Assert.Equal(TransferState.NeedsAttention, interrupted.State);
        Assert.False(interrupted.RecoveryPending);
        Assert.Contains("transfer.original_missing:" + retained, interrupted.Detail);
        Assert.Contains(destination, interrupted.Detail);
        Assert.False(File.Exists(destination));
        Assert.Equal(Original, File.ReadAllBytes(retained + ".away"));

        await t.Queue.RetryAsync(id);
        await t.Queue.RunAsync();
        Assert.Equal(TransferState.Completed, t.Item(id).State);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(destination));
    }

    [Fact]
    public async Task RestartRecoversFromDurableIntentEvenWhenTheSourceHasGone()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (source, destination, id) = await PrepareAsync(t);
        t.Files.Fault = (point, _) =>
        {
            if (point == "after-displace") throw new SimulatedExit();
        };

        await Assert.ThrowsAsync<SimulatedExit>(() => t.Queue.RunAsync());

        var running = Assert.Single(await new SqliteTransferQueueStore(t.Paths).LoadAsync(default));
        var history = await new SqliteOperationJournal(t.Paths).ReadAsync(running.OperationId!.Value, default);
        var plan = history[0].Plan!;
        Assert.Equal(source, plan.SourceKey);
        Assert.Equal(destination, plan.DestinationKey);
        Assert.Equal(OperationRecordKind.Intent, history[^1].Kind);
        Assert.Equal(OperationBoundary.Promote, history[^1].Boundary);
        Assert.Equal(plan.Replacement!.Original, history[^1].Observation!.Destination);
        Assert.Equal(Original, File.ReadAllBytes(plan.Replacement.RetentionKey));
        Assert.False(File.Exists(destination));
        File.Move(source, source + ".away");

        await t.RestartAsync();
        Assert.Equal(Original, File.ReadAllBytes(destination));
        Assert.False(File.Exists(plan.Replacement.RetentionKey));
        await t.Queue.RunAsync();
        await t.RestartAsync();
        Assert.Equal(TransferState.NeedsAttention, t.Item(id).State);
        Assert.Contains(destination, t.Item(id).Detail);
        Assert.Equal(Original, File.ReadAllBytes(destination));
    }

    [Fact]
    public async Task RecoveryRetriesALockedOriginalOnTheNextLoad()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (_, destination, id) = await PrepareAsync(t);
        FileStream? held = null;
        t.Files.Fault = (point, _) =>
        {
            if (point != "after-displace") return;
            held = File.Open(t.Item(id).Plan!.Replacement!.RetentionKey, FileMode.Open, FileAccess.Read, FileShare.None);
            throw new IOException("Interrupted promotion");
        };
        try
        {
            await t.Queue.RunAsync();
            Assert.True(t.Item(id).RecoveryPending);
            Assert.Contains(t.Item(id).Plan!.Replacement!.RetentionKey, t.Item(id).Detail);
        }
        finally { held?.Dispose(); }

        await t.RestartAsync();
        Assert.False(t.Item(id).RecoveryPending);
        Assert.Equal(Original, File.ReadAllBytes(destination));
    }

    [Fact]
    public async Task RestartAfterPromotionKeepsTheVerifiedCopyAndReportsTheOriginal()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (source, destination, id) = await PrepareAsync(t);
        t.Files.Fault = (point, _) =>
        {
            if (point == "after-promote") throw new SimulatedExit();
        };
        await Assert.ThrowsAsync<SimulatedExit>(() => t.Queue.RunAsync());
        await t.RestartAsync();
        await t.Queue.RunAsync();

        var item = t.Item(id);
        Assert.Equal(TransferState.Completed, item.State);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(destination));
        Assert.Equal(Original, File.ReadAllBytes(item.Plan!.Replacement!.RetentionKey));
        Assert.Contains(item.Plan.Replacement.RetentionKey, item.Detail);
    }

    [Fact]
    public async Task RecoveryDoesNotOverwriteANewArrivalAndReportsTheRetainedFile()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (_, destination, id) = await PrepareAsync(t);
        t.Files.Fault = (point, _) =>
        {
            if (point == "after-displace") File.WriteAllText(destination, "another file");
        };
        await t.Queue.RunAsync();

        var item = t.Item(id);
        Assert.Equal(TransferState.NeedsAttention, item.State);
        Assert.Equal("another file", File.ReadAllText(destination));
        Assert.Equal(Original, File.ReadAllBytes(item.Plan!.Replacement!.RetentionKey));
        Assert.Contains(item.Plan.Replacement.RetentionKey, item.Detail);
    }

    [Fact]
    public async Task AQueueOnOtherFoldersLeavesAnInterruptedReplaceUntouched()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var (_, destination, id) = await PrepareAsync(t);
        t.Files.Fault = (point, _) =>
        {
            if (point == "after-displace") throw new SimulatedExit();
        };
        await Assert.ThrowsAsync<SimulatedExit>(() => t.Queue.RunAsync());
        var interrupted = Assert.Single(await new SqliteTransferQueueStore(t.Paths).LoadAsync(default));
        Assert.Equal(TransferState.Running, interrupted.State);
        var retained = interrupted.Plan!.Replacement!.RetentionKey;

        // Another folder pair (as the Transfers page or a backup opens it) loads the same shared queue.
        var other = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(t.SourceRoot)!, "other")).FullName;
        var elsewhere = new TransferQueue(new SqliteTransferQueueStore(t.Paths), new SqliteOperationJournal(t.Paths),
            new LocalOperationFileSystem(new LocalFileScope([other])));
        await elsewhere.LoadAsync();
        Assert.Equal(interrupted, Assert.Single(await new SqliteTransferQueueStore(t.Paths).LoadAsync(default)));
        Assert.False(File.Exists(destination));
        Assert.Equal(Original, File.ReadAllBytes(retained));

        // Its own folders recover it as before.
        await t.RestartAsync();
        Assert.Equal(Original, File.ReadAllBytes(destination));
        Assert.Equal(TransferState.NeedsAttention, t.Item(id).State);
        Assert.False(t.Item(id).RecoveryPending);
    }

    [Fact]
    public void CoversOnlyPathsUnderTheRoots()
    {
        var root = Directory.CreateDirectory(Path.Combine(new TestWorkspace().Root, "root")).FullName;
        var files = new LocalOperationFileSystem(new LocalFileScope([root]));
        Assert.True(files.Covers(Path.Combine(root, "a.txt")));
        Assert.True(files.Covers(Path.Combine(root, LocalFileScope.DefaultRetentionFolder, "x", "a.txt")));
        Assert.False(files.Covers(root + "-sibling\\a.txt"));
        Assert.False(files.Covers(Path.Combine(Path.GetDirectoryName(root)!, "a.txt")));
    }

    private static async Task<(string Source, string Destination, Guid Id)> PrepareAsync(TransferQueueTests.Harness t)
    {
        var source = t.Source("report.bin", 12000);
        var destination = t.Dest("report.bin");
        File.WriteAllBytes(destination, Original);
        var item = await t.Queue.AddAsync(new(source, destination, OperationMode.Copy, ConflictChoice.Replace));
        return (source, destination, item.Id);
    }

    private sealed class SimulatedExit : Exception;
}
