using Hydrogen.Core.Data;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Tracks recent file moves and renames so Ctrl+Z or History Undo restores items cleanly.
/// </summary>
public sealed class UndoService
{
    private readonly Stack<UndoableOperation> _undoStack = new();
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
            _undoStack.Push(operation);
        }
    }

    public (bool Success, string Message) UndoLast()
    {
        UndoableOperation? op;
        lock (_lock)
        {
            if (_undoStack.Count == 0)
            {
                return (false, "Nothing to undo.");
            }
            op = _undoStack.Pop();
        }

        return ExecuteUndo(op);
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
            var prevDir = Path.GetDirectoryName(op.PreviousPath);
            if (string.IsNullOrWhiteSpace(prevDir))
            {
                return (false, "Invalid original directory.");
            }

            if (!File.Exists(op.CurrentPath) && !Directory.Exists(op.CurrentPath))
            {
                return (false, $"Item no longer exists at {Path.GetFileName(op.CurrentPath)}.");
            }

            Directory.CreateDirectory(prevDir);

            string target = op.PreviousPath;
            if (File.Exists(target) || Directory.Exists(target))
            {
                target = FileSystemService.GetCollisionSafePath(
                    prevDir,
                    Path.GetFileName(op.PreviousPath),
                    Directory.Exists(op.CurrentPath));
            }

            if (Directory.Exists(op.CurrentPath))
            {
                Directory.Move(op.CurrentPath, target);
            }
            else
            {
                File.Move(op.CurrentPath, target);
            }

            _database.UpdateTagAndNotePath(op.CurrentPath, target);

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
