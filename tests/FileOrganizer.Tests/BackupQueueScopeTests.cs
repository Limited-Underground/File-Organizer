using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using Xunit;

namespace FileOrganizer.Tests;

[SupportedOSPlatform("windows")]
public sealed class BackupQueueScopeTests
{
    [Fact]
    public async Task BackupCopiesItsFilesAndLeavesUnrelatedMovesAndReplacementsQueued()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var move = await t.Queue.AddAsync(new(t.Source("move.bin", 256), t.Dest("move.bin"), OperationMode.Move));
        var replace = await t.Queue.AddAsync(new(t.Source("replace.bin", 512), t.Dest("replace.bin"),
            OperationMode.Copy, ConflictChoice.Replace));
        File.WriteAllText(t.Dest("replace.bin"), "original");
        var job = CreateJob(t);
        var first = t.Source(Path.Combine("Docs", "first.bin"), 100);
        var second = t.Source(Path.Combine("Docs", "second.bin"), 200);

        var summary = await new BackupRunner(t.Queue).RunAsync(job);

        Assert.Equal(0, summary.ExitCode);
        Assert.Equal(2, summary.New);
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(t.Dest(Path.Combine("Docs", "first.bin"))));
        Assert.Equal(File.ReadAllBytes(second), File.ReadAllBytes(t.Dest(Path.Combine("Docs", "second.bin"))));
        await t.RestartAsync();
        Assert.Equal(move, t.Item(move.Id));
        Assert.Equal(replace, t.Item(replace.Id));
        Assert.True(File.Exists(move.Request.SourceKey));
        Assert.False(File.Exists(move.Request.DestinationKey));
        Assert.Equal("original", File.ReadAllText(replace.Request.DestinationKey));

        await t.Queue.RunAsync();
        Assert.Equal(TransferState.Completed, t.Item(move.Id).State);
        Assert.Equal(TransferState.Completed, t.Item(replace.Id).State);
    }

    [Fact]
    public async Task BackupDoesNotResumeAnUnrelatedInterruptedMove()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var move = await t.Queue.AddAsync(new(t.Source("move.bin", 16384), t.Dest("move.bin"), OperationMode.Move));
        t.Files.Fault = (point, _) =>
        {
            if (point == "chunk-written") throw new SimulatedStop();
        };
        await Assert.ThrowsAsync<SimulatedStop>(() => t.Queue.RunAsync());
        await t.RestartAsync();
        var interrupted = t.Item(move.Id);
        Assert.Equal(TransferState.Running, interrupted.State);
        var partial = t.Files.PartialKey(interrupted.OperationId!.Value, move.Request.DestinationKey);
        var before = File.ReadAllBytes(partial);
        var job = CreateJob(t);
        t.Source(Path.Combine("Docs", "backup.bin"), 123);

        var summary = await new BackupRunner(t.Queue).RunAsync(job);

        Assert.Equal(0, summary.ExitCode);
        Assert.Equal(1, summary.New);
        Assert.Equal(interrupted, t.Item(move.Id));
        Assert.Equal(before, File.ReadAllBytes(partial));
        Assert.True(File.Exists(move.Request.SourceKey));
        Assert.False(File.Exists(move.Request.DestinationKey));

        await t.Queue.RunAsync();
        Assert.Equal(TransferState.Completed, t.Item(move.Id).State);
    }

    [Fact]
    public async Task EmptyBackupAndEmptySelectionLeaveWaitingTransfersAlone()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var move = await t.Queue.AddAsync(new(t.Source("move.bin", 256), t.Dest("move.bin"), OperationMode.Move));

        var summary = await new BackupRunner(t.Queue).RunAsync(CreateJob(t));
        await t.Queue.RunItemsAsync([]);

        Assert.Equal(0, summary.ExitCode);
        Assert.Equal(0, summary.New);
        Assert.Equal(move, Assert.Single(t.Queue.Items));
        Assert.True(File.Exists(move.Request.SourceKey));
        Assert.False(File.Exists(move.Request.DestinationKey));
    }

    private static BackupJob CreateJob(TransferQueueTests.Harness t)
    {
        var folder = Directory.CreateDirectory(Path.Combine(t.SourceRoot, "Docs")).FullName;
        return new BackupJob("Nightly", [new("Docs", folder)], t.DestinationRoot);
    }

    private sealed class SimulatedStop : Exception;
}
