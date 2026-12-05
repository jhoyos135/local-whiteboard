using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;
using Microsoft.Win32;
using Page = LocalWhiteboard.Core.Page;

namespace LocalWhiteboard;

public partial class MainWindow : Window
{
    private const string AppTitle = "Local Whiteboard";
    private readonly NotebookLibrary library;
    private readonly string dataRoot;
    private readonly string preferencesPath;
    private readonly Dictionary<Guid, EditHistory> editHistories = [];
    private EditHistory history = new();
    private readonly DispatcherTimer viewportTimer;
    private readonly Dictionary<Guid, Scene> sceneCache = [];
    private readonly ImagePreviewCache previews = new();
    private readonly Dictionary<string, Asset> uncommittedAssets = new(StringComparer.Ordinal);
    private NotebookDatabase? database;
    private NotebookSaveQueue? writer;
    private Notebook? notebook;
    private Scene? currentScene;
    private NotebookWrite? unqueuedWrite;
    private TaskCompletionSource? activeGestureEnded;
    private UserPreferences preferences;
    private bool settingPage;
    private bool switchingPage;
    private bool libraryOperation;
    private bool openingEditor;
    private bool viewportDirty;
    private bool closeRequested;
    private bool closeApproved;
    private bool closingEditor;
    private bool fullscreen;
    private WindowState previousWindowState;
    private bool toolSettingsReady;
    private bool holdForRecovery;
    private bool hasDamagedRecovery;
    private bool initialLoad = true;
    private IReadOnlyList<LibraryEntry> allNotebooks = [];
    private Guid? lastOpenedId;

    private Page? CurrentPage => currentScene is null ? null : notebook?.Pages.FirstOrDefault(page => page.Id == currentScene.PageId);

