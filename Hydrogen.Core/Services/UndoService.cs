using Hydrogen.Core.Data;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Tracks recent file moves and renames so Ctrl+Z or History Undo restores items cleanly.
/// </summary>
public sealed class UndoService
{
    private const int MaxUndoDepth = 100;
    private readonly LinkedList<UndoableOperation> _undoStack = new();
    private readonly object _lock = new();
    private readonly DatabaseService _database;
    private readonly FileSystemService _fileSystem;

    public UndoService(DatabaseService database, FileSystemService fileSystem)
    {
        _database = database;
        _fileSystem = fileSystem;
    }

    public bool CanUndo
    {
        get
        {
            lock (_lock)
            {
                return _undoStack.Count > 0;
            }
        }
    }

    public void Record(UndoableOperation operation)
    {
        lock (_lock)
        {
            _undoStack.AddLast(operation);
            while (_undoStack.Count > MaxUndoDepth)
            {
                _undoStack.RemoveFirst();
            }
        }
    }

    public (bool Success, string Message) UndoLast()
    {
        while (true)
        {
            UndoableOperation op;
            lock (_lock)
            {
                if (_undoStack.Count == 0)
                {
                    return (false, "Nothing to undo.");
                }
                op = _undoStack.Last!.Value;
                _undoStack.RemoveLast();
            }

            if (op.AutoWatchHistoryId.HasValue)
            {
                var entry = _database.GetAutoWatchHistoryById(op.AutoWatchHistoryId.Value);
                if (entry is null || entry.IsUndone)
                {
                    continue; // Already undone via history drawer — skip without touching newer file at that path
                }
            }

            var result = ExecuteUndo(op);
            if (!result.Success)
            {
                // Keep on stack so user can retry after unlocking file
                lock (_lock)
                {
                    _undoStack.AddLast(op);
                    while (_undoStack.Count > MaxUndoDepth)
                    {
                        _undoStack.RemoveFirst();
                    }
                }
            }
            return result;
        }
    }

    public (bool Success, string Message) UndoAutoWatchEntry(long historyId)
    {
        var entry = _database.GetAutoWatchHistoryById(historyId);
        if (entry is null)
        {
            return (false, "History entry not found.");
        }
        if (entry.IsUndone)
        {
            return (false, "This move was already undone.");
        }

        var op = new UndoableOperation(
            Description: $"Undo {entry.FileName}",
            CurrentPath: entry.DestinationPath,
            PreviousPath: entry.OriginalPath,
            AutoWatchHistoryId: entry.Id);

        return ExecuteUndo(op);
    }

    private (bool Success, string Message) ExecuteUndo(UndoableOperation op)
    {
        try
        {
            string currentFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(op.CurrentPath));
            string prevFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(op.PreviousPath));
            var prevDir = Path.GetDirectoryName(prevFull);
            if (string.IsNullOrWhiteSpace(prevDir))
            {
                return (false, "Invalid original directory.");
            }

            bool isDir = Directory.Exists(currentFull);
            if (!isDir && !File.Exists(currentFull))
            {
                return (false, $"Item no longer exists at {Path.GetFileName(currentFull)}.");
            }

            Directory.CreateDirectory(prevDir);

            string target = _fileSystem.MoveItemSafe(currentFull, prevDir);
            string desiredName = Path.GetFileName(prevFull);
            string movedName = Path.GetFileName(target);
            if (!string.IsNullOrEmpty(desiredName) && !string.Equals(desiredName, movedName, StringComparison.OrdinalIgnoreCase))
            {
                string desiredPath = Path.Combine(prevDir, desiredName);
                if (!File.Exists(desiredPath) && !Directory.Exists(desiredPath))
                {
                    target = _fileSystem.RenameItem(target, desiredName);
                }
            }

            _database.UpdateTagAndNotePath(currentFull, target);
            if (isDir)
            {
                _database.UpdatePinnedFolderPath(currentFull, target);
            }

            if (op.AutoWatchHistoryId.HasValue)
            {
                _database.MarkAutoWatchHistoryUndone(op.AutoWatchHistoryId.Value);
            }

            return (true, $"Restored {Path.GetFileName(target)}");
        }
        catch (Exception ex)
        {
            return (false, $"Undo failed: {ex.Message}");
        }
    }
}
