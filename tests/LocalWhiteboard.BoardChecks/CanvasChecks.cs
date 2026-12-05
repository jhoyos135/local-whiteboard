using System.Collections.Immutable;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;
using Page = LocalWhiteboard.Core.Page;

namespace LocalWhiteboard.BoardChecks;

internal static class CanvasChecks
{
    private static readonly Type Surface = typeof(BoardSurface);
    private static readonly Type InputSource = Surface.GetNestedType("InputSource", BindingFlags.NonPublic)!;
    private static readonly MethodInfo Begin = Surface.GetMethod("BeginGesture", BindingFlags.Instance | BindingFlags.NonPublic)!;

    internal static void Run()
    {
        VerifyCanvas();
        VerifyDirectSelection();
        VerifyCompactSceneCache();
        ShellEditingChecks.RunOnDispatcher(VerifyUnsetViewportHistoryAsync);
        ShellEditingChecks.RunOnDispatcher(VerifyPageGeometryHistoryAsync);
    }

    private static void VerifyCanvas()
    {
        var board = NewBoard();
        var page = Page.CreateCanvas("Open canvas");
        board.LoadPage(page, [], _ => null);
        Program.Require(board.CurrentPage?.Layout == PageLayout.Canvas && board.Viewport.Zoom == 1 && board.ContentBounds is null,
            "An empty canvas should open at actual size.");

        var negative = new PointD(-1850, -720);
        PutViewAt(board, page, negative, .75);
        var view = board.VisibleContentBounds;
        Program.Require(view.Center == negative && view.Left < 0 && Math.Abs(view.Width - 800) < .001,
            "The visible canvas bounds were clipped to the nominal paper.");
        var raster = new RenderTargetBitmap(600, 400, 96, 96, PixelFormats.Pbgra32);
        raster.Render(board);
        var pixel = new byte[4];
        raster.CopyPixels(new Int32Rect(4, 5, 1, 1), pixel, 4, 0);
        Program.Require(pixel.SequenceEqual(new byte[] { 255, 255, 255, 255 }),
            "The viewport outside nominal paper is not the white writing area.");

        IReadOnlyList<Element> edited = [];
        board.ElementsChanged += (elements, _) => edited = elements;
        Start(board, negative.X, negative.Y);
        Program.Move(board, negative.X + 45, negative.Y - 35);
        board.CommitGesture();
        Program.Require(edited is [{ Ink.Points.Length: 2 }] && edited[0].Ink!.Points[0].Position == negative,
            "Drawn ink lost its negative canvas coordinates.");

        var far = new PointD(900_000, 3600);
        PutViewAt(board, page, far, 1);
        board.Tool = BoardTool.Arrow;
        Start(board, far.X + 60, far.Y + 34);
        Program.Move(board, far.X - 60, far.Y - 25);
        board.CommitGesture();
        Program.Require(edited.Count == 2 && edited[1].Kind == ElementKind.Arrow &&
            DocumentGeometry.HitTest(edited[1], new PointD(far.X - 60, far.Y - 25), .5),
            "A reversed arrow at a distant canvas coordinate had an invalid location or transform.");
        DocumentValidation.ValidateScene(new Scene(page.Id, edited.ToImmutableArray()));

        const double remote = 760_000;
        var source = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(-remote, -remote, 80, 40),
            ElementTransform.Identity, Text: new TextData("Across the canvas", 18, 0xff182330));
        board.PasteElements([source], new PointD(remote, remote));
        var pasted = board.SelectedElements.Single();
        Program.Require(pasted.Id != source.Id && pasted.Text == source.Text &&
            DocumentGeometry.GetWorldBounds(pasted).Center.DistanceSquared(new PointD(remote, remote)) < .0001,
            "Pasting editable content across the supported canvas clamped the target or failed to rebase its transform.");
        DocumentValidation.ValidateElement(pasted);

