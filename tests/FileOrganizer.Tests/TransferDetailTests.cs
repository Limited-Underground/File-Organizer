using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using Xunit;

namespace FileOrganizer.Tests;

[SupportedOSPlatform("windows")]
public sealed class TransferDetailTests
{
    [Theory]
    [InlineData("transfer.original_missing", "Original file missing")]
    [InlineData("transfer.original_at", "Original file is at")]
    [InlineData("transfer.original_retained", "Original file retained at")]
    [InlineData("transfer.recovery_required", "Recovery required")]
    public void DisplayTranslatesTheDetailKeyAndPreservesPaths(string key, string message)
    {
        var paths = key.EndsWith("missing", StringComparison.Ordinal) || key.EndsWith("required", StringComparison.Ordinal)
            ? @"D:\kept files\item.bin -> D:\target folder\item.bin"
            : @"D:\my transfer.original_retained files\item.bin";
        var item = new TransferItem(Guid.NewGuid(), 1, new("source", "target", OperationMode.Copy),
            TransferState.NeedsAttention, Detail: key + ":" + paths);

        Assert.Equal(message + " " + paths, item.DisplayDetail());
        Assert.Equal(key + ":" + paths, item.Detail);
    }

    [Fact]
    public void CancellationDisplaysBothThePartialAndOriginalLocations()
    {
        var item = new TransferItem(Guid.NewGuid(), 1, new("source", "target", OperationMode.Copy),
            TransferState.Cancelled, Detail: @"transfer.cancelled_partial_kept:D:\two words\.partial transfer.original_at:D:\two words\file");

        Assert.Equal(@"Cancelled, partial file kept at D:\two words\.partial. Original file is at D:\two words\file", item.DisplayDetail());
    }

    [Fact]
    public async Task FailedBackupReplacementReportsTheRestoredFileInEnglish()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        t.Source("draft.bin", 8192);
        var folder = Directory.CreateDirectory(t.Dest("Docs"));
        var target = Path.Combine(folder.FullName, "draft.bin");
        File.WriteAllText(target, "original");
        t.Files.Fault = (point, _) =>
        {
            if (point == "after-displace") throw new IOException("Interrupted promotion");
        };

        var summary = await new BackupRunner(t.Queue).RunAsync(new("Daily", [new("Docs", t.SourceRoot)], t.DestinationRoot));

        Assert.Equal(1, summary.Failed);
        Assert.Equal("original", File.ReadAllText(target));
        var report = File.ReadAllText(Assert.Single(Directory.GetFiles(t.Dest(BackupJob.RunsFolder), "*-summary.txt")));
        Assert.Contains("File I/O error. Original file is at " + target, report);
        Assert.DoesNotContain("transfer.", report);
    }
}
