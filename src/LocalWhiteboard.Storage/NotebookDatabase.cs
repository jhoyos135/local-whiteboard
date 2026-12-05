using System.Collections.Immutable;
using LocalWhiteboard.Core;
using Microsoft.Data.Sqlite;
using static LocalWhiteboard.Storage.SqliteFormat;

namespace LocalWhiteboard.Storage;

public sealed record NotebookWrite(Notebook Notebook, ImmutableArray<Scene> Scenes = default,
    ImmutableArray<Asset> Assets = default, ImmutableArray<Guid> FinalizedStrokeIds = default);

public sealed record PendingStroke(Guid PageId, Element Stroke);

public sealed record PendingRecovery(IReadOnlyList<PendingStroke> Strokes, IReadOnlySet<Guid> DamagedStrokeIds, int DamagedRecordCount);

public sealed class NotebookDatabase
{
    private const int MaxElementsPerPage = DocumentValidation.MaxElementsPerPage;
    private const int MaxStrokePoints = DocumentValidation.MaxInkPointsPerStroke;
    private const int MaxPages = DocumentValidation.MaxPages;
    private const int MaxElementPayloadBytes = 64 * 1024 * 1024;
    private const int MaxImageBytes = 50 * 1024 * 1024;
    private readonly NotebookLibrary library;

    internal NotebookDatabase(NotebookLibrary library, Guid id, string path)
    {
        this.library = library;
        Id = id;
        Path = path;
    }

    public Guid Id { get; }
    public string Path { get; }

    public Notebook Load()
    {
        using var connection = Connect(Path);
        using var transaction = connection.BeginTransaction(deferred: true);
        var notebook = ReadNotebook(connection, transaction);
        if (notebook.Id != Id) throw new InvalidDataException("The notebook's identifier does not match its library folder.");
        return notebook;
    }

    public Scene LoadPage(Guid pageId)
    {
        using var connection = Connect(Path);
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadScene(connection, transaction, pageId);
    }

    public Asset? LoadAsset(string hash)
    {
        using var connection = Connect(Path);
        return ReadAsset(connection, null, hash);
    }

    public IReadOnlyList<PendingStroke> LoadPending()
    {
        using var connection = Connect(Path);
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadPending(connection, transaction, tolerateDamage: false).Strokes;
    }

    public PendingRecovery InspectPending()
    {
        using var connection = Connect(Path);
        using var transaction = connection.BeginTransaction(deferred: true);
        return ReadPending(connection, transaction, tolerateDamage: true);
    }

    public NotebookSaveQueue StartWriter() => new(this, library.AcquireWriter(Id));

    public string Backup(string? destination = null) => library.TakeBackup(this, BackupKind.Manual, destination);

    public string PreserveDamagedCopy(string? destination = null) => library.PreserveDamagedCopy(Id, destination);

    public void Export(string destination) => PublishSnapshot(Path, destination, NormalizePendingSnapshot, validateContent: true);

    internal string? RunAutomaticBackup() => library.TakeAutomaticBackup(this);

