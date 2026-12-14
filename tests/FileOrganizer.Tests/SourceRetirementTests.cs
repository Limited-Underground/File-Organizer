using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;
using Xunit;

namespace FileOrganizer.Tests;

[SupportedOSPlatform("windows")]
public sealed class SourceRetirementTests
{
    [Theory]
    [InlineData("after-promote", false)]
    [InlineData("before-retain", false)]
    [InlineData("before-retain", true)]
    public async Task SaveAfterCopyKeepsTheNewSourceAndReportsTheChange(string checkpoint, bool replace)
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var source = t.Source("draft.bin", 8192);
        var destination = t.Dest("draft.bin");
        var original = File.ReadAllBytes(source);
        var updated = original.ToArray();
        updated[0] ^= 0xff;
        var timestamp = File.GetLastWriteTimeUtc(source);
        var item = await t.Queue.AddAsync(new(source, destination, OperationMode.Move));
        t.Files.Fault = (point, _) =>
        {
            if (point != checkpoint) return;
            if (replace) File.Move(source, source + ".previous");
            File.WriteAllBytes(source, updated);
            File.SetLastWriteTimeUtc(source, timestamp);
        };

        await t.Queue.RunAsync();
        var restarted = await t.RestartAsync();
        await restarted.RunAsync();

        var result = t.Item(item.Id);
        Assert.Equal(TransferState.NeedsAttention, result.State);
        Assert.Equal("transfer.source_changed_during_move", result.Detail);
        Assert.Equal("source changed during the move", result.DisplayDetail());
        Assert.Equal(updated, File.ReadAllBytes(source));
        Assert.Equal(original, File.ReadAllBytes(destination));
        var records = await new SqliteOperationJournal(t.Paths).ReadAsync(result.OperationId!.Value, default);
        Assert.Equal(OperationRecordKind.Blocked, records[^1].Kind);
        Assert.Null(records[^1].Observation!.RetainedSource);
    }

    [Theory]
    [InlineData("file")]
    [InlineData("parent")]
    [InlineData("timestamp")]
    public async Task SameBytesCannotAuthorizeADifferentFileParentOrWriteTime(string change)
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var folder = Directory.CreateDirectory(Path.Combine(t.SourceRoot, "drafts")).FullName;
        var source = t.Source(Path.Combine("drafts", "notes.bin"), 1024);
        var original = File.ReadAllBytes(source);
        var timestamp = File.GetLastWriteTimeUtc(source);
        var item = await t.Queue.AddAsync(new(source, t.Dest("notes.bin"), OperationMode.Move));
        t.Files.Fault = (point, _) =>
        {
            if (point != "before-retain") return;
            switch (change)
            {
                case "file":
                    File.Move(source, source + ".previous");
                    File.WriteAllBytes(source, original);
                    File.SetLastWriteTimeUtc(source, timestamp);
                    break;
                case "parent":
                    Directory.Move(folder, folder + ".previous");
                    Directory.CreateDirectory(folder);
                    File.Move(Path.Combine(folder + ".previous", "notes.bin"), source);
                    break;
                case "timestamp":
                    File.SetLastWriteTimeUtc(source, timestamp.AddMinutes(1));
                    break;
            }
        };

        await t.Queue.RunAsync();

        Assert.Equal(TransferState.NeedsAttention, t.Item(item.Id).State);
        Assert.Equal("transfer.source_changed_during_move", t.Item(item.Id).Detail);
        Assert.Equal("source changed during the move", t.Item(item.Id).DisplayDetail());
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(original, File.ReadAllBytes(t.Dest("notes.bin")));
    }

    [Fact]
    public async Task ChangedSourceDuringReplacePreservesAllThreeVersions()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var source = t.Source("draft.bin", 8192);
        var destination = t.Dest("draft.bin");
        var copied = File.ReadAllBytes(source);
        File.WriteAllText(destination, "previous destination");
        var item = await t.Queue.AddAsync(new(source, destination, OperationMode.Move, ConflictChoice.Replace));
        t.Files.Fault = (point, _) =>
        {
            if (point == "before-retain") File.WriteAllText(source, "newer source");
        };

        await t.Queue.RunAsync();
        await t.RestartAsync();

        var result = t.Item(item.Id);
        var retained = result.Plan!.Replacement!.RetentionKey;
        Assert.Equal(TransferState.NeedsAttention, result.State);
        Assert.False(result.RecoveryPending);
        Assert.StartsWith("transfer.source_changed_during_move", result.Detail);
        Assert.Contains("transfer.original_retained:" + retained, result.Detail);
        Assert.Equal("source changed during the move transfer.original_retained:" + retained, result.DisplayDetail());
        Assert.Equal("newer source", File.ReadAllText(source));
        Assert.Equal(copied, File.ReadAllBytes(destination));
        Assert.Equal("previous destination", File.ReadAllText(retained));
    }

    [Fact]
    public async Task FinalVerificationHoldsTheRenameHandleAgainstSavesAndNameSwaps()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var source = t.Source("locked.bin", 4096);
        var original = File.ReadAllBytes(source);
        var item = await t.Queue.AddAsync(new(source, t.Dest("locked.bin"), OperationMode.Move));
        var checkedHandle = false;
        t.Files.Fault = (point, _) =>
        {
            if (point != "retire-verified") return;
            Assert.Throws<IOException>(() =>
            {
                using var writer = File.Open(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            });
            Assert.Throws<IOException>(() => File.Move(source, source + ".changed"));
            checkedHandle = true;
        };

        await t.Queue.RunAsync();

        var result = t.Item(item.Id);
        Assert.True(checkedHandle);
        Assert.Equal(TransferState.Completed, result.State);
        var retained = Path.Combine(t.SourceRoot, LocalFileScope.DefaultRetentionFolder,
            result.OperationId!.Value.ToString("N"), "locked.bin");
        Assert.Equal(original, File.ReadAllBytes(retained));
    }
}
