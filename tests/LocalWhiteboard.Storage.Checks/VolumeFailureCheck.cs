using System.Diagnostics;
using System.Reflection;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;
using Microsoft.Data.Sqlite;

internal static class VolumeFailureCheck
{
    private const int MiB = 1024 * 1024;
    private const string Label = "LWBFAIL";
    private const string FolderPrefix = "LwbVolumeFailure-";
    private const string Filler = "filesystem-filler.bin";
    private const string Ready = "interrupted-write-ready.txt";

    internal static async Task RunAsync(string volumeRoot, string evidencePath, Asset asset)
    {
        var drive = ValidateVolume(volumeRoot);
        var evidence = ValidateEvidence(evidencePath, drive);
        foreach (var item in Directory.EnumerateFileSystemEntries(drive.RootDirectory.FullName))
        {
            var name = Path.GetFileName(item);
            if (name is not ("System Volume Information" or "$RECYCLE.BIN"))
                throw new IOException("Start with an empty disposable LWBFAIL volume. It contains another entry.");
        }
        var runId = Guid.NewGuid().ToString("N");
        var scratch = Path.Combine(drive.RootDirectory.FullName, FolderPrefix + runId);
        Directory.CreateDirectory(scratch);
        var runEvidence = Path.Combine(evidence, "v-" + runId[..12]);
        Directory.CreateDirectory(runEvidence);
        Console.WriteLine($"Private {drive.DriveFormat} volume {drive.Name} label {drive.VolumeLabel}, size {drive.TotalSize:N0} bytes. Evidence {runEvidence}.");
        await VerifyRetryAsync(drive, Path.Combine(scratch, "retry"), runEvidence, asset);
        await VerifyAbruptTerminationAsync(drive, Path.Combine(scratch, "crash"), runEvidence);
        Console.WriteLine("RESULT PASS genuine Windows filesystem exhaustion and interruption durability");
    }

    internal static async Task RunCrashChildAsync(string scratch, string evidence, Asset asset)
    {
        var folder = Path.GetFullPath(scratch);
        var root = Path.GetPathRoot(folder) ?? throw new IOException("The scratch path is missing a volume.");
        var drive = ValidateVolume(root);
        evidence = ValidateEvidence(evidence, drive);
        if (Path.GetFileName(folder) != "crash" || !Path.GetFileName(Path.GetDirectoryName(folder)!).StartsWith(FolderPrefix, StringComparison.Ordinal) ||
            Directory.Exists(folder) || File.Exists(Path.Combine(evidence, Ready)))
            throw new IOException("Crash mode requires the fresh isolated folders made by volume mode.");

        var fixture = CreateFixture(folder);
        await using var writer = fixture.Database.StartWriter();
        await AcknowledgeInitialAsync(fixture, writer);
        var diskError = FillDrive(drive, Path.Combine(folder, Filler));
        var sqlite = await ExpectSaveFailureAsync(fixture, writer, asset);
        var stats = $"Windows error {diskError}, SQLite {sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode}, free {drive.AvailableFreeSpace} bytes, acknowledged revision {writer.State.CommittedRevision}";
        var marker = Path.Combine(evidence, Ready);
        var staged = marker + ".staged";
        File.WriteAllText(staged, stats);
        File.Move(staged, marker);
        using var never = new ManualResetEvent(false);
        never.WaitOne(TimeSpan.FromMinutes(2));
        throw new TimeoutException("The parent did not terminate the disposable crash test process.");
    }