    internal static Notebook ReadNotebook(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var version = ReadVersion(connection, transaction);
        var deletedColumn = version >= 2 ? "deleted_at" : "NULL";
        var layoutColumn = version >= 3 ? "layout" : "0";
        using var metadata = Command(connection, transaction, $"""
            SELECT CASE WHEN octet_length(id)>36 THEN '' ELSE id END,
                   CASE WHEN octet_length(title)>1000 THEN '' ELSE title END,
                   CASE WHEN octet_length(modified_at)>40 THEN '' ELSE modified_at END,
                   revision, CASE WHEN octet_length(last_page_id)>36 THEN '' ELSE last_page_id END,
                   CASE WHEN octet_length({deletedColumn})>40 THEN '' ELSE {deletedColumn} END
            FROM notebook WHERE singleton=1
            """);
        Guid id;
        string title;
        DateTimeOffset modified;
        long revision;
        Guid? lastPageId;
        DateTimeOffset? deletedAt;
        using (var row = metadata.ExecuteReader())
        {
            if (!row.Read()) throw new InvalidDataException("The notebook has no metadata.");
            id = ParseId(RequiredText(row, 0));
            title = RequiredText(row, 1);
            modified = ParseDate(RequiredText(row, 2));
            revision = row.GetInt64(3);
            lastPageId = NullableText(row, 4) is { } lastPage ? ParseId(lastPage) : null;
            deletedAt = NullableDate(row, 5);
        }
        var pages = ImmutableArray.CreateBuilder<Page>();
        using var pageQuery = Command(connection, transaction, $"""
            SELECT CASE WHEN octet_length(id)>36 THEN '' ELSE id END,
                   CASE WHEN octet_length(title)>1000 THEN '' ELSE title END, width,height,background,
                   CASE WHEN octet_length(deleted_at)>40 THEN '' ELSE deleted_at END, zoom,pan_x,pan_y,position,{layoutColumn}
            FROM pages ORDER BY position,id LIMIT 10001
            """);
        using var pageRow = pageQuery.ExecuteReader();
        while (pageRow.Read())
        {
            if (pages.Count >= MaxPages || pageRow.GetInt32(9) != pages.Count)
                throw new InvalidDataException("The notebook's page order is invalid or its page count exceeds the limit.");
            var layout = pageRow.GetInt64(10);
            if (layout != (long)PageLayout.Paper && layout != (long)PageLayout.Canvas)
                throw new InvalidDataException("A page uses an unsupported layout.");
            var viewport = pageRow.IsDBNull(6) ? null : new Viewport(pageRow.GetDouble(6), pageRow.GetDouble(7), pageRow.GetDouble(8));
            pages.Add(new Page(ParseId(RequiredText(pageRow, 0)), RequiredText(pageRow, 1), pageRow.GetDouble(2), pageRow.GetDouble(3),
                (PaperBackground)pageRow.GetInt32(4), NullableDate(pageRow, 5), viewport, (PageLayout)layout));
        }
        var notebook = new Notebook(id, title, modified, revision, lastPageId, pages.ToImmutable(), deletedAt);
        ValidateUsableNotebook(notebook);
        return notebook;
    }

    internal static Scene ReadScene(SqliteConnection connection, SqliteTransaction? transaction, Guid pageId)
    {
        var page = SqliteFormat.Id(pageId);
        if (Scalar<long>(connection, transaction, "SELECT count(*) FROM pages WHERE id=$page", ("$page", page)) != 1)
            throw new FileNotFoundException("This page is not in the notebook.");
        using var query = Command(connection, transaction, """
            SELECT CASE WHEN octet_length(id)>36 THEN '' ELSE id END,kind,z,payload_version,
                   CASE WHEN octet_length(asset_hash)>64 THEN '' ELSE asset_hash END,
                   CASE WHEN length(payload)<=$limit THEN payload END
            FROM elements WHERE page_id=$page ORDER BY z,id LIMIT 100001
            """, ("$page", page), ("$limit", MaxElementPayloadBytes));
        using var row = query.ExecuteReader();
        var elements = ImmutableArray.CreateBuilder<Element>();
        var pointCount = 0;
        while (row.Read())
        {
            if (elements.Count >= MaxElementsPerPage || row.GetInt32(2) != elements.Count || row.IsDBNull(5))
                throw new InvalidDataException("The page contains too many elements, an invalid stacking order, or an unsupported element format.");
            var element = DecodeElement<Element>((byte[])row.GetValue(5), row.GetInt32(3), MaxElementPayloadBytes);
            if (element.Id != ParseId(RequiredText(row, 0)) || (int)element.Kind != row.GetInt32(1) || element.Image?.AssetHash != NullableText(row, 4))
                throw new InvalidDataException("An element does not match its stored identity or image reference.");
            DocumentValidation.ValidateElement(element);
            pointCount += element.Ink?.Points.Length ?? 0;
            if (pointCount > DocumentValidation.MaxInkPointsPerPage) throw new InvalidDataException("The page exceeds the supported ink point limit.");
            elements.Add(element);
        }
        return new Scene(pageId, elements.ToImmutable());
    }

