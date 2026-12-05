using System.Collections.Immutable;
using System.Windows;
using LocalWhiteboard.Core;

namespace LocalWhiteboard.Board;

public sealed partial class BoardSurface
{
    private const double CanvasCoordinateLimit = DocumentValidation.MaxPosition;
    private const string CanvasLimitMessage = "This edit would extend beyond the supported canvas coordinates.";

    private bool IsCanvas => _page?.Layout == PageLayout.Canvas;

    private Rect DrawingAreaOnView() => IsCanvas ? new Rect(RenderSize) : PaperOnView();

    public Bounds VisibleContentBounds
    {
        get
        {
            var topLeft = ToPage(default);
            return new Bounds(topLeft.X, topLeft.Y, ActualWidth / _viewport.Zoom, ActualHeight / _viewport.Zoom);
        }
    }

    public Bounds? ContentBounds
    {
        get
        {
            Bounds? area = null;
            foreach (var element in _elements)
            {
                var bounds = DocumentGeometry.GetWorldBounds(element);
                area = area is Bounds previous ? previous.Union(bounds) : bounds;
            }
            return area;
        }
    }

    private static double ClampCanvasPan(double value, double anchor) =>
        Math.Clamp(value, Math.Max(-CanvasCoordinateLimit, anchor - CanvasCoordinateLimit),
            Math.Min(CanvasCoordinateLimit, anchor + CanvasCoordinateLimit));

    private void DrawCanvasBackground()
    {
        using var context = _paper.RenderOpen();
        SceneRenderer.DrawCanvasBackground(context, _page!.Background, VisibleContentBounds, _viewport.Zoom);
    }

    private bool IsSupportedPlacement(Element element)
    {
        if (!DocumentValidation.IsSupportedTransform(element.Transform))
            return false;
        if (!IsCanvas)
            return true;
        if (!IsCanvasPoint(new PointD(element.Bounds.X, element.Bounds.Y)) ||
            element.Bounds.Width > CanvasCoordinateLimit || element.Bounds.Height > CanvasCoordinateLimit)
            return false;
        var bounds = DocumentGeometry.GetWorldBounds(element);
        return IsCanvasPoint(new PointD(bounds.Left, bounds.Top)) && IsCanvasPoint(new PointD(bounds.Right, bounds.Bottom));
    }

    private Element RebaseCanvasTransform(Element element)
    {
        if (!IsCanvas || DocumentValidation.IsSupportedTransform(element.Transform))
            return element;

        // The old local origin may be far away, even when the translated object fits within the canvas.
        var local = new PointD(element.Bounds.X, element.Bounds.Y);
        var world = element.Transform.Apply(local);
        var transform = element.Transform with { OffsetX = world.X, OffsetY = world.Y };
        if (!DocumentValidation.IsSupportedTransform(transform))
            return element;

        var ink = element.Ink;
        if (ink is not null)
        {
            var points = ImmutableArray.CreateBuilder<InkPoint>(ink.Points.Length);
            foreach (var sample in ink.Points)
            {
                var rebased = sample with { X = sample.X - local.X, Y = sample.Y - local.Y };
                if (!IsCanvasPoint(rebased.Position))
                    return element;
                points.Add(rebased);
            }
            ink = ink with { Points = points.MoveToImmutable() };
        }

        return element with
        {
            Bounds = element.Bounds with { X = 0, Y = 0 },
            Transform = transform,
            Ink = ink
        };
    }

    private static bool IsCanvasPoint(PointD point, double margin = 0)
    {
        var limit = CanvasCoordinateLimit - margin;
        return Math.Abs(point.X) <= limit && Math.Abs(point.Y) <= limit;
    }
}