        var fit = board.ContentBounds!.Value;
        board.FitPage();
        Program.Require(board.Viewport.Zoom == .1 && board.VisibleCenter.DistanceSquared(fit.Center) < .0001,
            "Fit content did not center on the full scene at the supported minimum zoom.");
        board.ActualSize();
        Program.Require(board.Viewport.Zoom == 1 && board.VisibleCenter.DistanceSquared(fit.Center) < .0001,
            "Actual size moved the visible center on the canvas.");
        var remembered = board.Viewport;
        board.ClearPage();
        board.LoadPage(page with { Viewport = remembered }, [pasted], _ => null);
        Program.Require(board.Viewport == remembered && board.ContentBounds == DocumentGeometry.GetWorldBounds(pasted),
            "A saved canvas viewport or object bounds changed when reopened.");

        board.Viewport = new Viewport(1, double.MaxValue, -double.MaxValue);
        DocumentValidation.ValidatePage(page with { Viewport = board.Viewport });

        var edge = DocumentValidation.MaxPosition;
        PutViewAt(board, page, new PointD(edge - 200, -200), 1);
        board.Tool = BoardTool.Pen;
        Start(board, edge - 75, -200);
        Program.Move(board, edge + 1, -200);
        Program.Require(!board.IsGestureActive && edited is [_, { Ink.Points.Length: 1 }],
            "A stroke that reached the safe coordinate limit did not preserve the valid part and stop.");
        DocumentValidation.ValidateScene(new Scene(page.Id, edited.ToImmutableArray()));
        Console.WriteLine("PASS canvas white viewport, signed ink, distant arrow, cross-canvas paste, content fit and viewport restoration");
    }

    private static void VerifyDirectSelection()
    {
        var board = NewBoard();
        var page = new Page(Guid.NewGuid(), "Direct object selection", 600, 400, PaperBackground.Blank);
        var text = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(100, 100, 95, 48),
            ElementTransform.Identity, Text: new TextData("Edit this text", 16, 0xff182330));
        var locked = new Element(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(270, 210, 80, 55),
            ElementTransform.Identity, Locked: true, Shape: new ShapeData(0xff182330, 2));
        var image = new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(410, 95, 92, 62),
            ElementTransform.Identity, Image: new ImageData(new string('a', 64)));
        board.LoadPage(page with { Viewport = new Viewport(1, 0, 0) }, [text, locked, image], _ => null);
        IReadOnlyList<Element> current = [text, locked, image];
        var edits = new List<string>();
        board.ElementsChanged += (elements, label) =>
        {
            edits.Add(label);
            current = elements;
        };

        Start(board, 145, 123);
        Program.Move(board, 146, 124);
        board.CommitGesture();
        Program.Require(edits.Count == 0 && board.SelectedElements is [var chosen] && chosen.Id == text.Id,
            "An ordinary mouse click on text appended ink or created a move.");

        Start(board, 145, 123);
        Program.Move(board, 185, 158);
        board.CommitGesture();
        Program.Require(edits is ["Transform selection"] && current[0].Transform.OffsetX == 40 && current[0].Transform.OffsetY == 35,
            "An ordinary mouse drag with Pen selected did not move text in one edit.");

        Element? editTarget = null;
        board.TextRequested += (_, target) => editTarget = target;
        Program.Require(Start(board, 185, 158, doubleClick: true) is null, "Double-click incorrectly began an ink or drag gesture.");
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Program.Require(editTarget?.Id == text.Id && edits.Count == 1, "Double-click did not request the existing editable text.");

        board.Tool = BoardTool.Select;
        Start(board, 450, 120);
        Program.Move(board, 478, 149);
        board.CommitGesture();
        Program.Require(current[2].Transform.OffsetX == 28 && current[2].Transform.OffsetY == 29,
            "The Select tool did not move the image directly.");

        board.SelectElements([text.Id, locked.Id]);
        Start(board, 185, 158);
        Program.Move(board, 205, 177);
        board.CommitGesture();
        Program.Require(board.SelectionCount == 2 && current[0].Transform.OffsetX == 60 && current[1] == locked,
            "Moving a mixed selection discarded selected objects or moved a locked object.");

        board.Tool = BoardTool.Pen;
        board.SelectElements([]);
        var before = edits.Count;
        Program.Require(Start(board, 300, 230) is null && edits.Count == before && current[1] == locked,
            "A locked-only direct hit modified the scene.");
        Start(board, 300, 230, input: "Pen");
        Program.Move(board, 322, 244);
        board.CommitGesture();
        Program.Require(current[^1].Ink is not null && current[1] == locked,
            "Stylus ink did not draw over an existing object with Pen selected.");
        Console.WriteLine("PASS direct mouse click/drag, text double-click, Select image drag, mixed locks and unchanged stylus inking");
    }

    private static BoardSurface NewBoard()
    {
        var board = new BoardSurface();
        board.Measure(new Size(600, 400));
        board.Arrange(new Rect(0, 0, 600, 400));
        board.UpdateLayout();
        return board;
    }

    private static void VerifyCompactSceneCache()
    {
        var board = NewBoard();
        var page = Page.CreateCanvas("Signed scene cache");
        var center = new PointD(-2000, -800);
        var marker = new PointD(-1900, -750);
        var movable = new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(-1850, -680, 24, 24),
            ElementTransform.Identity, Image: new ImageData(new string('a', 64)));
        var background = Dot(marker, 0xffff0000, 24);
        var top = Dot(marker, 0xff0000ff, 12);
        var crowd = Enumerable.Range(0, 330).Select(index =>
            new Element(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(-2100 + index % 30 * 5, -930, 4, 4),
                ElementTransform.Identity, Shape: new ShapeData(0xff000000, 1))).ToImmutableArray();
        var elements = crowd.Insert(0, movable).Insert(0, background).Add(top);
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 0, 0, 220, 255 }, 4);
        bitmap.Freeze();
        board.LoadPage(page, elements, _ => bitmap);
        PutViewAt(board, page, center, 1);

        var visuals = Surface.GetField("_activeVisuals", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(board)!;
        var cache = (FrameworkElement)visuals.GetType().GetProperty("Cache")!.GetValue(visuals)!;
        var cacheBounds = visuals.GetType().GetProperty("CacheBounds")!;
        var rasterBounds = (Rect)cacheBounds.GetValue(visuals)!;
        Program.Require(cache.CacheMode is BitmapCache && rasterBounds.X < 0 && rasterBounds.Y < 0 &&
            Math.Abs(cache.RenderSize.Width - rasterBounds.Width) < .01 && IsBlue(Sample(marker)),
            "A compact signed prefix did not cache in local coordinates below the recent vector ink.");
        var warm = cache.CacheMode;
        var neighbor = Page.CreateCanvas("Neighbor");
        board.LoadPage(neighbor, [], _ => null);
        board.LoadPage(page, elements, _ => bitmap);
        PutViewAt(board, page, center, 1);
        Program.Require(ReferenceEquals(warm, cache.CacheMode) && IsBlue(Sample(marker)),
            "Returning to a compact canvas discarded its retained cache or moved its content.");

        elements = elements.RemoveAt(elements.Length - 1);
        board.SetElements(elements);
        Program.Require(ReferenceEquals(warm, cache.CacheMode) && IsRed(Sample(marker)),
            "Removing an uncached foreground stroke disturbed the signed static prefix.");
        PutViewAt(board, page, marker, 4);
        Program.Require(cache.CacheMode is null && IsRed(Sample(marker)),
            "Deep zoom removed the canvas prefix instead of painting its vectors.");
        PutViewAt(board, page, center, 1);

        board.Tool = BoardTool.Select;
        var original = movable.Bounds.Center;
        var destination = original with { X = -2210 };
        Program.Require(IsRed(Sample(original)) && Start(board, original.X, original.Y) is not null,
            "The cached object did not paint or begin its drag at the signed location.");
        Program.Move(board, destination.X + 30, destination.Y);
        var moving = Sample(destination with { X = destination.X + 30 });
        Program.Require(cache.CacheMode is null && IsRed(moving),
            $"The changing prefix did not fall back to visible vectors. Cache {cache.CacheMode}, moved pixel {moving}, " +
            $"previous pixel {Sample(original)}, clip {cache.Clip}, bounds {VisualTreeHelper.GetDescendantBounds(cache)}.");
        Program.Move(board, destination.X, destination.Y);
        Program.Require(cache.CacheMode is null && IsRed(Sample(destination)) && IsWhite(Sample(original)),
            "A second drag update reused a stale cached position.");
        board.CancelGesture();
        Program.Require(cache.CacheMode is BitmapCache && IsRed(Sample(original)) && IsWhite(Sample(destination)),
            "Cancelling the drag did not restore the original cache and object location.");

        Start(board, original.X, original.Y);
        Program.Move(board, destination.X, destination.Y);
        board.CommitGesture();
        Program.Require(cache.CacheMode is BitmapCache && IsRed(Sample(destination)) && IsWhite(Sample(original)),
            "Committing the drag did not rebuild the compact cache at the edited location.");

        board.Tool = BoardTool.Pen;
        board.SelectElements([]);
        warm = cache.CacheMode;
        Program.StartPen(board, marker.X - 6, marker.Y);
        Program.Move(board, marker.X + 6, marker.Y);
        Program.Require(ReferenceEquals(warm, cache.CacheMode) && Sample(marker).R < 120,
            "Live ink failed above the cached scene or refreshed the stable prefix.");
        board.CommitGesture();
        Program.Require(ReferenceEquals(warm, cache.CacheMode) && Sample(marker).R < 120,
            "Stroke finalization changed the cached prefix or lost the ink.");

        board.Tool = BoardTool.Highlighter;
        board.InkColor = 0xff00ff00;
        board.StrokeWidth = 6;
        var blended = marker with { Y = marker.Y - 6 };
        Start(board, blended.X - 6, blended.Y);
        Program.Move(board, blended.X + 6, blended.Y);
        var wet = Sample(blended);
        board.CommitGesture();
        var dry = Sample(blended);
        Program.Require(ReferenceEquals(warm, cache.CacheMode) && wet.R is > 150 and < 195 && wet.G is > 65 and < 100 &&
            Math.Abs(wet.R - dry.R) <= 2 && Math.Abs(wet.G - dry.G) <= 2 && Math.Abs(wet.B - dry.B) <= 2,
            "Translucent wet ink on the signed cached prefix changed color at handoff.");

        var remote = new PointD(-650_000, -400_000);
        var sparse = Dot(remote, 0xff0000ff, 20);
        board.SetElements(elements.SetItem(1, sparse));
        PutViewAt(board, page, remote, 1);
        Program.Require(cache.CacheMode is null && ((Rect)cacheBounds.GetValue(visuals)!).IsEmpty && IsBlue(Sample(remote)),
            "A very sparse canvas allocated a raster or hid its distant vector content.");
        Console.WriteLine("PASS compact signed canvas cache, retained page reuse, vector zoom and sparse fallback, drag and live ink parity");

        Color Sample(PointD world)
        {
            var view = board.VisibleContentBounds;
            var x = (int)Math.Round((world.X - view.X) * board.Viewport.Zoom);
            var y = (int)Math.Round((world.Y - view.Y) * board.Viewport.Zoom);
            var target = new RenderTargetBitmap(600, 400, 96, 96, PixelFormats.Pbgra32);
            target.Render(board);
            var pixels = new byte[4];
            target.CopyPixels(new Int32Rect(x, y, 1, 1), pixels, 4, 0);
            return Color.FromArgb(pixels[3], pixels[2], pixels[1], pixels[0]);
        }

        static bool IsRed(Color value) => value.R > 190 && value.G < 30 && value.B < 30;
        static bool IsBlue(Color value) => value.B > 225 && value.R < 30 && value.G < 30;
        static bool IsWhite(Color value) => value.R > 245 && value.G > 245 && value.B > 245;
        static Element Dot(PointD center, uint color, double width)
        {
            ImmutableArray<InkPoint> points = [new(center.X, center.Y, .5f)];
            return new Element(Guid.NewGuid(), ElementKind.Ink, DocumentGeometry.GetStrokeBounds(points, width),
                ElementTransform.Identity, Ink: new InkData(points, color, width, false, 0));
        }
    }

    private static async Task VerifyUnsetViewportHistoryAsync()
    {
        if (Application.Current is null)
            Program.CreateTestApplication();
        var scratch = Directory.CreateTempSubdirectory("LocalWhiteboard.CanvasViewportHistory-");
        var library = new NotebookLibrary(scratch.FullName);
        var database = library.Create("Canvas with its default viewport", PageLayout.Canvas);
        var page = database.Load().Pages.Single();
        Program.Require(page.Viewport is null, "The history fixture must start with no saved viewport.");

        var editor = new MainWindow(library, scratch.FullName);
        try
        {
            await ShellEditingChecks.Call(editor, "OpenDatabaseAsync", database);
            var board = (BoardSurface)editor.FindName("Board");
            board.Measure(new Size(600, 400));
            board.Arrange(new Rect(0, 0, 600, 400));
            board.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var initialView = new Viewport(1, 0, 0);
            Program.Require(board.Viewport == initialView, "A default canvas should begin at actual size.");

            var text = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(0, 0, 160, 42),
                ElementTransform.Identity, Text: new TextData("Undo preserves the camera", 18, 0xff182330));
            board.PasteElements([text], board.VisibleCenter);
            var inserted = board.SelectedElements.Single();
            var center = DocumentGeometry.GetWorldBounds(inserted).Center;
            board.SelectElements([]);
            board.Tool = BoardTool.Pen;
            Program.Require(Start(board, center.X, center.Y) is not null, "The ordinary mouse drag did not begin.");
            Program.Move(board, center.X - 120, center.Y - 48);
            board.CommitGesture();
            await ShellEditingChecks.Command(editor, "Save");
            var dragged = inserted with { Transform = inserted.Transform.Then(ElementTransform.Translation(-120, -48)) };
            var movedObjects = database.LoadPage(page.Id).Elements;
            Program.Require(board.Viewport == initialView && movedObjects is [var moved] && moved == dragged,
                $"The drag should persist one moved text object at the original view. Observed {board.Viewport} with {movedObjects.Length} objects.");

            await ShellEditingChecks.Command(editor, "Undo");
            await ShellEditingChecks.Command(editor, "Save");
            Program.Require(board.Viewport == initialView && board.ContentBounds == DocumentGeometry.GetWorldBounds(inserted) &&
                database.LoadPage(page.Id).Elements is [var restored] && restored == inserted,
                "Undo reverted the drag but refit a canvas that began without a saved viewport.");
            await ShellEditingChecks.Command(editor, "Redo");
            await ShellEditingChecks.Command(editor, "Save");
            Program.Require(board.Viewport == initialView && board.ContentBounds == DocumentGeometry.GetWorldBounds(dragged) &&
                database.LoadPage(page.Id).Elements is [var repeated] && repeated == dragged,
                "Redo of the direct drag changed the default canvas view or editable text.");
            Console.WriteLine("PASS drag Undo and Redo preserve the actual-size camera on a default canvas with no saved viewport");
        }
        finally
        {
            await ShellEditingChecks.Call(editor, "CloseEditorAsync");
            editor.Close();
            scratch.Delete(recursive: true);
        }
    }

    private static async Task VerifyPageGeometryHistoryAsync()
    {
        var scratch = Directory.CreateTempSubdirectory("LocalWhiteboard.PageGeometryHistory-");
        var library = new NotebookLibrary(scratch.FullName);
        var database = library.Create("Geometry history", PageLayout.Canvas);
        var initial = database.Load();
        var canvasView = new Viewport(1.375, 0, -1_978);
        var canvas = initial.Pages.Single() with { Viewport = canvasView };
        await using (var writer = database.StartWriter())
        {
            Program.Require(writer.TryEnqueue(new NotebookWrite(initial with { Revision = 1, Pages = [canvas] })),
                "Could not seed the saved Canvas viewport.");
            await writer.FlushAsync(1);
        }

        var editor = new MainWindow(library, scratch.FullName);
        var board = (BoardSurface)editor.FindName("Board");
        try
        {
            await Open();
            await AssertView("Opening Canvas", canvas);

            var paperView = canvasView with { PanY = -(canvas.Height + (board.ActualHeight - 64) / canvasView.Zoom) / 2 };
            var paper = canvas with { Layout = PageLayout.Paper, Viewport = paperView };
            await SetPage(paper);
            await AssertView("Converting Canvas to Paper", paper);

            await ShellEditingChecks.Command(editor, "Undo");
            await AssertView("Undoing layout", canvas);
            await Reopen();
            await AssertView("Reopening undone Canvas", canvas);

            await ShellEditingChecks.Command(editor, "Redo");
            await AssertView("Redoing layout", paper);
            await Reopen();
            await AssertView("Reopening redone Paper", paper);

            var a4Landscape = Page.Create("A4", PaperSize.A4, landscape: true);
            var resized = paper with
            {
                Width = a4Landscape.Width,
                Height = a4Landscape.Height,
                Viewport = new Viewport(1.2, -40, -100)
            };
            await SetPage(resized);
            await AssertView("Changing Paper dimensions", resized);
            await ShellEditingChecks.Command(editor, "Undo");
            await AssertView("Undoing Paper dimensions", paper);
            await ShellEditingChecks.Command(editor, "Redo");
            await AssertView("Redoing Paper dimensions", resized);

            var text = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(0, 0, 100, 32),
                ElementTransform.Identity, Text: new TextData("Camera stays put", 18, 0xff182330));
            board.PasteElements([text], board.VisibleCenter);
            var newerView = new Viewport(1.15, -25, -54);
            Surface.GetMethod("SetViewport", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(board, [newerView, true]);
            await ShellEditingChecks.Command(editor, "Undo");
            await AssertView("Undoing an object edit", resized with { Viewport = newerView });
            Program.Require(database.LoadPage(canvas.Id).Elements.IsEmpty, "Undo did not remove the test text.");
            Console.WriteLine("PASS Canvas and Paper geometry Undo, Redo and reopen preserve the matching saved camera");
        }
        finally
        {
            await ShellEditingChecks.Call(editor, "CloseEditorAsync");
            editor.Close();
            scratch.Delete(recursive: true);
        }

        async Task Open()
        {
            await ShellEditingChecks.Call(editor, "OpenDatabaseAsync", database);
            board.Measure(new Size(600, 400));
            board.Arrange(new Rect(0, 0, 600, 400));
            board.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        async Task Reopen()
        {
            Program.Require(await ShellEditingChecks.Call(editor, "CloseEditorAsync") is true,
                "The editor could not close for the geometry reopen check.");
            database = library.Open(initial.Id);
            await Open();
        }

        Task SetPage(Page page) => ShellEditingChecks.Call(editor, "ApplyPageEditAsync", "Change page setup",
            database.Load() with { Pages = [page] }, page.Id, page.Id, null);

        async Task AssertView(string step, Page expected)
        {
            await ShellEditingChecks.Command(editor, "Save");
            var saved = database.Load().Pages.Single();
            Program.Require(saved == expected && board.CurrentPage?.Layout == expected.Layout &&
                board.Viewport == expected.Viewport,
                $"{step} should restore {expected.Layout} at {expected.Viewport}; saved {saved.Viewport}, live {board.Viewport}.");
        }
    }

    private static void PutViewAt(BoardSurface board, Page page, PointD center, double zoom) =>
        board.Viewport = new Viewport(zoom, page.Width / 2 - center.X, page.Height / 2 - center.Y);

    private static object? Start(BoardSurface board, double x, double y, bool doubleClick = false, string input = "Mouse")
    {
        var area = board.VisibleContentBounds;
        var point = new Point((x - area.X) * board.Viewport.Zoom, (y - area.Y) * board.Viewport.Zoom);
        return Begin.Invoke(board, [point, Enum.Parse(InputSource, input), board.Tool, doubleClick, false]);
    }
}
