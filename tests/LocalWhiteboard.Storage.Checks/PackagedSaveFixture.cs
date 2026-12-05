using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;

internal static class PackagedSaveFixture
{
    private const string Title = "Packaged save failure";
    private const string Marker = "packaged-save-failure-fixture.txt";
    private const string ReadyFile = "save-lock-ready.txt";
    private const string ReleaseFile = "release-save-lock.txt";

    internal static bool Supports(string mode) => mode is "--prepare-save-ui" or "--hold-save-ui-lock" or "--inspect-save-ui";

    internal static async Task RunAsync(string mode, string path)
    {
        var root = Path.GetFullPath(path);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(Path.GetDirectoryName(root), temp, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The fixture must be directly under TEMP.", nameof(path));

        if (mode == "--prepare-save-ui")
        {
            await PrepareAsync(root);
            return;
        }

        var marker = Path.Combine(root, Marker);
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0 || !File.Exists(marker) ||
            !Guid.TryParseExact(await File.ReadAllTextAsync(marker), "D", out var id))
            throw new InvalidDataException("This directory is not an isolated packaged save failure fixture.");
        var database = new NotebookLibrary(root).Open(id);
        if (database.Load().Title != Title) throw new InvalidDataException("The fixture does not contain the expected notebook.");

        if (mode == "--hold-save-ui-lock") await HoldLockAsync(root, database);
        else Inspect(database);
    }

    private static async Task PrepareAsync(string root)
    {
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("Choose a fresh directory directly under TEMP.");
        var database = new NotebookLibrary(root).Create(Title);
        var notebook = database.Load();
        var page = notebook.Pages[0] with { Viewport = new Viewport(.65, 40, 18) };
        var element = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(40, 50, 360, 60), ElementTransform.Identity,
            Text: new TextData("Last locally saved text", 24, 0xFF101820));
        await using (var writer = database.StartWriter())
        {
            var edit = notebook with { Revision = 1, Pages = [page] };
            if (!writer.TryEnqueue(new NotebookWrite(edit, [new Scene(page.Id, [element])])))
                throw new InvalidOperationException("The starting fixture edit could not be scheduled.");
            await writer.FlushAsync(1);
        }
        await File.WriteAllTextAsync(Path.Combine(root, Marker), database.Id.ToString("D"));
        Console.WriteLine($"Prepared '{Title}' at {root}");
        Inspect(database);
    }

    private static async Task HoldLockAsync(string root, NotebookDatabase database)
    {
        var ready = Path.Combine(root, ReadyFile);
        var release = Path.Combine(root, ReleaseFile);
        if (File.Exists(ready) || File.Exists(release)) throw new IOException("The fixture has a prior lock signal. Choose a fresh fixture.");
        using var connection = SqliteFormat.Connect(database.Path, writable: true);
        using var transaction = connection.BeginTransaction();
        await using (var signal = new FileStream(ready, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        await using (var writer = new StreamWriter(signal))
            await writer.WriteAsync(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            Console.WriteLine($"The fixture writer is blocked. Create {release} to release it, or wait for the five-minute limit.");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(release) && timer.Elapsed < TimeSpan.FromMinutes(5)) await Task.Delay(100);
            transaction.Rollback();
        }
        finally
        {
            File.Delete(ready);
            File.Delete(release);
        }
        Console.WriteLine("Released the disposable fixture lock.");
    }

    private static void Inspect(NotebookDatabase database)
    {
        var notebook = database.Load();
        var page = database.LoadPage(notebook.Pages[0].Id);
        Console.WriteLine($"Revision {notebook.Revision}. Objects [{string.Join(", ", page.Elements.Select(element => element.Kind))}].");
    }
}
