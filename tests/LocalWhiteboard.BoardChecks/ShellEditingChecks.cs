using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;
using LocalWhiteboard.Storage;
using Page = LocalWhiteboard.Core.Page;

namespace LocalWhiteboard.BoardChecks;

internal static class ShellEditingChecks
{
    internal static void Run()
    {
        RunOnDispatcher(CheckHistoryAsync);
        Console.WriteLine("PASS cross-page Undo and Redo restored page selection, locked editable content, page Trash, and saved viewports");
        RunOnDispatcher(CheckLibraryTitleHistoryAsync);
        Console.WriteLine("PASS a Library rename before first open participates in per-notebook Undo and Redo");
        RunPageLimit();
    }

    internal static void RunPageLimit()
    {
        RunOnDispatcher(CheckPageLimitAsync);
        Console.WriteLine("PASS adding a page or trashing the only active page at capacity preserves the active page, acknowledged SQLite revision and undo/redo history");
    }

    internal static void RunOnDispatcher(Func<Task> action)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var check = dispatcher.InvokeAsync(action).Task.Unwrap();
        _ = check.ContinueWith(_ => dispatcher.InvokeAsync(() => { frame.Continue = false; }), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        check.GetAwaiter().GetResult();
    }

    private static async Task CheckHistoryAsync()
    {
        var scratch = Path.Combine(Path.GetTempPath(), $"LocalWhiteboard.HistoryCheck.{Guid.NewGuid():N}");
        var library = new NotebookLibrary(scratch);
        var database = library.Create("Cross-page history");
        var initial = database.Load();
        var first = initial.Pages.Single() with { Viewport = new Viewport(1.25, -26, -38) };
        var second = Page.Create("Second page", background: PaperBackground.Grid) with { Viewport = new Viewport(0.75, 38, 52) };
        await using (var writer = database.StartWriter())
        {
            Program.Require(writer.TryEnqueue(new NotebookWrite(initial with { Revision = 1, Pages = [first, second] })),
                "Could not create the two-page test notebook.");
            await writer.FlushAsync(1);
        }

        var window = new MainWindow(library, scratch);
        try
        {
            await Call(window, "OpenDatabaseAsync", database);
            Program.Require(window.Title == "Cross-page history — Local Whiteboard", "Opening the notebook did not set its window title.");
            var board = (BoardSurface)window.FindName("Board");
            var pageList = (ListBox)window.FindName("PageList");
            var rectangle = new Element(Guid.NewGuid(), ElementKind.Rectangle, new Bounds(100, 120, 80, 40),
                ElementTransform.Identity, Shape: new ShapeData(0xff183b64, 3));
            var text = new Element(Guid.NewGuid(), ElementKind.Text, new Bounds(175, 144, 130, 32),
                ElementTransform.Identity, Locked: true, Text: new TextData("A locked object", 18, 0xff184323));
            board.PasteElements([rectangle, text], new PointD(200, 160));
            var pasted = board.SelectedElements.ToArray();
            Program.Require(pasted is [{ Kind: ElementKind.Rectangle, Locked: false }, { Text.Value: "A locked object", Locked: true }] &&
                pasted[0].Id != rectangle.Id && pasted[1].Id != text.Id, "The pasted objects lost editability, new identities, or the lock.");

            await Call(window, "ShowPageAsync", second.Id, true, true);
            RequirePage(board, pageList, second, 1);
            board.ActualSize();
            var latestSecondView = board.Viewport;
            await Command(window, "Undo");
            RequirePage(board, pageList, first, 0);
            await Command(window, "Save");
            Program.Require(database.Load().LastPageId == first.Id && database.LoadPage(first.Id).Elements.IsEmpty,
                "Cross-page Undo did not save the removal of the complete pasted selection.");

            await Call(window, "ShowPageAsync", second.Id, true, true);
            RequirePage(board, pageList, second with { Viewport = latestSecondView }, 1);
            await Command(window, "Redo");
            RequirePage(board, pageList, first, 0);
            board.SelectElements(pasted.Select(element => element.Id));
            Program.Require(board.SelectedElements.SequenceEqual(pasted), "Cross-page Redo did not restore the editable objects and lock.");
            await Command(window, "Save");
            Program.Require(database.LoadPage(first.Id).Elements.SequenceEqual(pasted), "The redone paste did not reach SQLite.");

            var metadata = database.Load();
            await Call(window, "ApplyPageEditAsync", "Move page to Trash", PageOperations.Trash(metadata, first.Id), first.Id, second.Id, null);
            RequirePage(board, pageList, second with { Viewport = latestSecondView }, 0);
            await Command(window, "Undo");
            RequirePage(board, pageList, first, 0);
            board.SelectElements(pasted.Select(element => element.Id));
            Program.Require(board.SelectedElements.SequenceEqual(pasted), "Undoing page deletion lost its editable scene.");
            await Command(window, "Redo");
            RequirePage(board, pageList, second with { Viewport = latestSecondView }, 0);
            await Command(window, "Save");
            await Command(window, "Library");
            var libraryView = (FrameworkElement)window.FindName("LibraryView");
            Program.Require(board.CurrentPage is null && libraryView.Visibility == Visibility.Visible && !window.IsVisible,
                "The hidden test notebook could not close cleanly to the library.");
            Program.Require(window.Title == "Local Whiteboard", "The library retained the title of the closed notebook.");
            Console.WriteLine("PASS the Library action restored the generic window title after closing an open notebook");

            var reopened = library.Open(initial.Id).Load();
            Program.Require(reopened.LastPageId == second.Id && reopened.Pages[0].DeletedAt is not null &&
                reopened.Pages[1].Viewport == latestSecondView, "Cross-page history lost Trash, the last page, or the last viewport on reopen.");
        }
        finally
        {
            await Call(window, "CloseEditorAsync");
            window.Close();
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static void RequirePage(BoardSurface board, ListBox pageList, Page page, int index)
    {
        Program.Require(board.CurrentPage?.Id == page.Id && pageList.SelectedIndex == index && board.Viewport == page.Viewport,
            $"Expected {page.Title} at list position {index + 1} and its last viewport.");
    }

    private static async Task CheckLibraryTitleHistoryAsync()
    {
        var scratch = Path.Combine(Path.GetTempPath(), $"LocalWhiteboard.TitleHistoryCheck.{Guid.NewGuid():N}");
        var library = new NotebookLibrary(scratch);
        var renamed = library.Create("Original title");
        var untouched = library.Create("Other notebook");
        var window = new MainWindow(library, scratch);
        try
        {
            await Call(window, "RenameLibraryNotebookAsync", renamed.Id, "Renamed in Library");
            Program.Require(renamed.Load().Title == "Renamed in Library", "The Library rename did not commit.");

            await Call(window, "OpenDatabaseAsync", untouched);
            var undo = (Button)window.FindName("UndoButton");
            Program.Require(!undo.IsEnabled, "The Library rename appeared in another notebook's history.");
            await Command(window, "Library");

            await Call(window, "OpenDatabaseAsync", renamed);
            Program.Require(undo.IsEnabled, "A rename before first open is absent from the notebook's undo history.");
            await Command(window, "Undo");
            await Command(window, "Save");
            Program.Require(renamed.Load().Title == "Original title" && window.Title == "Original title — Local Whiteboard",
                "Undo did not restore the original title in SQLite and the editor window.");

            await Command(window, "Library");
            await Call(window, "OpenDatabaseAsync", renamed);
            await Command(window, "Redo");
            await Command(window, "Save");
            Program.Require(renamed.Load().Title == "Renamed in Library" && window.Title == "Renamed in Library — Local Whiteboard",
                "Redo after reopening did not restore the renamed title in SQLite and the editor window.");
        }
        finally
        {
            await Call(window, "CloseEditorAsync");
            window.Close();
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static async Task CheckPageLimitAsync()
    {
        var scratch = Path.Combine(Path.GetTempPath(), $"LocalWhiteboard.PageLimit.{Guid.NewGuid():N}");
        var library = new NotebookLibrary(scratch);
        var database = library.Create("Page limit check");
        var initial = database.Load();
        var active = initial.Pages.Single();
        var deletedAt = DateTimeOffset.UtcNow;
        var atCapacity = initial with
        {
            Revision = 1,
            Pages = [active, .. Enumerable.Range(2, DocumentValidation.MaxPages - 1)
                .Select(index => Page.Create($"Deleted page {index}") with { DeletedAt = deletedAt })]
        };
        await using (var writer = database.StartWriter())
        {
            Program.Require(writer.TryEnqueue(new NotebookWrite(atCapacity)), "Could not save the notebook at its page limit.");
            await writer.FlushAsync(atCapacity.Revision);
        }

        var window = new MainWindow(library, scratch);
        try
        {
            await Call(window, "OpenDatabaseAsync", database);
            foreach (var title in new[] { "First rename", "Second rename" })
            {
                var before = database.Load();
                var renamed = before with { Pages = before.Pages.SetItem(0, active with { Title = title }) };
                await Call(window, "ApplyPageEditAsync", "Rename page", renamed, active.Id, active.Id, null);
                await Command(window, "Save");
            }
            await Command(window, "Undo");
            await Command(window, "Save");
            var acknowledged = database.Load();
            var board = (BoardSurface)window.FindName("Board");
            var undo = (Button)window.FindName("UndoButton");
            var redo = (Button)window.FindName("RedoButton");
            Program.Require(undo.IsEnabled && redo.IsEnabled && board.CurrentPage?.Title == "First rename", "The test needs an active first page and undo/redo history.");

            var added = Page.Create("New page");
            await RejectPageEdit("Add page", acknowledged with { Pages = acknowledged.Pages.Add(added) }, added.Id, added.Id, new Scene(added.Id, []));
            var replacement = Page.Create("Page 1");
            var trashLast = PageOperations.Trash(acknowledged with { Pages = acknowledged.Pages.Add(replacement) }, active.Id);
            await RejectPageEdit("Move page to Trash", trashLast, active.Id, replacement.Id, null);

            await Command(window, "Redo");
            await Command(window, "Save");
            var redone = database.Load();
            Program.Require(redone.Revision == acknowledged.Revision + 1 && redone.LastPageId == active.Id && redone.Pages[0].Title == "Second rename",
                "The rejected page edits blocked a later save or changed which edit was redone.");

            async Task RejectPageEdit(string label, Notebook invalid, Guid affectedId, Guid openId, Scene? scene)
            {
                try
                {
                    await Call(window, "ApplyPageEditAsync", label, invalid, affectedId, openId, scene);
                    throw new InvalidOperationException($"{label} accepted a page record past the supported limit.");
                }
                catch (InvalidDataException error)
                {
                    Program.Require(error.Message.Contains("including pages in Trash", StringComparison.Ordinal), "Page limit guidance omitted the Trash count.");
                }
                await Command(window, "Save");
                var saved = database.Load();
                Program.Require(saved.Revision == acknowledged.Revision && saved.LastPageId == active.Id && saved.Pages.SequenceEqual(acknowledged.Pages) &&
                    board.CurrentPage?.Id == active.Id && undo.IsEnabled && redo.IsEnabled,
                    $"Rejected '{label}' changed the active page, history or acknowledged revision.");
            }
        }
        finally
        {
            await Call(window, "CloseEditorAsync");
            window.Close();
            Directory.Delete(scratch, recursive: true);
        }
    }

    internal static Task<object?> Command(MainWindow window, string name) => Call(window, "ExecuteActionAsync", name, null);

    internal static async Task<object?> Call(MainWindow window, string name, params object?[] args)
    {
        var method = typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pending = (Task)method.Invoke(window, args)!;
        await pending;
        return pending is Task<bool> check ? check.Result : null;
    }
}
