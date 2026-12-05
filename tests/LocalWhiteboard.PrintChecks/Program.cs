using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Printing;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Xps.Packaging;
using System.Xml.Linq;
using LocalWhiteboard;
using LocalWhiteboard.Core;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var virtualPdf = args is ["--virtual-pdf", _];
        if (args.Length != 0 && !virtualPdf)
            throw new ArgumentException("Use --virtual-pdf followed by the output directory.");
        var output = virtualPdf
            ? Directory.CreateDirectory(args[1])
            : Directory.CreateTempSubdirectory("LocalWhiteboard.PrintChecks.");
        if (virtualPdf && output.EnumerateFileSystemInfos().Any())
            throw new IOException("Choose an empty output directory for the print checks.");
        try
        {
            CheckPages(output.FullName, virtualPdf);
            CheckPrintLayout();
            CheckCanvasPrint(output.FullName);
        }
        finally
        {
            if (!virtualPdf)
                output.Delete(recursive: true);
        }
    }

    private static void CheckPages(string output, bool virtualPdf)
    {
        var ink = new InkData([new InkPoint(90, 228, .25f), new InkPoint(180, 245, .8f), new InkPoint(270, 220, .5f)],
            0xFF054DD4, 9, false, .25, HasPressure: true);
        var imageKey = new string('a', 64);
        ImmutableArray<Element> objects =
        [
            new(Guid.NewGuid(), ElementKind.Text, new Bounds(90, 94, 440, 90), ElementTransform.Identity,
                Text: new TextData("Local Whiteboard print check", 30, 0xFF122736)),
            new(Guid.NewGuid(), ElementKind.Ink, DocumentGeometry.GetStrokeBounds(ink.Points, ink.Width), ElementTransform.Identity, Ink: ink),
            new(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(90, 345, 200, 100), ElementTransform.Identity,
                Shape: new ShapeData(0xFFBC1828, 4)),
            new(Guid.NewGuid(), ElementKind.Image, new Bounds(350, 332, 135, 120),
                ElementTransform.Rotation(-8, new PointD(418, 390)), Image: new ImageData(imageKey, .65)),
        ];
        var images = new Dictionary<string, BitmapSource> { [imageKey] = CreateImage() };
        foreach (var size in Enum.GetValues<PaperSize>())
        foreach (var landscape in new[] { false, true })
        {
            var name = $"{size}-{(landscape ? "landscape" : "portrait")}";
            var page = Page.Create(name, size, landscape, PaperBackground.Dotted);
            var ticket = new PrintTicket();
            PagePrinting.ApplyPageSettings(ticket, page);
            var expectedSize = size == PaperSize.Letter ? PageMediaSizeName.NorthAmericaLetter : PageMediaSizeName.ISOA4;
            var expectedOrientation = landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
            Require(ticket.PageMediaSize?.PageMediaSizeName == expectedSize &&
                ticket.PageOrientation == expectedOrientation, $"{name} has the wrong print ticket.");

            var media = new Size(page.Width, page.Height);
            var capabilities = Capabilities(media, new Rect(media));
            var layout = PagePrinting.CalculateLayout(page, ticket, capabilities, PrintScale.FitToPrintableArea);
            Require(Near(layout.Media.Width, media.Width) && Near(layout.Media.Height, media.Height) &&
                Math.Abs(layout.Scale - 1) < 1e-9 && Near(layout.Origin.X, 0) && Near(layout.Origin.Y, 0),
                $"Matching borderless {name} changed actual dimensions.");
            var document = PagePrinting.CreateDocument(page, objects, images, layout);

            var xpsPath = Path.Combine(output, name + ".xps");
            using (var target = new XpsDocument(xpsPath, FileAccess.ReadWrite))
                XpsDocument.CreateXpsDocumentWriter(target).Write(document.DocumentPaginator, ticket);
            CheckXps(xpsPath, layout.Media);
            Console.WriteLine($"PASS {name}: XPS page size, glyphs, vector paths, and image resource.");

            if (virtualPdf)
            {
                var pdfPath = Path.Combine(output, name + ".pdf");
                VirtualPdfPrinter.Print(xpsPath, pdfPath, name);
                Console.WriteLine($"PASS Windows print spooler wrote {pdfPath}");
            }
        }

        var source = Page.Create("Letter on A5", background: PaperBackground.Dotted);
        var a5 = new Size(148 * 96 / 25.4, 210 * 96 / 25.4);
        var selectedTicket = new PrintTicket
        {
            PageMediaSize = new PageMediaSize(PageMediaSizeName.ISOA5),
            PageOrientation = PageOrientation.Portrait
        };
        var selected = Capabilities(a5, new Rect(18, 24, a5.Width - 54, a5.Height - 66));
        var fitted = PagePrinting.CalculateLayout(source, selectedTicket, selected, PrintScale.FitToPrintableArea);
        var fittedDocument = PagePrinting.CreateDocument(source, objects, images, fitted);
        var fittedPath = Path.Combine(output, "Letter-fit-A5.xps");
        using (var target = new XpsDocument(fittedPath, FileAccess.ReadWrite))
            XpsDocument.CreateXpsDocumentWriter(target).Write(fittedDocument.DocumentPaginator, selectedTicket);
        CheckXps(fittedPath, fitted.Media);
        Console.WriteLine("PASS Letter-fit-A5: selected sheet size with fitted glyphs, vector paths, and image resource.");
        if (virtualPdf)
        {
            var pdfPath = Path.Combine(output, "Letter-fit-A5.pdf");
            VirtualPdfPrinter.Print(fittedPath, pdfPath, "Letter-fit-A5");
            Console.WriteLine($"PASS Windows print spooler wrote {pdfPath}");
        }
    }

    private static void CheckPrintLayout()
    {
        var page = Page.Create("Printer margin marks");
        var letter = new Size(page.Width, page.Height);
        var a5 = new Size(148 * 96 / 25.4, 210 * 96 / 25.4);
        var marks = new[]
        {
            (X: 6d, Y: 100d, Color: 0xffed1030u), (X: page.Width - 6, Y: 160d, Color: 0xff193ee4u),
            (X: 210d, Y: 6d, Color: 0xff109716u), (X: 270d, Y: page.Height - 6, Color: 0xff9e12dfu),
            (X: 400d, Y: 500d, Color: 0xff3c332bu)
        };
        var objects = marks.Select(mark =>
        {
            var ink = new InkData([new InkPoint(mark.X, mark.Y, .5f)], mark.Color, 6, false, 0);
            return new Element(Guid.NewGuid(), ElementKind.Ink, DocumentGeometry.GetStrokeBounds(ink.Points, ink.Width),
                ElementTransform.Identity, Ink: ink);
        }).ToImmutableArray();
        var images = new Dictionary<string, BitmapSource>();
        var exactCenter = (X: 400, Y: 500, Color: 0xff3c332bu);
        foreach (var media in new[] { letter, a5 })
        {
            var printable = new Rect(22, 31, media.Width - 22 - 42, media.Height - 31 - 56);
            var capabilities = Capabilities(media, printable);
            var fit = PagePrinting.CalculateLayout(page, null, capabilities, PrintScale.FitToPrintableArea);
            var actual = PagePrinting.CalculateLayout(page, null, capabilities, PrintScale.ActualSize);
            Require(Near(fit.Media.Width, media.Width) && Near(fit.Media.Height, media.Height) &&
                Near(fit.ImageableArea.X, printable.X) && Near(fit.ImageableArea.Y, printable.Y) &&
                Near(fit.ImageableArea.Right, printable.Right) && Near(fit.ImageableArea.Bottom, printable.Bottom),
                "The selected media or reported printer margins were lost.");
            Require(fit.Scale is > 0 and < 1 && Near(fit.Scale * page.Width + 2 * (fit.Origin.X - printable.X), printable.Width) &&
                Near(fit.Scale * page.Height + 2 * (fit.Origin.Y - printable.Y), printable.Height),
                "Fit is not a uniform scale and a centered placement within the printable area.");
            Require(actual.Scale == 1 && actual.Origin == new Point(), "Actual size changed physical coordinates.");
            Require(fit.VisibleSource().Contains(new Point(page.Width - 6, page.Height - 6)) &&
                !actual.VisibleSource().Contains(new Point(6, 100)), "The image decode bounds disagree with the print clip.");

            var fittedPage = PagePrinting.CreateDocument(page, objects, images, fit).DocumentPaginator.GetPage(0);
            var actualPage = PagePrinting.CreateDocument(page, objects, images, actual).DocumentPaginator.GetPage(0);
            var fittedPixels = Render(fittedPage.Visual, fittedPage.Size);
            var actualPixels = Render(actualPage.Visual, actualPage.Size);
            Require(marks.All(mark => fittedPixels.Pixels.Contains(mark.Color)) &&
                marks.Where(mark => mark.Color != exactCenter.Color).All(mark => !actualPixels.Pixels.Contains(mark.Color)) &&
                actualPixels.Pixels[exactCenter.Y * actualPixels.Width + exactCenter.X] == exactCenter.Color,
                "Fit clipped edge ink, or Actual size moved or failed to clip it.");
        }

        var fallback = PagePrinting.CalculateLayout(page, null, null, PrintScale.FitToPrintableArea);
        Require(fallback.Media == letter && fallback.ImageableArea == new Rect(letter) && fallback.Scale == 1,
            "Missing capabilities did not preserve the document paper.");
        var ticket = new PrintTicket { PageOrientation = PageOrientation.Landscape, PageMediaSize = new PageMediaSize(a5.Width, a5.Height) };
        var ticketOnly = PagePrinting.CalculateLayout(page, ticket, null, PrintScale.FitToPrintableArea);
        Require(ticketOnly.Media == new Size(a5.Height, a5.Width), "The fallback lost selected ticket size or landscape orientation.");
        var unusable = Capabilities(letter, new Rect(letter.Width + 20, 25, 40, 50));
        var fromInvalid = PagePrinting.CalculateLayout(page, null, unusable, PrintScale.FitToPrintableArea);
        Require(fromInvalid.ImageableArea == new Rect(letter) && fromInvalid.Scale == 1,
            "A reported imageable rectangle wholly outside the sheet broke fallback printing.");
        var tiny = Capabilities(letter, new Rect(10, 20, 1, 2));
        var constrained = PagePrinting.CalculateLayout(page, null, tiny, PrintScale.FitToPrintableArea);
        Require(constrained.Scale > 0 && constrained.VisibleSource().Height > 0,
            "A narrow positive imageable area yielded an unusable calculation.");
        Console.WriteLine("PASS selected media and hard margins, fitted edge ink, Actual size, and capability fallbacks.");
    }

    private static void CheckCanvasPrint(string output)
    {
        var page = Page.CreateCanvas("Negative canvas viewport");
        var source = new Rect(-600, -400, 260, 160);
        var media = new Size(816, 1056);
        var printable = new Rect(24, 30, 760, 980);
        var ticket = new PrintTicket();
        PagePrinting.ApplyPageSettings(ticket, page, source);
        Require(ticket.PageOrientation == PageOrientation.Landscape, "The print preset lost the canvas viewport's orientation.");
        var layout = PagePrinting.CalculateLayout(page, ticket, Capabilities(media, printable), PrintScale.FitToPrintableArea, source);
        Require(layout.Media == media && layout.Scale > 1 && layout.Source == source &&
            Near(layout.VisibleSource().Left, source.Left) && Near(layout.VisibleSource().Top, source.Top) &&
            Near(layout.VisibleSource().Right, source.Right), "Canvas printing lost the selected media or finite source aperture.");

        var marker = new InkData([new InkPoint(-520, -345, .5f)], 0xffd41a70, 12, false, 0);
        var visible = new Element(Guid.NewGuid(), ElementKind.Ink, DocumentGeometry.GetStrokeBounds(marker.Points, marker.Width),
            ElementTransform.Identity, Ink: marker);
        var outside = visible with { Id = Guid.NewGuid(), Transform = ElementTransform.Translation(50_000, 50_000),
            Ink = marker with { Color = 0xff162b9e } };
        var document = PagePrinting.CreateDocument(page, [visible, outside], new Dictionary<string, BitmapSource>(), layout);
        var printed = document.DocumentPaginator.GetPage(0);
        var (pixels, width) = Render(printed.Visual, printed.Size);
        var x = (int)(layout.Origin.X + (-520 - source.X) * layout.Scale);
        var y = (int)(layout.Origin.Y + (-345 - source.Y) * layout.Scale);
        Require(pixels[y * width + x] == marker.Color && !pixels.Contains(0xff162b9e),
            "The negative-world vector marker was misplaced or off-aperture content printed.");
        var xpsPath = Path.Combine(output, "Canvas-visible-viewport.xps");
        ticket.PageOrientation = PageOrientation.Portrait;
        using (var target = new XpsDocument(xpsPath, FileAccess.ReadWrite))
            XpsDocument.CreateXpsDocumentWriter(target).Write(document.DocumentPaginator, ticket);
        using var archive = ZipFile.OpenRead(xpsPath);
        using var xps = archive.Entries.Single(entry => entry.Name.EndsWith(".fpage", StringComparison.OrdinalIgnoreCase)).Open();
        var vector = XDocument.Load(xps).Descendants().Where(node => node.Name.LocalName == "Path").ToArray();
        Require(vector.Any(path => (string?)path.Attribute("Fill") == "#FFD41A70") &&
            vector.All(path => (string?)path.Attribute("Fill") != "#FF162B9E"),
            "The captured canvas did not serialize its visible ink as a vector.");
        Console.WriteLine("PASS canvas print fits and translates the finite viewport on selected media and writes vector ink");
    }

    private static bool Near(double x, double y) => Math.Abs(x - y) < .02;

    private static (uint[] Pixels, int Width) Render(Visual visual, Size size)
    {
        var width = (int)Math.Ceiling(size.Width);
        var height = (int)Math.Ceiling(size.Height);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new uint[width * height];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return (pixels, width);
    }

    private static PrintCapabilities Capabilities(Size media, Rect area)
    {
        var xml = $"""
            <psf:PrintCapabilities xmlns:psf="http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework"
              xmlns:psk="http://schemas.microsoft.com/windows/2003/08/printing/printschemakeywords"
              xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xs="http://www.w3.org/2001/XMLSchema" version="1">
              <psf:Property name="psk:PageImageableSize">
                {Property("ImageableSizeWidth", media.Width)} {Property("ImageableSizeHeight", media.Height)}
                <psf:Property name="psk:ImageableArea">
                  {Property("OriginWidth", area.X)} {Property("OriginHeight", area.Y)}
                  {Property("ExtentWidth", area.Width)} {Property("ExtentHeight", area.Height)}
                </psf:Property>
              </psf:Property>
            </psf:PrintCapabilities>
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return new PrintCapabilities(stream);

        static string Property(string name, double value) =>
            $"<psf:Property name=\"psk:{name}\"><psf:Value xsi:type=\"xs:integer\">{(int)Math.Round(value * 25400 / 96)}</psf:Value></psf:Property>";
    }

    private static BitmapSource CreateImage()
    {
        var pixels = Enumerable.Repeat(new byte[] { 20, 125, 235, 255, 32, 160, 0, 205 }, 2).SelectMany(row => row).ToArray();
        var image = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
        image.Freeze();
        return image;
    }

    private static void CheckXps(string path, Size expectedMedia)
    {
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.Entries.Single(item => item.Name.EndsWith(".fpage", StringComparison.OrdinalIgnoreCase));
        using var content = entry.Open();
        var fixedPage = XDocument.Load(content).Root ?? throw new InvalidDataException("The fixed page is missing.");
        Require(fixedPage.Name.LocalName == "FixedPage", "The XPS file has no FixedPage root.");
        Require(Near(ReadSize("Width"), expectedMedia.Width) && Near(ReadSize("Height"), expectedMedia.Height),
            $"The {Path.GetFileName(path)} page is not the requested size.");
        Require(fixedPage.Descendants().Any(node => node.Name.LocalName == "Glyphs" &&
            ((string?)node.Attribute("UnicodeString"))?.Contains("Local Whiteboard print check", StringComparison.Ordinal) == true),
            "The text was missing from the serialized page.");
        var paths = fixedPage.Descendants().Where(node => node.Name.LocalName == "Path");
        Require(paths.Any(node => (string?)node.Attribute("Fill") == "#FF054DD4") &&
            paths.Any(node => (string?)node.Attribute("Stroke") == "#FFBC1828"), "The ink or shape was not serialized.");
        var image = fixedPage.Descendants().FirstOrDefault(node => node.Name.LocalName == "ImageBrush");
        var imageResource = ((string?)image?.Attribute("ImageSource"))?.TrimStart('/');
        Require(imageResource is not null && archive.GetEntry(imageResource) is not null &&
            paths.Any(node => (string?)node.Attribute("Opacity") == "0.65"),
            "The page's embedded image was not serialized.");

        double ReadSize(string attribute) => double.Parse(
            (string?)fixedPage.Attribute(attribute) ?? throw new InvalidDataException($"Missing XPS {attribute}."),
            CultureInfo.InvariantCulture);
    }

    private static void Require(bool condition, string problem)
    {
        if (!condition)
            throw new InvalidDataException(problem);
    }
}
