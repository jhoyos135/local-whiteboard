using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;
using Microsoft.Data.Sqlite;

if (args is ["--child", var childRoot, var childId, var phase])
{
    await RunCrashChild(childRoot, Guid.Parse(childId), phase);
    return;
}

if (args is ["--crash-only"])
{
    var scratch = Path.Combine(Path.GetTempPath(), $"lwb-crash-checks-{Guid.NewGuid():N}");
    try { await CrashRecovery(scratch); }
    finally
    {
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
    return;
}

if (args is ["--migration-only"])
{
    var scratch = Path.Combine(Path.GetTempPath(), $"lwb-migration-{Guid.NewGuid():N}");
    try { await Migrations(scratch); }
    finally
    {
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
    return;
}

if (args is ["--recovery-order-only"])
{
    var scratch = Path.Combine(Path.GetTempPath(), $"lwb-recovery-order-{Guid.NewGuid():N}");
    try { await DamagedRecoveryJournal(scratch); }
    finally
    {
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
    return;
}

if (args is ["--volume-full", var volumeRoot, var volumeEvidence])
{
    await VolumeFailureCheck.RunAsync(volumeRoot, volumeEvidence, GenerateTestPng(29, addNoise: true));
    return;
}

if (args is ["--volume-full-crash-child", var volumeScratch, var childEvidence])
{
    await VolumeFailureCheck.RunCrashChildAsync(volumeScratch, childEvidence, GenerateTestPng(29, addNoise: true));
    return;
}

if (args is [var mode, var saveFixturePath] && PackagedSaveFixture.Supports(mode))
{
    await PackagedSaveFixture.RunAsync(mode, saveFixturePath);
    return;
}

if (args is ["--prepare-recovery-ui", var fixturePath])
{
    var location = RecoveryUiPath(fixturePath);
    if (Directory.Exists(location) || File.Exists(location)) throw new IOException("Choose a fresh directory directly under TEMP.");
    var fixture = await PrepareDamagedRecovery(location);
    Console.WriteLine($"Prepared '{fixture.Book.Title}' at {location}");
    Console.WriteLine($"Notebook {fixture.Database.Id:D}. Page {fixture.PageId:D}. Expected revision 1 with one committed stroke, two recoverable checkpoints, and two damaged records.");
    return;
}

if (args is ["--prepare-backup-guard-ui", var backupFixturePath])
{
    var location = RecoveryUiPath(backupFixturePath);
    if (Directory.Exists(location) || File.Exists(location)) throw new IOException("Choose a fresh directory directly under TEMP.");
    var fixture = PrepareBackupGuard(location);
    var data = new
    {
        NotebookId = fixture.Database.Id,
        fixture.Title,
        fixture.Text,
        GoodName = Path.GetFileName(fixture.Good),
        BadName = Path.GetFileName(fixture.Bad)
    };
    var manifest = System.Text.Json.JsonSerializer.Serialize(data);
    File.WriteAllText(Path.Combine(location, "backup-guard.json"), manifest);
    Console.WriteLine(manifest);
    return;
}

if (args is ["--inspect-recovery-ui", var inspectPath])
{
    var location = RecoveryUiPath(inspectPath);
    if (!Directory.Exists(location)) throw new DirectoryNotFoundException(location);
    var library = new NotebookLibrary(location);
    var database = library.Open(library.List().Single(entry => entry.Title == "UI checkpoint recovery").Id);
    var book = database.Load();
    var page = database.LoadPage(book.Pages[0].Id);
    var pending = database.InspectPending();
    Console.WriteLine($"Revision {book.Revision}. Committed stroke point counts [{string.Join(", ", page.Elements.Select(element => element.Ink?.Points.Length))}]. Recoverable stroke point counts [{string.Join(", ", pending.Strokes.Select(item => item.Stroke.Ink?.Points.Length))}]. Damaged count {pending.DamagedRecordCount}.");
    return;
}

var runRoot = Path.Combine(Path.GetTempPath(), $"lwb-storage-checks-{Guid.NewGuid():N}");
Directory.CreateDirectory(runRoot);
try
{
    await RoundTrip(Path.Combine(runRoot, "fidelity"));
    ColdSceneDiff(Path.Combine(runRoot, "cold-scene-diff"));
    await SaveFailure(Path.Combine(runRoot, "failed"));
    await SaturatedSaveQueue(Path.Combine(runRoot, "saturated"));
    await ReadOnlyDatabase(Path.Combine(runRoot, "read-only-database"));
    SpaceLimit(Path.Combine(runRoot, "space-limit"));
    await CrashRecovery(Path.Combine(runRoot, "crash"));
    await DamagedRecoveryJournal(Path.Combine(runRoot, "damaged-pending"));
    await Migrations(Path.Combine(runRoot, "migrations"));
    DamagedDatabase(Path.Combine(runRoot, "damaged"));
    await SnapshotValidation(Path.Combine(runRoot, "snapshot-validation"));
    BoundedImports(Path.Combine(runRoot, "oversized"));
    BackupRotation(Path.Combine(runRoot, "rotation"));
    BackupProtection(Path.Combine(runRoot, "backup-protection"));
    await BackupFailureAtClose(Path.Combine(runRoot, "backup-close-failure"));
    await BackupDestinationWithdrawal(Path.Combine(runRoot, "backup-withdrawal"));
    if (OperatingSystem.IsWindows())
        await ExternalBackupAccessDenied(Path.Combine(runRoot, "backup-access-denied"));
    await LargeNotebook(Path.Combine(runRoot, "timings"), args.Contains("--stress", StringComparer.Ordinal));
    Console.WriteLine("All SQLite storage checks passed.");
}
finally
{
    Directory.Delete(runRoot, recursive: true);
}

static async Task RoundTrip(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Research notes");
    var original = database.Load();
    var page = original.Pages[0] with { Background = PaperBackground.Grid, Viewport = new Viewport(1.5, -100, 52) };
    var added = Page.Create("Outline", PaperSize.A4, landscape: true, PaperBackground.Dotted);
    var deleted = Page.Create("Retired", background: PaperBackground.Ruled) with { DeletedAt = DateTimeOffset.UtcNow };
    var ink = Ink(Guid.NewGuid(), 100, 10);
    var imageAsset = Pixel();
    var picture = new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(30, 60, 100, 100),
        ElementTransform.Rotation(13, new PointD(50, 50)), Locked: true, Image: new ImageData(imageAsset.Hash, .8));
    var text = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(15, 220, 400, 75), ElementTransform.Translation(5, -5),
        Text: new TextData("Editable text\nΔ", 18, 0xFF032141, TextAlignment.Center));
    var arrow = new Element(Guid.NewGuid(), ElementKind.Arrow, new Bounds(30, 300, 140, 36), ElementTransform.Identity, Shape: new ShapeData(0xFF123456, 3, true));
    var scene = new Scene(page.Id, [ink, picture, text, arrow]);
    var notebook = original with { Title = "Archive ‣ lab notes", Revision = 1, LastPageId = page.Id, Pages = [added, page, deleted] };
    await using (var writer = database.StartWriter())
    {
        Throws<IOException>(() => database.StartWriter(), "Single-writer lease was not enforced.");
        Check(writer.TryEnqueue(new NotebookWrite(notebook, [scene, new Scene(deleted.Id, [picture])], [imageAsset])), "Round-trip edit was rejected.");
        await writer.FlushAsync(notebook.Revision);
        Check(writer.State.CommittedRevision == 1 && writer.State.PendingCount == 0 && writer.State.Error is null, "Save acknowledgment was inaccurate.");
        database.Export(Path.Combine(location, "portable.lwb"));
        var backup = database.Backup();
        Check(File.Exists(backup) && !File.Exists(backup + "-wal"), "Backup is not a closed SQLite file.");
        var previousBytes = File.ReadAllBytes(backup);
        File.SetAttributes(backup, File.GetAttributes(backup) | FileAttributes.ReadOnly);
        try
        {
            var failure = Throws<SnapshotDestinationException>(() => database.Export(backup), "Export silently replaced a read-only backup.");
            Check(failure.Destination == backup && failure.Reason == SnapshotDestinationFailure.AccessDenied,
                "Export did not distinguish a read-only destination.");
            Check(previousBytes.SequenceEqual(File.ReadAllBytes(backup)), "Failed export overwrote a good backup.");
        }
        finally { File.SetAttributes(backup, File.GetAttributes(backup) & ~FileAttributes.ReadOnly); }
        var restored = library.RestoreBackup(backup);
        Check(restored.Id != database.Id && restored.Load().Title.EndsWith(" (recovered)", StringComparison.Ordinal), "Backup restore did not create an independent copy.");
        EqualScene(scene, restored.LoadPage(page.Id));
    }
    var reopened = new NotebookLibrary(location).Open(database.Id);
    Check(reopened.Load().Pages.SequenceEqual(notebook.Pages) && reopened.Load().LastPageId == page.Id, "Page metadata and viewport did not round-trip.");
    EqualScene(scene, reopened.LoadPage(page.Id));
    Check(reopened.LoadAsset(imageAsset.Hash)?.Bytes.SequenceEqual(imageAsset.Bytes) == true, "Embedded original bytes did not round-trip.");
    EqualScene(new Scene(deleted.Id, [picture]), reopened.LoadPage(deleted.Id));
    var offlineLibrary = new NotebookLibrary(Path.Combine(location, "second-install"));
    var imported = offlineLibrary.Import(Path.Combine(location, "portable.lwb"));
    EqualScene(scene, imported.LoadPage(page.Id));
    Check(imported.Id != reopened.Id && imported.LoadAsset(imageAsset.Hash)?.Bytes.SequenceEqual(imageAsset.Bytes) == true, "Portable snapshot lost embedded content or identity independence.");
    await using (var writer = imported.StartWriter())
    {
        var edited = imported.Load() with { Title = "Edited after import", Revision = 2 };
        Check(writer.TryEnqueue(new NotebookWrite(edited)), "The imported local copy cannot be edited.");
        await writer.FlushAsync(2);
    }
    var sourceSnapshot = offlineLibrary.Import(Path.Combine(location, "portable.lwb"));
    Check(sourceSnapshot.Load().Title == notebook.Title, "Editing import modified the portable file.");
    var duplicate = library.Duplicate(database.Id);
    EqualScene(scene, duplicate.LoadPage(page.Id));
    library.SetTrash(database.Id, deleted: true);
    Check(library.List().Single(entry => entry.Id == database.Id).DeletedAt.HasValue, "Notebook did not appear in Trash.");
    library.SetTrash(database.Id, deleted: false);
    Check(new NotebookLibrary(location).List().Single(entry => entry.Id == database.Id).DeletedAt is null, "Notebook Trash restore failed after catalog reload.");
    File.Delete(Path.Combine(library.CacheDirectory, "library.json"));
    Check(library.List().Single(entry => entry.Id == database.Id).Title == notebook.Title, "Library catalog could not rebuild.");
    Console.WriteLine("PASS typed save/reopen, viewport/page order, embedded PNG, portability/editing, backup isolation, Trash, and catalog rebuild");
}

static async Task SaveFailure(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Write failure");
    var book = database.Load();
    var pageId = book.Pages[0].Id;
    await using var writer = database.StartWriter();
    var edited = book with { Revision = 1, Title = "Retained edit" };
    var stroke = Ink(Guid.NewGuid(), 20, 0);
    using (var connection = Connect(database.Path))
    using (var transaction = connection.BeginTransaction())
    {
        Check(writer.TryEnqueue(new NotebookWrite(edited, [new Scene(pageId, [stroke])])), "The edit was not staged while the database was locked.");
        await ThrowsAsync<SqliteException>(() => writer.FlushAsync(1), "A failed transaction was incorrectly acknowledged.");
        Check(writer.State is { CommittedRevision: 0, PendingCount: 1, Error: not null } && !writer.CanAccept, "The writer lost a pending edit or claimed it was saved.");
        Check(database.Load().Title == book.Title, "Failed write changed committed data.");
        var recoveryFile = Path.Combine(location, "explicit-recovery.lwb");
        var remaining = edited with { Revision = 2, Title = "Retained plus unqueued" };
        await writer.ExportRecoveryAsync(recoveryFile, new NotebookWrite(remaining));
        var recovered = library.Import(recoveryFile);
        Check(recovered.Load().Title == remaining.Title && recovered.Load().Revision == 2, "Recovery export did not include both pending and unqueued edits.");
        EqualScene(new Scene(pageId, [stroke]), recovered.LoadPage(pageId));
        transaction.Rollback();
    }
    writer.Retry();
    await writer.FlushAsync(1);
    Check(writer.State.Error is null && writer.State.CommittedRevision == 1 && database.Load().Title == edited.Title,
        "The retained edit did not commit after retry.");
    Console.WriteLine("PASS failure acknowledgment, ordered retry, committed data preservation, and standalone unsaved recovery export");
}

static void ColdSceneDiff(string location)
{
    var database = new NotebookLibrary(location).Create("Cold scene storage comparison");
    var notebook = database.Load();
    var pageId = notebook.Pages[0].Id;
    var original = new Scene(pageId, Enumerable.Range(0, 64)
        .Select(index => Ink(Guid.NewGuid(), 100, index)).ToImmutableArray());
    using var connection = Connect(database.Path);
    var initial = new NotebookWrite(notebook with { Revision = 1 }, [original]);
    NotebookDatabase.Commit(connection, initial, new Dictionary<Guid, Scene>());

    var loaded = database.LoadPage(pageId);
    var sampledStroke = loaded.Elements[12];
    var changedSample = sampledStroke.Ink!.Points[31] with { Pressure = .9f, Timestamp = 804, TiltY = -8 };
    var sampledEdit = sampledStroke with
    {
        Ink = sampledStroke.Ink with { Points = sampledStroke.Ink.Points.SetItem(31, changedSample) }
    };
    var styledStroke = loaded.Elements[29];
    var styleEdit = styledStroke with { Ink = styledStroke.Ink! with { Color = 0xFF3A3345 } };
    var insertedStroke = Ink(Guid.NewGuid(), 100, 18);
    var edited = loaded with { Elements = loaded.Elements.SetItem(12, sampledEdit).SetItem(29, styleEdit).Add(insertedStroke) };
    Execute(connection, """
        CREATE TEMP TABLE observed_updates (id TEXT NOT NULL);
        CREATE TEMP TRIGGER observe_payload_update AFTER UPDATE OF payload ON main.elements
        BEGIN INSERT INTO observed_updates VALUES(NEW.id); END;
        """);
    NotebookDatabase.Commit(connection, new NotebookWrite(notebook with { Revision = 2 }, [edited]), new Dictionary<Guid, Scene>());

    using var query = connection.CreateCommand();
    query.CommandText = "SELECT id FROM observed_updates";
    var updated = new List<Guid>();
    using (var rows = query.ExecuteReader())
        while (rows.Read()) updated.Add(Guid.Parse(rows.GetString(0)));
    Check(updated.Count == 2 && updated.ToHashSet().SetEquals(new[] { sampledStroke.Id, styledStroke.Id }),
        $"A cold edit rewrote {updated.Count} existing stroke payloads instead of only the two changed strokes.");
    EqualScene(edited, database.LoadPage(pageId));
    Console.WriteLine("PASS cold page writes update only changed ink payloads while preserving a changed sample with the same point count, a brush change, and newly added ink.");
}

static async Task CrashRecovery(string location)
{
    foreach (var phase in new[] { "pending", "finalizing", "finalized", "image-import", "transaction", "import", "duplication", "backup" })
    {
        var phaseRoot = Path.Combine(location, phase);
        var library = new NotebookLibrary(phaseRoot);
        var database = library.Create($"Crash {phase}");
        var marker = Path.Combine(phaseRoot, $"ready-{phase}");
        using var child = StartCrashChild(phaseRoot, database.Id, phase);
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!File.Exists(marker) && !child.HasExited) await Task.Delay(20, stop.Token);
            if (!File.Exists(marker)) throw new InvalidOperationException($"The crash child exited before the checkpoint during {phase}: {child.StandardError.ReadToEnd()}");
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
        var reopened = library.Open(database.Id);
        using (var connection = SqliteFormat.Connect(reopened.Path)) SqliteFormat.Verify(connection);
        var notebook = reopened.Load();
        var scene = reopened.LoadPage(notebook.Pages[0].Id);
        var partial = reopened.LoadPending();
        Check(notebook.Title == "Acknowledged before termination", $"Last acknowledged metadata was lost during {phase}.");
        Check(notebook.Revision == 1 || notebook.Revision == 2 && phase is "finalizing" or "finalized", $"An impossible revision survived during {phase}.");
        var wasFinalized = phase == "finalized" || phase == "finalizing" && notebook.Revision == 2;
        Check(scene.Elements.Length == (wasFinalized ? 1 : 0), $"An interrupted transaction leaked or finalized ink duplicated during {phase}.");
        Check(partial.Count == (wasFinalized ? 0 : 1), $"Interrupted stroke recovery mismatch during {phase}.");
        if (partial.Count > 0)
        {
            var completePoints = partial[0].Stroke.Ink?.Points.Length;
            Check(completePoints == 80, $"A recovered stroke contained a torn point chunk or lost an acknowledged chunk during {phase}.");
        }
        if (phase == "image-import")
        {
            var asset = Pixel();
            Check(reopened.LoadAsset(asset.Hash) is null, "The interrupted image import left an orphan asset in the library.");
            var imported = new Scene(scene.PageId, [CrashImportImage(asset)]);
            await using (var writer = reopened.StartWriter())
            {
                Check(writer.TryEnqueue(new NotebookWrite(notebook with { Revision = 2 }, [imported], [asset])), "Retrying the interrupted image import was rejected.");
                await writer.FlushAsync(2);
            }
            var retry = library.Open(database.Id);
            EqualScene(imported, retry.LoadPage(scene.PageId));
            Check(retry.Load().Revision == 2 && retry.LoadAsset(asset.Hash)?.Bytes.SequenceEqual(asset.Bytes) == true &&
                retry.LoadPending().Single().Stroke.Ink?.Points.Length == 80,
                "Retry did not save one editable image with its original bytes and preserve the separate ink checkpoint.");
            Console.WriteLine("PASS killed image import after the asset INSERT and before its page reference. Reopen preserved revision 1 and retry committed the exact asset at revision 2.");
        }
        if (phase is "import" or "duplication" or "backup")
        {
            var snapshot = Path.Combine(phaseRoot, $"last-good-{phase}.lwb");
            if (phase == "import")
            {
                Check(Directory.EnumerateFiles(Path.Combine(library.Root, "Notebooks"), ".lwb-*.tmp", SearchOption.AllDirectories).Any(),
                    "The child was not terminated with an unpublished portable import on disk.");
                Console.WriteLine("PASS killed a portable import while its unpublished SQLite copy was in the staging directory.");
            }
            if (phase == "backup")
            {
                var completed = library.ListBackups(database.Id).Single(backup => backup.Kind == BackupKind.Manual);
                Check(File.ReadAllBytes(completed.Path).SequenceEqual(File.ReadAllBytes(Path.Combine(phaseRoot, "previous-manual.lwb"))),
                    "Terminating snapshot publication changed the previous backup bytes.");
                var backupFolder = Path.GetDirectoryName(completed.Path)!;
                var candidate = Directory.EnumerateFiles(backupFolder, ".lwb-*.tmp").Single();
                using (var staging = SqliteFormat.Connect(candidate))
                    Check(NotebookDatabase.ReadNotebook(staging, null).Title == "Unpublished backup candidate",
                        "The child was not terminated with the distinct backup candidate still staged.");
                VerifyCrashSnapshot(library.Import(completed.Path), notebook.Title, scene.PageId);
                Console.WriteLine("PASS killed an in-progress backup before publication and retained the prior manual file byte for byte.");
            }
            else
            {
                var completed = library.List().Where(item => item.Id != database.Id).ToArray();
                Check(completed.Length == 1, $"The interrupted {phase} published an incomplete copy or lost its initial completed copy.");
                foreach (var copy in completed)
                    VerifyCrashSnapshot(library.Open(copy.Id), phase == "duplication" ? notebook.Title + " (copy)" : notebook.Title, scene.PageId);
                if (phase == "duplication")
                {
                    var staging = Directory.EnumerateFiles(Path.Combine(library.Root, "Notebooks"), ".lwb-*.tmp", SearchOption.AllDirectories).Single();
                    Check(string.Equals(staging, File.ReadAllText(marker), StringComparison.OrdinalIgnoreCase),
                        "The duplicate staging file did not match the connection that was active when the child was killed.");
                    Console.WriteLine("PASS killed notebook duplication at its staged SQLite connection. Only the source and the previously completed copy were published.");
                }
            }
            VerifyCrashSnapshot(library.Import(snapshot), notebook.Title, scene.PageId);
        }
    }
    Console.WriteLine("PASS forced process termination with committed/pending ink, a witnessed in-flight stroke transaction, uncommitted SQLite writes, and portable operations");
}

