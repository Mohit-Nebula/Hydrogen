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

    private bool _isEnabled;
    private bool _disposed;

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
        if (_isEnabled == enabled && _watchers.Count > 0 == enabled)
        {
            return;
        }

        _isEnabled = enabled;
        if (enabled)
        {
            ReloadWatchers();
        }
        else
        {
            StopAllWatchers();
        }

        EnabledStateChanged?.Invoke(this, _isEnabled);
    }

    public void ReloadWatchers()
    {
        lock (_watcherLock)
        {
            StopWatchersInternal();
            if (_disposed || !_isEnabled)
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
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch
                {
                    // Skip inaccessible directories
                }
            }
        }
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

        var orGroups = pattern.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var orGroup in orGroups)
        {
            var andTerms = orGroup.Split(new[] { '+', '&' }, StringSplitOptions.RemoveEmptyEntries);
            if (andTerms.Length == 0)
            {
                continue;
            }

            bool allMatch = true;
            foreach (var rawTerm in andTerms)
            {
                var term = rawTerm.Trim();
                if (string.IsNullOrEmpty(term))
                {
                    continue;
                }
                if (!fileName.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                return true;
            }
        }

        return false;
    }

    private void OnFileActivity(object sender, FileSystemEventArgs e)
    {
        if (!_isEnabled || _disposed)
        {
            return;
        }
        QueueCandidate(e.FullPath);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (!_isEnabled || _disposed)
        {
            return;
        }
        QueueCandidate(e.FullPath);
    }

    private void QueueCandidate(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || IsTemporaryOrHiddenName(fullPath))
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
                await ProcessFileAsync(fullPath).ConfigureAwait(false);
            }
            finally
            {
                _inFlightPaths.TryRemove(fullPath, out _);
            }
        });
    }

    private async Task ProcessFileAsync(string fullPath)
    {
        // Let initial shell/browser rename settle
        await Task.Delay(350).ConfigureAwait(false);

        if (!_isEnabled || _disposed || !File.Exists(fullPath) || Directory.Exists(fullPath))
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
            if (!await WaitForFileUnlockedAsync(fullPath).ConfigureAwait(false) || !_isEnabled || _disposed || !File.Exists(fullPath))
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

        if (matched is null)
        {
            return;
        }

        // Avoid moving if file is already inside the destination directory
        var currentDir = Path.GetDirectoryName(fullPath) ?? string.Empty;
        if (string.Equals(
            Path.TrimEndingDirectorySeparator(currentDir),
            Path.TrimEndingDirectorySeparator(matched.DestinationPath),
            StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!alreadyUnlocked)
        {
            bool ready = await WaitForFileUnlockedAsync(fullPath).ConfigureAwait(false);
            if (!ready || !_isEnabled || _disposed || !File.Exists(fullPath))
            {
                return;
            }
        }

        try
        {
            var finalPath = _fileSystem.MoveItemSafe(fullPath, matched.DestinationPath);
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
                    return _fileSystem.ReadTextPreview(fullPath, maxBytes: 16384);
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
            if ((attrs & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.Temporary)) != 0)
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

    private static async Task<bool> WaitForFileUnlockedAsync(string path)
    {
        int delayMs = 300;
        for (int attempt = 0; attempt < 15; attempt++)
        {
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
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
            watcher.Dispose();
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        StopAllWatchers();
    }
}
