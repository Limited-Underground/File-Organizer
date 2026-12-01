using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace FileOrganizer.Persistence;

/// <summary>Schema 7: the transfer queue. Installed on the first queue write after a verified schema-6 backup.</summary>
internal static class TransferQueueSchema
{
    private const string Migration = """
        CREATE TABLE TransferQueueItem (
            ItemId TEXT NOT NULL PRIMARY KEY CHECK(length(ItemId)=32),
            Ordinal INTEGER NOT NULL UNIQUE CHECK(Ordinal>=0),
            Format INTEGER NOT NULL CHECK(Format=1),
            Payload BLOB NOT NULL CHECK(typeof(Payload)='blob' AND length(Payload) BETWEEN 1 AND 65536),
            UpdatedUtc TEXT NOT NULL
        );
        """;

    internal static string Checksum { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Migration)));

    internal static void Ensure(SqliteConnection connection, string dataDirectory, CancellationToken token)
    {
        var version = Convert.ToInt32(InventorySchema.Scalar(connection, null, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
        if (version < 1 || version > SqliteApplicationStore.CurrentSchemaVersion) throw new StoreInitializationException("store.invalid_schema");
        SqliteApplicationStore.ValidateMigration(connection, null, version);
        if (version == 7) return;
        OperationJournalSchema.Ensure(connection, dataDirectory, token);
        token.ThrowIfCancellationRequested();
        var directory = Path.Combine(dataDirectory, "backups");
        Directory.CreateDirectory(directory);
        var backupPath = Path.Combine(directory, $"before-queue-v7-{Guid.NewGuid():N}.db");
        using (new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        using (var backup = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString()))
        {
            backup.Open();
            connection.BackupDatabase(backup);
            if (Convert.ToInt32(InventorySchema.Scalar(backup, null, "PRAGMA user_version;"), CultureInfo.InvariantCulture) != 6 ||
                Convert.ToString(InventorySchema.Scalar(backup, null, "PRAGMA quick_check;"), CultureInfo.InvariantCulture) != "ok")
                throw new StoreInitializationException("store.backup_invalid");
            SqliteApplicationStore.ValidateMigration(backup, null, 6);
        }
        token.ThrowIfCancellationRequested();
        using var transaction = connection.BeginTransaction();
        InventorySchema.Execute(connection, transaction, Migration);
        using var record = InventorySchema.Command(connection, transaction,
            "INSERT INTO SchemaMigration VALUES(7,$checksum,$utc);");
        record.Parameters.AddWithValue("$checksum", Checksum);
        record.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        record.ExecuteNonQuery();
        InventorySchema.Execute(connection, transaction, "PRAGMA user_version=7;");
        SqliteApplicationStore.ValidateMigration(connection, transaction, 7);
        token.ThrowIfCancellationRequested();
        transaction.Commit();
    }
}
