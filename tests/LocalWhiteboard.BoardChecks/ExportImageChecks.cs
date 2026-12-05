using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;

namespace LocalWhiteboard.BoardChecks;

internal static class ExportImageChecks
{
    internal static void Run()
    {
        var page = Page.Create("Cropped scan");
        var region = new Rect(0, 100, 160, 16);
        var (frame, _, _) = SceneRenderer.GetRasterFrame(page, region, 96);
        var asset = StripedImage();
        var small = new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(0, 113, 400, 1),
            ElementTransform.Identity, Image: new ImageData(asset.Hash));
        var enlarged = small with
        {
            Id = Guid.NewGuid(),
            Bounds = new Bounds(0, 0, 400, 20),
            Transform = ElementTransform.Scale(20, 1, default).Then(ElementTransform.Translation(-1_000, 100))
        };
        var outside = small with
        {
            Id = Guid.NewGuid(),
            Transform = ElementTransform.Translation(0, 300),
            Image = new ImageData(new string('c', 64))
        };
        Asset ReadAsset(string hash) => hash == asset.Hash ? asset : throw new InvalidOperationException("An image outside the crop was decoded.");

        var reduced = EmbeddedImageDecoder.DecodeForOutput([small], frame, 96, ReadAsset);
        if (reduced[asset.Hash].PixelWidth != 400)
            throw new InvalidOperationException("A small image decoded more source pixels than its output requires.");

        var elements = new[] { small, enlarged, outside };
        var decoded = EmbeddedImageDecoder.DecodeForOutput(elements, frame, 96, ReadAsset);
        if (decoded.Count != 1 || decoded[asset.Hash].PixelWidth != asset.Width)
            throw new InvalidOperationException("The enlarged cropped image lost source resolution or an off-frame image was loaded.");

        var result = SceneRenderer.RenderBitmap(page, elements, hash => decoded[hash], region, dpi: 96);
        var row = new byte[result.PixelWidth * 4];
        result.CopyPixels(new Int32Rect(0, 5, result.PixelWidth, 1), row, row.Length, 0);
        var transitions = 0;
        for (var x = 1; x < result.PixelWidth; x++)
            if (Math.Abs(row[x * 4] - row[(x - 1) * 4]) > 220)
                transitions++;
        if (transitions != 159)
            throw new InvalidOperationException($"The cropped scan retained {transitions} of 159 original pixel transitions.");