static void VerifyCrashSnapshot(NotebookDatabase copy, string title, Guid page)
{
    using var connection = SqliteFormat.Connect(copy.Path);
    SqliteFormat.Verify(connection);
    Check(copy.Load() is { Revision: 1 } notebook && notebook.Title == title && copy.LoadPage(page).Elements.IsEmpty &&
        copy.LoadPending().Single().Stroke.Ink?.Points.Length == 80,
        "An acknowledged snapshot or a newly published copy changed during interrupted portable publication.");
}

static Element CrashImportImage(Asset asset) =>
    new(Guid.NewGuid(), ElementKind.Image, new Bounds(25, 25, 32, 32), ElementTransform.Identity, Image: new ImageData(asset.Hash));

static async Task SaturatedSaveQueue(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Initial acknowledged notebook");
    var notebook = database.Load();
    var pageId = notebook.Pages[0].Id;
    var strokeId = Guid.NewGuid();
    var partial = Ink(strokeId, 40, 20);
    var final = new Scene(pageId, [Ink(strokeId, 80, 20)]);
    await using var writer = database.StartWriter();
    long accepted = 0;
    NotebookWrite trailing;
    using (var connection = Connect(database.Path))
    using (var transaction = connection.BeginTransaction())
    {
        Check(writer.TryEnqueuePending(pageId, partial), "The active stroke checkpoint did not enter the queue.");
        for (;;)
        {
            var staged = notebook with { Revision = accepted + 1, Title = $"Queued edit {accepted + 1}" };
            if (!writer.TryEnqueue(new NotebookWrite(staged))) break;
            accepted++;
            Check(accepted < 1000, "The writer accepted an unbounded number of failed edits.");
        }
        Check(accepted > 0 && writer.State.PendingCount == accepted + 1 && !writer.CanAccept &&
            !writer.TryEnqueuePending(pageId, final.Elements[0]), "The saturated writer did not stop taking further edits.");
        trailing = new NotebookWrite(notebook with { Revision = accepted + 1, Title = "Final edit outside the full queue" },
            [final], FinalizedStrokeIds: [strokeId]);
        Check(!writer.TryEnqueue(trailing), "The full queue unexpectedly accepted an additional final edit.");
        await ThrowsAsync<SqliteException>(() => writer.FlushAsync(accepted), "The saturated failed queue acknowledged a nonexistent commit.");
        Check(writer.State.CommittedRevision == 0 && database.Load().Title == notebook.Title, "The failed writer overwrote acknowledged data.");
        var copyPath = Path.Combine(location, "full-queue-recovery.lwb");
        await writer.ExportRecoveryAsync(copyPath, trailing);
        var recovered = library.Import(copyPath);
        Check(recovered.Load().Revision == accepted + 1 && recovered.LoadPending().Count == 0,
            "The recovery copy omitted the final unqueued edit or duplicated its interrupted checkpoint.");
        EqualScene(final, recovered.LoadPage(pageId));
        transaction.Rollback();
    }
    writer.Retry();
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
    {
        while (writer.State.CommittedRevision < accepted && writer.State.Error is null) await Task.Delay(20, timeout.Token);
    }
    Check(writer.State.CommittedRevision == accepted && database.LoadPending().Single().Stroke.Id == strokeId,
        "Retry did not drain the ordered backlog and preserve the unfinalized checkpoint without requiring an explicit flush.");
    Check(writer.TryEnqueue(trailing), "The final edit could not be accepted after the backlog drained.");
    await writer.FlushAsync(accepted + 1);
    EqualScene(final, database.LoadPage(pageId));
    Check(database.LoadPending().Count == 0, "Finalizing the pending stroke did not clear its checkpoint.");
    Console.WriteLine("PASS bounded stalled queue, ordered autonomous retry, full recovery overlay, and atomic finalization without duplicate checkpoints");
}

