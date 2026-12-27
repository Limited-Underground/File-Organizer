using Microsoft.Data.Sqlite;

namespace FileOrganizer.Persistence;

/// <summary>
/// Opens a connection for each piece of work, or reuses one while held. Opening costs more than a durable
/// commit, and closing the last connection also makes SQLite empty its write-ahead log into the database.
/// Holding changes neither what is committed nor how: every commit still waits for the disk.
/// </summary>
internal sealed class ReusableConnection(Func<bool, SqliteConnection> open)
{
    private readonly object gate = new();
    private SqliteConnection? held;
    private int holders;

    /// <summary>Reuse one connection until the result is disposed. It is opened by the first piece of work.</summary>
    public IDisposable Hold()
    {
        lock (gate) holders++;
        return new Holder(this);
    }

    public T Use<T>(bool readOnly, Func<SqliteConnection, T> work)
    {
        lock (gate)
        {
            if (holders > 0)
            {
                held ??= open(false);
                try { return work(held); }
                catch
                {
                    // After any failure the next piece of work starts from a fresh connection.
                    Close();
                    throw;
                }
            }
        }
        using var connection = open(readOnly);
        return work(connection);
    }

    private void Release()
    {
        lock (gate)
            if (--holders == 0) Close();
    }

    private void Close()
    {
        held?.Dispose();
        held = null;
    }

    private sealed class Holder(ReusableConnection owner) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Release();
        }
    }
}
