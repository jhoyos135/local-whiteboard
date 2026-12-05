using System.Collections.Immutable;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LocalWhiteboard.Core;

namespace LocalWhiteboard.Board;

public sealed partial class BoardSurface
{
    private const int WetInkBlock = 96;
    private const double HandleHitRadius = 14;
    private static readonly long PenTouchGrace = Stopwatch.Frequency * 330 / 1000;
    private readonly HashSet<int> _penInRange = [];
    private readonly Dictionary<int, TouchDevice> _capturedTouches = [];
    private readonly Dictionary<int, Point> _touchPositions = [];
    private DispatcherTimer _pendingTimer = null!;
    private Gesture? _gesture;
    private long _penTouchGraceUntil;
    private int _nativeOverrideDevice = -1;
    private bool _releasingInput;
    private bool _touchNavigation = true;
    private bool _fingerDrawing;

    public string PenCapabilities { get; private set; } = "No pen samples received";

    private void InitializeInput()
    {
        _pendingTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _pendingTimer.Tick += (_, _) => PublishPendingStroke();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
                return;
            InterruptInput();
        };
    }

    public void CommitGesture() => EndGesture(commit: true);

    public void InterruptInput()
    {
        var penNearby = _penInRange.Count > 0 || _gesture is { Input: InputSource.Pen };
        CommitGesture();
        ClearTouch();
        _penInRange.Clear();
        _nativeOverrideDevice = -1;
        if (penNearby)
            _penTouchGraceUntil = Stopwatch.GetTimestamp() + PenTouchGrace;
        RefreshNativePen();
    }

    public void CancelGesture()
    {
        EndGesture(commit: false);
        ClearTouch();
        SelectElements([]);
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (_gesture is not null || e.ChangedButton is not (MouseButton.Left or MouseButton.Middle)
            || IsPromotedPointerMouse(e))
            return;

        var position = e.GetPosition(this);
        var tool = e.ChangedButton == MouseButton.Middle || Keyboard.IsKeyDown(Key.Space) ? BoardTool.Pan : Tool;
        if (BeginGesture(position, InputSource.Mouse, tool, e.ClickCount > 1) is Gesture gesture)
        {
            gesture.MouseButton = e.ChangedButton;
            if (!CaptureMouse())
                CommitGesture();
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_gesture is not { Input: InputSource.Mouse } gesture || IsPromotedPointerMouse(e))
            return;
        var button = gesture.MouseButton == MouseButton.Middle ? e.MiddleButton : e.LeftButton;
        if (button != MouseButtonState.Pressed)
            CommitGesture();
        else
            UpdateGesture(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_gesture is not { Input: InputSource.Mouse } gesture || gesture.MouseButton != e.ChangedButton
            || IsPromotedPointerMouse(e))
            return;
        UpdateGesture(e.GetPosition(this));
        CommitGesture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!_releasingInput && _gesture is { Input: InputSource.Mouse })
            CommitGesture();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_page is null)
            return;
        ZoomAt(e.GetPosition(this), Math.Pow(1.18, e.Delta / 120d));
        e.Handled = true;
    }

    protected override void OnStylusInRange(StylusEventArgs e)
    {
        base.OnStylusInRange(e);
        if (IsPen(e.StylusDevice))
            ObservePen(e.StylusDevice);
    }

    protected override void OnStylusInAirMove(StylusEventArgs e)
    {
        base.OnStylusInAirMove(e);
        if (IsPen(e.StylusDevice))
            ObservePen(e.StylusDevice);
    }

    protected override void OnStylusOutOfRange(StylusEventArgs e)
    {
        base.OnStylusOutOfRange(e);
        if (IsPen(e.StylusDevice))
            RecordPenDeparture(e.StylusDevice.Id);
    }

    protected override void OnStylusButtonDown(StylusButtonEventArgs e)
    {
        base.OnStylusButtonDown(e);
        if (IsPen(e.StylusDevice) && e.StylusButton.Guid == StylusPointProperties.BarrelButton.Id)
        {
            ObservePen(e.StylusDevice, overrideInk: true);
            e.Handled = true;
        }
    }

    protected override void OnStylusButtonUp(StylusButtonEventArgs e)
    {
        base.OnStylusButtonUp(e);
        if (IsPen(e.StylusDevice) && e.StylusButton.Guid == StylusPointProperties.BarrelButton.Id)
        {
            ObservePen(e.StylusDevice);
            e.Handled = true;
        }
    }

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        base.OnStylusDown(e);
        if (!IsPen(e.StylusDevice))
            return; // WPF promotes touch-tablet packets to the Touch events below.

        var device = e.StylusDevice;
        ObservePen(device);
        e.Handled = true;
        if (_gesture is not null)
            return;
        var points = e.GetStylusPoints(this);
        if (points.Count == 0)
            return;

        var packets = points.Description;
        var pressure = packets.HasProperty(StylusPointProperties.NormalPressure) &&
            ((device.TabletDevice.TabletHardwareCapabilities & TabletHardwareCapabilities.SupportsPressure) != 0
            || points.Any(packet => Math.Abs(packet.PressureFactor - 0.5f) > 0.005f));
        var tiltX = packets.HasProperty(StylusPointProperties.XTiltOrientation);
        var tiltY = packets.HasProperty(StylusPointProperties.YTiltOrientation);
        var barrel = packets.HasProperty(StylusPointProperties.BarrelButton)
            || device.StylusButtons.Cast<StylusButton>().Any(button => button.Guid == StylusPointProperties.BarrelButton.Id);
        PenCapabilities = "Pressure " + (pressure ? "available" : "unavailable") +
            ", tilt " + (tiltX || tiltY ? "available" : "unavailable") +
            ", WPF event time recorded" +
            ", barrel " + (barrel ? "reported" : "unreported") +
            ", inverted " + (device.Inverted ? "yes" : "no");

        var barrelDown = packets.HasProperty(StylusPointProperties.BarrelButton)
            && points[0].GetPropertyValue(StylusPointProperties.BarrelButton) != 0;
        var tool = device.Inverted ? BoardTool.StrokeEraser
            : barrelDown || IsBarrelPressed(device) ? BoardTool.PartialEraser
            : Keyboard.IsKeyDown(Key.Space) ? BoardTool.Pan : Tool;
        var correction = PacketOffset(points, e.GetPosition(this));
        var origin = new Point(points[0].X, points[0].Y) + correction;
        if (BeginGesture(origin, InputSource.Pen, tool, hasPressure: pressure) is not Gesture gesture)
            return;
        gesture.Pen = device;
        gesture.RetargetedPen = ReferenceEquals(e, _retargetedPenDown);
        var pointerId = _nativePenMessage is { Message: PointerDownMessage } native && native.CursorId == device.Id ? native.PointerId : 0;
        gesture.NativeInk = !gesture.RetargetedPen && tool == BoardTool.Pen && correction == default && _nativePen.IsRendering(device.Id) &&
            gesture.Ink is { Smoothing: 0 } && (gesture.Ink.Color >> 24) == 255;
        _inkPresenter.Opacity = gesture.NativeInk ? 1 : 0;
        AddPenPackets(gesture, points, e.Timestamp, correction);
        if (!ReferenceEquals(_gesture, gesture))
            return;
        gesture.NativePointerId = pointerId;
        if (_nativePenMessage is { Message: PointerDownMessage, CaptureLost: true } pending && pending.PointerId == pointerId)
        {
            InterruptInput();
            return;
        }
        if (!device.Capture(this))
            CommitGesture();
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        base.OnStylusMove(e);
        if (!IsPen(e.StylusDevice))
            return;
        e.Handled = true;
        ObservePen(e.StylusDevice);
        if (_gesture is not { Input: InputSource.Pen } gesture || gesture.Pen?.Id != e.StylusDevice.Id)
            return;
        var packets = e.GetStylusPoints(this);
        AddPenPackets(gesture, packets, e.Timestamp, PacketOffset(packets, e.GetPosition(this)));
    }

    protected override void OnStylusUp(StylusEventArgs e)
    {
        base.OnStylusUp(e);
        if (!IsPen(e.StylusDevice))
            return;
        e.Handled = true;
        _penTouchGraceUntil = Stopwatch.GetTimestamp() + PenTouchGrace;
        if (_gesture is { Input: InputSource.Pen } gesture && gesture.Pen?.Id == e.StylusDevice.Id)
        {
            var packets = e.GetStylusPoints(this);
            // Some drivers report a zero-pressure lift packet at the last contact coordinate.
            var packetCount = packets.Count;
            var correction = PacketOffset(packets, e.GetPosition(this));
            if (gesture.Kind == GestureKind.Ink && gesture.Samples.Count > 0 && packetCount > 0)
            {
                var last = packets[packets.Count - 1];
                var point = GestureToPage(gesture, new Point(last.X, last.Y) + correction);
                if (gesture.Samples[^1].Position.DistanceSquared(point) <= 0.0001)
                    packetCount--;
            }
            AddPenPackets(gesture, packets, e.Timestamp, correction, packetCount);
            CommitGesture();
        }
    }

    protected override void OnLostStylusCapture(StylusEventArgs e)
    {
        base.OnLostStylusCapture(e);
        if (!_releasingInput && _gesture is { Input: InputSource.Pen } gesture
            && gesture.Pen?.Id == e.StylusDevice?.Id)
            CommitGesture();
    }

    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);
        e.Handled = true;
        if (TouchSuppressed() || _page is null)
            return;

        var device = e.TouchDevice;
        var position = device.GetTouchPoint(this).Position;
        if (FingerDrawing)
        {
            if (_gesture is null && BeginGesture(position, InputSource.Finger, Tool) is Gesture gesture)
            {
                gesture.Finger = device;
                if (!device.Capture(this))
                    CommitGesture();
            }
        }
        else if (TouchNavigation && _gesture is null && _capturedTouches.Count < 2 && device.Capture(this))
        {
            _capturedTouches[device.Id] = device;
            _touchPositions[device.Id] = position;
        }
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);
        e.Handled = true;
        if (TouchSuppressed())
            return;
        var device = e.TouchDevice;
        var position = device.GetTouchPoint(this).Position;
        if (_gesture is { Input: InputSource.Finger } gesture && gesture.Finger?.Id == device.Id)
            UpdateGesture(position);
        else if (TouchNavigation && _gesture is null && _touchPositions.TryGetValue(device.Id, out var previous))
        {
            var oldCenter = previous;
            var newCenter = position;
            var newZoom = _viewport.Zoom;
            if (_touchPositions.Count == 2)
            {
                var other = _touchPositions.First(pair => pair.Key != device.Id).Value;
                oldCenter = Midpoint(other, previous);
                newCenter = Midpoint(other, position);
                var oldLength = (other - previous).Length;
                if (oldLength >= 8)
                    newZoom = Math.Clamp(newZoom * (other - position).Length / oldLength, MinimumZoom, MaximumZoom);
            }
            _touchPositions[device.Id] = position;
            PlaceUnder(ToPage(oldCenter), newCenter, newZoom);
        }
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        base.OnTouchUp(e);
        e.Handled = true;
        if (_gesture is { Input: InputSource.Finger } gesture && gesture.Finger?.Id == e.TouchDevice.Id)
        {
            UpdateGesture(e.GetTouchPoint(this).Position);
            CommitGesture();
        }
        RemoveTouch(e.TouchDevice);
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        base.OnLostTouchCapture(e);
        if (!_releasingInput && _gesture is { Input: InputSource.Finger } gesture
            && gesture.Finger?.Id == e.TouchDevice.Id)
            CommitGesture();
        _touchPositions.Remove(e.TouchDevice.Id);
        _capturedTouches.Remove(e.TouchDevice.Id);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var modifiers = Keyboard.Modifiers;
        var step = (modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
        switch (e.Key)
        {
            case Key.Escape:
                CancelGesture();
                break;
            case Key.Delete:
                DeleteSelection();
                break;
            case Key.F2:
            case Key.Enter:
                EditSelectedText();
                break;
            case Key.A when (modifiers & ModifierKeys.Control) != 0:
                SelectElements(_elements.Select(element => element.Id));
                break;
            case Key.Left when modifiers == ModifierKeys.Control:
                SelectAdjacentObject(forward: false);
                break;
            case Key.Right when modifiers == ModifierKeys.Control:
                SelectAdjacentObject(forward: true);
                break;
            case Key.Left when _selected.Count > 0:
                TransformSelection(ElementTransform.Translation(-step, 0));
                break;
            case Key.Right when _selected.Count > 0:
                TransformSelection(ElementTransform.Translation(step, 0));
                break;
            case Key.Up when _selected.Count > 0:
                TransformSelection(ElementTransform.Translation(0, -step));
                break;
            case Key.Down when _selected.Count > 0:
                TransformSelection(ElementTransform.Translation(0, step));
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private Gesture? BeginGesture(Point location, InputSource input, BoardTool tool, bool doubleClick = false,
        bool hasPressure = false)
    {
        if (_page is null)
            return null;
        Focus();
        var point = ToPage(location);
        var onDrawingArea = DrawingAreaOnView().Contains(location);
        var marquee = tool is BoardTool.Lasso or BoardTool.RectangleSelect;
        var direct = tool == BoardTool.Select;
        var automatic = tool == BoardTool.Pen && input == InputSource.Mouse && onDrawingArea;
        if (!onDrawingArea && tool != BoardTool.Pan && !marquee && !direct)
            return null;

        if (tool == BoardTool.Text || doubleClick && marquee)
        {
            if (onDrawingArea && CanEdit)
            {
                var target = _elements.LastOrDefault(element => element.Text is not null &&
                    DocumentGeometry.HitTest(element, point, 5 / _viewport.Zoom));
                if (tool == BoardTool.Text || target is not null)
                    RequestText(point, target);
            }
            return null;
        }

        var kind = tool switch
        {
            BoardTool.Pan => GestureKind.Pan,
            BoardTool.Pen or BoardTool.Highlighter => GestureKind.Ink,
            BoardTool.PartialEraser or BoardTool.StrokeEraser => GestureKind.Erase,
            BoardTool.Lasso => GestureKind.Lasso,
            BoardTool.RectangleSelect or BoardTool.Select => GestureKind.Rectangle,
            _ => GestureKind.Shape
        };
        var gesture = new Gesture(kind, tool, input, point, location, ToView(default), _viewport, _elements);

        var prepared = (automatic || direct) && TryPrepareSelectionTransform(gesture, allowMove: false);
        if (!prepared && (automatic || direct) && onDrawingArea)
        {
            var target = _elements.LastOrDefault(element => (direct || element.Kind != ElementKind.Ink) &&
                DocumentGeometry.HitTest(element, point, 5 / _viewport.Zoom));
            if (target is not null)
            {
                if (doubleClick && target.Text is not null)
                {
                    RequestText(point, target);
                    return null;
                }
                if (!_selected.Contains(target.Id))
                    SelectElements([target.Id]);
                if (!CanEdit || SelectedElements.All(element => element.Locked))
                    return null;
                gesture.Kind = GestureKind.Move;
                prepared = true;
            }
        }
        if (!prepared && gesture.Kind is GestureKind.Lasso or GestureKind.Rectangle)
        {
            if (!TryPrepareSelectionTransform(gesture, allowMove: true))
                gesture.Path.Add(gesture.Start);
        }
        if (!onDrawingArea && gesture.Kind is not (GestureKind.Pan or GestureKind.Rotate or GestureKind.Resize))
            return null;
        if (!CanEdit && gesture.Kind is not (GestureKind.Pan or GestureKind.Lasso or GestureKind.Rectangle))
            return null;

        if (gesture.Kind == GestureKind.Ink)
        {
            var highlighter = tool == BoardTool.Highlighter;
            gesture.Ink = new InkData([], InkColor, StrokeWidth, highlighter, Smoothing, HasPressure: hasPressure);
            gesture.StrokeId = Guid.NewGuid();
            _wetInk.Opacity = SceneRenderer.InkAlpha(gesture.Ink) / 255d;
            _pendingTimer.Start();
        }
        else if (gesture.Kind == GestureKind.Erase)
            gesture.EraserRadius = Math.Clamp(EraserSize, 1, 256) / 2;
        _gesture = gesture;
        ActiveGestureChanged?.Invoke(true);
        if (gesture.Kind == GestureKind.Ink && input != InputSource.Pen)
            AppendSample(gesture, new InkPoint(point.X, point.Y, 0.5f, Environment.TickCount64));
        else if (gesture.Kind == GestureKind.Erase)
            UpdateErase(gesture, point);
        return ReferenceEquals(_gesture, gesture) ? gesture : null;
    }

    private void RequestText(PointD point, Element? target)
    {
        if (target?.Locked == true || !CanEdit && target is not null)
            SelectElements([target.Id]);
        else if (CanEdit)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => TextRequested?.Invoke(point, target)));
    }

    private bool TryPrepareSelectionTransform(Gesture gesture, bool allowMove)
    {
        if (CanEdit && _selected.Count > 0 &&
            _elements.Any(element => _selected.Contains(element.Id) && !element.Locked) &&
            BuildSelectionOutline(_elements) is { } info && SelectionBounds is Bounds area)
        {
            gesture.TransformBounds = area;
            if (info.Rotation is { } rotation && (rotation.Position - gesture.StartInView).Length <= HandleHitRadius)
            {
                gesture.Kind = GestureKind.Rotate;
                return true;
            }
            for (var index = 0; index < info.Handles.Length; index++)
            {
                if ((info.Handles[index] - gesture.StartInView).Length > HandleHitRadius)
                    continue;
                gesture.Kind = GestureKind.Resize;
                gesture.Pivot = new PointD(index is 0 or 3 ? area.Right : area.Left,
                    index is 0 or 1 ? area.Bottom : area.Top);
                return true;
            }
            if (allowMove && (info.Bounds.Contains(gesture.StartInView) || _elements.Any(element =>
                _selected.Contains(element.Id) && DocumentGeometry.HitTest(element, gesture.Start, 8 / _viewport.Zoom))))
            {
                gesture.Kind = GestureKind.Move;
                return true;
            }
        }
        return false;
    }

    private static Vector PacketOffset(StylusPointCollection packets, Point devicePosition)
    {
        if (packets.Count == 0)
            return default;

        // WM_POINTER devices can report a digitizer-space origin that disagrees with their screen
        // location, especially on the synthetic device or across monitor boundaries. Align the
        // newest historical sample with the event position while keeping subpixel WPF samples.
        var current = packets[packets.Count - 1];
        var correction = devicePosition - new Point(current.X, current.Y);
        return correction.LengthSquared > 4 ? correction : default;
    }

    private void AddPenPackets(Gesture gesture, StylusPointCollection packets, int eventTimestamp,
        Vector correction, int? count = null)
    {
        var description = packets.Description;
        var packetCount = count ?? packets.Count;
        if (gesture.NativeInk && correction != default)
        {
            gesture.NativeInk = false;
            _inkPresenter.Opacity = 0;
        }
        for (var index = 0; index < packetCount; index++)
        {
            var packet = packets[index];
            var view = new Point(packet.X, packet.Y) + correction;
            if (OutsideClient(view))
            {
                CommitGesture();
                break;
            }
            if (gesture.Kind != GestureKind.Ink)
            {
                UpdateGesture(view);
                continue;
            }
            var point = GestureToPage(gesture, view);
            var pressure = description.HasProperty(StylusPointProperties.NormalPressure) ? packet.PressureFactor : 0.5f;
            if (gesture.Ink is { HasPressure: false } ink && Math.Abs(pressure - 0.5f) > 0.005f)
            {
                gesture.Ink = ink with { HasPressure = true };
                PenCapabilities = PenCapabilities.Replace("Pressure unavailable", "Pressure observed", StringComparison.Ordinal);
            }
            var sample = new InkPoint(point.X, point.Y, pressure, (long)(uint)eventTimestamp,
                ReadTilt(packet, description, StylusPointProperties.XTiltOrientation),
                ReadTilt(packet, description, StylusPointProperties.YTiltOrientation));
            AppendSample(gesture, sample, render: false);
            if (!ReferenceEquals(gesture, _gesture))
                break;
        }
        if (ReferenceEquals(gesture, _gesture) && gesture.Kind == GestureKind.Ink && !gesture.NativeInk)
            RenderWetInk(gesture);
    }

    private static float? ReadTilt(StylusPoint packet, StylusPointDescription description, StylusPointProperty property)
    {
        if (!description.HasProperty(property))
            return null;
        var info = description.GetPropertyInfo(property);
        var units = info.Resolution > 0 ? info.Resolution : 1;
        var value = packet.GetPropertyValue(property) / units;
        return float.IsFinite(value) && Math.Abs(value) <= 360 ? value : null;
    }

    private void UpdateGesture(Point location)
    {
        if (_gesture is not Gesture gesture)
            return;
        if (OutsideClient(location) && gesture.Kind is GestureKind.Ink or GestureKind.Erase)
        {
            CommitGesture();
            return;
        }
        var point = GestureToPage(gesture, location);
        gesture.Last = point;
        switch (gesture.Kind)
        {
            case GestureKind.Pan:
                var delta = location - gesture.StartInView;
                SetViewport(gesture.StartViewport with
                {
                    PanX = gesture.StartViewport.PanX + delta.X / gesture.StartViewport.Zoom,
                    PanY = gesture.StartViewport.PanY + delta.Y / gesture.StartViewport.Zoom
                }, notify: true);
                break;
            case GestureKind.Ink:
                AppendSample(gesture, new InkPoint(point.X, point.Y, 0.5f, Environment.TickCount64));
                break;
            case GestureKind.Erase:
                UpdateErase(gesture, point);
                break;
            case GestureKind.Lasso:
                if (gesture.Path[^1].DistanceSquared(point) >= 4 / (_viewport.Zoom * _viewport.Zoom))
                    gesture.Path.Add(point);
                DrawGestureOverlay(gesture);
                break;
            case GestureKind.Rectangle:
            case GestureKind.Shape:
                DrawGestureOverlay(gesture);
                break;
            default:
                if (gesture.Input == InputSource.Mouse && !gesture.TransformStarted &&
                    Math.Abs(location.X - gesture.StartInView.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(location.Y - gesture.StartInView.Y) < SystemParameters.MinimumVerticalDragDistance)
                    return;
                gesture.TransformStarted = true;
                UpdateTransform(gesture, point);
                break;
        }
    }

    private void AppendSample(Gesture gesture, InkPoint sample, bool render = true)
    {
        if (IsCanvas && !IsCanvasPoint(sample.Position, gesture.Ink!.Width))
        {
            CommitGesture();
            EditRejected?.Invoke(CanvasLimitMessage);
            return;
        }
        if (gesture.Samples.Count >= DocumentValidation.MaxInkPointsPerStroke)
            return;
        if (gesture.Samples.Count > 0)
        {
            var previous = gesture.Samples[^1];
            if (gesture.Input == InputSource.Pen ? previous == sample :
                previous.Position.DistanceSquared(sample.Position) < 0.0001)
                return;
        }
        gesture.Samples.Add(sample);
        if (render && !gesture.NativeInk)
            RenderWetInk(gesture);
    }

    private void RenderWetInk(Gesture gesture)
    {
        if (gesture.Ink is not InkData ink || gesture.Samples.Count == 0)
            return;
        while (gesture.Samples.Count - gesture.CompletedWetPoints > WetInkBlock + 2)
        {
            var view = gesture.PendingWetDrawing ?? new DrawingVisual();
            if (gesture.PendingWetDrawing is null)
                _wetInk.Children.Add(view);
            DrawWetBlock(view, ink, gesture.Samples, gesture.CompletedWetPoints, WetInkBlock + 2);
            gesture.CompletedWetPoints += WetInkBlock;
            gesture.PendingWetDrawing = null;
        }
        if (gesture.PendingWetDrawing is null)
        {
            gesture.PendingWetDrawing = new DrawingVisual();
            _wetInk.Children.Add(gesture.PendingWetDrawing);
        }
        DrawWetBlock(gesture.PendingWetDrawing, ink, gesture.Samples, gesture.CompletedWetPoints,
            gesture.Samples.Count - gesture.CompletedWetPoints);
    }

    private static void DrawWetBlock(DrawingVisual visual, InkData ink, List<InkPoint> points, int start, int length)
    {
        using var context = visual.RenderOpen();
        var block = points.GetRange(start, length).ToImmutableArray();
        // Apply alpha once to the complete wet stroke, including overlapping blocks.
        SceneRenderer.DrawInk(context, ink with { Points = block }, applyOpacity: false);
    }

    private void PublishPendingStroke()
    {
        if (_gesture is not { Kind: GestureKind.Ink } gesture || gesture.Samples.Count == 0
            || gesture.Samples.Count == gesture.LastPendingPointCount)
            return;
        gesture.LastPendingPointCount = gesture.Samples.Count;
        PendingStroke?.Invoke(BuildStroke(gesture));
    }

    private static Element BuildStroke(Gesture gesture)
    {
        var ink = gesture.Ink! with { Points = gesture.Samples.ToImmutableArray() };
        return new Element(gesture.StrokeId, ElementKind.Ink,
            DocumentGeometry.GetStrokeBounds(ink.Points, ink.Width), ElementTransform.Identity, Ink: ink);
    }

    private void UpdateErase(Gesture gesture, PointD point)
    {
        var previous = gesture.Path.Count == 0 ? point : gesture.Path[^1];
        if (gesture.Path.Count > 0 && previous.DistanceSquared(point) < 0.09)
            return;
        gesture.Path.Clear();
        gesture.Path.Add(point);
        var scene = new Scene(_page!.Id, gesture.Preview);
        var updated = DocumentGeometry.Erase(scene, [previous, point], gesture.EraserRadius,
            gesture.Tool == BoardTool.StrokeEraser);
        gesture.Preview = updated.Elements;
        RenderScene(gesture.Preview);
        DrawGestureOverlay(gesture);
    }

    private void UpdateTransform(Gesture gesture, PointD point)
    {
        var transform = gesture.Kind switch
        {
            GestureKind.Move => ElementTransform.Translation(point.X - gesture.Start.X, point.Y - gesture.Start.Y),
            GestureKind.Rotate => ElementTransform.Rotation(
                (Angle(point, gesture.TransformBounds.Center) - Angle(gesture.Start, gesture.TransformBounds.Center))
                * 180 / Math.PI, gesture.TransformBounds.Center),
            _ => ElementTransform.Scale(ResizeRatio(point.X, gesture.Start.X, gesture.Pivot.X),
                ResizeRatio(point.Y, gesture.Start.Y, gesture.Pivot.Y), gesture.Pivot)
        };
        var update = ComposeSelectionTransform(gesture.Original, transform);
        gesture.TransformLimited = update.IsDefault;
        if (gesture.TransformLimited)
            return;
        gesture.Preview = update;
        RenderScene(gesture.Preview);
    }

    private static double ResizeRatio(double point, double start, double pivot)
    {
        var original = start - pivot;
        return Math.Abs(original) < 0.0001 ? 1 : Math.Clamp((point - pivot) / original, 0.05, 20);
    }

    private static double Angle(PointD point, PointD center) => Math.Atan2(point.Y - center.Y, point.X - center.X);

    private void DrawGestureOverlay(Gesture gesture)
    {
        using var context = _gestureOverlay.RenderOpen();
        var pen = SceneRenderer.FrozenPen(SelectionBrush, 1.5 / _viewport.Zoom);
        switch (gesture.Kind)
        {
            case GestureKind.Erase:
                context.DrawEllipse(null, pen, AsPoint(gesture.Last), gesture.EraserRadius, gesture.EraserRadius);
                break;
            case GestureKind.Shape:
                SceneRenderer.DrawElement(context, MakeShape(gesture), _noImage, 1);
                break;
            case GestureKind.Rectangle:
                context.DrawRectangle(SelectionFill, pen, SceneRenderer.ToRect(Bounds.Between(gesture.Start, gesture.Last)));
                break;
            case GestureKind.Lasso when gesture.Path.Count > 1:
                var polygon = new StreamGeometry();
                using (var sink = polygon.Open())
                {
                    sink.BeginFigure(AsPoint(gesture.Path[0]), isFilled: true, isClosed: true);
                    sink.PolyLineTo(gesture.Path.Skip(1).Select(AsPoint).ToArray(), isStroked: true, isSmoothJoin: false);
                }
                context.DrawGeometry(SelectionFill, pen, polygon);
                break;
        }
    }

    private Element MakeShape(Gesture gesture)
    {
        var kind = gesture.Tool switch
        {
            BoardTool.Line => ElementKind.Line,
            BoardTool.Arrow => ElementKind.Arrow,
            BoardTool.Rectangle => ElementKind.Rectangle,
            _ => ElementKind.Ellipse
        };
        var bounds = Bounds.Between(gesture.Start, gesture.Last);
        var transform = ElementTransform.Identity;
        if (kind is ElementKind.Line or ElementKind.Arrow)
        {
            var x = gesture.Start.X > gesture.Last.X ? -1 : 1;
            var y = gesture.Start.Y > gesture.Last.Y ? -1 : 1;
            if (IsCanvas)
            {
                bounds = new Bounds(0, 0, bounds.Width, bounds.Height);
                transform = new ElementTransform(x, 0, 0, y, gesture.Start.X, gesture.Start.Y);
            }
            else
                transform = ElementTransform.Scale(x, y, bounds.Center);
        }
        return new Element(gesture.ShapeId, kind, bounds, transform, Shape: new ShapeData(InkColor, StrokeWidth));
    }

    private void EndGesture(bool commit)
    {
        if (_gesture is not Gesture gesture)
            return;

        _gesture = null;
        _pendingTimer.Stop();
        _wetInk.Children.Clear();
        using (_gestureOverlay.RenderOpen()) { }
        if (commit)
        {
            switch (gesture.Kind)
            {
                case GestureKind.Ink when gesture.Samples.Count > 0:
                    ApplyElements(_elements.Add(BuildStroke(gesture)), gesture.Tool == BoardTool.Highlighter ? "Highlight" : "Pen stroke");
                    break;
                case GestureKind.Erase:
                    ApplyElements(gesture.Preview, "Erase ink");
                    break;
                case GestureKind.Shape when gesture.Start.DistanceSquared(gesture.Last) > 1 / (_viewport.Zoom * _viewport.Zoom):
                    var shape = MakeShape(gesture);
                    if (!IsCanvas || IsSupportedPlacement(shape))
                        ApplyElements(_elements.Add(shape), "Draw shape");
                    else
                        EditRejected?.Invoke(CanvasLimitMessage);
                    break;
                case GestureKind.Lasso:
                case GestureKind.Rectangle:
                    FinishSelection(gesture);
                    break;
                case GestureKind.Move:
                case GestureKind.Resize:
                case GestureKind.Rotate:
                    ApplyElements(gesture.Preview, "Transform selection");
                    if (gesture.TransformLimited)
                        EditRejected?.Invoke(SelectionTransformLimit);
                    break;
            }
        }
        else
        {
            RenderScene(_elements);
            if (gesture.Kind == GestureKind.Ink && gesture.LastPendingPointCount > 0)
                StrokeAbandoned?.Invoke(gesture.StrokeId);
        }

        ReleaseGestureCapture(gesture);
        _inkPresenter.Opacity = 1;
        UpdateCamera();
        ActiveGestureChanged?.Invoke(false);
    }

    private void FinishSelection(Gesture gesture)
    {
        if (_page is null)
            return;
        var scene = new Scene(_page.Id, _elements);
        var pointSelection = gesture.Kind == GestureKind.Lasso
            ? gesture.Path.Count < 3
            : gesture.Start.DistanceSquared(gesture.Last) <= 16 / (_viewport.Zoom * _viewport.Zoom);
        if (pointSelection)
        {
            var hit = _elements.LastOrDefault(element => DocumentGeometry.HitTest(element, gesture.Start, 7 / _viewport.Zoom));
            SelectElements(hit is null ? [] : [hit.Id]);
            return;
        }
        if (gesture.Kind == GestureKind.Rectangle)
        {
            var rect = Bounds.Between(gesture.Start, gesture.Last);
            SelectElements(DocumentGeometry.Select(scene, [new PointD(rect.Left, rect.Top),
                new PointD(rect.Right, rect.Top), new PointD(rect.Right, rect.Bottom), new PointD(rect.Left, rect.Bottom)]));
        }
        else
            SelectElements(DocumentGeometry.Select(scene, gesture.Path));
    }

    private void ObservePen(StylusDevice device, bool overrideInk = false)
    {
        RecordPenProximity(device.Id);
        var reserved = overrideInk || device.Inverted || IsBarrelPressed(device) ? device.Id : -1;
        if (_nativeOverrideDevice != reserved || !_nativePen.KnowsTablet(device.TabletDevice.Id))
        {
            _nativeOverrideDevice = reserved;
            RefreshNativePen(device.TabletDevice.Id);
        }
    }

    private void RemoveTouch(TouchDevice touch)
    {
        _touchPositions.Remove(touch.Id);
        _capturedTouches.Remove(touch.Id);
        if (touch.Captured == this)
            touch.Capture(null);
    }

    private void ClearTouch()
    {
        foreach (var touch in _capturedTouches.Values.ToArray())
            RemoveTouch(touch);
        _touchPositions.Clear();
    }

    private void ReleaseGestureCapture(Gesture gesture)
    {
        _releasingInput = true;
        try
        {
            if (gesture.Pen is { IsValid: true } pen && pen.Captured == this)
                pen.Capture(null);
            if (gesture.Finger?.Captured == this)
                gesture.Finger.Capture(null);
            if (gesture.Input == InputSource.Mouse && IsMouseCaptured)
                ReleaseMouseCapture();
        }
        finally
        {
            _releasingInput = false;
        }
    }

    private bool TouchSuppressed()
    {
        if (_gesture is { Input: InputSource.Pen })
            return true;
        var now = Stopwatch.GetTimestamp();
        if (_penInRange.RemoveWhere(id => !Tablet.TabletDevices.Cast<TabletDevice>().Any(tablet =>
            tablet.StylusDevices.Cast<StylusDevice>().Any(device => device.Id == id && device.IsValid && device.InRange))) > 0)
            _penTouchGraceUntil = now + PenTouchGrace;
        return _penInRange.Count > 0 || now < _penTouchGraceUntil;
    }

    private static bool IsPen(StylusDevice? device) => device?.TabletDevice?.Type == TabletDeviceType.Stylus;
    private static bool IsBarrelPressed(StylusDevice device) => device.StylusButtons.Cast<StylusButton>().Any(button =>
        button.Guid == StylusPointProperties.BarrelButton.Id && button.StylusButtonState == StylusButtonState.Down);
    private bool OutsideClient(Point point) => !new Rect(RenderSize).Contains(point);
    private static PointD GestureToPage(Gesture gesture, Point point) => new(
        (point.X - gesture.Origin.X) / gesture.StartViewport.Zoom,
        (point.Y - gesture.Origin.Y) / gesture.StartViewport.Zoom);
    private static Point AsPoint(PointD point) => new(point.X, point.Y);
    private static Point Midpoint(Point left, Point right) => new((left.X + right.X) / 2, (left.Y + right.Y) / 2);

    private enum GestureKind { Ink, Erase, Shape, Pan, Lasso, Rectangle, Move, Resize, Rotate }
    private enum InputSource { Mouse, Pen, Finger }

    private sealed class Gesture(GestureKind kind, BoardTool tool, InputSource input, PointD start, Point startInView,
        Point origin, Viewport startViewport, ImmutableArray<Element> original)
    {
        public GestureKind Kind { get; set; } = kind;
        public BoardTool Tool { get; } = tool;
        public InputSource Input { get; } = input;
        public PointD Start { get; } = start;
        public Point StartInView { get; } = startInView;
        public Point Origin { get; } = origin;
        public Viewport StartViewport { get; } = startViewport;
        public PointD Last { get; set; } = start;
        public ImmutableArray<Element> Original { get; } = original;
        public ImmutableArray<Element> Preview { get; set; } = original;
        public TouchDevice? Finger { get; set; }
        public StylusDevice? Pen { get; set; }
        public uint NativePointerId { get; set; }
        public bool RetargetedPen { get; set; }
        public MouseButton MouseButton { get; set; }
        public InkData? Ink { get; set; }
        public List<InkPoint> Samples { get; } = [];
        public List<PointD> Path { get; } = [];
        public Guid StrokeId { get; set; }
        public Guid ShapeId { get; } = Guid.NewGuid();
        public double EraserRadius { get; set; }
        public Bounds TransformBounds { get; set; }
        public PointD Pivot { get; set; }
        public bool TransformLimited { get; set; }
        public bool TransformStarted { get; set; }
        public bool NativeInk { get; set; }
        public int CompletedWetPoints { get; set; }
        public int LastPendingPointCount { get; set; }
        public DrawingVisual? PendingWetDrawing { get; set; }
    }
}