static async Task ReadOnlyDatabase(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Last acknowledged title");
    var prior = database.Load();
    var edited = prior with { Revision = 1, Title = "Edit made during Windows read-only state" };
    await using var writer = database.StartWriter();
    var flags = File.GetAttributes(database.Path);
    File.SetAttributes(database.Path, flags | FileAttributes.ReadOnly);
    try
    {
        Check(writer.TryEnqueue(new NotebookWrite(edited)), "The edit never reached the provisionally available writer.");
        await ThrowsAsync<SqliteException>(() => writer.FlushAsync(1), "A write to the Windows read-only database was acknowledged.");
        Check(writer.State is { CommittedRevision: 0, PendingCount: 1, Error: not null } && database.Load().Title == prior.Title,
            "Read-only write failure changed the last good document or lost the retained edit.");
        var recoveredFile = Path.Combine(location, "read-only-recovery.lwb");
        await writer.ExportRecoveryAsync(recoveredFile);
        Check(library.Import(recoveredFile).Load().Title == edited.Title, "Recovery export lost an edit during a real read-only failure.");
    }
    finally { File.SetAttributes(database.Path, flags); }
    writer.Retry();
    await writer.FlushAsync(1);
    Check(database.Load().Title == edited.Title, "The original edit did not commit once the read-only attribute was cleared.");
    Console.WriteLine("PASS Windows read-only active database, false acknowledgment prevention, recovery export, and retry");
}

static void SpaceLimit(string location)
{
    var database = new NotebookLibrary(location).Create("Capacity check");
    var book = database.Load();
    var pageId = book.Pages[0].Id;
    var asset = GenerateTestPng(0);
    var image = new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(0, 0, 100, 100), ElementTransform.Identity, Image: new ImageData(asset.Hash));
    var write = new NotebookWrite(book with { Revision = 1 }, [new Scene(pageId, [image])], [asset]);
    using var connection = Connect(database.Path);
    var allocated = ReadInt(connection, "PRAGMA page_count");
    Execute(connection, $"PRAGMA max_page_count={allocated}");
    var expectedError = false;
    try { NotebookDatabase.Commit(connection, write, new Dictionary<Guid, Scene>()); }
    catch (SqliteException exception) when (exception.SqliteErrorCode == 13) { expectedError = true; } // SQLITE_FULL
    Check(expectedError && database.Load().Revision == 0 && database.LoadAsset(asset.Hash) is null,
        "SQLITE_FULL failed to preserve the last acknowledged revision or left incomplete image data.");
    Execute(connection, "PRAGMA max_page_count=1073741823");
    NotebookDatabase.Commit(connection, write, new Dictionary<Guid, Scene>());
    Check(database.Load().Revision == 1 && database.LoadAsset(asset.Hash) is not null, "The same image edit failed after space became available.");
    Console.WriteLine("PASS genuine SQLite SQLITE_FULL with a constrained database page quota, atomic rollback, and successful retry");
}

static Process StartCrashChild(string root, Guid id, string phase)
{
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The check executable path is unavailable.");
    var configuration = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
    if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        configuration.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    foreach (var argument in new[] { "--child", root, id.ToString("D"), phase }) configuration.ArgumentList.Add(argument);
    return Process.Start(configuration) ?? throw new InvalidOperationException("Could not start the crash check subprocess.");
}

