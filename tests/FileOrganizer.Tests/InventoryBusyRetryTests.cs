using System.Diagnostics;
using FileOrganizer.Application;
using FileOrganizer.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FileOrganizer.Tests;

/// <summary>
/// Reads retry briefly when SQLite reports the database busy or locked, for example right after a
/// capture process was stopped (seen on the GitHub Windows runner). A lock that stays held, corruption
/// and every other error still fail, with the original SQLite error attached.
/// </summary>
public sealed class InventoryBusyRetryTests
{
    private static readonly DateTime Epoch = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan[] ThreeShortDelays = [TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1)];

    [Theory]
    [InlineData(5)]   // SQLITE_BUSY
    [InlineData(6)]   // SQLITE_LOCKED
    [InlineData(261)] // SQLITE_BUSY_RECOVERY, an extended busy code
    public void BusyOrLockedIsTriedAgainUntilItSucceeds(int code)
    {
        var attempts = 0;
        var result = SqliteInventoryStore.RunMapped(() => ++attempts < 3 ? throw new SqliteException("busy", code) : "read", ThreeShortDelays, CancellationToken.None);

        Assert.Equal("read", result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void BusyThatOutlastsTheDelaysIsUnavailableWithTheOriginalError()
    {
        var attempts = 0;
        var error = Assert.Throws<InventoryIndexException>(() => SqliteInventoryStore.RunMapped<string>(
            () => { attempts++; throw new SqliteException("database is locked", 5); }, ThreeShortDelays, CancellationToken.None));

        Assert.Equal("inventory.unavailable", error.Code);
        Assert.Equal(4, attempts);
        Assert.Equal(5, Assert.IsType<SqliteException>(error.InnerException).SqliteErrorCode);
    }

    [Theory]
    [InlineData(11, "inventory.corrupt")]     // SQLITE_CORRUPT
    [InlineData(26, "inventory.corrupt")]     // SQLITE_NOTADB
    [InlineData(267, "inventory.corrupt")]    // SQLITE_CORRUPT_VTAB, an extended corrupt code
    [InlineData(1, "inventory.unavailable")]  // SQLITE_ERROR
    [InlineData(10, "inventory.unavailable")] // SQLITE_IOERR
    [InlineData(14, "inventory.unavailable")] // SQLITE_CANTOPEN
    public void OtherErrorsAreReportedAtOnceWithoutRetrying(int code, string expected)
    {
        var attempts = 0;
        var error = Assert.Throws<InventoryIndexException>(() => SqliteInventoryStore.RunMapped<string>(
            () => { attempts++; throw new SqliteException("failure", code); }, ThreeShortDelays, CancellationToken.None));

        Assert.Equal(expected, error.Code);
        Assert.Equal(1, attempts);
        Assert.Equal(code, Assert.IsType<SqliteException>(error.InnerException).SqliteErrorCode);
    }

    [Fact]
    public void WithoutDelaysBusyIsNotRetried()
    {
        var attempts = 0;
        var error = Assert.Throws<InventoryIndexException>(() => SqliteInventoryStore.RunMapped<string>(
            () => { attempts++; throw new SqliteException("busy", 5); }, [], CancellationToken.None));

        Assert.Equal("inventory.unavailable", error.Code);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void CancellingDuringARetryPauseStopsTheRead()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = Stopwatch.StartNew();

        Assert.ThrowsAny<OperationCanceledException>(() => SqliteInventoryStore.RunMapped<string>(
            () => throw new SqliteException("busy", 5), [TimeSpan.FromSeconds(30)], cancel.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), "Cancellation must end the pause, not wait it out.");
    }

    [Fact]
    public async Task AReadSucceedsWhenAnotherConnectionReleasesItsLock()
    {
        var paths = await IndexedProfileAsync();
        var store = new SqliteInventoryStore(paths) { BusyWait = TimeSpan.FromMilliseconds(200), BusyRetryDelays = [TimeSpan.FromMilliseconds(50)] };
        var holder = HoldExclusiveLock(paths);
        try
        {
            var read = store.ReadStateAsync(CancellationToken.None);
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Assert.False(read.IsCompleted);
            holder.Dispose();
            var state = await read.WaitAsync(Deadline);
            Assert.Equal("root", Assert.Single(state.Roots).RootIdentity);
        }
        finally { holder.Dispose(); }
    }

    [Fact]
    public async Task ALockHeldPastTheRetryWindowStillFailsAsUnavailable()
    {
        var paths = await IndexedProfileAsync();
        var store = new SqliteInventoryStore(paths) { BusyWait = TimeSpan.FromMilliseconds(200), BusyRetryDelays = [TimeSpan.FromMilliseconds(50)] };
        using var holder = HoldExclusiveLock(paths);

        var error = await Assert.ThrowsAsync<InventoryIndexException>(() => store.ReadStateAsync(CancellationToken.None).WaitAsync(Deadline));

        Assert.Equal("inventory.unavailable", error.Code);
        Assert.Contains(Assert.IsType<SqliteException>(error.InnerException).SqliteErrorCode & 0xff, new[] { 5, 6 });
    }

    [Fact]
    public async Task ADamagedDatabaseIsReportedAsCorrupt()
    {
        var paths = await IndexedProfileAsync();
        using (var file = new FileStream(paths.DatabasePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            file.Write("this is not a SQLite database header!!!!"u8);

        var error = await Assert.ThrowsAsync<InventoryIndexException>(() =>
            new SqliteInventoryStore(paths).ReadStateAsync(CancellationToken.None).WaitAsync(Deadline));

        Assert.Equal("inventory.corrupt", error.Code);
    }

    private static async Task<AppDataPaths> IndexedProfileAsync()
    {
        var paths = new AppDataPaths(Path.Combine(new TestWorkspace().Root, "profile"));
        await new SqliteApplicationStore(paths).InitializeAsync(CancellationToken.None);
        var result = await new SqliteInventoryStore(paths).IndexAsync(
            new InventorySnapshot("root", [new("a.txt", InventoryEntryKind.File, "root:a", 7, Epoch, 128)]), 1, CancellationToken.None);
        Assert.True(result.Published);
        return paths;
    }

    /// <summary>
    /// Another connection takes the database's exclusive lock, so every other connection gets SQLITE_BUSY
    /// until this one is disposed. SQLite itself waits several seconds before reporting it, so these two
    /// tests check the real behaviour end to end; the retry rules are checked above with injected errors.
    /// </summary>
    private static Holder HoldExclusiveLock(AppDataPaths paths)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false,
        }.ToString());
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE; CREATE TABLE IF NOT EXISTS BusyProbe(Value INTEGER); INSERT INTO BusyProbe VALUES(1);";
            command.ExecuteNonQuery();
        }
        return new Holder(connection);
    }

    private sealed class Holder(SqliteConnection connection) : IDisposable
    {
        private bool released;

        public void Dispose()
        {
            if (released) return;
            released = true;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "ROLLBACK;";
                command.ExecuteNonQuery();
            }
            connection.Dispose();
        }
    }
}
