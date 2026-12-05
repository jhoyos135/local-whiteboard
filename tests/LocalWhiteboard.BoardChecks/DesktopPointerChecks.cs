using System.Collections.Immutable;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.PenCheck;
using LocalWhiteboard.Storage;
using Page = LocalWhiteboard.Core.Page;

namespace LocalWhiteboard.BoardChecks;

// This opt-in check drives one visible test window using Windows synthetic pointer devices.
// It requires an unlocked interactive desktop. It does not exercise the physical digitizer.
internal static class DesktopPointerChecks
{
    private const uint Touch = 2;
    private const uint Pen = 3;
    private const uint InRange = 0x02;
    private const uint InContact = 0x04;
    private const uint FirstButton = 0x10;
    private const uint Down = 0x10000;
    private const uint Update = 0x20000;
    private const uint Up = 0x40000;

    public static void Run() => RunWindow(VerifyAsync, maximize: false, includeHoverSibling: true);

    public static void RunCoordinates(int dpi) =>
        RunWindow((board, sibling, handle) => VerifyCoordinatesAsync(board, sibling!, handle, dpi), maximize: true,
            insetBoard: true);

    private static void RunWindow(Func<BoardSurface, FrameworkElement?, nint, Task> verify, bool maximize,
        bool includeHoverSibling = false, bool insetBoard = false)
    {
        Program.Require(Environment.Is64BitProcess, "The pointer check requires a 64-bit process.");
        var board = new BoardSurface();
        FrameworkElement content = board;
        FrameworkElement? hoverSibling = null;
        if (insetBoard)
        {
            var layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(80) });
            layout.RowDefinitions.Add(new RowDefinition());
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            var header = new Border { Background = Brushes.AliceBlue };
            Grid.SetColumnSpan(header, 2);
            hoverSibling = new Button { Background = Brushes.Gainsboro, Content = "Sibling control" };
            Grid.SetRow(hoverSibling, 1);
            Grid.SetRow(board, 1);
            Grid.SetColumn(board, 1);
            layout.Children.Add(header);
            layout.Children.Add(hoverSibling);
            layout.Children.Add(board);
            content = layout;
        }
        else if (includeHoverSibling)
        {
            hoverSibling = new Border { Width = 88, Background = Brushes.Transparent };
            DockPanel.SetDock(hoverSibling, Dock.Right);
            var layout = new DockPanel();
            layout.Children.Add(hoverSibling);
            layout.Children.Add(board);
            content = layout;
        }
        var window = new Window
        {
            Title = "Local Whiteboard pointer verification",
            Width = 650,
            Height = 530,
            WindowState = maximize ? WindowState.Maximized : WindowState.Normal,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
            Content = content,
            Topmost = true
        };
        var loop = new DispatcherFrame();
        Exception? failure = null;
        var verified = false;
        window.Closed += (_, _) => loop.Continue = false;
        window.ContentRendered += async (_, _) =>
        {
            try
            {
                window.Activate();
                var handle = new WindowInteropHelper(window).Handle;
                await verify(board, hoverSibling, handle);
                verified = true;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                window.Close();
            }
        };
        window.Show();
        Dispatcher.PushFrame(loop);
        if (failure is not null)
            throw new InvalidOperationException("Windows synthetic pointer verification failed.", failure);
        Program.Require(verified, "The pointer test window closed before verification finished.");
    }

    private static async Task VerifyCoordinatesAsync(BoardSurface board, FrameworkElement sibling, nint handle, int expectedDpi)
    {
        var nativeDpi = GetDpiForWindow(handle);
        var scale = VisualTreeHelper.GetDpi(board);
        Program.Require(nativeDpi == expectedDpi && Math.Abs(scale.PixelsPerInchX - expectedDpi) < .5 &&
            Math.Abs(scale.PixelsPerInchY - expectedDpi) < .5,
            $"Set the test display to {expectedDpi} DPI first. The window reported {nativeDpi} DPI and the board {scale.PixelsPerInchX:F1}×{scale.PixelsPerInchY:F1}.");

        var library = new NotebookLibrary(Path.Combine(Path.GetTempPath(), $"LwbDpi-{Guid.NewGuid():N}"));
        var database = library.Create("Desktop coordinate verification");
        var notebook = database.Load();
        var scenes = ImmutableArray.CreateBuilder<Scene>();
        var pages = ImmutableArray.CreateBuilder<Page>();
        var fingerprints = new List<byte[]>();
        var elements = ImmutableArray<Element>.Empty;
        board.ElementsChanged += (updated, _) => elements = updated.ToImmutableArray();
        board.Smoothing = 0;
        var wrongPreviewTargets = 0;
        var correctedReleases = 0;
        var siblingClicks = 0;
        ((Button)sibling).Click += (_, _) => siblingClicks++;
        (int Id, int Timestamp)? forwardedPenUp = null;
        var owner = Window.GetWindow(board);
        board.AddHandler(Stylus.StylusUpEvent, new StylusEventHandler((_, args) =>
        {
            if (args.StylusDevice.TabletDevice.Type == TabletDeviceType.Stylus)
                forwardedPenUp = (args.StylusDevice.Id, args.Timestamp);
        }), handledEventsToo: true);
        owner.AddHandler(Stylus.PreviewStylusDownEvent, new StylusDownEventHandler((_, args) =>
        {
            if (args.StylusDevice.TabletDevice.Type == TabletDeviceType.Stylus && !FromBoard(args) &&
                ReferenceEquals(owner.InputHitTest(args.GetPosition(owner)), board))
                wrongPreviewTargets++;
        }), handledEventsToo: true);
        owner.AddHandler(Stylus.PreviewStylusUpEvent, new StylusEventHandler((_, args) =>
        {
            // The board's owner handler ran before this observer. Match the main event it
            // forwarded during the still-current Preview event, before normal WPF promotion.
            if (args.StylusDevice.TabletDevice.Type == TabletDeviceType.Stylus && !FromBoard(args) &&
                forwardedPenUp == (args.StylusDevice.Id, args.Timestamp))
            {
                correctedReleases++;
                Program.Require(!args.Handled && !board.IsGestureActive,
                    "A corrected pen release must finish the board gesture and let WPF promote the original Preview event.");
            }
        }), handledEventsToo: true);
        using var pen = new SyntheticDevice(Pen, handle);

        foreach (var requestedZoom in new double?[] { .1, 1, 8, null })
        {
            var title = requestedZoom is { } value ? $"{value:P0}" : "Fit page";
            var page = Page.Create(title) with { Viewport = new Viewport(requestedZoom ?? 1, 0, 0) };
            elements = [];
            board.LoadPage(page, [], _ => null);
            if (requestedZoom is null)
                board.FitPage();
            var zoom = board.Viewport.Zoom;
            page = page with { Viewport = board.Viewport };
            var center = new PointD(page.Width / 2, page.Height / 2);
            var span = Math.Min(140, Math.Min(board.ActualWidth, board.ActualHeight) / zoom / 5);
            var tolerance = Math.Max(.25, 1.5 / (zoom * scale.DpiScaleX));
            var first = center with { X = center.X - span };
            var end = center with { X = center.X + span };
            board.StrokeWidth = Math.Clamp(span / 8, 2, 8);
            board.Tool = BoardTool.Pen;
            await Drag(first, center, end);
            Program.Require(elements.Length == 1 && elements[0].Ink is { HasPressure: true },
                $"Native {expectedDpi} DPI pen input at {zoom:P0} did not create one pressure stroke.");
            var points = elements[0].Ink!.Points;
            Program.Require(Math.Abs(points.Min(point => point.X) - first.X) <= tolerance &&
                Math.Abs(points.Max(point => point.X) - end.X) <= tolerance &&
                points.All(point => Math.Abs(point.Y - center.Y) <= tolerance),
                $"Native {expectedDpi} DPI input at {zoom:P0} drifted from the page targets: {string.Join(", ", points.Select(point => $"({point.X:F2},{point.Y:F2})"))}.");
            Program.Require(points.Max(point => point.Pressure) > .58f &&
                points.Max(point => point.Pressure) - points.Min(point => point.Pressure) > .06f,
                $"Native {expectedDpi} DPI at {zoom:P0} lost pressure variation before release.");

            board.Tool = BoardTool.RectangleSelect;
            var selectionStart = new PointD(first.X - span / 4, center.Y - span / 2);
            var selectionEnd = new PointD(end.X + span / 4, center.Y + span / 2);
            await Drag(selectionStart, selectionEnd);
            Program.Require(board.SelectionCount == 1, $"Rectangle selection missed the mark at {expectedDpi} DPI and {zoom:P0}.");
            var movedCenter = center with { Y = center.Y + span / 2 };
            await Drag(center, movedCenter);
            var moved = DocumentGeometry.GetWorldBounds(elements.Single()).Center;
            Program.Require(Math.Abs(moved.Y - movedCenter.Y) <= tolerance * 2,
                $"Dragging selected ink at {expectedDpi} DPI and {zoom:P0} moved it to {moved.Y:F2} instead of {movedCenter.Y:F2}.");

            board.Tool = BoardTool.PartialEraser;
            board.EraserSize = span / 2;
            await Drag(new PointD(center.X, moved.Y - span / 3), new PointD(center.X, moved.Y + span / 3));
            Program.Require(elements.Length == 2 && elements.All(element => element.Ink is not null),
                $"Partial erasing at {expectedDpi} DPI and {zoom:P0} did not split the stroke into two editable segments.");

            var scene = new Scene(page.Id, elements);
            var image = SceneRenderer.RenderBitmap(page, elements, _ => null, dpi: 96);
            Program.Require(PixelRed(image, center.X, moved.Y) > 245 &&
                PixelRed(image, center.X - span * .6, moved.Y) < 210 &&
                PixelRed(image, center.X + span * .6, moved.Y) < 210,
                $"The 96 DPI raster export lost the expected eraser gap or an ink fragment at {expectedDpi} DPI and {zoom:P0}.");
            pages.Add(page);
            scenes.Add(scene);
            fingerprints.Add(RasterBytes(image));
            Console.WriteLine($"PASS native {expectedDpi} DPI at {title} ({zoom:F3}): routed pressure ink, rectangular selection, drag, partial erase and 96 DPI raster position.");

            async Task Drag(params PointD[] positions)
            {
                forwardedPenUp = null;
                var start = Target(positions[0]);
                await pen.Send(start, InRange | Update);
                await pen.Send(start, InRange | InContact | Down | FirstButton, pressure: 500);
                foreach (var position in positions.Skip(1))
                    await pen.Send(Target(position), InRange | InContact | Update | FirstButton, pressure: 660);
                await pen.Send(Target(positions[^1]), InRange | Up);
                if (board.IsGestureActive)
                    await Task.Delay(500);
                Program.Require(!board.IsGestureActive,
                    $"Native pen-up at {expectedDpi} DPI and {zoom:P0} did not end the gesture while the pen was still in range.");
                await pen.Send(Target(positions[^1]), Update);
            }

            PixelPoint Target(PointD point) => Position(board, handle,
                board.ActualWidth / 2 + (point.X - center.X) * zoom,
                board.ActualHeight / 2 + (point.Y - center.Y) * zoom);
        }

        notebook = notebook with { Pages = pages.ToImmutable(), LastPageId = pages[^1].Id, Revision = notebook.Revision + 1 };
        await using (var writer = database.StartWriter())
        {
            Program.Require(writer.TryEnqueue(new NotebookWrite(notebook, scenes.ToImmutable())), "The coordinate fixture could not queue its edit.");
            await writer.FlushAsync(notebook.Revision);
        }
        var reopened = new NotebookLibrary(library.Root).Open(database.Id);
        var saved = reopened.Load();
        Program.Require(saved.LastPageId == notebook.LastPageId && saved.Pages.SequenceEqual(notebook.Pages),
            "SQLite reopen changed a desktop coordinate test page or viewport.");
        for (var i = 0; i < pages.Count; i++)
        {
            var restored = reopened.LoadPage(pages[i].Id);
            var original = scenes[i].Elements.Select(SnapshotElement).ToArray();
            var persisted = restored.Elements.Select(SnapshotElement).ToArray();
            Program.Require(original.SequenceEqual(persisted) &&
                RasterBytes(SceneRenderer.RenderBitmap(pages[i], restored.Elements, _ => null, dpi: 96)).SequenceEqual(fingerprints[i]),
                $"SQLite reopen changed the editable coordinates or raster export of {pages[i].Title}.");
        }
        Console.WriteLine($"PASS desktop {expectedDpi} DPI: saved and reopened all four editable scenes, exact raster pixels and last viewport. Fixture {library.Root}");
        Console.WriteLine($"Observed {wrongPreviewTargets} pen downs whose actual location hit the inset board but whose original WPF source was outside it.");
        Program.Require(siblingClicks == 0, "Drawing, selecting, moving or erasing on the board clicked the sibling button.");
        Console.WriteLine($"Observed {correctedReleases} corrected pen releases that completed the board gesture and preserved WPF promotion. No sibling button clicks.");

        var before = elements;
        var view = board.Viewport;
        board.Tool = BoardTool.Pen;
        var outside = Position(sibling, handle, sibling.ActualWidth * .5, sibling.ActualHeight * .5);
        await pen.Send(outside, InRange | Update);
        await pen.Send(outside, InRange | InContact | Down | FirstButton, pressure: 550);
        await pen.Send(outside, InRange | Up);
        await pen.Send(outside, Update);
        Program.Require(!board.IsGestureActive && elements == before && board.Viewport == view,
            "Native pen down on the sibling control was incorrectly sent to the board.");
        Console.WriteLine($"PASS desktop {expectedDpi} DPI: native pen on the sibling control did not draw or move the board.");

        await Task.Delay(450);
        TouchDevice? captured = null;
        board.AddHandler(UIElement.GotTouchCaptureEvent, new EventHandler<TouchEventArgs>((_, args) =>
            captured = args.TouchDevice), handledEventsToo: true);
        using var touch = new SyntheticDevice(Touch, handle);
        var touchStart = Position(board, handle, board.ActualWidth * .44, board.ActualHeight * .48);
        var touchMiddle = Position(board, handle, board.ActualWidth * .50, board.ActualHeight * .55);
        var touchEnd = Position(board, handle, board.ActualWidth * .57, board.ActualHeight * .60);
        await touch.Send(touchStart, InRange | InContact | Down);
        await touch.Send(touchMiddle, InRange | InContact | Update);
        await touch.Send(touchEnd, InRange | InContact | Update);
        await touch.Send(touchEnd, Up);
        Program.Require(board.Viewport != view && elements == before && !board.IsGestureActive,
            $"Native touch on the inset board failed to pan without drawing at {expectedDpi} DPI. Before {view}, after {board.Viewport}.");
        Console.WriteLine($"PASS desktop {expectedDpi} DPI: native touch panned the inset board without drawing.");
        await Task.Delay(220);
        Program.Require(captured is not null && !ReferenceEquals(captured.Captured, board),
            "The board kept a touch captured after its native release.");
        var firstContact = captured;
        captured = null;
        var nextView = board.Viewport;
        using var nextTouch = new SyntheticDevice(Touch, handle);
        var nextStart = Position(board, handle, board.ActualWidth * .64, board.ActualHeight * .56);
        var nextMiddle = Position(board, handle, board.ActualWidth * .54, board.ActualHeight * .49);
        var nextEnd = Position(board, handle, board.ActualWidth * .42, board.ActualHeight * .42);
        await nextTouch.Send(nextStart, InRange | InContact | Down);
        await Task.Delay(140);
        await nextTouch.Send(nextMiddle, InRange | InContact | Update);
        await Task.Delay(90);
        await nextTouch.Send(nextEnd, InRange | InContact | Update);
        await nextTouch.Send(nextEnd, Up);
        await Task.Delay(160);
        Program.Require(captured is not null && !ReferenceEquals(captured, firstContact) &&
            !ReferenceEquals(captured.Captured, board) && board.Viewport != nextView &&
            board.Viewport.Zoom == nextView.Zoom && elements == before && !board.IsGestureActive,
            "A fresh single contact after the previous release did not pan and release without drawing or zooming.");
        Console.WriteLine($"PASS desktop {expectedDpi} DPI: consecutive distinct touch contacts panned without zooming and released capture.");

        bool FromBoard(StylusEventArgs args) => ReferenceEquals(args.OriginalSource, board) ||
            args.OriginalSource is Visual source && board.IsAncestorOf(source);
    }

    private static string SnapshotElement(Element element) =>
        System.Text.Json.JsonSerializer.Serialize(element);

    private static byte[] RasterBytes(BitmapSource image)
    {
        var stride = image.PixelWidth * 4;
        var bytes = new byte[stride * image.PixelHeight];
        image.CopyPixels(bytes, stride, 0);
        return bytes;
    }

    private static byte PixelRed(BitmapSource image, double x, double y)
    {
        var bytes = new byte[4];
        image.CopyPixels(new Int32Rect((int)Math.Round(x), (int)Math.Round(y), 1, 1), bytes, 4, 0);
        return bytes[2];
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);

    private static async Task VerifyAsync(BoardSurface board, FrameworkElement? hoverSibling, nint handle)
    {
        var messageCount = 0;
        uint lastPointerDown = 0;
        var routedDown = 0;
        var sample = "";
        var active = new List<bool>();
        HwndSource.FromHwnd(handle).AddHook(ObserveWindowMessage);
        board.ActiveGestureChanged += active.Add;
        board.AddHandler(Stylus.PreviewStylusDownEvent, new StylusDownEventHandler((_, args) =>
        {
            routedDown++;
            var packets = args.GetStylusPoints(board);
            sample = $"{args.StylusDevice.TabletDevice.Type}, {args.GetPosition(board)}, {packets.Count} packets" +
                (packets.Count == 0 ? "" : $", first ({packets[0].X}, {packets[0].Y})");
        }),
            handledEventsToo: true);
        board.LoadPage(new Page(Guid.NewGuid(), "Pointer test", 450, 355, PaperBackground.Blank), [], _ => null);
        board.ActualSize();
        board.Tool = BoardTool.Pen;
        board.Smoothing = 0;
        IReadOnlyList<Element> elements = [];
        board.ElementsChanged += (updated, _) => elements = updated;
        using var pen = new SyntheticDevice(Pen, handle);
        using var touch = new SyntheticDevice(Touch, handle, maxContacts: 2);
        var first = Position(board, handle, 250, 225);
        var middle = Position(board, handle, 300, 230);
        var last = Position(board, handle, 350, 245);
        var palm = Position(board, handle, 420, 280);
        var palmMoved = Position(board, handle, 450, 305);
        var view = board.Viewport;

        await pen.Send(first, InRange | Update);
        Program.Require(elements.Count == 0 && !board.IsGestureActive, "Pen hover drew on the board.");
        await pen.Send(first, InRange | InContact | Down | FirstButton, pressure: 140);
        Program.Require(board.IsGestureActive, $"Synthetic pen down did not start a gesture. " +
            $"Window WM_POINTERDOWN messages: {messageCount}. WPF preview stylus-down events: {routedDown} ({sample}). " +
            $"Gestures [{string.Join(", ", active)}], objects {elements.Count}, board {board.RenderSize}; {board.PenCapabilities}.");
        await pen.Send(middle, InRange | InContact | Update | FirstButton, pressure: 900);
        await touch.Send(palm, InRange | InContact | Down);
        await touch.Send(palmMoved, InRange | InContact | Update);
        await touch.Send(palmMoved, Up);
        Program.Require(board.Viewport == view && elements.Count == 0,
            "Concurrent synthetic touch moved paper or created extra ink during pen contact.");
        await pen.Send(last, InRange | InContact | Update | FirstButton, pressure: 600);
        await pen.Send(last, InRange | Up);
        await pen.Send(last, Update);
        Program.Require(elements.Count == 1 && elements[0].Ink is { HasPressure: true, Points.Length: >= 3 },
            "A synthetic stroke was duplicated, lost samples, or dropped pressure capability.");
        var raw = elements[0].Ink!.Points;
        Program.Require(raw.Max(point => point.Pressure) - raw.Min(point => point.Pressure) > 0.5f,
            "WPF pressure samples did not retain the injected variation.");
        await Task.Delay(450);
        await touch.Send(palm, InRange | InContact | Down);
        await touch.Send(palmMoved, InRange | InContact | Update);
        await touch.Send(palmMoved, Up);
        Program.Require(board.Viewport != view && elements.Count == 1,
            $"Fresh touch did not resume without adding ink after pen departure. Before {view}, after {board.Viewport}, {elements.Count} objects.");

        var pinchStart = board.Viewport;
        await PinchAsync(touch);
        var pinchEnd = board.Viewport;
        Program.Require(Math.Abs(pinchEnd.Zoom - pinchStart.Zoom * 1.5) < 0.04 &&
            Math.Abs(pinchEnd.PanX - pinchStart.PanX) > 1 && elements.Count == 1,
            $"Two-finger pinch and pan should change the camera without drawing. Before {pinchStart}, after {pinchEnd}.");

        await VerifySiblingHoverAsync(hoverSibling ?? throw new InvalidOperationException("Missing hover target."));

        board.TouchNavigation = false;
        await PinchAsync(touch);
        Program.Require(board.Viewport == pinchEnd && elements.Count == 1,
            "Touch moved paper or drew while touch navigation and finger drawing were off.");
        board.TouchNavigation = true;

        board.FingerDrawing = true;
        await touch.Send(palm, InRange | InContact | Down);
        await touch.Send(palmMoved, InRange | InContact | Update);
        await touch.Send(palmMoved, Up);
        Program.Require(elements.Count == 2 && elements[^1].Ink is { HasPressure: false },
            "Explicit finger mode did not create its own constant-width stroke.");
        Console.WriteLine("PASS Windows synthetic hover, pen pressure, single commit, touch suppression, two-finger pinch and pan, touch off, and finger mode");
        await VerifyTimingRecorderAsync();
        await VerifyNativeCaptureLossAsync();
        await VerifyNativeMouseRoutingAsync();

        async Task VerifyNativeMouseRoutingAsync()
        {
            const nuint promotedTouchSignature = 0xFF5157FF;
            const uint leftDown = 0x0002;
            const uint leftUp = 0x0004;
            var start = Position(board, handle, 240, 182);
            var end = Position(board, handle, 283, 190);
            var promoted = 0;
            var unclassified = 0;
            var nativeMouse = 0;
            board.AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler((_, args) =>
            {
                var extra = unchecked((uint)GetMessageExtraInfo());
                if (extra == promotedTouchSignature)
                {
                    promoted++;
                    if (args.StylusDevice is null)
                        unclassified++;
                }
                else if (extra == 0 && args.StylusDevice is null)
                    nativeMouse++;
            }), handledEventsToo: true);
            Program.Require(GetCursorPos(out var original), "Cannot preserve the current cursor position.");
            try
            {
                var before = elements.Count;
                await DragMouse(promotedTouchSignature);
                Program.Require(promoted == 1 && unclassified == 1 && elements.Count == before && !board.IsGestureActive,
                    $"The Windows-signed touch mouse report leaked into pen input or missed the null stylus path. Reports {promoted}, unclassified {unclassified}, objects {elements.Count - before}.");
                await DragMouse(0);
                Program.Require(nativeMouse == 1 && elements.Count == before + 1 &&
                    elements[^1].Ink is { HasPressure: false, Points.Length: >= 2 } && !board.IsGestureActive,
                    "A normal Windows mouse drag did not commit exactly one constant-width stroke.");
            }
            finally
            {
                if (GetCursorPos(out var current) && WindowFromPoint(current) == handle)
                    _ = SetCursorPos(original.X, original.Y);
            }
            Console.WriteLine("PASS native mouse reports without WPF StylusDevice ignore tablet promotion and preserve a normal mouse stroke");

            async Task DragMouse(nuint extra)
            {
                Program.Require(GetForegroundWindow() == handle && WindowFromPoint(start) == handle && WindowFromPoint(end) == handle,
                    "The bounded mouse regression needs its own foreground window.");
                Program.Require(SetCursorPos(start.X, start.Y), "Cannot target the test window with a mouse report.");
                await Task.Delay(40);
                Program.Require(GetForegroundWindow() == handle && GetCursorPos(out var position) && WindowFromPoint(position) == handle,
                    "The pointer left the test window before the mouse press.");
                mouse_event(leftDown, 0, 0, 0, extra);
                try
                {
                    await Task.Delay(40);
                    Program.Require(GetForegroundWindow() == handle && WindowFromPoint(end) == handle && SetCursorPos(end.X, end.Y),
                        "The pointer test lost its target during the mouse drag.");
                    await Task.Delay(40);
                }
                finally
                {
                    mouse_event(leftUp, 0, 0, 0, extra);
                }
                await Task.Delay(40);
            }
        }

        async Task VerifyNativeCaptureLossAsync()
        {
            var start = Position(board, handle, 250, 224);
            var move = Position(board, handle, 285, 236);
            var before = elements.Count;
            await pen.Send(start, InRange | Update);
            lastPointerDown = 0;
            await pen.Send(start, InRange | InContact | Down | FirstButton, pressure: 250);
            var pointerId = lastPointerDown;
            try
            {
                await pen.Send(move, InRange | InContact | Update | FirstButton, pressure: 730);
                Program.Require(board.IsGestureActive && pointerId != 0 && elements.Count == before,
                    "The native pen did not reach the board before the capture-loss witness.");
                NativeCaptureChecks.SendCaptureLost(handle, pointerId, handle);
                Program.Require(board.IsGestureActive && elements.Count == before,
                    "A native pen capture notification within the owner changed the stroke.");
                NativeCaptureChecks.SendCaptureLost(handle, pointerId, 0);
                Program.Require(!board.IsGestureActive && elements.Count == before + 1 &&
                    elements[^1].Ink is { HasPressure: true, Points.Length: >= 2 },
                    "The matching native capture loss did not save the routed pen's partial stroke.");
            }
            finally
            {
                await pen.Send(move, InRange | Up);
                await pen.Send(move, Update);
            }
            Program.Require(elements.Count == before + 1, "The late native pen-up duplicated the committed partial stroke.");
            Console.WriteLine("PASS real Windows pointer ID routed to the board and matching native capture loss committed partial pen ink");
        }

        async Task VerifyTimingRecorderAsync()
        {
            board.FingerDrawing = false;
            board.Viewport = view;
            board.Smoothing = 0.2;
            var before = elements.Count;
            using var recorder = new PenTimingRecorder(board, handle);
            for (int stroke = 0; stroke < 2; stroke++)
            {
                var y = 240 + stroke * 25;
                var start = Position(board, handle, 240, y);
                await pen.Send(start, InRange | Update);
                await pen.Send(start, InRange | InContact | Down | FirstButton, pressure: 175);
                for (int sampleIndex = 1; sampleIndex <= 5; sampleIndex++)
                {
                    var location = Position(board, handle, 240 + 14 * sampleIndex, y + Math.Sin(sampleIndex) * 8);
                    await pen.Send(location, InRange | InContact | Update | FirstButton, pressure: (uint)(175 + 75 * sampleIndex));
                }
                var end = Position(board, handle, 310, y + Math.Sin(5) * 8);
                await pen.Send(end, InRange | Up);
                await pen.Send(end, Update);
            }
            var report = recorder.CreateReport();
            Program.Require(elements.Count == before + 2 && report.Strokes == 2 &&
                report.RoutedMessages == 12 && report.UnmatchedMessages == 0 && report.PendingMessages == 0 &&
                report.MissingTimestamps == 0 && report.FirstContact is { Count: 2 } &&
                report.PointerToSubmit is { Count: >= 12 } &&
                report.Samples.All(sample => sample.WindowToSubmit >= 0 && sample.RoutedToSubmit >= 0),
                $"The pen recorder did not correlate both default-smoothing strokes and their submissions: " +
                $"{report.Strokes} strokes, {report.RoutedMessages} routed, {report.UnmatchedMessages} unmatched, " +
                $"{report.PendingMessages} pending, {report.PointerToSubmit?.Count ?? 0} samples.");
            Console.WriteLine($"PASS pen check correlated {report.PointerToSubmit!.Count} synthetic contact samples across {report.Strokes} strokes with WPF submissions");
        }

        async Task VerifySiblingHoverAsync(FrameworkElement sibling)
        {
            var penReports = 0;
            sibling.AddHandler(Stylus.PreviewStylusInAirMoveEvent, new StylusEventHandler((_, args) =>
            {
                if (args.StylusDevice.TabletDevice.Type == TabletDeviceType.Stylus && args.StylusDevice.InRange)
                    penReports++;
            }), handledEventsToo: true);
            var hoverStart = Position(sibling, handle, 28, 170);
            var hoverNext = Position(sibling, handle, 44, 175);
            var oneStart = Position(board, handle, 205, 190);
            var twoStart = Position(board, handle, 310, 190);
            var oneReady = Position(board, handle, 195, 195);
            var twoReady = Position(board, handle, 325, 195);
            var oneDuring = Position(board, handle, 170, 210);
            var twoDuring = Position(board, handle, 350, 210);
            var oneLeaving = Position(board, handle, 178, 217);
            var twoLeaving = Position(board, handle, 362, 217);
            var oneAfter = Position(board, handle, 185, 224);
            var twoAfter = Position(board, handle, 375, 224);
            var baseline = board.Viewport;
            await touch.SendFrame((oneStart, InRange | InContact | Down, 0), (twoStart, InRange | InContact | Down, 0));
            await touch.SendFrame((oneReady, InRange | InContact | Update, 0), (twoReady, InRange | InContact | Update, 0));
            var frozen = board.Viewport;
            Program.Require(frozen != baseline && elements.Count == 1,
                "The touch contacts did not start navigation before pen proximity.");
            await pen.Send(hoverStart, InRange | Update);
            await pen.Send(hoverNext, InRange | Update);
            Program.Require(penReports > 0, "Windows did not route the in-range pen hover to the sibling control.");
            await touch.SendFrame((oneDuring, InRange | InContact | Update, 0), (twoDuring, InRange | InContact | Update, 0));
            Program.Require(board.Viewport == frozen && elements.Count == 1,
                "An active pinch kept moving the camera while a pen hovered over a sibling control.");

            await pen.Send(hoverNext, Update);
            await touch.SendFrame((oneLeaving, InRange | InContact | Update, 0), (twoLeaving, InRange | InContact | Update, 0));
            Program.Require(board.Viewport == frozen && elements.Count == 1,
                "Interrupted contacts moved the camera immediately after pen departure.");
            await Task.Delay(450);
            await touch.SendFrame((oneAfter, InRange | InContact | Update, 0), (twoAfter, InRange | InContact | Update, 0));
            Program.Require(board.Viewport == frozen && elements.Count == 1,
                "Interrupted contacts resumed the old pinch after the pen left the sibling control.");
            await touch.SendFrame((oneAfter, Up, 0), (twoAfter, Up, 0));
            await PinchAsync(touch);
            Program.Require(board.Viewport != frozen && elements.Count == 1,
                "A fresh pinch did not work after pen departure and touch lift.");
            board.Viewport = baseline;
            Console.WriteLine("PASS sibling pen hover interrupts captured touch navigation until a fresh touch gesture");
        }

        async Task PinchAsync(SyntheticDevice device)
        {
            var oneStart = Position(board, handle, 200, 180);
            var twoStart = Position(board, handle, 320, 180);
            var oneEnd = Position(board, handle, 190, 198);
            var twoEnd = Position(board, handle, 370, 198);
            await device.SendFrame((oneStart, InRange | InContact | Down, 0), (twoStart, InRange | InContact | Down, 0));
            await device.SendFrame((oneEnd, InRange | InContact | Update, 0), (twoEnd, InRange | InContact | Update, 0));
            await device.SendFrame((oneEnd, Up, 0), (twoEnd, Up, 0));
        }

        nint ObserveWindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message == 0x0246)
            {
                messageCount++;
                lastPointerDown = unchecked((uint)(wParam.ToInt64() & 0xffff));
            }
            return 0;
        }
    }

    private static PixelPoint Position(FrameworkElement element, nint handle, double x, double y)
    {
        var screen = element.PointToScreen(new Point(x, y));
        var absolute = new PixelPoint { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) };
        Program.Require(WindowFromPoint(absolute) == handle, "The synthetic target is not over the test window.");
        return absolute;
    }

    private sealed class SyntheticDevice : IDisposable
    {
        private readonly uint _type;
        private readonly nint _handle;
        private readonly nint _targetWindow;

        public SyntheticDevice(uint type, nint targetWindow, uint maxContacts = 1)
        {
            _type = type;
            _targetWindow = targetWindow;
            _handle = CreateSyntheticPointerDevice(type, maxContacts, 3);
            if (_handle == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not create a synthetic pointer.");
        }

        public Task Send(PixelPoint point, uint flags, uint pressure = 0) => SendFrame((point, flags, pressure));

        public async Task SendFrame(params (PixelPoint Point, uint Flags, uint Pressure)[] contacts)
        {
            var desktopX = GetSystemMetrics(76);
            var desktopY = GetSystemMetrics(77);
            var frame = new PointerTypeInfo[contacts.Length];
            for (var i = 0; i < contacts.Length; i++)
            {
                var (point, flags, pressure) = contacts[i];
                Program.Require(WindowFromPoint(point) == _targetWindow,
                    "The pointer check needs an unlocked desktop where the test window is visible.");
                var virtualPoint = new PixelPoint { X = point.X - desktopX, Y = point.Y - desktopY };
                var header = new PointerInfo { Type = _type, Id = (uint)i + 1, Flags = flags, PixelLocation = virtualPoint };
                frame[i].Type = _type;
                if (_type == Pen)
                    frame[i].Pen = new PenInfo { Pointer = header, Mask = 1, Pressure = pressure };
                else
                    frame[i].Touch = new TouchInfo { Pointer = header };
            }
            if (!InjectSyntheticPointerInput(_handle, frame, (uint)frame.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Windows rejected a synthetic pointer frame with {frame.Length} contacts.");
            await Task.Delay(40);
        }

        public void Dispose() => DestroySyntheticPointerDevice(_handle);
    }

    // Win32 pointer structures as documented under "Structures (Pointer Input Messages and Notifications)".
    [StructLayout(LayoutKind.Sequential)]
    private struct PixelPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ContactRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        public uint Type;
        public uint Id;
        public uint FrameId;
        public uint Flags;
        public nint SourceDevice;
        public nint Target;
        public PixelPoint PixelLocation;
        public PixelPoint Himetric;
        public PixelPoint PixelRaw;
        public PixelPoint HimetricRaw;
        public uint Time;
        public uint HistoryCount;
        public int InputData;
        public uint KeyStates;
        public ulong PerformanceCount;
        public uint ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PenInfo
    {
        public PointerInfo Pointer;
        public uint Flags;
        public uint Mask;
        public uint Pressure;
        public uint Rotation;
        public int TiltX;
        public int TiltY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TouchInfo
    {
        public PointerInfo Pointer;
        public uint Flags;
        public uint Mask;
        public ContactRect Contact;
        public ContactRect ContactRaw;
        public uint Orientation;
        public uint Pressure;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PointerTypeInfo
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public PenInfo Pen;
        [FieldOffset(8)] public TouchInfo Touch;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateSyntheticPointerDevice(uint pointerType, uint maxCount, uint feedbackMode);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InjectSyntheticPointerInput(nint device, [In] PointerTypeInfo[] input, uint count);

    [DllImport("user32.dll")]
    private static extern void DestroySyntheticPointerDevice(nint device);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(PixelPoint point);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern nint GetMessageExtraInfo();

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PixelPoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint extra);
}
