using System.Collections.Concurrent;
using Hydrogen.Core.Data;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Zero-CPU background FileSystemWatcher organizer that matches multi-level AND/OR keyword rules,
/// waits safely for browser write locks to clear, and logs every move for 1-click Undo.
/// </summary>
public sealed class AutoWatchService : IDisposable
{
    private static readonly HashSet<string> TempExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".crdownload", ".part", ".tmp", ".opdownload", ".download", ".partial"
    };

    private readonly DatabaseService _database;
    private readonly FileSystemService _fileSystem;
    private readonly UndoService _undoService;
    private readonly object _watcherLock = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, byte> _inFlightPaths = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool _isEnabled;
    private int _disposed;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public AutoWatchService(
        DatabaseService database,
        FileSystemService fileSystem,
        UndoService undoService)
    {
        _database = database;
        _fileSystem = fileSystem;
        _undoService = undoService;
    }

    public event EventHandler<AutoWatchHistoryEntry>? FileOrganized;
    public event EventHandler<bool>? EnabledStateChanged;

    public bool IsEnabled => _isEnabled;

    public void SetEnabled(bool enabled)
    {
        bool changed;
        lock (_watcherLock)
        {
            if (IsDisposed) return;
            if (_isEnabled == enabled && (_watchers.Count > 0) == enabled)
            {
                return;
            }

            _isEnabled = enabled;
            changed = true;
            if (enabled)
            {
                ReloadWatchersInternal();
            }
            else
            {
                StopWatchersInternal();
            }
        }

        if (changed)
        {
            EnabledStateChanged?.Invoke(this, enabled);
        }
    }

    public void ReloadWatchers()
    {
        lock (_watcherLock)
        {
            ReloadWatchersInternal();
        }
    }

    private void ReloadWatchersInternal()
    {
        StopWatchersInternal();
        if (IsDisposed || !_isEnabled)
        {
            return;
        }

        foreach (var source in _database.GetAutoWatchSources())
        {
            if (!source.IsEnabled || !Directory.Exists(source.FolderPath))
            {
                continue;
            }

            try
            {
                var watcher = new FileSystemWatcher(source.FolderPath)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                    InternalBufferSize = 32 * 1024
                };

                watcher.Created += OnFileActivity;
                watcher.Renamed += OnFileRenamed;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch
            {
                // Skip inaccessible directories
            }
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, _lifetimeCts.Token).ConfigureAwait(false);
                if (!IsDisposed && _isEnabled)
                {
                    ReloadWatchers();
                }
            }
            catch
            {
                // Shutdown or recovery race
            }
        });
    }

    public static bool MatchesKeywordPattern(string fileName, string pattern)
    {
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        if (pattern.Trim() == "*")
        {
            return true;
        }

        var orGroups = pattern.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var orGroup in orGroups)
        {
            var andTerms = orGroup.Split(new[] { '+', '&' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (andTerms.Length == 0)
            {
                continue;
            }

            bool hasTerm = false;
            bool allMatch = true;
            foreach (var term in andTerms)
            {
                if (string.IsNullOrEmpty(term))
                {
                    continue;
                }
                hasTerm = true;
                if (!fileName.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    allMatch = false;
                    break;
                }
            }

            if (hasTerm && allMatch)
            {
                return true;
            }
        }

        return false;
    }

    private void OnFileActivity(object sender, FileSystemEventArgs e)
    {
        if (!_isEnabled || IsDisposed)
        {
            return;
        }
        QueueCandidate(e.FullPath);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (!_isEnabled || IsDisposed)
        {
            return;
        }
        QueueCandidate(e.FullPath);
    }

    private void QueueCandidate(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        if (!_inFlightPaths.TryAdd(fullPath, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ProcessFileAsync(fullPath, _lifetimeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AutoWatch error for '{fullPath}': {ex.Message}");
            }
            finally
            {
                _inFlightPaths.TryRemove(fullPath, out _);
            }
        });
    }

    private async Task ProcessFileAsync(string fullPath, CancellationToken ct)
    {
        // Let initial shell/browser rename settle
        await Task.Delay(350, ct).ConfigureAwait(false);

        if (!_isEnabled || IsDisposed || !File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            return;
        }

        if (IsTemporaryOrHiddenName(fullPath))
        {
            return;
        }

        var fileName = Path.GetFileName(fullPath);
        var rules = _database.GetAutoWatchRules();
        AutoWatchRule? matched = MatchRules(fileName, rules);

        bool alreadyUnlocked = false;
        if (matched is null)
        {
            if (!await WaitForFileUnlockedAsync(fullPath, ct).ConfigureAwait(false) || !_isEnabled || IsDisposed || !File.Exists(fullPath))
            {
                return;
            }
            alreadyUnlocked = true;

            var snippet = ExtractSearchableTextSnippet(fullPath);
            if (!string.IsNullOrWhiteSpace(snippet))
            {
                matched = MatchRules(snippet, rules);
            }
        }

        if (matched is null || string.IsNullOrWhiteSpace(matched.DestinationPath) || !Path.IsPathRooted(matched.DestinationPath))
        {
            return;
        }

        // Avoid moving if file is already inside the destination directory (canonicalized comparison prevents loops)
        string currentDirNorm;
        string destDirNorm;
        try
        {
            currentDirNorm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetDirectoryName(fullPath) ?? string.Empty));
            destDirNorm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(matched.DestinationPath));
        }
        catch
        {
            return;
        }

        if (string.Equals(currentDirNorm, destDirNorm, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!alreadyUnlocked)
        {
            bool ready = await WaitForFileUnlockedAsync(fullPath, ct).ConfigureAwait(false);
            if (!ready || !_isEnabled || IsDisposed || !File.Exists(fullPath))
            {
                return;
            }
        }

        try
        {
            var finalPath = _fileSystem.MoveItemSafe(fullPath, destDirNorm);
            _database.UpdateTagAndNotePath(fullPath, finalPath);

            var ruleLabel = string.IsNullOrWhiteSpace(matched.RuleName)
                ? matched.KeywordPattern
                : matched.RuleName;

            var entry = _database.AddAutoWatchHistory(fullPath, finalPath, ruleLabel);
            _undoService.Record(new UndoableOperation(
                Description: $"Auto-organized {fileName}",
                CurrentPath: finalPath,
                PreviousPath: fullPath,
                AutoWatchHistoryId: entry.Id));

            FileOrganized?.Invoke(this, entry);
        }
        catch
        {
            // Leave file untouched if destination cannot be written
        }
    }

    private static AutoWatchRule? MatchRules(string candidateText, IReadOnlyList<AutoWatchRule> rules)
    {
        foreach (var rule in rules)
        {
            if (!rule.IsEnabled || string.IsNullOrWhiteSpace(rule.DestinationPath))
            {
                continue;
            }

            if (MatchesKeywordPattern(candidateText, rule.KeywordPattern))
            {
                return rule;
            }
        }
        return null;
    }

    private string ExtractSearchableTextSnippet(string fullPath)
    {
        try
        {
            var ext = Path.GetExtension(fullPath);
            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                return FileSystemService.ReadPdfPreview(fullPath, maxPages: 1, maxChars: 2048);
            }

            var kind = FileSystemService.ClassifyFile(ext);
            if (kind is FileEntryKind.Document or FileEntryKind.Code)
            {
                if (ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    return _fileSystem.ReadTextPreviewRaw(fullPath, maxBytes: 16384);
                }
            }
        }
        catch
        {
            // Best-effort text inspection
        }
        return string.Empty;
    }

    private static bool IsTemporaryOrHiddenName(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(name))
        {
            return true;
        }

        if (name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith(".", StringComparison.Ordinal))
        {
            return true;
        }

        var ext = Path.GetExtension(name);
        if (TempExtensions.Contains(ext))
        {
            return true;
        }

        try
        {
            var attrs = File.GetAttributes(fullPath);
            const FileAttributes skipMask =
                FileAttributes.Hidden |
                FileAttributes.System |
                FileAttributes.Temporary |
                FileAttributes.ReparsePoint |
                FileAttributes.Offline;
            if ((attrs & skipMask) != 0)
            {
                return true;
            }
            int rawAttrs = (int)attrs;
            if ((rawAttrs & (Interop.NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | Interop.NativeMethods.FILE_ATTRIBUTE_RECALL_ON_OPEN)) != 0)
            {
                return true;
            }
        }
        catch
        {
            // Ignore attribute read race
        }

        return false;
    }

    private static async Task<bool> WaitForFileUnlockedAsync(string path, CancellationToken ct)
    {
        int delayMs = 300;
        for (int attempt = 0; attempt < 15; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                delayMs = Math.Min(1500, delayMs + 200);
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
        return false;
    }

    private void StopAllWatchers()
    {
        lock (_watcherLock)
        {
            StopWatchersInternal();
        }
    }

    private void StopWatchersInternal()
    {
        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnFileActivity;
            watcher.Renamed -= OnFileRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try { _lifetimeCts.Cancel(); } catch { }
        StopAllWatchers();
        _lifetimeCts.Dispose();
    }
}
