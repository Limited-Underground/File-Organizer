using System.Diagnostics;
using FileOrganizer.Application;
using Microsoft.Data.Sqlite;

namespace FileOrganizer.Tests;

/// <summary>
/// The first read after a child process was killed makes SQLite recover the killed writer's WAL,
/// which resets the shared-memory index file (-shm). On Windows the killed process's mapped view of
/// that file can stay attached for a moment after the process has exited, and the reset then fails as
/// SQLITE_IOERR (10); SQLite does not retry that case. The product never reopens a database
/// milliseconds after another process was killed, so only these tests wait: they retry only on I/O
/// error 10, for at most 10 seconds, and record each extended code seen (PR #34, I-420).
/// </summary>
internal static class ReadAfterKill
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public static async Task<T> RetryAsync<T>(Func<Task<T>> read, List<int> ioRetries)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try { return await read(); }
            catch (Exception error) when (IoError(error) is { } io)
            {
                ioRetries.Add(io.SqliteExtendedErrorCode);
                if (clock.Elapsed > Limit)
                    throw new InvalidOperationException(
                        $"SQLite I/O error persisted after the child exited; extended codes seen: {string.Join(",", ioRetries)}", error);
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }
        }
    }

    // Only a disk I/O error, either straight from SQLite or as the store's "inventory.unavailable".
    private static SqliteException? IoError(Exception error) => error switch
    {
        SqliteException io when (io.SqliteErrorCode & 0xff) == 10 => io,
        InventoryIndexException { Code: "inventory.unavailable", InnerException: SqliteException io } when (io.SqliteErrorCode & 0xff) == 10 => io,
        _ => null,
    };
}
