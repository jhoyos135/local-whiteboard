using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;

namespace LocalWhiteboard.PenCheck;

internal static class Program
{
    private const string RunPrefix = "LocalWhiteboard.PenCheck.";

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 0)
                throw new ArgumentException("Open LocalWhiteboard.PenCheck.exe from the extracted hardware check kit.");
            return StartPractice();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            MessageBox.Show(error.Message, "Local Whiteboard pen check", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private static int StartPractice()
    {
        var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Fixture"));
        var run = Directory.CreateTempSubdirectory(RunPrefix);
        var data = run.CreateSubdirectory("Data");
        CopyFixture(new DirectoryInfo(Path.Combine(fixture, "Data")), data);
        var manifest = Path.Combine(fixture, "reference-workload.json");
        File.Copy(manifest, Path.Combine(run.FullName, "reference-workload.json"));
        File.Copy(Path.Combine(fixture, "..", "kit-manifest.json"), Path.Combine(run.FullName, "kit-manifest.json"));
        using var description = JsonDocument.Parse(File.ReadAllText(manifest));
        File.WriteAllText(Path.Combine(data.FullName, "preferences.json"),
            JsonSerializer.Serialize(new { LastNotebook = description.RootElement.GetProperty("NotebookId").GetGuid() }));

        var result = RunApplication(data.FullName);
        if (result == 0 && File.Exists(Path.Combine(run.FullName, "pen-timing.json")))
            MessageBox.Show($"Pen check saved its timing report in\n\n{run.FullName}", "Local Whiteboard pen check");
        return result;
    }

    private static int RunApplication(string path)
    {
        var data = new DirectoryInfo(Path.GetFullPath(path));
        if (data.Name != "Data" || data.Parent is not { } run ||
            !run.Name.StartsWith(RunPrefix, StringComparison.Ordinal) ||
            !string.Equals(run.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(run.FullName, "reference-workload.json")))
            throw new ArgumentException("Open the pen check without arguments to create a separate test library.");

        var fixtureManifest = Path.Combine(run.FullName, "reference-workload.json");
        using var description = JsonDocument.Parse(File.ReadAllText(fixtureManifest));
        var id = description.RootElement.GetProperty("NotebookId").GetGuid();
        var referenceHash = Hash(Path.Combine(data.FullName, "Notebooks", id.ToString("D"), "notebook.db"));
        var argumentsField = typeof(StartupEventArgs).GetField("_args", BindingFlags.Instance | BindingFlags.NonPublic);
        if (argumentsField?.FieldType != typeof(string[]) || argumentsField.IsInitOnly)
            throw new NotSupportedException("This WPF runtime does not support the pen check's isolated startup.");
        var app = new App();
        app.InitializeComponent();
        PenTimingRecorder? recorder = null;
        Exception? attachFailure = null;
        app.Startup += (_, startup) =>
        {
            // The release App raises Startup before choosing its data root. Set and verify the
            // pinned WPF event arguments here so a failure cannot fall through to the normal library.
            argumentsField.SetValue(startup, new[] { "--data-root", data.FullName });
            if (startup.Args is not ["--data-root", var root] ||
                !string.Equals(root, data.FullName, StringComparison.Ordinal))
                throw new InvalidOperationException("The pen check could not isolate the editor's data root.");

            _ = app.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var window = app.MainWindow;
                    if (window?.FindName("Board") is not BoardSurface board)
                        throw new InvalidOperationException("The release editor did not expose its drawing surface.");
                    recorder = new PenTimingRecorder(board, new WindowInteropHelper(window).Handle);
                }
                catch (Exception error)
                {
                    attachFailure = error;
                    app.Shutdown(1);
                }
            }, DispatcherPriority.Loaded);
        };
        try
        {
            var result = app.Run();
            if (attachFailure is not null)
                throw new InvalidOperationException($"Could not attach the pen recorder. {attachFailure.Message}", attachFailure);
            if (recorder is null)
                return 1;
            var application = typeof(App).Assembly;
            var assemblies = new[] { application, typeof(Scene).Assembly, typeof(NotebookLibrary).Assembly, typeof(CompositionTarget).Assembly };
            var report = new
            {
                RecordedUtc = DateTimeOffset.UtcNow,
                WindowsVersion = Environment.OSVersion.VersionString,
                ApplicationVersion = FileVersionInfo.GetVersionInfo(application.Location).ProductVersion,
                FixtureManifestSha256 = Hash(fixtureManifest),
                ReferenceNotebookSha256 = referenceHash,
                Binaries = assemblies.ToDictionary(assembly => assembly.GetName().Name!, assembly => Hash(assembly.Location)),
                WpfGraphicsSha256 = Hash(Path.Combine(AppContext.BaseDirectory, "wpfgfx_cor3.dll")),
                recorder.PenCapabilities,
                Timing = recorder.CreateReport()
            };
            using var output = new FileStream(Path.Combine(run.FullName, "pen-timing.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(output, report, new JsonSerializerOptions { WriteIndented = true });
            return result;
        }
        finally { recorder?.Dispose(); }
    }

    private static void CopyFixture(DirectoryInfo source, DirectoryInfo destination)
    {
        foreach (var file in source.EnumerateFiles())
            file.CopyTo(Path.Combine(destination.FullName, file.Name));
        foreach (var directory in source.EnumerateDirectories())
            CopyFixture(directory, destination.CreateSubdirectory(directory.Name));
    }

    private static string Hash(string filename)
    {
        using var file = File.OpenRead(filename);
        return Convert.ToHexString(SHA256.HashData(file));
    }
}