    private static Asset? ReadAsset(SqliteConnection connection, SqliteTransaction? transaction, string hash)
    {
        if (!DocumentValidation.IsAssetHash(hash)) throw new InvalidDataException("An embedded image identifier is invalid.");
        using var query = Command(connection, transaction, """
            SELECT CASE WHEN octet_length(mime)>32 THEN '' ELSE mime END,
                   width,height,CASE WHEN length(bytes) BETWEEN 1 AND $limit THEN bytes END
            FROM assets WHERE hash=$hash
            """, ("$hash", hash), ("$limit", MaxImageBytes));
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        if (row.IsDBNull(3)) throw new InvalidDataException("An embedded image exceeds the supported size limit.");
        var asset = new Asset(hash, RequiredText(row, 0), row.GetInt32(1), row.GetInt32(2), (byte[])row.GetValue(3));
        DocumentValidation.ValidateAsset(asset);
        return asset;
    }

    private static PendingRecovery ReadPending(SqliteConnection connection, SqliteTransaction transaction, bool tolerateDamage)
    {
        using var query = Command(connection, transaction, """
            SELECT CASE WHEN octet_length(id)>36 THEN '' ELSE id END,
                   CASE WHEN octet_length(page_id)>36 THEN '' ELSE page_id END,
                   CASE WHEN length(style)<=8192 THEN style END,
                   EXISTS(SELECT 1 FROM pages WHERE pages.id=pending_strokes.page_id)
            FROM pending_strokes
            WHERE NOT EXISTS (SELECT 1 FROM elements WHERE elements.id=pending_strokes.id AND elements.page_id=pending_strokes.page_id)
            ORDER BY started_at,id LIMIT 10001
            """);
        var styles = new List<(Guid PageId, Element Stroke)>();
        var damagedIds = new HashSet<Guid>();
        var damagedCount = 0;
        using (var row = query.ExecuteReader())
        {
            var inspected = 0;
            while (row.Read())
            {
                if (++inspected > 10_000)
                {
                    if (!tolerateDamage) throw new InvalidDataException("The notebook contains too many interrupted strokes.");
                    damagedCount++;
                    break;
                }
                Guid? strokeId = null;
                try
                {
                    strokeId = ParseId(RequiredText(row, 0));
                    var pageId = ParseId(RequiredText(row, 1));
                    if (pageId == Guid.Empty || row.IsDBNull(2) || row.GetInt64(3) == 0)
                        throw new InvalidDataException("An interrupted stroke's style or page is invalid.");
                    var stroke = Decode<Element>((byte[])row.GetValue(2), 8192);
                    if (stroke.Id != strokeId || stroke.Kind != ElementKind.Ink || stroke.Ink is not { } ink || ink.Points.IsDefault || !ink.Points.IsEmpty)
                        throw new InvalidDataException("An interrupted stroke does not match its stored identity or style.");
                    styles.Add((pageId, stroke));
                }
                catch (InvalidDataException) when (tolerateDamage)
                {
                    if (strokeId is { } known) damagedIds.Add(known);
                    damagedCount++;
                }
            }
        }
        var pending = new List<PendingStroke>(styles.Count);
        foreach (var (pageId, stroke) in styles)
        {
            using var chunkQuery = Command(connection, transaction, """
                SELECT start_point,end_point,CASE WHEN length(points)<=$limit THEN points END
                FROM pending_chunks WHERE stroke_id=$id ORDER BY start_point
                """, ("$id", SqliteFormat.Id(stroke.Id)), ("$limit", MaxElementPayloadBytes));
            using var chunk = chunkQuery.ExecuteReader();
            var points = ImmutableArray.CreateBuilder<InkPoint>();
            try
            {
                while (chunk.Read())
                {
                    var start = chunk.GetInt64(0);
                    var end = chunk.GetInt64(1);
                    if (start != points.Count || end <= start || end > MaxStrokePoints || chunk.IsDBNull(2))
                        throw new InvalidDataException("An interrupted stroke has a gap or exceeds the supported recovery limits.");
                    var tail = Decode<ImmutableArray<InkPoint>>((byte[])chunk.GetValue(2));
                    if (tail.IsDefault || tail.Length != end - start) throw new InvalidDataException("An interrupted stroke has an invalid point chunk.");
                    DocumentValidation.ValidateElement(stroke with { Ink = stroke.Ink! with { Points = tail } });
                    points.AddRange(tail);
                }
                if (points.Count == 0) throw new InvalidDataException("An interrupted stroke is missing its first point chunk.");
            }
            catch (InvalidDataException) when (tolerateDamage)
            {
                damagedIds.Add(stroke.Id);
                damagedCount++;
            }
            if (points.Count == 0) continue;
            var recovered = stroke with
            {
                Bounds = damagedIds.Contains(stroke.Id) ? DocumentGeometry.GetStrokeBounds(points, stroke.Ink!.Width) : stroke.Bounds,
                Ink = stroke.Ink! with { Points = points.ToImmutable() }
            };
            pending.Add(new PendingStroke(pageId, recovered));
        }
        return new PendingRecovery(pending, damagedIds, damagedCount);
    }

