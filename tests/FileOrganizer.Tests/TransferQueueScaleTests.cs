using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using FileOrganizer.Persistence;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>I-425: batches, run order and finished records in a long transfer queue.</summary>
[SupportedOSPlatform("windows")]
public sealed class TransferQueueScaleTests
{
    private static readonly OperationFile File1 = new("id", 1, new string('A', 64));

    [Fact]
    public async Task ABatchIsAddedInOrderAndCancelledTogetherAndSurvivesARestart()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var first = await t.Queue.AddAsync(Copy(t, "first"));
        var added = await t.Queue.AddManyAsync([.. Enumerable.Range(0, TransferQueue.BatchSize + 3).Select(i => Copy(t, $"f{i}"))]);
        var last = await t.Queue.AddAsync(Copy(t, "last"));
        Assert.Equal(Enumerable.Range(0, added.Count + 2), t.Queue.Items.Select(i => i.Ordinal));

        var changed = new List<Guid>();
        t.Queue.ItemChanged += item => changed.Add(item.Id);
        await t.Queue.CancelItemsAsync(added.Select(i => i.Id).Append(added[0].Id));
        Assert.Equal(added.Select(i => i.Id), changed);

        var items = (await t.RestartAsync()).Items;
        Assert.Equal([first.Id, last.Id], items.Where(i => i.State == TransferState.Queued).Select(i => i.Id));
        Assert.Equal(added.Count, items.Count(i => i.State == TransferState.Cancelled));
    }

    [Fact]
    public async Task ABatchWithOneBadItemSavesNothing()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => t.Queue.AddManyAsync([Copy(t, "good"), new(" ", t.Dest("bad"), OperationMode.Copy)]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => t.Queue.AddManyAsync([Copy(t, "good"), Copy(t, new string('x', 1100))]));

        // An ordinal that is already taken fails inside the commit; the item before it is rolled back too.
        var store = new SqliteTransferQueueStore(t.Paths);
        var kept = await t.Queue.AddAsync(Copy(t, "kept"));
        TransferItem Item(int ordinal) => new(Guid.NewGuid(), ordinal, Copy(t, "x"), TransferState.Queued);
        await Assert.ThrowsAnyAsync<Exception>(() => store.SaveManyAsync([Item(50), Item(kept.Ordinal)], default));
        Assert.Equal(kept.Id, Assert.Single(await store.LoadAsync(default)).Id);
    }

    [Fact]
    public async Task OneUnusableFolderDoesNotStopABatchOfCancels()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(t.SourceRoot)!, "outside")).FullName;
        TransferQueueTests.MakeJunction(t.Dest("link"), outside);
        var destination = Path.Combine(t.Dest("link"), "a");
        var bad = new TransferItem(Guid.NewGuid(), 0, new(Path.Combine(t.SourceRoot, "a"), destination, OperationMode.Copy), TransferState.Paused,
            Guid.NewGuid(), new OperationPlan(Path.Combine(t.SourceRoot, "a"), destination, OperationMode.Copy, File1), destination, Attempts: 1);
        await new SqliteTransferQueueStore(t.Paths).SaveAsync(bad, default);
        await t.RestartAsync();
        Assert.ThrowsAny<Exception>(() => t.Files.PartialKey(bad.OperationId!.Value, destination));
        var good = await t.Queue.AddAsync(Copy(t, "good"));

        await t.Queue.CancelItemsAsync([good.Id, bad.Id]);
        Assert.Equal(TransferState.Cancelled, t.Item(good.Id).State);
        Assert.Equal(TransferState.Cancelled, t.Item(bad.Id).State);
        Assert.Equal("transfer.cancelled_partial_kept:" + t.Dest("link"), t.Item(bad.Id).Detail);
    }

    [Fact]
    public async Task ChangesDuringARunAreFollowed()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var a = await t.Queue.AddAsync(new(t.Source("a", 10), t.Dest("a"), OperationMode.Copy));
        var b = await t.Queue.AddAsync(new(t.Source("b", 10), t.Dest("b"), OperationMode.Copy));
        var c = await t.Queue.AddAsync(new(t.Source("c", 10), t.Dest("c"), OperationMode.Copy));
        t.Source("late", 10);
        var order = new List<string>();
        TransferItem? late = null;
        t.Queue.ItemChanged += item =>
        {
            if (item.State != TransferState.Completed) return;
            order.Add(Path.GetFileName(item.Request.SourceKey));
            if (item.Id != a.Id) return;
            t.Queue.CancelItemsAsync([b.Id]).GetAwaiter().GetResult();
            late = t.Queue.AddManyAsync([Copy(t, "late")]).GetAwaiter().GetResult()[0];
        };
        await t.Queue.RunAsync();
        Assert.Equal(["a", "c", "late"], order);
        Assert.Equal(TransferState.Cancelled, t.Item(b.Id).State);

        // A run limited to chosen items leaves later additions in line.
        t.Source("d", 10); t.Source("e", 10);
        var d = await t.Queue.AddAsync(Copy(t, "d"));
        TransferItem? e = null;
        t.Queue.ItemChanged += item =>
        {
            if (item.Id == d.Id && item.State == TransferState.Completed) e = t.Queue.AddAsync(Copy(t, "e")).GetAwaiter().GetResult();
        };
        await t.Queue.RunItemsAsync([d.Id]);
        Assert.Equal(TransferState.Completed, t.Item(d.Id).State);
        Assert.Equal(TransferState.Queued, t.Item(e!.Id).State);
        Assert.Equal(TransferState.Completed, t.Item(late!.Id).State);
        Assert.Equal(TransferState.Completed, t.Item(c.Id).State);
    }

    [Fact]
    public async Task OldFinishedRecordsLeaveButAnythingStillNeededStays()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var store = new SqliteTransferQueueStore(t.Paths);
        var ordinal = 0;
        TransferItem Record(TransferState state, OperationMode mode = OperationMode.Copy, int attempts = 1, bool planned = true,
            bool replaces = false, bool recovery = false)
        {
            var id = Guid.NewGuid();
            var request = new TransferRequest(t.Dest("s"), t.Dest("d"), mode);
            var replacement = replaces ? new ReplacementPlan(id, t.Dest("kept"), File1) : null;
            return new(id, ordinal++, request, state, planned ? Guid.NewGuid() : null,
                planned ? new OperationPlan(request.SourceKey, request.DestinationKey, mode, File1, replacement) : null,
                planned ? request.DestinationKey : null, null, attempts, RecoveryPending: recovery);
        }
        TransferItem[] needed =
        [
            Record(TransferState.Completed, OperationMode.Move), Record(TransferState.Completed, replaces: true),
            Record(TransferState.Completed, attempts: 2), Record(TransferState.Completed, recovery: true),
            Record(TransferState.Cancelled), Record(TransferState.Cancelled, attempts: 1, planned: false),
            Record(TransferState.Queued, attempts: 0, planned: false), Record(TransferState.Paused),
            Record(TransferState.Conflict, attempts: 0, planned: false), Record(TransferState.Failed), Record(TransferState.NeedsAttention),
        ];
        TransferItem[] done = [.. Enumerable.Range(0, 2 * TransferQueue.FinishedKept).Select(i => (i % 3) switch
        {
            0 => Record(TransferState.Completed),
            1 => Record(TransferState.Skipped, attempts: 0, planned: false),
            _ => Record(TransferState.Cancelled, attempts: 0, planned: false),
        })];
        await store.SaveManyAsync([.. needed, .. done], default);
        Assert.Equal(needed.Length + done.Length, (await t.RestartAsync()).Items.Count); // Not over the limit yet.

        var one = Record(TransferState.Completed);
        await store.SaveAsync(one, default);
        await t.RestartAsync();
        var expected = needed.Concat(done.TakeLast(TransferQueue.FinishedKept - 1)).Append(one).Select(i => i.Id);
        Assert.Equal(expected, t.Queue.Items.Select(i => i.Id));
        Assert.Equal(expected, (await store.LoadAsync(default)).Select(i => i.Id));
        Assert.Equal(one.Ordinal + 1, (await t.Queue.AddAsync(Copy(t, "next"))).Ordinal);
    }

    [Fact]
    public async Task TheTransfersListForgetsRecordsThatLeftTheQueue()
    {
        using var t = await TransferQueueTests.Harness.StartAsync();
        var waiting = await t.Queue.AddAsync(Copy(t, "waiting"));
        var ledger = new FilesTransferLedger(t.Paths);
        ledger.Add([waiting.Id, Guid.NewGuid()]);
        var turns = new TransferLock();
        Assert.Equal(waiting.Id, Assert.Single(await new QueueTransfersService(t.Paths, turns, ledger).ListAsync(default)).Id);
        Assert.Equal([waiting.Id], ledger.Load());
    }

    private static TransferRequest Copy(TransferQueueTests.Harness t, string name) =>
        new(Path.Combine(t.SourceRoot, name), t.Dest(name), OperationMode.Copy);
}