    private static async Task VerifyRetryAsync(DriveInfo drive, string folder, string evidence, Asset asset)
    {
        var fixture = CreateFixture(folder);
        var filler = Path.Combine(folder, Filler);
        var recovery = Path.Combine(evidence, "Volume-full-recovery.lwb");
        await using (var writer = fixture.Database.StartWriter())
        {
            await AcknowledgeInitialAsync(fixture, writer);
            try
            {
                var diskError = FillDrive(drive, filler);
                var sqlite = await ExpectSaveFailureAsync(fixture, writer, asset);
                Console.WriteLine($"PASS live Windows error {diskError} at {drive.AvailableFreeSpace} free bytes. SQLite {sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode} retained revision 2 and acknowledged only revision 1.");
                await writer.ExportRecoveryAsync(recovery).WaitAsync(TimeSpan.FromSeconds(45));
                Console.WriteLine("PASS saved retained edits to a separate writable volume while the original volume was still full.");
            }
            finally { File.Delete(filler); }

            Require(drive.AvailableFreeSpace > asset.Bytes.Length, "The private volume did not regain free space.");
            EnsureInitial(fixture);
            writer.Retry();
            await writer.FlushAsync(2).WaitAsync(TimeSpan.FromSeconds(45));
            Require(writer.State is { CommittedRevision: 2, Error: null, PendingCount: 0 }, "Retry did not acknowledge the formerly blocked edit.");
        }
        var reopened = new NotebookLibrary(fixture.Library.Root).Open(fixture.Database.Id);
        EnsureImageEdit(reopened, asset);
        EnsureImageEdit(new NotebookLibrary(Path.Combine(evidence, "import")).Import(recovery), asset);
        Console.WriteLine("PASS regained space, retried, reopened the original, and independently imported the recovery snapshot with the exact embedded image bytes.");
    }

