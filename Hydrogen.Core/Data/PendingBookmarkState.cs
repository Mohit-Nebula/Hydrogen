using Hydrogen.Core.Models;

namespace Hydrogen.Core.Data;

/// <summary>
/// Tracks unsaved page-structure remappings (delete/reorder/merge) and optional bookmark toggles
/// for a single open or hibernated PDF tab so SQLite PdfBookmarks are updated only after a
/// successful save and cleanly discarded on "Don't Save".
/// </summary>
public sealed class PendingBookmarkState
{
    private Dictionary<int, int>? _pendingPageMap;
    private List<PdfBookmarkEntry>? _pendingBookmarks;
    private long _nextPendingBookmarkId = -1;

    public IReadOnlyDictionary<int, int>? PendingPageMap => _pendingPageMap;
    public IReadOnlyList<PdfBookmarkEntry>? MaterializedBookmarks => _pendingBookmarks;
    public bool HasPendingPageMap => _pendingPageMap is not null;
    public bool HasPendingChanges => _pendingPageMap is not null || _pendingBookmarks is not null;

    public void ApplyPageMap(int previousPageCount, IReadOnlyDictionary<int, int> stepMap)
    {
        if (previousPageCount <= 0) return;

        _pendingPageMap = DatabaseService.ComposePageMap(_pendingPageMap, previousPageCount, stepMap);
        if (_pendingBookmarks is not null)
        {
            _pendingBookmarks = DatabaseService.ProjectBookmarks(_pendingBookmarks, stepMap);
        }
    }

    public IReadOnlyList<PdfBookmarkEntry> ResolveEffectiveBookmarks(IReadOnlyList<PdfBookmarkEntry> persistedBookmarks)
    {
        if (_pendingBookmarks is not null)
        {
            return _pendingBookmarks.OrderBy(b => b.PageIndex).ToList();
        }
        if (_pendingPageMap is not null)
        {
            return DatabaseService.ProjectBookmarks(persistedBookmarks, _pendingPageMap);
        }
        return persistedBookmarks;
    }

    public bool ToggleBookmark(
        string filePath,
        IReadOnlyList<PdfBookmarkEntry> persistedBookmarks,
        int currentPageIndex,
        string? title = null)
    {
        if (currentPageIndex < 0) return false;

        EnsureMaterialized(persistedBookmarks);
        var existing = _pendingBookmarks!.FirstOrDefault(b => b.PageIndex == currentPageIndex);
        if (existing is not null)
        {
            _pendingBookmarks!.Remove(existing);
            return false;
        }

        _pendingBookmarks!.Add(new PdfBookmarkEntry
        {
            Id = _nextPendingBookmarkId--,
            FilePath = filePath,
            PageIndex = currentPageIndex,
            Title = string.IsNullOrWhiteSpace(title) ? $"Page {currentPageIndex + 1}" : title.Trim(),
            CreatedUtc = DateTime.UtcNow.ToString("O")
        });
        _pendingBookmarks.Sort((a, b) => a.PageIndex.CompareTo(b.PageIndex));
        return true;
    }

    public bool RemoveBookmark(IReadOnlyList<PdfBookmarkEntry> persistedBookmarks, long id)
    {
        EnsureMaterialized(persistedBookmarks);
        return _pendingBookmarks!.RemoveAll(b => b.Id == id) > 0;
    }

    public int CommitToDatabase(DatabaseService database, string filePath)
    {
        if (!HasPendingChanges) return 0;

        int count;
        if (_pendingBookmarks is not null)
        {
            count = database.ReplacePdfBookmarks(filePath, _pendingBookmarks);
        }
        else
        {
            count = database.RemapPdfBookmarks(filePath, _pendingPageMap!);
        }

        Clear();
        return count;
    }

    public void Clear()
    {
        _pendingPageMap = null;
        _pendingBookmarks = null;
        _nextPendingBookmarkId = -1;
    }

    private void EnsureMaterialized(IReadOnlyList<PdfBookmarkEntry> persistedBookmarks)
    {
        if (_pendingBookmarks is not null) return;

        _pendingBookmarks = _pendingPageMap is not null
            ? DatabaseService.ProjectBookmarks(persistedBookmarks, _pendingPageMap)
            : persistedBookmarks.Select(b => new PdfBookmarkEntry
            {
                Id = b.Id,
                FilePath = b.FilePath,
                PageIndex = b.PageIndex,
                Title = b.Title,
                CreatedUtc = b.CreatedUtc
            }).ToList();
    }
}