    internal void Commit(NotebookWrite job, IDictionary<Guid, Scene> recentPages)
    {
        using var connection = Connect(Path, writable: true);
        Commit(connection, job, recentPages);
    }

    internal static void Commit(SqliteConnection connection, NotebookWrite job, IDictionary<Guid, Scene> recentPages,
        bool allowAlreadyCommitted = false, Notebook? lastKnown = null)
    {
        var notebook = job.Notebook;
        ValidateUsableNotebook(notebook);
        if (!job.Scenes.IsDefaultOrEmpty && job.Scenes.Select(scene => scene.PageId).Distinct().Count() != job.Scenes.Length)
            throw new InvalidDataException("An edit contained more than one snapshot of the same page.");
        using var transaction = connection.BeginTransaction();
        var previous = Scalar<long>(connection, transaction, "SELECT coalesce((SELECT revision FROM notebook WHERE singleton=1),-1)");
        if (allowAlreadyCommitted && notebook.Revision <= previous) return;
        if (notebook.Revision != previous + 1) throw new InvalidOperationException("The save does not follow the last committed revision.");
        var existingId = Scalar<string>(connection, transaction,
            "SELECT CASE WHEN octet_length(id)>36 THEN '' ELSE id END FROM notebook WHERE singleton=1");
        if (existingId is not null && ParseId(existingId) != notebook.Id) throw new InvalidOperationException("A save cannot change the notebook identifier.");
        var committedNotebook = lastKnown?.Revision == previous ? lastKnown : previous < 0 ? null : ReadNotebook(connection, transaction);
        var previousPages = committedNotebook is null ? new Dictionary<Guid, (Page Page, int Index)>() :
            committedNotebook.Pages.Select((page, index) => (page, index)).ToDictionary(item => item.page.Id);
        UpsertNotebook(connection, transaction, notebook);
        WritePages(connection, transaction, notebook, previousPages);
        if (!job.Assets.IsDefaultOrEmpty)
        {
            foreach (var asset in job.Assets)
            {
                DocumentValidation.ValidateAsset(asset);
                Run(connection, transaction, """
                    INSERT INTO assets(hash,mime,width,height,bytes) VALUES($hash,$mime,$width,$height,$bytes)
                    ON CONFLICT(hash) DO NOTHING
                    """, ("$hash", asset.Hash), ("$mime", asset.MimeType), ("$width", asset.Width), ("$height", asset.Height), ("$bytes", asset.Bytes));
            }
        }
        if (!job.Scenes.IsDefaultOrEmpty)
        {
            foreach (var scene in job.Scenes)
            {
                var hasCachedPage = recentPages.TryGetValue(scene.PageId, out var cached);
                var past = cached ?? ReadScene(connection, transaction, scene.PageId);
                WriteScene(connection, transaction, scene, past, compareLoadedInk: !hasCachedPage);
            }
        }
        if (!job.FinalizedStrokeIds.IsDefaultOrEmpty)
        {
            foreach (var id in job.FinalizedStrokeIds)
                Run(connection, transaction, "DELETE FROM pending_strokes WHERE id=$id", ("$id", SqliteFormat.Id(id)));
        }
        transaction.Commit();
        foreach (var obsolete in previousPages.Keys.Except(notebook.Pages.Select(page => page.Id))) recentPages.Remove(obsolete);
        if (job.Scenes.IsDefaultOrEmpty) return;
        foreach (var scene in job.Scenes)
        {
            recentPages.Remove(scene.PageId);
            recentPages[scene.PageId] = scene;
        }
        while (recentPages.Count > 3) recentPages.Remove(recentPages.Keys.First());
    }

