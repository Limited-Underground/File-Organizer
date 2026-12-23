using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Desktop;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;
using Xunit;
using Folders = FileOrganizer.Tests.FilesTransferTests.Folders;
using Recorder = FileOrganizer.Tests.FilesTransferTests.Recorder;

namespace FileOrganizer.Tests;

/// <summary>#46 part 2: the Transfers page. Real transfers use generated, disposable test folders only.</summary>
public sealed class TransfersPageTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>Copies "a.txt" onto an existing "a.txt", leaving one conflict from the Files page.</summary>
    [SupportedOSPlatform("windows")]
    private static async Task<(Folders T, FilesTransferLedger Ledger, QueueTransfersService Service, WaitingTransfer Conflict)> ConflictAsync()
    {
        var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", "new version");
        t.Write("Right", "a.txt", "old version");
        var ledger = new FilesTransferLedger(t.Paths);
        var result = await new QueueFileTransferService(t.Paths, t.Lock, ledger)
            .RunAsync(new(OperationMode.Copy, t.Left, ["a.txt"], t.Right), new Recorder([]), CancellationToken.None).WaitAsync(Deadline);
        Assert.Equal(["a.txt"], result.Conflicts);
        var service = new QueueTransfersService(t.Paths, t.Lock, ledger);
        var waiting = Assert.Single(await service.ListAsync(CancellationToken.None));
        return (t, ledger, service, waiting);
    }

    [SupportedOSPlatform("windows")]
    private static Task<TransferActionResult> Act(QueueTransfersService service, TransferAction action, params Guid[] ids) =>
        service.ActAsync(action, ids, new Recorder([]), CancellationToken.None).WaitAsync(Deadline);

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task AConflictFromTheFilesPageIsListedWithItsChoices()
    {
        var (t, _, _, conflict) = await ConflictAsync();
        using var _ = t;
        Assert.Equal(("a.txt", TransferState.Conflict, OperationMode.Copy), (conflict.Name, conflict.State, conflict.Mode));
        Assert.Equal((t.Left, t.Right), (conflict.FromFolder, conflict.ToFolder));
        Assert.True(conflict.CanChoose && conflict.CanRemove);
        Assert.False(conflict.CanRetry || conflict.CanContinue);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task KeepBothCopiesUnderANewNameAndLeavesTheExistingFile()
    {
        var (t, _, service, conflict) = await ConflictAsync();
        using var _ = t;
        var result = await Act(service, TransferAction.KeepBoth, conflict.Id);
        Assert.Equal((1, 0), (result.Done, result.Problems));
        Assert.Equal("old version", File.ReadAllText(Path.Combine(t.Right, "a.txt")));
        Assert.Equal("new version", File.ReadAllText(Path.Combine(t.Right, "a (2).txt")));
        Assert.Empty(await service.ListAsync(CancellationToken.None));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task KeepBothAndReplaceKeepTheOriginalLastChangedTime()
    {
        foreach (var action in new[] { TransferAction.KeepBoth, TransferAction.Replace })
        {
            var (t, _, service, conflict) = await ConflictAsync();
            using var _ = t;
            var then = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(t.Left, "a.txt"), then);
            var result = await Act(service, action, conflict.Id);
            Assert.Equal((1, 0, 0), (result.Done, result.Problems, result.TimesNotKept));
            var name = action == TransferAction.KeepBoth ? "a (2).txt" : "a.txt";
            Assert.Equal(then, File.GetLastWriteTimeUtc(Path.Combine(t.Right, name)));
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ReplacePutsTheNewFileInPlaceAndKeepsTheOldOne()
    {
        var (t, _, service, conflict) = await ConflictAsync();
        using var _ = t;
        var result = await Act(service, TransferAction.Replace, conflict.Id);
        Assert.Equal(1, result.Done);
        Assert.Equal("new version", File.ReadAllText(Path.Combine(t.Right, "a.txt")));
        var kept = Directory.GetFiles(Path.Combine(t.Right, LocalFileScope.DefaultRetentionFolder), "a.txt", SearchOption.AllDirectories);
        Assert.Equal("old version", File.ReadAllText(Assert.Single(kept)));
        Assert.Empty(await service.ListAsync(CancellationToken.None));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task SkipAndRemoveChangeNoFile()
    {
        var (t, ledger, service, conflict) = await ConflictAsync();
        using var _ = t;
        var skipped = await Act(service, TransferAction.Skip, conflict.Id);
        Assert.Equal((0, 1), (skipped.Done, skipped.Skipped));

        // A second conflict, taken off the list instead.
        var second = await new QueueFileTransferService(t.Paths, t.Lock, ledger)
            .RunAsync(new(OperationMode.Move, t.Left, ["a.txt"], t.Right), new Recorder([]), CancellationToken.None).WaitAsync(Deadline);
        Assert.Single(second.Conflicts);
        var waiting = Assert.Single(await service.ListAsync(CancellationToken.None));
        Assert.Equal(OperationMode.Move, waiting.Mode);
        var removed = await Act(service, TransferAction.Remove, waiting.Id);
        Assert.Equal(1, removed.Removed);

        Assert.Equal("new version", File.ReadAllText(Path.Combine(t.Left, "a.txt")));
        Assert.Equal("old version", File.ReadAllText(Path.Combine(t.Right, "a.txt")));
        Assert.Single(Directory.GetFiles(t.Right));
        Assert.Empty(await service.ListAsync(CancellationToken.None));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ABackupsWaitingItemIsNeitherListedNorTouched()
    {
        var (t, _, service, conflict) = await ConflictAsync();
        using var _ = t;
        // An item the Files page did not create, as a backup run would leave it.
        t.Write("Left", "b.txt", "backup source");
        t.Write("Right", "b.txt", "backup copy");
        var queue = new TransferQueue(new SqliteTransferQueueStore(t.Paths), new SqliteOperationJournal(t.Paths),
            new LocalOperationFileSystem(new LocalFileScope([t.Left, t.Right])));
        await queue.LoadAsync();
        var backupItem = await queue.AddAsync(new(Path.Combine(t.Left, "b.txt"), Path.Combine(t.Right, "b.txt"), OperationMode.Copy));
        await queue.RunItemsAsync([backupItem.Id]);
        Assert.Equal(TransferState.Conflict, queue.Items.Single(i => i.Id == backupItem.Id).State);

        Assert.Equal([conflict.Id], (await service.ListAsync(CancellationToken.None)).Select(w => w.Id));
        var result = await Act(service, TransferAction.Replace, backupItem.Id);
        Assert.Equal((0, 0, 0, 0, 0), (result.Done, result.Skipped, result.Removed, result.StillWaiting, result.Problems));
        Assert.Equal("backup copy", File.ReadAllText(Path.Combine(t.Right, "b.txt")));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ResumingChosenItemsLeavesOtherPausedItemsPaused()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", "alpha");
        t.Write("Left", "b.txt", "beta");
        var queue = new TransferQueue(new SqliteTransferQueueStore(t.Paths), new SqliteOperationJournal(t.Paths),
            new LocalOperationFileSystem(new LocalFileScope([t.Left, t.Right])));
        await queue.LoadAsync();
        var a = await queue.AddAsync(new(Path.Combine(t.Left, "a.txt"), Path.Combine(t.Right, "a.txt"), OperationMode.Copy));
        var b = await queue.AddAsync(new(Path.Combine(t.Left, "b.txt"), Path.Combine(t.Right, "b.txt"), OperationMode.Copy));
        var store = new SqliteTransferQueueStore(t.Paths);
        foreach (var item in new[] { a, b }) await store.SaveAsync(item with { State = TransferState.Paused }, CancellationToken.None);
        await queue.LoadAsync();

        await queue.ResumeItemsAsync([a.Id]);
        await queue.RunItemsAsync([a.Id, b.Id]);

        Assert.Equal(TransferState.Completed, queue.Items.Single(i => i.Id == a.Id).State);
        Assert.Equal(TransferState.Paused, queue.Items.Single(i => i.Id == b.Id).State);
        Assert.False(File.Exists(Path.Combine(t.Right, "b.txt")));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ContinueFinishesAPausedFilesItem()
    {
        using var t = await Folders.StartAsync();
        t.Write("Left", "a.txt", "alpha");
        var then = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(t.Left, "a.txt"), then);
        var ledger = new FilesTransferLedger(t.Paths);
        var queue = new TransferQueue(new SqliteTransferQueueStore(t.Paths), new SqliteOperationJournal(t.Paths),
            new LocalOperationFileSystem(new LocalFileScope([t.Left, t.Right])));
        await queue.LoadAsync();
        var item = await queue.AddAsync(new(Path.Combine(t.Left, "a.txt"), Path.Combine(t.Right, "a.txt"), OperationMode.Copy));
        await new SqliteTransferQueueStore(t.Paths).SaveAsync(item with { State = TransferState.Paused }, CancellationToken.None);
        ledger.Add([item.Id]);
        var service = new QueueTransfersService(t.Paths, t.Lock, ledger);

        var paused = Assert.Single(await service.ListAsync(CancellationToken.None));
        Assert.True(paused.CanContinue && paused.CanRemove && !paused.CanChoose);
        var result = await Act(service, TransferAction.Continue, paused.Id);

        Assert.Equal(1, result.Done);
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(t.Right, "a.txt")));
        Assert.Equal(then, File.GetLastWriteTimeUtc(Path.Combine(t.Right, "a.txt")));
        Assert.Empty(await service.ListAsync(CancellationToken.None));
        Assert.Empty(ledger.Load());
    }

    [Fact]
    public void LedgerForgetsOnlyFinishedItemsAndSetsADamagedFileAside()
    {
        var paths = new AppDataPaths(Path.Combine(new TestWorkspace().Root, "profile"));
        var ledger = new FilesTransferLedger(paths);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        ledger.Add([a, b]);
        Assert.Equal(new HashSet<Guid> { a, b }, ledger.Load());
        ledger.Add([c]);
        ledger.Forget([a]);
        Assert.Equal(new HashSet<Guid> { b, c }, ledger.Load());
        var file = Path.Combine(paths.DataDirectory, "files-transfers.json");
        File.WriteAllText(file, "[not json");
        Assert.Empty(ledger.Load());
        Assert.Single(Directory.GetFiles(paths.DataDirectory, "files-transfers.json.damaged-*"));
        ledger.Add([a]);
        Assert.Equal(new HashSet<Guid> { a }, ledger.Load());
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task SkipNeverCopiesEvenIfTheExistingFileVanished()
    {
        var (t, _, service, conflict) = await ConflictAsync();
        using var _ = t;
        File.Delete(Path.Combine(t.Right, "a.txt"));
        var result = await Act(service, TransferAction.Skip, conflict.Id);
        Assert.Equal((0, 1, 0), (result.Done, result.Skipped, result.Removed));
        Assert.Empty(Directory.GetFiles(t.Right));
        Assert.Equal("new version", File.ReadAllText(Path.Combine(t.Left, "a.txt")));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task PausePressedWhileWaitingForTheQueueChangesNothing()
    {
        var (t, _, service, conflict) = await ConflictAsync();
        using var _ = t;
        await t.Lock.Gate.WaitAsync();
        var replace = service.ActAsync(TransferAction.Replace, [conflict.Id], new Recorder([]), CancellationToken.None);
        await Task.Delay(200);
        service.Pause();
        t.Lock.Gate.Release();
        var result = await replace.WaitAsync(Deadline);
        Assert.True(result.Paused);
        Assert.Equal((0, 1), (result.Done, result.StillWaiting));
        Assert.Equal("old version", File.ReadAllText(Path.Combine(t.Right, "a.txt")));
        Assert.Equal(TransferState.Conflict, Assert.Single(await service.ListAsync(CancellationToken.None)).State);
    }

    private sealed class FakeTransfers(IReadOnlyList<WaitingTransfer> items) : ITransfersService
    {
        public List<(TransferAction, IReadOnlyList<Guid>)> Calls { get; } = [];
        public bool Paused { get; private set; }
        public Task<IReadOnlyList<WaitingTransfer>> ListAsync(CancellationToken token) => Task.FromResult(items);
        public Task<TransferActionResult> ActAsync(TransferAction action, IReadOnlyList<Guid> ids, IProgress<FileTransferProgress> progress, CancellationToken token)
        {
            Calls.Add((action, ids));
            return Task.FromResult(new TransferActionResult(ids.Count, 0, 0, 0, 0, false));
        }
        public void Pause() => Paused = true;
    }

    private static WaitingTransfer Item(TransferState state, bool recovery = false) =>
        new(Guid.NewGuid(), OperationMode.Copy, "a.txt", @"C:\From", @"C:\To", state, null, recovery);

    [Fact]
    public async Task ThePageOffersOnlyChoicesThatFitEverySelectedFile()
    {
        var conflict = Item(TransferState.Conflict);
        var failed = Item(TransferState.Failed);
        var paused = Item(TransferState.Paused);
        var recovering = Item(TransferState.NeedsAttention, recovery: true);
        var service = new FakeTransfers([conflict, failed, paused, recovering]);
        await using var model = new TransfersViewModel(service);
        await model.RefreshAsync();
        Assert.Equal(4, model.Items.Count);

        Assert.True(model.CanAct(TransferAction.KeepBoth, [conflict]));
        Assert.False(model.CanAct(TransferAction.KeepBoth, [conflict, failed]));
        Assert.True(model.CanAct(TransferAction.Remove, [conflict, failed, paused]));
        Assert.True(model.CanAct(TransferAction.Retry, [failed]));
        Assert.False(model.CanAct(TransferAction.Retry, [recovering]));
        Assert.False(model.CanAct(TransferAction.Remove, [recovering]));
        Assert.True(model.CanAct(TransferAction.Continue, [paused]));
        Assert.False(model.CanAct(TransferAction.Skip, []));

        await model.ActAsync(TransferAction.Replace, [conflict]);
        var (action, ids) = Assert.Single(service.Calls);
        Assert.Equal(TransferAction.Replace, action);
        Assert.Equal([conflict.Id], ids);
        Assert.Equal("1 file done, each checked against the original.", model.Message);
    }

    [Fact]
    public void ResultsAndStatesReadPlainly()
    {
        Assert.Equal("Nothing changed.", TransfersViewModel.Describe(new TransferActionResult(0, 0, 0, 0, 0, false)));
        Assert.Equal("2 files done, each checked against the original. 1 file skipped; nothing was changed for it. " +
            "Paused. Select the paused files and press Continue to go on.",
            TransfersViewModel.Describe(new TransferActionResult(2, 1, 0, 3, 0, true)));
        Assert.Equal("3 files taken off the list; no file was deleted. 1 file had a problem; see the list.",
            TransfersViewModel.Describe(new TransferActionResult(0, 0, 3, 0, 1, false)));
        Assert.StartsWith("Nothing is waiting.", TransfersViewModel.Describe([]));
        Assert.Equal("2 files waiting. 1 file already exists where it goes: choose Skip, Keep both or Replace.",
            TransfersViewModel.Describe([Item(TransferState.Conflict), Item(TransferState.Paused)]));
        Assert.Equal(@"Copy · Already exists in the destination folder · from C:\From to C:\To",
            TransfersViewModel.Details(Item(TransferState.Conflict)));
    }
}