static string RecoveryUiPath(string path)
{
    var location = Path.GetFullPath(path);
    var expectedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    if (!string.Equals(Path.GetDirectoryName(location), expectedParent, StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("The fixture path must be directly under TEMP.", nameof(path));
    return location;
}

static async Task<(NotebookLibrary Library, NotebookDatabase Database, Notebook Book, Guid PageId, Element Committed,
    Guid PrefixId, Guid UnreadableId, Guid CompleteId)> PrepareDamagedRecovery(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("UI checkpoint recovery");
    var book = database.Load();
    var pageId = book.Pages[0].Id;
    var committed = Ink(Guid.NewGuid(), 10, 105);
    var prefixId = Guid.NewGuid();
    var unreadableId = Guid.NewGuid();
    var completeId = Guid.NewGuid();
    await using (var writer = database.StartWriter())
    {
        Check(writer.TryEnqueue(new NotebookWrite(book with { Revision = 1 }, [new Scene(pageId, [committed])])), "Committed fixture did not enqueue.");
        Check(writer.TryEnqueuePending(pageId, Ink(prefixId, 40, 55)), "First fixture chunk did not enqueue.");
        Check(writer.TryEnqueuePending(pageId, Ink(prefixId, 80, 55)), "Second fixture chunk did not enqueue.");
        Check(writer.TryEnqueuePending(pageId, Ink(prefixId, 120, 55)), "Third fixture chunk did not enqueue.");
        Check(writer.TryEnqueuePending(pageId, Ink(unreadableId, 10, 85)), "Unreadable-style fixture did not enqueue.");
        Check(writer.TryEnqueuePending(pageId, Ink(completeId, 20, 160)), "Undamaged fixture did not enqueue.");
        await writer.FlushAsync(1);
    }
    using (var connection = Connect(database.Path))
    {
        Execute(connection, $"UPDATE pending_chunks SET points=X'FF' WHERE stroke_id='{prefixId:D}' AND start_point=40");
        Execute(connection, $"UPDATE pending_strokes SET style=X'FF' WHERE id='{unreadableId:D}'");
    }
    return (library, database, book, pageId, committed, prefixId, unreadableId, completeId);
}

static async Task DamagedRecoveryJournal(string location)
{
    var (library, database, book, pageId, committed, prefixId, unreadableId, completeId) = await PrepareDamagedRecovery(location);
    EqualScene(new Scene(pageId, [committed]), database.LoadPage(pageId));
    Throws<InvalidDataException>(() => database.LoadPending(), "Strict validation accepted malformed recovery records.");
    var inspected = database.InspectPending();
    Check(inspected.DamagedRecordCount == 2 && inspected.DamagedStrokeIds.SetEquals(new[] { prefixId, unreadableId }), "The inspection did not identify both damaged strokes.");
    Check(inspected.Strokes.Count == 2 && inspected.Strokes.Single(stroke => stroke.Stroke.Id == prefixId).Stroke.Ink?.Points.Length == 40 &&
        inspected.Strokes.Single(stroke => stroke.Stroke.Id == completeId).Stroke.Ink?.Points.Length == 20,
        "Inspection did not preserve the valid contiguous prefix and the independent valid stroke.");
    var usableSnapshot = Path.Combine(location, "ready-for-import.lwb");
    database.Export(usableSnapshot);
    var snapshotCopy = library.Import(usableSnapshot);
    Check(snapshotCopy.LoadPending().Select(item => item.Stroke.Ink!.Points.Length).Order().SequenceEqual(new[] { 20, 40 }),
        "Portable export did not sanitize damaged pending records or lost usable points.");
    var restoredBackup = library.RestoreBackup(database.Backup());
    Check(restoredBackup.LoadPending().Select(item => item.Stroke.Ink!.Points.Length).Order().SequenceEqual(new[] { 20, 40 }),
        "Backup of readable data with damaged pending records could not be restored cleanly.");
    await using (var writer = database.StartWriter())
    {
        var flags = File.GetAttributes(database.Path);
        File.SetAttributes(database.Path, flags | FileAttributes.ReadOnly);
        try
        {
            Check(writer.TryEnqueuePending(pageId, Ink(prefixId, 150, 55)), "The in-memory repair sample did not enqueue.");
            await ThrowsAsync<SqliteException>(() => writer.FlushAsync(1), "The read-only recovery fixture unexpectedly wrote to the source.");
            var overlayFile = Path.Combine(location, "recovery-overlay.lwb");
            await writer.ExportRecoveryAsync(overlayFile);
            var overlay = library.Import(overlayFile);
            Check(overlay.LoadPending().Single(stroke => stroke.Stroke.Id == prefixId).Stroke.Ink?.Points.Length == 150,
                "Recovery export did not fill the damaged checkpoint gap with valid retained samples.");
        }
        finally { File.SetAttributes(database.Path, flags); }
    }
    using (var connection = Connect(database.Path))
        Check(ReadInt(connection, "SELECT count(*) FROM pending_strokes") == 3 && ReadInt(connection, "SELECT count(*) FROM pending_chunks") == 5,
            "Inspecting interrupted ink modified diagnostic records.");

    // The recovery dialog's No action discards intact strokes only.
    await using (var writer = database.StartWriter())
    {
        Check(writer.TryEnqueue(new NotebookWrite(book with { Revision = 2 }, FinalizedStrokeIds: [completeId])), "Discard of the intact checkpoint did not enqueue.");
        await writer.FlushAsync(2);
    }
    var afterDiscard = database.InspectPending();
    Check(afterDiscard.Strokes.Single().Stroke.Id == prefixId && afterDiscard.DamagedStrokeIds.SetEquals(new[] { prefixId, unreadableId }),
        "Discarding the intact checkpoint lost a damaged checkpoint or made it unavailable for a later recovery.");
    EqualScene(new Scene(pageId, [committed]), database.LoadPage(pageId));

    // The recovery dialog's Yes action preserves raw files before atomically consuming the restored checkpoints.
    var forensic = database.PreserveDamagedCopy();
    await using (var writer = database.StartWriter())
    {
        var page = new Scene(pageId, [committed, .. afterDiscard.Strokes.Select(stroke => stroke.Stroke)]);
        Check(writer.TryEnqueue(new NotebookWrite(book with { Revision = 3 }, [page], FinalizedStrokeIds: [prefixId])), "Salvaged prefix could not enqueue.");
        await writer.FlushAsync(3);
        EqualScene(page, database.LoadPage(pageId));
        Check(writer.TryEnqueue(new NotebookWrite(book with { Revision = 4 }, [new Scene(pageId, [committed])])), "Deleting the recovered stroke did not enqueue.");
        await writer.FlushAsync(4);
    }
    var reopened = new NotebookLibrary(library.Root).Open(database.Id);
    EqualScene(new Scene(pageId, [committed]), reopened.LoadPage(pageId));
    var afterRecovery = reopened.InspectPending();
    Check(reopened.Load().Revision == 4 && afterRecovery.Strokes.Count == 0 && afterRecovery.DamagedStrokeIds.SetEquals(new[] { unreadableId }),
        "Reopen reoffered a consumed checkpoint after deletion or lost the unresolved style.");
    using (var connection = Connect(reopened.Path))
        Check(ReadInt(connection, $"SELECT count(*) FROM pending_strokes WHERE id='{unreadableId:D}' AND style=X'FF'") == 1,
            "Restoring another stroke modified the remaining unreadable diagnostic row.");
    using (var connection = Connect(Path.Combine(forensic, "notebook.db")))
        Check(ReadInt(connection, $"SELECT count(*) FROM pending_chunks WHERE stroke_id='{prefixId:D}' AND start_point=40 AND points=X'FF'") == 1 &&
            ReadInt(connection, $"SELECT count(*) FROM pending_strokes WHERE id='{unreadableId:D}' AND style=X'FF'") == 1 &&
            ReadInt(connection, $"SELECT count(*) FROM pending_chunks WHERE stroke_id='{prefixId:D}'") == 3,
            "Diagnostic preservation lost raw damage or the intact prefix and tail rows.");
    var restoredAfterErase = library.RestoreBackup(reopened.Backup());
    EqualScene(new Scene(pageId, [committed]), restoredAfterErase.LoadPage(pageId));
    Check(restoredAfterErase.LoadPending().Count == 0, "A newly verified backup reoffered the consumed checkpoint after deletion.");

    var snapshot = Path.Combine(location, "structurally-valid-damaged-journal.lwb");
    NotebookDatabase.PublishSnapshot(database.Path, snapshot);
    Throws<InvalidDataException>(() => library.Import(snapshot), "Strict portable import accepted damaged uncommitted recovery records.");
    Console.WriteLine("PASS damaged checkpoint preservation, selective discard, valid prefixes in export/backup, retained samples in a recovery copy, and no reoffer after accepted salvage is deleted, reopened and backed up");
}

static async Task RunCrashChild(string location, Guid id, string phase)
{
    var library = new NotebookLibrary(location);
    var database = library.Open(id);
    var notebook = database.Load();
    var updated = notebook with { Title = "Acknowledged before termination", Revision = 1 };
    var pageId = notebook.Pages[0].Id;
    var strokeId = Guid.NewGuid();
    await using (var writer = database.StartWriter())
    {
        Check(writer.TryEnqueue(new NotebookWrite(updated)), "Crash test metadata was rejected.");
        await writer.FlushAsync(1);
        Check(writer.TryEnqueuePending(pageId, Ink(strokeId, 40, 0)), "First ink chunk rejected.");
        Check(writer.TryEnqueuePending(pageId, Ink(strokeId, 80, 0)), "Second ink chunk rejected.");
        await writer.FlushAsync(1);
        if (phase == "finalizing")
        {
            using var probe = Connect(database.Path);
            Check(SQLitePCL.raw.sqlite3_busy_timeout(probe.Handle, 0) == 0, "Could not configure the lock probe.");
            var final = new Scene(pageId, [Ink(strokeId, 200_000, 0)]);
            Check(writer.TryEnqueue(new NotebookWrite(updated with { Revision = 2 }, [final], FinalizedStrokeIds: [strokeId])), "In-flight finalization was rejected.");
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                var result = SQLitePCL.raw.sqlite3_exec(probe.Handle, "BEGIN IMMEDIATE");
                if (result == SQLitePCL.raw.SQLITE_BUSY)
                {
                    SignalAndWait(location, phase);
                    return;
                }
                Check(result == 0 && SQLitePCL.raw.sqlite3_exec(probe.Handle, "ROLLBACK") == 0, "The read-side lock probe failed.");
                Thread.Sleep(1);
            }
            throw new InvalidOperationException("The test did not observe the write transaction during finalization.");
        }
        if (phase == "finalized")
        {
            var scene = new Scene(pageId, [Ink(strokeId, 120, 0)]);
            Check(writer.TryEnqueue(new NotebookWrite(updated with { Revision = 2 }, [scene], FinalizedStrokeIds: [strokeId])), "Stroke finalization rejected.");
            await writer.FlushAsync(2);
        }
        if (phase is "pending" or "finalized")
        {
            SignalAndWait(location, phase);
            return;
        }
    }
    if (phase == "transaction")
    {
        using var connection = Connect(database.Path);
        using var transaction = connection.BeginTransaction();
        Execute(connection, "UPDATE notebook SET title='Unacknowledged edit',revision=2", transaction);
        Execute(connection, "DELETE FROM pending_strokes", transaction);
        SignalAndWait(location, phase);
        return;
    }
    if (phase == "image-import")
    {
        using var connection = SqliteFormat.Connect(database.Path, writable: true);
        connection.CreateFunction("observe_image_insert", () =>
        {
            SignalAndWait(location, phase);
            return 0;
        });
        // TEMP confines the synchronization trigger to this process and its connection.
        Execute(connection, """
            CREATE TEMP TRIGGER observe_image_asset AFTER INSERT ON main.assets
            BEGIN SELECT observe_image_insert(); END;
            """);
        var asset = Pixel();
        var imported = new Scene(pageId, [CrashImportImage(asset)]);
        NotebookDatabase.Commit(connection, new NotebookWrite(updated with { Revision = 2 }, [imported], [asset]), new Dictionary<Guid, Scene>());
        throw new InvalidOperationException("The image persistence transaction completed without being terminated at the inserted asset.");
    }
    var lastGood = Path.Combine(location, $"last-good-{phase}.lwb");
    database.Export(lastGood);
    if (phase == "backup")
    {
        var existing = database.Backup();
        File.Copy(existing, Path.Combine(location, "previous-manual.lwb"));
        NotebookDatabase.PublishSnapshot(database.Path, existing, staging =>
        {
            NotebookDatabase.NormalizePendingSnapshot(staging);
            Execute(staging, "UPDATE notebook SET title='Unpublished backup candidate'");
            SignalAndWait(location, phase);
        }, validateContent: true);
        throw new InvalidOperationException("The backup candidate completed publication without being terminated.");
    }
    if (phase == "import") library.Import(lastGood);
    else library.Duplicate(id);
    if (phase == "import")
    {
        // A DELETE-journal portable source can hold an exclusive lock while the real importer stages a copy.
        using var blockedSource = SqliteFormat.Connect(lastGood, writable: true);
        Execute(blockedSource, "BEGIN EXCLUSIVE");
        var attempt = Task.Run(() => library.Import(lastGood));
        var notebooks = Path.Combine(library.Root, "Notebooks");
        var wait = Stopwatch.StartNew();
        while (!attempt.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(2))
        {
            if (Directory.EnumerateFiles(notebooks, ".lwb-*.tmp", SearchOption.AllDirectories).Any())
            {
                SignalAndWait(location, phase);
                return;
            }
            Thread.Sleep(1);
        }
        throw new InvalidOperationException("The test did not witness a staged portable import while its source was locked.");
    }
    DuplicateCrashProbe.PauseAtStagingConnection(Path.Combine(library.Root, "Notebooks"),
        () => library.Duplicate(id), staging => SignalAndWait(location, phase, staging));
}

static void SignalAndWait(string location, string phase, string markerContents = "ready")
{
    var marker = Path.Combine(location, $"ready-{phase}");
    var temporary = marker + ".tmp";
    File.WriteAllText(temporary, markerContents);
    File.Move(temporary, marker);
    using var never = new ManualResetEvent(false);
    never.WaitOne();
}

static async Task Migrations(string location)
{
    await CanvasLayoutRoundTrip(Path.Combine(location, "canvas"));
    var library = new NotebookLibrary(location);
    var old = library.Create("Upgrade me");
    SetLegacySchema(old.Path);
    var migrated = library.Open(old.Id);
    Check(migrated.Load().Title == "Upgrade me" && migrated.Load().Pages.Single().Layout == PageLayout.Paper,
        "Version 1 migration changed notebook content or the paper layout.");
    using (var connection = Connect(migrated.Path))
        Check(ReadInt(connection, "PRAGMA user_version") == 3 && ReadInt(connection, "SELECT count(*) FROM migrations") == 3,
            "The version 1 upgrade did not apply both schema migrations.");
    var preMigration = library.ListBackups(old.Id).Single(entry => entry.Kind == BackupKind.PreMigration);
    using (var connection = Connect(preMigration.Path))
        Check(ReadInt(connection, "PRAGMA user_version") == 1, "Pre-migration backup was published after migration.");

    var versionTwo = library.Create("Existing paper notebook");
    var versionTwoBook = versionTwo.Load();
    var versionTwoPage = versionTwoBook.Pages[0] with { Background = PaperBackground.Grid, Viewport = new Viewport(1.4, -33, 48) };
    var versionTwoScene = new Scene(versionTwoPage.Id, [Ink(Guid.NewGuid(), 25, 20)]);
    await using (var writer = versionTwo.StartWriter())
    {
        Check(writer.TryEnqueue(new NotebookWrite(versionTwoBook with { Revision = 1, Pages = [versionTwoPage] }, [versionTwoScene])),
            "Could not create the version 2 paper fixture.");
        await writer.FlushAsync(1);
    }
    SetLegacySchema(versionTwo.Path, version: 2);
    var versionTwoExport = Path.Combine(location, "version-2-paper.lwb");
    versionTwo.Export(versionTwoExport);
    var versionTwoBytes = File.ReadAllBytes(versionTwoExport);
    var importedPaper = library.Import(versionTwoExport);
    Check(importedPaper.Load().Pages.Single() == versionTwoPage && File.ReadAllBytes(versionTwoExport).SequenceEqual(versionTwoBytes),
        "Import changed the version 2 snapshot or lost its paper metadata.");
    EqualScene(versionTwoScene, importedPaper.LoadPage(versionTwoPage.Id));
    var upgradedPaper = library.Open(versionTwo.Id);
    Check(upgradedPaper.Load().Revision == 1 && upgradedPaper.Load().Pages.Single() == versionTwoPage,
        "Opening the version 2 notebook changed its acknowledged revision, viewport, or paper metadata.");
    EqualScene(versionTwoScene, upgradedPaper.LoadPage(versionTwoPage.Id));
    using (var connection = Connect(upgradedPaper.Path))
        Check(ReadInt(connection, "PRAGMA user_version") == 3 && ReadInt(connection, "SELECT layout FROM pages") == 0,
            "Existing paper pages did not get the version 3 paper default.");
    var versionTwoBackup = library.ListBackups(versionTwo.Id).Single(entry => entry.Kind == BackupKind.PreMigration);
    using (var connection = Connect(versionTwoBackup.Path))
        Check(ReadInt(connection, "PRAGMA user_version") == 2, "The version 2 pre-upgrade backup lost its original schema.");
    var recoveredPaper = library.RestoreBackup(versionTwoBackup.Path);
    Check(recoveredPaper.Load().Pages.Single() == versionTwoPage, "Restoring the version 2 backup changed its paper metadata.");
    EqualScene(versionTwoScene, recoveredPaper.LoadPage(versionTwoPage.Id));
    Console.WriteLine("PASS version 2 paper metadata and editable ink survive schema 3 migration, portable import and old-schema backup restore");

    var damagedPending = await PrepareDamagedRecovery(Path.Combine(location, "pending"));
    SetLegacySchema(damagedPending.Database.Path);
    using (var connection = Connect(damagedPending.Database.Path))
        SqliteFormat.Run(connection, null, "UPDATE elements SET payload_version=1,payload=$payload WHERE id=$id",
            ("$payload", SqliteFormat.Encode(damagedPending.Committed)), ("$id", damagedPending.Committed.Id.ToString("D")));
    var migratedPending = damagedPending.Library.Open(damagedPending.Database.Id);
    Check(migratedPending.InspectPending().DamagedRecordCount == 2, "Migration removed the original diagnostic journal rows.");
    using (var connection = Connect(migratedPending.Path))
        Check(ReadInt(connection, "SELECT count(*) FROM pending_chunks WHERE points=X'FF'") == 1 &&
            ReadInt(connection, "SELECT count(*) FROM pending_strokes WHERE style=X'FF'") == 1,
            "Migration changed the original damaged journal bytes.");
    var recoveredPending = damagedPending.Library.RestoreBackup(damagedPending.Library.ListBackups(migratedPending.Id)
        .Single(entry => entry.Kind == BackupKind.PreMigration).Path);
    EqualScene(new Scene(damagedPending.PageId, [damagedPending.Committed]), recoveredPending.LoadPage(damagedPending.PageId));
    Check(recoveredPending.LoadPending().Select(item => item.Stroke.Ink!.Points.Length).Order().SequenceEqual(new[] { 20, 40 }),
        "Restoring a legacy backup lost a usable interrupted-ink prefix or committed payload.");

    var damagedPage = await PrepareDamagedRecovery(Path.Combine(location, "committed"));
    SetLegacySchema(damagedPage.Database.Path);
    using (var connection = Connect(damagedPage.Database.Path)) Execute(connection, "UPDATE elements SET payload=X'FF'");
    var damagedError = Throws<InvalidDataException>(() => damagedPage.Library.Open(damagedPage.Database.Id),
        "Migration proceeded without a restorable backup of the damaged page.");
    Check(damagedError.Message.Contains("restorable pre-upgrade backup", StringComparison.Ordinal), "Damaged committed content did not explain the backup failure.");
    using (var connection = Connect(damagedPage.Database.Path))
        Check(ReadInt(connection, "PRAGMA user_version") == 1 && ReadInt(connection, "SELECT count(*) FROM elements WHERE payload=X'FF'") == 1,
            "Blocked migration changed the original committed bytes or schema.");
    Check(damagedPage.Library.ListBackups(damagedPage.Database.Id).All(entry => entry.Kind != BackupKind.PreMigration),
        "A legacy backup with invalid committed content was published as recoverable.");

    var incompatible = library.Create("Incompatible schema");
    using (var connection = Connect(incompatible.Path)) Execute(connection, "DROP INDEX elements_asset; PRAGMA user_version=1");
    Throws<InvalidDataException>(() => library.Open(incompatible.Id), "An inconsistent legacy schema was accepted.");
    Check(library.ListBackups(incompatible.Id).All(entry => entry.Kind != BackupKind.PreMigration),
        "An incompatible legacy schema was advertised as a verified backup.");

    var incompatibleSecondStep = library.Create("Incompatible second migration step");
    SetLegacySchema(incompatibleSecondStep.Path);
    using (var connection = Connect(incompatibleSecondStep.Path))
    {
        Execute(connection, "ALTER TABLE pages ADD COLUMN layout INTEGER NOT NULL DEFAULT 0");
        Throws<SqliteException>(() => SqliteFormat.Migrate(connection, 1), "A duplicate version 3 column did not fail the migration.");
        Check(ReadInt(connection, "PRAGMA user_version") == 1 &&
            ReadInt(connection, "SELECT count(*) FROM migrations WHERE version >= 2") == 0 &&
            ReadInt(connection, "SELECT count(*) FROM pragma_table_info('notebook') WHERE name='deleted_at'") == 0 &&
            ReadInt(connection, "SELECT count(*) FROM sqlite_schema WHERE name='elements_asset'") == 0,
            "A failure in the second upgrade step left the first step partially applied.");
    }
    Throws<InvalidDataException>(() => library.Open(incompatibleSecondStep.Id), "Managed open accepted a mislabeled legacy layout column.");
    Check(library.ListBackups(incompatibleSecondStep.Id).All(entry => entry.Kind != BackupKind.PreMigration),
        "The failed second upgrade step published an unusable backup.");

    var failed = library.Create("Preserve me");
    SetLegacySchema(failed.Path);
    using (var blocker = Connect(failed.Path))
    {
        SqliteTransaction? writeLock = null;
        try
        {
            var error = Throws<InvalidDataException>(() => SqliteFormat.EnsureManaged(failed.Path, () =>
            {
                var path = library.TakeBackup(failed, BackupKind.PreMigration);
                writeLock = blocker.BeginTransaction(deferred: false);
                return path;
            }), "Migration succeeded while another SQLite writer held the database.");
            Check(error.InnerException is SqliteException { SqliteErrorCode: 5 } &&
                error.Message.Contains("verified pre-upgrade backup", StringComparison.Ordinal), "The actual busy failure did not point to the verified backup.");
        }
        finally { writeLock?.Dispose(); }
    }
    using (var connection = Connect(failed.Path))
        Check(ReadInt(connection, "PRAGMA user_version") == 1, "Failed migration advanced the format version.");
    var failedBackup = library.ListBackups(failed.Id).Single(entry => entry.Kind == BackupKind.PreMigration);
    Check(library.RestoreBackup(failedBackup.Path).Load().Title == "Preserve me (recovered)", "Failed migration did not retain a restorable snapshot.");
    Check(library.Open(failed.Id).Load().Title == "Preserve me", "Migration could not be retried after SQLite became writeable.");

    var future = library.Create("Future format");
    using (var connection = Connect(future.Path)) Execute(connection, "PRAGMA user_version=1000");
    var futureBytes = File.ReadAllBytes(future.Path);
    var notebooksBefore = library.List().Select(item => item.Id).ToHashSet();
    var openFuture = Throws<InvalidDataException>(() => library.Open(future.Id), "Future format opened for write.");
    var importFuture = Throws<InvalidDataException>(() => library.Import(future.Path), "Future format was accepted as portable content.");
    Check(openFuture.Message.Contains("newer version", StringComparison.Ordinal) && importFuture.Message.Contains("newer version", StringComparison.Ordinal),
        "Future format rejection did not explain what is needed to open it.");
    Check(library.ListBackups(future.Id).Count == 0 && notebooksBefore.SetEquals(library.List().Select(item => item.Id)),
        "Rejecting a future-format notebook published a spurious backup or imported copy.");
    var futureDiagnostic = Path.Combine(library.PreserveDamagedCopy(future.Id), "notebook.db");
    Check(File.ReadAllBytes(future.Path).SequenceEqual(futureBytes) && File.ReadAllBytes(futureDiagnostic).SequenceEqual(futureBytes),
        "Rejecting or preserving a future-format notebook changed its bytes.");
    var foreignFile = Path.Combine(location, "foreign.lwb");
    File.WriteAllBytes(foreignFile, new byte[128]);
    Throws<InvalidDataException>(() => library.Import(foreignFile), "Invalid portable data was accepted.");
    Console.WriteLine("PASS legacy payload migration and checkpoint salvage, pre-upgrade backup restore, refusal of unreadable source, real SQLite busy rollback and retry, and format rejection");
    Console.WriteLine("PASS managed open and portable import reject future format with update guidance, preserving original and diagnostic bytes and publishing no partial notebook or backup");
}

static async Task CanvasLayoutRoundTrip(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Mixed layouts", PageLayout.Canvas);
    var initial = database.Load();
    var initialCanvas = initial.Pages.Single();
    Check(initialCanvas.Layout == PageLayout.Canvas && initialCanvas.Width == 816 && initialCanvas.Height == 1056,
        "A new canvas did not persist its layout or nominal Letter anchor.");
    var canvas = initialCanvas with { Background = PaperBackground.Dotted, Viewport = new Viewport(0.7, 4300, -12500) };
    var paper = Page.Create("Letter paper", background: PaperBackground.Ruled);
    var stroke = Ink(Guid.NewGuid(), 18, 12) with
    {
        Transform = ElementTransform.Identity with { OffsetX = -11800, OffsetY = 9200 }
    };
    var text = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(25000, -2000, 210, 42), ElementTransform.Identity,
        Text: new TextData("Far from the page anchor", 18, 0xFF123456));
    var scene = new Scene(canvas.Id, [stroke, text]);
    var notebook = initial with { Revision = 1, Pages = [paper, canvas] };
    await using (var writer = database.StartWriter())
    {
        Check(writer.TryEnqueue(new NotebookWrite(notebook, [scene])), "Could not queue the mixed-layout notebook.");
        await writer.FlushAsync(1);
    }

    var reopened = library.Open(database.Id);
    var portable = Path.Combine(location, "mixed-layout.lwb");
    reopened.Export(portable);
    foreach (var copy in new[] { reopened, library.Import(portable), library.Duplicate(database.Id), library.RestoreBackup(reopened.Backup()) })
    {
        var metadata = copy.Load();
        Check(metadata.Pages.SequenceEqual(notebook.Pages) && metadata.LastPageId == canvas.Id,
            "Reopen, import, duplication or backup restore lost the layout, viewport or page order.");
        EqualScene(scene, copy.LoadPage(canvas.Id));
    }

    var invalid = library.Create("Invalid layout fixture");
    using (var connection = Connect(invalid.Path))
    {
        Throws<SqliteException>(() => Execute(connection, "UPDATE pages SET layout=2"), "The layout column accepted an unsupported value.");
        Execute(connection, "PRAGMA ignore_check_constraints=ON; UPDATE pages SET layout=4294967297");
    }
    Throws<InvalidDataException>(() => invalid.Load(), "A damaged layout integer was truncated to the Canvas enum.");
    Console.WriteLine("PASS mixed paper/canvas save, far-from-anchor content, viewport, portable import, duplication, verified backup, and invalid-layout rejection");
}