    private static void UpsertNotebook(SqliteConnection connection, SqliteTransaction transaction, Notebook notebook) =>
        Run(connection, transaction, """
            INSERT INTO notebook(singleton,id,title,modified_at,revision,last_page_id,deleted_at)
            VALUES(1,$id,$title,$modified,$revision,$last,$deleted)
            ON CONFLICT(singleton) DO UPDATE SET title=excluded.title,modified_at=excluded.modified_at,revision=excluded.revision,
                last_page_id=excluded.last_page_id,deleted_at=excluded.deleted_at
            """, ("$id", SqliteFormat.Id(notebook.Id)), ("$title", notebook.Title), ("$modified", FormatDate(notebook.ModifiedUtc)),
            ("$revision", notebook.Revision), ("$last", notebook.LastPageId?.ToString("D")), ("$deleted", FormatDate(notebook.DeletedAt)));

    private static void ValidateUsableNotebook(Notebook notebook)
    {
        DocumentValidation.ValidateNotebook(notebook);
        if (!notebook.Pages.Any(page => page.DeletedAt is null))
            throw new InvalidDataException("The notebook does not contain an active page.");
    }

    private static void WritePages(SqliteConnection connection, SqliteTransaction transaction, Notebook notebook,
        Dictionary<Guid, (Page Page, int Index)> previousPages)
    {
        for (var index = 0; index < notebook.Pages.Length; index++)
        {
            var page = notebook.Pages[index];
            if (previousPages.TryGetValue(page.Id, out var past) && past.Page == page && past.Index == index) continue;
            Run(connection, transaction, """
                INSERT INTO pages(id,position,title,width,height,background,deleted_at,zoom,pan_x,pan_y,layout)
                VALUES($id,$position,$title,$width,$height,$background,$deleted,$zoom,$panX,$panY,$layout)
                ON CONFLICT(id) DO UPDATE SET position=excluded.position,title=excluded.title,width=excluded.width,height=excluded.height,
                    background=excluded.background,deleted_at=excluded.deleted_at,zoom=excluded.zoom,pan_x=excluded.pan_x,pan_y=excluded.pan_y,
                    layout=excluded.layout
                """, ("$id", SqliteFormat.Id(page.Id)), ("$position", index), ("$title", page.Title), ("$width", page.Width),
                ("$height", page.Height), ("$background", (int)page.Background), ("$deleted", FormatDate(page.DeletedAt)),
                ("$zoom", page.Viewport?.Zoom), ("$panX", page.Viewport?.PanX), ("$panY", page.Viewport?.PanY), ("$layout", (int)page.Layout));
        }
        var remaining = notebook.Pages.Select(page => page.Id).ToHashSet();
        foreach (var removed in previousPages.Keys.Where(id => !remaining.Contains(id)))
            Run(connection, transaction, "DELETE FROM pages WHERE id=$id", ("$id", SqliteFormat.Id(removed)));
    }

