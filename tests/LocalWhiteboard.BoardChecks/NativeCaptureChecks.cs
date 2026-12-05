using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;

namespace LocalWhiteboard.BoardChecks;

internal static class NativeCaptureChecks
{
    private const uint CaptureChangedMessage = 0x024C;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static void Run()
    {
        var board = new BoardSurface();
        var owner = new Window { Content = board, ShowActivated = false, ShowInTaskbar = false };
        var other = new Window { ShowActivated = false, ShowInTaskbar = false };
        try
        {
            var ownerHandle = new WindowInteropHelper(owner).EnsureHandle();
            var otherHandle = new WindowInteropHelper(other).EnsureHandle();
            Program.Require(ownerHandle != 0 && otherHandle != 0 && !owner.IsVisible && !other.IsVisible,
                "The native capture check needs two owned hidden HWNDs.");
            Invoke(board, "AttachOwnerPointerCapture", owner);
            board.Measure(new Size(600, 600));
            board.Arrange(new Rect(0, 0, 600, 600));
            board.LoadPage(new Page(Guid.NewGuid(), "Native capture loss", 600, 600, PaperBackground.Blank), [], _ => null);
            board.ActualSize();

            var edits = new List<IReadOnlyList<Element>>();
            board.ElementsChanged += (elements, _) => edits.Add(elements);
            var input = typeof(BoardSurface).GetNestedType("InputSource", BindingFlags.NonPublic)!;
            var pen = Enum.Parse(input, "Pen");

            var first = BeginPen(new Point(120, 120), new InkPoint(150, 134, 0.78f));
            SendCaptureLost(ownerHandle, 113, 0);
            Program.Require(board.IsGestureActive && edits.Count == 0, "An unmapped pen replay was ended by native capture loss.");

            BindPointer(first, 113);
            SendCaptureLost(otherHandle, 113, 0);
            SendCaptureLost(ownerHandle, 114, 0);
            SendCaptureLost(ownerHandle, 113, ownerHandle);
            Program.Require(board.IsGestureActive && edits.Count == 0,
                "Native capture loss ended the pen for an unrelated HWND or pointer, or capture stayed with the owner.");

            SendCaptureLost(ownerHandle, 113, 0);
            SendCaptureLost(ownerHandle, 113, 0);
            Program.Require(!board.IsGestureActive && edits is [[{ Ink.Points.Length: 2 }]] &&
                edits[0][0].Ink!.Points[^1].Pressure == 0.78f,
                "Matching capture loss did not preserve partial pressure ink in exactly one edit.");

            var second = BeginPen(new Point(240, 220), new InkPoint(265, 231, 0.58f));
            BindPointer(second, 115);
            SendCaptureLost(ownerHandle, 113, 0);
            Program.Require(board.IsGestureActive && edits.Count == 1, "A previous pointer ended the next pen gesture.");
            SendCaptureLost(ownerHandle, 115, otherHandle);
            Program.Require(!board.IsGestureActive && edits is [[var oldStroke], [var retained, var newest]] &&
                oldStroke.Id == retained.Id && newest.Id != oldStroke.Id &&
                newest.Ink?.Points.Any(point => point.X < 240) == false,
                "Capture transferred to another HWND without preserving two independent strokes.");
            Console.WriteLine("PASS owned HWND capture loss retains partial ink and ignores unknown, stale, and same-window capture changes");

            object BeginPen(Point start, InkPoint end)
            {
                var replayed = Invoke(board, "BeginGesture", start, pen, BoardTool.Pen, false, true)
                    ?? throw new InvalidOperationException("The offscreen pen gesture did not start.");
                Invoke(board, "AppendSample", replayed, new InkPoint(start.X, start.Y, 0.25f), true);
                Invoke(board, "AppendSample", replayed, end, true);
                return replayed;
            }
        }
        finally
        {
            Invoke(board, "DetachOwnerPointerCapture");
            other.Close();
            owner.Close();
        }
    }

    private static object? Invoke(BoardSurface board, string name, params object[] args) =>
        typeof(BoardSurface).GetMethod(name, Instance)!.Invoke(board, args);

    // The interactive pointer check exercises the real Down-to-StylusDown ID mapping.
    // Here the two hidden HWNDs exercise the production cleanup without desktop device input.
    private static void BindPointer(object gesture, uint pointerId) =>
        gesture.GetType().GetProperty("NativePointerId")!.SetValue(gesture, pointerId);

    internal static void SendCaptureLost(nint window, uint pointerId, nint newOwner) =>
        _ = SendMessage(window, CaptureChangedMessage, pointerId, newOwner);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nuint wParam, nint lParam);
}