    private static async Task VerifyAbruptTerminationAsync(DriveInfo drive, string folder, string evidence)
    {
        var marker = Path.Combine(evidence, Ready);
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The test executable has no path.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var argument in new[] { "--volume-full-crash-child", folder, evidence }) start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the isolated crash process.");
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (!File.Exists(marker) && !child.HasExited) await Task.Delay(35, limit.Token);
            if (!File.Exists(marker)) throw new IOException("The child did not acknowledge genuine volume exhaustion: " + await child.StandardError.ReadToEndAsync());
            Console.WriteLine("Observed before forcibly terminating the child: " + File.ReadAllText(marker) + ".");
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
            var filler = Path.Combine(folder, Filler);
            if (File.Exists(filler)) File.Delete(filler);
        }
        var library = new NotebookLibrary(Path.Combine(folder, "Library"));
        var database = library.Open(library.List().Single().Id);
        var notebook = database.Load();
        var scene = database.LoadPage(notebook.Pages[0].Id);
        var pending = database.LoadPending();
        Require(drive.AvailableFreeSpace > MiB && notebook.Revision == 1 && scene.Elements.Length == 1 &&
            scene.Elements[0].Text?.Value == "Acknowledged before filesystem exhaustion" &&
            pending.Count == 1 && pending[0].Stroke.Ink?.Points.Length == 2,
            "Forced termination at a full filesystem lost acknowledged text/checkpoints or leaked the failed image edit.");
        Console.WriteLine("PASS forcibly terminated a writer after genuine volume-full failure. Reopen retained the last acknowledged revision and both checkpoint samples, with no failed image element or duplicate.");
    }

    private static Fixture CreateFixture(string folder)
    {
        var library = new NotebookLibrary(Path.Combine(folder, "Library"));
        var database = library.Create("Full volume acceptance fixture");
        var notebook = database.Load();
        var pageId = notebook.Pages[0].Id;
        var text = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(25, 25, 400, 80), ElementTransform.Identity,
            Text: new TextData("Acknowledged before filesystem exhaustion", 22, 0xFF101820));
        var pending = new Element(Guid.NewGuid(), ElementKind.Ink, new Bounds(18, 130, 25, 15), ElementTransform.Identity,
            Ink: new InkData([new InkPoint(20, 132, .4f), new InkPoint(40, 142, .8f)], 0xFF101820, 2, false, .2, HasPressure: true));
        return new Fixture(library, database, notebook, new Scene(pageId, [text]), pending);
    }

    private static async Task AcknowledgeInitialAsync(Fixture fixture, NotebookSaveQueue writer)
    {
        Require(writer.TryEnqueue(new NotebookWrite(fixture.Notebook with { Revision = 1 }, [fixture.Scene])), "Acknowledged fixture edit was rejected.");
        Require(writer.TryEnqueuePending(fixture.Scene.PageId, fixture.Pending), "Acknowledged fixture checkpoint was rejected.");
        await writer.FlushAsync(1).WaitAsync(TimeSpan.FromSeconds(45));
        EnsureInitial(fixture);
    }

    private static async Task<SqliteException> ExpectSaveFailureAsync(Fixture fixture, NotebookSaveQueue writer, Asset asset)
    {
        var image = new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(50, 210, 180, 120), ElementTransform.Identity, Image: new ImageData(asset.Hash));
        var scene = fixture.Scene with { Elements = fixture.Scene.Elements.Add(image) };
        Require(writer.TryEnqueue(new NotebookWrite(fixture.Notebook with { Revision = 2 }, [scene], [asset])), "The failed edit was never queued.");
        try { await writer.FlushAsync(2).WaitAsync(TimeSpan.FromSeconds(45)); }
        catch (SqliteException error) when (error.SqliteErrorCode is 13 or 10)
        {
            Require(writer.State is { CommittedRevision: 1, Error: not null, PendingCount: 1 } && !writer.CanAccept,
                "The full filesystem falsely acknowledged a write or discarded its retained edit.");
            return error;
        }
        throw new IOException("The writer claimed the image edit was persisted while the filesystem could not allocate a cluster.");
    }

    private static int FillDrive(DriveInfo drive, string file)
    {
        var chunk = new byte[MiB];
        using var writer = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.WriteThrough);
        long scheduled = 0;
        while (scheduled < drive.TotalSize + MiB)
        {
            var count = (int)Math.Clamp(drive.AvailableFreeSpace, 512, chunk.Length);
            scheduled += count;
            try
            {
                writer.Write(chunk, 0, count);
                writer.Flush(flushToDisk: true);
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) is 39 or 112)
            {
                Require(drive.AvailableFreeSpace <= 4096, "Windows reported disk full before the private volume was exhausted.");
                return error.HResult & 0xFFFF;
            }
        }
        throw new IOException("The private test volume did not report genuine filesystem exhaustion within its bounded capacity.");
    }

    private static void EnsureInitial(Fixture fixture)
    {
        Require(fixture.Database.Load().Revision == 1 && fixture.Database.LoadPage(fixture.Scene.PageId).Elements.SequenceEqual(fixture.Scene.Elements) &&
            fixture.Database.LoadPending().Single().Stroke.Id == fixture.Pending.Id,
            "The acknowledged revision and checkpoint were not preserved exactly.");
    }

    private static void EnsureImageEdit(NotebookDatabase database, Asset asset)
    {
        var notebook = database.Load();
        var scene = database.LoadPage(notebook.Pages[0].Id);
        Require(notebook.Revision == 2 && scene.Elements.Length == 2 && scene.Elements[1].Image?.AssetHash == asset.Hash &&
            database.LoadAsset(asset.Hash)?.Bytes.SequenceEqual(asset.Bytes) == true && database.LoadPending().Count == 1,
            "A restored image edit lost its editable scene, original bytes, or independent checkpoint.");
    }

    private static DriveInfo ValidateVolume(string input)
    {
        var selected = Path.GetFullPath(input);
        var root = Path.GetPathRoot(selected);
        var system = Path.GetPathRoot(Environment.SystemDirectory);
        if (root is null || root.Length != 3 || root[1] != ':' || !selected.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            root.Equals(system, StringComparison.OrdinalIgnoreCase) || root.Equals(Path.GetPathRoot(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Provide the root of a separate disposable drive letter, never the system or temporary-file volume.");
        var drive = new DriveInfo(root);
        if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || drive.VolumeLabel != Label ||
            drive.DriveFormat is not ("FAT32" or "NTFS") || drive.TotalSize is < 64L * MiB or > 192L * MiB)
            throw new IOException("The empty disposable volume must be FAT32 or NTFS, labeled LWBFAIL, and between 64 and 192 MiB.");
        return drive;
    }

    private static string ValidateEvidence(string path, DriveInfo drive)
    {
        var evidence = Path.GetFullPath(path);
        var root = Path.GetPathRoot(evidence);
        if (root is null || root.Length != 3 || root[1] != ':' || root.Equals(drive.RootDirectory.FullName, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(evidence))
            throw new IOException("Use an existing writable evidence directory on a different local volume.");
        return evidence;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record Fixture(NotebookLibrary Library, NotebookDatabase Database, Notebook Notebook, Scene Scene, Element Pending);
}
