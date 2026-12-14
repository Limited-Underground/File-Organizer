using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using Xunit;

namespace FileOrganizer.Tests;

[SupportedOSPlatform("windows")]
public sealed class BackupDestinationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedParentCannotSupplyAnUnchangedCopy(bool verifyAll)
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var source = t.Source("report.bin", 64);
        var outside = Outside(t);
        File.Copy(source, Path.Combine(outside, "report.bin"));
        TransferQueueTests.MakeJunction(t.Dest("Docs"), outside);

        var result = await new BackupRunner(t.Queue).RunAsync(Job(t), verifyAll);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Unchanged);
        Assert.Empty(t.Queue.Items);
    }

    [Fact]
    public async Task UnregisteredDestinationGetsNoReceiptsEvenWithAnEmptySource()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var outside = Outside(t);

        var result = await new BackupRunner(t.Queue).RunAsync(Job(t) with { Destination = outside });

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task DestinationReplacedByJunctionAfterRegistrationIsRejected()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var outside = Outside(t);
        Directory.Move(t.DestinationRoot, t.DestinationRoot + "-saved");
        TransferQueueTests.MakeJunction(t.DestinationRoot, outside);
        t.Source("report.bin", 64);

        var result = await new BackupRunner(t.Queue).RunAsync(Job(t));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(t.Queue.Items);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedRunsFolderCannotRedirectEitherReceipt(bool afterCopy)
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        t.Source("report.bin", 64);
        var outside = Outside(t);
        var runs = t.Dest(BackupJob.RunsFolder);
        if (!afterCopy) TransferQueueTests.MakeJunction(runs, outside);
        else t.Queue.ItemChanged += item =>
        {
            if (item.State == TransferState.Completed) TransferQueueTests.MakeJunction(runs, outside);
        };

        var result = await new BackupRunner(t.Queue).RunAsync(Job(t));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(afterCopy ? 1 : 0, result.New);
        Assert.Single(result.Problems);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task SwappedParentCannotRedirectTimestampUpdate()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        t.Source("report.bin", 64);
        var outside = Outside(t);
        var other = Path.Combine(outside, "report.bin");
        File.WriteAllText(other, "untouched");
        File.SetLastWriteTimeUtc(other, DateTime.UnixEpoch);
        var docs = t.Dest("Docs");
        t.Queue.ItemChanged += item =>
        {
            if (item.State != TransferState.Completed) return;
            Directory.Move(docs, docs + "-saved");
            TransferQueueTests.MakeJunction(docs, outside);
        };

        var result = await new BackupRunner(t.Queue).RunAsync(Job(t));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Could not set the time", Assert.Single(result.Problems));
        Assert.Equal(DateTime.UnixEpoch, File.GetLastWriteTimeUtc(other));
        Assert.Equal("untouched", File.ReadAllText(other));
    }

    [Fact]
    public async Task SameSecondReceiptsUseFreshNamesAndRejectLinkedRecordNames()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var runner = new BackupRunner(t.Queue, new TransferQueueTests.ManualClock());
        var first = await runner.RunAsync(Job(t));
        var second = await runner.RunAsync(Job(t));
        var runs = t.Dest(BackupJob.RunsFolder);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        Assert.Equal(4, Directory.GetFiles(runs).Length);

        var outside = Outside(t);
        TransferQueueTests.MakeJunction(Path.Combine(runs, first.RunId + "-Nightly-3-files.tsv"), outside);
        var third = await runner.RunAsync(Job(t));

        Assert.Equal(1, third.ExitCode);
        Assert.Contains("Could not write", Assert.Single(third.Problems));
        Assert.Equal(4, Directory.GetFiles(runs).Length);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Theory]
    [InlineData(FileShare.ReadWrite | FileShare.Delete)]
    [InlineData(FileShare.None)]
    public async Task BusyDestinationIsReportedWithoutStartingAReplacement(FileShare sharing)
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var source = t.Source("report.bin", 64);
        var docs = Directory.CreateDirectory(t.Dest("Docs"));
        var destination = Path.Combine(docs.FullName, "report.bin");
        File.Copy(source, destination);
        var runner = new BackupRunner(t.Queue);

        using (File.Open(destination, FileMode.Open, FileAccess.Write, sharing))
        {
            var result = await runner.RunAsync(Job(t));

            Assert.Equal(1, result.ExitCode);
            Assert.Equal(1, result.Failed);
            Assert.Equal(0, result.Unchanged);
            Assert.Empty(t.Queue.Items);
            Assert.Contains($"{destination} (destination busy)", ReadSummary(t));
        }

        var retry = await runner.RunAsync(Job(t));
        Assert.Equal(0, retry.ExitCode);
        Assert.Equal(1, retry.Unchanged);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(destination));
    }

    [Fact]
    public async Task FolderAtDestinationNameIsReportedAsAFolderConflict()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        t.Source("report.bin", 64);
        var folder = Directory.CreateDirectory(Path.Combine(t.Dest("Docs"), "report.bin"));

        var result = await new BackupRunner(t.Queue).RunAsync(Job(t));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(1, result.Failed);
        Assert.Empty(t.Queue.Items);
        Assert.Contains($"{folder.FullName} (A folder uses this name at the destination.)", ReadSummary(t));
        Assert.Empty(folder.GetFileSystemInfos());
    }

    private static string ReadSummary(TransferQueueTests.Harness t) =>
        File.ReadAllText(Assert.Single(Directory.GetFiles(t.Dest(BackupJob.RunsFolder), "*-summary.txt")));

    private static BackupJob Job(TransferQueueTests.Harness t) =>
        new("Nightly", [new("Docs", t.SourceRoot)], t.DestinationRoot);

    private static string Outside(TransferQueueTests.Harness t) =>
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(t.SourceRoot)!, "outside")).FullName;
}
