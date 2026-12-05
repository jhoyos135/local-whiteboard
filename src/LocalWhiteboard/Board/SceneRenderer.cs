using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Core;
using WpfInk = System.Windows.Ink;
using WpfInput = System.Windows.Input;
using WpfTextAlignment = System.Windows.TextAlignment;

namespace LocalWhiteboard.Board;

public static class SceneRenderer
{
    private static readonly ConditionalWeakTable<InkData, Geometry> InkGeometry = new();
    private static readonly Brush PaperLine = FrozenBrush(Color.FromRgb(208, 218, 228));
    private static readonly Brush PaperDot = FrozenBrush(Color.FromRgb(178, 191, 205));
    private static readonly Pen PaperRule = FrozenPen(PaperLine, 0.7);
    private static readonly FontFamily DefaultTextFamily = new("Segoe UI");
    private static readonly Lazy<Dictionary<string, FontFamily>> InstalledTextFamilies = new(() =>
        Fonts.SystemFontFamilies.GroupBy(family => family.Source, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase));

    public static void DrawPage(DrawingContext context, Page page, IEnumerable<Element> elements,
        Func<string, BitmapSource?> resolveImage, bool opaque = true, double pixelsPerDip = 1)
        => DrawCapture(context, page, elements, resolveImage, GetCaptureFrame(page, null), opaque, pixelsPerDip);

    internal static void DrawCapture(DrawingContext context, Page page, IEnumerable<Element> elements,
        Func<string, BitmapSource?> resolveImage, Rect frame, bool opaque = true, double pixelsPerDip = 1,
        double canvasScale = 1)
    {
        context.PushClip(new RectangleGeometry(frame));
        if (page.Layout == PageLayout.Canvas)
            DrawCanvasBackground(context, page.Background, new Bounds(frame.X, frame.Y, frame.Width, frame.Height), canvasScale, opaque);
        else
            DrawPaper(context, page, opaque);
        foreach (var element in elements)
        {
            if (page.Layout == PageLayout.Canvas && !ToRect(DocumentGeometry.GetWorldBounds(element)).IntersectsWith(frame))
                continue;
            DrawElement(context, element, resolveImage, pixelsPerDip);
        }
        context.Pop();
    }

