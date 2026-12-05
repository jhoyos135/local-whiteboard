using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Core;

namespace LocalWhiteboard;

internal static class ClipboardDib
{
    private const int BitmapInfoHeaderSize = 40;

    internal static bool IsPreferredBitmap(IEnumerable<string> formats)
    {
        var dibV5 = DataFormats.GetDataFormat(17).Name;
        // Windows enumerates an original format before the formats it synthesizes from it.
        return formats.FirstOrDefault(format =>
            format == DataFormats.Dib || format == DataFormats.Bitmap || format == dibV5) == DataFormats.Dib;
    }

    internal static BitmapSource? TryDecodeBgr24(MemoryStream dib)
    {
        var savedPosition = dib.Position;
        try
        {
            dib.Position = 0;
            Span<byte> header = stackalloc byte[BitmapInfoHeaderSize];
            if (dib.ReadAtLeast(header, header.Length, false) < header.Length ||
                BinaryPrimitives.ReadUInt32LittleEndian(header) != BitmapInfoHeaderSize ||
                BinaryPrimitives.ReadUInt16LittleEndian(header[12..]) != 1 ||
                BinaryPrimitives.ReadUInt16LittleEndian(header[14..]) != 24 ||
                BinaryPrimitives.ReadUInt32LittleEndian(header[16..]) != 0)
                return null;

            var width = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            var heightMagnitude = Math.Abs((long)signedHeight);
            if (width is < 1 or > DocumentValidation.MaxImageDimension ||
                heightMagnitude is < 1 or > DocumentValidation.MaxImageDimension ||
                width * heightMagnitude > DocumentValidation.MaxAssetPixels)
                throw new InvalidDataException("The clipboard bitmap exceeds the supported dimensions.");

            var height = (int)heightMagnitude;
            var stride = (width * 3 + 3) & ~3;
            var byteCount = checked(stride * height);
            var colorCount = BinaryPrimitives.ReadUInt32LittleEndian(header[32..]);
            var pixelOffset = BitmapInfoHeaderSize + 4L * colorCount;
            if (pixelOffset + byteCount > dib.Length)
                throw new InvalidDataException("The clipboard bitmap data is incomplete.");

            // BI_RGB rows are DWORD-aligned and a positive height stores them bottom-up.
            var pixels = new byte[byteCount];
            dib.Position = pixelOffset;
            for (var row = 0; row < height; row++)
            {
                var destination = signedHeight < 0 ? row : height - row - 1;
                dib.ReadExactly(pixels.AsSpan(destination * stride, stride));
            }
            var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
            source.Freeze();
            return source;
        }
        finally
        {
            dib.Position = savedPosition;
        }
    }
}
