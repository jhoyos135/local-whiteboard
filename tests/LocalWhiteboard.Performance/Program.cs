using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;

internal static class Program
{
    private const string Title = "Reference workload notebook";
    private const string Manifest = "reference-workload.json";
    private const string ReferencePage = "1. Reference page";
    private const string Neighbor = "2. Neighbor page";
    private const int StrokeCount = 2_000;
    private const int PointsPerStroke = 100;
    private const int ObjectsPerPage = 100;
    private const int ImageCount = 10;
    private const int PageCount = 100;
    private const int LibrarySize = 24;
    private const int FullSceneCount = 12;
    private const int SourceImageWidth = 1_920;
    private const int SourceImageHeight = 1_080;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [MTAThread]
    private static async Task<int> Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["--prepare", var destination]:
                    await BuildFixture(RequireScratchPath(destination), canvas: false);
                    return 0;
                case ["--prepare", var destination, "--canvas"]:
                    await BuildFixture(RequireScratchPath(destination), canvas: true);
                    return 0;
                case ["--measure", var executable, var root, var repetitions] when
                    int.TryParse(repetitions, out var samples) && samples is >= 3 and <= 50:
                    MeasureApplication(Path.GetFullPath(executable), RequireScratchPath(root), samples);
                    return 0;
                default:
                    Console.Error.WriteLine("Use --prepare TEMP_PATH [--canvas] or --measure APP_EXE TEMP_PATH SAMPLE_COUNT (3–50).");
                    return 2;
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task BuildFixture(string root, bool canvas)
    {
        if (Directory.Exists(root) || File.Exists(root))
            throw new IOException("Choose a new scratch directory for the fixture.");

        var library = new NotebookLibrary(Path.Combine(root, "Data"));
        for (var i = 1; i < LibrarySize; i++)
            _ = library.Create($"Supplemental notebook {i:00}");

        var database = library.Create(Title);
        var notebook = database.Load();
        var pages = Enumerable.Range(0, PageCount).Select(index => index switch
        {
            0 => "Reference page",
            1 => "Neighbor page",
            _ => $"Page {index + 1}"
        }).Select(title => canvas ? Page.CreateCanvas(title) : Page.Create(title)).ToImmutableArray();
        var assets = Enumerable.Range(0, ImageCount).Select(MakeImage).ToImmutableArray();
        var fullPages = new[] { 0, 5, 14, 23, 32, 41, 50, 59, 68, 77, 86, 99 };
        await using (var writer = database.StartWriter())
        {
            for (var i = 0; i < fullPages.Length; i++)
            {
                var page = pages[fullPages[i]];
                notebook = notebook with { Pages = pages, LastPageId = pages[0].Id, Revision = i + 1 };
                var scene = MakeScene(page, i, assets);
                if (!writer.TryEnqueue(new NotebookWrite(notebook, [scene], i == 0 ? assets : [])))
                    throw new IOException($"Could not enqueue the fixture page {page.Title}.");
                await writer.FlushAsync(notebook.Revision);
            }
        }

        var manifest = new Workload(database.Id, PageCount, LibrarySize, FullSceneCount, StrokeCount, PointsPerStroke,
            ObjectsPerPage, ImageCount, SourceImageWidth, SourceImageHeight, new FileInfo(database.Path).Length, canvas);
        var description = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(root, Manifest), description);
        Console.WriteLine(description);
        Console.WriteLine($"Prepared fixture at {root}");
    }

    private static Scene MakeScene(Page page, int seed, ImmutableArray<Asset> images)
    {
        var elements = ImmutableArray.CreateBuilder<Element>(StrokeCount + ObjectsPerPage + images.Length);
        for (var i = 0; i < StrokeCount; i++)
        {
            var x = 14 + (i * 37 + seed) % 730;
            var y = 18 + (i * 113 + seed) % 1_000;
            var points = ImmutableArray.CreateBuilder<InkPoint>(PointsPerStroke);
            for (var point = 0; point < PointsPerStroke; point++)
            {
                points.Add(new InkPoint(x + point * 0.58, y + Math.Sin(point / 8d + i) * 7,
                    0.2f + (point % 20) * 0.036f, point * 4, -12, 22));
            }
            var samples = points.MoveToImmutable();
            var brush = new InkData(samples, 0xff24344b, 2.2, false, .28, HasPressure: true);
            elements.Add(new Element(Guid.NewGuid(), ElementKind.Ink, DocumentGeometry.GetStrokeBounds(samples, brush.Width),
                ElementTransform.Identity, Ink: brush));
        }
        for (var i = 0; i < ObjectsPerPage; i++)
        {
            var area = new Bounds(20 + i * 61 % 670, 15 + i * 139 % 950, 96, 32);
            var item = i % 2 == 0
                ? new Element(Guid.NewGuid(), ElementKind.Text, area, ElementTransform.Identity,
                    Text: new TextData($"Editable text {i}", 13, 0xff1a3c2e))
                : new Element(Guid.NewGuid(), ElementKind.Rectangle, area, ElementTransform.Identity,
                    Shape: new ShapeData(0xff344235, 1.5));
            elements.Add(item);
        }
        for (var i = 0; i < images.Length; i++)
        {
            var bounds = i == images.Length - 1
                ? new Bounds(page.Width / 2 - 84, page.Height / 2 - 50, 168, 100)
                : new Bounds(65 + i % 3 * 236, 70 + i / 3 * 309, 170, 96);
            elements.Add(new Element(Guid.NewGuid(), ElementKind.Image, bounds, ElementTransform.Identity,
                Image: new ImageData(images[i].Hash)));
        }
        return new Scene(page.Id, elements.MoveToImmutable());
    }

    private static Asset MakeImage(int seed)
    {
        const int channels = 4;
        var stride = SourceImageWidth * channels;
        var pixels = new byte[stride * SourceImageHeight];
        for (var y = 0; y < SourceImageHeight; y++)
        {
            for (var x = 0; x < SourceImageWidth; x++)
            {
                var offset = y * stride + x * channels;
                var shade = (x / 4 + y / 3 + (x / 96) * (y / 74) * (seed + 1)) % 148;
                var sentinel = seed == ImageCount - 1 && x is >= 720 and <= 1_200 && y is >= 360 and <= 720;
                pixels[offset] = sentinel ? (byte)174 : (byte)(48 + shade);
                pixels[offset + 1] = sentinel ? (byte)15 : (byte)(38 + (shade + seed * 7) % 153);
                pixels[offset + 2] = sentinel ? (byte)235 : (byte)(36 + (shade + seed * 13) % 138);
                pixels[offset + 3] = 255;
            }
        }
        var source = BitmapSource.Create(SourceImageWidth, SourceImageHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        source.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = new MemoryStream();
        encoder.Save(output);
        return Asset.Create("image/png", SourceImageWidth, SourceImageHeight, output.ToArray());
    }

    private static void MeasureApplication(string executable, string root, int repetitions)
    {
        if (!File.Exists(executable))
            throw new FileNotFoundException("Specify an unpacked Windows application executable.", executable);
        var manifest = JsonSerializer.Deserialize<Workload>(File.ReadAllText(Path.Combine(root, Manifest)))
            ?? throw new InvalidDataException("Prepare a fixture before measuring.");
        if (manifest.Pages != PageCount || manifest.FullScenes != FullSceneCount || manifest.Strokes != StrokeCount ||
            manifest.SamplesPerStroke != PointsPerStroke || manifest.Images != ImageCount)
            throw new InvalidDataException("The fixture was created for a different workload.");

        Console.WriteLine($"Measuring {executable}");
        var data = Path.Combine(root, "Data");
        var launchTrials = new List<LaunchTrial>(repetitions);
        for (var trial = 0; trial < repetitions; trial++)
        {
            var rebuild = !File.Exists(Path.Combine(data, "Cache", "library.json"));
            var startedAt = DateTimeOffset.UtcNow;
            var started = Stopwatch.GetTimestamp();
            using var process = Start(executable, data);
            var processStarted = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            try
            {
                var window = FindMainWindow(process, "Local Whiteboard");
                var windowFound = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                _ = Find(process, window, name: Title, type: ControlType.ListItem);
                var rowFound = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                launchTrials.Add(new LaunchTrial(trial + 1, rebuild, process.Id, window.Current.NativeWindowHandle,
                    startedAt, processStarted, windowFound, rowFound));
                Console.WriteLine($"Cold process to populated library {trial + 1}: {rowFound:F1} ms " +
                    $"({(rebuild ? "catalog rebuild" : "catalog exists")}, Process.Start returned at " +
                    $"{processStarted:F1} ms, main HWND/UIA window found at {windowFound:F1} ms)");
            }
            finally { Close(process); }
        }

        var pageHeadings = new List<double>(repetitions);
        var fullyRendered = new List<double>(repetitions);
        double firstPageReady;
        using (var process = Start(executable, data))
        {
            try
            {
                var window = FindMainWindow(process, "Local Whiteboard");
                var referenceNotebook = Find(process, window, name: Title, type: ControlType.ListItem);
                var libraryMemory = GetMemory(process);
                Selection(referenceNotebook).Select();
                var open = Find(process, window, name: "Open selected", type: ControlType.Button);
                var openedAt = Stopwatch.GetTimestamp();
                ((InvokePattern)open.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                window = FindMainWindow(process, $"{Title} — Local Whiteboard");
                var board = Find(process, window, "Drawing surface", ControlType.Pane);
                var rect = board.Current.BoundingRectangle;
                var centerX = (int)Math.Round(rect.Left + rect.Width / 2);
                var centerY = (int)Math.Round(rect.Top + rect.Height / 2);
                using var desktop = new DesktopPixel(centerX, centerY);
                WaitFor(process, "the embedded marker on the visible reference page", desktop.IsMarker);
                firstPageReady = Stopwatch.GetElapsedTime(openedAt).TotalMilliseconds;
                Console.WriteLine($"First reference page with its embedded images: {firstPageReady:F1} ms");
                var initialMemory = GetMemory(process);
                for (var trial = 0; trial < repetitions; trial++)
                {
                    var neighbor = Find(process, window, Neighbor, ControlType.ListItem);
                    Selection(neighbor).Select();
                    WaitFor(process, "blank neighbor page", desktop.IsWhite);
                    WaitFor(process, "committed last-page position", () => IsSaved(window));
                    var row = Find(process, window, ReferencePage, ControlType.ListItem);
                    var started = Stopwatch.GetTimestamp();
                    Selection(row).Select();
                    WaitFor(process, "reference page heading", () =>
                        FindOnce(window, automationId: "PageHeading")?.Current.Name == ReferencePage);
                    var heading = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    WaitFor(process, "reference page's redrawn embedded marker", desktop.IsMarker);
                    var complete = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    pageHeadings.Add(heading);
                    fullyRendered.Add(complete);
                    Console.WriteLine($"Cached reference page {trial + 1}: heading {heading:F1} ms, embedded image on display {complete:F1} ms");
                }
                var finalMemory = GetMemory(process);
                Console.WriteLine($"Memory (working set/private bytes MiB): library {libraryMemory}, first page {initialMemory}, after switching {finalMemory}");
            }
            finally { Close(process); }
        }

        var firstActivation = launchTrials.Select(trial => trial.ReferenceRowFoundMs).ToArray();
        Summarize("Cold populated library", firstActivation, 2_000);
        Summarize("Cached page heading", pageHeadings, null);
        Summarize("Cached reference page including images on-screen", fullyRendered, 500);
        using var assembly = File.OpenRead(Path.Combine(Path.GetDirectoryName(executable)!, "LocalWhiteboard.dll"));
        var result = JsonSerializer.Serialize(new
        {
            Fixture = manifest,
            Executable = executable,
            AssemblySha256 = Convert.ToHexString(SHA256.HashData(assembly)),
            LaunchTrials = launchTrials,
            LibraryMs = firstActivation,
            FirstReferencePageMs = firstPageReady,
            HeadingMs = pageHeadings,
            FullyRenderedMs = fullyRendered
        }, new JsonSerializerOptions { WriteIndented = true });
        var evidence = Path.Combine(root, $"measurements-{Guid.NewGuid():N}.json");
        File.WriteAllText(evidence, result);
        Console.WriteLine($"Measurements: {evidence}");
    }

    private static Process Start(string executable, string root)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)! };
        info.ArgumentList.Add("--data-root");
        info.ArgumentList.Add(root);
        return Process.Start(info) ?? throw new IOException("Could not launch the test application.");
    }

    private static void Close(Process process)
    {
        if (process.HasExited)
            return;
        if (!process.CloseMainWindow() || !process.WaitForExit(5_000))
        {
            process.Kill();
            process.WaitForExit(5_000);
            throw new IOException("The isolated test application did not close gracefully.");
        }
    }

    private static AutomationElement FindMainWindow(Process process, string title) => Wait(process, title, () =>
        AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id),
            new PropertyCondition(AutomationElement.NameProperty, title),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window))));

    private static AutomationElement Find(Process process, AutomationElement window, string? name = null,
        ControlType? type = null, string? automationId = null) => Wait(process, name ?? automationId ?? "control", () =>
        FindOnce(window, name, type, automationId));

    private static AutomationElement? FindOnce(AutomationElement window, string? name = null, ControlType? type = null,
        string? automationId = null)
    {
        var conditions = new List<Condition>();
        if (name is not null) conditions.Add(new PropertyCondition(AutomationElement.NameProperty, name));
        if (type is not null) conditions.Add(new PropertyCondition(AutomationElement.ControlTypeProperty, type));
        if (automationId is not null) conditions.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
        var condition = conditions.Count == 1 ? conditions[0] : new AndCondition([.. conditions]);
        return window.FindFirst(TreeScope.Descendants, condition);
    }

    private static T Wait<T>(Process process, string description, Func<T?> test) where T : class
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < Timeout)
        {
            if (process.HasExited)
                throw new IOException($"Local Whiteboard exited with status {process.ExitCode} while waiting for {description}.");
            try
            {
                if (test() is T result)
                    return result;
            }
            catch (ElementNotAvailableException) { }
            Thread.Sleep(8);
        }
        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private static void WaitFor(Process process, string description, Func<bool> test) =>
        _ = Wait(process, description, () => test() ? string.Empty : null);

    private static SelectionItemPattern Selection(AutomationElement element) =>
        (SelectionItemPattern)element.GetCurrentPattern(SelectionItemPattern.Pattern);

    private static bool IsSaved(AutomationElement window) =>
        FindOnce(window, automationId: "SaveStatus")?.Current.Name.StartsWith("Saved locally", StringComparison.Ordinal) == true;

    private static string GetMemory(Process process)
    {
        process.Refresh();
        return $"{process.WorkingSet64 / 1_048_576d:F1}/{process.PrivateMemorySize64 / 1_048_576d:F1}";
    }

    private static void Summarize(string label, IReadOnlyList<double> timings, int? target)
    {
        var sorted = timings.Order().ToArray();
        var count = sorted.Length;
        var median = count % 2 == 0 ? (sorted[count / 2 - 1] + sorted[count / 2]) / 2 : sorted[count / 2];
        var p95 = sorted[(int)Math.Ceiling(count * 0.95) - 1];
        var targetResult = target is not { } limit ? string.Empty : $", target {limit} ms, {sorted.Count(value => value <= limit)}/{count} within target";
        Console.WriteLine($"{label}: median {median:F1} ms, p95 {p95:F1} ms, max {sorted[^1]:F1} ms{targetResult}.");
    }

    private static string RequireScratchPath(string path)
    {
        var result = Path.GetFullPath(path);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        if (!result.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || result == temp)
            throw new ArgumentException("Use a dedicated directory under the current temporary folder.", nameof(path));
        return result;
    }

    private sealed record Workload(Guid NotebookId, int Pages, int Notebooks, int FullScenes, int Strokes,
        int SamplesPerStroke, int OtherObjects, int Images, int ImageWidth, int ImageHeight, long DatabaseBytes, bool Canvas);

    private sealed record LaunchTrial(int Trial, bool RebuiltCatalog, int ProcessId, int MainWindowHandle,
        DateTimeOffset StartedUtc, double ProcessStartReturnedMs, double MainWindowFoundMs, double ReferenceRowFoundMs);

    private sealed class DesktopPixel : IDisposable
    {
        private readonly int _x;
        private readonly int _y;
        private readonly IntPtr _dc;

        internal DesktopPixel(int x, int y)
        {
            _x = x;
            _y = y;
            _dc = GetDC(IntPtr.Zero);
            if (_dc == IntPtr.Zero)
                throw new IOException("The desktop display is unavailable for measuring rendered content.");
        }

        internal bool IsMarker() => Read() is (>= 216, <= 40, >= 145 and <= 196);
        internal bool IsWhite() => Read() is (>= 238, >= 238, >= 238);

        private (byte Red, byte Green, byte Blue) Read()
        {
            var rgb = GetPixel(_dc, _x, _y);
            if (rgb == uint.MaxValue)
                throw new IOException("Could not sample the visible drawing surface.");
            return ((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16));
        }

        public void Dispose() => _ = ReleaseDC(IntPtr.Zero, _dc);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr window);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr window, IntPtr dc);

        [DllImport("gdi32.dll")]
        private static extern uint GetPixel(IntPtr dc, int x, int y);
    }
}
