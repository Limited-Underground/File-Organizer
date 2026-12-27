using System.Runtime.Versioning;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;

namespace FileOrganizer.Desktop;

/// <summary>The profile's transfer queue, opened on some folders. Its database stays open until disposed (I-559).</summary>
[SupportedOSPlatform("windows")]
internal sealed class OpenTransferQueue : IDisposable
{
    private readonly IDisposable store;
    private readonly IDisposable journal;

    public OpenTransferQueue(AppDataPaths paths, LocalFileScope scope)
    {
        var items = new SqliteTransferQueueStore(paths);
        var operations = new SqliteOperationJournal(paths);
        store = items.KeepOpen();
        journal = operations.KeepOpen();
        Queue = new TransferQueue(items, operations, new LocalOperationFileSystem(scope));
    }

    public TransferQueue Queue { get; }

    public void Dispose()
    {
        journal.Dispose();
        store.Dispose();
    }
}
