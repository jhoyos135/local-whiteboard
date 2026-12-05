using System.Collections.Immutable;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;
using Page = LocalWhiteboard.Core.Page;
using TextAlignment = LocalWhiteboard.Core.TextAlignment;

namespace LocalWhiteboard.BoardChecks;

internal static class ShellMixedDocumentChecks
{
    internal static void Run() => ShellEditingChecks.RunOnDispatcher(CheckRoundTripAsync);

    private static async Task CheckRoundTripAsync()
    {
        var scratch = Path.Combine(Path.GetTempPath(), $"LocalWhiteboard.MixedDocument.{Guid.NewGuid():N}");
        var library = new NotebookLibrary(scratch);
        var database = library.Create("Mixed editable round trip");
        var start = database.Load();
        var blank = start.Pages.Single();
        var ruled = Page.Create("A4 landscape", PaperSize.A4, landscape: true, background: PaperBackground.Ruled);
        var grid = Page.Create("Letter landscape", landscape: true, background: PaperBackground.Grid);
        var dotted = Page.Create("A4 portrait", PaperSize.A4, background: PaperBackground.Dotted);
        MainWindow? window = null;
        try
        {
            await using (var writer = database.StartWriter())
            {
                var fixture = start with { Revision = 1, Pages = [blank, ruled, grid, dotted] };
                Program.Require(writer.TryEnqueue(new NotebookWrite(fixture)), "Could not initialize the four-page fixture.");
                await writer.FlushAsync(fixture.Revision);
            }

            window = new MainWindow(library, scratch);
            await ShellEditingChecks.Call(window, "OpenDatabaseAsync", database);
            await ShellEditingChecks.Call(window, "ShowPageAsync", dotted.Id, true, true);
            var board = ArrangeEditor(window);
            var originals = MixedObjects();
            board.PasteElements(originals, new PointD(250, 235));
            var drawn = board.SelectedElements.ToArray();
            Program.Require(drawn.Length == originals.Length && drawn.Zip(originals).All(pair => pair.First.Id != pair.Second.Id &&
                pair.First with { Id = pair.Second.Id, Transform = pair.Second.Transform } == pair.Second),
                "Inserting the typed elements through the board changed their data.");

            var png = Path.Combine(scratch, "Transparent.png");
            var jpeg = Path.Combine(scratch, "Opaque.jpg");
            var pngBytes = WriteImage(png, new PngBitmapEncoder(), transparent: true);
            var jpegBytes = WriteImage(jpeg, new JpegBitmapEncoder { QualityLevel = 95 }, transparent: false);
            await ShellEditingChecks.Call(window, "AddImageFilesAsync", new[] { png, jpeg }, new PointD(182, 156));
            var images = board.SelectedElements.ToArray();
            Program.Require(images is [{ Kind: ElementKind.Image }, { Kind: ElementKind.Image }],
                "The editor could not import both image files.");
            File.Move(png, png + ".moved");
            File.Move(jpeg, jpeg + ".moved");

            var elements = drawn.Concat(images).ToArray();
            var ids = elements.Select(element => element.Id).ToArray();
            board.SelectElements(ids);
            var center = board.SelectionBounds?.Center ?? throw new InvalidOperationException("No editable selection bounds.");
            var transform = ElementTransform.Scale(1.13, 0.82, center)
                .Then(ElementTransform.Rotation(17, center)).Then(ElementTransform.Translation(28, 19));
            board.TransformSelection(transform);
            var transformed = elements.Select(element => element with { Transform = element.Transform.Then(transform) }).ToArray();
            RequireSameElements(transformed, board.SelectedElements);
            await ShellEditingChecks.Command(window, "Undo");
            board.SelectElements(ids);
            RequireSameElements(elements, board.SelectedElements);
            await ShellEditingChecks.Command(window, "Redo");
            board.SelectElements(ids);
            RequireSameElements(transformed, board.SelectedElements);

            board.SelectElements([images[0].Id]);
            await ShellEditingChecks.Command(window, "Lock");
            transformed[^2] = transformed[^2] with { Locked = true };
            await ShellEditingChecks.Command(window, "MoveUp");
            await ShellEditingChecks.Command(window, "MoveUp");
            board.ZoomBy(1.27);
            var viewport = board.Viewport;
            await ShellEditingChecks.Command(window, "Save");
            var before = database.Load();
            var pageOrder = new[] { blank, dotted with { Viewport = viewport }, ruled, grid };
            Program.Require(before.LastPageId == dotted.Id && before.Pages.Select(page => page.Id).SequenceEqual(pageOrder.Select(page => page.Id)) &&
                before.Pages.Select(page => (page.Width, page.Height, page.Background))
                    .SequenceEqual(pageOrder.Select(page => (page.Width, page.Height, page.Background))) &&
                before.Pages[1].Viewport == viewport, "The edited paper settings, order or camera did not reach SQLite.");

            // Compare the pre-close editor objects to the canonical SQLite objects and the raster after reopen.
            board.SelectElements(ids);
            RequireSameElements(transformed, board.SelectedElements);
            var editedPixels = Render(database, before.Pages[1], board.SelectedElements);
            await ShellEditingChecks.Command(window, "Library");
            Program.Require(!window.IsVisible && board.CurrentPage is null, "The original editor did not close cleanly.");
            window.Close();
            window = null;

            var reopenedLibrary = new NotebookLibrary(scratch);
            var reopened = reopenedLibrary.Open(start.Id);
            window = new MainWindow(reopenedLibrary, scratch);
            await ShellEditingChecks.Call(window, "OpenDatabaseAsync", reopened);
            board = ArrangeEditor(window);
            var restored = reopened.Load();
            Program.Require(restored.Pages.SequenceEqual(before.Pages) && restored.LastPageId == dotted.Id &&
                board.CurrentPage?.Id == dotted.Id && board.Viewport == viewport, "The reopened editor lost the paper settings, order or viewport.");
            var restoredScene = reopened.LoadPage(dotted.Id);
            RequireSameElements(transformed, restoredScene.Elements);
            board.SelectElements(ids);
            RequireSameElements(transformed, board.SelectedElements);
            Program.Require(reopened.LoadAsset(images[0].Image!.AssetHash)?.Bytes.SequenceEqual(pngBytes) == true &&
                reopened.LoadAsset(images[1].Image!.AssetHash)?.Bytes.SequenceEqual(jpegBytes) == true,
                "Moving the source files changed the embedded PNG or JPEG bytes.");
            Program.Require(editedPixels.AsSpan().SequenceEqual(Render(reopened, restored.Pages[1], restoredScene.Elements)),
                "The mixed page raster changed after closing and reopening SQLite.");

            var movement = ElementTransform.Translation(12, -6);
            board.TransformSelection(movement);
            transformed = transformed.Select(element => element.Locked ? element
                : element with { Transform = element.Transform.Then(movement) }).ToArray();
            await ShellEditingChecks.Command(window, "Save");
            RequireSameElements(transformed, reopened.LoadPage(dotted.Id).Elements);
            Console.WriteLine("PASS all four papers, pressure ink and overlapping marker, all shapes, styled text and both image formats reopened with exact objects, stacking, raster and viewport");
            Console.WriteLine("PASS a mixed transform was undoable and redoable, and the reopened selection remained editable with its locked PNG protected");
            await CheckInsertionDuringStrokeAsync(window, reopened, board, dotted.Id, png + ".moved", pngBytes);
        }
        finally
        {
            if (window is not null)
            {
                await ShellEditingChecks.Call(window, "CloseEditorAsync");
                window.Close();
            }
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static async Task CheckInsertionDuringStrokeAsync(MainWindow window, NotebookDatabase database, BoardSurface board,
        Guid pageId, string imagePath, byte[] imageBytes)
    {
        var startingElements = database.LoadPage(pageId).Elements;
        board.Tool = BoardTool.Pen;
        Program.StartPen(board, 230, 300);
        Program.Move(board, 250, 310);

        var insertion = ShellEditingChecks.Call(window, "AddImageFilesAsync", new[] { imagePath }, new PointD(320, 330));
        var next = await Task.WhenAny(insertion, Task.Delay(TimeSpan.FromMilliseconds(350)));
        Program.Require(next != insertion && board.IsGestureActive,
            "Completing the background image import interrupted the active stroke.");
        Program.Move(board, 290, 315);
        board.CommitGesture();
        await insertion.WaitAsync(TimeSpan.FromSeconds(5));
        await ShellEditingChecks.Command(window, "Save");

        var stored = database.LoadPage(pageId);
        RequireSameElements(startingElements, stored.Elements.Take(startingElements.Length).ToArray());
        var additions = stored.Elements.Skip(startingElements.Length).ToArray();
        Program.Require(additions is [{ Ink.Points: [var first, _, var last] }, { Image: { } }] &&
            Math.Abs(first.X - 230) < 0.01 && Math.Abs(last.X - 290) < 0.01 &&
            database.LoadAsset(additions[1].Image!.AssetHash)?.Bytes.SequenceEqual(imageBytes) == true,
            "The complete stroke and the embedded image did not persist in their editing order.");
        await ShellEditingChecks.Command(window, "Undo");
        await ShellEditingChecks.Command(window, "Save");
        RequireSameElements(stored.Elements.RemoveAt(stored.Elements.Length - 1), database.LoadPage(pageId).Elements);
        await ShellEditingChecks.Command(window, "Redo");
        await ShellEditingChecks.Command(window, "Save");
        RequireSameElements(stored.Elements, database.LoadPage(pageId).Elements);
        Console.WriteLine("PASS an image import completing during a stroke waited for release, then saved the full stroke and image as separate edits");
    }

    private static BoardSurface ArrangeEditor(MainWindow window)
    {
        var root = (FrameworkElement)window.Content;
        var size = new Size(1_224, 780);
        root.Measure(size);
        root.Arrange(new Rect(size));
        return (BoardSurface)window.FindName("Board");
    }

    private static Element[] MixedObjects()
    {
        ImmutableArray<InkPoint> pressure = [new(130, 163, 0.08f), new(174, 178, 0.24f), new(248, 171, 0.81f), new(310, 189, 1f)];
        ImmutableArray<InkPoint> marker = [new(144, 174, 0.5f), new(225, 170, 0.5f), new(296, 182, 0.5f)];
        Element Stroke(ImmutableArray<InkPoint> points, double width, uint color, bool highlighter) =>
            new(Guid.NewGuid(), ElementKind.Ink, DocumentGeometry.GetStrokeBounds(points, width), ElementTransform.Identity,
                Ink: new InkData(points, color, width, highlighter, 0.4, HasPressure: !highlighter));
        Element Shape(ElementKind kind, Bounds bounds, uint color, bool reverse = false) =>
            new(Guid.NewGuid(), kind, bounds, ElementTransform.Identity, Shape: new ShapeData(color, 4.5, reverse));
        return
        [
            Stroke(pressure, 10, 0xff162741, highlighter: false),
            Stroke(marker, 16, 0xfff5c932, highlighter: true),
            Shape(ElementKind.Line, new Bounds(90, 100, 145, 28), 0xff1a6855),
            Shape(ElementKind.Arrow, new Bounds(190, 142, 120, 50), 0xff55119b, reverse: true),
            Shape(ElementKind.Rectangle, new Bounds(121, 156, 110, 92), 0xff181823),
            new(Guid.NewGuid(), ElementKind.Text, new Bounds(145, 221, 210, 93), ElementTransform.Identity,
                Text: new TextData("Editable notes\nΔ and café", 18.5, 0xff254f96, TextAlignment.Right, "Segoe UI")),
            Shape(ElementKind.Ellipse, new Bounds(221, 178, 110, 75), 0xffab2b20)
        ];
    }

    private static byte[] WriteImage(string path, BitmapEncoder encoder, bool transparent)
    {
        const int side = 48;
        var pixels = new byte[side * side * 4];
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = transparent ? (byte)225 : (byte)20;
            pixels[offset + 1] = 40;
            pixels[offset + 2] = transparent ? (byte)30 : (byte)210;
            pixels[offset + 3] = transparent && offset / 4 % side < side / 2 ? (byte)100 : (byte)255;
        }
        var bitmap = BitmapSource.Create(side, side, 96, 96, PixelFormats.Bgra32, null, pixels, side * 4);
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var encoded = new MemoryStream();
        encoder.Save(encoded);
        var bytes = encoded.ToArray();
        File.WriteAllBytes(path, bytes);
        return bytes;
    }

    private static void RequireSameElements(IReadOnlyList<Element> expected, IReadOnlyList<Element> actual)
    {
        Program.Require(expected.Count == actual.Count, "The mixed fixture changed element count.");
        for (var index = 0; index < expected.Count; index++)
        {
            var want = expected[index];
            var found = actual[index];
            Program.Require(want with { Ink = null } == found with { Ink = null } &&
                (want.Ink is not null) == (found.Ink is not null), $"Typed content or z-order changed at position {index}.");
            if (want.Ink is { } expectedInk && found.Ink is { } foundInk)
                Program.Require(expectedInk with { Points = default } == foundInk with { Points = default } &&
                    expectedInk.Points.SequenceEqual(foundInk.Points), $"Ink pressure or samples changed at position {index}.");
        }
    }

    private static byte[] Render(NotebookDatabase database, Page page, IReadOnlyList<Element> elements)
    {
        var assets = elements.Where(element => element.Image is not null)
            .Select(element => element.Image!.AssetHash).Distinct()
            .ToDictionary(hash => hash, hash => EmbeddedImageDecoder.Decode(database.LoadAsset(hash)!, 1_600));
        var bitmap = SceneRenderer.RenderBitmap(page, elements, hash => assets.GetValueOrDefault(hash));
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        return pixels;
    }
}