static void SetLegacySchema(string path, int version = 1)
{
    using var connection = Connect(path);
    Execute(connection, "ALTER TABLE pages DROP COLUMN layout; DELETE FROM migrations WHERE version=3; PRAGMA user_version=2");
    if (version == 1)
        Execute(connection, "DROP INDEX elements_asset; ALTER TABLE notebook DROP COLUMN deleted_at; DELETE FROM migrations WHERE version=2; PRAGMA user_version=1");
}

static void BackupRotation(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Rotation");
    var manual = database.Backup();
    var directory = Path.GetDirectoryName(manual)!;
    var now = DateTimeOffset.UtcNow;
    for (var day = 1; day <= 9; day++)
    {
        var old = now.AddDays(-day).AddMinutes(-1);
        File.Copy(manual, Path.Combine(directory, $"automatic_{old:yyyyMMdd'T'HHmmssfffffff'Z'}_{Guid.NewGuid():N}.lwb"));
    }
    // Simulate a prior snapshot of the current revision, then edit to trigger a new hourly backup.
    var book = database.Load();
    var writer = database.StartWriter();
    try
    {
        var edited = book with { Revision = 1, Title = "Trigger automatic snapshot" };
        Check(writer.TryEnqueue(new NotebookWrite(edited)), "Rotation edit was rejected.");
        writer.FlushAsync(1).GetAwaiter().GetResult();
        var clock = Stopwatch.StartNew();
        while (!library.ListBackups(database.Id).Any(entry => entry.Kind == BackupKind.Hourly) && clock.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(60);
        while (library.ListBackups(database.Id).Count(entry => entry.Kind == BackupKind.Daily) > 7 && clock.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(60);
        var entries = library.ListBackups(database.Id);
        Check(entries.Count(entry => entry.Kind == BackupKind.Hourly) == 1 && entries.Count(entry => entry.Kind == BackupKind.Daily) == 7,
            "Hourly and daily automatic retention did not run.");
        Check(File.Exists(manual) && entries.Any(entry => entry.Path == manual && entry.Kind == BackupKind.Manual), "Rotation removed a manual backup.");
        Throws<IOException>(() => library.DeleteBackup(database.Id, entries[0].Path), "Backup deletion removed the last known good snapshot.");
        library.DeleteBackup(database.Id, entries[^1].Path);
        Check(!File.Exists(entries[^1].Path), "Requested backup cleanup did not remove an older snapshot.");
    }
    finally { writer.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    Console.WriteLine("PASS independently scheduled backup, hourly/daily rotation, manual protection, and explicit cleanup");
}

static (NotebookLibrary Library, NotebookDatabase Database, string Title, string Text, string Good, string Bad) PrepareBackupGuard(string location)
{
    const string title = "Verified backup guard test";
    const string text = "Editable from the last good backup";
    var library = new NotebookLibrary(location);
    var database = library.Create(title);
    var notebook = database.Load();
    var pageId = notebook.Pages[0].Id;
    var element = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(80, 88, 454, 108), ElementTransform.Identity,
        Text: new TextData(text, 27, 0xff223344));
    var scenes = new Dictionary<Guid, Scene>();
    database.Commit(new NotebookWrite(notebook with { Revision = 1 }, [new Scene(pageId, [element])]), scenes);
    var good = database.Backup();
    var live = element with { Text = element.Text! with { Value = "Live notebook newer than the last good backup" } };
    database.Commit(new NotebookWrite(notebook with { Revision = 2 }, [new Scene(pageId, [live])]), scenes);
    var bad = database.Backup();
    using (var connection = Connect(bad))
    {
        Execute(connection, "UPDATE elements SET payload = X'FF'");
        SqliteFormat.Verify(connection);
    }
    return (library, database, title, text, good, bad);
}

static void BackupProtection(string location)
{
    var fixture = PrepareBackupGuard(Path.Combine(location, "manual"));
    Throws<InvalidDataException>(() => fixture.Library.RestoreBackup(fixture.Bad), "The damaged newest snapshot unexpectedly restored.");
    var goodBytes = File.ReadAllBytes(fixture.Good);
    var refusal = Throws<IOException>(() => fixture.Library.DeleteBackup(fixture.Database.Id, fixture.Good),
        "Deleting an older backup removed the only verified snapshot.");
    Check(refusal.Message.Contains("Keep the latest verified backup", StringComparison.Ordinal) &&
        File.ReadAllBytes(fixture.Good).SequenceEqual(goodBytes), "Backup cleanup did not preserve the last verified snapshot.");
    fixture.Library.DeleteBackup(fixture.Database.Id, fixture.Bad);
    Check(!File.Exists(fixture.Bad) && fixture.Library.RestoreBackup(fixture.Good).LoadPage(fixture.Database.Load().Pages[0].Id)
        .Elements.Single().Text?.Value == fixture.Text, "Removing a damaged newer snapshot made the original backup unavailable.");

    var rotation = PrepareBackupGuard(Path.Combine(location, "automatic"));
    var folder = Path.GetDirectoryName(rotation.Good)!;
    var now = DateTimeOffset.UtcNow;
    var older = RoutineCopy(rotation.Good, now.AddDays(-9));
    for (var day = 1; day <= 7; day++) _ = RoutineCopy(rotation.Bad, now.AddDays(-day).AddHours(-1));
    var malformed = Path.Combine(location, "malformed.lwb");
    File.Copy(rotation.Bad, malformed);
    File.Delete(rotation.Good);
    File.Delete(rotation.Bad);

    // Another notebook initiates routine pruning while this notebook's source stays untouched.
    var trigger = rotation.Library.Create("Start routine pruning for the fixture");
    Check(trigger.RunAutomaticBackup() is not null && File.Exists(older),
        "Rotation dropped the only verified routine snapshot behind damaged newer entries.");
    Check(rotation.Library.RestoreBackup(older).Load().Revision == 1, "The preserved older routine backup was not restorable.");

    _ = RoutineCopy(malformed, DateTimeOffset.UtcNow);
    var repaired = rotation.Database.RunAutomaticBackup();
    Check(repaired is not null && rotation.Library.RestoreBackup(repaired).Load().Revision == 2,
        "The damaged newest routine backup blocked a verified replacement in the same hour.");
    Console.WriteLine("PASS backup deletion and rotation protect the latest verified copy despite newer damaged files, and an invalid same-hour backup is repaired");

    string RoutineCopy(string source, DateTimeOffset time)
    {
        var path = Path.Combine(folder, $"automatic_{time:yyyyMMdd'T'HHmmssfffffff'Z'}_{Guid.NewGuid():N}.lwb");
        File.Copy(source, path);
        return path;
    }
}

static void DamagedDatabase(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Previously readable");
    var backup = database.Backup();
    _ = library.List();
    byte[] damaged = [77, 99, 46, 89, 34, 1];
    File.WriteAllBytes(database.Path, damaged);
    Check(library.List().Single(entry => entry.Id == database.Id).Error is not null, "A damaged notebook was listed as healthy.");
    ThrowsAny(() => library.Open(database.Id), "Damaged original opened as an empty notebook.", typeof(SqliteException), typeof(InvalidDataException));
    var preservation = library.PreserveDamagedCopy(database.Id);
    Check(File.ReadAllBytes(Path.Combine(preservation, "notebook.db")).SequenceEqual(damaged), "Diagnostic preservation altered the source bytes.");
    var restored = library.RestoreBackup(backup);
    Check(restored.Id != database.Id && restored.Load().Title == "Previously readable (recovered)", "Backup recovery failed after actual database corruption.");
    Check(File.ReadAllBytes(database.Path).SequenceEqual(damaged), "Recovery silently overwrote the damaged original.");
    Console.WriteLine("PASS actual database damage, byte-for-byte diagnostic preservation, and independent verified recovery");
}

static async Task BackupFailureAtClose(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Backup destination test");
    File.WriteAllText(Path.Combine(library.Root, "Backups"), "Unavailable backup folder");
    var edited = database.Load() with { Revision = 1, Title = "Saved original without a backup" };
    var writer = database.StartWriter();
    try
    {
        Check(writer.TryEnqueue(new NotebookWrite(edited)), "Backup unavailability incorrectly prevented normal writing.");
        await writer.FlushAsync(1);
    }
    finally { await writer.DisposeAsync(); }
    Check(writer.State is { CommittedRevision: 1, Error: null, BackupError: IOException } && database.Load().Title == edited.Title,
        "A failed close-time backup was not distinguishable from a successful local save.");
    Console.WriteLine("PASS final automatic backup failure remains reportable after orderly shutdown without invalidating a saved edit");
}

static async Task BackupDestinationWithdrawal(string location)
{
    var library = new NotebookLibrary(Path.Combine(location, "library"));
    var database = library.Create("Backup before withdrawal");
    var destination = Directory.CreateDirectory(Path.Combine(location, "target"));
    var backup = Path.Combine(destination.FullName, "backup.lwb");
    var detached = Path.Combine(location, "detached");
    database.Backup(backup);
    var goodBytes = File.ReadAllBytes(backup);
    var edited = database.Load() with { Revision = 1, Title = "Saved during backup withdrawal" };

    await using var writer = database.StartWriter();
    Directory.Move(destination.FullName, detached);
    try
    {
        Check(writer.TryEnqueue(new NotebookWrite(edited)), "Destination withdrawal prevented a local notebook edit.");
        await writer.FlushAsync(1);
        var failure = Throws<SnapshotDestinationException>(() => database.Backup(backup), "Backup succeeded without its destination folder.");
        Check(failure.Reason == SnapshotDestinationFailure.Unavailable && failure.Destination == backup &&
            failure.Message.Contains("Reconnect the drive or choose another folder.", StringComparison.Ordinal),
            "Backup did not identify its missing destination with an actionable message.");
        var directoryFailure = Throws<SnapshotDestinationException>(() => database.Backup(destination.FullName + Path.DirectorySeparatorChar),
            "Backup accepted an unavailable directory destination.");
        Check(directoryFailure.Reason == SnapshotDestinationFailure.Unavailable &&
            Path.GetDirectoryName(directoryFailure.Destination) == destination.FullName,
            "Backup did not treat the unavailable directory as its destination.");
        Check(!Directory.Exists(destination.FullName) && File.ReadAllBytes(Path.Combine(detached, "backup.lwb")).SequenceEqual(goodBytes) &&
            writer.State is { CommittedRevision: 1, Error: null },
            "A failed backup recreated the disconnected path, changed the previous backup, or invalidated the local save.");
    }
    finally { Directory.Move(detached, destination.FullName); }

    var absentSource = new NotebookDatabase(library, database.Id, Path.Combine(location, "missing-source.db"));
    var sourceFailure = Throws<SqliteException>(() => absentSource.Backup(backup), "An unreadable source was reported as a destination failure.");
    Check(sourceFailure.SqliteErrorCode == SQLitePCL.raw.SQLITE_CANTOPEN && File.ReadAllBytes(backup).SequenceEqual(goodBytes),
        "A missing source altered the previous good backup.");
    database.Backup(backup);
    Check(library.RestoreBackup(backup).Load().Revision == 1, "The backup retry did not include the latest committed revision.");
    Console.WriteLine("PASS distinct unavailable-destination guidance, preserved last good backup and local edit, source error classification, and retry");
}

[SupportedOSPlatform("windows")]
static async Task ExternalBackupAccessDenied(string location)
{
    var library = new NotebookLibrary(Path.Combine(location, "library"));
    var database = library.Create("Previously verified backup");
    var destination = Directory.CreateDirectory(Path.Combine(location, "external"));
    var backup = Path.Combine(destination.FullName, "backup.lwb");
    database.Backup(backup);
    var goodBytes = File.ReadAllBytes(backup);
    var edited = database.Load() with { Revision = 1, Title = "Saved while external access was denied" };

    using var identity = WindowsIdentity.GetCurrent();
    var account = identity.User ?? throw new InvalidOperationException("The storage test could not identify its Windows account.");
    var original = destination.GetAccessControl(AccessControlSections.Access);
    var restricted = destination.GetAccessControl(AccessControlSections.Access);
    restricted.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.CreateFiles, AccessControlType.Deny));
    try
    {
        ApplyDestinationAccess(restricted);
        Throws<UnauthorizedAccessException>(() => File.WriteAllText(Path.Combine(destination.FullName, "permission-probe.tmp"), "test"),
            "Windows still allowed new files in the restricted test destination.");

        await using var writer = database.StartWriter();
        Check(writer.TryEnqueue(new NotebookWrite(edited)), "The external permission failure prevented a local notebook edit.");
        await writer.FlushAsync(1);
        var failure = Throws<SnapshotDestinationException>(() => database.Backup(backup), "Backup falsely reported success after Windows revoked file creation.");
        Check(failure.Reason == SnapshotDestinationFailure.AccessDenied && failure.Destination == backup &&
            failure.Message.Contains("Choose a writable folder.", StringComparison.Ordinal),
            "Backup did not identify destination permission denial with an actionable message.");
        Check(File.ReadAllBytes(backup).SequenceEqual(goodBytes) && writer.State is { CommittedRevision: 1, Error: null },
            "A denied external backup changed the previous snapshot or invalidated an acknowledged local save.");

        var recovery = Path.Combine(location, "writable-recovery.lwb");
        await writer.ExportRecoveryAsync(recovery);
        Check(library.Import(recovery).Load().Title == edited.Title, "A separate writable recovery copy lost the locally acknowledged edit.");
    }
    finally { ApplyDestinationAccess(original); }

    try
    {
        var failure = Throws<SnapshotDestinationException>(() => NotebookDatabase.PublishSnapshot(database.Path, backup, staging =>
        {
            ApplyDestinationAccess(restricted);
            Execute(staging, "UPDATE notebook SET title='Unpublished destination test'");
        }), "A snapshot was published after Windows denied creation of its staged database journal.");
        Check(failure.Reason == SnapshotDestinationFailure.AccessDenied && failure.Destination == backup &&
            File.ReadAllBytes(backup).SequenceEqual(goodBytes),
            "Late destination denial was misclassified or changed the prior backup.");
    }
    finally { ApplyDestinationAccess(original); }

    database.Backup(backup);
    Check(library.RestoreBackup(backup).Load().Revision == 1 && database.Load().Title == edited.Title,
        "Restoring destination access did not allow backup retry.");
    Console.WriteLine("PASS Windows ACL denial before and during snapshot staging preserved the prior external backup and allowed recovery export and retry");

    void ApplyDestinationAccess(DirectorySecurity snapshot)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var permissions = new DirectorySecurity();
        permissions.SetSecurityDescriptorBinaryForm(snapshot.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        destination.SetAccessControl(permissions);
    }
}

