using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using FileOrganizer.Application;
using FileOrganizer.Engines;
using FileOrganizer.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>
/// FO-008: verified copy and move queue on real local files. Every case uses generated files in a
/// task-owned workspace. "Crash" cases stop the queue with an exception it does not handle and then
/// start a fresh store, journal, adapter and queue on the same profile, as a restarted process would.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class TransferQueueTests
{
    private const int Chunk = 4096;

    [Fact]
    public async Task CopyIsVerifiedKeepsTheSourceAndLeavesNoPartial()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("report.bin", 10 * Chunk + 123);
        var item = await t.Queue.AddAsync(new(source, t.Dest("report.bin"), OperationMode.Copy));
        await t.Queue.RunAsync();

        Assert.Equal(TransferState.Completed, t.Item(item.Id).State);
        Assert.Equal(Hash(source), Hash(t.Dest("report.bin")));
        Assert.True(File.Exists(source));
        Assert.Empty(Partials(t.DestinationRoot));
        Assert.Equal(7, (await new SqliteOperationJournal(t.Paths).ReadAsync(t.Item(item.Id).OperationId!.Value, default)).Count);
        Assert.Equal(10 * Chunk + 123, t.Item(item.Id).VerifiedBytes);
    }

    [Fact]
    public async Task MoveNeverDeletesTheSourceItIsKeptInTheHiddenRetentionFolder()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("photo.jpg", 3 * Chunk);
        var before = Hash(source);
        var item = await t.Queue.AddAsync(new(source, t.Dest("photo.jpg"), OperationMode.Move));
        await t.Queue.RunAsync();

        var done = t.Item(item.Id);
        Assert.Equal(TransferState.Completed, done.State);
        Assert.False(File.Exists(source));
        Assert.Equal(before, Hash(t.Dest("photo.jpg")));
        var retained = Path.Combine(t.SourceRoot, LocalFileScope.DefaultRetentionFolder, done.OperationId!.Value.ToString("N"), "photo.jpg");
        Assert.Equal(before, Hash(retained));
        Assert.True(File.GetAttributes(Path.Combine(t.SourceRoot, LocalFileScope.DefaultRetentionFolder)).HasFlag(FileAttributes.Hidden));
    }

    [Fact]
    public async Task ConflictWaitsForAChoiceAndNoChoiceOverwritesSilently()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("a.txt", 100);
        var taken = t.Dest("a.txt");
        File.WriteAllText(taken, "keep me");

        var ask = await t.Queue.AddAsync(new(source, taken, OperationMode.Copy));
        await t.Queue.RunAsync();
        Assert.Equal(TransferState.Conflict, t.Item(ask.Id).State);
        Assert.Equal("keep me", File.ReadAllText(taken));

        await t.Queue.ResolveConflictAsync(ask.Id, ConflictChoice.Skip);
        await t.Queue.RunAsync();
        Assert.Equal(TransferState.Skipped, t.Item(ask.Id).State);
        Assert.Equal("keep me", File.ReadAllText(taken));

        var both = await t.Queue.AddAsync(new(source, taken, OperationMode.Copy, ConflictChoice.KeepBoth));
        await t.Queue.RunAsync();
        Assert.Equal(TransferState.Completed, t.Item(both.Id).State);
        Assert.Equal(t.Dest("a (2).txt"), t.Item(both.Id).FinalDestinationKey);
        Assert.Equal(Hash(source), Hash(t.Dest("a (2).txt")));
        Assert.Equal("keep me", File.ReadAllText(taken));

        var replace = await t.Queue.AddAsync(new(source, taken, OperationMode.Copy, ConflictChoice.Replace));
        await t.Queue.RunAsync();
        Assert.Equal(TransferState.Completed, t.Item(replace.Id).State);
        Assert.Equal(Hash(source), Hash(taken));
        var displaced = Path.Combine(t.DestinationRoot, LocalFileScope.DefaultRetentionFolder, replace.Id.ToString("N"), "replaced", "a.txt");
        Assert.Equal("keep me", File.ReadAllText(displaced));
    }

    [Fact]
    public async Task PauseStopsAtAChunkBoundaryAndResumeContinuesFromTheVerifiedPrefix()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("big.bin", 16 * Chunk);
        var item = await t.Queue.AddAsync(new(source, t.Dest("big.bin"), OperationMode.Copy));
        var chunks = 0;
        t.Files.Fault = (point, _) => { if (point == "chunk-written" && ++chunks == 3) t.Queue.Pause(); };
        await t.Queue.RunAsync();

        var paused = t.Item(item.Id);
        Assert.Equal(TransferState.Paused, paused.State);
        var partial = t.Files.PartialKey(paused.OperationId!.Value, t.Dest("big.bin"));
        Assert.Equal(3 * Chunk, new FileInfo(partial).Length);
        Assert.False(File.Exists(t.Dest("big.bin")));

        t.Files.Fault = null;
        var lowestWritten = long.MaxValue;
        t.Files.BytesChanged += bytes => lowestWritten = Math.Min(lowestWritten, bytes.Written);
        await t.Queue.ResumeAsync();
        await t.Queue.RunAsync();

        Assert.Equal(TransferState.Completed, t.Item(item.Id).State);
        Assert.Equal(3 * Chunk, lowestWritten);
        Assert.Equal(Hash(source), Hash(t.Dest("big.bin")));
        Assert.Equal(paused.OperationId, t.Item(item.Id).OperationId);
    }

    [Fact]
    public async Task ResumeRewritesAPartialWhosePrefixNoLongerMatches()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("big.bin", 8 * Chunk);
        var item = await t.Queue.AddAsync(new(source, t.Dest("big.bin"), OperationMode.Copy));
        var chunks = 0;
        t.Files.Fault = (point, _) => { if (point == "chunk-written" && ++chunks == 4) t.Queue.Pause(); };
        await t.Queue.RunAsync();
        var partial = t.Files.PartialKey(t.Item(item.Id).OperationId!.Value, t.Dest("big.bin"));
        Flip(partial, 10);

        t.Files.Fault = null;
        var lowestWritten = long.MaxValue;
        t.Files.BytesChanged += bytes => lowestWritten = Math.Min(lowestWritten, bytes.Written);
        await t.Queue.ResumeAsync();
        await t.Queue.RunAsync();

        Assert.Equal(TransferState.Completed, t.Item(item.Id).State);
        Assert.Equal(0, lowestWritten);
        Assert.Equal(Hash(source), Hash(t.Dest("big.bin")));
    }

    [Fact]
    public async Task CorruptionFoundByVerificationStopsBeforePromotionAndRetryStartsANewAttempt()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("data.bin", 5 * Chunk);
        var item = await t.Queue.AddAsync(new(source, t.Dest("data.bin"), OperationMode.Move));
        t.Files.Fault = (point, id) =>
        {
            if (point == "written") Flip(t.Files.PartialKey(id, t.Dest("data.bin")), 3);
        };
        await t.Queue.RunAsync();

        var failed = t.Item(item.Id);
        Assert.Equal(TransferState.NeedsAttention, failed.State);
        Assert.False(File.Exists(t.Dest("data.bin")));
        Assert.True(File.Exists(source));
        var evidence = t.Files.PartialKey(failed.OperationId!.Value, t.Dest("data.bin"));
        Assert.True(File.Exists(evidence));

        t.Files.Fault = null;
        await t.Queue.RetryAsync(item.Id);
        await t.Queue.RunAsync();
        var retried = t.Item(item.Id);
        Assert.Equal(TransferState.Completed, retried.State);
        Assert.NotEqual(failed.OperationId, retried.OperationId);
        Assert.Equal(2, retried.Attempts);
        Assert.True(File.Exists(evidence));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public async Task ASourceChangedAfterPlanningIsNotCopiedAndIsLeftAlone()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("live.txt", 2 * Chunk);
        var item = await t.Queue.AddAsync(new(source, t.Dest("live.txt"), OperationMode.Move));
        t.Files.Fault = (point, _) => { if (point == "partial-created") File.AppendAllText(source, "changed"); };
        await t.Queue.RunAsync();

        Assert.Equal(TransferState.NeedsAttention, t.Item(item.Id).State);
        Assert.False(File.Exists(t.Dest("live.txt")));
        Assert.EndsWith("changed", File.ReadAllText(source));
    }

    [Fact]
    public async Task ADestinationThatAppearsJustBeforePromotionIsNeverReplaced()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("race.txt", Chunk);
        var item = await t.Queue.AddAsync(new(source, t.Dest("race.txt"), OperationMode.Move));
        t.Files.Fault = (point, _) => { if (point == "before-promote") File.WriteAllText(t.Dest("race.txt"), "someone else"); };
        await t.Queue.RunAsync();

        Assert.Equal(TransferState.NeedsAttention, t.Item(item.Id).State);
        Assert.Equal("someone else", File.ReadAllText(t.Dest("race.txt")));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task CancelKeepsTheSourceAndThePartialAndSaysWhereThePartialIs()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("cancel.bin", 10 * Chunk);
        var item = await t.Queue.AddAsync(new(source, t.Dest("cancel.bin"), OperationMode.Move));
        var later = await t.Queue.AddAsync(new(t.Source("next.bin", 10), t.Dest("next.bin"), OperationMode.Copy));
        var chunks = 0;
        t.Files.Fault = (point, _) => { if (point == "chunk-written" && ++chunks == 2) t.Queue.CancelAsync(item.Id).GetAwaiter().GetResult(); };
        await t.Queue.RunAsync();

        var cancelled = t.Item(item.Id);
        Assert.Equal(TransferState.Cancelled, cancelled.State);
        var partial = t.Files.PartialKey(cancelled.OperationId!.Value, t.Dest("cancel.bin"));
        Assert.Equal("transfer.cancelled_partial_kept:" + partial, cancelled.Detail);
        Assert.True(File.Exists(partial));
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(t.Dest("cancel.bin")));
        Assert.Equal(TransferState.Completed, t.Item(later.Id).State);
    }

    [Theory]
    [InlineData("chunk-written")]
    [InlineData("after-promote")]
    [InlineData("before-retain")]
    [InlineData("after-retain")]
    public async Task AProcessStopAtAnyStepResumesOnRestartWithoutRepeatingFinishedSteps(string stopAt)
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("crash.bin", 6 * Chunk);
        var before = Hash(source);
        var item = await t.Queue.AddAsync(new(source, t.Dest("crash.bin"), OperationMode.Move));
        var hits = 0;
        t.Files.Fault = (point, _) => { if (point == stopAt && ++hits == 2 - (stopAt == "chunk-written" ? 0 : 1)) throw new SimulatedStop(); };
        await Assert.ThrowsAsync<SimulatedStop>(() => t.Queue.RunAsync());
        Assert.Equal(TransferState.Running, (await new SqliteTransferQueueStore(t.Paths).LoadAsync(default)).Single().State);

        var restarted = await t.RestartAsync();
        await restarted.RunAsync();

        var done = restarted.Items.Single();
        Assert.Equal(TransferState.Completed, done.State);
        Assert.Equal(item.Id, done.Id);
        Assert.Equal(before, Hash(t.Dest("crash.bin")));
        Assert.False(File.Exists(source));
        Assert.Equal(before, Hash(Path.Combine(t.SourceRoot, LocalFileScope.DefaultRetentionFolder, done.OperationId!.Value.ToString("N"), "crash.bin")));
        Assert.Empty(Partials(t.DestinationRoot));
    }

    [Fact]
    public async Task ALockedSourceIsRetriedAFewTimesThenFailsVisiblyAndRetryWorksOnceFree()
    {
        using var t = await Harness.StartAsync(retry: [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        var source = t.Source("locked.bin", Chunk);
        var item = await t.Queue.AddAsync(new(source, t.Dest("locked.bin"), OperationMode.Copy));
        using (new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await t.Queue.RunAsync();
        Assert.Equal(TransferState.Failed, t.Item(item.Id).State);
        Assert.Equal("transfer.locked", t.Item(item.Id).Detail);

        await t.Queue.RetryAsync(item.Id);
        await t.Queue.RunAsync();
        Assert.Equal(TransferState.Completed, t.Item(item.Id).State);
    }

    [Fact]
    public async Task LowFreeSpaceFailsBeforeAnyPartialIsWritten()
    {
        using var t = await Harness.StartAsync();
        var source = t.Source("huge.bin", Chunk);
        var item = await t.Queue.AddAsync(new(source, t.Dest("huge.bin"), OperationMode.Move));
        t.Files.FreeSpace = _ => 1024;
        await t.Queue.RunAsync();

        Assert.Equal(TransferState.Failed, t.Item(item.Id).State);
        Assert.Equal("transfer.no_space", t.Item(item.Id).Detail);
        Assert.Empty(Partials(t.DestinationRoot));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task ProgressSeparatesWrittenFromVerifiedBytesAndGivesAnEtaOnlyOnceMeasurable()
    {
        var clock = new ManualClock();
        using var t = await Harness.StartAsync(clock: clock);
        var source = t.Source("progress.bin", 8 * Chunk);
        await t.Queue.AddAsync(new(source, t.Dest("progress.bin"), OperationMode.Copy));
        var updates = new List<TransferProgress>();
        t.Queue.ProgressChanged += updates.Add;
        t.Files.Fault = (point, _) => { if (point == "chunk-written") clock.Advance(TimeSpan.FromSeconds(1)); };
        await t.Queue.RunAsync();

        Assert.Null(updates[0].Remaining);
        var writing = updates.Where(u => u.VerifiedBytes == 0 && u.TransferredBytes < 8 * Chunk && u.Remaining is not null).ToList();
        Assert.NotEmpty(writing);
        Assert.All(writing, u => Assert.Equal((8 * Chunk - u.TransferredBytes) / u.BytesPerSecond!.Value, u.Remaining!.Value.TotalSeconds, 3));
        // Once the five-second window is full the rate is the steady one chunk per second.
        Assert.Equal(Chunk, writing[^1].BytesPerSecond!.Value, 3);
        Assert.Contains(updates, u => u.TransferredBytes == 8 * Chunk && u.VerifiedBytes == 8 * Chunk);
        Assert.True(updates.Max(u => u.VerifiedBytes) <= updates.Max(u => u.TransferredBytes));
    }

    [Fact]
    public async Task TheQueueIsDurableInSchemaSevenAfterAVerifiedBackup()
    {
        using var t = await Harness.StartAsync();
        var a = await t.Queue.AddAsync(new(t.Source("1.txt", 1), t.Dest("1.txt"), OperationMode.Copy));
        var b = await t.Queue.AddAsync(new(t.Source("2.txt", 1), t.Dest("2.txt"), OperationMode.Move, ConflictChoice.KeepBoth));
        var restarted = await t.RestartAsync();

        Assert.Equal(new[] { a.Id, b.Id }, restarted.Items.Select(i => i.Id));
        Assert.Equal(ConflictChoice.KeepBoth, restarted.Items[1].Request.OnConflict);
        Assert.Equal(7, (await new SqliteApplicationStore(t.Paths).InitializeAsync(default)).SchemaVersion);
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(t.Paths.DataDirectory, "backups"), "before-queue-v7-*.db"));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        SqliteApplicationStore.ValidateMigration(connection, null, 6);
    }

    [Fact]
    public void ScopeRefusesPathsOutsideItsRootsLinksAndTheRetentionFolder()
    {
        var root = new TestWorkspace().Root;
        var inside = Directory.CreateDirectory(Path.Combine(root, "inside")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        var scope = new LocalFileScope([inside]);

        Assert.Equal(Path.Combine(inside, "a", "b.txt"), scope.Resolve(Path.Combine(inside, "a", "b.txt")));
        Assert.Throws<UnauthorizedAccessException>(() => scope.Resolve(Path.Combine(outside, "x.txt")));
        Assert.Throws<UnauthorizedAccessException>(() => scope.Resolve(inside + "-sibling\\x.txt"));
        Assert.Throws<ArgumentException>(() => scope.Resolve(Path.Combine(inside, LocalFileScope.DefaultRetentionFolder, "x.txt")));
        Assert.Throws<ArgumentException>(() => scope.Resolve(inside));
        Assert.Throws<ArgumentException>(() => scope.Resolve(@"\\server\share\x.txt"));
        Assert.Throws<ArgumentException>(() => scope.Resolve(Path.Combine(inside, "x.txt:stream")));

        var junction = Path.Combine(inside, "jump");
        MakeJunction(junction, outside);
        Assert.Throws<IOException>(() => scope.Resolve(Path.Combine(junction, "x.txt")));
        Directory.Delete(junction);
    }

    /// <summary>
    /// Runs only when FILE_ORGANIZER_SECOND_VOLUME_ROOT names a folder on another local volume
    /// that holds the disposable marker file. Without it the case is reported and skipped by return.
    /// </summary>
    [Fact]
    public async Task CrossVolumeMoveCopiesVerifiesThenRetainsTheSourceOnItsOwnVolume()
    {
        var second = Environment.GetEnvironmentVariable("FILE_ORGANIZER_SECOND_VOLUME_ROOT");
        if (string.IsNullOrWhiteSpace(second) || !File.Exists(Path.Combine(second, ".file-organizer-smoke-root"))) return;
        var destinationRoot = Directory.CreateDirectory(Path.Combine(second, Guid.NewGuid().ToString("N"))).FullName;
        using var t = await Harness.StartAsync(destinationRoot: destinationRoot);
        Assert.NotEqual(Path.GetPathRoot(t.SourceRoot), Path.GetPathRoot(destinationRoot), StringComparer.OrdinalIgnoreCase);
        var source = t.Source("far.bin", 7 * Chunk + 9);
        var before = Hash(source);
        var item = await t.Queue.AddAsync(new(source, t.Dest("far.bin"), OperationMode.Move));
        await t.Queue.RunAsync();

        Assert.Equal(TransferState.Completed, t.Item(item.Id).State);
        Assert.Equal(before, Hash(t.Dest("far.bin")));
        Assert.False(File.Exists(source));
        Assert.Equal(before, Hash(Path.Combine(t.SourceRoot, LocalFileScope.DefaultRetentionFolder,
            t.Item(item.Id).OperationId!.Value.ToString("N"), "far.bin")));
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static string[] Partials(string root) =>
        Directory.GetFiles(root, ".fo-partial-*", SearchOption.AllDirectories);

    private static void Flip(string path, int offset)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stream.Position = offset;
        var value = stream.ReadByte();
        stream.Position = offset;
        stream.WriteByte((byte)(value ^ 0xFF));
        stream.Flush(flushToDisk: true);
    }

    internal static void MakeJunction(string link, string target)
    {
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, target])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        mklink.WaitForExit();
        Assert.Equal(0, mklink.ExitCode);
    }

    private sealed class SimulatedStop() : Exception("Simulated process stop.");

    internal sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(Interlocked.Read(ref ticks));
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }

    internal sealed class Harness : IDisposable
    {
        private readonly ProfileLease lease;
        private readonly TimeProvider? clock;
        private readonly IReadOnlyList<TimeSpan>? retry;
        private readonly List<IDisposable> open = [];

        private Harness(string root, string destinationRoot, AppDataPaths paths, ProfileLease lease, TimeProvider? clock, IReadOnlyList<TimeSpan>? retry)
        {
            SourceRoot = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            DestinationRoot = destinationRoot;
            Paths = paths;
            this.lease = lease;
            this.clock = clock;
            this.retry = retry;
            (Files, Queue) = Build();
        }

        public string SourceRoot { get; }
        public string DestinationRoot { get; }
        public AppDataPaths Paths { get; }
        public LocalOperationFileSystem Files { get; private set; }
        public TransferQueue Queue { get; private set; }

        public static Task<Harness> StartAsync(TimeProvider? clock = null, IReadOnlyList<TimeSpan>? retry = null, string? destinationRoot = null) =>
            OpenAsync(new TestWorkspace().Root, clock, retry, destinationRoot);

        public static async Task<Harness> OpenAsync(string root, TimeProvider? clock = null, IReadOnlyList<TimeSpan>? retry = null, string? destinationRoot = null)
        {
            var paths = new AppDataPaths(Path.Combine(root, "profile"));
            var lease = ProfileLease.Acquire(paths);
            try
            {
                await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
                var harness = new Harness(root, destinationRoot ?? Directory.CreateDirectory(Path.Combine(root, "destination")).FullName,
                    paths, lease, clock, retry ?? [TimeSpan.FromMilliseconds(5)]);
                await harness.Queue.LoadAsync();
                return harness;
            }
            catch { lease.Dispose(); throw; }
        }

        public string Source(string name, int length)
        {
            var path = Path.Combine(SourceRoot, name);
            var data = new byte[length];
            new Random(length ^ name.Length).NextBytes(data);
            File.WriteAllBytes(path, data);
            return path;
        }

        public string Dest(string name) => Path.Combine(DestinationRoot, name);

        public TransferItem Item(Guid id) => Queue.Items.Single(i => i.Id == id);

        /// <summary>Fresh objects on the same profile, as after a process restart.</summary>
        public async Task<TransferQueue> RestartAsync()
        {
            (Files, Queue) = Build();
            await Queue.LoadAsync();
            return Queue;
        }

        private (LocalOperationFileSystem, TransferQueue) Build()
        {
            var files = new LocalOperationFileSystem(new LocalFileScope([SourceRoot, DestinationRoot]), Chunk);
            // As in the app, the database stays open while the queue is in use.
            var store = new SqliteTransferQueueStore(Paths);
            var journal = new SqliteOperationJournal(Paths);
            open.Add(store.KeepOpen());
            open.Add(journal.KeepOpen());
            return (files, new TransferQueue(store, journal, files, clock, retry));
        }

        public void Dispose()
        {
            foreach (var connection in open) connection.Dispose();
            lease.Dispose();
        }
    }
}
