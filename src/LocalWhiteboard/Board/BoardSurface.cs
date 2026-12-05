using System.Collections.Immutable;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Core;
using Page = LocalWhiteboard.Core.Page;

namespace LocalWhiteboard.Board;

public enum BoardTool
{
    Pen, Highlighter, PartialEraser, StrokeEraser, Lasso, RectangleSelect, Pan,
    Line, Arrow, Rectangle, Ellipse, Text, Select
}

public sealed partial class BoardSurface : FrameworkElement
{
    private const int ElementsPerVisual = 64;
    private const int MinimumCachedVisuals = 4;
    private const double CachedScale = 1.6;
    private const int MaximumSceneCachePixels = 12_000_000;
    private const double MinimumZoom = 0.10;
    private const double MaximumZoom = 8;
    private const string SelectionTransformLimit = "The selection has reached its size or position limit.";
    private static readonly Brush DesktopBrush = SceneRenderer.FrozenBrush(Color.FromRgb(230, 234, 239));
    private static readonly Brush PaperEdgeBrush = SceneRenderer.FrozenBrush(Color.FromRgb(157, 171, 188));
    private static readonly Brush SelectionBrush = SceneRenderer.FrozenBrush(Color.FromRgb(27, 84, 184));
    private static readonly Brush SelectionFill = SceneRenderer.FrozenBrush(Color.FromArgb(28, 27, 84, 184));

    private readonly VisualCollection _visuals;
    private readonly ContainerVisual _content = new();
    private readonly DrawingVisual _paper = new();
    private readonly ContainerVisual _sceneHost = new();
    private readonly ContainerVisual _wetInk = new();
    private readonly DrawingVisual _gestureOverlay = new();
    private readonly DrawingVisual _selectionOverlay = new();
    private readonly DrawingVisual _focusOverlay = new();
    private readonly InkPresenter _inkPresenter = new() { IsHitTestVisible = false };
    private readonly BoardPenRenderer _nativePen = new();
    private readonly HashSet<Guid> _selected = [];
    private readonly Func<string, BitmapSource?> _noImage = _ => null;
    private Func<string, BitmapSource?> _resolveImage;
    private ImmutableArray<Element> _elements = [];
    private Viewport _viewport = new(1, 0, 0);
    private Page? _page;
    private PageVisuals _activeVisuals = new(Guid.Empty);
    private PageVisuals? _previousVisuals;
    private Window? _ownerWindow;
    private bool _fitOnSize;
    private BoardTool _tool = BoardTool.Pen;
    private uint _inkColor = 0xff242b38;
    private double _strokeWidth = 3;
    private double _smoothing;
    private bool _canEdit = true;

    private SceneCacheLayer SceneCache => _activeVisuals.Cache;
    private ContainerVisual RecentElements => _activeVisuals.Recent;
    private List<SceneVisual> SceneVisuals => _activeVisuals.Chunks;