static void BoundedImports(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Original notebook");
    foreach (var (name, injection) in new[]
    {
        ("title", "UPDATE notebook SET title=CAST(zeroblob(2097152) AS TEXT)"),
        ("optional-id", "UPDATE notebook SET last_page_id=hex(zeroblob(1048576))"),
        ("asset-hash", "INSERT INTO assets VALUES(hex(zeroblob(1048576)),'image/png',1,1,X'00')"),
        ("schema", "PRAGMA writable_schema=ON; UPDATE sqlite_schema SET sql=sql||' /*'||hex(zeroblob(65536))||'*/' WHERE name='pages_position'; PRAGMA writable_schema=OFF")
    })
    {
        var snapshot = Path.Combine(location, $"oversized-{name}.lwb");
        database.Export(snapshot);
        using (var connection = Connect(snapshot)) Execute(connection, injection);
        using var input = File.OpenRead(snapshot);
        var originalHash = System.Security.Cryptography.SHA256.HashData(input);
        Throws<InvalidDataException>(() => library.Import(snapshot), $"Import accepted oversized {name} data.");
        input.Position = 0;
        Check(System.Security.Cryptography.SHA256.HashData(input).SequenceEqual(originalHash) && library.List().Count == 1,
            $"Rejected {name} data was published as a library notebook or modified in place.");
    }
    Console.WriteLine("PASS bounded reads for oversized imported titles, optional IDs, image identifiers, and schema definitions");
}

