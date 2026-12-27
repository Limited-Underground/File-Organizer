using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileOrganizer.Application;
using Microsoft.Data.Sqlite;

namespace FileOrganizer.Persistence;

/// <summary>Durable transfer queue rows. Each save commits with FULL synchronization. The caller holds the profile lease.</summary>
public sealed class SqliteTransferQueueStore : ITransferQueueStore
{
    private readonly AppDataPaths paths;
    private readonly ReusableConnection connections;
    // A guard against a damaged file, not a limit on a transfer: one large backup can queue several hundred thousand files.
    private const int MaximumItems = 1_000_000;
    private const int MaximumRecordBytes = 65_536;
    private static readonly SemaphoreSlim Writer = new(1, 1);
    private static readonly JsonSerializerOptions Format = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public SqliteTransferQueueStore(AppDataPaths paths)
    {
        this.paths = paths;
        connections = new ReusableConnection(Open);
    }

    /// <summary>Reuses one connection for saves until disposed. Each save still commits on its own, durably.</summary>
    public IDisposable KeepOpen() => connections.Hold();

    public Task<IReadOnlyList<TransferItem>> LoadAsync(CancellationToken token) =>
        Task.Run<IReadOnlyList<TransferItem>>(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(paths.DatabasePath)) return Array.Empty<TransferItem>();
            using var connection = Open(readOnly: true);
            using var transaction = connection.BeginTransaction(deferred: true);
            var version = Convert.ToInt32(InventorySchema.Scalar(connection, transaction, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
            if (version > SqliteApplicationStore.CurrentSchemaVersion) throw new StoreInitializationException("store.newer_schema");
            if (version < 1) throw new StoreInitializationException("store.invalid_schema");
            SqliteApplicationStore.ValidateMigration(connection, transaction, version);
            if (version < 7) return Array.Empty<TransferItem>();
            using var command = InventorySchema.Command(connection, transaction,
                "SELECT ItemId,Ordinal,Format,Payload FROM TransferQueueItem ORDER BY Ordinal LIMIT $limit;");
            command.Parameters.AddWithValue("$limit", MaximumItems + 1);
            using var reader = command.ExecuteReader();
            var items = new List<TransferItem>();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (items.Count >= MaximumItems || reader.GetInt64(2) != 1)
                    throw new InvalidOperationException("Malformed transfer queue.");
                TransferItem item;
                try { item = JsonSerializer.Deserialize<TransferItem>((byte[])reader.GetValue(3), Format) ?? throw new InvalidOperationException("Malformed transfer queue."); }
                catch (JsonException) { throw new InvalidOperationException("Malformed transfer queue."); }
                Validate(item);
                if (item.Id.ToString("N") != reader.GetString(0) || item.Ordinal != reader.GetInt64(1))
                    throw new InvalidOperationException("Malformed transfer queue.");
                items.Add(item);
            }
            return items.AsReadOnly();
        }, token);

    public Task SaveAsync(TransferItem item, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(item);
        return SaveManyAsync([item], token);
    }

    public Task SaveManyAsync(IReadOnlyList<TransferItem> items, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(items);
        var payloads = new byte[items.Count][];
        for (var i = 0; i < payloads.Length; i++)
        {
            Validate(items[i]);
            payloads[i] = JsonSerializer.SerializeToUtf8Bytes(items[i], Format);
            if (payloads[i].Length > MaximumRecordBytes) throw new InvalidOperationException("Transfer queue record limit exceeded.");
        }
        return WriteAsync((connection, transaction) =>
        {
            using var upsert = InventorySchema.Command(connection, transaction, """
                INSERT INTO TransferQueueItem(ItemId,Ordinal,Format,Payload,UpdatedUtc) VALUES($id,$ordinal,1,$payload,$utc)
                ON CONFLICT(ItemId) DO UPDATE SET Payload=excluded.Payload, UpdatedUtc=excluded.UpdatedUtc
                WHERE TransferQueueItem.Ordinal=excluded.Ordinal;
                """);
            var id = upsert.Parameters.Add("$id", SqliteType.Text);
            var ordinal = upsert.Parameters.Add("$ordinal", SqliteType.Integer);
            var payload = upsert.Parameters.Add("$payload", SqliteType.Blob);
            upsert.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            for (var i = 0; i < payloads.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                id.Value = items[i].Id.ToString("N");
                ordinal.Value = items[i].Ordinal;
                payload.Value = payloads[i];
                if (upsert.ExecuteNonQuery() != 1) throw new InvalidOperationException("Transfer item ordinal cannot change.");
            }
        }, token);
    }

    public Task RemoveAsync(IReadOnlyList<Guid> itemIds, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        return WriteAsync((connection, transaction) =>
        {
            using var delete = InventorySchema.Command(connection, transaction, "DELETE FROM TransferQueueItem WHERE ItemId=$id;");
            var id = delete.Parameters.Add("$id", SqliteType.Text);
            foreach (var itemId in itemIds)
            {
                token.ThrowIfCancellationRequested();
                id.Value = itemId.ToString("N");
                delete.ExecuteNonQuery();
            }
        }, token);
    }

    /// <summary>One writer at a time, one commit: all of the work is durable on return, or none of it.</summary>
    private async Task WriteAsync(Action<SqliteConnection, SqliteTransaction> work, CancellationToken token)
    {
        await Writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                connections.Use(readOnly: false, connection =>
                {
                    TransferQueueSchema.Ensure(connection, paths.DataDirectory, token);
                    using var transaction = connection.BeginTransaction(deferred: false);
                    work(connection, transaction);
                    token.ThrowIfCancellationRequested();
                    transaction.Commit();
                    return true;
                });
            }, token).ConfigureAwait(false);
        }
        finally { Writer.Release(); }
    }

    private static void Validate(TransferItem item)
    {
        if (item.Id == Guid.Empty || item.Ordinal < 0 || !Enum.IsDefined(item.State) || item.Request is null ||
            !Enum.IsDefined(item.Request.Mode) || !Enum.IsDefined(item.Request.OnConflict) ||
            !ValidText(item.Request.SourceKey) || !ValidText(item.Request.DestinationKey) ||
            (item.FinalDestinationKey is not null && !ValidText(item.FinalDestinationKey)) ||
            item.Attempts < 0 || item.TransferredBytes < 0 || item.VerifiedBytes < 0 ||
            (item.OperationId is null) != (item.Plan is null) ||
            (item.State == TransferState.Running && item.Plan is null))
            throw new InvalidOperationException("Malformed transfer item.");
    }

    private static bool ValidText(string? value) =>
        value is { Length: > 0 and <= 1024 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private SqliteConnection Open(bool readOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            InventorySchema.Execute(connection, null, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
            if (readOnly) InventorySchema.Execute(connection, null, "PRAGMA query_only=ON;");
            else
            {
                if (!string.Equals(Convert.ToString(InventorySchema.Scalar(connection, null, "PRAGMA journal_mode;"),
                        CultureInfo.InvariantCulture), "wal", StringComparison.OrdinalIgnoreCase))
                    throw new StoreInitializationException("store.invalid_schema");
                InventorySchema.Execute(connection, null, "PRAGMA synchronous=FULL;");
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }
}
