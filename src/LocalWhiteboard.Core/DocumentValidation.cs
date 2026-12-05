using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace LocalWhiteboard.Core;

public static class DocumentValidation
{
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];
    public const int MaxAssetBytes = 50 * 1024 * 1024;
    public const long MaxAssetPixels = 100_000_000;
    public const int MaxImageDimension = 65_535;
    public const int MaxPages = 10_000;
    public const int MaxElementsPerPage = 100_000;
    public const int MaxInkPointsPerStroke = 1_000_000;
    public const int MaxInkPointsPerPage = 3_000_000;
    public const double MaxPosition = 1_000_000;

    public static void ValidateNotebook(Notebook notebook)
    {
        Require(notebook is not null && notebook.Id != Guid.Empty && TitleIsValid(notebook.Title) &&
            notebook.Revision >= 0 && !notebook.Pages.IsDefault && notebook.Pages.Length <= MaxPages,
            "Notebook metadata is invalid.");

        var ids = new HashSet<Guid>();
        var lastPageFound = notebook.LastPageId is null;
        foreach (var page in notebook.Pages)
        {
            ValidatePage(page);
            Require(ids.Add(page.Id), "The notebook contains duplicate page IDs.");
            if (page.Id == notebook.LastPageId && page.DeletedAt is null)
                lastPageFound = true;
        }
        Require(lastPageFound, "The notebook's last page is missing or in Trash.");
    }

    public static void ValidatePage(Page page)
    {
        Require(page is not null && page.Id != Guid.Empty && TitleIsValid(page.Title) &&
            InRange(page.Width, 1, 10_000) && InRange(page.Height, 1, 10_000) &&
            Enum.IsDefined(page.Background) && Enum.IsDefined(page.Layout),
            "Page metadata is invalid.");

        if (page.Viewport is { } view)
            Require(InRange(view.Zoom, 0.1, 8) && PositionIsValid(view.PanX) && PositionIsValid(view.PanY),
                "The saved viewport is invalid.");
    }

    public static void ValidateScene(Scene scene)
    {
        Require(scene is not null && scene.PageId != Guid.Empty && !scene.Elements.IsDefault &&
            scene.Elements.Length <= MaxElementsPerPage, "Page content is invalid or exceeds the object limit.");

        var ids = new HashSet<Guid>();
        var pointCount = 0;
        foreach (var element in scene.Elements)
        {
            ValidateElement(element);
            Require(ids.Add(element.Id), "The page contains duplicate object IDs.");
            pointCount += element.Ink?.Points.Length ?? 0;
            Require(pointCount <= MaxInkPointsPerPage, "The page exceeds the ink point limit.");
        }
    }

    public static void ValidateElement(Element element)
    {
        Require(element is not null && element.Id != Guid.Empty && Enum.IsDefined(element.Kind) &&
            PositionIsValid(element.Bounds.X) && PositionIsValid(element.Bounds.Y) &&
            InRange(element.Bounds.Width, 0, 1_000_000) && InRange(element.Bounds.Height, 0, 1_000_000) &&
            IsSupportedTransform(element.Transform), "An object's bounds, type, or transform is invalid.");

        var payloadCount = (element.Ink is null ? 0 : 1) + (element.Image is null ? 0 : 1) +
            (element.Text is null ? 0 : 1) + (element.Shape is null ? 0 : 1);
        Require(payloadCount == 1, "An object must contain exactly one typed payload.");

        switch (element.Kind)
        {
            case ElementKind.Ink:
                var ink = element.Ink;
                Require(ink is not null && ink.BrushVersion == 1 && !ink.Points.IsDefaultOrEmpty &&
                    ink.Points.Length <= MaxInkPointsPerStroke && InRange(ink.Width, 0.05, 1000) &&
                    InRange(ink.Smoothing, 0, 1), "A stroke contains an unsupported brush or invalid samples.");
                foreach (var point in ink.Points)
                {
                    Require(PositionIsValid(point.X) && PositionIsValid(point.Y) &&
                        InRange(point.Pressure, 0, 1) && ValidOptionalTilt(point.TiltX) &&
                        ValidOptionalTilt(point.TiltY), "An ink sample is invalid.");
                }
                break;
            case ElementKind.Image:
                var image = element.Image;
                Require(image is not null && IsAssetHash(image.AssetHash) && InRange(image.Opacity, 0, 1) &&
                    element.Bounds.Width > 0 && element.Bounds.Height > 0, "An image object is invalid.");
                break;
            case ElementKind.Text:
                var text = element.Text;
                Require(text is not null && text.Value is not null && text.Value.Length <= 100_000 &&
                    !string.IsNullOrWhiteSpace(text.FontFamily) && text.FontFamily.Length <= 150 &&
                    Enum.IsDefined(text.Alignment) && InRange(text.Size, 1, 1000) && element.Bounds.Width > 0 &&
                    element.Bounds.Height > 0, "A text object is invalid.");
                break;
            default:
                Require(element.Shape is not null && InRange(element.Shape.Width, 0.05, 1000),
                    "A shape object has an invalid outline.");
                break;
        }
    }

    public static bool IsAssetHash(string? value)
    {
        if (value is null || value.Length != 64)
            return false;

        foreach (var digit in value)
            if (digit is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        return true;
    }

    public static void ValidateAsset(Asset asset)
    {
        Require(asset is not null && IsAssetHash(asset.Hash) && asset.Bytes is not null,
            "The embedded image record is invalid.");

        var dimensions = ReadImageHeader(asset.Bytes);
        Require(dimensions.MimeType == asset.MimeType && dimensions.Width == asset.Width &&
            dimensions.Height == asset.Height, "The embedded image dimensions or type do not match its metadata.");
        Require(string.Equals(Convert.ToHexStringLower(SHA256.HashData(asset.Bytes)), asset.Hash,
            StringComparison.Ordinal), "The embedded image checksum does not match its bytes.");
    }

    public static (string MimeType, int Width, int Height) ReadImageHeader(ReadOnlySpan<byte> bytes)
    {
        Require(bytes.Length is >= 4 and <= MaxAssetBytes, "Images must be 50 MiB or smaller.");

        if (bytes.Length >= 24 && bytes[..8].SequenceEqual(PngSignature) &&
            bytes.Slice(12, 4).SequenceEqual("IHDR"u8) && BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) == 13)
        {
            var width = BinaryPrimitives.ReadInt32BigEndian(bytes[16..]);
            var height = BinaryPrimitives.ReadInt32BigEndian(bytes[20..]);
            return CheckImageDimensions("image/png", width, height);
        }

        if (bytes[0] == 0xff && bytes[1] == 0xd8)
        {
            var offset = 2;
            while (offset < bytes.Length && bytes[offset++] == 0xff)
            {
                while (offset < bytes.Length && bytes[offset] == 0xff)
                    offset++;
                if (offset >= bytes.Length)
                    break;

                var marker = bytes[offset++];
                if (marker is 0x00 or 0xd9 or 0xda || bytes.Length - offset < 2)
                    break;
                if (marker == 1 || marker is >= 0xd0 and <= 0xd7)
                    continue;

                var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
                if (length < 2 || length > bytes.Length - offset)
                    break;

                if (length >= 8 && marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 or 0xc5 or 0xc6 or 0xc7 or
                    0xc9 or 0xca or 0xcb or 0xcd or 0xce or 0xcf)
                {
                    var height = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 3)..]);
                    var width = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 5)..]);
                    return CheckImageDimensions("image/jpeg", width, height);
                }
                offset += length;
            }
        }

        throw new InvalidDataException("The file does not contain a supported PNG or JPEG image header.");
    }

    private static (string MimeType, int Width, int Height) CheckImageDimensions(string type, int width, int height)
    {
        Require(width is > 0 and <= MaxImageDimension && height is > 0 and <= MaxImageDimension &&
            (long)width * height <= MaxAssetPixels, "Images must be at most 100 megapixels and 65,535 pixels per side.");
        return (type, width, height);
    }

    private static bool TitleIsValid(string? title) => !string.IsNullOrWhiteSpace(title) && title.Length <= 250;
    private static bool InRange(double value, double min, double max) => value >= min && value <= max;
    private static bool PositionIsValid(double value) => InRange(value, -MaxPosition, MaxPosition);
    private static bool ValidOptionalTilt(float? value) => value is null || InRange(value.Value, -360, 360);

    public static bool IsSupportedTransform(ElementTransform value) =>
        InRange(value.M11, -10_000, 10_000) && InRange(value.M12, -10_000, 10_000) &&
        InRange(value.M21, -10_000, 10_000) && InRange(value.M22, -10_000, 10_000) &&
        PositionIsValid(value.OffsetX) && PositionIsValid(value.OffsetY) && value.TryInvert(out _);

    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}
