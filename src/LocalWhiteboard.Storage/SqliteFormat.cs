using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LocalWhiteboard.Storage;

internal static class SqliteFormat
{
    internal const int Version = 3;
    private const int ApplicationId = 0x4C574231; // LWB1

    internal static SqliteConnection Connect(string path, bool writable = false, bool create = false)
    {
        var mode = create ? SqliteOpenMode.ReadWriteCreate : writable ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly;
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, ForeignKeys = true, DefaultTimeout = 3
        }.ToString());
        try
        {
            connection.Open();
            Run(connection, null, "PRAGMA trusted_schema=OFF");
            if (writable || create) Run(connection, null, "PRAGMA synchronous=FULL");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static void Create(string path)
    {
        using var connection = Connect(path, create: true);
        using (var transaction = connection.BeginTransaction())
        {
            Run(connection, transaction, $"PRAGMA application_id={ApplicationId}");
            Run(connection, transaction, VersionOne);
            transaction.Commit();
        }
        Migrate(connection, 1);
    }

    internal static int ReadVersion(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        if (Scalar<long>(connection, transaction, "PRAGMA application_id") != ApplicationId)
            throw new InvalidDataException("The file is not a Local Whiteboard notebook.");
        var version = Scalar<long>(connection, transaction, "PRAGMA user_version");
        if (version > Version)
            throw new InvalidDataException($"This notebook uses format {version}. Open it with a newer version of Local Whiteboard.");
        if (version < 1)
            throw new InvalidDataException("The notebook format version is missing or invalid.");
        return (int)version;
    }

    internal static void EnsureManaged(string path, Func<string> beforeMigration)
    {
        using var connection = Connect(path, writable: true);
        var version = ReadVersion(connection);
        if (version < Version)
        {
            string backupPath;
            try { backupPath = beforeMigration(); }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException($"A restorable pre-upgrade backup could not be created. The original notebook was left in place. {exception.Message}", exception);
            }
            try { Migrate(connection, version); }
            catch (Exception exception)
            {
                throw new InvalidDataException($"The notebook could not be upgraded. Its verified pre-upgrade backup is at {backupPath}.", exception);
            }
        }
        var journal = Scalar<string>(connection, null, "PRAGMA journal_mode=WAL");
        if (!string.Equals(journal, "wal", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The notebook could not enable its local write-ahead journal.");
    }

    internal static void Migrate(SqliteConnection connection, int fromVersion, bool commit = true)
    {
        using var transaction = connection.BeginTransaction();
        var appliedAt = FormatDate(DateTimeOffset.UtcNow);
        if (fromVersion == 1)
        {
            Run(connection, transaction, """
                ALTER TABLE notebook ADD COLUMN deleted_at TEXT;
                CREATE INDEX elements_asset ON elements(asset_hash) WHERE asset_hash IS NOT NULL;
                PRAGMA user_version=2;
                INSERT INTO migrations(version, applied_at) VALUES(2, $time);
                """, ("$time", appliedAt));
        }
        if (fromVersion <= 2)
        {
            Run(connection, transaction, """
                ALTER TABLE pages ADD COLUMN layout INTEGER NOT NULL DEFAULT 0 CHECK(layout IN (0,1));
                PRAGMA user_version=3;
                INSERT INTO migrations(version, applied_at) VALUES(3, $time);
                """, ("$time", appliedAt));
        }
        if (commit) transaction.Commit();
        else transaction.Rollback();
    }

    internal static void Verify(SqliteConnection connection)
    {
        VerifySchema(connection);
        if (!string.Equals(Scalar<string>(connection, null, "PRAGMA quick_check"), "ok", StringComparison.Ordinal))
            throw new InvalidDataException("SQLite reported structural damage in this notebook.");
        using var command = Command(connection, null, "PRAGMA foreign_key_check");
        using var reader = command.ExecuteReader();
        if (reader.Read()) throw new InvalidDataException("The notebook contains broken page or image references.");
    }

    internal static void VerifySchema(SqliteConnection connection)
    {
        var version = ReadVersion(connection);
        if (version >= 3 && Scalar<long>(connection, null, """
            SELECT count(*) FROM pragma_table_xinfo('pages')
            WHERE name='layout' AND type='INTEGER' AND [notnull]=1 AND dflt_value='0' AND hidden=0
            """) != 1)
            throw new InvalidDataException("The notebook's page layout column is missing or invalid.");
        var tables = new HashSet<string>(StringComparer.Ordinal)
        {
            "notebook", "pages", "assets", "elements", "pending_strokes", "pending_chunks", "migrations"
        };
        var indexes = new HashSet<string>(StringComparer.Ordinal) { "pages_position", "elements_page_order" };
        if (version >= 2) indexes.Add("elements_asset");
        using var command = Command(connection, null, """
            SELECT CASE WHEN octet_length(type)<=16 THEN type ELSE '' END,
                   CASE WHEN octet_length(name)<=128 THEN name ELSE '' END,
                   CASE WHEN octet_length(sql)<=65536 THEN substr(sql,1,12) ELSE '' END
            FROM sqlite_schema WHERE sql IS NOT NULL
            """);
        using var row = command.ExecuteReader();
        while (row.Read())
        {
            var type = row.GetString(0);
            var name = row.GetString(1);
            var definition = row.GetString(2);
            if (type == "table" && definition.Equals("CREATE TABLE", StringComparison.OrdinalIgnoreCase) && tables.Remove(name)) continue;
            if (type == "index" && definition.Equals("CREATE INDEX", StringComparison.OrdinalIgnoreCase) && indexes.Remove(name)) continue;
            throw new InvalidDataException("The notebook contains an unexpected database object.");
        }
        if (tables.Count != 0 || indexes.Count != 0) throw new InvalidDataException("The notebook schema is incomplete.");
    }

    internal static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] arguments)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in arguments) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    internal static int Run(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] arguments)
    {
        using var command = Command(connection, transaction, sql, arguments);
        return command.ExecuteNonQuery();
    }

    internal static T? Scalar<T>(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] arguments)
    {
        using var command = Command(connection, transaction, sql, arguments);
        var result = command.ExecuteScalar();
        return result is null or DBNull ? default : (T)result;
    }

    internal static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value);

    internal static (int Version, byte[] Bytes) EncodeElement<T>(T value, bool compress, int limit)
    {
        var raw = Encode(value);
        if (raw.Length > limit) throw new InvalidDataException("This editable element exceeds the supported payload size.");
        if (!compress || raw.Length < 256) return (1, raw);
        var buffer = new byte[raw.Length];
        if (!BrotliEncoder.TryCompress(raw, buffer.AsSpan(4), out var written, quality: 2, window: 17)) return (1, raw);
        BinaryPrimitives.WriteInt32LittleEndian(buffer, raw.Length);
        return (2, buffer.AsSpan(0, written + 4).ToArray());
    }

    internal static T DecodeElement<T>(byte[] payload, int version, int limit)
    {
        if (version == 1) return Decode<T>(payload, limit);
        if (version != 2 || payload.Length <= 4 || payload.Length > limit)
            throw new InvalidDataException("The page contains an unsupported element format.");
        var rawLength = BinaryPrimitives.ReadInt32LittleEndian(payload);
        if (rawLength is < 1 || rawLength > limit) throw new InvalidDataException("A compressed element exceeds the supported size.");
        var raw = new byte[rawLength];
        if (!BrotliDecoder.TryDecompress(payload.AsSpan(4), raw, out var written) || written != rawLength)
            throw new InvalidDataException("The compressed element is damaged.");
        return Decode<T>(raw, limit);
    }

    internal static T Decode<T>(byte[] payload, int limit = 64 * 1024 * 1024)
    {
        if (payload.Length > limit) throw new InvalidDataException("An editable payload is larger than the supported limit.");
        try { return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("An editable payload is missing."); }
        catch (JsonException exception) { throw new InvalidDataException("An editable payload could not be read.", exception); }
    }

    internal static string Id(Guid id) => id.ToString("D");
    internal static Guid ParseId(string id) => Guid.TryParseExact(id, "D", out var value) ? value : throw new InvalidDataException("The notebook contains an invalid identifier.");
    internal static string? FormatDate(DateTimeOffset? value) => value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    internal static DateTimeOffset ParseDate(string text) => DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
        ? value : throw new InvalidDataException("The notebook contains an invalid timestamp.");
    internal static string? NullableText(IDataRecord row, int index) => row.IsDBNull(index) ? null : row.GetString(index);
    internal static string RequiredText(IDataRecord row, int index) => NullableText(row, index)
        ?? throw new InvalidDataException("A required notebook field is missing.");
    internal static DateTimeOffset? NullableDate(IDataRecord row, int index) => NullableText(row, index) is { } text ? ParseDate(text) : null;

    private const string VersionOne = """
        CREATE TABLE notebook (
            singleton INTEGER PRIMARY KEY CHECK(singleton=1), id TEXT NOT NULL UNIQUE,
            title TEXT NOT NULL, modified_at TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision>=0), last_page_id TEXT
        ) STRICT;
        CREATE TABLE pages (
            id TEXT PRIMARY KEY, position INTEGER NOT NULL, title TEXT NOT NULL, width REAL NOT NULL, height REAL NOT NULL,
            background INTEGER NOT NULL, deleted_at TEXT, zoom REAL, pan_x REAL, pan_y REAL
        ) STRICT;
        CREATE INDEX pages_position ON pages(position);
        CREATE TABLE assets (
            hash TEXT PRIMARY KEY, mime TEXT NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL,
            bytes BLOB NOT NULL CHECK(length(bytes) BETWEEN 1 AND 52428800)
        ) STRICT;
        CREATE TABLE elements (
            page_id TEXT NOT NULL REFERENCES pages(id) ON DELETE CASCADE, id TEXT NOT NULL, z INTEGER NOT NULL,
            kind INTEGER NOT NULL, payload_version INTEGER NOT NULL, payload BLOB NOT NULL,
            asset_hash TEXT REFERENCES assets(hash), PRIMARY KEY(page_id,id)
        ) STRICT;
        CREATE INDEX elements_page_order ON elements(page_id,z);
        CREATE TABLE pending_strokes (
            id TEXT PRIMARY KEY, page_id TEXT NOT NULL REFERENCES pages(id) ON DELETE CASCADE,
            started_at TEXT NOT NULL, style BLOB NOT NULL
        ) STRICT;
        CREATE TABLE pending_chunks (
            stroke_id TEXT NOT NULL REFERENCES pending_strokes(id) ON DELETE CASCADE,
            start_point INTEGER NOT NULL, end_point INTEGER NOT NULL CHECK(end_point>start_point), points BLOB NOT NULL,
            PRIMARY KEY(stroke_id,start_point)
        ) STRICT;
        CREATE TABLE migrations (version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL) STRICT;
        INSERT INTO migrations(version, applied_at) VALUES(1, strftime('%Y-%m-%dT%H:%M:%fZ','now'));
        PRAGMA user_version=1;
        """;
}
