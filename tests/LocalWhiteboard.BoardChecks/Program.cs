using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.PenCheck;
using Page = LocalWhiteboard.Core.Page;

namespace LocalWhiteboard.BoardChecks;

internal static class Program
{
    private static readonly Type InputSource = typeof(BoardSurface).GetNestedType("InputSource", BindingFlags.NonPublic)!;
    private static readonly object MouseReplay = Enum.Parse(InputSource, "Mouse");
    private static readonly MethodInfo BeginGesture = RequiredMethod("BeginGesture");
    private static readonly MethodInfo UpdateGesture = RequiredMethod("UpdateGesture");

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);
            if (args.Contains("--native-capture-only", StringComparer.Ordinal))
            {
                NativeCaptureChecks.Run();
                return 0;
            }
            if (args.Contains("--selection-handles-only", StringComparer.Ordinal))
            {
                VerifySelectionHandlesAtPaperEdge();
                return 0;
            }
            if (args.Contains("--wet-ink-only", StringComparer.Ordinal))
            {
                VerifyTranslucentWetInkHandoff();
                return 0;
            }
            if (args.Contains("--canvas-only", StringComparer.Ordinal))
            {
                CanvasChecks.Run();
                return 0;
            }
            if (args.Contains("--clipboard-dib-only", StringComparer.Ordinal))
            {
                ClipboardDibChecks.Run();
                return 0;
            }
            if (args.Contains("--mixed-roundtrip-only", StringComparer.Ordinal))
            {
                CreateTestApplication();
                ShellMixedDocumentChecks.Run();
                return 0;
            }
            if (args.Contains("--page-cap-only", StringComparer.Ordinal))
            {
                CreateTestApplication();
                ShellEditingChecks.RunPageLimit();
                return 0;
            }
            ShellAccessibilityChecks.Run();
            ShellEditingChecks.Run();
            ShellMixedDocumentChecks.Run();
            VerifyRendering();
            VerifyTranslucentWetInkHandoff();
            VerifyAffineEraseMatchesRendering();
            VerifyPressureEraserMatchesRendering();
            VerifyBoundedNativePointerHistory();
            ClipboardDibChecks.Run();
            ExportImageChecks.Run();
            VerifyEditing();
            CanvasChecks.Run();
            VerifySelectionHandlesAtPaperEdge();
            NativeCaptureChecks.Run();
            VerifyDpiAndZoom();
            VerifySceneCache();
            VerifyNeighborVisuals();
            if (args.Contains("--benchmark", StringComparer.Ordinal))
                Benchmark();
            if (args.Contains("--pointer", StringComparer.Ordinal))
                DesktopPointerChecks.Run();
            var desktopDpi = Array.IndexOf(args, "--desktop-dpi");
            if (desktopDpi >= 0)
            {
                Require(desktopDpi + 1 < args.Length && args[desktopDpi + 1] is "96" or "144" or "192",
                    "Pass the host display DPI (96, 144, or 192) after --desktop-dpi.");
                DesktopPointerChecks.RunCoordinates(int.Parse(args[desktopDpi + 1]));
            }
            Console.WriteLine("PASS WPF rendering, editable gestures, viewport and accessibility checks");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    internal static App CreateTestApplication()
    {
        var hooks = Dispatcher.CurrentDispatcher.Hooks;
        var startupOperations = new List<DispatcherOperation>(1);
        DispatcherHookEventHandler recordStartup = (_, args) =>
        {
            if (args.Operation.Priority == DispatcherPriority.Send)
                startupOperations.Add(args.Operation);
        };
        App app;
        hooks.OperationPosted += recordStartup;
        try
        {
            app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }
        finally
        {
            hooks.OperationPosted -= recordStartup;
        }

        // The WPF constructor queues startup even when the test never calls Run.
        Require(startupOperations is [var startup] && startup.Abort(),
            "The tests could not isolate application startup from the user's default library.");
        app.InitializeComponent();
        return app;
    }

    private static void VerifyBoundedNativePointerHistory()
    {
        var buffer = new ulong[128];
        var truncated = PenTimingRecorder.BoundHistory(200, 200, buffer.Length, available: true);
        Require(truncated.ReadableEntries == buffer.Length && truncated.OmittedSamples == 72,
            "A successful but truncated native history must stay within the caller's buffer and count its omissions.");
        Require(PenTimingRecorder.BoundHistory(8, 8, buffer.Length, available: true) == (8, 0u),
            "A history that fits should preserve every sample.");
        Require(PenTimingRecorder.BoundHistory(9, 7, buffer.Length, available: true) == (7, 2u),
            "A successful short result should count the omitted samples.");
        Require(PenTimingRecorder.BoundHistory(6, (uint)buffer.Length, buffer.Length, available: false) == (0, 5u),
            "A failed history should keep the current pointer sample without trusting the native output buffer.");
        Console.WriteLine("PASS native pointer history is bounded and counts omitted coalesced samples");
    }

    private static void VerifyTranslucentWetInkHandoff()
    {
        foreach (var tool in new[] { BoardTool.Pen, BoardTool.Highlighter })
        {
            var board = NewBoard();
            board.LoadPage(new Page(Guid.NewGuid(), "Wet ink handoff", 300, 300, PaperBackground.Blank), [], _ => null);
            board.ActualSize();
            board.Tool = tool;
            board.InkColor = 0x80000000;
            board.StrokeWidth = 6;
            board.Smoothing = 0;
            Start(board, 50, 150);
            for (var index = 1; index <= 110; index++)
                Move(board, 50 + 2 * index, 150);

            var before = Rasterize();
            board.CommitGesture();
            var after = Rasterize();
            var reference = Pixel(after, 420, 350).R;
            var drySeam = Pixel(after, 443, 350).R;
            var wetSeam = Pixel(before, 443, 350).R;
            Require(Math.Abs(reference - drySeam) <= 1 && Math.Abs(wetSeam - drySeam) <= 2 && reference < 240,
                $"{tool} changed opacity when committed. Wet block overlap red {wetSeam}, committed same pixel {drySeam}, committed reference {reference}.");

            BitmapSource Rasterize()
            {
                var raster = new RenderTargetBitmap(700, 700, 96, 96, PixelFormats.Pbgra32);
                raster.Render(board);
                return raster;
            }
        }
        Console.WriteLine("PASS translucent pen and highlighter maintain opacity across wet blocks and commit");
    }

    private static void VerifyRendering()
    {
        var page = new Page(Guid.NewGuid(), "Rendering", 160, 160, PaperBackground.Blank);
        var red = Stroke([new InkPoint(30, 60, 0.5f), new InkPoint(140, 60, 0.5f)], 0xffff0000, 9);
        var low = Stroke([new InkPoint(20, 24, 0), new InkPoint(140, 24, 0)], 0xff000000, 12, hasPressure: true);
        var high = Stroke([new InkPoint(20, 102, 1), new InkPoint(140, 102, 1)], 0xff000000, 12, hasPressure: true);
        var highlight = Stroke([new InkPoint(30, 80, 0.5f), new InkPoint(140, 80, 0.5f)], 0xffffff00, 14,
            highlighter: true);
        var image = new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(55, 45, 45, 30),
            ElementTransform.Identity, Image: new ImageData(new string('0', 64)));
        var source = SolidBitmap(1, 1, Color.FromRgb(0, 40, 245));
        var bitmap = SceneRenderer.RenderBitmap(page, [red, image, low, high, highlight], _ => source);
        Require(Pixel(bitmap, 35, 60).R > 240 && Pixel(bitmap, 35, 60).G < 10, "Ink color is wrong.");
        Require(Pixel(bitmap, 70, 60).B > 220 && Pixel(bitmap, 70, 60).R < 10, "Image did not cover older ink in z-order.");
        Require(CountDark(bitmap, 90, 9, 40) < CountDark(bitmap, 90, 86, 127) / 2,
            "Rendered pressure differences were lost.");
        var highlighterPixel = Pixel(bitmap, 90, 80);
        Require(highlighterPixel.R > 245 && highlighterPixel.G > 245 && highlighterPixel.B is > 150 and < 195,
            "Highlighter opacity or composition is wrong.");

        var region = SceneRenderer.RenderBitmap(page, [red], _ => null, new Rect(20, 50, 40, 30), dpi: 192, opaque: false);
        Require(region.PixelWidth == 80 && region.PixelHeight == 60 && region.DpiX == 192, "Output crop or DPI is wrong.");
        Require(Pixel(region, 2, 2).A == 0 && Pixel(region, 36, 20).R > 240 && Pixel(region, 36, 20).A > 240,
            "Transparent region shifted or clipped ink.");
        foreach (var background in new[] { PaperBackground.Ruled, PaperBackground.Grid, PaperBackground.Dotted })
        {
            var paper = SceneRenderer.RenderBitmap(page with { Background = background }, [], _ => null);
            Require(Pixel(paper, 24, 24).R < 245 && Pixel(paper, 11, 11).R == 255,
                $"Unexpected {background} paper pixels.");
        }

        var transform = ElementTransform.Rotation(90, new PointD(80, 80));
        var rotated = SceneRenderer.RenderBitmap(page, [red with { Transform = transform }], _ => null);
        Require(Pixel(rotated, 100, 40).G < 20 && Pixel(rotated, 40, 60).G == 255,
            "Affine ink export was not rotated around the correct origin.");

        var erased = DocumentGeometry.Erase(new Scene(page.Id, [red]), [new PointD(83, 60)], 12, wholeStroke: false);
        var splitInk = SceneRenderer.RenderBitmap(page, erased.Elements, _ => null);
        Require(erased.Elements.Length == 2 && Pixel(splitInk, 83, 60).G == 255 && Pixel(splitInk, 42, 60).G < 10 &&
            Pixel(splitInk, 120, 60).G < 10, "Partial erasure did not render two editable fragments.");

        var text = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(15, 18, 120, 30),
            ElementTransform.Identity, Text: new TextData("Editable text", 18, 0xff000000));
        var unknownFont = text with { Text = text.Text! with { FontFamily = "https://example.invalid/fonts/#Remote" } };
        var normalText = SceneRenderer.RenderBitmap(page, [text], _ => null);
        var fallbackText = SceneRenderer.RenderBitmap(page, [unknownFont], _ => null);
        Require(Pixels(normalText).AsSpan().SequenceEqual(Pixels(fallbackText)), "A portable font source bypassed the local fallback.");
    }

    private static void VerifyAffineEraseMatchesRendering()
    {
        var page = new Page(Guid.NewGuid(), "Resized ink", 420, 420, PaperBackground.Blank);
        var origin = new PointD(20, 20);
        var transform = ElementTransform.Scale(5, 1, origin).Then(ElementTransform.Rotation(45, origin));
        var stroke = Stroke([new InkPoint(20, 20, .5f), new InkPoint(120, 20, .5f)], 0xff000000, 4) with
        {
            Transform = transform
        };
        var center = transform.Apply(new PointD(70, 20));
        var offset = 8 / Math.Sqrt(2);
        var miss = new PointD(center.X - offset, center.Y + offset);
        var raster = SceneRenderer.RenderBitmap(page, [stroke], _ => null);
        var pixels = new byte[7 * 7 * 4];
        raster.CopyPixels(new Int32Rect((int)Math.Round(miss.X) - 3, (int)Math.Round(miss.Y) - 3, 7, 7), pixels, 28, 0);
        Require(pixels.All(value => value == 255) && Pixel(raster, (int)center.X, (int)center.Y).R < 30,
            "The erased area did not match the reference stroke and clean near-miss region.");

        var board = NewBoard();
        board.LoadPage(page, [stroke], _ => null);
        board.ActualSize();
        board.EraserSize = 4;
        var edits = new List<(IReadOnlyList<Element> Elements, string Label)>();
        board.ElementsChanged += (elements, label) => edits.Add((elements, label));
        Gesture(board, BoardTool.PartialEraser, miss.X, miss.Y, []);
        Gesture(board, BoardTool.StrokeEraser, miss.X, miss.Y, []);
        Require(edits.Count == 0, "Erasing a white region committed a document edit.");

        Gesture(board, BoardTool.PartialEraser, center.X, center.Y, []);
        Require(edits is [{ Elements.Count: 2, Label: "Erase ink" }] && edits[0].Elements[0].Id == stroke.Id,
            "The visible strike did not commit one editable split operation.");
        var after = SceneRenderer.RenderBitmap(page, edits[0].Elements, _ => null);
        Require(Pixel(after, (int)center.X, (int)center.Y).R > 245, "The visible strike left ink at the eraser point.");
    }

    private static void VerifyPressureEraserMatchesRendering()
    {
        var page = new Page(Guid.NewGuid(), "Pressure erasing", 440, 240, PaperBackground.Blank);
        var origin = new PointD(30, 40);
        var ramp = Stroke([new InkPoint(30, 40, 0), new InkPoint(180, 40, 1)], 0xff000000, 20, hasPressure: true);
        foreach (var transform in new[] { ElementTransform.Identity,
            ElementTransform.Scale(2.2, 0.8, origin).Then(ElementTransform.Rotation(17, origin)) })
        {
            var stroke = ramp with { Transform = transform };
            var raster = SceneRenderer.RenderBitmap(page, [stroke], _ => null);
            var axisLength = double.Hypot(transform.M11, transform.M12);
            var normal = new PointD(-transform.M12 / axisLength, transform.M11 / axisLength);
            var light = transform.Apply(new PointD(43, 40));
            var strong = transform.Apply(new PointD(155, 40));
            var miss = new PointD(light.X + normal.X * 10, light.Y + normal.Y * 10);
            var hit = new PointD(strong.X + normal.X * 10, strong.Y + normal.Y * 10);
            var square = new byte[9 * 9 * 4];
            raster.CopyPixels(new Int32Rect((int)Math.Round(miss.X) - 4, (int)Math.Round(miss.Y) - 4, 9, 9), square, 36, 0);
            Require(square.All(value => value == 255) && Pixel(raster, (int)hit.X, (int)hit.Y).R < 30,
                "The rendered ramp did not provide a white thin-end near miss and a visible thick-end strike.");

            var board = NewBoard();
            board.LoadPage(page, [stroke], _ => null);
            board.ActualSize();
            board.EraserSize = 8;
            var edits = new List<IReadOnlyList<Element>>();
            board.ElementsChanged += (elements, _) => edits.Add(elements);
            Gesture(board, BoardTool.PartialEraser, miss.X, miss.Y, []);
            Gesture(board, BoardTool.StrokeEraser, miss.X, miss.Y, []);
            Require(edits.Count == 0, "Erasing white paper near the thin pressure samples changed the scene.");

            Gesture(board, BoardTool.PartialEraser, hit.X, hit.Y, []);
            Require(edits is [{ Count: 2 }], "Striking visibly thick pressure ink did not commit exactly one split.");
            var after = SceneRenderer.RenderBitmap(page, edits[0], _ => null);
            Require(Pixel(after, (int)hit.X, (int)hit.Y).R > 245, "Pressure erasing left ink at the struck pixel.");
            board.SetElements([stroke]);
            Gesture(board, BoardTool.StrokeEraser, hit.X, hit.Y, []);
            Require(edits is [{ Count: 2 }, { Count: 0 }], "Whole-stroke erasing did not remove the visibly struck ramp.");
        }
        Console.WriteLine("PASS rendered pressure ramp near misses and true hits with both erasers under identity and affine transforms");
    }

    private static void VerifyEditing()
    {
        var board = NewBoard();
        var page = new Page(Guid.NewGuid(), "Editing", 300, 300, PaperBackground.Dotted);
        board.LoadPage(page, [], _ => null);
        board.ActualSize();
        var labels = new List<string>();
        var current = new List<Element>();
        var gestureStates = new List<bool>();
        board.ElementsChanged += (elements, label) =>
        {
            current.Clear();
            current.AddRange(elements);
            labels.Add(label);
        };
        board.ActiveGestureChanged += gestureStates.Add;

        Gesture(board, BoardTool.Pen, 60, 90, [(75d, 100d), (84, 99), (97, 90)]);
        Require(current is [{ Ink.Points.Length: 4 }] && labels is ["Pen stroke"] &&
            gestureStates is [true, false], "A replayed pen stroke was not completed as one operation.");
        var stroke = current[0];

        board.Tool = BoardTool.Pen;
        Start(board, 70, 160);
        Move(board, 91, 170);
        board.ZoomBy(2);
        Require(board.Viewport.Zoom == 1, "Camera changed during an active stroke.");
        board.CancelGesture();
        Require(current.Count == 1 && !board.IsGestureActive, "Cancelling a stroke committed unexpected ink.");

        Gesture(board, BoardTool.Arrow, 200, 190, [(170d, 154d), (135, 130)]);
        Require(current.Count == 2 && current[1].Kind == ElementKind.Arrow &&
            DocumentGeometry.HitTest(current[1], new PointD(135, 130), 0.1), "Reverse arrow orientation was lost.");
        var arrow = current[1];
        Gesture(board, BoardTool.Lasso, 40, 75, [(118d, 75d), (118, 119), (40, 119), (40, 75)]);
        Require(board.SelectedElements is [var selected] && selected.Id == stroke.Id,
            "A closed lasso failed to select an enclosed stroke.");

        board.TransformSelection(ElementTransform.Rotation(90, new PointD(80, 90)));
        Require(current[0].Transform != ElementTransform.Identity, "Selection transform was not committed.");
        board.ToggleSelectionLock();
        var lockedTransform = current[0].Transform;
        board.DeleteSelection();
        board.TransformSelection(ElementTransform.Translation(100, 0));
        Require(current.Count == 2 && current[0].Locked && current[0].Transform == lockedTransform,
            "A locked object could still be moved or deleted.");
        board.ToggleSelectionLock();
        board.CloneSelection();
        Require(current.Count == 3 && board.SelectedElements is [var clone] && clone.Id != stroke.Id,
            "Selection duplication did not create a new identity.");
        board.DeleteSelection();
        Require(current.Count == 2 && current[1] == arrow, "Deletion also changed unselected content.");

        var selectAdjacent = RequiredMethod("SelectAdjacentObject");
        selectAdjacent.Invoke(board, [true]);
        Require(board.SelectedElements is [var first] && first.Id == stroke.Id,
            "Keyboard selection did not start at the beginning of the page.");
        selectAdjacent.Invoke(board, [false]);
        Require(board.SelectedElements is [var last] && last.Id == arrow.Id,
            "Keyboard selection did not wrap to the last object.");
        selectAdjacent.Invoke(board, [true]);
        Require(board.SelectedElements is [var second] && second.Id == stroke.Id,
            "Keyboard selection did not wrap back to the first object.");

        board.SelectElements([stroke.Id, arrow.Id]);
        string? rejection = null;
        board.EditRejected += message => rejection = message;
        var beforeLimit = current.ToArray();
        board.TransformSelection(ElementTransform.Translation(1_100_000, 0));
        Require(current.SequenceEqual(beforeLimit) && !string.IsNullOrWhiteSpace(rejection),
            "An unsupported group transform changed the scene or had no visible feedback.");

        board.Tool = BoardTool.Pen;
        Start(board, 160, 140);
        Move(board, 180, 145);
        board.InterruptInput();
        Move(board, 202, 166);
        Require(current.Count == 3 && current[^1].Ink?.Points.Length == 2 && !board.IsGestureActive,
            "Interrupting input did not preserve partial ink or isolate later movement.");

        var viewport = new Viewport(1.5, 40, -28);
        board.LoadPage(page with { Id = Guid.NewGuid(), Viewport = viewport }, current, _ => null);
        Require(board.Viewport == viewport && board.SelectionCount == 0, "Viewport or selection escaped its page.");
        const string help = "Press Ctrl+Right to select the next object.";
        AutomationProperties.SetHelpText(board, help);
        var peer = UIElementAutomationPeer.CreatePeerForElement(board);
        Require(peer?.GetName() == "Writing surface" && peer.GetAutomationControlType() == AutomationControlType.Pane &&
            peer.GetHelpText() == help && board.Focusable, "The writing surface is missing its keyboard or accessibility information.");

        var surface = new RenderTargetBitmap(700, 700, 96, 96, PixelFormats.Pbgra32);
        surface.Render(board);
        var center = Pixel(surface, 350, 350);
        Require(center.A == 255, "The WPF surface did not present its visual children.");
    }

    private static void VerifySelectionHandlesAtPaperEdge()
    {
        var page = new Page(Guid.NewGuid(), "Edge handles", 400, 330, PaperBackground.Blank);
        var shape = new Element(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(1, 1, 80, 44),
            ElementTransform.Identity, Shape: new ShapeData(0xff223344, 4));
        var bounds = DocumentGeometry.GetWorldBounds(shape);
        var board = NewBoard();
        board.LoadPage(page, [shape], _ => null);
        var edits = new List<Element>();
        board.ElementsChanged += (elements, _) => edits.Add(elements.Single());

        foreach (var fit in new[] { false, true })
        {
            if (fit)
                board.FitPage();
            else
                board.ActualSize();
            board.SetElements([shape]);
            board.SelectElements([shape.Id]);
            var zoom = board.Viewport.Zoom;
            // The outline is padded by four view DIPs; its rotation handle is 24 DIPs above it.
            var rotate = new PointD(bounds.Center.X, bounds.Top - 28 / zoom);
            var resize = new PointD(bounds.Left - 4 / zoom, bounds.Top - 4 / zoom);
            Require(rotate.Y < 0 && resize.X < 0 && resize.Y < 0 &&
                new Rect(board.RenderSize).Contains(InView(board, rotate.X, rotate.Y)) &&
                new Rect(board.RenderSize).Contains(InView(board, resize.X, resize.Y)),
                "The fixture must put both handles in the visible board margin outside the paper.");

            edits.Clear();
            Gesture(board, BoardTool.Lasso, rotate.X, rotate.Y, [(bounds.Center.X + 35, bounds.Center.Y)]);
            Require(edits is [var rotated] && Math.Abs(rotated.Transform.M11) < 1e-8 &&
                Math.Abs(rotated.Transform.M12 - 1) < 1e-8 && board.SelectionCount == 1,
                "The visible rotation handle outside the paper did not rotate the object exactly once.");

            board.SetElements([shape]);
            edits.Clear();
            Gesture(board, BoardTool.RectangleSelect, resize.X, resize.Y, [(resize.X - 12 / zoom, resize.Y - 8 / zoom)]);
            var pivot = new PointD(bounds.Right, bounds.Bottom);
            Require(edits is [var resized] && resized.Transform.M11 > 1 && resized.Transform.M22 > 1 &&
                pivot.DistanceSquared(resized.Transform.Apply(pivot)) < 1e-12,
                "The visible resize handle outside the paper did not enlarge the object around the opposite corner.");

            board.SetElements([shape]);
            Require(Rejects(rotate, BoardTool.Pen) && Rejects(new PointD(220, -6), BoardTool.RectangleSelect),
                "The margin began a new ink or rectangle selection gesture.");
            board.SetElements([shape with { Locked = true }]);
            Require(Rejects(rotate, BoardTool.Lasso) && Rejects(resize, BoardTool.RectangleSelect),
                "The margin accepted a transform on a locked object.");
        }

        var square = page with { Id = Guid.NewGuid(), Height = 400 };
        var corner = shape with { Bounds = shape.Bounds with { X = 0, Y = 0 } };
        CheckAlternateRotation(corner, expectBottom: true);
        CheckAlternateRotation(corner with { Transform = ElementTransform.Rotation(17, corner.Bounds.Center) }, expectBottom: true);
        var coversBoard = corner with { Bounds = new Bounds(0, 0, 400, 400),
            Transform = ElementTransform.Rotation(12, new PointD(200, 200)) };
        CheckAlternateRotation(coversBoard, expectBottom: false);

        Console.WriteLine("PASS visible edge handles and contained fallback rotation remained usable at actual size and fit-page zoom");

        bool Rejects(PointD point, BoardTool tool) =>
            BeginGesture.Invoke(board, [InView(board, point.X, point.Y), MouseReplay, tool, false, false]) is null;

        void CheckAlternateRotation(Element element, bool expectBottom)
        {
            ImmutableArray<Element> content = [element];
            board.LoadPage(square, content, _ => null);
            board.FitPage();
            board.SelectElements([element.Id]);
            var outline = ((Rect Bounds, Point[] Handles, (Point Position, Point Anchor)? Rotation))
                RequiredMethod("BuildSelectionOutline").Invoke(board, [content])!;
            Require(outline.Bounds.Top - 24 + 5.7 < 0, "The normal top rotation knob was not entirely clipped in this fixture.");
            var knob = outline.Rotation ?? throw new InvalidOperationException("No usable fallback rotation handle was placed.");
            var safe = new Rect(6, 6, board.ActualWidth - 12, board.ActualHeight - 12);
            Require(safe.Contains(knob.Position) && outline.Handles.All(grip => (grip - knob.Position).Length >= 28),
                "The fallback knob was clipped or its hit region overlapped a resize handle.");
            if (expectBottom)
                Require(knob.Anchor.Y == outline.Bounds.Bottom && knob.Position.Y > knob.Anchor.Y,
                    "A corner selection should place its fallback knob on the fully visible bottom edge.");

            var viewOrigin = InView(board, 0, 0);
            var start = new PointD((knob.Position.X - viewOrigin.X) / board.Viewport.Zoom,
                (knob.Position.Y - viewOrigin.Y) / board.Viewport.Zoom);
            var pivot = DocumentGeometry.GetWorldBounds(element).Center;
            var along = new PointD(start.X - pivot.X, start.Y - pivot.Y);
            var length = double.Hypot(along.X, along.Y);
            var turn = new PointD(pivot.X - along.Y * 34 / length, pivot.Y + along.X * 34 / length);
            var expected = element.Transform.Then(ElementTransform.Rotation(90, pivot));
            var cornerPoint = new PointD(element.Bounds.Left, element.Bounds.Top);
            edits.Clear();
            Gesture(board, BoardTool.Lasso, start.X, start.Y, [(turn.X, turn.Y)]);
            Require(edits is [var changed] && changed.Transform.Apply(cornerPoint).DistanceSquared(expected.Apply(cornerPoint)) < 1e-12,
                "Dragging the drawn fallback knob did not rotate the selection around its center.");
        }
    }

    private static void VerifyDpiAndZoom()
    {
        var board = NewBoard();
        var page = new Page(Guid.NewGuid(), "DPI", 280, 320, PaperBackground.Blank);
        var anchor = new PointD(149, 156);
        var anchorStroke = Stroke([new InkPoint(anchor.X, anchor.Y, 0.5f)], 0xff000000, 18);
        board.LoadPage(page, [anchorStroke], _ => null);
        var changes = 0;
        board.ElementsChanged += (_, _) => changes++;
        foreach (var scale in new[] { 1d, 1.5, 2 })
        {
            VisualTreeHelper.SetRootDpi(board, new DpiScale(scale, scale));
            Require(Math.Abs(VisualTreeHelper.GetDpi(board).DpiScaleX - scale) < 0.001, $"WPF did not apply {scale:P0} DPI scaling.");
            foreach (var zoom in new[] { 0.1, 1d, 8 })
            {
                board.Viewport = new Viewport(zoom, 1, -2);
                var point = InView(board, anchor.X, anchor.Y);
                var mapped = board.GetPagePosition(point);
                Require(anchor.DistanceSquared(mapped) < 1e-14, $"Ink coordinates drifted at {scale:P0} DPI / {zoom:P0} zoom.");
                var diameter = (int)(700 * scale);
                var screenshot = new RenderTargetBitmap(diameter, diameter, scale * 96, scale * 96, PixelFormats.Pbgra32);
                screenshot.Render(board);
                var pixel = Pixel(screenshot, (int)Math.Floor(point.X * scale), (int)Math.Floor(point.Y * scale));
                Require(pixel.R < 45 && pixel.A > 245, $"Rendered ink drifted at {scale:P0} DPI / {zoom:P0} zoom.");
            }
        }
        Require(changes == 0 && anchorStroke.Ink!.Points[0].Position == anchor, "DPI or zoom rewrote the document.");

        board.Viewport = new Viewport(1, 0, 0);
        Start(board, 100, 105);
        Move(board, 110, 111);
        VisualTreeHelper.SetRootDpi(board, new DpiScale(1.5, 1.5));
        Move(board, 125, 122);
        Require(changes == 1 && !board.IsGestureActive, "A WPF DPI notification allowed contact to cross coordinate systems.");
        Console.WriteLine("PASS WPF root DPI at 100%, 150%, and 200% with zoom from 10% to 800%");
    }

    private static void VerifySceneCache()
    {
        var board = NewBoard();
        var page = new Page(Guid.NewGuid(), "Scene cache", 280, 320, PaperBackground.Blank);
        var location = new PointD(140, 160);
        var background = Stroke([new InkPoint(location.X, location.Y, 0.5f)], 0xffff0000, 20);
        var foreground = Stroke([new InkPoint(location.X, location.Y, 0.5f)], 0xff0000ff, 10);
        var crowd = Enumerable.Range(0, 330).Select(index =>
            new Element(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(20 + index % 28 * 4, 30, 4, 4),
                ElementTransform.Identity, Shape: new ShapeData(0xff000000, 1))).ToImmutableArray();
        var drawing = crowd.Insert(0, background).Add(foreground);
        board.LoadPage(page, drawing, _ => null);
        board.ActualSize();

        var color = Sample();
        Require(color.B > 230 && color.R < 20, "An uncached foreground object did not cover the cached background.");
        drawing = drawing.RemoveAt(drawing.Length - 1);
        board.SetElements(drawing);
        color = Sample();
        Require(color.R > 230 && color.B < 20, "Removing the recent layer hid content from the cached prefix.");
        drawing = drawing.SetItem(0, background with { Ink = background.Ink! with { Color = 0xff00a000 } });
        board.SetElements(drawing);
        color = Sample();
        Require(color.G > 130 && color.R < 20, "Editing an object did not invalidate the cached prefix.");

        board.Viewport = new Viewport(4, 0, 0);
        color = Sample();
        Require(color.G > 130 && color.R < 20, "Full-resolution rendering used stale ink after zooming.");
        board.ActualSize();
        board.SetElements([drawing[0]]);
        color = Sample();
        Require(color.G > 130 && color.R < 20, "Dropping below the cache threshold lost a retained object.");

        Color Sample()
        {
            var output = new RenderTargetBitmap(700, 700, 96, 96, PixelFormats.Pbgra32);
            output.Render(board);
            var center = InView(board, location.X, location.Y);
            return Pixel(output, (int)center.X, (int)center.Y);
        }
    }

    private static void VerifyNeighborVisuals()
    {
        var board = NewBoard();
        var page = new Page(Guid.NewGuid(), "First visual scene", 280, 320, PaperBackground.Blank,
            Viewport: new Viewport(1, 0, 0));
        var neighbor = page with { Id = Guid.NewGuid(), Viewport = new Viewport(4, 0, 0) };
        var third = page with { Id = Guid.NewGuid() };
        var scene = Enumerable.Range(0, 330).Select(index =>
            new Element(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(20 + index % 28 * 4, 30, 4, 4),
                ElementTransform.Identity, Shape: new ShapeData(0xff000000, 1))).ToImmutableArray();
        scene = scene.Add(new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(128, 145, 24, 30),
            ElementTransform.Identity, Image: new ImageData(new string('a', 64))));
        var image = SolidBitmap(1, 1, Colors.Blue);
        board.LoadPage(page, scene, _ => image);
        var first = ActiveVisuals();
        var recorded = Recordings(first);
        var cachedMode = CacheMode(first);
        Require(cachedMode is BitmapCache && Sample().B > 230, "The starting scene cache or image did not render.");

        board.LoadPage(neighbor, [], _ => null);
        var blank = Sample();
        Require(blank.R > 245 && blank.G > 245 && blank.B > 245, "The parked scene was visible on its blank neighbor.");
        Require(ReferenceEquals(cachedMode, CacheMode(first)), "The parked page lost its cache mode at the neighbor's deep zoom.");

        board.LoadPage(page, scene, _ => image);
        Require(ReferenceEquals(first, ActiveVisuals()) && Recordings(first).SequenceEqual(recorded) &&
            ReferenceEquals(cachedMode, CacheMode(first)) && Sample().B > 230,
            "Returning to the previous page rebuilt its chunks or changed the painting.");

        board.LoadPage(neighbor, [], _ => null);
        image = SolidBitmap(1, 1, Colors.Magenta);
        board.LoadPage(page, scene, _ => image);
        var revised = Recordings(first);
        Require(revised[..^1].SequenceEqual(recorded[..^1]) && revised[^1] != recorded[^1] &&
            Sample().R > 230 && Sample().B > 230, "A changed image did not replace only its existing drawing chunk.");

        board.Tool = BoardTool.Pen;
        StartPen(board, 129, 160);
        Move(board, 151, 160);
        Require(Sample().B < 150, "Wet ink was hidden below the cached content.");
        board.CancelGesture();
        Require(!board.IsGestureActive && Sample().R > 230 && Sample().B > 230,
            "Cancelled wet ink remained on the page.");

        board.Viewport = new Viewport(4, 0, 0);
        Require(CacheMode(first) is null && Sample().R > 230 && Sample().B > 230,
            "Deep zoom used a stale bitmap or lost page content.");

        board.LoadPage(neighbor, [], _ => null);
        board.LoadPage(third, [], _ => null);
        board.LoadPage(page, scene, _ => image);
        Require(!ReferenceEquals(first, ActiveVisuals()), "Navigation retained more than two page visual states.");
        var beforeClear = ActiveVisuals();
        board.ClearPage();
        board.LoadPage(page, scene, _ => image);
        Require(!ReferenceEquals(beforeClear, ActiveVisuals()), "Clearing the notebook did not clear retained visuals.");
        Console.WriteLine("PASS two-page visual reuse, live image changes, wet ink cancellation, and deep zoom");

        object ActiveVisuals() => typeof(BoardSurface).GetField("_activeVisuals",
            BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(board)!;

        static CacheMode? CacheMode(object state) =>
            ((FrameworkElement)state.GetType().GetProperty("Cache")!.GetValue(state)!).CacheMode;

        static ImmutableArray<Element>[] Recordings(object state)
        {
            var chunks = (System.Collections.IEnumerable)state.GetType().GetProperty("Chunks")!.GetValue(state)!;
            return chunks.Cast<object>().Select(chunk =>
                (ImmutableArray<Element>)chunk.GetType().GetProperty("Elements")!.GetValue(chunk)!).ToArray();
        }

        Color Sample()
        {
            var output = new RenderTargetBitmap(700, 700, 96, 96, PixelFormats.Pbgra32);
            output.Render(board);
            var center = InView(board, 140, 160);
            return Pixel(output, (int)center.X, (int)center.Y);
        }
    }

    private static void Benchmark()
    {
        var board = NewBoard();
        var page = Page.Create("Reference page", background: PaperBackground.Grid);
        var images = Enumerable.Range(0, 10).ToDictionary(index => index.ToString(), index =>
            SolidBitmap(1280, 1600, Color.FromRgb((byte)(30 + index * 16), 90, 115)));
        var typical = GenerateStrokes(2_000).ToBuilder();
        for (var index = 0; index < 10; index++)
            typical.Add(new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(30 + index % 5 * 155,
                35 + index / 5 * 120, 140, 100), ElementTransform.Identity, Image: new ImageData(index.ToString())));
        for (var index = 0; index < 100; index++)
            typical.Add(new Element(Guid.NewGuid(), ElementKind.Text,
                new Bounds(30 + index % 5 * 145, 30 + index / 5 * 48, 140, 42), ElementTransform.Identity,
                Text: new TextData("Reference editable text", 14, 0xff1c2638)));

        var prepared = typical.ToImmutable();
        var time = Stopwatch.StartNew();
        Task.Run(() => SceneRenderer.PrepareInk(prepared)).GetAwaiter().GetResult();
        var prepareMilliseconds = time.Elapsed.TotalMilliseconds;
        time.Restart();
        board.LoadPage(page, prepared, hash => images.GetValueOrDefault(hash));
        var loadMilliseconds = time.Elapsed.TotalMilliseconds;
        var replayMilliseconds = Replay(board, 240);

        var stress = GenerateStrokes(10_000);
        time.Restart();
        Task.Run(() => SceneRenderer.PrepareInk(stress)).GetAwaiter().GetResult();
        var stressPrepare = time.Elapsed.TotalMilliseconds;
        time.Restart();
        board.LoadPage(page with { Id = Guid.NewGuid() }, stress, _ => null);
        var stressLoad = time.Elapsed.TotalMilliseconds;
        var stressReplay = Replay(board, 240);
        Console.WriteLine($"Reference 2,000 strokes × 100 points, 10 × 2 MP images, 100 other objects: " +
            $"prepare {prepareMilliseconds:F1} ms, attach {loadMilliseconds:F1} ms, replay p95 {replayMilliseconds:F2} ms.");
        Console.WriteLine($"Stress 10,000 strokes / 1,000,000 points: prepare {stressPrepare:F1} ms, " +
            $"attach {stressLoad:F1} ms, replay p95 {stressReplay:F2} ms.");
        Console.WriteLine("Replay measures the pen gesture controller and WPF drawing submission on this host.");
    }

    private static double Replay(BoardSurface board, int moves)
    {
        board.ActualSize();
        board.Tool = BoardTool.Pen;
        StartPen(board, 219, 250);
        var durations = new double[moves];
        for (var index = 0; index < durations.Length; index++)
        {
            var started = Stopwatch.GetTimestamp();
            Move(board, 220 + index, 250 + Math.Sin(index * 0.15) * 24);
            durations[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        board.CommitGesture();
        Array.Sort(durations);
        return durations[(int)Math.Ceiling(moves * 0.95) - 1];
    }

    private static ImmutableArray<Element> GenerateStrokes(int count)
    {
        var elements = ImmutableArray.CreateBuilder<Element>(count);
        for (var index = 0; index < count; index++)
        {
            var x = 40 + index % 20 * 34;
            var y = 45 + index / 20 % 40 * 24;
            var samples = ImmutableArray.CreateBuilder<InkPoint>(100);
            for (var point = 0; point < 100; point++)
                samples.Add(new InkPoint(x + point * 0.29, y + Math.Sin(point * 0.17 + index * 0.31) * 6,
                    (float)(0.5 + Math.Cos(point * 0.09) * 0.4)));
            elements.Add(Stroke(samples.MoveToImmutable(), 0xff16334d, 2.8, hasPressure: true, smoothing: 0.3));
        }
        return elements.MoveToImmutable();
    }

    private static Element Stroke(ImmutableArray<InkPoint> samples, uint color, double width,
        bool highlighter = false, bool hasPressure = false, double smoothing = 0) => new(Guid.NewGuid(),
        ElementKind.Ink, DocumentGeometry.GetStrokeBounds(samples, width), ElementTransform.Identity,
        Ink: new InkData(samples, color, width, highlighter, smoothing, HasPressure: hasPressure));

    private static BoardSurface NewBoard()
    {
        var board = new BoardSurface();
        board.Measure(new Size(700, 700));
        board.Arrange(new Rect(0, 0, 700, 700));
        board.UpdateLayout();
        return board;
    }

    // Replay starts after WPF has normalized the device packet. Hardware routing, palm rejection and
    // physical latency are separate acceptance tests.
    private static void Gesture(BoardSurface board, BoardTool tool, double x, double y, (double X, double Y)[] moves)
    {
        board.Tool = tool;
        Start(board, x, y);
        foreach (var point in moves)
            Move(board, point.X, point.Y);
        board.CommitGesture();
    }

    internal static void Start(BoardSurface board, double x, double y)
    {
        var started = BeginGesture.Invoke(board, [InView(board, x, y), MouseReplay, board.Tool, false, false]);
        Require(started is not null, "The gesture was rejected before processing.");
    }

    internal static void StartPen(BoardSurface board, double x, double y)
    {
        var pen = Enum.Parse(InputSource, "Pen");
        Require(BeginGesture.Invoke(board, [InView(board, x, y), pen, BoardTool.Pen, false, false]) is not null,
            "The replayed pen gesture was rejected before processing.");
        Move(board, x, y);
    }

    internal static void Move(BoardSurface board, double x, double y) =>
        UpdateGesture.Invoke(board, [InView(board, x, y)]);

    private static Point InView(BoardSurface board, double x, double y)
    {
        var viewport = board.Viewport;
        var page = board.CurrentPage!;
        return new Point(board.ActualWidth / 2 + (x - page.Width / 2 + viewport.PanX) * viewport.Zoom,
            board.ActualHeight / 2 + (y - page.Height / 2 + viewport.PanY) * viewport.Zoom);
    }

    private static MethodInfo RequiredMethod(string name) => typeof(BoardSurface).GetMethod(name,
        BindingFlags.NonPublic | BindingFlags.Instance) ?? throw new MissingMethodException(typeof(BoardSurface).FullName, name);

    private static BitmapSource SolidBitmap(int width, int height, Color color)
    {
        var pixels = new uint[width * height];
        Array.Fill(pixels, ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Color Pixel(BitmapSource bitmap, int x, int y)
    {
        var values = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), values, values.Length, 0);
        return Color.FromArgb(values[3], values[2], values[1], values[0]);
    }

    private static byte[] Pixels(BitmapSource bitmap)
    {
        var stride = bitmap.PixelWidth * 4;
        var bytes = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(bytes, stride, 0);
        return bytes;
    }

    private static int CountDark(BitmapSource bitmap, int x, int startY, int endY)
    {
        var count = 0;
        for (var y = startY; y < endY; y++)
            if (Pixel(bitmap, x, y).R < 40)
                count++;
        return count;
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