static async Task SnapshotValidation(string location)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Store typed snapshots");
    var book = database.Load();
    var pageId = book.Pages[0].Id;
    var scene = new Scene(pageId, [Ink(Guid.NewGuid(), 30, 10)]);
    await using (var writer = database.StartWriter())
    {
        Check(writer.TryEnqueue(new NotebookWrite(book with { Revision = 1 }, [scene])), "The valid snapshot fixture could not be saved.");
        await writer.FlushAsync(1);
    }
    var knownGood = Path.Combine(location, "known-good.lwb");
    database.Export(knownGood);
    var verifiedBytes = File.ReadAllBytes(knownGood);
    using (var connection = Connect(database.Path)) Execute(connection, "UPDATE elements SET payload=X'FF'");
    var damagedBytes = File.ReadAllBytes(database.Path);
    var previousManagedBackups = library.ListBackups(database.Id).Count;
    Throws<InvalidDataException>(() => database.Export(knownGood), "A structurally valid but malformed editable scene replaced a good export.");
    Throws<InvalidDataException>(() => database.Backup(), "A malformed editable scene was published as a manual backup.");
    Check(library.ListBackups(database.Id).Count == previousManagedBackups, "A failed manual backup left a final file.");
    await using (var writer = database.StartWriter())
    {
        await ThrowsAsync<InvalidDataException>(() => writer.ExportRecoveryAsync(knownGood), "Recovery copy reported success with unreadable editable content.");
    }
    Check(damagedBytes.SequenceEqual(File.ReadAllBytes(database.Path)) && verifiedBytes.SequenceEqual(File.ReadAllBytes(knownGood)),
        "Failed typed validation modified the original or the last known-good snapshot.");
    EqualScene(scene, library.RestoreBackup(knownGood).LoadPage(pageId));
    Console.WriteLine("PASS typed validation before editable/manual/recovery publication preserves both a suspect original and the last verified snapshot");
}

