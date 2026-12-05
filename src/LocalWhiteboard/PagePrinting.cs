using System.Collections.Immutable;
using System.Printing;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;

namespace LocalWhiteboard;

internal enum PrintScale { FitToPrintableArea, ActualSize }

internal readonly record struct PrintLayout(Size Media, Rect ImageableArea, Rect Source, Point Origin, double Scale)
{
    internal Rect VisibleSource()
    {
        var visible = ImageableArea;
        visible.Offset(-Origin.X, -Origin.Y);
        visible.Scale(1 / Scale, 1 / Scale);
        visible.Offset(Source.X, Source.Y);
        visible.Intersect(Source);
        return visible;
    }
}

internal static class PagePrinting
{
    internal static void ApplyPageSettings(PrintTicket ticket, Page page, Rect? canvasArea = null)
    {
        var source = SceneRenderer.GetCaptureFrame(page, canvasArea);
        ticket.PageOrientation = source.Width > source.Height ? PageOrientation.Landscape : PageOrientation.Portrait;
        var size = Math.Abs(Math.Min(page.Width, page.Height) - 8.5 * 96) < 8
            ? PageMediaSizeName.NorthAmericaLetter : PageMediaSizeName.ISOA4;
        ticket.PageMediaSize = new PageMediaSize(size);
    }

    internal static PrintLayout CalculateLayout(Page page, PrintTicket? ticket, PrintCapabilities? capabilities,
        PrintScale mode, Rect? canvasArea = null)
    {
        var source = SceneRenderer.GetCaptureFrame(page, canvasArea);
        var sheet = new Size(page.Width, page.Height);
        if (page.Layout == PageLayout.Canvas && (source.Width > source.Height) != (sheet.Width > sheet.Height))
            sheet = new Size(sheet.Height, sheet.Width);
        if (ReadSize(capabilities?.OrientedPageMediaWidth, capabilities?.OrientedPageMediaHeight) is { } oriented)
            sheet = oriented;
        else if (ReadSize(ticket?.PageMediaSize?.Width, ticket?.PageMediaSize?.Height) is { } selected)
            sheet = ticket!.PageOrientation is PageOrientation.Landscape or PageOrientation.ReverseLandscape
                ? new Size(selected.Height, selected.Width) : selected;

        var sheetBounds = new Rect(sheet);
        var area = sheetBounds;
        if (capabilities?.PageImageableArea is { } printable && double.IsFinite(printable.OriginWidth) &&
            double.IsFinite(printable.OriginHeight) && ReadSize(printable.ExtentWidth, printable.ExtentHeight) is { } extent)
        {
            var reported = new Rect(new Point(printable.OriginWidth, printable.OriginHeight), extent);
            reported.Intersect(sheetBounds);
            if (reported.Width > 0 && reported.Height > 0)
                area = reported;
        }

        if (mode == PrintScale.ActualSize)
            return new PrintLayout(sheet, area, source, new Point(), 1);

        var scale = Math.Min(area.Width / source.Width, area.Height / source.Height);
        if (page.Layout == PageLayout.Paper)
            scale = Math.Min(1, scale);
        var origin = new Point(area.X + (area.Width - source.Width * scale) / 2,
            area.Y + (area.Height - source.Height * scale) / 2);
        return new PrintLayout(sheet, area, source, origin, scale);
    }

    internal static FixedDocument CreateDocument(Page page, ImmutableArray<Element> elements,
        IReadOnlyDictionary<string, BitmapSource> images, PrintLayout layout)
    {
        var fixedPage = new FixedPage { Width = layout.Media.Width, Height = layout.Media.Height };
        fixedPage.Children.Add(new PrintSurface(page, elements, images, layout));
        var document = new FixedDocument();
        document.DocumentPaginator.PageSize = layout.Media;
        document.Pages.Add(new PageContent { Child = fixedPage });
        return document;
    }

    private static Size? ReadSize(double? width, double? height) =>
        width is double w && height is double h && double.IsFinite(w) && double.IsFinite(h) && w > 0 && h > 0
            ? new Size(w, h) : null;

    private sealed class PrintSurface : FrameworkElement
    {
        private readonly Page page;
        private readonly ImmutableArray<Element> elements;
        private readonly IReadOnlyDictionary<string, BitmapSource> images;
        private readonly PrintLayout layout;

        public PrintSurface(Page page, ImmutableArray<Element> elements, IReadOnlyDictionary<string, BitmapSource> images,
            PrintLayout layout)
        {
            this.page = page;
            this.elements = elements;
            this.images = images;
            this.layout = layout;
            Width = layout.Media.Width;
            Height = layout.Media.Height;
        }

        protected override void OnRender(DrawingContext context)
        {
            context.PushClip(new RectangleGeometry(layout.ImageableArea));
            context.PushTransform(new MatrixTransform(layout.Scale, 0, 0, layout.Scale,
                layout.Origin.X - layout.Source.X * layout.Scale, layout.Origin.Y - layout.Source.Y * layout.Scale));
            SceneRenderer.DrawCapture(context, page, elements, hash => images.GetValueOrDefault(hash), layout.Source,
                canvasScale: layout.Scale);
            context.Pop();
            context.Pop();
        }
    }
}
