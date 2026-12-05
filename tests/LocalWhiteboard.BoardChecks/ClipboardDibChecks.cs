using System.Buffers.Binary;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LocalWhiteboard.BoardChecks;

internal static class ClipboardDibChecks
{
    private const int Width = 3;
    private const int Height = 2;
    private const int Stride = 12;
    private static ReadOnlySpan<byte> TopRow => [50, 24, 240, 8, 15, 90, 85, 180, 0];
    private static ReadOnlySpan<byte> BottomRow => [1, 100, 31, 56, 28, 82, 111, 230, 5];

    internal static void Run()
    {
        var dibV5 = DataFormats.GetDataFormat(17).Name;
        if (!ClipboardDib.IsPreferredBitmap([DataFormats.UnicodeText, DataFormats.Dib, DataFormats.Bitmap, dibV5]) ||
            ClipboardDib.IsPreferredBitmap([DataFormats.Bitmap, DataFormats.Dib]) ||
            ClipboardDib.IsPreferredBitmap([dibV5, DataFormats.Dib]))
            throw new InvalidOperationException("Clipboard decoding overrode the first native bitmap representation.");

        VerifyPixels(topDown: false, colorCount: 0);
        VerifyPixels(topDown: true, colorCount: 1);

        var truncated = MakeDib(topDown: false, colorCount: 0)[..^1];
        Reject(truncated, "Truncated padded DIB rows");
        var malformedPalette = MakeDib(topDown: false, colorCount: 0);
        BinaryPrimitives.WriteUInt32LittleEndian(malformedPalette.AsSpan(32), uint.MaxValue);
        Reject(malformedPalette, "DIB color table outside the supplied data");
        var oversize = MakeDib(topDown: true, colorCount: 0);
        BinaryPrimitives.WriteInt32LittleEndian(oversize.AsSpan(4), 10_001);
        BinaryPrimitives.WriteInt32LittleEndian(oversize.AsSpan(8), -10_001);
        Reject(oversize, "DIB above the image pixel limit");
        BinaryPrimitives.WriteInt32LittleEndian(oversize.AsSpan(8), int.MinValue);
        Reject(oversize, "DIB with overflowing signed height");

        var alphaSource = MakeDib(topDown: true, colorCount: 0);
        BinaryPrimitives.WriteUInt16LittleEndian(alphaSource.AsSpan(14), 32);
        using var otherFormat = new MemoryStream(alphaSource);
        if (ClipboardDib.TryDecodeBgr24(otherFormat) is not null)
            throw new InvalidOperationException("The 24-bit path must leave 32-bit clipboard images to WPF.");

        Console.WriteLine("PASS native 24-bit clipboard DIB preserves pixel colors and opaque alpha, and bounds malformed data");
    }

    private static void VerifyPixels(bool topDown, int colorCount)
    {
        using var dib = new MemoryStream(MakeDib(topDown, colorCount));
        dib.Position = 13;
        var source = ClipboardDib.TryDecodeBgr24(dib)
            ?? throw new InvalidOperationException("A valid 24-bit clipboard DIB was not recognized.");
        if (!source.IsFrozen || source.Format != PixelFormats.Bgr24 || dib.Position != 13)
            throw new InvalidOperationException("DIB decoding changed the source stream position or pixel format.");

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var png = new MemoryStream();
        encoder.Save(png);
        png.Position = 0;
        var copy = new PngBitmapDecoder(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var bgra = new FormatConvertedBitmap(copy, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[Width * Height * 4];
        bgra.CopyPixels(pixels, Width * 4, 0);
        VerifyRow(pixels.AsSpan(0, Width * 4), TopRow);
        VerifyRow(pixels.AsSpan(Width * 4), BottomRow);
    }

    private static void VerifyRow(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
    {
        for (var x = 0; x < Width; x++)
        {
            if (!actual.Slice(x * 4, 3).SequenceEqual(expected.Slice(x * 3, 3)) || actual[x * 4 + 3] != 255)
                throw new InvalidOperationException("Clipboard DIB padding, orientation, or opaque color did not survive PNG encoding.");
        }
    }

    private static byte[] MakeDib(bool topDown, int colorCount)
    {
        var offset = 40 + colorCount * 4;
        var bytes = new byte[offset + Stride * Height];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), Width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), topDown ? -Height : Height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), colorCount);
        Array.Fill(bytes, (byte)0xE7, 40, bytes.Length - 40);
        TopRow.CopyTo(bytes.AsSpan(offset + (topDown ? 0 : Stride)));
        BottomRow.CopyTo(bytes.AsSpan(offset + (topDown ? Stride : 0)));
        return bytes;
    }

    private static void Reject(byte[] bytes, string scenario)
    {
        using var dib = new MemoryStream(bytes);
        try { _ = ClipboardDib.TryDecodeBgr24(dib); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException($"{scenario} was not rejected safely.");
    }
}