static async Task LargeNotebook(string location, bool stress)
{
    var library = new NotebookLibrary(location);
    var database = library.Create("Measured storage workload");
    var book = database.Load();
    var pages = Enumerable.Range(1, 100).Select(index => Page.Create($"Page {index}")).ToImmutableArray();
    var page = pages[0];
    var assets = Enumerable.Range(0, 10).Select(index => GenerateTestPng(index)).ToImmutableArray();
    var strokes = stress ? 10_000 : 2_000;
    var items = ImmutableArray.CreateBuilder<Element>(strokes + 110);
    for (var index = 0; index < strokes; index++) items.Add(Ink(Guid.NewGuid(), 100, index));
    for (var index = 0; index < 100; index++)
        items.Add(new Element(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(index, index + 230, 20, 60), ElementTransform.Identity, Shape: new ShapeData(0xFF443177, 2)));
    for (var index = 0; index < assets.Length; index++)
        items.Add(new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(index * 30, 320, 32, 32), ElementTransform.Identity, Image: new ImageData(assets[index].Hash)));
    var pageScene = new Scene(page.Id, items.ToImmutable());
    var newBook = book with { Pages = pages, LastPageId = page.Id, Revision = 1 };
    await using var writer = database.StartWriter();
    var clock = Stopwatch.StartNew();
    Check(writer.TryEnqueue(new NotebookWrite(newBook, [pageScene], assets)), "Large write was rejected.");
    await writer.FlushAsync(1);
    var first = clock.Elapsed.TotalMilliseconds;
    clock.Restart();
    Check(database.Load().Pages.Length == 100, "Large metadata load lost pages.");
    var libraryMs = clock.Elapsed.TotalMilliseconds;
    clock.Restart();
    Check(database.LoadPage(page.Id).Elements.Length == items.Count, "Large writable page lost elements.");
    var load = clock.Elapsed.TotalMilliseconds;
    clock.Restart();
    foreach (var asset in assets) Check(database.LoadAsset(asset.Hash)?.Bytes.SequenceEqual(asset.Bytes) == true, "Large page lost a distinct image asset.");
    var assetLoad = clock.Elapsed.TotalMilliseconds;
    var samples = new List<double>();
    for (var revision = 2; revision <= 21; revision++)
    {
        pageScene = pageScene with { Elements = pageScene.Elements.Add(Ink(Guid.NewGuid(), 100, revision)) };
        clock.Restart();
        Check(writer.TryEnqueue(new NotebookWrite(newBook with { Revision = revision }, [pageScene])), "Incremental edit was rejected.");
        await writer.FlushAsync(revision);
        samples.Add(clock.Elapsed.TotalMilliseconds);
    }
    samples.Sort();
    Console.WriteLine($"PASS storage workload (100 page records, {strokes:N0} × 100-point strokes, 100 shapes, 10 distinct 2 MP PNG assets). Full write {first:N1} ms, metadata {libraryMs:N1} ms, cold page read {load:N1} ms, compressed asset reads {assetLoad:N1} ms, incremental commit p95 {samples[18]:N1} ms, max {samples[^1]:N1} ms.");
}

static Asset GenerateTestPng(int index, bool addNoise = false)
{
    const int width = 1920;
    const int height = 1080;
    using var file = new MemoryStream();
    file.Write([137, 80, 78, 71, 13, 10, 26, 10]);
    Span<byte> header = stackalloc byte[13];
    header.Clear();
    BinaryPrimitives.WriteInt32BigEndian(header, width);
    BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
    header[8] = 8; // Eight-bit grayscale, unfiltered samples.
    AppendChunk(file, "IHDR"u8, header);
    using var compressed = new MemoryStream();
    using (var zip = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
    {
        var row = new byte[width + 1];
        var random = new Random(index);
        for (var y = 0; y < height; y++)
        {
            if (addNoise) random.NextBytes(row.AsSpan(1));
            else for (var x = 0; x < width; x++) row[x + 1] = (byte)(x / 5 + y / 7 + (x / 510) * (y / 320) * index * 9 + index);
            zip.Write(row);
        }
    }
    AppendChunk(file, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
    AppendChunk(file, "IEND"u8, []);
    return Asset.Create("image/png", width, height, file.ToArray());
}

static void AppendChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
{
    Span<byte> value = stackalloc byte[4];
    BinaryPrimitives.WriteInt32BigEndian(value, data.Length);
    stream.Write(value);
    stream.Write(type);
    stream.Write(data);
    var crc = uint.MaxValue;
    foreach (var octet in type) crc = FoldCrcByte(crc, octet);
    foreach (var octet in data) crc = FoldCrcByte(crc, octet);
    BinaryPrimitives.WriteUInt32BigEndian(value, ~crc);
    stream.Write(value);
}

static uint FoldCrcByte(uint crc, byte octet)
{
    crc ^= octet;
    for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320 : 0);
    return crc;
}

static Element Ink(Guid id, int count, int seed)
{
    var points = Enumerable.Range(0, count).Select(index => new InkPoint(20 + index * 1.25,
        20 + seed % 200 + Math.Sin(index / 5.0) * 8, .15f + (index % 20) * .035f, index * 3, -12, 22)).ToImmutableArray();
    return new Element(id, ElementKind.Ink, new Bounds(20, 12 + seed % 200, count * 1.25, 16), ElementTransform.Identity,
        Ink: new InkData(points, 0xFF103377, 4.2, true, .44, HasPressure: true));
}

static Asset Pixel() => Asset.Create("image/png", 1, 1,
    Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aEq0AAAAASUVORK5CYII="));

static SqliteConnection Connect(string path)
{
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 4, ForeignKeys = true
    }.ToString());
    connection.Open();
    return connection;
}

static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
{
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    command.ExecuteNonQuery();
}

static long ReadInt(SqliteConnection connection, string sql)
{
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return (long)command.ExecuteScalar()!;
}

static void EqualScene(Scene expected, Scene actual)
{
    Check(expected.PageId == actual.PageId && expected.Elements.Length == actual.Elements.Length, "Scene identity or element count changed.");
    foreach (var (left, right) in expected.Elements.Zip(actual.Elements))
    {
        if (left.Ink is not null && right.Ink is not null)
        {
            Check(left.Ink.Points.SequenceEqual(right.Ink.Points), "Raw coordinates, pressure, timestamps, or tilt changed on round-trip.");
            Check(left with { Ink = left.Ink with { Points = [] } } == right with { Ink = right.Ink with { Points = [] } }, "Ink style or position changed.");
        }
        else Check(left == right, "Editable object payload or stacking order changed.");
    }
}

static void Check(bool pass, string message)
{
    if (!pass) throw new InvalidOperationException(message);
}

static T Throws<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T failure) { return failure; }
    throw new InvalidOperationException(message);
}

static void ThrowsAny(Action action, string message, params Type[] expected)
{
    try { action(); }
    catch (Exception exception) when (expected.Any(type => type.IsInstanceOfType(exception))) { return; }
    throw new InvalidOperationException(message);
}

static async Task ThrowsAsync<T>(Func<Task> action, string message) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException(message);
}
