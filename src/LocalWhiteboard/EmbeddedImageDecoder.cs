using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;

namespace LocalWhiteboard;

internal static class EmbeddedImageDecoder
{
    private const long MaximumRenderImageBytes = 512L * 1024 * 1024;

    public static BitmapSource Decode(Asset asset, int maxSide)
    {
        using var bytes = new MemoryStream(asset.Bytes, writable: false);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = bytes;
        if (maxSide > 0 && Math.Max(asset.Width, asset.Height) > maxSide)
        {
            if (asset.Width >= asset.Height)
                image.DecodePixelWidth = maxSide;
            else
                image.DecodePixelHeight = maxSide;
        }
        image.EndInit();
        image.Freeze();
        return image;
    }

    public static Dictionary<string, BitmapSource> DecodeForOutput(IEnumerable<Element> elements, Rect frame,
        double dpi, Func<string, Asset> loadAsset)
    {
        var requestedPixels = new Dictionary<string, (double AlongX, double AlongY)>(StringComparer.Ordinal);
        var pixelsPerDip = dpi / 96;
        foreach (var element in elements)
        {
            if (element.Image is not { } image || !SceneRenderer.ImageIntersectsFrame(element, frame))
                continue;

            var transform = element.Transform;
            // A clip hides pixels without reducing the sampling rate of the source that remains visible.
            var width = element.Bounds.Width * double.Hypot(transform.M11, transform.M12) * pixelsPerDip;
            var height = element.Bounds.Height * double.Hypot(transform.M21, transform.M22) * pixelsPerDip;
            var previous = requestedPixels.GetValueOrDefault(image.AssetHash);
            requestedPixels[image.AssetHash] = (Math.Max(width, previous.AlongX), Math.Max(height, previous.AlongY));
        }

        var decoded = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        var remainingBytes = MaximumRenderImageBytes;
        foreach (var (hash, requested) in requestedPixels)
        {
            var asset = loadAsset(hash);
            var scale = Math.Min(1, Math.Max(requested.AlongX / asset.Width, requested.AlongY / asset.Height));
            var width = Math.Max(1, (int)Math.Ceiling(asset.Width * scale));
            var height = Math.Max(1, (int)Math.Ceiling(asset.Height * scale));
            var bytesPerPixel = asset.MimeType == "image/png" && asset.Bytes.Length > 24 && asset.Bytes[24] == 16 ? 8 : 4;
            var encodedBytes = asset.Bytes.LongLength;
            CheckBudget((long)width * height * bytesPerPixel + encodedBytes, remainingBytes);

            var bitmap = Decode(asset, Math.Max(width, height));
            // The frozen bitmap can keep a reference to its encoded stream for its lifetime.
            var actual = (long)bitmap.PixelWidth * bitmap.PixelHeight * Math.Max(bytesPerPixel, (bitmap.Format.BitsPerPixel + 7) / 8)
                + encodedBytes;
            CheckBudget(actual, remainingBytes);
            remainingBytes -= actual;
            decoded.Add(hash, bitmap);
        }
        return decoded;
    }

    private static void CheckBudget(long bytes, long remainingBytes)
    {
        if (bytes > remainingBytes)
            throw new InvalidDataException("This output exceeds the 512 MiB image memory limit. Try a lower resolution or a smaller PNG export region.");
    }
}
