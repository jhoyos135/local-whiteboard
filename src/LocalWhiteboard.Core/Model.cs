using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace LocalWhiteboard.Core;

public enum PaperBackground { Blank, Ruled, Grid, Dotted }
public enum PaperSize { Letter, A4 }
public enum PageLayout { Paper, Canvas }
public enum ElementKind { Ink, Image, Text, Line, Arrow, Rectangle, Ellipse }
public enum TextAlignment { Left, Center, Right }

public sealed record Notebook(Guid Id, string Title, DateTimeOffset ModifiedUtc, long Revision,
    Guid? LastPageId, ImmutableArray<Page> Pages, DateTimeOffset? DeletedAt = null)
{
    public static Notebook Create(string title)
    {
        var page = Page.Create("Page 1");
        return new Notebook(Guid.NewGuid(), title, DateTimeOffset.UtcNow, 0, page.Id, [page]);
    }
}

public sealed record Page(Guid Id, string Title, double Width, double Height,
    PaperBackground Background, DateTimeOffset? DeletedAt = null, Viewport? Viewport = null,
    PageLayout Layout = PageLayout.Paper)
{
    public static Page Create(string title, PaperSize size = PaperSize.Letter,
        bool landscape = false, PaperBackground background = PaperBackground.Blank)
    {
        (double width, double height) = size switch
        {
            PaperSize.Letter => (8.5 * 96, 11 * 96),
            PaperSize.A4 => (210 * 96 / 25.4, 297 * 96 / 25.4),
            _ => throw new ArgumentOutOfRangeException(nameof(size))
        };
        return new Page(Guid.NewGuid(), title, landscape ? height : width,
            landscape ? width : height, background);
    }

    public static Page CreateCanvas(string title, PaperBackground background = PaperBackground.Blank) =>
        Create(title, background: background) with { Layout = PageLayout.Canvas };
}

public sealed record Viewport(double Zoom, double PanX, double PanY);

public sealed record Scene(Guid PageId, ImmutableArray<Element> Elements)
{
    public static Scene Empty(Guid pageId) => new(pageId, []);
}

public sealed record Element(Guid Id, ElementKind Kind, Bounds Bounds, ElementTransform Transform,
    bool Locked = false, InkData? Ink = null, ImageData? Image = null, TextData? Text = null,
    ShapeData? Shape = null);

public sealed record Asset(string Hash, string MimeType, int Width, int Height, byte[] Bytes)
{
    public static Asset Create(string mimeType, int width, int height, byte[] bytes)
    {
        var asset = new Asset(Convert.ToHexStringLower(SHA256.HashData(bytes)), mimeType, width, height, bytes);
        DocumentValidation.ValidateAsset(asset);
        return asset;
    }
}

public readonly record struct PointD(double X, double Y)
{
    public static PointD Lerp(PointD from, PointD to, double t) =>
        new(from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t);

    public double DistanceSquared(PointD other) =>
        (X - other.X) * (X - other.X) + (Y - other.Y) * (Y - other.Y);
}

public readonly record struct Bounds(double X, double Y, double Width, double Height)
{
    [JsonIgnore] public double Left => X;
    [JsonIgnore] public double Top => Y;
    [JsonIgnore] public double Right => X + Width;
    [JsonIgnore] public double Bottom => Y + Height;
    [JsonIgnore] public PointD Center => new(X + Width / 2, Y + Height / 2);

    public static Bounds Between(PointD first, PointD second) =>
        new(Math.Min(first.X, second.X), Math.Min(first.Y, second.Y),
            Math.Abs(first.X - second.X), Math.Abs(first.Y - second.Y));

    public Bounds Inflate(double by) => new(X - by, Y - by, Width + 2 * by, Height + 2 * by);

    public Bounds Union(Bounds other)
    {
        var left = Math.Min(Left, other.Left);
        var top = Math.Min(Top, other.Top);
        return new Bounds(left, top, Math.Max(Right, other.Right) - left, Math.Max(Bottom, other.Bottom) - top);
    }

    public bool Contains(PointD point) =>
        point.X >= Left && point.X <= Right && point.Y >= Top && point.Y <= Bottom;

    public bool Intersects(Bounds other) =>
        Left <= other.Right && Right >= other.Left && Top <= other.Bottom && Bottom >= other.Top;
}

// Row-vector affine layout matches WPF Matrix. Then(next) applies this transform before next.
public readonly record struct ElementTransform(double M11, double M12, double M21, double M22,
    double OffsetX, double OffsetY)
{
    public static ElementTransform Identity { get; } = new(1, 0, 0, 1, 0, 0);

    public PointD Apply(PointD point) =>
        new(point.X * M11 + point.Y * M21 + OffsetX, point.X * M12 + point.Y * M22 + OffsetY);

    public ElementTransform Then(ElementTransform next)
    {
        var offset = next.Apply(new PointD(OffsetX, OffsetY));
        return new ElementTransform(M11 * next.M11 + M12 * next.M21, M11 * next.M12 + M12 * next.M22,
            M21 * next.M11 + M22 * next.M21, M21 * next.M12 + M22 * next.M22, offset.X, offset.Y);
    }

    public bool TryInvert(out ElementTransform inverse)
    {
        var determinant = M11 * M22 - M12 * M21;
        if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-10)
        {
            inverse = default;
            return false;
        }

        var a = M22 / determinant;
        var b = -M12 / determinant;
        var c = -M21 / determinant;
        var d = M11 / determinant;
        inverse = new ElementTransform(a, b, c, d, -OffsetX * a - OffsetY * c, -OffsetX * b - OffsetY * d);
        return true;
    }

    public static ElementTransform Translation(double x, double y) => new(1, 0, 0, 1, x, y);

    public static ElementTransform Scale(double x, double y, PointD origin) =>
        new(x, 0, 0, y, origin.X * (1 - x), origin.Y * (1 - y));

    public static ElementTransform Rotation(double degrees, PointD origin)
    {
        var angle = degrees * Math.PI / 180;
        var sine = Math.Sin(angle);
        var cosine = Math.Cos(angle);
        return new ElementTransform(cosine, sine, -sine, cosine,
            origin.X * (1 - cosine) + origin.Y * sine, origin.Y * (1 - cosine) - origin.X * sine);
    }
}

public readonly record struct InkPoint(double X, double Y, float Pressure, long? Timestamp = null,
    float? TiltX = null, float? TiltY = null)
{
    [JsonIgnore] public PointD Position => new(X, Y);
}

public sealed record InkData(ImmutableArray<InkPoint> Points, uint Color, double Width, bool Highlighter,
    double Smoothing, int BrushVersion = 1, bool HasPressure = false);

public sealed record ImageData(string AssetHash, double Opacity = 1);
public sealed record TextData(string Value, double Size, uint Color, TextAlignment Alignment = TextAlignment.Left,
    string FontFamily = "Segoe UI");
public sealed record ShapeData(uint Color, double Width, bool ReverseDirection = false);
