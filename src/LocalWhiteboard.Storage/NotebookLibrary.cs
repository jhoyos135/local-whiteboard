using System.Globalization;
using System.Text.Json;
using LocalWhiteboard.Core;
using Microsoft.Data.Sqlite;
using static LocalWhiteboard.Storage.SqliteFormat;

namespace LocalWhiteboard.Storage;

public sealed record LibraryEntry(Guid Id, string Title, DateTimeOffset ModifiedUtc, DateTimeOffset? DeletedAt,
    Guid? LastPageId, string DatabasePath, string? Error = null);

public enum BackupKind { Hourly, Daily, Manual, PreMigration }

public sealed record BackupEntry(string Path, DateTimeOffset CreatedUtc, long Bytes, BackupKind Kind);

public sealed class NotebookLibrary
{
    public const long AutomaticBackupCapBytes = 2L * 1024 * 1024 * 1024;
    private const string BackupTimestampFormat = "yyyyMMdd'T'HHmmssfffffff'Z'";
    private static readonly TimeSpan AutomaticHourlyPeriod = TimeSpan.FromHours(24);
    private readonly string notebookDirectory;
    private readonly string backupDirectory;
    private readonly string catalogPath;
    private readonly object backupLock = new();
    private VerifiedAutomaticBackup? verifiedAutomaticBackup;

    public NotebookLibrary(string? root = null)
    {
        Root = Path.GetFullPath(root ?? DefaultRoot);
        notebookDirectory = Path.Combine(Root, "Notebooks");
        backupDirectory = Path.Combine(Root, "Backups");
        CacheDirectory = Path.Combine(Root, "Cache");
        catalogPath = Path.Combine(CacheDirectory, "library.json");
        Directory.CreateDirectory(notebookDirectory);
        Directory.CreateDirectory(CacheDirectory);
    }

    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalWhiteboard");
    public string Root { get; }
    public string CacheDirectory { get; }

