using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;
using Microsoft.Win32;
using Page = LocalWhiteboard.Core.Page;
using TextAlignment = LocalWhiteboard.Core.TextAlignment;

namespace LocalWhiteboard;

public partial class MainWindow
{
    private const string ElementClipboardFormat = "LocalWhiteboard.Elements.v1";
    private const int ClipboardAssetLimit = 200;
    private const int ClipboardCharacterLimit = 80 * 1024 * 1024;
    private static readonly SemaphoreSlim ThumbnailSlots = new(2);
    private ImmutableArray<Asset> pendingClipboardAssets;

    private BitmapSource? ResolveImage(string hash) => previews.GetValueOrDefault(hash);

    private void EditTextAt(PointD position, Element? existing, string? suggestedText = null)
    {
        if (!EnsureEditable() || currentScene is not { } scene || CurrentPage is not { } page || existing?.Locked == true)
            return;
        var text = existing?.Text ?? new TextData(suggestedText ?? "", 24, Board.InkColor);
        var dialog = new FormWindow(this, existing is null ? "Insert text box" : "Edit text box", 520, allowResize: true);
        var body = dialog.AddText("Text", text.Value, multiline: true, maximumLength: 20_000);
        var size = dialog.AddText("Font size (DIP)", text.Size.ToString(CultureInfo.CurrentCulture));
        var hex = dialog.AddText("Text color (RGB or ARGB)", $"#{text.Color:X8}", maximumLength: 9);
        var alignment = dialog.AddChoice("Alignment", Enum.GetNames<TextAlignment>(), (int)text.Alignment);
        if (!dialog.Run(existing is null ? "Insert" : "Apply", () =>
                string.IsNullOrWhiteSpace(body.Text) ? "Enter text for the box." :
                !TryNumber(size.Text, 6, 288, out _) ? "Enter a size between 6 and 288." :
                !TryColor(hex.Text, out _) ? "Enter a hexadecimal color such as #285AC4." : null))
            return;
        TryNumber(size.Text, 6, 288, out var width);
        TryColor(hex.Text, out var color);
        var updatedText = text with { Value = body.Text, Size = width, Color = color, Alignment = (TextAlignment)alignment.SelectedIndex };
        var element = existing is not null
            ? existing with { Text = updatedText }
            : new Element(Guid.NewGuid(), ElementKind.Text, Place(page, position, 280, 128), ElementTransform.Identity, Text: updatedText);
        var elements = existing is not null ? scene.Elements.Replace(existing, element) : scene.Elements.Add(element);
        ApplySceneEdit(existing is null ? "Insert text" : "Edit text", scene with { Elements = elements });
        Board.SelectElements([element.Id]);
        Board.Focus();
    }

    private void AddShapeWithKeyboard()
    {
        if (!EnsureEditable() || currentScene is not { } scene || CurrentPage is not { } page)
            return;
        var kinds = new[] { ElementKind.Line, ElementKind.Arrow, ElementKind.Rectangle, ElementKind.Ellipse };
        var dialog = new FormWindow(this, "Insert shape");
        var shape = dialog.AddChoice("Shape", kinds, 2);
        if (!dialog.Run("Insert"))
            return;
        var kind = kinds[shape.SelectedIndex];
        var element = new Element(Guid.NewGuid(), kind, Place(page, Board.VisibleCenter, 160, 90),
            ElementTransform.Identity, Shape: new ShapeData(Board.InkColor, Board.StrokeWidth));
        ApplySceneEdit("Insert shape", scene with { Elements = scene.Elements.Add(element) });
        Board.SelectElements([element.Id]);
        Board.Focus();
    }

    private void TransformSelected()
    {
        if (!EnsureEditable() || Board.SelectionBounds is not { } selected)
            return;
        var dialog = new FormWindow(this, "Transform selection");
        var x = dialog.AddText("Move horizontally (DIP)", "0");
        var y = dialog.AddText("Move vertically (DIP)", "0");
        var scaleX = dialog.AddText("Width (%)", "100");
        var scaleY = dialog.AddText("Height (%)", "100");
        var rotation = dialog.AddText("Rotation (degrees)", "0");
        if (!dialog.Run("Apply", () =>
            TryNumber(x.Text, -10_000, 10_000, out _) && TryNumber(y.Text, -10_000, 10_000, out _) &&
            TryNumber(scaleX.Text, 1, 1000, out _) && TryNumber(scaleY.Text, 1, 1000, out _) &&
            TryNumber(rotation.Text, -360, 360, out _) ? null : "Enter valid numeric values. Scale must be 1–1000% and rotation −360–360°." ))
            return;
        var middle = new PointD(selected.X + selected.Width / 2, selected.Y + selected.Height / 2);
        var transform = ElementTransform.Scale(ParseNumber(scaleX.Text) / 100, ParseNumber(scaleY.Text) / 100, middle)
            .Then(ElementTransform.Rotation(ParseNumber(rotation.Text), middle))
            .Then(ElementTransform.Translation(ParseNumber(x.Text), ParseNumber(y.Text)));
        Board.TransformSelection(transform);
        Board.Focus();
    }

