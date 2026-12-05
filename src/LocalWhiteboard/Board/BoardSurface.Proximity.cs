using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace LocalWhiteboard.Board;

public sealed partial class BoardSurface
{
    private StylusDownEventArgs? _retargetedPenDown;

    private void AttachOwnerInput(Window window)
    {
        AttachOwnerPointerCapture(window);
        window.Deactivated += WindowDeactivated;
        window.AddHandler(Stylus.PreviewStylusInRangeEvent, new StylusEventHandler(OwnerPenProximity), handledEventsToo: true);
        window.AddHandler(Stylus.PreviewStylusInAirMoveEvent, new StylusEventHandler(OwnerPenProximity), handledEventsToo: true);
        window.AddHandler(Stylus.PreviewStylusDownEvent, new StylusDownEventHandler(OwnerPenContact), handledEventsToo: true);
        window.AddHandler(Stylus.PreviewStylusMoveEvent, new StylusEventHandler(OwnerPenContact), handledEventsToo: true);
        window.AddHandler(Stylus.PreviewStylusUpEvent, new StylusEventHandler(OwnerPenContact), handledEventsToo: true);
        window.AddHandler(Stylus.PreviewStylusOutOfRangeEvent, new StylusEventHandler(OwnerPenDeparture), handledEventsToo: true);
    }

    private void DetachOwnerInput(Window window)
    {
        DetachOwnerPointerCapture();
        window.Deactivated -= WindowDeactivated;
        window.RemoveHandler(Stylus.PreviewStylusInRangeEvent, new StylusEventHandler(OwnerPenProximity));
        window.RemoveHandler(Stylus.PreviewStylusInAirMoveEvent, new StylusEventHandler(OwnerPenProximity));
        window.RemoveHandler(Stylus.PreviewStylusDownEvent, new StylusDownEventHandler(OwnerPenContact));
        window.RemoveHandler(Stylus.PreviewStylusMoveEvent, new StylusEventHandler(OwnerPenContact));
        window.RemoveHandler(Stylus.PreviewStylusUpEvent, new StylusEventHandler(OwnerPenContact));
        window.RemoveHandler(Stylus.PreviewStylusOutOfRangeEvent, new StylusEventHandler(OwnerPenDeparture));
    }

    // Pen input on a sibling control can overlap touch captured by the board.
    private void OwnerPenProximity(object sender, StylusEventArgs e)
    {
        if (IsVisible && IsEnabled && IsPen(e.StylusDevice))
            RecordPenProximity(e.StylusDevice.Id);
    }

    private void OwnerPenContact(object sender, StylusEventArgs e)
    {
        var device = e.StylusDevice;
        if (!IsVisible || !IsEnabled || !IsPen(device))
            return;
        if (e.RoutedEvent != Stylus.PreviewStylusUpEvent)
            RecordPenProximity(device.Id);
        if (e.Handled || IsBoardSource(e.OriginalSource) ||
            _nativePenMessage is not { CaptureLost: false } native || native.CursorId != device.Id)
            return;

        if (e.RoutedEvent == Stylus.PreviewStylusDownEvent && native.Message == PointerDownMessage)
        {
            // On scaled displays WPF can route pen input to a sibling despite reporting the
            // correct position. Verify the actual WPF hit and leave unrelated capture alone.
            var window = (Window)sender;
            if ((device.Captured is { } captured && captured != this) ||
                !IsBoardSource(window.InputHitTest(e.GetPosition(window))))
                return;
            var retargeted = new StylusDownEventArgs(device, e.Timestamp) { RoutedEvent = Stylus.StylusDownEvent };
            var previous = _retargetedPenDown;
            _retargetedPenDown = retargeted;
            e.Handled = true;
            try { RaiseEvent(retargeted); }
            finally { _retargetedPenDown = previous; }
            return;
        }

        if (_gesture is not { Input: InputSource.Pen, RetargetedPen: true } gesture ||
            gesture.NativePointerId != native.PointerId || (device.Captured is { } target && target != this))
            return;

        // Windows keeps this contact captured to the owner HWND even if WPF has dropped its
        // element capture. Preserve the gesture until the matched pen lifts or loses native capture.
        var routedEvent = native.Message == PointerUpMessage && e.RoutedEvent == Stylus.PreviewStylusUpEvent
            ? Stylus.StylusUpEvent
            : native.Message == PointerUpdateMessage && e.RoutedEvent == Stylus.PreviewStylusMoveEvent && !e.InAir
                ? Stylus.StylusMoveEvent : null;
        if (routedEvent is not null)
        {
            // The WPF pointer backend assumes a handled PreviewStylusUp belongs to a touch
            // device, then dereferences its missing touch state for pen input.
            if (routedEvent != Stylus.StylusUpEvent)
                e.Handled = true;
            RaiseEvent(new StylusEventArgs(device, e.Timestamp) { RoutedEvent = routedEvent });
        }
    }

    private bool IsBoardSource(object? source) => ReferenceEquals(source, this) || source is Visual visual && IsAncestorOf(visual);

    private void OwnerPenDeparture(object sender, StylusEventArgs e)
    {
        if (IsPen(e.StylusDevice))
            RecordPenDeparture(e.StylusDevice.Id);
    }

    private void RecordPenProximity(int deviceId)
    {
        if (!_penInRange.Add(deviceId))
            return;
        if (_gesture is { Input: InputSource.Finger })
            CommitGesture();
        ClearTouch();
    }

    private void RecordPenDeparture(int deviceId)
    {
        var endsGesture = _gesture?.Pen?.Id == deviceId;
        if (_penInRange.Remove(deviceId) || endsGesture)
            _penTouchGraceUntil = Stopwatch.GetTimestamp() + PenTouchGrace;
        if (endsGesture)
            CommitGesture();
    }
}
