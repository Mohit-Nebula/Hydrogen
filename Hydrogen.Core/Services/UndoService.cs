using System.Collections.Concurrent;
using Hydrogen.Core.Data;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Tracks recent file moves and renames so Ctrl+Z or History Undo restores items cleanly,
/// including cross-volume moves via FileSystemService.MoveItemSafe.
/// </summary>
public sealed class UndoService
{
    private const int MaxUndoStackSize = 50;

    private readonly LinkedList<UndoableOperation> _undoStack = new();
    private readonly ConcurrentDictionary<long, byte> _inFlightHistoryIds = new();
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

    public string? PeekDescription
    {
        get
        {
            lock (_lock)
            {
                return _undoStack.First?.Value.Description;
            }
        }
    }

    public void Record(UndoableOperation operation)
    {
        lock (_lock)
        {
            _undoStack.AddFirst(operation);
            while (_undoStack.Count > MaxUndoStackSize)
            {
                _undoStack.RemoveLast();
            }
        }
    }

    public (bool Success, string Message) UndoLast()
    {
        UndoableOperation? op;
        lock (_lock)
        {
            if (_undoStack.First is null)
            {
                return (false, "Nothing to undo.");
            }
            op = _undoStack.First.Value;
            _undoStack.RemoveFirst();
        }

        return ExecuteUndo(op);
    }

    public (bool Success, string Message) UndoAutoWatchEntry(long historyId)
    {
        if (!_inFlightHistoryIds.TryAdd(historyId, 0))
        {
            return (false, "Undo is already in progress for this item.");
        }

        try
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
        finally
        {
            _inFlightHistoryIds.TryRemove(historyId, out _);
        }
    }

    private (bool Success, string Message) ExecuteUndo(UndoableOperation op)
    {
        try
        {
            var prevDir = Path.GetDirectoryName(op.PreviousPath);
            if (string.IsNullOrWhiteSpace(prevDir))
            {
                return (false, "Invalid original directory.");
            }

            bool isDir = Directory.Exists(op.CurrentPath);
            bool isFile = File.Exists(op.CurrentPath);
            if (!isDir && !isFile)
            {
                return (false, $"Item no longer exists at {Path.GetFileName(op.CurrentPath)}.");
            }

            Directory.CreateDirectory(prevDir);

            string desiredName = Path.GetFileName(op.PreviousPath);
            string currentName = Path.GetFileName(op.CurrentPath);
            string currentDir = Path.GetDirectoryName(op.CurrentPath) ?? string.Empty;

            string target;
            if (string.Equals(Path.TrimEndingDirectorySeparator(currentDir), Path.TrimEndingDirectorySeparator(prevDir), StringComparison.OrdinalIgnoreCase))
            {
                // Same directory rename undo
                target = op.PreviousPath;
                if ((File.Exists(target) || Directory.Exists(target)) &&
                    !string.Equals(op.CurrentPath, target, StringComparison.OrdinalIgnoreCase))
                {
                    target = FileSystemService.GetCollisionSafePath(prevDir, desiredName, isDir);
                }

                target = _fileSystem.RenameItem(op.CurrentPath, Path.GetFileName(target));
            }
            else
            {
                // Move undo (handles cross-volume C:\ <-> D:\ cleanly!)
                target = _fileSystem.MoveItemSafe(op.CurrentPath, prevDir);
                if (!string.Equals(Path.GetFileName(target), desiredName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(currentName, desiredName, StringComparison.OrdinalIgnoreCase) == false)
                {
                    try
                    {
                        string safeName = Path.GetFileName(FileSystemService.GetCollisionSafePath(prevDir, desiredName, isDir));
                        target = _fileSystem.RenameItem(target, safeName);
                    }
                    catch
                    {
                        // Keep moved path if original name could not be restored
                    }
                }
            }

            _database.UpdateTagAndNotePath(op.CurrentPath, target);

            if (isDir)
            {
                _database.UpdatePinnedFolderPath(op.CurrentPath, target);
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
