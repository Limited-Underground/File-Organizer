using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using FileOrganizer.Application;
using Microsoft.Data.Sqlite;

namespace FileOrganizer.Persistence;

/// <summary>Durable transfer queue rows. Each save commits with FULL synchronization. The caller holds the profile lease.</summary>
public sealed class SqliteTransferQueueStore(AppDataPaths paths) : ITransferQueueStore
{
    private const int MaximumItems = 100_000;
    private const int MaximumRecordBytes = 65_536;
    private static readonly SemaphoreSlim Writer = new(1, 1);
    private static readonly JsonSerializerOptions Format = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter() }
    };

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

    public async Task SaveAsync(TransferItem item, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(item);
        Validate(item);
        var payload = JsonSerializer.SerializeToUtf8Bytes(item, Format);
        if (payload.Length > MaximumRecordBytes) throw new InvalidOperationException("Transfer queue record limit exceeded.");
        await Writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                using var connection = Open(readOnly: false);
                TransferQueueSchema.Ensure(connection, paths.DataDirectory, token);
                using var transaction = connection.BeginTransaction(deferred: false);
                using var upsert = InventorySchema.Command(connection, transaction, """
                    INSERT INTO TransferQueueItem(ItemId,Ordinal,Format,Payload,UpdatedUtc) VALUES($id,$ordinal,1,$payload,$utc)
                    ON CONFLICT(ItemId) DO UPDATE SET Payload=excluded.Payload, UpdatedUtc=excluded.UpdatedUtc
                    WHERE TransferQueueItem.Ordinal=excluded.Ordinal;
                    """);
                upsert.Parameters.AddWithValue("$id", item.Id.ToString("N"));
                upsert.Parameters.AddWithValue("$ordinal", item.Ordinal);
                upsert.Parameters.Add("$payload", SqliteType.Blob).Value = payload;
                upsert.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                if (upsert.ExecuteNonQuery() != 1) throw new InvalidOperationException("Transfer item ordinal cannot change.");
                token.ThrowIfCancellationRequested();
                transaction.Commit();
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