    private static void WriteScene(SqliteConnection connection, SqliteTransaction transaction, Scene current, Scene previous, bool compareLoadedInk)
    {
        if (current.Elements.IsDefault || current.Elements.Length > MaxElementsPerPage)
            throw new InvalidDataException("The editable page exceeds the supported element limit.");
        var previousElements = previous.Elements.Select((element, index) => (element, index)).ToDictionary(item => item.element.Id);
        var remaining = new HashSet<Guid>();
        var page = SqliteFormat.Id(current.PageId);
        var pointCount = 0;
        for (var index = 0; index < current.Elements.Length; index++)
        {
            var element = current.Elements[index];
            if (!remaining.Add(element.Id)) throw new InvalidDataException("The page has duplicate element identifiers.");
            pointCount += element.Ink?.Points.Length ?? 0;
            if (pointCount > DocumentValidation.MaxInkPointsPerPage) throw new InvalidDataException("The editable page exceeds the ink point limit.");
            var id = SqliteFormat.Id(element.Id);
            if (previousElements.TryGetValue(element.Id, out var old) &&
                (old.element == element || compareLoadedInk && SameLoadedInk(old.element, element)))
            {
                if (old.index != index)
                    Run(connection, transaction, "UPDATE elements SET z=$z WHERE page_id=$page AND id=$id", ("$page", page), ("$id", id), ("$z", index));
                continue;
            }
            DocumentValidation.ValidateElement(element);
            var (version, payload) = EncodeElement(element, element.Kind == ElementKind.Ink, MaxElementPayloadBytes);
            Run(connection, transaction, """
                INSERT INTO elements(page_id,id,z,kind,payload_version,payload,asset_hash)
                VALUES($page,$id,$z,$kind,$version,$payload,$asset)
                ON CONFLICT(page_id,id) DO UPDATE SET z=excluded.z,kind=excluded.kind,payload_version=excluded.payload_version,
                    payload=excluded.payload,asset_hash=excluded.asset_hash
                """, ("$page", page), ("$id", id), ("$z", index), ("$kind", (int)element.Kind), ("$version", version),
                ("$payload", payload), ("$asset", element.Image?.AssetHash));
        }
        foreach (var removed in previousElements.Keys.Where(id => !remaining.Contains(id)))
            Run(connection, transaction, "DELETE FROM elements WHERE page_id=$page AND id=$id", ("$page", page), ("$id", SqliteFormat.Id(removed)));
    }

    private static bool SameLoadedInk(Element previous, Element current)
    {
        if (previous.Ink is not { } saved || current.Ink is not { } edited || saved.Points.Length != edited.Points.Length)
            return false;

        // Independent reads create separate immutable arrays. Keep record equality for the style and geometry.
        return (previous with { Ink = saved with { Points = edited.Points } }) == current &&
            saved.Points.AsSpan().SequenceEqual(edited.Points.AsSpan());
    }

    internal void PersistPending(PendingStroke pending)
    {
        using var connection = Connect(Path, writable: true);
        PersistPending(connection, pending);
    }

    internal static void PersistPending(SqliteConnection connection, PendingStroke pending)
    {
        var stroke = pending.Stroke;
        var ink = stroke.Ink ?? throw new InvalidDataException("Recovery data must contain an editable stroke.");
        if (ink.Points.IsDefaultOrEmpty) return;
        if (ink.Points.Length > MaxStrokePoints) throw new InvalidDataException("The interrupted stroke exceeds the supported point count.");
        using var transaction = connection.BeginTransaction();
        var id = SqliteFormat.Id(stroke.Id);
        var pageId = SqliteFormat.Id(pending.PageId);
        if (Scalar<long>(connection, transaction, "SELECT count(*) FROM elements WHERE page_id=$page AND id=$id", ("$page", pageId), ("$id", id)) != 0)
            return;
        var start = (int)Scalar<long>(connection, transaction, "SELECT coalesce(max(end_point),0) FROM pending_chunks WHERE stroke_id=$id", ("$id", id));
        if (start >= ink.Points.Length) return;
        var style = stroke with { Ink = ink with { Points = [] } };
        Run(connection, transaction, """
            INSERT INTO pending_strokes(id,page_id,started_at,style) VALUES($id,$page,$time,$style)
            ON CONFLICT(id) DO UPDATE SET style=excluded.style
            """, ("$id", id), ("$page", pageId), ("$time", FormatDate(DateTimeOffset.UtcNow)), ("$style", Encode(style)));
        var tail = ink.Points[start..];
        DocumentValidation.ValidateElement(stroke with { Ink = ink with { Points = tail } });
        Run(connection, transaction, "INSERT INTO pending_chunks(stroke_id,start_point,end_point,points) VALUES($id,$start,$end,$points)",
            ("$id", id), ("$start", start), ("$end", ink.Points.Length), ("$points", Encode(tail)));
        transaction.Commit();
    }

    internal static void NormalizePendingSnapshot(SqliteConnection connection)
    {
        PendingRecovery recoverable;
        using (var transaction = connection.BeginTransaction())
        {
            recoverable = ReadPending(connection, transaction, tolerateDamage: true);
            if (recoverable.DamagedRecordCount == 0) return;
            Run(connection, transaction, "DELETE FROM pending_strokes");
            transaction.Commit();
        }
        // This connection owns an unpublished copy. Keep complete checkpoints and valid prefixes in it.
        foreach (var stroke in recoverable.Strokes) PersistPending(connection, stroke);
    }

