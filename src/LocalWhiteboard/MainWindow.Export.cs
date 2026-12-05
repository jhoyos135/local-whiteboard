using System.IO;
using System.Collections.Immutable;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;
using Microsoft.Win32;
using Page = LocalWhiteboard.Core.Page;

namespace LocalWhiteboard;

public partial class MainWindow
{
    private long recoveryExportedAt = -1;

    private async Task ExportNotebookAsync()
    {
        if (database is not { } db)
            return;
        Board.CommitGesture();
        await FlushCurrentAsync();
        var picker = SaveNotebookFile("Export editable notebook", notebook?.Title ?? "Notebook");
        if (picker is null)
            return;
        CheckExternalSnapshotPath(picker);
        await Task.Run(() => db.Export(picker));
    }

    private async Task ExportRecoveryAsync()
    {
        if (writer is not { } queue)
            return;
        Board.CommitGesture();
        StoreViewport();
        var revision = notebook?.Revision ?? -1;
        var picker = SaveNotebookFile("Save recovery copy", $"{notebook?.Title ?? "Notebook"} (recovery)");
        if (picker is null)
            return;
        CheckExternalSnapshotPath(picker);
        holdForRecovery = true;
        RefreshStatus();
        try
        {
            await queue.ExportRecoveryAsync(picker, unqueuedWrite);
            recoveryExportedAt = revision;
            MessageBox.Show(this, "Recovery copy saved. Import it from the library to inspect or continue with the recovered notebook.", "Local Whiteboard");
        }
        finally
        {
            holdForRecovery = false;
            RefreshStatus();
        }
    }

    private string? SaveNotebookFile(string title, string suggested) =>
        PickDestination(title, "Editable whiteboard notebook (*.lwb)|*.lwb", "lwb", suggested);