    public static BitmapSource RenderBitmap(Page page, IEnumerable<Element> elements,
        Func<string, BitmapSource?> resolveImage, Rect? region = null, double dpi = 96, bool opaque = true)
    {
        var (frame, width, height) = GetRasterFrame(page, region, dpi);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new TranslateTransform(-frame.X, -frame.Y));
            var visible = elements.Where(element => element.Image is null || ImageIntersectsFrame(element, frame));
            DrawCapture(context, page, visible, resolveImage, frame, opaque, dpi / 96, dpi / 96);
        }
        var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    internal static (Rect Frame, int PixelWidth, int PixelHeight) GetRasterFrame(Page page, Rect? region, double dpi)
    {
        if (!double.IsFinite(dpi) || dpi <= 0 || dpi > 1200 || (page.Layout == PageLayout.Paper && dpi < 10))
            throw new ArgumentOutOfRangeException(nameof(dpi));
        var frame = GetCaptureFrame(page, region);
        var scale = dpi / 96;
        var width = Math.Max(1, Math.Ceiling(frame.Width * scale));
        var height = Math.Max(1, Math.Ceiling(frame.Height * scale));
        if (width > 16_000 || height > 16_000 || width * height > 50_000_000)
            throw new ArgumentException("The requested bitmap exceeds the export limit. Choose a smaller area or a lower resolution.");
        return (frame, (int)width, (int)height);
    }

    internal static Rect GetCaptureFrame(Page page, Rect? area)
    {
        if (page.Layout == PageLayout.Canvas)
        {
            if (area is not { IsEmpty: false, Width: > 0, Height: > 0 } canvas ||
                !double.IsFinite(canvas.X) || !double.IsFinite(canvas.Y) ||
                !double.IsFinite(canvas.Right) || !double.IsFinite(canvas.Bottom))
                throw new ArgumentException("Choose a finite visible area or selection to capture the canvas.", nameof(area));
            return canvas;
        }

        var paper = PageRect(page);
        if (area is Rect requested)
            paper.Intersect(requested);
        if (paper.IsEmpty || paper.Width <= 0 || paper.Height <= 0)
            throw new ArgumentException("The selected region does not intersect the paper.", nameof(area));
        return paper;
    }

    internal static double FitRasterDpi(Rect area, int maxPixelsPerSide, double preferredDpi) =>
        Math.Min(preferredDpi, 96d * (maxPixelsPerSide - 1e-8) / Math.Max(area.Width, area.Height));

    internal static Rect GetCanvasThumbnailFrame(IEnumerable<Element> elements)
    {
        var bounds = Rect.Empty;
        foreach (var element in elements)
            bounds.Union(ToRect(DocumentGeometry.GetWorldBounds(element)));
        if (bounds.IsEmpty)
            return bounds;
        var padding = Math.Max(24, Math.Max(bounds.Width, bounds.Height) / 20);
        bounds.Inflate(padding, padding);
        return bounds;
    }

    internal static bool ImageIntersectsFrame(Element element, Rect frame) =>
        ToRect(DocumentGeometry.GetWorldBounds(element)).IntersectsWith(frame);

    public static void PrepareInk(IEnumerable<Element> elements)
    {
        foreach (var element in elements)
            if (element.Ink is { } ink && !ink.Points.IsDefaultOrEmpty)
                _ = InkGeometry.GetValue(ink, CreateInkGeometry);
    }

    internal static void DrawPaper(DrawingContext context, Page page, bool opaque)
    {
        if (opaque)
            context.DrawRectangle(Brushes.White, null, PageRect(page));

        const double interval = 24;
        if (page.Background is PaperBackground.Ruled or PaperBackground.Grid)
            for (var y = interval; y < page.Height; y += interval)
                context.DrawLine(PaperRule, new Point(0, y), new Point(page.Width, y));
        if (page.Background == PaperBackground.Grid)
            for (var x = interval; x < page.Width; x += interval)
                context.DrawLine(PaperRule, new Point(x, 0), new Point(x, page.Height));
        if (page.Background == PaperBackground.Dotted)
            for (var y = interval; y < page.Height; y += interval)
                for (var x = interval; x < page.Width; x += interval)
                    context.DrawEllipse(PaperDot, null, new Point(x, y), 1.05, 1.05);
    }

    internal static void DrawCanvasBackground(DrawingContext context, PaperBackground background, Bounds visible,
        double zoom, bool opaque = true)
    {
        var area = ToRect(visible);
        if (area.Width <= 0 || area.Height <= 0)
            return;
        if (opaque)
            context.DrawRectangle(Brushes.White, null, area);
        if (background == PaperBackground.Blank)
            return;

        // Preserve the world origin while choosing a less dense grid at very small output scales.
        const double spacing = 24;
        var ratio = Math.Max(1, 6 / Math.Max(1e-12, zoom) / spacing);
        var step = spacing * Math.Pow(2, Math.Ceiling(Math.Log2(ratio)));
        var half = step / 2;
        var tile = new DrawingGroup();
        using (var drawing = tile.Open())
        {
            if (background == PaperBackground.Dotted)
                drawing.DrawEllipse(PaperDot, null, new Point(half, half), 1.05, 1.05);
            else
            {
                drawing.DrawLine(PaperRule, new Point(0, half), new Point(step, half));
                if (background == PaperBackground.Grid)
                    drawing.DrawLine(PaperRule, new Point(half, 0), new Point(half, step));
            }
        }
        tile.Freeze();
        var pattern = new DrawingBrush(tile)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, step, step),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(-half, -half, step, step),
            TileMode = TileMode.Tile,
            Stretch = Stretch.Fill
        };
        pattern.Freeze();
        context.DrawRectangle(pattern, null, area);
    }

    internal static void DrawElement(DrawingContext context, Element element, Func<string, BitmapSource?> resolveImage,
        double pixelsPerDip)
    {
        if (element.Transform != ElementTransform.Identity)
            context.PushTransform(new MatrixTransform(ToMatrix(element.Transform)));

        if (element.Ink is InkData ink)
            DrawInk(context, ink, useCachedGeometry: true);
        else if (element.Image is ImageData image)
            DrawImage(context, element.Bounds, image, resolveImage);
        else if (element.Text is TextData text)
            DrawText(context, element.Bounds, text, pixelsPerDip);
        else if (element.Shape is ShapeData shape)
            DrawShape(context, element.Kind, element.Bounds, shape);

        if (element.Transform != ElementTransform.Identity)
            context.Pop();
    }

    internal static void DrawInk(DrawingContext context, InkData ink, bool useCachedGeometry = false,
        bool applyOpacity = true)
    {
        if (ink.Points.IsDefaultOrEmpty)
            return;
        var geometry = useCachedGeometry ? InkGeometry.GetValue(ink, CreateInkGeometry) : CreateInkGeometry(ink);
        var color = FromArgb(ink.Color);
        color.A = applyOpacity ? InkAlpha(ink) : byte.MaxValue;
        context.DrawGeometry(FrozenBrush(color), null, geometry);
    }

    internal static byte InkAlpha(InkData ink)
    {
        var alpha = (byte)(ink.Color >> 24);
        return ink.Highlighter ? (byte)Math.Round(alpha * 0.32) : alpha;
    }

    internal static WpfInk.DrawingAttributes CreateInkAttributes(InkData ink, double zoom = 1) => new()
    {
        Width = Math.Clamp(ink.Width * zoom, 0.071, 1_000),
        Height = Math.Clamp(ink.Width * zoom, 0.071, 1_000),
        IgnorePressure = !ink.HasPressure || ink.Highlighter,
        StylusTip = ink.Highlighter ? WpfInk.StylusTip.Rectangle : WpfInk.StylusTip.Ellipse,
        Color = FromArgb(ink.Color),
        FitToCurve = false
    };

    private static Geometry CreateInkGeometry(InkData ink)
    {
        var smoothed = DocumentGeometry.Smooth(ink);
        var points = new WpfInput.StylusPointCollection(smoothed.Length);
        foreach (var point in smoothed)
            points.Add(new WpfInput.StylusPoint(point.X, point.Y, Math.Clamp(point.Pressure, 0f, 1f)));
        var stroke = new WpfInk.Stroke(points, CreateInkAttributes(ink));
        var geometry = stroke.GetGeometry();
        if (geometry.CanFreeze)
            geometry.Freeze();
        return geometry;
    }

    private static void DrawImage(DrawingContext context, Bounds bounds, ImageData image,
        Func<string, BitmapSource?> resolveImage)
    {
        var rect = ToRect(bounds);
        if (resolveImage(image.AssetHash) is BitmapSource bitmap)
        {
            context.PushOpacity(image.Opacity);
            context.DrawImage(bitmap, rect);
            context.Pop();
        }
        else
        {
            context.DrawRectangle(Brushes.WhiteSmoke, new Pen(Brushes.Gray, 1), rect);
            context.DrawLine(new Pen(Brushes.Gray, 1), rect.TopLeft, rect.BottomRight);
            context.DrawLine(new Pen(Brushes.Gray, 1), rect.TopRight, rect.BottomLeft);
        }
    }

    private static void DrawText(DrawingContext context, Bounds bounds, TextData text, double pixelsPerDip)
    {
        if (string.IsNullOrEmpty(text.Value) || bounds.Width <= 0 || bounds.Height <= 0)
            return;

        // Treat a stored font name as a key, never as a URI or a WPF font source.
        var family = InstalledTextFamilies.Value.GetValueOrDefault(text.FontFamily) ?? DefaultTextFamily;
        var formatted = new FormattedText(text.Value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            text.Size, FrozenBrush(FromArgb(text.Color)), pixelsPerDip)
        {
            MaxTextWidth = bounds.Width,
            MaxTextHeight = bounds.Height,
            TextAlignment = text.Alignment switch
            {
                Core.TextAlignment.Center => WpfTextAlignment.Center,
                Core.TextAlignment.Right => WpfTextAlignment.Right,
                _ => WpfTextAlignment.Left
            },
            Trimming = TextTrimming.None
        };
        context.PushClip(new RectangleGeometry(ToRect(bounds)));
        context.DrawText(formatted, new Point(bounds.X, bounds.Y));
        context.Pop();
    }

    internal static void DrawShape(DrawingContext context, ElementKind kind, Bounds bounds, ShapeData shape)
    {
        var rect = ToRect(bounds);
        var brush = FrozenBrush(FromArgb(shape.Color));
        var pen = FrozenPen(brush, shape.Width);
        switch (kind)
        {
            case ElementKind.Rectangle:
                context.DrawRectangle(null, pen, rect);
                break;
            case ElementKind.Ellipse:
                context.DrawEllipse(null, pen,
                    new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2), rect.Width / 2, rect.Height / 2);
                break;
            case ElementKind.Line:
            case ElementKind.Arrow:
                var (start, end) = DocumentGeometry.GetLineEndpoints(bounds, shape);
                context.DrawLine(pen, new Point(start.X, start.Y), new Point(end.X, end.Y));
                if (kind == ElementKind.Arrow && start.DistanceSquared(end) > 0.0001)
                {
                    var (left, right) = DocumentGeometry.GetArrowHead(start, end, shape.Width);
                    var head = new StreamGeometry();
                    using (var sink = head.Open())
                    {
                        sink.BeginFigure(new Point(end.X, end.Y), isFilled: true, isClosed: true);
                        sink.LineTo(new Point(left.X, left.Y), isStroked: false, isSmoothJoin: false);
                        sink.LineTo(new Point(right.X, right.Y), isStroked: false, isSmoothJoin: false);
                    }
                    head.Freeze();
                    context.DrawGeometry(brush, null, head);
                }
                break;
        }
    }

    internal static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    internal static Pen FrozenPen(Brush brush, double width)
    {
        var pen = new Pen(brush, width)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        if (pen.CanFreeze)
            pen.Freeze();
        return pen;
    }

    internal static Rect PageRect(Page page) => new(0, 0, page.Width, page.Height);
    internal static Rect ToRect(Bounds bounds) => new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    internal static Color FromArgb(uint color) =>
        Color.FromArgb((byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8), (byte)color);
    internal static Matrix ToMatrix(ElementTransform transform) =>
        new(transform.M11, transform.M12, transform.M21, transform.M22, transform.OffsetX, transform.OffsetY);
}