    public MainWindow(NotebookLibrary library, string dataRoot)
    {
        this.library = library;
        this.dataRoot = dataRoot;
        preferencesPath = Path.Combine(dataRoot, "preferences.json");
        preferences = UserPreferences.Read(preferencesPath);
        InitializeComponent();
        viewportTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        viewportTimer.Tick += (_, _) => StoreViewport();
        Board.ElementsChanged += BoardElementsChanged;
        Board.PendingStroke += stroke =>
        {
            if (currentScene is not null)
                writer?.TryEnqueuePending(currentScene.PageId, stroke);
        };
        Board.StrokeAbandoned += id =>
        {
            if (notebook is not null && unqueuedWrite is null)
                AcceptWrite(notebook, finalized: [id], documentEdit: false);
        };
        Board.ActiveGestureChanged += active =>
        {
            if (!active)
            {
                activeGestureEnded?.TrySetResult();
                activeGestureEnded = null;
                ScheduleViewportSave();
            }
            RefreshStatus();
        };
        Board.SelectionChanged += RefreshSelection;
        Board.EditRejected += ShowSelectionStatus;
        Board.ViewportChanged += viewport =>
        {
            ZoomStatus.Text = $"{viewport.Zoom:P0}";
            if (settingPage || currentScene is null)
                return;
            viewportDirty = true;
            viewportTimer.Stop();
            viewportTimer.Start();
            RefreshStatus();
        };
        Board.TextRequested += (position, element) => _ = ReportErrors(() =>
        {
            EditTextAt(position, element);
            return Task.CompletedTask;
        });

        InitBrushControls();
        SetToolSide();
        SetEditorVisible(false);
        Loaded += WindowLoaded;
        Closing += WindowClosing;
        PreviewKeyDown += HandleShortcuts;
        PreviewKeyUp += (_, e) =>
        {
            if (e.Key == Key.Space)
                ReleaseTemporaryPan();
        };
        Deactivated += (_, _) => ReleaseTemporaryPan();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Closed += (_, _) => SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        StartupWindowBounds.Fit(this);
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Suspend)
            return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
        {
            Board.InterruptInput();
            StoreViewport();
        });
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (!initialLoad)
            return;
        initialLoad = false;
        libraryOperation = true;
        try
        {
            await ReportErrors(async () =>
            {
                await RefreshLibraryAsync();
                if (preferences.LastNotebook is { } id &&
                    allNotebooks.Any(item => item.Id == id && item.Error is null && item.DeletedAt is null))
                    await OpenDatabaseAsync(await Task.Run(() => library.Open(id)));
            });
        }
        finally { libraryOperation = false; }
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (closeApproved || writer is null && !closeRequested)
            return;
        e.Cancel = true;
        if (closeRequested)
            return;
        closeRequested = true;
        // WPF must return from Closing before a completed flush can close the window again.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(FinishWindowClose));
    }

    private async void FinishWindowClose()
    {
        try
        {
            if (await CloseEditorAsync())
            {
                closeApproved = true;
                Close();
            }
        }
        finally
        {
            closeRequested = false;
        }
    }

    private void SetEditorVisible(bool show)
    {
        if (!show)
            Title = AppTitle;
        EditorView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        LibraryView.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        EditMenu.IsEnabled = NotebookEditorMenu.IsEnabled = InsertMenu.IsEnabled = ViewMenu.IsEnabled = show;
    }

    private async Task RefreshLibraryAsync()
    {
        allNotebooks = await Task.Run(library.List);
        ApplyLibraryFilter();
    }

    private void ApplyLibraryFilter()
    {
        if (NotebookList is null)
            return;
        var selected = (NotebookList.SelectedItem as NotebookRow)?.Entry.Id;
        var query = LibrarySearch.Text.Trim();
        var trash = LibraryTrash.IsChecked == true;
        var items = allNotebooks
            .Where(item => (item.DeletedAt is not null) == trash)
            .Where(item => item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(item => item.ModifiedUtc)
            .Select(item => new NotebookRow(item)).ToArray();
        NotebookList.ItemsSource = items;
        NotebookList.SelectedItem = items.FirstOrDefault(row => row.Entry.Id == selected);
        LibraryHint.Text = items.Length == 0
            ? query.Length > 0 ? "No notebook titles match." : trash ? "Trash is empty." : "Create a notebook or import an editable .lwb file."
            : $"{items.Length} {(items.Length == 1 ? "notebook" : "notebooks")}";
    }

    private void LibraryFilterChanged(object sender, RoutedEventArgs e) => ApplyLibraryFilter();

    private async void OpenNotebookDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(NotebookList, e.OriginalSource as DependencyObject) is ListBoxItem)
            await ReportErrors(OpenSelectedNotebookAsync);
    }

    private async void OpenNotebookKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && NotebookList.SelectedItem is not null)
        {
            e.Handled = true;
            await ReportErrors(OpenSelectedNotebookAsync);
        }
    }

    private void SelectContextRow(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item)
            item.IsSelected = true;
    }

    private async Task OpenSelectedNotebookAsync()
    {
        if (libraryOperation || NotebookList.SelectedItem is not NotebookRow row)
            return;
        if (row.Entry.DeletedAt is not null)
        {
            if (Confirm($"Restore “{row.Label}” from Trash and open it?"))
                await RestoreNotebookAsync(row.Entry);
            return;
        }
        libraryOperation = true;
        try
        {
            if (row.Entry.Error is not null)
            {
                await ManageBackupsAsync(row.Entry);
                return;
            }
            await OpenDatabaseAsync(await Task.Run(() => library.Open(row.Entry.Id)));
        }
        catch (InvalidDataException error)
        {
            await ManageBackupsAsync(row.Entry with { Error = error.Message });
        }
        finally
        {
            libraryOperation = false;
        }
    }

    private async Task OpenDatabaseAsync(NotebookDatabase nextDatabase)
    {
        if (openingEditor)
            return;
        openingEditor = true;
        try { await LoadEditorAsync(nextDatabase); }
        finally { openingEditor = false; }
    }

    private async Task LoadEditorAsync(NotebookDatabase nextDatabase)
    {
        if (!await CloseEditorAsync())
            return;
        var loaded = await Task.Run(() =>
        {
            var metadata = nextDatabase.Load();
            var firstPage = metadata.Pages.FirstOrDefault(page => page.Id == metadata.LastPageId && page.DeletedAt is null)
                ?? metadata.Pages.FirstOrDefault(page => page.DeletedAt is null)
                ?? throw new InvalidDataException("The notebook contains no available pages.");
            var scene = nextDatabase.LoadPage(firstPage.Id);
            SceneRenderer.PrepareInk(scene.Elements);
            return (Notebook: metadata, Scene: scene, Recovery: nextDatabase.InspectPending(), Writer: nextDatabase.StartWriter());
        });
        database = nextDatabase;
        notebook = loaded.Notebook;
        writer = loaded.Writer;
        hasDamagedRecovery = loaded.Recovery.DamagedRecordCount > 0;
        var registeredWriter = writer;
        writer.StateChanged += _ => Dispatcher.BeginInvoke(() =>
        {
            if (writer != registeredWriter)
                return;
            var state = registeredWriter.State;
            if (state.PendingCount == 0 && state.Error is null && unqueuedWrite is null)
                uncommittedAssets.Clear();
            TryDrainUnqueued();
            RefreshStatus();
        });
        lastOpenedId = notebook.Id;
        ChangePreferences(preferences with { LastNotebook = notebook.Id });
        history = HistoryFor(notebook.Id);
        SetEditorVisible(true);
        sceneCache[loaded.Scene.PageId] = loaded.Scene;
        await ShowPageAsync(loaded.Scene.PageId, updateLastPage: false, flush: false);
        RefreshPageRows();
        RefreshStatus();
        if (loaded.Recovery.Strokes.Count > 0)
            await ReviewPendingAsync(loaded.Recovery);
        else if (hasDamagedRecovery)
            MessageBox.Show(this,
                "Your saved pages opened. The unfinished ink records are damaged and contain no usable strokes. Use Backups and recovery to preserve the original database files.",
                "Unfinished ink", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private EditHistory HistoryFor(Guid notebookId)
    {
        if (!editHistories.TryGetValue(notebookId, out var result))
            editHistories.Add(notebookId, result = new EditHistory());
        return result;
    }

    private async Task ReviewPendingAsync(PendingRecovery recovery)
    {
        var db = database;
        if (db is null || notebook is null)
            return;
        var pending = recovery.Strokes;
        var damageNote = hasDamagedRecovery
            ? "\n\nSome recovery records are damaged. You can restore the readable parts. The app saves a diagnostic copy before restoring, and records without usable strokes stay in this notebook."
            : "";
        var discard = hasDamagedRecovery ? "discard strokes whose recovery records are intact." : "discard the unfinished ink.";
        var choice = MessageBox.Show(this,
            $"Local Whiteboard found {pending.Count} unfinished {(pending.Count == 1 ? "stroke" : "strokes")} after an interruption.{damageNote}\n\nYes: add the recovered ink to its original pages.\nNo: {discard}\nCancel: decide the next time you open the notebook.",
            "Recover unfinished ink", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (choice == MessageBoxResult.Cancel)
            return;

        var finalized = pending.Select(stroke => stroke.Stroke.Id)
            .Where(id => choice == MessageBoxResult.Yes || !recovery.DamagedStrokeIds.Contains(id)).ToImmutableArray();
        if (choice == MessageBoxResult.No && finalized.IsEmpty)
            return;
        var revised = ImmutableArray<Scene>.Empty;
        holdForRecovery = true;
        Board.IsEnabled = false;
        RefreshStatus();
        try
        {
            if (choice == MessageBoxResult.Yes)
            {
                revised = await Task.Run(() =>
                {
                    if (recovery.DamagedRecordCount > 0)
                        _ = db.PreserveDamagedCopy();
                    return pending.GroupBy(stroke => stroke.PageId).Select(group =>
                    {
                        var stored = db.LoadPage(group.Key);
                        var existing = stored.Elements.Select(element => element.Id).ToHashSet();
                        return stored with { Elements = stored.Elements.AddRange(group.Select(stroke => stroke.Stroke).Where(stroke => existing.Add(stroke.Id))) };
                    }).ToImmutableArray();
                });
            }
            if (notebook is null || db != database || !AcceptWrite(notebook, revised,
                finalized: finalized, documentEdit: revised.Length > 0))
                return;
            if (currentScene is not null && revised.FirstOrDefault(scene => scene.PageId == currentScene.PageId) is { } pageScene)
            {
                currentScene = pageScene;
                Board.SetElements(pageScene.Elements);
            }
            await FlushCurrentAsync();
        }
        finally
        {
            holdForRecovery = false;
            Board.IsEnabled = true;
            ScheduleViewportSave();
            RefreshStatus();
        }
    }

    private async Task<bool> CloseEditorAsync()
    {
        if (writer is null)
            return true;
        if (switchingPage || closingEditor || holdForRecovery)
            return false;
        closingEditor = true;
        Board.CommitGesture();
        Board.IsEnabled = false;
        RefreshStatus();
        try
        {
            try
            {
                await FlushCurrentAsync();
            }
            catch (Exception error)
            {
                if (notebook?.Revision != recoveryExportedAt ||
                    !Confirm("The original notebook still has unsaved changes. A verified recovery copy contains those changes. Close this notebook and continue from that copy?"))
                {
                    ShowError("The notebook has unsaved changes. Retry the save or use Save recovery copy before leaving the notebook.", error);
                    return false;
                }
            }

            SetEditorVisible(false);
            if (fullscreen)
                SetFullscreen(false);
            viewportTimer.Stop();
            var previousWriter = writer;
            writer = null;
            await previousWriter.DisposeAsync();
            if (previousWriter.State.BackupError is { } backupError)
                ShowError($"An automatic backup did not finish. {backupError.Message}", backupError);
            database = null;
            notebook = null;
            currentScene = null;
            Board.ClearPage();
            unqueuedWrite = null;
            hasDamagedRecovery = false;
            viewportDirty = false;
            recoveryExportedAt = -1;
            previews.Clear();
            sceneCache.Clear();
            uncommittedAssets.Clear();
            return true;
        }
        finally
        {
            closingEditor = false;
            Board.IsEnabled = true;
            RefreshStatus();
        }
    }

    private async Task ShowPageAsync(Guid id, bool updateLastPage = true, bool flush = true)
    {
        if (database is not { } db || notebook is null || notebook.Pages.FirstOrDefault(page => page.Id == id && page.DeletedAt is null) is not { } target)
            return;
        if (switchingPage || closingEditor || holdForRecovery)
            return;
        switchingPage = true;
        Board.CommitGesture();
        Board.IsEnabled = false;
        RefreshStatus();
        try
        {
            if (flush)
            {
                await FlushCurrentAsync();
            }
            var scene = sceneCache.GetValueOrDefault(id) ?? await Task.Run(() =>
            {
                var loaded = db.LoadPage(id);
                SceneRenderer.PrepareInk(loaded.Elements);
                return loaded;
            });
            if (db != database)
                return;
            currentScene = scene;
            sceneCache[id] = scene;
            TrimSceneCache(id);
            previews.Activate(ImageHashes(scene.Elements));
            settingPage = true;
            try
            {
                Board.LoadPage(target, scene.Elements, ResolveImage);
                if (target.Viewport is null && target.Layout == PageLayout.Paper)
                {
                    if (Board.ActualWidth > 0)
                        Board.FitPage();
                    else
                        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                        {
                            if (currentScene?.PageId == id)
                                Board.FitPage();
                        });
                }
                ZoomStatus.Text = $"{Board.Viewport.Zoom:P0}";
                PageList.SelectedItem = PageList.Items.Cast<PageRow>().FirstOrDefault(row => row.Page.Id == id);
            }
            finally
            {
                settingPage = false;
            }
            if (updateLastPage && notebook.LastPageId != id)
                AcceptWrite(notebook with { LastPageId = id }, documentEdit: false);
            _ = LoadPagePreviewsAsync(db, scene);
            SetHeadings();
            RefreshSelection();
        }
        finally
        {
            switchingPage = false;
            Board.IsEnabled = true;
            RefreshStatus();
        }
    }

    private void RefreshPageRows()
    {
        if (notebook is null)
            return;
        settingPage = true;
        try
        {
            var covers = PageList.Items.Cast<PageRow>().ToDictionary(row => row.Page.Id, row => row.Cover);
            var rows = notebook.Pages.Where(page => page.DeletedAt is null)
                .Select((page, index) => new PageRow(page, index + 1) { Cover = covers.GetValueOrDefault(page.Id) }).ToArray();
            PageList.ItemsSource = rows;
            PageList.SelectedItem = rows.FirstOrDefault(row => row.Page.Id == currentScene?.PageId);
        }
        finally
        {
            settingPage = false;
        }
        SetHeadings();
    }

    private async void PageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (settingPage || notebook is null || PageList.SelectedItem is not PageRow row || row.Page.Id == currentScene?.PageId)
            return;
        await ReportErrors(() => ShowPageAsync(row.Page.Id));
        if (PageList.SelectedItem is PageRow selected && selected.Page.Id != currentScene?.PageId && !switchingPage)
        {
            settingPage = true;
            PageList.SelectedItem = PageList.Items.Cast<PageRow>().FirstOrDefault(item => item.Page.Id == currentScene?.PageId);
            settingPage = false;
        }
    }

    private void SetHeadings()
    {
        NotebookHeading.Text = notebook?.Title ?? "";
        PageHeading.Text = PageList.Items.Cast<PageRow>().FirstOrDefault(row => row.Page.Id == currentScene?.PageId)?.Label ?? CurrentPage?.Title ?? "";
        var canvas = CurrentPage is { Layout: PageLayout.Canvas };
        FitPageMenu.Header = canvas ? "_Fit content" : "_Fit page";
        AutomationProperties.SetName(FitPageButton, canvas ? "Fit canvas content" : "Fit entire page");
        Title = notebook is null ? AppTitle : $"{notebook.Title} — {AppTitle}";
    }

    private void TrimSceneCache(Guid center)
    {
        if (notebook is null || sceneCache.Count <= 3)
            return;
        var pages = notebook.Pages.Where(page => page.DeletedAt is null).Select(page => page.Id).ToArray();
        var index = Array.IndexOf(pages, center);
        var keep = pages.Skip(Math.Max(0, index - 1)).Take(index == 0 ? 2 : 3).ToHashSet();
        foreach (var remove in sceneCache.Keys.Where(id => !keep.Contains(id)).ToArray())
            sceneCache.Remove(remove);
    }

    private void BoardElementsChanged(IReadOnlyList<Element> elements, string label)
    {
        if (currentScene is null || notebook is null || unqueuedWrite is not null)
            return;
        var before = currentScene;
        var after = before with { Elements = elements.ToImmutableArray() };
        var finalized = after.Elements.Length > before.Elements.Length && after.Elements[^1].Kind == ElementKind.Ink
            ? ImmutableArray.Create(after.Elements[^1].Id)
            : ImmutableArray<Guid>.Empty;
        ApplySceneEdit(label, after, pendingClipboardAssets, finalized, updateBoard: false);
    }

    private void ApplySceneEdit(string label, Scene after, ImmutableArray<Asset> assets = default,
        ImmutableArray<Guid> finalized = default, bool updateBoard = true)
    {
        if (currentScene is not { } before || notebook is not { } metadata || unqueuedWrite is not null)
            return;
        if (!AcceptWrite(metadata, [after], assets, finalized))
            return;
        history.Push(new DocumentEdit(label, after.PageId, metadata, metadata, before, after));
        currentScene = after;
        if (updateBoard)
            Board.SetElements(after.Elements);
        InvalidateThumbnail(after.PageId);
        RefreshSelection();
    }

    private bool AcceptWrite(Notebook next, ImmutableArray<Scene> scenes = default, ImmutableArray<Asset> assets = default,
        ImmutableArray<Guid> finalized = default, bool documentEdit = true)
    {
        if (writer is null || notebook is null || unqueuedWrite is not null)
            return false;
        notebook = next with
        {
            Revision = checked(notebook.Revision + 1),
            ModifiedUtc = documentEdit ? DateTimeOffset.UtcNow : next.ModifiedUtc
        };
        if (!scenes.IsDefault)
            foreach (var scene in scenes)
                sceneCache[scene.PageId] = scene;
        if (!assets.IsDefault)
            foreach (var asset in assets)
                uncommittedAssets[asset.Hash] = asset;
        var write = new NotebookWrite(notebook, scenes, assets, finalized);
        if (!writer.TryEnqueue(write))
            unqueuedWrite = write;
        RefreshStatus();
        return true;
    }

    private void TryDrainUnqueued()
    {
        if (unqueuedWrite is { } write && writer?.TryEnqueue(write) == true)
        {
            unqueuedWrite = null;
            ScheduleViewportSave();
        }
    }

    private void ScheduleViewportSave()
    {
        if (viewportDirty && !viewportTimer.IsEnabled && !HoldViewport())
            viewportTimer.Start();
    }

    private void StoreViewport()
    {
        viewportTimer.Stop();
        if (!viewportDirty || HoldViewport() || notebook is null || CurrentPage is not { } page)
            return;
        viewportDirty = false;
        var updated = page with { Viewport = Board.Viewport };
        AcceptWrite(notebook with { Pages = notebook.Pages.Replace(page, updated) }, documentEdit: false);
    }

    private bool HoldViewport() => unqueuedWrite is not null || holdForRecovery || Board.IsGestureActive;

    private async Task FlushCurrentAsync()
    {
        if (writer is not { } queue || notebook is null)
            return;
        TryDrainUnqueued();
        if (unqueuedWrite is not null)
        {
            await queue.FlushAsync(notebook.Revision - 1);
            TryDrainUnqueued();
            if (unqueuedWrite is not null)
                throw new IOException("The save queue remains full. Retry the save after addressing the displayed error.");
        }
        StoreViewport();
        await queue.FlushAsync(notebook.Revision);
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var save = writer?.State;
        var error = save?.Error;
        var blocked = unqueuedWrite is not null;
        var hasEdits = notebook is not null && save is not null &&
            (notebook.Revision > save.CommittedRevision || save.PendingCount > 0 || viewportDirty || Board.IsGestureActive);
        var display = error is not null || blocked ? "Not saved — action needed"
            : hasEdits ? writer?.CanAccept == false ? "Saving… editing paused" : "Saving…" : "Saved locally";
        if (error is null && !blocked && save?.BackupError is not null)
            display += " · Backup failed";
        if (SaveStatus.Text != display)
        {
            SaveStatus.Text = display;
            FocusSaveStatus.Text = display;
            AutomationProperties.SetName(SaveStatus, display);
            AutomationProperties.SetName(FocusSaveStatus, display);
            SaveStatus.SetResourceReference(ForegroundProperty, error is not null || blocked ? "ErrorInk" : "Muted");
            var live = fullscreen && error is null && !blocked ? FocusSaveStatus : SaveStatus;
            if (UIElementAutomationPeer.FromElement(live) is { } peer)
                peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }
        SaveStatus.ToolTip = error?.ToString() ?? save?.BackupError?.ToString();
        RetryButton.Visibility = error is not null || blocked ? Visibility.Visible : Visibility.Collapsed;
        RecoveryButton.Visibility = error is not null || blocked ? Visibility.Visible : Visibility.Collapsed;
        Board.CanEdit = !holdForRecovery && !blocked && !switchingPage && !closingEditor && writer?.CanAccept == true;
        if (fullscreen)
            UpdateChrome();
    }

    private void RefreshSelection()
    {
        UndoButton.IsEnabled = history.CanUndo;
        RedoButton.IsEnabled = history.CanRedo;
        ShowSelectionStatus(Board.SelectionCount == 0 ? "" : $"{Board.SelectionCount} selected");
    }

    private void ShowSelectionStatus(string message)
    {
        if (SelectionStatus.Text == message)
            return;
        SelectionStatus.Text = message;
        SelectionStatus.ToolTip = message.Length == 0 ? null : message;
        UIElementAutomationPeer.CreatePeerForElement(SelectionStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void ChangePreferences(UserPreferences updated)
    {
        preferences = updated;
        preferences.Write(preferencesPath);
    }

    private async Task ReportErrors(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { ShowError(error.Message, error); }
    }

    private bool Confirm(string message) => MessageBox.Show(this, message, "Local Whiteboard",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void ShowError(string message, Exception error)
    {
        try
        {
            File.AppendAllText(Path.Combine(dataRoot, "diagnostics.log"),
                $"{DateTimeOffset.UtcNow:O} {error.GetType().FullName} 0x{error.HResult:X8}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        MessageBox.Show(this, message, "Local Whiteboard", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private sealed class PageRow(Page page, int number) : ThumbnailRow
    {
        public Page Page { get; } = page;
        public string Label { get; } = $"{number}. {page.Title}";
    }

    private sealed class NotebookRow(LibraryEntry entry) : ThumbnailRow
    {
        public LibraryEntry Entry { get; } = entry;
        public string Label { get; } = entry.Title;
        public string Detail { get; } = entry.Error is not null ? "Needs recovery" : $"Edited {entry.ModifiedUtc.LocalDateTime:g}";
    }

    private abstract class ThumbnailRow : INotifyPropertyChanged
    {
        private BitmapSource? cover;

        public bool Loading { get; set; }
        public int Generation { get; set; }
        public BitmapSource? Cover
        {
            get => cover;
            set
            {
                cover = value;
                Changed();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
