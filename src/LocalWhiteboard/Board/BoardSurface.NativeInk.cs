using System.Collections.Immutable;
using System.Windows;
using System.Windows.Input;
using System.Windows.Input.StylusPlugIns;
using LocalWhiteboard.Core;

namespace LocalWhiteboard.Board;

public sealed partial class BoardSurface
{
    private ImmutableHashSet<int> _penTablets = [];
    private bool _nativeAttached;
    private uint _nativeInkColor;
    private double _nativeInkWidth;

    private void AttachNativeVisual(InkData ink, double zoom = 1)
    {
        var width = ink.Width * zoom;
        if (_nativeAttached && _nativeInkColor == ink.Color && Math.Abs(_nativeInkWidth - width) < 0.00001)
            return;
        if (_nativeAttached)
            _inkPresenter.DetachVisuals(_nativePen.RootVisual);

        var attributes = SceneRenderer.CreateInkAttributes(ink, zoom);
        _nativePen.DrawingAttributes = attributes;
        _inkPresenter.AttachVisuals(_nativePen.RootVisual, attributes);
        _nativeAttached = true;
        _nativeInkColor = ink.Color;
        _nativeInkWidth = width;
    }

    private void RefreshNativePen(int? observedTablet = null)
    {
        if (observedTablet is int tabletId)
            _penTablets = _penTablets.Add(tabletId);
        else if (_penTablets.IsEmpty && IsLoaded)
            _penTablets = Tablet.TabletDevices.Cast<TabletDevice>()
                .Where(tablet => tablet.Type == TabletDeviceType.Stylus).Select(tablet => tablet.Id).ToImmutableHashSet();

        if (_gesture is not null)
            return; // Wet attributes and coordinates are fixed through contact.

        var width = StrokeWidth * _viewport.Zoom;
        var enabled = _page is not null && IsLoaded && IsVisible && IsEnabled && CanEdit &&
            Tool == BoardTool.Pen && Smoothing == 0 && (InkColor >> 24) == 255 && width is >= 0.071 and <= 1_000;
        if (enabled)
            AttachNativeVisual(new InkData([], InkColor, StrokeWidth, false, 0, HasPressure: true), _viewport.Zoom);
        _nativePen.Policy = new NativePenPolicy(enabled ? DrawingAreaOnView() : Rect.Empty, _penTablets, _nativeOverrideDevice);
    }

    private sealed record NativePenPolicy(Rect ClientPaper, ImmutableHashSet<int> PenTablets, int BlockedDevice);

    private sealed class BoardPenRenderer : DynamicRenderer
    {
        private volatile NativePenPolicy _policy = new(Rect.Empty, [], -1);
        private volatile int _routedDevice = -1;

        public NativePenPolicy Policy { set => _policy = value; }
        public bool KnowsTablet(int tabletId) => _policy.PenTablets.Contains(tabletId);
        public bool IsRendering(int deviceId) => _routedDevice == deviceId;

        protected override void OnStylusDown(RawStylusInput rawStylusInput)
        {
            _routedDevice = -1;
            var policy = _policy;
            if (policy.ClientPaper.IsEmpty || !policy.PenTablets.Contains(rawStylusInput.TabletDeviceId)
                || rawStylusInput.StylusDeviceId == policy.BlockedDevice)
                return;
            var points = rawStylusInput.GetStylusPoints();
            if (points.Count == 0 || !policy.ClientPaper.Contains(new Point(points[0].X, points[0].Y)))
                return;
            if (points.Description.HasProperty(StylusPointProperties.BarrelButton)
                && points[0].GetPropertyValue(StylusPointProperties.BarrelButton) != 0)
                return;

            _routedDevice = rawStylusInput.StylusDeviceId;
            base.OnStylusDown(rawStylusInput);
        }

        protected override void OnStylusUp(RawStylusInput rawStylusInput)
        {
            base.OnStylusUp(rawStylusInput);
            if (IsRendering(rawStylusInput.StylusDeviceId))
                _routedDevice = -1;
        }
    }
}