    public BoardSurface()
    {
        _resolveImage = _noImage;
        Focusable = true;
        ClipToBounds = true;
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);
        _content.Children.Add(_paper);
        _sceneHost.Children.Add(_activeVisuals.Root);
        _content.Children.Add(_sceneHost);
        _content.Children.Add(_wetInk);
        _content.Children.Add(_gestureOverlay);
        _visuals = new VisualCollection(this) { _content, _inkPresenter, _selectionOverlay, _focusOverlay };
        StylusPlugIns.Add(_nativePen);
        AttachNativeVisual(new InkData([], InkColor, StrokeWidth, false, 0, HasPressure: true));
        InitializeInput();
        IsKeyboardFocusWithinChanged += (_, _) => DrawKeyboardFocus();
        Loaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += SystemAppearanceChanged;
            _ownerWindow = Window.GetWindow(this);
            if (_ownerWindow is not null)
                AttachOwnerInput(_ownerWindow);
            RefreshNativePen();
        };
        Unloaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= SystemAppearanceChanged;
            InterruptInput();
            if (_ownerWindow is not null)
                DetachOwnerInput(_ownerWindow);
            _ownerWindow = null;
        };
        IsEnabledChanged += (_, _) =>
        {
            if (!IsEnabled)
                InterruptInput();
            RefreshNativePen();
        };
    }

    public event Action<IReadOnlyList<Element>, string>? ElementsChanged;
    public event Action<Element>? PendingStroke;
    public event Action<Guid>? StrokeAbandoned;
    public event Action<bool>? ActiveGestureChanged;
    public event Action<PointD, Element?>? TextRequested;
    public event Action<Viewport>? ViewportChanged;
    public event Action? SelectionChanged;
    public event Action<string>? EditRejected;

    public BoardTool Tool
    {
        get => _tool;
        set
        {
            if (_tool == value)
                return;
            CommitGesture();
            _tool = value;
            Cursor = value switch
            {
                BoardTool.Pan => Cursors.Hand,
                BoardTool.Text => Cursors.IBeam,
                BoardTool.Select => Cursors.Arrow,
                _ => Cursors.Cross
            };
            RefreshNativePen();
        }
    }

    public uint InkColor
    {
        get => _inkColor;
        set { _inkColor = value; RefreshNativePen(); }
    }

    public double StrokeWidth
    {
        get => _strokeWidth;
        set { _strokeWidth = Math.Clamp(value, 0.5, 160); RefreshNativePen(); }
    }

    public double Smoothing
    {
        get => _smoothing;
        set { _smoothing = Math.Clamp(value, 0, 1); RefreshNativePen(); }
    }

    public double EraserSize { get; set; } = 20;
    public bool TouchNavigation
    {
        get => _touchNavigation;
        set
        {
            _touchNavigation = value;
            if (!value)
                ClearTouch();
        }
    }

    public bool FingerDrawing
    {
        get => _fingerDrawing;
        set
        {
            if (_fingerDrawing == value)
                return;
            if (_gesture is { Input: InputSource.Finger })
                CommitGesture();
            ClearTouch();
            _fingerDrawing = value;
        }
    }
    public bool CanEdit
    {
        get => _canEdit;
        set
        {
            if (_canEdit == value)
                return;
            _canEdit = value;
            DrawSelection(_gesture?.Preview ?? _elements);
            RefreshNativePen();
        }
    }
    public bool IsGestureActive => _gesture is not null;
    public Page? CurrentPage => _page;
    public IReadOnlyList<Element> SelectedElements => _elements.Where(element => _selected.Contains(element.Id)).ToArray();
    public int SelectionCount => _selected.Count;
    public Bounds? SelectionBounds => GetSelectionBounds(_elements);
    public PointD VisibleCenter
    {
        get
        {
            var center = ToPage(new Point(ActualWidth / 2, ActualHeight / 2));
            return ClampToDrawingSpace(center);
        }
    }

    public Viewport Viewport
    {
        get => _viewport;
        set => SetViewport(value, notify: false);
    }

    public void LoadPage(Page page, IReadOnlyList<Element> elements, Func<string, BitmapSource?> resolveImage)
    {
        CommitGesture();
        ClearTouch();
        var previousPage = _page;
        var pageChanged = previousPage?.Id != page.Id;
        ActivatePageVisuals(page.Id);
        _page = page;
        _resolveImage = resolveImage;
        if (pageChanged)
            SelectElements([]);
        DrawPaper();
        if (IsCanvas)
            SetElements(elements);
        if (previousPage is null || pageChanged || !HasSameGeometry(previousPage, page))
        {
            _fitOnSize = page.Viewport is null && !IsCanvas;
            if (page.Viewport is Viewport viewport)
                SetViewport(viewport, notify: false);
            else if (IsCanvas)
                SetViewport(new Viewport(1, 0, 0), notify: false);
            else
                Fit(fitWidth: false, notify: false);
        }
        if (!IsCanvas)
            SetElements(elements);
        UpdateCamera();
    }

    public void ClearPage()
    {
        CommitGesture();
        ClearTouch();
        _page = null;
        _sceneHost.Children.Clear();
        _previousVisuals = null;
        _activeVisuals = new PageVisuals(Guid.Empty);
        _sceneHost.Children.Add(_activeVisuals.Root);
        _resolveImage = _noImage;
        _fitOnSize = false;
        SelectElements([]);
        SetElements([]);
        DrawPaper();
        UpdateCamera();
    }

    public void SetElements(IReadOnlyList<Element> elements, bool preserveSelection = true)
    {
        _elements = elements.ToImmutableArray();
        var previousCount = _selected.Count;
        if (preserveSelection)
        {
            if (_selected.Count > 0)
                _selected.IntersectWith(_elements.Select(element => element.Id));
        }
        else
            _selected.Clear();

        RenderScene(_elements);
        if (previousCount != _selected.Count)
            SelectionChanged?.Invoke();
    }

    public void RefreshImages() => RenderScene(_gesture?.Preview ?? _elements);

    public PointD GetPagePosition(Point position) => ClampToDrawingSpace(ToPage(position));

    public void FitPage() => Fit(fitWidth: false, notify: true);
    public void FitWidth() => Fit(fitWidth: true, notify: true);
    public void ActualSize() => SetViewport(IsCanvas ? _viewport with { Zoom = 1 } : new Viewport(1, 0, 0), notify: true);
    public void ZoomBy(double multiplier) => ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), multiplier);

    public void SelectElements(IEnumerable<Guid> ids)
    {
        var next = ids.ToHashSet();
        if (next.Count > 0)
            next.IntersectWith(_elements.Select(element => element.Id));
        if (_selected.SetEquals(next))
            return;
        _selected.Clear();
        _selected.UnionWith(next);
        DrawSelection(_elements);
        SelectionChanged?.Invoke();
    }

    private void SelectAdjacentObject(bool forward)
    {
        if (_elements.IsEmpty || _gesture is not null)
            return;
        var selectedIndex = -1;
        if (_selected.Count == 1)
            for (var index = 0; index < _elements.Length; index++)
                if (_selected.Contains(_elements[index].Id))
                {
                    selectedIndex = index;
                    break;
                }
        var next = forward ? (selectedIndex + 1) % _elements.Length
            : selectedIndex <= 0 ? _elements.Length - 1 : selectedIndex - 1;
        var element = _elements[next];
        SelectElements([element.Id]);
        var target = ClampToDrawingSpace(DocumentGeometry.GetWorldBounds(element).Center);
        if (!new Rect(RenderSize).Contains(ToView(target)))
            PlaceUnder(target, new Point(ActualWidth / 2, ActualHeight / 2), _viewport.Zoom);
    }

    public void DeleteSelection()
    {
        if (CanEdit && _selected.Count > 0)
            ApplyElements(_elements.Where(element => !_selected.Contains(element.Id) || element.Locked)
                .ToImmutableArray(), "Delete selection");
    }

    public void CloneSelection()
    {
        if (CanEdit && _selected.Count > 0)
            PasteElements(SelectedElements, GetSelectionBounds(_elements) is Bounds bounds
                ? new PointD(bounds.Center.X + 16, bounds.Center.Y + 16) : null);
    }

    public void TransformSelection(ElementTransform transform)
    {
        if (!CanEdit || _selected.Count == 0)
            return;
        var update = ComposeSelectionTransform(_elements, transform);
        if (update.IsDefault)
        {
            EditRejected?.Invoke(SelectionTransformLimit);
            return;
        }
        ApplyElements(update, "Transform selection");
    }

    public void ToggleSelectionLock()
    {
        if (!CanEdit || _selected.Count == 0)
            return;
        var shouldLock = _elements.Any(element => _selected.Contains(element.Id) && !element.Locked);
        var updated = _elements.Select(element => _selected.Contains(element.Id) && element.Locked != shouldLock
            ? element with { Locked = shouldLock } : element).ToImmutableArray();
        ApplyElements(updated, shouldLock ? "Lock selection" : "Unlock selection");
    }

    public void PasteElements(IEnumerable<Element> elements, PointD? position = null)
    {
        if (!CanEdit || _page is null)
            return;
        var originals = elements.ToImmutableArray();
        if (originals.IsEmpty)
            return;
        var target = ClampToDrawingSpace(position ?? VisibleCenter);
        var bounds = originals.Select(DocumentGeometry.GetWorldBounds).Aggregate((left, right) => left.Union(right));
        var offset = ElementTransform.Translation(target.X - bounds.Center.X, target.Y - bounds.Center.Y);
        var pasted = originals.Select(element => RebaseCanvasTransform(element with
        {
            Id = Guid.NewGuid(), Transform = element.Transform.Then(offset)
        })).ToImmutableArray();
        if (pasted.Any(element => !IsSupportedPlacement(element)))
        {
            EditRejected?.Invoke("These objects cannot be placed at that position.");
            return;
        }
        ApplyElements(_elements.AddRange(pasted), "Paste objects");
        SelectElements(pasted.Select(element => element.Id));
    }

    public void EditSelectedText()
    {
        if (CanEdit && SelectedElements is [var element] && element.Text is not null && !element.Locked)
            TextRequested?.Invoke(DocumentGeometry.GetWorldBounds(element).Center, element);
    }

    protected override int VisualChildrenCount => _visuals?.Count ?? 0;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
        _inkPresenter.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _inkPresenter.Arrange(new Rect(finalSize));
        return finalSize;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var background = SystemParameters.HighContrast ? SystemColors.ControlBrush : DesktopBrush;
        drawingContext.DrawRectangle(background, null, new Rect(RenderSize));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_fitOnSize)
            Fit(fitWidth: false, notify: false);
        UpdateCamera();
        DrawKeyboardFocus();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        CommitGesture();
        RenderScene(_elements, rebuild: true);
        UpdateCamera();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new BoardAutomationPeer(this);

    private void WindowDeactivated(object? sender, EventArgs e) => InterruptInput();

    private void SystemAppearanceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            _ = Dispatcher.InvokeAsync(() =>
            {
                InvalidateVisual();
                DrawSelection(_gesture?.Preview ?? _elements);
                DrawKeyboardFocus();
            });
    }

    private void DrawKeyboardFocus()
    {
        using var context = _focusOverlay.RenderOpen();
        var frame = new Rect(RenderSize);
        if (!IsKeyboardFocusWithin || frame.Width <= 4 || frame.Height <= 4)
            return;
        frame.Inflate(-2, -2);
        var color = SystemParameters.HighContrast ? Brushes.Black : SelectionBrush;
        context.DrawRectangle(null, SceneRenderer.FrozenPen(Brushes.White, 4), frame);
        context.DrawRectangle(null, SceneRenderer.FrozenPen(color, 2), frame);
    }

    private void ActivatePageVisuals(Guid pageId)
    {
        if (_activeVisuals.PageId == pageId)
            return;

        if (_previousVisuals is { } returning && returning.PageId == pageId)
        {
            (_activeVisuals, _previousVisuals) = (returning, _activeVisuals);
        }
        else
        {
            if (_previousVisuals is { } evicted)
                _sceneHost.Children.Remove(evicted.Root);

            _previousVisuals = _activeVisuals.PageId != Guid.Empty ? _activeVisuals : null;
            if (_previousVisuals is null)
                _sceneHost.Children.Remove(_activeVisuals.Root);
            _activeVisuals = new PageVisuals(pageId);
            _sceneHost.Children.Add(_activeVisuals.Root);
        }

        // Keep the preceding scene attached without changing its drawing, clip or cache mode.
        if (_previousVisuals is { } previous)
            previous.Root.Opacity = 0;
        _activeVisuals.Root.Opacity = 1;
    }

    private void DrawPaper()
    {
        using var context = _paper.RenderOpen();
        if (_activeVisuals.CanvasLayout != IsCanvas)
        {
            _activeVisuals.CanvasLayout = IsCanvas;
            _activeVisuals.CanvasCacheBoundsDirty = IsCanvas;
        }
        if (_page is null || IsCanvas)
        {
            _content.Clip = null;
            return;
        }
        var paper = SceneRenderer.PageRect(_page);
        var clip = new RectangleGeometry(paper);
        clip.Freeze();
        _content.Clip = clip;
        ConfigureSceneCacheBounds(paper);
        SceneRenderer.DrawPaper(context, _page, opaque: true);
        context.DrawRectangle(null, SceneRenderer.FrozenPen(PaperEdgeBrush, 1), paper);
    }

    private void RenderScene(ImmutableArray<Element> elements, bool rebuild = false)
    {
        var count = (elements.Length + ElementsPerVisual - 1) / ElementsPerVisual;
        var cachedCount = count > MinimumCachedVisuals ? count - 1 : 0;
        var prefixChanged = _activeVisuals.CanvasPrefixCount != cachedCount;
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        rebuild |= _activeVisuals.PixelsPerDip != pixelsPerDip;
        _activeVisuals.PixelsPerDip = pixelsPerDip;
        while (SceneVisuals.Count > count)
        {
            var last = SceneVisuals[^1].Drawing;
            if (RecentElements.Children.Count > 0)
                RecentElements.Children.Remove(last);
            else
                SceneCache.Drawings.Remove(last);
            SceneVisuals.RemoveAt(SceneVisuals.Count - 1);
        }

        for (var chunk = 0; chunk < count; chunk++)
        {
            var start = chunk * ElementsPerVisual;
            var length = Math.Min(ElementsPerVisual, elements.Length - start);
            if (chunk == SceneVisuals.Count)
            {
                var visual = new SceneVisual();
                SceneVisuals.Add(visual);
                RecentElements.Children.Add(visual.Drawing);
            }

            var current = SceneVisuals[chunk];
            var content = elements.AsSpan(start, length);
            if (!rebuild && current.Elements.AsSpan().SequenceEqual(content) &&
                (current.Images is null || current.Images.All(pair => ReferenceEquals(pair.Value, _resolveImage(pair.Key)))))
                continue;
            prefixChanged |= chunk < cachedCount;
            current.Elements = ImmutableArray.Create(content.ToArray());
            current.Images?.Clear();
            using var context = current.Drawing.RenderOpen();
            Func<string, BitmapSource?> resolve = ResolveRecordedImage;
            foreach (var element in content)
                SceneRenderer.DrawElement(context, element, resolve, pixelsPerDip);

            BitmapSource? ResolveRecordedImage(string hash)
            {
                var bitmap = _resolveImage(hash);
                (current.Images ??= new(StringComparer.Ordinal))[hash] = bitmap;
                return bitmap;
            }
        }

        if (IsCanvas)
        {
            _activeVisuals.CanvasPrefixCount = cachedCount;
            _activeVisuals.CanvasCacheBoundsDirty |= prefixChanged;
        }
        else
            SetScenePrefixCount(cachedCount);
        UpdateSceneCache();
        DrawSelection(elements);
    }

    private void SetScenePrefixCount(int count)
    {
        while (SceneCache.Drawings.Count > count)
        {
            var index = SceneCache.Drawings.Count - 1;
            var visual = SceneCache.Drawings[index];
            SceneCache.Drawings.RemoveAt(index);
            RecentElements.Children.Insert(0, visual);
        }
        while (SceneCache.Drawings.Count < count)
        {
            var visual = RecentElements.Children[0];
            RecentElements.Children.RemoveAt(0);
            SceneCache.Drawings.Add(visual);
        }
    }

    private void ApplyElements(ImmutableArray<Element> updated, string description)
    {
        if (_elements.AsSpan().SequenceEqual(updated.AsSpan()))
            return;
        SetElements(updated);
        ElementsChanged?.Invoke(_elements, description);
    }

    private ImmutableArray<Element> ComposeSelectionTransform(ImmutableArray<Element> elements, ElementTransform transform)
    {
        var next = elements.ToBuilder();
        for (var index = 0; index < next.Count; index++)
        {
            var element = next[index];
            if (!_selected.Contains(element.Id) || element.Locked)
                continue;
            var transformed = RebaseCanvasTransform(element with { Transform = element.Transform.Then(transform) });
            if (!IsSupportedPlacement(transformed))
                return default;
            next[index] = transformed;
        }
        return next.MoveToImmutable();
    }

    private Bounds? GetSelectionBounds(ImmutableArray<Element> elements)
    {
        if (_selected.Count == 0)
            return null;
        Bounds? area = null;
        foreach (var element in elements)
        {
            if (!_selected.Contains(element.Id))
                continue;
            var bounds = DocumentGeometry.GetWorldBounds(element);
            area = area is Bounds previous ? previous.Union(bounds) : bounds;
        }
        return area;
    }

    private void DrawSelection(ImmutableArray<Element> elements)
    {
        using var context = _selectionOverlay.RenderOpen();
        var outlines = BuildSelectionOutline(elements);
        if (outlines is null)
            return;
        var (bounds, handles, rotation) = outlines.Value;
        var highContrast = SystemParameters.HighContrast;
        var color = highContrast ? Brushes.Black : SelectionBrush;
        var pen = SceneRenderer.FrozenPen(color, 1.4);
        if (highContrast)
            context.DrawRectangle(null, SceneRenderer.FrozenPen(Brushes.White, 3.6), bounds);
        context.DrawRectangle(null, pen, bounds);
        if (!CanEdit || !elements.Any(element => _selected.Contains(element.Id) && !element.Locked))
            return;
        foreach (var point in handles)
            context.DrawRectangle(Brushes.White, pen, new Rect(point.X - 4, point.Y - 4, 8, 8));
        if (rotation is { } knob)
        {
            context.DrawLine(pen, knob.Anchor, knob.Position);
            context.DrawEllipse(Brushes.White, pen, knob.Position, 5, 5);
        }
    }

    private (Rect Bounds, Point[] Handles, (Point Position, Point Anchor)? Rotation)? BuildSelectionOutline(ImmutableArray<Element> elements)
    {
        if (GetSelectionBounds(elements) is not Bounds area)
            return null;
        var topLeft = ToView(new PointD(area.Left, area.Top));
        var bottomRight = ToView(new PointD(area.Right, area.Bottom));
        var bounds = new Rect(topLeft, bottomRight);
        bounds.Inflate(Math.Max(4, (30 - bounds.Width) / 2), Math.Max(4, (30 - bounds.Height) / 2));
        Point[] handles = [bounds.TopLeft, bounds.TopRight, bounds.BottomRight, bounds.BottomLeft];
        return (bounds, handles, ChooseRotationHandle(bounds, handles));
    }

    private (Point Position, Point Anchor)? ChooseRotationHandle(Rect bounds, Point[] handles)
    {
        const double margin = 6;
        const double offset = 24;
        if (RenderSize.Width < margin * 2 || RenderSize.Height < margin * 2)
            return null;
        var safe = new Rect(margin, margin, RenderSize.Width - margin * 2, RenderSize.Height - margin * 2);
        var visible = Rect.Intersect(bounds, safe);
        if (visible.IsEmpty)
            return null;

        var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var x = Math.Clamp(center.X, visible.Left, visible.Right);
        var y = Math.Clamp(center.Y, visible.Top, visible.Bottom);
        var top = new Point(x, bounds.Top);
        var bottom = new Point(x, bounds.Bottom);
        var left = new Point(bounds.Left, y);
        var right = new Point(bounds.Right, y);
        return TryPlace(top, 0, -offset) ?? TryPlace(bottom, 0, offset) ??
            TryPlace(right, offset, 0) ?? TryPlace(left, -offset, 0) ??
            TryPlace(top, 0, offset) ?? TryPlace(bottom, 0, -offset) ??
            TryPlace(right, -offset, 0) ?? TryPlace(left, offset, 0) ??
            TryPlace(new Point(x, visible.Top), 0, Math.Min(offset, visible.Height / 2)) ??
            TryPlace(new Point(visible.Left, y), Math.Min(offset, visible.Width / 2), 0);

        (Point Position, Point Anchor)? TryPlace(Point anchor, double dx, double dy)
        {
            var position = anchor + new Vector(dx, dy);
            if (!safe.Contains(position) || (position - center).LengthSquared < HandleHitRadius * HandleHitRadius)
                return null;
            foreach (var handle in handles)
                if ((position - handle).LengthSquared < 4 * HandleHitRadius * HandleHitRadius)
                    return null;
            return (position, anchor);
        }
    }

    private void Fit(bool fitWidth, bool notify)
    {
        if (_page is null || ActualWidth <= 0 || ActualHeight <= 0)
            return;
        _fitOnSize = false;
        var area = IsCanvas ? ContentBounds : new Bounds(0, 0, _page.Width, _page.Height);
        if (area is not { } bounds)
        {
            SetViewport(new Viewport(1, 0, 0), notify);
            return;
        }
        var widthZoom = Math.Max(1, ActualWidth - 48) / Math.Max(1, bounds.Width);
        var heightZoom = Math.Max(1, ActualHeight - 48) / Math.Max(1, bounds.Height);
        SetViewport(new Viewport(fitWidth ? widthZoom : Math.Min(widthZoom, heightZoom),
            _page.Width / 2 - bounds.Center.X, _page.Height / 2 - bounds.Center.Y), notify);
    }

    private void SetViewport(Viewport proposed, bool notify)
    {
        if (_gesture is { Kind: not GestureKind.Pan } || !double.IsFinite(proposed.Zoom)
            || !double.IsFinite(proposed.PanX) || !double.IsFinite(proposed.PanY))
            return;

        var viewport = ConstrainViewport(_page, proposed);
        if (_viewport == viewport)
            return;
        _viewport = viewport;
        UpdateCamera();
        if (notify)
            ViewportChanged?.Invoke(viewport);
    }

    internal Viewport ConstrainViewport(Page? page, Viewport proposed)
    {
        var zoom = Math.Clamp(proposed.Zoom, MinimumZoom, MaximumZoom);
        if (page is null)
            return new Viewport(zoom, 0, 0);
        if (page.Layout == PageLayout.Canvas)
            return new Viewport(zoom, ClampCanvasPan(proposed.PanX, page.Width / 2), ClampCanvasPan(proposed.PanY, page.Height / 2));
        return new Viewport(zoom, ClampPan(proposed.PanX, page.Width, ActualWidth, zoom),
            ClampPan(proposed.PanY, page.Height, ActualHeight, zoom));
    }

    internal static bool HasSameGeometry(Page left, Page right) =>
        left.Layout == right.Layout && left.Width == right.Width && left.Height == right.Height;

    private static double ClampPan(double pan, double pageSpan, double clientSpan, double zoom)
    {
        var limit = Math.Max(0, (pageSpan + Math.Max(0, clientSpan - 64) / zoom) / 2);
        return Math.Clamp(pan, -limit, limit);
    }

    private void ZoomAt(Point center, double multiplier)
    {
        if (_page is null || _gesture is not null)
            return;
        var pagePoint = ToPage(center);
        var zoom = Math.Clamp(_viewport.Zoom * multiplier, MinimumZoom, MaximumZoom);
        PlaceUnder(pagePoint, center, zoom);
    }

    private void PlaceUnder(PointD pagePoint, Point center, double zoom)
    {
        if (_page is null)
            return;
        SetViewport(new Viewport(zoom, (center.X - ActualWidth / 2) / zoom + _page.Width / 2 - pagePoint.X,
            (center.Y - ActualHeight / 2) / zoom + _page.Height / 2 - pagePoint.Y), notify: true);
    }

    private Rect PaperOnView()
    {
        if (_page is null || IsCanvas)
            return Rect.Empty;
        var corner = ToView(default);
        return new Rect(corner.X, corner.Y, _page.Width * _viewport.Zoom, _page.Height * _viewport.Zoom);
    }

    private PointD ToPage(Point point)
    {
        var topLeft = ToView(default);
        return new PointD((point.X - topLeft.X) / _viewport.Zoom, (point.Y - topLeft.Y) / _viewport.Zoom);
    }

    private Point ToView(PointD point)
    {
        var origin = _gesture is { Kind: not GestureKind.Pan } gesture ? gesture.Origin : new Point(
            ActualWidth / 2 + (-(_page?.Width ?? 0) / 2 + _viewport.PanX) * _viewport.Zoom,
            ActualHeight / 2 + (-(_page?.Height ?? 0) / 2 + _viewport.PanY) * _viewport.Zoom);
        return new Point(origin.X + point.X * _viewport.Zoom, origin.Y + point.Y * _viewport.Zoom);
    }

    private PointD ClampToDrawingSpace(PointD point) => _page is null ? point : IsCanvas
        ? new PointD(Math.Clamp(point.X, -CanvasCoordinateLimit, CanvasCoordinateLimit),
            Math.Clamp(point.Y, -CanvasCoordinateLimit, CanvasCoordinateLimit))
        : new PointD(Math.Clamp(point.X, 0, _page.Width), Math.Clamp(point.Y, 0, _page.Height));

    private void UpdateCamera()
    {
        var origin = ToView(default);
        _content.Transform = new MatrixTransform(_viewport.Zoom, 0, 0, _viewport.Zoom, origin.X, origin.Y);
        if (IsCanvas)
            DrawCanvasBackground();
        var paper = DrawingAreaOnView();
        _inkPresenter.Clip = paper.IsEmpty ? null : new RectangleGeometry(paper);
        UpdateSceneCache();
        DrawSelection(_gesture?.Preview ?? _elements);
        RefreshNativePen();
    }

    private void UpdateSceneCache()
    {
        if (IsCanvas && _activeVisuals.CanvasCacheBoundsDirty)
            UpdateCanvasCacheBounds();
        // Keep the current tail and wet ink independent so appending a stroke usually reuses
        // the expensive retained scene. At close zoom, keep vectors for full-resolution detail.
        var bounds = _activeVisuals.CacheBounds;
        var useCache = _page is not null && SceneCache.Drawings.Count > 0 && _viewport.Zoom <= CachedScale &&
            !bounds.IsEmpty && (IsCanvas || FitsSceneCache(bounds.Size));
        if (useCache && SceneCache.CacheMode is null)
            SceneCache.CacheMode = new BitmapCache(CachedScale);
        else if (!useCache && SceneCache.CacheMode is not null)
            SceneCache.CacheMode = null;
    }

    private void UpdateCanvasCacheBounds()
    {
        if (_gesture is { Kind: GestureKind.Move or GestureKind.Resize or GestureKind.Rotate or GestureKind.Erase })
        {
            // A preview may extend beyond the old layout. Move it to the same uncached container
            // as the tail once, then leave that layout in place until commit or cancellation.
            SetScenePrefixCount(0);
            ConfigureSceneCacheBounds(Rect.Empty);
            return;
        }

        _activeVisuals.CanvasCacheBoundsDirty = false;
        var bounds = Rect.Empty;
        for (var index = 0; index < _activeVisuals.CanvasPrefixCount; index++)
            bounds.Union(SceneVisuals[index].Drawing.ContentBounds);
        if (!bounds.IsEmpty)
        {
            // Snap the origin and leave a margin for filtering at the cache edge.
            var origin = new Point(Math.Floor(bounds.Left) - 2, Math.Floor(bounds.Top) - 2);
            bounds = new Rect(origin, new Point(Math.Ceiling(bounds.Right) + 2, Math.Ceiling(bounds.Bottom) + 2));
            if (!FitsSceneCache(bounds.Size))
                bounds = Rect.Empty;
        }
        ConfigureSceneCacheBounds(bounds);
        SetScenePrefixCount(bounds.IsEmpty ? 0 : _activeVisuals.CanvasPrefixCount);
    }

    private void ConfigureSceneCacheBounds(Rect bounds)
    {
        if (_activeVisuals.CacheBounds == bounds)
            return;
        _activeVisuals.CacheBounds = bounds;
        var origin = bounds.IsEmpty ? new Point() : bounds.Location;
        _activeVisuals.CachePlacement.Transform = origin == new Point() ? Transform.Identity :
            new TranslateTransform(origin.X, origin.Y);
        SceneCache.SetOrigin(origin);
        if (bounds.IsEmpty)
        {
            SceneCache.Clip = null;
            return;
        }

        var local = new Rect(bounds.Size);
        var clip = new RectangleGeometry(local);
        clip.Freeze();
        SceneCache.Clip = clip;
        SceneCache.Measure(local.Size);
        SceneCache.Arrange(local);
    }

    private bool FitsSceneCache(Size size)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var width = Math.Ceiling(size.Width * CachedScale * dpi.DpiScaleX);
        var height = Math.Ceiling(size.Height * CachedScale * dpi.DpiScaleY);
        var maxSide = RenderCapability.Tier == 0 ? 2048 : 4096;
        return width <= maxSide && height <= maxSide && width * height <= MaximumSceneCachePixels;
    }

    private sealed class PageVisuals
    {
        public PageVisuals(Guid pageId)
        {
            PageId = pageId;
            CachePlacement.Children.Add(Cache);
            Root.Children.Add(CachePlacement);
            Root.Children.Add(Recent);
        }

        public Guid PageId { get; }
        public ContainerVisual Root { get; } = new();
        public ContainerVisual CachePlacement { get; } = new();
        public SceneCacheLayer Cache { get; } = new();
        public ContainerVisual Recent { get; } = new();
        public List<SceneVisual> Chunks { get; } = [];
        public Rect CacheBounds { get; set; } = Rect.Empty;
        public bool CanvasLayout { get; set; }
        public int CanvasPrefixCount { get; set; }
        public bool CanvasCacheBoundsDirty { get; set; }
        public double PixelsPerDip { get; set; }
    }

    private sealed class SceneVisual
    {
        public DrawingVisual Drawing { get; } = new();
        public ImmutableArray<Element> Elements { get; set; } = [];
        public Dictionary<string, BitmapSource?>? Images { get; set; }
    }

    private sealed class SceneCacheLayer : FrameworkElement
    {
        private readonly ContainerVisual _local = new();

        public SceneCacheLayer()
        {
            AddVisualChild(_local);
            IsHitTestVisible = false;
        }

        public VisualCollection Drawings => _local.Children;
        public void SetOrigin(Point origin) => _local.Transform = origin == new Point() ? Transform.Identity :
            new TranslateTransform(-origin.X, -origin.Y);
        protected override int VisualChildrenCount => _local is null ? 0 : 1;
        protected override Visual GetVisualChild(int index) => index == 0 ? _local : throw new ArgumentOutOfRangeException(nameof(index));
    }

    private sealed class BoardAutomationPeer(BoardSurface owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(BoardSurface);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override string GetNameCore()
        {
            var name = base.GetNameCore();
            return string.IsNullOrWhiteSpace(name) ? "Writing surface" : name;
        }
        protected override string GetHelpTextCore()
        {
            var text = base.GetHelpTextCore();
            return string.IsNullOrWhiteSpace(text)
                ? "Use the toolbar to draw or insert objects. Arrow keys move selected objects."
                : text;
        }
    }
}
