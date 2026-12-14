using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Persistence;
using Xunit;

namespace FileOrganizer.Tests;

[SupportedOSPlatform("windows")]
public sealed class ReplacementJournalTests
{
    [Fact]
    public async Task FailedPromoteIntentCommitNeverDisplacesTheOriginal()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var source = t.Source("report.bin", 12000);
        var destination = t.Dest("report.bin");
        byte[] original = [0, 255, 17, 9, 0, 1];
        File.WriteAllBytes(destination, original);

        var commitAttempted = false;
        var displaced = false;
        t.Files.Fault = (point, _) =>
        {
            if (point == "after-displace") displaced = true;
        };
        var journal = new SqliteOperationJournal(t.Paths, beforeCommit: entry =>
        {
            if (entry is not { Kind: OperationRecordKind.Intent, Boundary: OperationBoundary.Promote }) return;
            commitAttempted = true;
            Assert.Equal(original, File.ReadAllBytes(destination));
            throw new IOException("Simulated journal failure before commit.");
        });
        var queue = new TransferQueue(new SqliteTransferQueueStore(t.Paths), journal, t.Files);
        await queue.LoadAsync();
        var item = await queue.AddAsync(new(source, destination, OperationMode.Copy, ConflictChoice.Replace));

        await queue.RunAsync();

        Assert.True(commitAttempted);
        Assert.False(displaced);
        await t.RestartAsync();
        var failed = t.Item(item.Id);
        Assert.Equal(TransferState.Failed, failed.State);
        var history = await new SqliteOperationJournal(t.Paths).ReadAsync(failed.OperationId!.Value, default);
        Assert.Equal(failed.Plan, history[0].Plan);
        Assert.Equal(OperationRecordKind.Result, history[^1].Kind);
        Assert.Equal(OperationBoundary.WriteAndFlush, history[^1].Boundary);
        Assert.DoesNotContain(history, entry => entry.Boundary == OperationBoundary.Promote);
        Assert.False(File.Exists(failed.Plan!.Replacement!.RetentionKey));
        Assert.Equal(original, File.ReadAllBytes(destination));
    }
}
