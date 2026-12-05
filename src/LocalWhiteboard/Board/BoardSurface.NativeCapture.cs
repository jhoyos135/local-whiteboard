using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace LocalWhiteboard.Board;

public sealed partial class BoardSurface
{
    private const uint PointerUpdateMessage = 0x0245;
    private const uint PointerDownMessage = 0x0246;
    private const uint PointerUpMessage = 0x0247;
    private const uint PointerCaptureChangedMessage = 0x024C;
    private const uint WindowDestroyedMessage = 0x0082;
    private const uint TouchPointerType = 2;
    private const uint PenPointerType = 3;
    private const uint PointerInContactWParam = 0x00040000;
    private const uint TabletMouseSignature = 0xFF515700;
    private const uint TabletMouseSignatureMask = 0xFFFFFF00;
    private static readonly nuint BoardPointerSubclassId = 1;
    private PointerSubclass? _ownerPointerSubclass;
    private nint _ownerPointerWindow;
    private NativePenMessage? _nativePenMessage;

    private readonly record struct NativePenMessage(uint Message, uint PointerId, int CursorId, bool CaptureLost = false);

    private static bool IsPromotedPointerMouse(MouseEventArgs e) => e.StylusDevice is not null ||
        // WPF can leave StylusDevice unset when Windows promotes a pen or touch report to a mouse message.
        (unchecked((uint)GetMessageExtraInfo()) & TabletMouseSignatureMask) == TabletMouseSignature;

    private void AttachOwnerPointerCapture(Window owner)
    {
        var window = new WindowInteropHelper(owner).Handle;
        if (window == 0 || window == _ownerPointerWindow)
            return;

        DetachOwnerPointerCapture();
        _ownerPointerSubclass ??= ObserveOwnerPointer;
        if (SetWindowSubclass(window, _ownerPointerSubclass, BoardPointerSubclassId, 0))
            _ownerPointerWindow = window;
    }

    private void DetachOwnerPointerCapture()
    {
        var window = _ownerPointerWindow;
        _ownerPointerWindow = 0;
        _nativePenMessage = null;
        if (window != 0 && _ownerPointerSubclass is { } callback)
            _ = RemoveWindowSubclass(window, callback, BoardPointerSubclassId);
    }

    private nint ObserveOwnerPointer(nint window, uint message, nuint wParam, nint lParam, nuint subclassId, nuint data)
    {
        if (window != _ownerPointerWindow)
            return DefSubclassProc(window, message, wParam, lParam);

        if (message == WindowDestroyedMessage)
            DetachOwnerPointerCapture();

        var pointerId = (uint)(wParam & 0xffff);
        if (NativePenForMessage(message, pointerId, wParam) is { } native)
        {
            // WPF routes these events synchronously and exposes the Windows cursor ID as StylusDevice.Id.
            // Keep the contact-specific pointer ID only while processing this message.
            var previous = _nativePenMessage;
            _nativePenMessage = native;
            try { return DefSubclassProc(window, message, wParam, lParam); }
            finally { if (_ownerPointerWindow == window) _nativePenMessage = previous; }
        }

        if (message == PointerUpMessage && TrackedNativeTouch(pointerId) is { } released)
        {
            var result = DefSubclassProc(window, message, wParam, lParam);
            // WPF can lose a promoted TouchUp although the owner received the native release.
            // Only finish the same still-tracked contact after the normal route had its chance.
            if (_ownerPointerWindow == window && ReferenceEquals(released, TrackedTouch(released.Id)))
            {
                if (_gesture is { Input: InputSource.Finger } gesture && ReferenceEquals(gesture.Finger, released))
                {
                    var screen = lParam.ToInt64();
                    var point = new Point(unchecked((short)screen), unchecked((short)(screen >> 16)));
                    UpdateGesture(PointFromScreen(point));
                    CommitGesture();
                }
                RemoveTouch(released);
            }
            return result;
        }

        if (message == PointerCaptureChangedMessage && lParam != window && pointerId != 0)
        {
            if (_nativePenMessage is { } pending && pending.PointerId == pointerId)
                _nativePenMessage = pending with { CaptureLost = true };
            if (_gesture is { Input: InputSource.Pen } gesture && gesture.NativePointerId == pointerId)
                InterruptInput();
        }

        return DefSubclassProc(window, message, wParam, lParam);
    }

    private TouchDevice? TrackedNativeTouch(uint pointerId) =>
        pointerId != 0 && GetPointerType(pointerId, out var type) && type == TouchPointerType &&
        GetPointerCursorId(pointerId, out var cursorId) ? TrackedTouch(unchecked((int)cursorId)) : null;

    private TouchDevice? TrackedTouch(int id) =>
        _gesture is { Input: InputSource.Finger, Finger: { } finger } && finger.Id == id
            ? finger : _capturedTouches.GetValueOrDefault(id);

    private NativePenMessage? NativePenForMessage(uint message, uint pointerId, nuint wParam)
    {
        if (pointerId == 0)
            return null;
        if (message == PointerDownMessage && GetPointerType(pointerId, out var type) && type == PenPointerType &&
            GetPointerCursorId(pointerId, out var cursorId))
            return new NativePenMessage(message, pointerId, unchecked((int)cursorId));
        if ((message == PointerUpMessage || message == PointerUpdateMessage && (wParam & PointerInContactWParam) != 0) &&
            _gesture is { Input: InputSource.Pen, RetargetedPen: true, Pen: { } pen } gesture &&
            gesture.NativePointerId == pointerId)
            return new NativePenMessage(message, pointerId, pen.Id);
        return null;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint PointerSubclass(nint window, uint message, nuint wParam, nint lParam, nuint subclassId, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, PointerSubclass callback, nuint subclassId, nuint data);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, PointerSubclass callback, nuint subclassId);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerType(uint pointerId, out uint type);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerCursorId(uint pointerId, out uint cursorId);

    [DllImport("user32.dll")]
    private static extern nint GetMessageExtraInfo();
}
