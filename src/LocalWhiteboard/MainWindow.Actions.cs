using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;
using Microsoft.Win32;
using Page = LocalWhiteboard.Core.Page;

namespace LocalWhiteboard;

public partial class MainWindow
{
    private readonly List<InkColorOption> colors =
    [
        new("Ink black", 0xFF192823), new("Forest", 0xFF17634F), new("Cobalt", 0xFF285AC4),
        new("Brick", 0xFFC13E43), new("Violet", 0xFF763C9B), new("Golden", 0xFFFFCE45),
        new("Pink", 0xFFEC76A5), new("Paper white", 0xFFFFFFFF)
    ];
    private BoardTool? toolBeforePan;

    private async void RunAction(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string action })
            await ReportErrors(() => ExecuteActionAsync(action, sender as Button));
    }

    private async Task ExecuteActionAsync(string action, Button? button = null)
    {
        if (closingEditor || holdForRecovery || switchingPage || openingEditor || libraryOperation)
            return;
        switch (action)
        {
            case "Library":
                if (await CloseEditorAsync())
                {
                    ChangePreferences(preferences with { LastNotebook = null });
                    await RefreshLibraryAsync();
                    NotebookList.Focus();
                }
                break;
            case "LibraryActions":
            case "PageActions":
                if (button?.ContextMenu is { } menu)
                {
                    menu.PlacementTarget = button;
                    menu.IsOpen = true;
                }
                break;
            case "OpenNotebook": await OpenSelectedNotebookAsync(); break;
            case "NewNotebook": await CreateNotebookAsync(); break;
            case "RenameNotebook": await RenameNotebookAsync(); break;
            case "DuplicateNotebook": await DuplicateNotebookAsync(); break;
            case "TrashNotebook": await TrashNotebookAsync(); break;
            case "RestoreNotebook":
                if (NotebookList.SelectedItem is NotebookRow deleted)
                    await RestoreNotebookAsync(deleted.Entry);
                break;
            case "ImportNotebook": await ImportNotebookAsync(); break;
            case "ManageBackups": await ManageBackupsAsync(); break;
            case "DataFolder":
                Process.Start(new ProcessStartInfo { FileName = dataRoot, UseShellExecute = true });
                break;
            case "Help": ShowHelp(); break;
            case "Exit": Close(); break;
            default:
                if (notebook is not null && !switchingPage)
                    await ExecuteEditorActionAsync(action);
                break;
        }
    }

    private async Task ExecuteEditorActionAsync(string action)
    {
        switch (action)
        {
            case "Save":
                Board.CommitGesture();
                await FlushCurrentAsync();
                break;
            case "Retry":
                writer?.Retry();
                await FlushCurrentAsync();
                break;
            case "ExportRecovery": await ExportRecoveryAsync(); break;
            case "ExportNotebook": await ExportNotebookAsync(); break;
            case "ExportPng": await ExportPngAsync(); break;
            case "Print": await PrintAsync(); break;
            case "AddPage": await AddPageAsync(); break;
            case "RenamePage": await RenamePageAsync(); break;
            case "DuplicatePage": await DuplicatePageAsync(); break;
            case "MoveUp": await MovePageAsync(-1); break;
            case "MoveDown": await MovePageAsync(1); break;
            case "PageSettings": await ChangePageSetupAsync(); break;
            case "TrashPage": await TrashPageAsync(); break;
            case "RestorePages": await RestorePageAsync(); break;
            case "Undo": await ApplyHistoryAsync(false); break;
            case "Redo": await ApplyHistoryAsync(true); break;
            case "Transform": TransformSelected(); break;
            case "Clone":
                if (EnsureEditable()) Board.CloneSelection();
                break;
            case "Lock":
                if (EnsureEditable()) Board.ToggleSelectionLock();
                break;
            case "DeleteSelection":
                if (EnsureEditable()) Board.DeleteSelection();
                break;
            case "Copy": await CopyAsync(); break;
            case "Cut": await CutAsync(); break;
            case "Paste": await PasteAsync(); break;
            case "Image": await PickImagesAsync(); break;
            case "InsertText": EditTextAt(Board.VisibleCenter, null); break;
            case "InsertShape": AddShapeWithKeyboard(); break;
            case "EditText":
                if (Board.SelectedElements.FirstOrDefault(element => element.Kind == ElementKind.Text) is { } selected)
                    EditTextAt(Board.VisibleCenter, selected);
                break;
            case "CustomColor": EditCustomColor(); break;
            case "FitPage": Board.FitPage(); break;
            case "FitWidth": Board.FitWidth(); break;
            case "ActualSize": Board.ActualSize(); break;
            case "ZoomIn": Board.ZoomBy(1.2); break;
            case "ZoomOut": Board.ZoomBy(1 / 1.2); break;
            case "TogglePages":
                if (!fullscreen)
                {
                    PageStripMenu.IsChecked = PageStrip.Visibility != Visibility.Visible;
                    UpdateChrome();
                }
                break;
            case "ToolbarSide":
                ChangePreferences(preferences with { ToolsOnLeft = !preferences.ToolsOnLeft });
                SetToolSide();
                break;
            case "FullScreen": SetFullscreen(!fullscreen); break;
        }
    }

    private void SetFullscreen(bool value)
    {
        if (fullscreen == value)
            return;
        fullscreen = value;
        if (value)
        {
            previousWindowState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = previousWindowState;
        }
        UpdateChrome();
    }

    private void UpdateChrome()
    {
        MainMenu.Visibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        var showFocusStatus = fullscreen && writer?.State.Error is null && unqueuedWrite is null;
        EditorHeader.Visibility = showFocusStatus ? Visibility.Collapsed : Visibility.Visible;
        FocusSaveStatus.Visibility = showFocusStatus ? Visibility.Visible : Visibility.Collapsed;
        var showPages = !fullscreen && PageStripMenu.IsChecked;
        PageStrip.Visibility = showPages ? Visibility.Visible : Visibility.Collapsed;
        PageColumn.Width = new GridLength(showPages ? 192 : 0);
        FullscreenButton.Content = fullscreen ? "Exit full screen" : "Full screen";
    }

    private void SetToolSide()
    {
        Grid.SetColumn(Toolbar, preferences.ToolsOnLeft ? 1 : 3);
        LeftToolsColumn.Width = new GridLength(preferences.ToolsOnLeft ? 162 : 0);
        RightToolsColumn.Width = new GridLength(preferences.ToolsOnLeft ? 0 : 162);
    }

    private async void HandleShortcuts(object sender, KeyEventArgs e)
    {
        if (notebook is null || IsTextEntryOrOpenPicker(Keyboard.FocusedElement))
            return;
        if (e.Key == Key.Space && Board.IsKeyboardFocusWithin && Keyboard.Modifiers == ModifierKeys.None)
        {
            toolBeforePan ??= Board.Tool;
            Board.Tool = BoardTool.Pan;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.V && Board.IsKeyboardFocusWithin && Keyboard.Modifiers == ModifierKeys.None)
        {
            SelectTool(BoardTool.Select);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            Board.CancelGesture();
            if (fullscreen)
                SetFullscreen(false);
            e.Handled = true;
            return;
        }
        var control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var action = control ? e.Key switch
        {
            Key.S => "Save", Key.P => "Print", Key.Z => shift ? "Redo" : "Undo", Key.Y => "Redo",
            Key.C => "Copy", Key.X => "Cut", Key.V => "Paste", Key.D => "Clone",
            Key.D0 or Key.NumPad0 => shift ? "FitWidth" : "FitPage", Key.D1 or Key.NumPad1 => "ActualSize",
            Key.Add or Key.OemPlus => "ZoomIn",
            Key.Subtract or Key.OemMinus => "ZoomOut", _ => null
        } : e.Key switch
        {
            Key.Delete => "DeleteSelection", Key.F11 => "FullScreen", _ => null
        };
        if (action is not null)
        {
            e.Handled = true;
            await ReportErrors(() => ExecuteActionAsync(action));
        }
    }

    internal static bool IsTextEntryOrOpenPicker(IInputElement? focused) =>
        focused is TextBoxBase or ComboBox { IsEditable: true } or ComboBox { IsDropDownOpen: true } or ComboBoxItem;

    private void ReleaseTemporaryPan()
    {
        if (toolBeforePan is not { } tool)
            return;
        toolBeforePan = null;
        Board.Tool = tool;
    }

    private void InitBrushControls()
    {
        InkColors.ItemsSource = colors;
        InkColors.DisplayMemberPath = nameof(InkColorOption.Name);
        InkColors.SelectedIndex = 0;
        BrushPresets.ItemsSource = new[] { "Brush presets", "Fine pen", "Ballpoint", "Broad pen", "Notebook highlighter" };
        BrushPresets.SelectedIndex = 0;
        TouchEnabled.IsChecked = preferences.TouchNavigation;
        FingerInk.IsChecked = preferences.FingerDrawing;
        toolSettingsReady = true;
        ApplyBrush();
    }

    private void ChooseTool(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string name } && Enum.TryParse<BoardTool>(name, out var tool))
        {
            SelectTool(tool);
            Board.Focus();
        }
    }

    private void SelectTool(BoardTool tool)
    {
        Board.Tool = tool;
        foreach (var toggle in ToolButtons.Children.OfType<ToggleButton>())
            toggle.IsChecked = (string)toggle.Tag == tool.ToString();
    }

    private void BrushChanged(object sender, RoutedEventArgs e)
    {
        if (!toolSettingsReady)
            return;
        if (sender == TouchEnabled || sender == FingerInk)
            ChangePreferences(preferences with { TouchNavigation = TouchEnabled.IsChecked == true, FingerDrawing = FingerInk.IsChecked == true });
        ApplyBrush();
    }

    private void ApplyBrush()
    {
        if (InkColors.SelectedItem is InkColorOption color)
            Board.InkColor = color.Argb;
        Board.StrokeWidth = InkWidth.Value;
        Board.Smoothing = InkSmoothing.Value;
        Board.EraserSize = EraserWidth.Value;
        Board.TouchNavigation = TouchEnabled.IsChecked == true;
        Board.FingerDrawing = FingerInk.IsChecked == true;
        InkWidth.ToolTip = $"{InkWidth.Value:0.##} DIP";
        InkSmoothing.ToolTip = $"{InkSmoothing.Value:P0}";
        EraserWidth.ToolTip = $"{EraserWidth.Value:0} DIP";
    }

    private void BrushPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!toolSettingsReady || BrushPresets.SelectedIndex <= 0)
            return;
        var preset = BrushPresets.SelectedIndex;
        SelectTool(preset == 4 ? BoardTool.Highlighter : BoardTool.Pen);
        InkColors.SelectedIndex = preset == 4 ? 5 : 0;
        InkWidth.Value = preset switch { 1 => 1.2, 2 => 2.5, 3 => 6.0, _ => 15.0 };
        InkSmoothing.Value = preset == 1 ? 0 : 0.2;
        BrushPresets.SelectedIndex = 0;
    }

    private void EditCustomColor()
    {
        var dialog = new FormWindow(this, "Custom ink color");
        var color = dialog.AddText("Hex color (RGB or ARGB)", $"#{Board.InkColor:X8}");
        if (!dialog.Run("Use color", () => TryColor(color.Text, out _) ? null : "Enter 6 or 8 hexadecimal digits, for example #285AC4."))
            return;
        TryColor(color.Text, out var value);
        colors.RemoveAll(option => option.Name == "Custom");
        colors.Add(new InkColorOption("Custom", value));
        InkColors.ItemsSource = null;
        InkColors.ItemsSource = colors;
        InkColors.SelectedIndex = colors.Count - 1;
    }

    private static bool TryColor(string text, out uint value)
    {
        value = 0;
        var input = text.Trim().TrimStart('#');
        if (input.Length is not (6 or 8) || !uint.TryParse(input, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
            return false;
        if (input.Length == 6)
            value |= 0xFF000000;
        return true;
    }

    private async Task CreateNotebookAsync()
    {
        if (libraryOperation)
            return;
        var title = PromptTitle("New notebook", "Notebook title", "Untitled notebook", "Create");
        if (title is null)
            return;
        libraryOperation = true;
        try
        {
            if (await CloseEditorAsync())
                await OpenDatabaseAsync(await Task.Run(() => library.Create(title, PageLayout.Canvas)));
        }
        finally { libraryOperation = false; }
    }

    private async Task RenameNotebookAsync()
    {
        if (notebook is { } editing)
        {
            if (!EnsureEditable())
                return;
            var title = PromptTitle("Rename notebook", "Notebook title", editing.Title);
            if (title is not null && title != editing.Title)
                await ApplyPageEditAsync("Rename notebook", editing with { Title = title }, null, currentScene?.PageId);
            return;
        }
        if (NotebookList.SelectedItem is not NotebookRow { Entry.Error: null, Entry.DeletedAt: null } row)
            return;
        var replacement = PromptTitle("Rename notebook", "Notebook title", row.Label);
        if (replacement is null || replacement == row.Label)
            return;
        await RenameLibraryNotebookAsync(row.Entry.Id, replacement);
    }

    private async Task RenameLibraryNotebookAsync(Guid notebookId, string title)
    {
        libraryOperation = true;
        try
        {
            var rename = await Task.Run(async () =>
            {
                var db = library.Open(notebookId);
                var before = db.Load();
                await using var queue = db.StartWriter();
                var updated = before with { Title = title, Revision = before.Revision + 1, ModifiedUtc = DateTimeOffset.UtcNow };
                if (!queue.TryEnqueue(new NotebookWrite(updated)))
                    throw new IOException("The notebook could not be queued for renaming.");
                await queue.FlushAsync(updated.Revision);
                return new DocumentEdit("Rename notebook", null, before, updated);
            });
            HistoryFor(notebookId).Push(rename);
            await RefreshLibraryAsync();
        }
        finally { libraryOperation = false; }
    }

    private async Task DuplicateNotebookAsync()
    {
        if (NotebookList.SelectedItem is not NotebookRow { Entry.Error: null, Entry.DeletedAt: null } row)
            return;
        await OpenDatabaseAsync(await Task.Run(() => library.Duplicate(row.Entry.Id)));
    }

    private async Task TrashNotebookAsync()
    {
        if (NotebookList.SelectedItem is not NotebookRow { Entry.Error: null, Entry.DeletedAt: null } row ||
            !Confirm($"Move “{row.Label}” to Trash? You can restore it from the library."))
            return;
        await Task.Run(() => library.SetTrash(row.Entry.Id, true));
        await RefreshLibraryAsync();
    }

    private async Task RestoreNotebookAsync(LibraryEntry entry)
    {
        if (entry.DeletedAt is null)
            return;
        var restored = await Task.Run(() =>
        {
            library.SetTrash(entry.Id, false);
            return library.Open(entry.Id);
        });
        LibraryTrash.IsChecked = false;
        await OpenDatabaseAsync(restored);
    }

    private async Task ImportNotebookAsync()
    {
        var picker = new OpenFileDialog { Filter = "Editable whiteboard notebooks (*.lwb)|*.lwb", Title = "Import an editable notebook" };
        if (picker.ShowDialog(this) != true || !await CloseEditorAsync())
            return;
        await OpenDatabaseAsync(await Task.Run(() => library.Import(picker.FileName)));
    }

    private async Task AddPageAsync()
    {
        if (!EnsureEditable() || notebook is not { } current)
            return;
        var count = current.Pages.Count(page => page.DeletedAt is null);
        var name = $"Page {count + 1}";
        if (AskPageSetup("Add page", name, CurrentPage) is not { } entry)
            return;
        var created = entry.Layout == PageLayout.Canvas
            ? Page.CreateCanvas(entry.Title, entry.Background)
            : Page.Create(entry.Title, entry.Size, entry.Landscape, entry.Background);
        await ApplyPageEditAsync("Add page", current with { Pages = current.Pages.Add(created) }, created.Id, created.Id,
            new Scene(created.Id, []));
    }

    private async Task RenamePageAsync()
    {
        if (!EnsureEditable() || notebook is not { } current || CurrentPage is not { } page)
            return;
        var title = PromptTitle("Rename page", "Page title", page.Title);
        if (title is not null && title != page.Title)
            await ApplyPageEditAsync("Rename page", current with { Pages = current.Pages.Replace(page, page with { Title = title }) }, page.Id, page.Id);
    }

    private async Task DuplicatePageAsync()
    {
        if (!EnsureEditable() || notebook is not { } current || CurrentPage is not { } page || currentScene is not { } scene)
            return;
        var (copy, content) = PageOperations.Duplicate(page, scene);
        var pages = current.Pages.Insert(current.Pages.IndexOf(page) + 1, copy);
        await ApplyPageEditAsync("Duplicate page", current with { Pages = pages }, copy.Id, copy.Id, content);
    }

    private async Task MovePageAsync(int delta)
    {
        if (!EnsureEditable() || notebook is not { } current || CurrentPage is not { } page)
            return;
        var ordered = current.Pages.Where(item => item.DeletedAt is null).ToArray();
        var index = Array.FindIndex(ordered, item => item.Id == page.Id);
        if (index + delta < 0 || index + delta >= ordered.Length)
            return;
        await ApplyPageEditAsync("Move page", PageOperations.Move(current, page.Id, index + delta), page.Id, page.Id);
    }

    private async Task ChangePageSetupAsync()
    {
        if (!EnsureEditable() || notebook is not { } current || CurrentPage is not { } page)
            return;
        if (AskPageSetup("Page setup", page.Title, page) is not { } entry)
            return;
        var updated = page with { Title = entry.Title, Background = entry.Background, Layout = entry.Layout };
        if (entry.Layout == PageLayout.Paper)
        {
            var paper = Page.Create(entry.Title, entry.Size, entry.Landscape, entry.Background);
            updated = updated with { Width = paper.Width, Height = paper.Height };
            if (!BoardSurface.HasSameGeometry(page, updated) &&
                currentScene is { } scene && scene.Elements.Any(element => IsOutsidePaper(element, paper)) &&
                !Confirm("Some objects extend beyond this sheet. Switch back to Unlimited canvas to see the full drawing. Apply this page setup?"))
                return;
        }
        if (!BoardSurface.HasSameGeometry(page, updated))
        {
            var viewport = Board.Viewport;
            // Pan is relative to the page center; retain the viewed world point before clamping.
            viewport = viewport with
            {
                PanX = viewport.PanX + (updated.Width - page.Width) / 2,
                PanY = viewport.PanY + (updated.Height - page.Height) / 2
            };
            updated = updated with { Viewport = Board.ConstrainViewport(updated, viewport) };
        }
        if (updated != page)
            await ApplyPageEditAsync("Change page setup", current with { Pages = current.Pages.Replace(page, updated) }, page.Id, page.Id);
    }

    private static bool IsOutsidePaper(Element element, Page paper)
    {
        var bounds = DocumentGeometry.GetWorldBounds(element);
        return bounds.Left < 0 || bounds.Top < 0 || bounds.Right > paper.Width || bounds.Bottom > paper.Height;
    }

    private async Task TrashPageAsync()
    {
        if (!EnsureEditable() || notebook is not { } current || CurrentPage is not { } page ||
            !Confirm($"Move “{page.Title}” to Trash? You can restore it from the Notebook menu."))
            return;
        var ordered = current.Pages.Where(item => item.DeletedAt is null).ToArray();
        if (ordered.Length == 1)
        {
            var replacement = page.Layout == PageLayout.Canvas ? Page.CreateCanvas("Page 1") : Page.Create("Page 1");
            var next = PageOperations.Trash(current with { Pages = current.Pages.Add(replacement) }, page.Id);
            await ApplyPageEditAsync("Move page to Trash", next, page.Id, replacement.Id);
            return;
        }
        var index = Array.FindIndex(ordered, item => item.Id == page.Id);
        var nextPage = index + 1 < ordered.Length ? ordered[index + 1] : ordered[index - 1];
        await ApplyPageEditAsync("Move page to Trash", PageOperations.Trash(current, page.Id), page.Id, nextPage.Id);
    }

    private async Task RestorePageAsync()
    {
        if (!EnsureEditable() || notebook is not { } current)
            return;
        var deleted = current.Pages.Where(page => page.DeletedAt is not null).ToArray();
        if (deleted.Length == 0)
        {
            MessageBox.Show(this, "Page Trash is empty.", "Restore pages");
            return;
        }
        var dialog = new FormWindow(this, "Restore a page");
        var chooser = dialog.AddChoice("Deleted page", deleted.Select(page => $"{page.Title} — {page.DeletedAt?.LocalDateTime:g}").ToArray(), 0);
        if (!dialog.Run("Restore"))
            return;
        var id = deleted[chooser.SelectedIndex].Id;
        await ApplyPageEditAsync("Restore page", PageOperations.Restore(current, id), id, id);
    }

    private async Task ApplyPageEditAsync(string label, Notebook next, Guid? affectedPage, Guid? openPage, Scene? addedScene = null)
    {
        if (notebook is not { } before)
            return;
        var candidate = next with { LastPageId = openPage };
        if (candidate.Pages.Length > DocumentValidation.MaxPages)
            throw new InvalidDataException($"This notebook can hold up to {DocumentValidation.MaxPages:N0} pages, including pages in Trash.");
        DocumentValidation.ValidateNotebook(candidate);
        if (!AcceptWrite(candidate, addedScene is null ? [] : [addedScene]))
            return;
        history.Push(new DocumentEdit(label, affectedPage, before, notebook!, AfterScene: addedScene));
        if (affectedPage is { } id)
            InvalidateThumbnail(id);
        RefreshPageRows();
        if (openPage is { } open)
            await ShowPageAsync(open, updateLastPage: false, flush: false);
        RefreshSelection();
    }

    private async Task ApplyHistoryAsync(bool redo)
    {
        if (!EnsureEditable() || notebook is not { } latest)
            return;
        var operation = redo ? history.Redo() : history.Undo();
        if (operation is null)
            return;
        var chosen = redo ? operation.After : operation.Before;
        var scene = redo ? operation.AfterScene : operation.BeforeScene;
        var freshPages = latest.Pages.ToDictionary(page => page.Id);
        var pages = chosen.Pages.Select(page => freshPages.TryGetValue(page.Id, out var current) && BoardSurface.HasSameGeometry(current, page)
            ? page with { Viewport = current.Viewport }
            : page).ToImmutableArray();
        var active = pages.Where(page => page.DeletedAt is null).ToArray();
        var desired = active.FirstOrDefault(page => page.Id == operation.PageId) ??
            active.FirstOrDefault(page => page.Id == chosen.LastPageId) ?? active.First();
        if (AcceptWrite(chosen with { Pages = pages, LastPageId = desired.Id }, scene is null ? [] : [scene]))
        {
            if (operation.PageId is { } id)
                InvalidateThumbnail(id);
            RefreshPageRows();
            await ShowPageAsync(desired.Id, updateLastPage: false, flush: false);
        }
        RefreshSelection();
    }

    private bool EnsureEditable()
    {
        if (writer is null || notebook is null || currentScene is null || switchingPage || closingEditor || holdForRecovery)
            return false;
        Board.CommitGesture();
        StoreViewport();
        return unqueuedWrite is null && writer.CanAccept;
    }

    private string? PromptTitle(string heading, string label, string initial, string accept = "Save")
    {
        var dialog = new FormWindow(this, heading);
        var entry = dialog.AddText(label, initial, maximumLength: 160);
        return dialog.Run(accept, () => string.IsNullOrWhiteSpace(entry.Text) ? "Enter a title." : null) ? entry.Text.Trim() : null;
    }

    private PageSetupChoice? AskPageSetup(string heading, string title, Page? template)
    {
        var dialog = new FormWindow(this, heading);
        var titleBox = dialog.AddText("Page title", title, maximumLength: 160);
        var initialLayout = 0;
        if (template is { Layout: PageLayout.Paper })
        {
            initialLayout = Math.Abs(Math.Min(template.Width, template.Height) - 816) < 8 ? 1 : 3;
            if (template.Width > template.Height)
                initialLayout++;
        }
        var layout = dialog.AddChoice("Page layout",
            new[] { "Unlimited canvas", "Letter portrait", "Letter landscape", "A4 portrait", "A4 landscape" }, initialLayout);
        var style = dialog.AddChoice("Background", Enum.GetNames<PaperBackground>(), template is null ? 0 : (int)template.Background);
        if (!dialog.Run("Apply", () => string.IsNullOrWhiteSpace(titleBox.Text) ? "Enter a page title." : null))
            return null;
        var choice = layout.SelectedIndex;
        return new PageSetupChoice(titleBox.Text.Trim(), choice == 0 ? PageLayout.Canvas : PageLayout.Paper,
            choice >= 3 ? PaperSize.A4 : PaperSize.Letter, choice is 2 or 4, (PaperBackground)style.SelectedIndex);
    }

    private void ShowHelp()
    {
        var dialog = new FormWindow(this, "Keyboard and tools");
        dialog.AddNote("Use Tab and Shift+Tab to move between controls and Alt to open menus. Insert can add text, images, or shapes from the keyboard. On the drawing surface, hold Space and drag to pan. Use Ctrl+0 to fit the paper or the canvas content.");
        dialog.AddNote("Drag text, images, or shapes with the mouse. Choose Select or press V to pick any object and use its handles. Double-click a text box to edit it. Press Ctrl+Left or Ctrl+Right to select one object at a time. Use arrow keys to move the selection and hold Shift for larger steps.");
        dialog.AddNote("Ctrl+Z / Ctrl+Y undo and redo. Ctrl+C / Ctrl+X / Ctrl+V copy, cut, and paste. Delete removes unlocked selected objects. Ctrl+S saves now. F11 enters or leaves full-screen writing. Esc cancels a gesture or clears the selection.");
        dialog.AddNote("Choose Pen for writing and Marker for highlighting. By default a finger navigates. Turn on Finger drawing to draw with touch, or switch off Touch navigation if touch interferes with your grip.");
        if (!string.IsNullOrWhiteSpace(Board.PenCapabilities))
            dialog.AddNote(Board.PenCapabilities);
        dialog.Run("Close");
    }

    private sealed record InkColorOption(string Name, uint Argb);
    private sealed record PageSetupChoice(string Title, PageLayout Layout, PaperSize Size, bool Landscape, PaperBackground Background);
}
