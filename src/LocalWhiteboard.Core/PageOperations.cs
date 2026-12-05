using System.Collections.Immutable;

namespace LocalWhiteboard.Core;

public static class PageOperations
{
    public static (Page Page, Scene Scene) Duplicate(Page page, Scene scene, string? title = null)
    {
        if (page.Id != scene.PageId)
            throw new ArgumentException("The scene belongs to a different page.", nameof(scene));

        var duplicateTitle = title ?? DuplicateTitle(page.Title);
        var copy = page with { Id = Guid.NewGuid(), Title = duplicateTitle, DeletedAt = null };
        var elements = scene.Elements.Select(element => element with { Id = Guid.NewGuid() }).ToImmutableArray();
        return (copy, new Scene(copy.Id, elements));
    }

    public static string DuplicateTitle(string title)
    {
        const string suffix = " (copy)";
        return string.Concat(title.AsSpan(0, Math.Min(title.Length, 250 - suffix.Length)).TrimEnd(), suffix);
    }

    public static Notebook Move(Notebook notebook, Guid pageId, int activeIndex)
    {
        var index = FindIndex(notebook, pageId);
        var source = notebook.Pages[index];
        if (source.DeletedAt is not null)
            throw new InvalidOperationException("Restore the page before reordering it.");

        var activePages = notebook.Pages.Where(page => page.DeletedAt is null).ToArray();
        if (activeIndex < 0 || activeIndex >= activePages.Length)
            throw new ArgumentOutOfRangeException(nameof(activeIndex));
        if (activePages[activeIndex].Id == pageId)
            return notebook;

        var targetIndex = FindIndex(notebook, activePages[activeIndex].Id);
        return notebook with { Pages = notebook.Pages.RemoveAt(index).Insert(targetIndex, source) };
    }

    public static Notebook Trash(Notebook notebook, Guid pageId)
    {
        var index = FindIndex(notebook, pageId);
        var page = notebook.Pages[index];
        if (page.DeletedAt is not null)
            return notebook;

        var pages = notebook.Pages.SetItem(index, page with { DeletedAt = DateTimeOffset.UtcNow });
        var lastPage = notebook.LastPageId;
        if (lastPage == pageId)
        {
            lastPage = pages.Skip(index + 1).FirstOrDefault(candidate => candidate.DeletedAt is null)?.Id ??
                pages.Take(index).LastOrDefault(candidate => candidate.DeletedAt is null)?.Id;
        }
        return notebook with { Pages = pages, LastPageId = lastPage };
    }

    public static Notebook Restore(Notebook notebook, Guid pageId)
    {
        var index = FindIndex(notebook, pageId);
        var page = notebook.Pages[index];
        if (page.DeletedAt is null)
            return notebook;

        return notebook with
        {
            Pages = notebook.Pages.SetItem(index, page with { DeletedAt = null }),
            LastPageId = notebook.LastPageId ?? pageId
        };
    }

    private static int FindIndex(Notebook notebook, Guid pageId)
    {
        for (var index = 0; index < notebook.Pages.Length; index++)
            if (notebook.Pages[index].Id == pageId)
                return index;

        throw new InvalidOperationException("The page does not belong to this notebook.");
    }
}

public sealed record DocumentEdit(string Label, Guid? PageId, Notebook Before, Notebook After,
    Scene? BeforeScene = null, Scene? AfterScene = null);

public sealed class EditHistory(int capacity = 100)
{
    private readonly int _capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    private readonly List<DocumentEdit> _edits = [];
    private int _nextEdit;

    public bool CanUndo => _nextEdit > 0;
    public bool CanRedo => _nextEdit < _edits.Count;

    public void Push(DocumentEdit edit)
    {
        if (edit.Before.Id != edit.After.Id)
            throw new ArgumentException("An edit cannot change the notebook's identity.", nameof(edit));
        if (edit.BeforeScene is { } before && before.PageId != edit.PageId ||
            edit.AfterScene is { } after && after.PageId != edit.PageId)
            throw new ArgumentException("The history scene does not belong to the page being edited.", nameof(edit));

        _edits.RemoveRange(_nextEdit, _edits.Count - _nextEdit);
        _edits.Add(edit);
        if (_edits.Count > _capacity)
            _edits.RemoveAt(0);
        _nextEdit = _edits.Count;
    }

    public DocumentEdit? Undo() => CanUndo ? _edits[--_nextEdit] : null;
    public DocumentEdit? Redo() => CanRedo ? _edits[_nextEdit++] : null;
}