    private static bool TryNumber(string value, double minimum, double maximum, out double result) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out result) && double.IsFinite(result) && result >= minimum && result <= maximum;

    private static double ParseNumber(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.CurrentCulture);

    private static Bounds Place(Page page, PointD point, double width, double height)
    {
        if (page.Layout == PageLayout.Canvas)
        {
            const double limit = DocumentValidation.MaxPosition;
            return new Bounds(Math.Clamp(point.X, -limit, limit - width),
                Math.Clamp(point.Y, -limit, limit - height), width, height);
        }
        width = Math.Min(width, page.Width);
        height = Math.Min(height, page.Height);
        return new Bounds(Math.Clamp(point.X, 0, page.Width - width), Math.Clamp(point.Y, 0, page.Height - height), width, height);
    }

    private async Task PickImagesAsync()
    {
        if (!EnsureEditable())
            return;
        var picker = new OpenFileDialog
        {
            Title = "Insert PNG or JPEG images", Filter = "PNG and JPEG images|*.png;*.jpeg;*.jpg", Multiselect = true
        };
        if (picker.ShowDialog(this) == true)
            await AddImageFilesAsync(picker.FileNames);
    }

    private void BoardDragOver(object sender, DragEventArgs e)
    {
        e.Effects = Board.CanEdit && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void BoardDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || !EnsureEditable())
            return;
        e.Handled = true;
        var location = Board.GetPagePosition(e.GetPosition(Board));
        await ReportErrors(() => AddImageFilesAsync(paths, location));
    }

    private async Task AddImageFilesAsync(string[] paths, PointD? location = null)
    {
        if (database is not { } source || currentScene?.PageId is not { } pageId)
            return;
        if (paths.Length > 12)
            throw new InvalidDataException("Insert up to 12 images per action.");
        var incoming = await Task.Run(() =>
        {
            var images = new List<(Asset Asset, BitmapSource Preview)>();
            long compressedBytes = 0;
            foreach (var path in paths)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is < 16 or > DocumentValidation.MaxAssetBytes)
                    throw new InvalidDataException("Choose a PNG or JPEG image up to 50 MiB, or resize the original before inserting it.");
                compressedBytes += stream.Length;
                if (compressedBytes > 160L * 1024 * 1024)
                    throw new InvalidDataException("The selected images exceed the 160 MiB per-action limit. Insert them in smaller batches.");
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                var asset = MakeAsset(bytes);
                images.Add((asset, EmbeddedImageDecoder.Decode(asset, 1600)));
            }
            return images;
        });
        if (await WaitToApplyContentAsync(source, pageId))
            AddImages(incoming, location);
    }

    private static Asset MakeAsset(byte[] bytes)
    {
        var (mime, width, height) = DocumentValidation.ReadImageHeader(bytes);
        return Asset.Create(mime, width, height, bytes);
    }

    private void AddImages(IReadOnlyList<(Asset Asset, BitmapSource Preview)> images, PointD? location = null)
    {
        if (images.Count == 0 || currentScene is not { } scene || CurrentPage is not { } page)
            return;
        var added = ImmutableArray.CreateBuilder<Element>();
        var point = location ?? Board.VisibleCenter;
        var maxWidth = page.Layout == PageLayout.Canvas ? 420 : Math.Min(420, page.Width * .7);
        var maxHeight = page.Layout == PageLayout.Canvas ? 420 : Math.Min(420, page.Height * .7);
        foreach (var (asset, preview) in images)
        {
            var scale = Math.Min(1, Math.Min(maxWidth / asset.Width, maxHeight / asset.Height));
            var bounds = Place(page, point, asset.Width * scale, asset.Height * scale);
            added.Add(new Element(Guid.NewGuid(), ElementKind.Image, bounds, ElementTransform.Identity, Image: new ImageData(asset.Hash)));
            previews[asset.Hash] = preview;
            point = new PointD(point.X + 20, point.Y + 20);
        }
        ApplySceneEdit("Insert image", scene with { Elements = scene.Elements.AddRange(added) },
            images.Select(pair => pair.Asset).DistinctBy(asset => asset.Hash).ToImmutableArray());
        Board.SelectElements(added.Select(element => element.Id));
        Board.Focus();
    }

    private async Task CopyAsync()
    {
        var selected = Board.SelectedElements.ToImmutableArray();
        if (!selected.IsEmpty && database is { } db)
            Clipboard.SetDataObject(await PrepareClipboardAsync(db, selected), copy: true);
    }

    private async Task CutAsync()
    {
        if (!EnsureEditable() || database is not { } db || currentScene is not { } source)
            return;

        var selected = Board.SelectedElements;
        var unlocked = selected.Where(element => !element.Locked).ToImmutableArray();
        if (unlocked.IsEmpty)
            return;

        var data = await PrepareClipboardAsync(db, unlocked);
        if (!IsCurrentEditor(db, source.PageId) || Board.IsGestureActive || !EnsureEditable() ||
            !ReferenceEquals(currentScene, source) || !selected.SequenceEqual(Board.SelectedElements))
            return;

        Clipboard.SetDataObject(data, copy: true);
        Board.DeleteSelection();
    }

    private async Task<DataObject> PrepareClipboardAsync(NotebookDatabase db, ImmutableArray<Element> selected)
    {
        var unsaved = new Dictionary<string, Asset>(uncommittedAssets);
        var serialized = await Task.Run(() =>
        {
            var hashes = ImageHashes(selected).ToArray();
            if (hashes.Length > ClipboardAssetLimit)
                throw new InvalidDataException("The selection has too many embedded images for the clipboard.");

            var assets = hashes.Select(hash => unsaved.GetValueOrDefault(hash) ?? db.LoadAsset(hash)
                ?? throw new InvalidDataException("An image referenced by the selection could not be read.")).ToImmutableArray();
            if (assets.Sum(asset => (long)asset.Bytes.Length) > 50L * 1024 * 1024)
                throw new InvalidDataException("The selection is too large for the clipboard. Copy fewer images at once.");

            var json = JsonSerializer.Serialize(new ClipboardContent(1, selected, assets));
            if (json.Length > ClipboardCharacterLimit)
                throw new InvalidDataException("The selection is too large for the clipboard. Copy fewer objects at once.");
            return json;
        });
        var data = new DataObject();
        data.SetData(ElementClipboardFormat, serialized);
        if (selected.Length == 1)
        {
            if (selected[0].Text is { } text)
                data.SetText(text.Value);
            if (selected[0].Image is { } image && ResolveImage(image.AssetHash) is { } preview)
                data.SetImage(preview);
        }
        return data;
    }

    private async Task PasteAsync()
    {
        if (!EnsureEditable() || database is not { } editor || currentScene?.PageId is not { } pageId)
            return;
        if (Clipboard.GetDataObject() is not { } data)
            return;
        if (data.GetData(ElementClipboardFormat, autoConvert: false) is string json)
        {
            var (payload, bitmaps) = await Task.Run(() => ReadClipboardContent(json));
            if (!await WaitToApplyContentAsync(editor, pageId))
                return;
            foreach (var (hash, bitmap) in bitmaps)
                previews[hash] = bitmap;
            pendingClipboardAssets = payload.Assets;
            try { Board.PasteElements(payload.Elements); }
            finally { pendingClipboardAssets = default; }
            return;
        }
        BitmapSource? source = null;
        if (ClipboardDib.IsPreferredBitmap(data.GetFormats(autoConvert: false)) &&
            data.GetData(DataFormats.Dib, autoConvert: false) is MemoryStream dib)
        {
            // WPF can synthesize a 32-bit bitmap with zero alpha from an opaque 24-bit DIB.
            source = await Task.Run(() => ClipboardDib.TryDecodeBgr24(dib));
            if (!IsCurrentEditor(editor, pageId))
                return;
        }
        if (source is null)
            data.TryGetData(DataFormats.Bitmap, autoConvert: true, out source);
        if (source is not null)
        {
            if ((long)source.PixelWidth * source.PixelHeight > DocumentValidation.MaxAssetPixels)
                throw new InvalidDataException("The clipboard bitmap exceeds 100 megapixels. Resize it before pasting.");
            if (!source.IsFrozen)
            {
                source = source.Clone();
                source.Freeze();
            }
            var incoming = await Task.Run(() =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using var bytes = new MemoryStream();
                encoder.Save(bytes);
                if (bytes.Length > DocumentValidation.MaxAssetBytes)
                    throw new InvalidDataException("The clipboard bitmap exceeds the 50 MiB encoded limit.");
                var asset = MakeAsset(bytes.ToArray());
                return (asset, EmbeddedImageDecoder.Decode(asset, 1600));
            });
            if (await WaitToApplyContentAsync(editor, pageId))
                AddImages([incoming]);
            return;
        }
        if (data.TryGetData(DataFormats.UnicodeText, autoConvert: false, out string? text) &&
            await WaitToApplyContentAsync(editor, pageId))
            EditTextAt(Board.VisibleCenter, null, text);
    }

    private async Task<bool> WaitToApplyContentAsync(NotebookDatabase editor, Guid pageId)
    {
        // Decoding can finish after a new stroke or another gesture has started.
        while (IsCurrentEditor(editor, pageId) && Board.IsGestureActive)
        {
            activeGestureEnded ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            await activeGestureEnded.Task;
        }
        return IsCurrentEditor(editor, pageId) && EnsureEditable();
    }

    private static (ClipboardContent Payload, Dictionary<string, BitmapSource> Bitmaps) ReadClipboardContent(string json)
    {
        if (json.Length > ClipboardCharacterLimit)
            throw new InvalidDataException("The clipboard data exceeds the supported size.");
        var payload = JsonSerializer.Deserialize<ClipboardContent>(json) ?? throw new InvalidDataException("The clipboard is empty.");
        if (payload.Version != 1 || payload.Elements.IsDefault || payload.Assets.IsDefault || payload.Assets.Length > ClipboardAssetLimit)
            throw new InvalidDataException("The clipboard contains an unsupported whiteboard selection.");
        DocumentValidation.ValidateScene(new Scene(Guid.NewGuid(), payload.Elements));
        var images = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        foreach (var asset in payload.Assets)
        {
            DocumentValidation.ValidateAsset(asset);
            if (!images.TryAdd(asset.Hash, EmbeddedImageDecoder.Decode(asset, 1600)))
                throw new InvalidDataException("The clipboard contains duplicate image assets.");
        }
        if (ImageHashes(payload.Elements).Any(hash => !images.ContainsKey(hash)))
            throw new InvalidDataException("The clipboard selection is missing an embedded image.");
        return (payload, images);
    }

    private bool IsCurrentEditor(NotebookDatabase source, Guid pageId) =>
        ReferenceEquals(database, source) && currentScene?.PageId == pageId;

    private static IEnumerable<string> ImageHashes(IEnumerable<Element> elements) =>
        elements.Where(element => element.Image is not null).Select(element => element.Image!.AssetHash).Distinct(StringComparer.Ordinal);

    private async Task LoadPagePreviewsAsync(NotebookDatabase db, Scene scene)
    {
        try
        {
            var missing = ImageHashes(scene.Elements).Where(hash => !previews.ContainsKey(hash)).ToArray();
            if (missing.Length == 0)
                return;
            var unsaved = new Dictionary<string, Asset>(uncommittedAssets);
            var images = await Task.Run(() => DecodeImages(missing, db, unsaved, 1600));
            if (db != database || currentScene?.PageId != scene.PageId)
                return;
            foreach (var (hash, bitmap) in images)
                previews[hash] = bitmap;
            Board.RefreshImages();
        }
        catch (Exception error)
        {
            if (db == database && currentScene?.PageId == scene.PageId)
                SelectionStatus.Text = $"Image preview unavailable ({error.GetType().Name})";
        }
    }

    private static Dictionary<string, BitmapSource> DecodeImages(IEnumerable<string> hashes, NotebookDatabase db,
        IReadOnlyDictionary<string, Asset>? unsaved, int maxSide)
    {
        var result = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        foreach (var hash in hashes)
        {
            var asset = unsaved?.GetValueOrDefault(hash) ?? db.LoadAsset(hash)
                ?? throw new InvalidDataException("An embedded image could not be read.");
            result[hash] = EmbeddedImageDecoder.Decode(asset, maxSide);
        }
        return result;
    }

    private void NotebookCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NotebookRow row })
            _ = LoadCoverAsync(row);
    }

    private void NotebookCardChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is NotebookRow row && sender is FrameworkElement { IsLoaded: true })
            _ = LoadCoverAsync(row);
    }

    private void PageCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PageRow row })
            _ = LoadPageThumbnailAsync(row);
    }

    private void PageCardChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is PageRow row && sender is FrameworkElement { IsLoaded: true })
            _ = LoadPageThumbnailAsync(row);
    }

    private async Task LoadCoverAsync(NotebookRow row)
    {
        if (row.Entry.Error is not null || row.Entry.DeletedAt is not null || row.Loading || row.Cover is not null)
            return;
        row.Loading = true;
        await ThumbnailSlots.WaitAsync();
        try
        {
            row.Cover = await Task.Run(() =>
            {
                var db = library.Open(row.Entry.Id);
                var page = db.Load().Pages.FirstOrDefault(page => page.DeletedAt is null);
                return page is null ? null : MakeThumbnail(db, page, db.LoadPage(page.Id), null);
            });
        }
        catch (Exception) { }
        finally
        {
            row.Loading = false;
            ThumbnailSlots.Release();
        }
    }

    private async Task LoadPageThumbnailAsync(PageRow row)
    {
        if (database is not { } db || row.Loading || row.Cover is not null)
            return;
        row.Loading = true;
        var generation = row.Generation;
        await ThumbnailSlots.WaitAsync();
        try
        {
            if (db != database || generation != row.Generation || !PageList.Items.Contains(row))
                return;
            var page = notebook?.Pages.FirstOrDefault(candidate => candidate.Id == row.Page.Id) ?? row.Page;
            var scene = sceneCache.GetValueOrDefault(page.Id);
            var assets = new Dictionary<string, Asset>(uncommittedAssets);
            var thumbnail = await Task.Run(() => MakeThumbnail(db, page, scene ?? db.LoadPage(page.Id), assets));
            if (db == database && generation == row.Generation)
                row.Cover = thumbnail;
        }
        catch (Exception) { }
        finally
        {
            row.Loading = false;
            ThumbnailSlots.Release();
        }
    }

    private static BitmapSource MakeThumbnail(NotebookDatabase db, Page page, Scene scene, IReadOnlyDictionary<string, Asset>? assets)
    {
        if (page.Layout == PageLayout.Canvas)
            return MakeCanvasThumbnail(db, page, scene, assets);
        var images = DecodeImages(ImageHashes(scene.Elements), db, assets, 180);
        return SceneRenderer.RenderBitmap(page, scene.Elements, hash => images.GetValueOrDefault(hash),
            dpi: Math.Max(10, 96 * 168 / Math.Max(page.Width, page.Height)));
    }

    private static BitmapSource MakeCanvasThumbnail(NotebookDatabase db, Page page, Scene scene,
        IReadOnlyDictionary<string, Asset>? assets)
    {
        var frame = SceneRenderer.GetCanvasThumbnailFrame(scene.Elements);
        if (frame.IsEmpty)
        {
            var blank = SceneRenderer.PageRect(page);
            return SceneRenderer.RenderBitmap(page with { Background = PaperBackground.Blank }, [], _ => null, blank,
                SceneRenderer.FitRasterDpi(blank, 168, 96));
        }

        const int imageSide = 168;
        const int maxImages = 32;
        long remainingBytes = 24L * 1024 * 1024;
        var dpi = SceneRenderer.FitRasterDpi(frame, imageSide, 96);
        var images = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        var visibleImageHashes = ImageHashes(scene.Elements.Where(element =>
        {
            if (element.Image is null)
                return false;
            var bounds = DocumentGeometry.GetWorldBounds(element);
            return Math.Max(bounds.Width, bounds.Height) * dpi / 96 >= 1;
        }));
        foreach (var hash in visibleImageHashes.Take(maxImages))
        {
            if ((assets?.GetValueOrDefault(hash) ?? db.LoadAsset(hash)) is not { } asset)
                continue;
            // The decoded bitmap can retain its source stream, so include its encoded bytes in the budget.
            var bytes = asset.Bytes.LongLength + imageSide * imageSide * 8;
            if (bytes > remainingBytes)
                continue;
            images[hash] = EmbeddedImageDecoder.Decode(asset, imageSide);
            remainingBytes -= bytes;
        }
        return SceneRenderer.RenderBitmap(page, scene.Elements, hash => images.GetValueOrDefault(hash), frame, dpi);
    }

    private async void InvalidateThumbnail(Guid id)
    {
        var row = PageList.Items.Cast<PageRow>().FirstOrDefault(item => item.Page.Id == id);
        if (row is null)
            return;
        var generation = ++row.Generation;
        await Task.Delay(450);
        if (row.Generation != generation)
            return;
        var actual = PageList.Items.Cast<PageRow>().FirstOrDefault(item => item.Page.Id == id);
        if (actual is null || (row != actual && actual.Generation > 0))
            return;
        actual.Cover = null;
        while (actual.Loading && generation == row.Generation)
            await Task.Delay(100);
        if (generation == row.Generation && PageList.ItemContainerGenerator.ContainerFromItem(actual) is not null)
            await LoadPageThumbnailAsync(actual);
    }

    private sealed record ClipboardContent(int Version, ImmutableArray<Element> Elements, ImmutableArray<Asset> Assets);
}