    private string? PickDestination(string title, string filter, string extension, string suggested)
    {
        var illegal = Path.GetInvalidFileNameChars().ToHashSet();
        var filename = new string(suggested.Select(c => illegal.Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        var dialog = new SaveFileDialog
        {
            Title = title, Filter = filter, DefaultExt = extension, AddExtension = true,
            OverwritePrompt = true, FileName = filename
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void CheckExternalSnapshotPath(string destination)
    {
        var managed = Path.GetFullPath(Path.Combine(dataRoot, "Notebooks")) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(destination).StartsWith(managed, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a location outside the managed Notebooks folder for a snapshot.");
    }

    private async Task ManageBackupsAsync(LibraryEntry? selectedEntry = null)
    {
        var db = database;
        var entry = selectedEntry ?? (NotebookList.SelectedItem as NotebookRow)?.Entry;
        var id = notebook?.Id ?? entry?.Id ?? lastOpenedId;
        if (id is null)
        {
            await RestoreFromFileAsync();
            return;
        }
        var backups = await Task.Run(() => library.ListBackups(id.Value));
        var dialog = new FormWindow(this, "Backups and recovery", 600);
        dialog.AddNote("Automatic backup limit: 2 GiB across the library. Manual snapshots and pre-migration copies have separate retention.");
        if (entry?.Error is { } problem)
            dialog.AddNote($"This notebook needs recovery. {problem}");
        var action = "";
        if (entry?.Error is not null || db is not null && hasDamagedRecovery)
            dialog.AddAction("Preserve damaged database files", () => { action = "preserve"; dialog.DialogResult = true; });
        if (entry?.Error is null)
        {
            dialog.AddAction("Create a manual backup", () => { action = "backup"; dialog.DialogResult = true; });
            dialog.AddAction("Save a backup to another location…", () => { action = "external"; dialog.DialogResult = true; });
        }
        dialog.AddAction("Restore an external backup file…", () => { action = "externalRestore"; dialog.DialogResult = true; });
        var snapshotLabels = backups.Select((backup, index) =>
            $"{index + 1}. {backup.CreatedUtc.ToLocalTime():G}   {backup.Kind}   {backup.Bytes / (1024.0 * 1024):N2} MiB").ToArray();
        ComboBox? snapshots = null;
        if (snapshotLabels.Length > 0)
        {
            snapshots = dialog.AddChoice("Managed snapshots", snapshotLabels, 0);
            dialog.AddAction("Restore selected snapshot as a new notebook", () => { action = "restore"; dialog.DialogResult = true; });
            dialog.AddAction("Delete selected snapshot…", () => { action = "delete"; dialog.DialogResult = true; });
        }
        else
            dialog.AddNote("No managed snapshots were found for this notebook.");
        if (!dialog.Run("Close"))
            return;
        var selectedIndex = snapshots?.SelectedIndex ?? -1;
        var selectedSnapshot = selectedIndex >= 0 ? backups[selectedIndex] : null;
        switch (action)
        {
            case "preserve":
                var preserved = await Task.Run(() => library.PreserveDamagedCopy(id.Value));
                MessageBox.Show(this, $"Database files preserved in\n{preserved}", "Local Whiteboard");
                break;
            case "backup":
            case "external":
                if (db is not null)
                {
                    Board.CommitGesture();
                    await FlushCurrentAsync();
                }
                var destination = action == "external" ? SaveNotebookFile("Save manual backup", $"{notebook?.Title ?? entry?.Title ?? "Notebook"} (backup)") : null;
                if (action == "external" && destination is null)
                    return;
                if (destination is not null)
                    CheckExternalSnapshotPath(destination);
                var saved = await Task.Run(() => (db ?? library.Open(id.Value)).Backup(destination));
                MessageBox.Show(this, $"Verified backup saved in\n{saved}", "Local Whiteboard");
                break;
            case "externalRestore": await RestoreFromFileAsync(); break;
            case "restore":
                if (selectedSnapshot?.Path is { } restorePath && await CloseEditorAsync())
                    await OpenDatabaseAsync(await Task.Run(() => library.RestoreBackup(restorePath)));
                break;
            case "delete":
                if (selectedSnapshot?.Path is { } deletePath &&
                    Confirm($"Delete the selected backup permanently?\n\n{snapshotLabels[selectedIndex]}"))
                    await Task.Run(() => library.DeleteBackup(id.Value, deletePath));
                break;
        }
    }

    private async Task RestoreFromFileAsync()
    {
        var dialog = new OpenFileDialog { Title = "Restore an external notebook backup", Filter = "Editable whiteboard notebook (*.lwb)|*.lwb" };
        if (dialog.ShowDialog(this) == true && await CloseEditorAsync())
            await OpenDatabaseAsync(await Task.Run(() => library.RestoreBackup(dialog.FileName)));
    }

    private async Task ExportPngAsync()
    {
        Board.CommitGesture();
        if (CurrentPage is not { } page || currentScene is not { } scene || database is not { } db)
            return;
        var canvas = page.Layout == PageLayout.Canvas;
        Rect? viewport = canvas ? SceneRenderer.ToRect(Board.VisibleContentBounds) : null;
        var selectedRegion = Board.SelectionBounds;
        var dialog = new FormWindow(this, canvas ? "Export canvas as PNG" : "Export page as PNG");
        var resolution = dialog.AddChoice("Resolution", canvas ? new[] { "Fit within 4,096 pixels", "96 DPI", "150 DPI", "300 DPI" }
            : new[] { "96 DPI", "150 DPI", "300 DPI" }, canvas ? 0 : 2);
        var background = dialog.AddChoice("Background", canvas ? new[] { "White", "Transparent" }
            : new[] { "White paper", "Transparent paper" }, 0);
        var firstArea = canvas ? "Visible canvas" : "Whole page";
        var area = dialog.AddChoice(canvas ? "Capture area" : "Area",
            selectedRegion is null ? new[] { firstArea } : new[] { firstArea, "Selected region" }, 0);
        if (!dialog.Run("Choose file"))
            return;
        var region = area.SelectedIndex == 1 && selectedRegion is { } bounds ? SceneRenderer.ToRect(bounds) : viewport;
        var frame = SceneRenderer.GetCaptureFrame(page, region);
        var dpi = canvas && resolution.SelectedIndex == 0 ? SceneRenderer.FitRasterDpi(frame, 4096, 300) :
            (resolution.SelectedIndex - (canvas ? 1 : 0)) switch { 0 => 96, 1 => 150, _ => 300 };
        _ = SceneRenderer.GetRasterFrame(page, region, dpi);
        var opaque = background.SelectedIndex == 0;
        var destination = PickDestination("Save PNG", "PNG image (*.png)|*.png", "png", page.Title);
        if (destination is null)
            return;
        var unsaved = new Dictionary<string, Asset>(uncommittedAssets);
        await Task.Run(() =>
        {
            var assets = DecodeOutputImages(db, scene.Elements, frame, unsaved, dpi);
            var image = SceneRenderer.RenderBitmap(page, scene.Elements, hash => assets.GetValueOrDefault(hash), region, dpi, opaque);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            var staging = destination + $".{Guid.NewGuid():N}.tmp";
            try
            {
                using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    encoder.Save(file);
                    file.Flush(flushToDisk: true);
                }
                File.Move(staging, destination, overwrite: true);
            }
            finally
            {
                if (File.Exists(staging))
                    File.Delete(staging);
            }
        });
    }

    private async Task PrintAsync()
    {
        Board.CommitGesture();
        if (CurrentPage is not { } page || currentScene is not { } scene || database is not { } db)
            return;
        var canvas = page.Layout == PageLayout.Canvas;
        Rect? viewport = canvas ? SceneRenderer.ToRect(Board.VisibleContentBounds) : null;
        var frame = SceneRenderer.GetCaptureFrame(page, viewport);
        var previewDpi = canvas ? SceneRenderer.FitRasterDpi(frame, 900, 48) : 48;
        var unsaved = new Dictionary<string, Asset>(uncommittedAssets);
        var preview = await Task.Run(() =>
        {
            _ = SceneRenderer.GetRasterFrame(page, viewport, previewDpi);
            var assets = DecodeOutputImages(db, scene.Elements, frame, unsaved, previewDpi);
            return SceneRenderer.RenderBitmap(page, scene.Elements, hash => assets.GetValueOrDefault(hash), viewport, previewDpi);
        });
        var previewDialog = new FormWindow(this, "Print preview", 650, allowResize: true);
        var width = page.Width / 96;
        var height = page.Height / 96;
        previewDialog.AddNote(canvas ? $"{page.Title}   ·   Capture area is the visible canvas. Fit uses the selected paper and printer margins."
            : $"{page.Title}   ·   {width:0.##} × {height:0.##} inches. Fit uses the selected paper and printer margins.");
        var scaleChoice = previewDialog.AddChoice("Print scale", new[] { "Fit to printable area", "Actual size" }, 0);
        previewDialog.AddVisual(new Border
        {
            Height = 430, Background = Brushes.Gainsboro, Margin = new Thickness(0, 0, 0, 8),
            Child = new Image { Source = preview, Stretch = Stretch.Uniform, Margin = new Thickness(10) }
        });
        if (!previewDialog.Run("Print…"))
            return;
        var mode = scaleChoice.SelectedIndex == 1 ? PrintScale.ActualSize : PrintScale.FitToPrintableArea;
        var printer = new PrintDialog();
        printer.PrintTicket ??= new PrintTicket();
        PagePrinting.ApplyPageSettings(printer.PrintTicket, page, viewport);
        if (printer.ShowDialog() != true)
            return;
        var ticket = printer.PrintTicket;
        PrintCapabilities? capabilities = null;
        try { capabilities = printer.PrintQueue?.GetPrintCapabilities(ticket); }
        catch (PrintSystemException)
        {
            // A driver can accept jobs without returning usable capabilities. Fall back to the ticket.
        }
        var layout = PagePrinting.CalculateLayout(page, ticket, capabilities, mode, viewport);
        var resolution = ticket?.PageResolution;
        const int maxPrintImageDpi = 300;
        var imageDpi = Math.Clamp(Math.Max(resolution?.X ?? maxPrintImageDpi, resolution?.Y ?? maxPrintImageDpi),
            96, maxPrintImageDpi);
        var printFrame = layout.VisibleSource();
        var visible = scene.Elements.Where(element => element.Image is null || SceneRenderer.ImageIntersectsFrame(element, printFrame))
            .ToImmutableArray();
        var printAssets = await Task.Run(() => DecodeOutputImages(db, visible, printFrame, unsaved, imageDpi * layout.Scale));
        var document = PagePrinting.CreateDocument(page, visible, printAssets, layout);
        printer.PrintDocument(document.DocumentPaginator, $"Local Whiteboard - {page.Title}");
    }

    private static Dictionary<string, BitmapSource> DecodeOutputImages(NotebookDatabase db, ImmutableArray<Element> elements,
        Rect frame, IReadOnlyDictionary<string, Asset> unsaved, double dpi) =>
        EmbeddedImageDecoder.DecodeForOutput(elements, frame, dpi, hash => unsaved.GetValueOrDefault(hash) ?? db.LoadAsset(hash)
            ?? throw new InvalidDataException("An embedded image could not be read."));
}