    public IReadOnlyList<LibraryEntry> List()
    {
        var oldCatalog = ReadCatalog();
        var newCatalog = new Dictionary<Guid, CatalogRecord>();
        foreach (var folder in Directory.EnumerateDirectories(notebookDirectory))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder), "D", out var id)) continue;
            var path = Path.Combine(folder, "notebook.db");
            var stamp = Stamp(path);
            if (stamp is not null && oldCatalog.TryGetValue(id, out var cached) && cached.Stamp == stamp)
            {
                newCatalog[id] = cached with { Entry = cached.Entry with { Id = id, DatabasePath = path } };
                continue;
            }
            LibraryEntry entry;
            try
            {
                var notebook = new NotebookDatabase(this, id, path).Load();
                entry = new LibraryEntry(id, notebook.Title, notebook.ModifiedUtc, notebook.DeletedAt, notebook.LastPageId, path);
            }
            catch (Exception failure) when (IsDataFailure(failure))
            {
                var title = oldCatalog.TryGetValue(id, out var previous) ? previous.Entry.Title : $"Unreadable notebook ({id.ToString("N")[..8]})";
                entry = new LibraryEntry(id, title, DateTimeOffset.MinValue, null, null, path, failure.Message);
            }
            newCatalog[id] = new CatalogRecord(stamp, entry);
        }
        if (newCatalog.Count != oldCatalog.Count || newCatalog.Any(item => !oldCatalog.TryGetValue(item.Key, out var record) || record != item.Value))
            WriteCatalog(newCatalog);
        return newCatalog.Values.Select(item => item.Entry).OrderByDescending(item => item.ModifiedUtc).ThenBy(item => item.Title).ToArray();
    }

    public NotebookDatabase Create(string title, PageLayout layout = PageLayout.Paper)
    {
        var id = Guid.NewGuid();
        var page = layout switch
        {
            PageLayout.Paper => Page.Create("Page 1"),
            PageLayout.Canvas => Page.CreateCanvas("Page 1"),
            _ => throw new ArgumentOutOfRangeException(nameof(layout))
        };
        var notebook = new Notebook(id, title, DateTimeOffset.UtcNow, 0, page.Id, [page]);
        DocumentValidation.ValidateNotebook(notebook);
        return Stage(id, path =>
        {
            SqliteFormat.Create(path);
            using var connection = Connect(path, writable: true);
            NotebookDatabase.Commit(connection, new NotebookWrite(notebook), new Dictionary<Guid, Scene>());
            Verify(connection);
        });
    }

    public NotebookDatabase Open(Guid id)
    {
        var path = DatabasePath(id);
        if (!File.Exists(path)) throw new FileNotFoundException("The notebook database is missing from its library folder.", path);
        using (var connection = Connect(path))
        {
            var version = ReadVersion(connection);
            VerifySchema(connection);
            if (version == SqliteFormat.Version && string.Equals(Scalar<string>(connection, null, "PRAGMA journal_mode"), "wal", StringComparison.OrdinalIgnoreCase))
                return new NotebookDatabase(this, id, path);
        }
        using (AcquireWriter(id))
            EnsureManaged(path, () => TakeBackup(new NotebookDatabase(this, id, path), BackupKind.PreMigration));
        return new NotebookDatabase(this, id, path);
    }

    public NotebookDatabase Import(string source)
    {
        var filename = Path.GetFileNameWithoutExtension(source);
        if (!File.Exists(source)) throw new FileNotFoundException("The editable notebook file does not exist.", source);
        if (new FileInfo(source).Length > 32L * 1024 * 1024 * 1024)
            throw new InvalidDataException($"'{filename}' exceeds the supported notebook size.");
        var header = new byte[16];
        using (var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (stream.Length < 100) throw new InvalidDataException("The source is not a complete notebook database.");
            stream.ReadExactly(header);
        }
        if (!header.AsSpan().SequenceEqual("SQLite format 3\0"u8)) throw new InvalidDataException("The source is not a Local Whiteboard notebook file.");
        return ImportCopy(source, null, validateContent: true);
    }

    public NotebookDatabase Duplicate(Guid id, string? title = null)
    {
        var source = Open(id);
        return ImportCopy(source.Path, title ?? CopyTitle(source.Load().Title, " (copy)"), validateContent: false);
    }

    public NotebookDatabase RestoreBackup(string source)
    {
        using var connection = Connect(source);
        var original = NotebookDatabase.ReadNotebook(connection, null);
        return ImportCopy(source, CopyTitle(original.Title, " (recovered)"), validateContent: true);
    }

    public void SetTrash(Guid id, bool deleted)
    {
        var database = Open(id);
        using var lease = AcquireWriter(id);
        var notebook = database.Load();
        if ((notebook.DeletedAt is not null) == deleted) return;
        var now = DateTimeOffset.UtcNow;
        var updated = notebook with { DeletedAt = deleted ? now : null, ModifiedUtc = now, Revision = checked(notebook.Revision + 1) };
        database.Commit(new NotebookWrite(updated), new Dictionary<Guid, Scene>());
    }

    public IReadOnlyList<BackupEntry> ListBackups(Guid id) => FindBackups(id, DateTimeOffset.UtcNow).ToArray();

    public void DeleteBackup(Guid id, string path)
    {
        lock (backupLock)
        {
            var backups = ListBackups(id);
            var fullPath = Path.GetFullPath(path);
            var entry = backups.FirstOrDefault(item => string.Equals(item.Path, fullPath, StringComparison.OrdinalIgnoreCase));
            if (entry is null) throw new FileNotFoundException("The file is not a managed backup for this notebook.", fullPath);
            var latestVerified = LatestVerifiedBackup(id, backups);
            if (latestVerified is null || latestVerified == entry)
                throw new IOException("Keep the latest verified backup available for notebook recovery.");
            File.Delete(entry.Path);
        }
    }

    public string PreserveDamagedCopy(Guid id, string? destination = null)
    {
        var source = DatabasePath(id);
        var parent = Path.GetFullPath(destination ?? Path.Combine(Root, "Recovery"));
        var output = Path.Combine(parent, $"{id:D}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        var copied = new List<string>();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var file = source + suffix;
            if (!File.Exists(file)) continue;
            var name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(output, name));
            copied.Add(name);
        }
        if (copied.Count == 0) throw new FileNotFoundException("No notebook database or journal files could be preserved.", source);
        File.WriteAllLines(Path.Combine(output, "READ-ME.txt"),
        [
            "Diagnostic preservation of notebook database files. The original was left in place.",
            "Keep all files in this folder together. This is a forensic copy and has not been verified as a usable backup.",
            $"Notebook folder identity: {id:D}",
            $"Preserved at: {DateTimeOffset.UtcNow:O}",
            $"Files: {string.Join(", ", copied)}"
        ]);
        return output;
    }

    internal FileStream AcquireWriter(Guid id)
    {
        var path = Path.Combine(notebookDirectory, SqliteFormat.Id(id), "writer.lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException exception) { throw new IOException("The notebook is already being edited or its folder is unavailable.", exception); }
    }

    internal string TakeBackup(NotebookDatabase database, BackupKind kind, string? destination = null)
    {
        var now = DateTimeOffset.UtcNow;
        var path = destination is null ? NewBackupPath(database.Id, kind, now) : Path.GetFullPath(destination);
        if (Path.EndsInDirectorySeparator(path) || Directory.Exists(path))
            path = Path.Combine(path, BackupName(kind, now));
        NotebookDatabase.PublishSnapshot(database.Path, path, connection =>
        {
            NotebookDatabase.NormalizePendingSnapshot(connection);
            if (kind != BackupKind.PreMigration) return;
            // Keep the published backup in its original format, after proving that it can be upgraded for restore.
            try { Migrate(connection, ReadVersion(connection), commit: false); }
            catch (SqliteException exception) when (exception.SqliteErrorCode is 1 or 19)
            {
                throw new InvalidDataException("The existing database schema cannot be upgraded safely.", exception);
            }
        }, replace: destination is not null, validateContent: true);
        return path;
    }

    internal string? TakeAutomaticBackup(NotebookDatabase database)
    {
        lock (backupLock)
        {
            var now = DateTimeOffset.UtcNow;
            var latest = FindBackups(database.Id, now).FirstOrDefault(IsRoutine);
            if (latest is not null && VerifiedAutomaticRevision(database.Id, latest) is { } backupRevision)
            {
                var thisHour = latest.CreatedUtc.UtcDateTime.Date == now.UtcDateTime.Date && latest.CreatedUtc.Hour == now.Hour;
                if (thisHour || backupRevision >= database.Load().Revision) return null;
            }
            var path = TakeBackup(database, BackupKind.Hourly);
            RotateBackups(now);
            return path;
        }
    }

    private NotebookDatabase ImportCopy(string source, string? title, bool validateContent)
    {
        var id = Guid.NewGuid();
        return Stage(id, stagingPath =>
        {
            var temp = Path.ChangeExtension(stagingPath, ".lwb");
            NotebookDatabase.PublishSnapshot(source, temp, connection =>
            {
                var format = ReadVersion(connection);
                if (format < SqliteFormat.Version) Migrate(connection, format);
                var original = NotebookDatabase.ReadNotebook(connection, null);
                if (!validateContent) NotebookDatabase.NormalizePendingSnapshot(connection);
                var updated = original with { Id = id, Title = title ?? original.Title, ModifiedUtc = DateTimeOffset.UtcNow, DeletedAt = null };
                DocumentValidation.ValidateNotebook(updated);
                Run(connection, null, "UPDATE notebook SET id=$id,title=$title,modified_at=$modified,deleted_at=NULL WHERE singleton=1",
                    ("$id", SqliteFormat.Id(id)), ("$title", updated.Title), ("$modified", FormatDate(updated.ModifiedUtc)));
            }, validateContent: validateContent);
            File.Move(temp, stagingPath);
        });
    }

    private NotebookDatabase Stage(Guid id, Action<string> create)
    {
        var staging = Path.Combine(notebookDirectory, $".staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        var file = Path.Combine(staging, "notebook.db");
        try
        {
            create(file);
            EnsureManaged(file, () => throw new InvalidOperationException("Staging must use the current notebook format."));
            Directory.Move(staging, Path.GetDirectoryName(DatabasePath(id))!);
            return new NotebookDatabase(this, id, DatabasePath(id));
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try
                {
                    foreach (var temporary in Directory.EnumerateFiles(staging)) File.Delete(temporary);
                    Directory.Delete(staging);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void RotateBackups(DateTimeOffset now)
    {
        var remaining = new List<(Guid NotebookId, BackupEntry Snapshot)>();
        var retainedVerified = new Dictionary<Guid, BackupEntry?>();
        foreach (var folder in Directory.EnumerateDirectories(backupDirectory))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder), "D", out var id)) continue;
            var snapshots = FindBackups(id, now).Where(IsRoutine).ToList();
            var hours = new HashSet<(DateOnly, int)>();
            var days = new HashSet<DateOnly>();
            foreach (var snapshot in snapshots)
            {
                var day = DateOnly.FromDateTime(snapshot.CreatedUtc.UtcDateTime);
                var inHourlyWindow = now - snapshot.CreatedUtc < AutomaticHourlyPeriod;
                var retain = inHourlyWindow ? hours.Add((day, snapshot.CreatedUtc.Hour))
                    : days.Count < 7 && days.Add(day);
                if (retain || !CanRemove(id, snapshot, snapshots)) remaining.Add((id, snapshot));
                else File.Delete(snapshot.Path);
            }
        }
        var totalBytes = remaining.Sum(item => item.Snapshot.Bytes);
        if (totalBytes <= AutomaticBackupCapBytes) return;
        var byNotebook = remaining.GroupBy(item => item.NotebookId)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Snapshot).ToArray());
        foreach (var (id, candidate) in remaining.OrderBy(item => item.Snapshot.CreatedUtc))
        {
            if (totalBytes <= AutomaticBackupCapBytes) break;
            if (!CanRemove(id, candidate, byNotebook[id])) continue;
            File.Delete(candidate.Path);
            totalBytes -= candidate.Bytes;
        }

        bool CanRemove(Guid id, BackupEntry candidate, IEnumerable<BackupEntry> snapshots)
        {
            if (!retainedVerified.TryGetValue(id, out var verified))
            {
                verified = LatestVerifiedBackup(id, snapshots);
                retainedVerified[id] = verified;
            }
            return verified is not null && verified != candidate;
        }
    }

    private static BackupEntry? LatestVerifiedBackup(Guid id, IEnumerable<BackupEntry> snapshots) =>
        snapshots.FirstOrDefault(snapshot => VerifiedBackupRevision(id, snapshot.Path) is not null);

    private static long? VerifiedBackupRevision(Guid id, string path)
    {
        try
        {
            var saved = NotebookDatabase.ReadVerifiedSnapshot(path);
            return saved.Id == id ? saved.Revision : null;
        }
        catch (Exception failure) when (IsDataFailure(failure)) { return null; }
    }

    private long? VerifiedAutomaticRevision(Guid id, BackupEntry latest)
    {
        var stamp = Stamp(latest.Path);
        if (stamp is null) return null;
        if (verifiedAutomaticBackup is { } verified && verified.Path == latest.Path && verified.Stamp == stamp)
            return verified.Revision;
        var revision = VerifiedBackupRevision(id, latest.Path);
        if (revision is not { } value || Stamp(latest.Path) != stamp)
            return null;
        verifiedAutomaticBackup = new VerifiedAutomaticBackup(latest.Path, stamp, value);
        return value;
    }

    private IEnumerable<BackupEntry> FindBackups(Guid id, DateTimeOffset now)
    {
        var folder = Path.Combine(backupDirectory, SqliteFormat.Id(id));
        if (!Directory.Exists(folder)) return [];
        var results = new List<BackupEntry>();
        foreach (var path in Directory.EnumerateFiles(folder, "*.lwb"))
        {
            var parts = Path.GetFileNameWithoutExtension(path).Split('_');
            if (parts.Length < 2 || !DateTimeOffset.TryParseExact(parts[1], BackupTimestampFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created)) continue;
            var kind = parts[0] switch
            {
                "manual" => BackupKind.Manual,
                "premigration" => BackupKind.PreMigration,
                "automatic" when now - created < AutomaticHourlyPeriod => BackupKind.Hourly,
                "automatic" => BackupKind.Daily,
                _ => (BackupKind?)null
            };
            if (kind is { } recognized) results.Add(new BackupEntry(path, created, new FileInfo(path).Length, recognized));
        }
        return results.OrderByDescending(item => item.CreatedUtc);
    }

    private string NewBackupPath(Guid id, BackupKind kind, DateTimeOffset now)
    {
        var root = Path.Combine(backupDirectory, SqliteFormat.Id(id));
        var destination = Path.Combine(root, BackupName(kind, now));
        try { Directory.CreateDirectory(root); }
        catch (Exception error) when (SnapshotDestinationException.IsFileFailure(error))
        {
            throw SnapshotDestinationException.FromFileFailure(destination, error);
        }
        return destination;
    }

    private static string BackupName(BackupKind kind, DateTimeOffset time)
    {
        var prefix = kind switch { BackupKind.PreMigration => "premigration", BackupKind.Manual => "manual", _ => "automatic" };
        var timestamp = time.ToUniversalTime().ToString(BackupTimestampFormat, CultureInfo.InvariantCulture);
        return $"{prefix}_{timestamp}_{Guid.NewGuid():N}.lwb";
    }

    private static bool IsRoutine(BackupEntry entry) => entry.Kind is BackupKind.Hourly or BackupKind.Daily;
    private static bool IsDataFailure(Exception failure) => failure is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException or InvalidOperationException or InvalidCastException or FormatException or OverflowException;
    private string DatabasePath(Guid id) => Path.Combine(notebookDirectory, SqliteFormat.Id(id), "notebook.db");

    private static string CopyTitle(string original, string suffix) => original.Length + suffix.Length <= 250
        ? original + suffix : original[..(250 - suffix.Length)].TrimEnd() + suffix;

    private static FileStamp? Stamp(string path)
    {
        var data = new FileInfo(path);
        if (!data.Exists) return null;
        var wal = new FileInfo(path + "-wal");
        return new FileStamp(data.Length, data.LastWriteTimeUtc, wal.Exists ? wal.Length : 0, wal.LastWriteTimeUtc);
    }

    private Dictionary<Guid, CatalogRecord> ReadCatalog()
    {
        try
        {
            if (!File.Exists(catalogPath) || new FileInfo(catalogPath).Length > 16 * 1024 * 1024) return [];
            using var input = File.OpenRead(catalogPath);
            return JsonSerializer.Deserialize<Dictionary<Guid, CatalogRecord>>(input) ?? [];
        }
        catch (Exception failure) when (failure is JsonException || IsDataFailure(failure)) { return []; }
    }

    private void WriteCatalog(Dictionary<Guid, CatalogRecord> entries)
    {
        var temporary = Path.Combine(CacheDirectory, $"library-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = File.Create(temporary)) JsonSerializer.Serialize(output, entries);
            File.Move(temporary, catalogPath, overwrite: true);
        }
        catch (Exception failure) when (IsDataFailure(failure)) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception failure) when (IsDataFailure(failure)) { }
        }
    }

    private sealed record FileStamp(long Bytes, DateTime ModifiedUtc, long WalBytes, DateTime WalModifiedUtc);
    private sealed record VerifiedAutomaticBackup(string Path, FileStamp Stamp, long Revision);
    private sealed record CatalogRecord(FileStamp? Stamp, LibraryEntry Entry);
}