    internal static void PublishSnapshot(string source, string destination, Action<SqliteConnection>? overlay = null,
        bool replace = true, bool validateContent = false)
    {
        var target = System.IO.Path.GetFullPath(destination);
        var folder = System.IO.Path.GetDirectoryName(target) ?? throw new IOException("Choose a notebook file destination.");
        if (string.Equals(System.IO.Path.GetFullPath(source), target, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(System.IO.Path.GetFileName(target), "notebook.db", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose an export filename distinct from a managed notebook database.");
        if (File.Exists(target + "-wal") || File.Exists(target + "-journal") || File.Exists(target + "-shm"))
            throw new IOException("The destination notebook has an open SQLite journal. Choose a different snapshot filename.");
        var temp = System.IO.Path.Combine(folder, $".lwb-{Guid.NewGuid():N}.tmp");
        var ownsTemporary = false;
        try
        {
            using (var from = Connect(source))
            {
                try
                {
                    using var reservation = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    ownsTemporary = true;
                }
                catch (Exception error) when (SnapshotDestinationException.IsFileFailure(error))
                {
                    throw SnapshotDestinationException.FromFileFailure(target, error);
                }

                using var copy = OpenSnapshotDestination(temp, target);
                VerifySchema(from);
                try { from.BackupDatabase(copy); }
                catch (SqliteException error) when (SnapshotDestinationException.IsDatabaseIoFailure(error))
                {
                    if (SnapshotDestinationException.Probe(target, temp, error) is { } destinationError)
                        throw destinationError;
                    throw;
                }

                try
                {
                    var journal = Scalar<string>(copy, null, "PRAGMA journal_mode=DELETE");
                    if (!string.Equals(journal, "delete", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The portable copy could not close its write-ahead journal.");
                    overlay?.Invoke(copy);
                    Verify(copy);
                    var notebook = ReadNotebook(copy, null);
                    if (validateContent) ValidateImportedContent(copy, notebook);
                }
                catch (SqliteException error) when (SnapshotDestinationException.IsDatabaseIoFailure(error))
                {
                    throw SnapshotDestinationException.FromDatabaseFailure(target, temp, error);
                }
            }
            try
            {
                using (var file = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) file.Flush(flushToDisk: true);
                File.Move(temp, target, overwrite: replace);
            }
            catch (Exception error) when (SnapshotDestinationException.IsFileFailure(error))
            {
                throw SnapshotDestinationException.FromFileFailure(target, error);
            }
        }
        finally
        {
            if (ownsTemporary) DeleteTemporary(temp);
        }
    }

    private static SqliteConnection OpenSnapshotDestination(string temp, string target)
    {
        try { return Connect(temp, writable: true); }
        catch (SqliteException error) when (SnapshotDestinationException.IsDatabaseIoFailure(error))
        {
            throw SnapshotDestinationException.FromDatabaseFailure(target, temp, error);
        }
    }

    internal static Notebook ReadVerifiedSnapshot(string path)
    {
        using var connection = Connect(path);
        Verify(connection);
        var notebook = ReadNotebook(connection, null);
        ValidateImportedContent(connection, notebook);
        return notebook;
    }

    private static void ValidateImportedContent(SqliteConnection connection, Notebook notebook)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        foreach (var page in notebook.Pages) _ = ReadScene(connection, transaction, page.Id);
        _ = ReadPending(connection, transaction, tolerateDamage: false);
        var hashes = new List<string>();
        using (var command = Command(connection, transaction,
                   "SELECT CASE WHEN octet_length(hash)>64 THEN '' ELSE hash END FROM assets LIMIT 100001"))
        using (var row = command.ExecuteReader())
        {
            while (row.Read())
            {
                if (hashes.Count == 100_000) throw new InvalidDataException("The notebook contains too many embedded images.");
                hashes.Add(RequiredText(row, 0));
            }
        }
        foreach (var hash in hashes) _ = ReadAsset(connection, transaction, hash);
    }

    private static void DeleteTemporary(string path)
    {
        foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
        {
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