        CheckDecodeBudget(frame);
        Console.WriteLine("PASS transformed image export retained source detail, skipped off-frame assets, and enforced the decoded-byte limit");
        CheckSelectedTransparentPng();
        CheckCanvasCapture();
        ShellEditingChecks.RunOnDispatcher(CheckCanvasInsertionAsync);
    }

    private static void CheckCanvasCapture()
    {
        var page = Page.CreateCanvas("Canvas capture");
        var region = new Rect(-420, -300, 120, 100);
        var rectangle = new Element(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(-399, -280, 78, 60),
            ElementTransform.Identity, Shape: new ShapeData(0xff183948, 4));
        var outside = new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(900_000, 200, 50, 40),
            ElementTransform.Identity, Image: new ImageData(new string('b', 64)));
        var raster = SceneRenderer.RenderBitmap(page, [rectangle, outside],
            _ => throw new InvalidOperationException("An off-canvas-aperture image was resolved."), region, 96, opaque: false);
        Program.Require(raster.PixelWidth == 120 && raster.PixelHeight == 100 &&
            Pixel(raster, 60, 20) == 0xff183948 && Pixel(raster, 60, 50) == 0,
            "A negative canvas aperture lost the editable outline or transparent interior.");

        var dotted = page with { Background = PaperBackground.Dotted };
        var first = SceneRenderer.RenderBitmap(dotted, [], _ => null, new Rect(-60, -60, 110, 110));
        var second = SceneRenderer.RenderBitmap(dotted, [], _ => null, new Rect(-50, -45, 110, 110));
        var patterned = 0;
        for (var y = 2; y < 88; y++)
        for (var x = 2; x < 90; x++)
        {
            var value = Pixel(first, x + 10, y + 15);
            if (value != 0xffffffff) patterned++;
            Program.Require(value == Pixel(second, x, y), "Panning shifted the canvas pattern relative to world content.");
        }
        Program.Require(patterned > 0, "The canvas pattern was blank.");

        var distant = rectangle with { Bounds = new Bounds(-900_000, 200, 20, 20) };
        var frame = SceneRenderer.GetCanvasThumbnailFrame([distant, outside]);
        var dpi = SceneRenderer.FitRasterDpi(frame, 168, 96);
        var thumbnail = SceneRenderer.RenderBitmap(page, [distant, outside], _ => null, frame, dpi);
        Program.Require(thumbnail.PixelWidth == 168 && thumbnail.PixelHeight is > 0 and <= 168,
            "Distant canvas views must fit a single bounded thumbnail.");

        var farViewport = new Rect(-16_000, -7_000, 32_000, 14_000);
        var (_, width, height) = SceneRenderer.GetRasterFrame(page, farViewport, SceneRenderer.FitRasterDpi(farViewport, 4096, 300));
        Program.Require(width == 4096 && height < 4096, "Fit must capture a zoomed-out canvas without exceeding its raster bound.");
        try
        {
            _ = SceneRenderer.GetRasterFrame(page, null, 96);
            throw new InvalidOperationException("A canvas export did not require a finite capture aperture.");
        }
        catch (ArgumentException) { }
        Console.WriteLine("PASS canvas apertures capture negative coordinates, retain anchored patterns, and bound raster and thumbnail dimensions");
    }

    private static async Task CheckCanvasInsertionAsync()
    {
        var scratch = Directory.CreateTempSubdirectory("LocalWhiteboard.CanvasInsertCheck.");
        var library = new NotebookLibrary(scratch.FullName);
        var database = library.Create("Canvas insert", PageLayout.Canvas);
        var page = database.Load().Pages.Single();
        var asset = StripedImage();
        var source = Path.Combine(scratch.FullName, "Insert.png");
        File.WriteAllBytes(source, asset.Bytes);
        var window = new MainWindow(library, scratch.FullName);
        try
        {
            await ShellEditingChecks.Call(window, "OpenDatabaseAsync", database);
            var location = new PointD(-18_000, -9_200);
            await ShellEditingChecks.Call(window, "AddImageFilesAsync", new[] { source }, location);
            await ShellEditingChecks.Command(window, "Save");
            var loaded = database.LoadPage(page.Id).Elements.Single();
            Program.Require(loaded.Image?.AssetHash == asset.Hash && loaded.Bounds.X == location.X && loaded.Bounds.Y == location.Y &&
                database.LoadAsset(asset.Hash)?.Bytes.SequenceEqual(asset.Bytes) == true,
                "A canvas image insert was clamped to the nominal paper or lost its embedded data after saving.");
        }
        finally
        {
            await ShellEditingChecks.Call(window, "CloseEditorAsync");
            window.Close();
            scratch.Delete(recursive: true);
        }
        Console.WriteLine("PASS canvas image insertion saves embedded content at a negative world position beyond nominal paper");
    }

    private static uint Pixel(BitmapSource image, int x, int y)
    {
        var color = new uint[1];
        image.CopyPixels(new Int32Rect(x, y, 1, 1), color, 4, 0);
        return color[0];
    }

    private static void CheckSelectedTransparentPng()
    {
        var page = Page.Create("Selected region", background: PaperBackground.Dotted);
        var rectangle = new Element(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(300.25, 500.75, 160, 90),
            ElementTransform.Translation(17.4, 15.2), Shape: new ShapeData(0xff192823, 2.5));
        var board = new BoardSurface();
        board.LoadPage(page, [rectangle], _ => null);
        board.Viewport = new Viewport(2.35, -600, -1_000);
        board.SelectElements([rectangle.Id]);
        var selected = board.SelectionBounds ?? throw new InvalidOperationException("The board lost the selected world bounds.");
        var region = SceneRenderer.ToRect(selected);
        var rendered = SceneRenderer.RenderBitmap(page, [rectangle], _ => null, region, dpi: 96, opaque: false);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rendered));
        using var encoded = new MemoryStream();
        encoder.Save(encoded);
        encoded.Position = 0;
        var png = new PngBitmapDecoder(encoded, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames.Single();
        var bitmap = new FormatConvertedBitmap(png, PixelFormats.Bgra32, null, 0);
        Program.Require(bitmap.PixelWidth == 163 && bitmap.PixelHeight == 93,
            "The encoded PNG did not crop to the selected bounds with the complete outline.");
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        var centerX = bitmap.PixelWidth / 2;
        var centerY = bitmap.PixelHeight / 2;
        var darkOutline = Enumerable.Range(0, 4).Select(y => centerX * 4 + y * stride).Any(offset =>
            pixels[offset] < 90 && pixels[offset + 1] < 90 && pixels[offset + 2] < 90 && pixels[offset + 3] >= 230);
        var transparentInterior = Enumerable.Range(0, 4).Any(offset =>
            pixels[(centerX + offset) * 4 + (centerY + offset) * stride + 3] == 0);
        Program.Require(darkOutline && transparentInterior, "The file lost the selected shape's outline or transparent paper.");
        Console.WriteLine("PASS translated selection bounds produced an encoded PNG with cropped, transparent paper at a non-default viewport");
    }

    private static Asset StripedImage()
    {
        const int width = 8_000;
        const int height = 20;
        const int stride = width * 4;
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var value = (byte)(i / 4 % 2 * 255);
            pixels[i] = pixels[i + 1] = pixels[i + 2] = value;
            pixels[i + 3] = 255;
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var encoded = new MemoryStream();
        encoder.Save(encoded);
        return Asset.Create("image/png", width, height, encoded.ToArray());
    }

    private static void CheckDecodeBudget(Rect frame)
    {
        const int side = 10_000;
        // The budget must reject this from its header before a pixel buffer is allocated.
        byte[] header = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 0, 0, 0, 0, 0, 16];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(16), side);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(20), side);
        var large = Asset.Create("image/png", side, side, header);
        var element = new Element(Guid.NewGuid(), ElementKind.Image, new Bounds(0, 0, side, side),
            ElementTransform.Identity, Image: new ImageData(large.Hash));
        try
        {
            _ = EmbeddedImageDecoder.DecodeForOutput([element], frame, 96, _ => large);
        }
        catch (InvalidDataException error) when (error.Message.Contains("512 MiB", StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException("An oversized decoded image did not hit the export budget before allocation.");
    }
}
