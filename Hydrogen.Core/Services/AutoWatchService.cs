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
    private readonly List<AutoWatchEngineWatcherInfo> _watcherInfos = new();
    private readonly ConcurrentDictionary<string, byte> _inFlightPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _retryCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _engineLogs = new();
    private const int MaxEngineLogEntries = 150;

    private volatile bool _isEnabled;
    private volatile bool _disposed;
    private volatile string? _lastError;
    private volatile string? _lastOrganizedSummary;
    private int _scanInProgress;
    private int _reloadScheduled;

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

    public IReadOnlyList<string> GetEngineLogs() => _engineLogs.ToArray();

    public void ClearEngineLogs()
    {
        while (_engineLogs.TryDequeue(out _)) { }
    }

    private void AppendEngineLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _engineLogs.Enqueue(line);
        while (_engineLogs.Count > MaxEngineLogEntries && _engineLogs.TryDequeue(out _)) { }
    }

    public AutoWatchEngineStatus GetEngineStatus()
    {
        lock (_watcherLock)
        {
            return new AutoWatchEngineStatus(
                IsEnabled: _isEnabled,
                ActiveWatcherCount: _watchers.Count,
                InFlightCount: _inFlightPaths.Count,
                LastOrganizedSummary: _lastOrganizedSummary,
                LastError: _lastError,
                Watchers: _watcherInfos.ToList());
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_watcherLock)
        {
            if (_isEnabled == enabled && (_watchers.Count > 0) == enabled)
            {
                return;
            }
            _isEnabled = enabled;
        }

        if (enabled)
        {
            AppendEngineLog("AutoWatcher engine enabled.");
            ReloadWatchers();
        }
        else
        {
            AppendEngineLog("AutoWatcher engine paused.");
            StopAllWatchers();
        }

        EnabledStateChanged?.Invoke(this, _isEnabled);
    }

    public void ReloadWatchers()
    {
        lock (_watcherLock)
        {
            StopWatchersInternal();
            _lastError = null;
            if (_disposed || !_isEnabled)
            {
                foreach (var src in _database.GetAutoWatchSources())
                {
                    _watcherInfos.Add(new AutoWatchEngineWatcherInfo(
                        src.Id,
                        src.FolderPath,
                        src.IncludeSubdirectories,
                        IsWatching: false,
                        StatusMessage: "Engine paused"));
                }
                return;
            }

            foreach (var source in _database.GetAutoWatchSources())
            {
                if (!source.IsEnabled)
                {
                    _watcherInfos.Add(new AutoWatchEngineWatcherInfo(
                        source.Id,
                        source.FolderPath,
                        source.IncludeSubdirectories,
                        IsWatching: false,
                        StatusMessage: "Source paused"));
                    continue;
                }

                if (!Directory.Exists(source.FolderPath))
                {
                    _watcherInfos.Add(new AutoWatchEngineWatcherInfo(
                        source.Id,
                        source.FolderPath,
                        source.IncludeSubdirectories,
                        IsWatching: false,
                        StatusMessage: "Folder not found"));
                    continue;
                }

                try
                {
                    var watcher = new FileSystemWatcher(source.FolderPath)
                    {
                        IncludeSubdirectories = source.IncludeSubdirectories,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                        InternalBufferSize = source.IncludeSubdirectories ? 64 * 1024 : 32 * 1024
                    };

                    watcher.Created += OnFileActivity;
                    watcher.Changed += OnFileActivity;
                    watcher.Renamed += OnFileRenamed;
                    watcher.Error += OnWatcherError;
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);

                    _watcherInfos.Add(new AutoWatchEngineWatcherInfo(
                        source.Id,
                        source.FolderPath,
                        source.IncludeSubdirectories,
                        IsWatching: true,
                        StatusMessage: source.IncludeSubdirectories
                            ? "Listening (with subfolders)"
                            : "Listening (folder root only)"));
                }
                catch (Exception ex)
                {
                    _lastError = $"{source.FolderPath}: {ex.Message}";
                    AppendEngineLog($"Watcher error for {source.FolderPath}: {ex.Message}");
                    _watcherInfos.Add(new AutoWatchEngineWatcherInfo(
                        source.Id,
                        source.FolderPath,
                        source.IncludeSubdirectories,
                        IsWatching: false,
                        StatusMessage: $"Error: {ex.Message}"));
                }
            }
            AppendEngineLog($"Watchers reloaded: {_watchers.Count} active listener(s).");
        }
    }

    public static string NormalizeKeywordPatternInput(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return string.Empty;
        }

        var pipeParts = rawInput.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var normalized = new List<string>(pipeParts.Length);
        foreach (var part in pipeParts)
        {
            var trimmed = part.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            // Preserve commas inside natural English phrases like "work, power and energy"
            if (trimmed.Contains(',') && !trimmed.Contains(" and ", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var cPart in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var ct = cPart.Trim();
                    if (!string.IsNullOrEmpty(ct)) normalized.Add(ct);
                }
            }
            else
            {
                normalized.Add(trimmed);
            }
        }

        return string.Join(" | ", normalized);
    }

    public AutoWatchMatchTraceResult MatchRuleWithTrace(
        string fileName,
        string? contentSnippet = null,
        string? sourceFullPath = null,
        bool specificRulesOnly = false)
    {
        var rules = _database.GetAutoWatchRules();
        string fullOrName = !string.IsNullOrWhiteSpace(sourceFullPath) ? sourceFullPath : fileName;
        var trace = new List<AutoWatchRuleTraceEntry>(rules.Count);

        if (!string.IsNullOrWhiteSpace(sourceFullPath) && IsInsideAnyRuleDestination(sourceFullPath, rules))
        {
            return new AutoWatchMatchTraceResult(null, "None", BlockedByLoopGuard: true,
                "Skipped: file is already inside an enabled rule destination folder (loop guard).", trace);
        }

        AutoWatchRule? fileMatched = null;
        string? matchedVia = null;

        foreach (var rule in rules)
        {
            if (!rule.IsEnabled)
            {
                trace.Add(new AutoWatchRuleTraceEntry(rule.Id, rule.RuleName, rule.KeywordPattern, rule.DestinationPath, false, "Rule paused"));
                continue;
            }
            if (string.IsNullOrWhiteSpace(rule.DestinationPath))
            {
                trace.Add(new AutoWatchRuleTraceEntry(rule.Id, rule.RuleName, rule.KeywordPattern, rule.DestinationPath, false, "Empty destination"));
                continue;
            }
            if (specificRulesOnly && IsGenericFallbackPattern(rule.KeywordPattern))
            {
                trace.Add(new AutoWatchRuleTraceEntry(rule.Id, rule.RuleName, rule.KeywordPattern, rule.DestinationPath, false, "Generic fallback skipped"));
                continue;
            }
            if (!string.IsNullOrWhiteSpace(sourceFullPath) && !IsRuleApplicableToPath(rule.WatchPath, fullOrName))
            {
                trace.Add(new AutoWatchRuleTraceEntry(rule.Id, rule.RuleName, rule.KeywordPattern, rule.DestinationPath, false, $"Scope mismatch ({rule.WatchPath})"));
                continue;
            }

            if (MatchesKeywordPattern(fileName, rule.KeywordPattern))
            {
                if (fileMatched is null)
                {
                    fileMatched = rule;
                    matchedVia = "Filename";
                    trace.Add(new AutoWatchRuleTraceEntry(rule.Id, rule.RuleName, rule.KeywordPattern, rule.DestinationPath, true, "Matched filename (winner)"));
                }
                else
                {
                    trace.Add(new AutoWatchRuleTraceEntry(rule.Id, rule.RuleName, rule.KeywordPattern, rule.DestinationPath, true, "Also matched filename (lower priority)"));
                }
                continue;
            }

            if (!string.IsNullOrWhiteSpace(contentSnippet) &&
                !IsGenericFallbackPattern(rule.KeywordPattern) &&
                MatchesKeywordPattern(contentSnippet, rule.KeywordPattern))
            {
                trace.Add(new AutoWatchRuleTraceEntry(rule.Id, rule.RuleName, rule.KeywordPattern, rule.DestinationPath, true, "Matched content snippet"));
                continue;
            }

            trace.Add(new AutoWatchRuleTraceEntry(rule.Id, rule.RuleName, rule.KeywordPattern, rule.DestinationPath, false, "No keyword match"));
        }

        bool matchedViaFallbackOnly = fileMatched is not null &&
            (IsGenericFallbackPattern(fileMatched.KeywordPattern) ||
             fileMatched.RuleName.EndsWith(" - General", StringComparison.OrdinalIgnoreCase));

        if ((fileMatched is null || matchedViaFallbackOnly) && !string.IsNullOrWhiteSpace(contentSnippet))
        {
            var contentMatch = MatchRules(contentSnippet, rules, fullOrName, ignoreGenericFallbacks: true);
            if (contentMatch is not null &&
                (!contentMatch.RuleName.EndsWith(" - General", StringComparison.OrdinalIgnoreCase) ||
                 fileMatched is null ||
                 IsGenericFallbackPattern(fileMatched.KeywordPattern)))
            {
                return new AutoWatchMatchTraceResult(contentMatch, "Content", false,
                    $"Content snippet promoted '{contentMatch.RuleName}' ahead of fallback/no filename match.", trace);
            }
        }

        if (fileMatched is not null)
        {
            return new AutoWatchMatchTraceResult(fileMatched, matchedVia ?? "Filename", false,
                $"Matched rule '{fileMatched.RuleName}' via {matchedVia}.", trace);
        }

        return new AutoWatchMatchTraceResult(null, "None", false,
            "No enabled rule matched this filename or content snippet.", trace);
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

        // Split on '|' first so commas inside English phrases (e.g. "work, power and energy") stay intact.
        var pipeGroups = pattern.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var orGroups = new List<string>(pipeGroups.Length);
        foreach (var pg in pipeGroups)
        {
            var trimmed = pg.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            if (trimmed.Contains(',') && !trimmed.Contains(" and ", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var cg in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var ct = cg.Trim();
                    if (!string.IsNullOrEmpty(ct)) orGroups.Add(ct);
                }
            }
            else
            {
                orGroups.Add(trimmed);
            }
        }

        foreach (var orGroup in orGroups)
        {
            var andTerms = orGroup.Split(new[] { '+', '&' }, StringSplitOptions.RemoveEmptyEntries);
            if (andTerms.Length == 0)
            {
                continue;
            }

            int matchedTerms = 0;
            bool allMatch = true;
            foreach (var rawTerm in andTerms)
            {
                var term = rawTerm.Trim();
                if (string.IsNullOrEmpty(term))
                {
                    continue;
                }
                if (!MatchesSingleTerm(fileName, term))
                {
                    allMatch = false;
                    break;
                }
                matchedTerms++;
            }

            if (allMatch && matchedTerms > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesSingleTerm(string haystack, string term)
    {
        // Use non-alphanumeric boundary matching for short/plain-word tokens to avoid false positives
        // like "ether" matching "together", "work" matching "homework", or "1d" matching "1day".
        bool isPlainAlphaNum = true;
        for (int i = 0; i < term.Length; i++)
        {
            char c = term[i];
            if (!char.IsLetterOrDigit(c))
            {
                isPlainAlphaNum = false;
                break;
            }
        }

        if (isPlainAlphaNum && term.Length <= 6)
        {
            int start = 0;
            while ((start = haystack.IndexOf(term, start, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                bool leftOk = start == 0 || !char.IsLetterOrDigit(haystack[start - 1]);
                int end = start + term.Length;
                bool rightOk = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
                if (leftOk && rightOk)
                {
                    return true;
                }
                start += 1;
            }
            return false;
        }

        return haystack.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private void OnFileActivity(object sender, FileSystemEventArgs e)
    {
        if (!_isEnabled || _disposed)
        {
            return;
        }
        if (Directory.Exists(e.FullPath))
        {
            return;
        }
        QueueCandidate(e.FullPath, isChangedEvent: e.ChangeType == WatcherChangeTypes.Changed);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (!_isEnabled || _disposed)
        {
            return;
        }
        _retryCooldowns.TryRemove(e.FullPath, out _);
        QueueCandidate(e.FullPath, isChangedEvent: false);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        var ex = e.GetException();
        _lastError = ex?.Message ?? "Watcher error";
        AppendEngineLog($"Watcher stream error: {_lastError}");
        if (!_disposed && _isEnabled && Interlocked.CompareExchange(ref _reloadScheduled, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(600).ConfigureAwait(false);
                    if (!_disposed && _isEnabled)
                    {
                        ReloadWatchers();
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _reloadScheduled, 0);
                }
            });
        }
    }

    private void QueueCandidate(string fullPath, bool isChangedEvent = false)
    {
        if (string.IsNullOrWhiteSpace(fullPath) ||
            IsProtectedOrIgnoredPath(fullPath) ||
            IsTemporaryOrHiddenName(fullPath))
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (isChangedEvent && _retryCooldowns.TryGetValue(fullPath, out var nextAllowed) && now < nextAllowed)
        {
            return;
        }

        if (_retryCooldowns.Count > 512)
        {
            foreach (var kv in _retryCooldowns)
            {
                if (now >= kv.Value)
                {
                    _retryCooldowns.TryRemove(kv.Key, out _);
                }
            }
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

        if (IsProtectedOrIgnoredPath(fullPath) || IsTemporaryOrHiddenName(fullPath))
        {
            return;
        }

        var fileName = Path.GetFileName(fullPath);
        var rules = _database.GetAutoWatchRules();

        // Never re-organize a file that already lives inside any enabled rule destination folder
        if (IsInsideAnyRuleDestination(fullPath, rules))
        {
            return;
        }

        AutoWatchRule? matched = MatchRules(fileName, rules, fullPath);
        bool matchedViaFallbackOnly = matched is not null &&
            (IsGenericFallbackPattern(matched.KeywordPattern) ||
             matched.RuleName.EndsWith(" - General", StringComparison.OrdinalIgnoreCase));

        bool alreadyUnlocked = false;
        if (matched is null || matchedViaFallbackOnly)
        {
            if (!await WaitForFileUnlockedAsync(fullPath).ConfigureAwait(false) || !_isEnabled || _disposed || !File.Exists(fullPath))
            {
                if (File.Exists(fullPath))
                {
                    _retryCooldowns[fullPath] = DateTime.UtcNow.AddSeconds(3);
                }
                return;
            }
            alreadyUnlocked = true;

            var snippet = ExtractSearchableTextSnippet(fullPath);
            if (!string.IsNullOrWhiteSpace(snippet))
            {
                var contentMatch = MatchRules(snippet, rules, fullPath, ignoreGenericFallbacks: true);
                if (contentMatch is not null &&
                    (!contentMatch.RuleName.EndsWith(" - General", StringComparison.OrdinalIgnoreCase) ||
                     matched is null ||
                     IsGenericFallbackPattern(matched.KeywordPattern)))
                {
                    matched = contentMatch;
                }
            }
        }

        if (matched is null)
        {
            _retryCooldowns[fullPath] = DateTime.UtcNow.AddSeconds(15);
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
                if (File.Exists(fullPath))
                {
                    _retryCooldowns[fullPath] = DateTime.UtcNow.AddSeconds(3);
                }
                return;
            }
        }

        try
        {
            var finalPath = _fileSystem.MoveItemSafe(fullPath, matched.DestinationPath);
            _retryCooldowns.TryRemove(fullPath, out _);
            _database.UpdateTagAndNotePath(fullPath, finalPath);

            var ruleLabel = string.IsNullOrWhiteSpace(matched.RuleName)
                ? matched.KeywordPattern
                : matched.RuleName;

            var entry = _database.AddAutoWatchHistory(fullPath, finalPath, ruleLabel);
            _lastOrganizedSummary = $"{fileName} → {matched.DestinationPath}";
            AppendEngineLog($"Moved '{fileName}' → '{matched.DestinationPath}' ({ruleLabel})");
            _undoService.Record(new UndoableOperation(
                Description: $"Auto-organized {fileName}",
                CurrentPath: finalPath,
                PreviousPath: fullPath,
                AutoWatchHistoryId: entry.Id));

            FileOrganized?.Invoke(this, entry);
        }
        catch (Exception ex)
        {
            _lastError = $"Move failed ({fileName}): {ex.Message}";
            AppendEngineLog($"Move failed ({fileName}): {ex.Message}");
        }
    }

    private static bool IsGenericFallbackPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return true;
        }

        var trimmed = pattern.Trim();
        if (trimmed == "*")
        {
            return true;
        }

        var orGroups = trimmed.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (orGroups.Length == 0)
        {
            return true;
        }

        // Treat rule as a generic fallback if every OR term is just a file extension like ".pdf" or ".png"
        foreach (var g in orGroups)
        {
            var term = g.Trim();
            if (string.IsNullOrEmpty(term))
            {
                continue;
            }
            if (!term.StartsWith('.') || term.Contains(' ') || term.Contains('+') || term.Contains('&'))
            {
                return false;
            }
        }

        return true;
    }

    private static AutoWatchRule? MatchRules(
        string candidateText,
        IReadOnlyList<AutoWatchRule> rules,
        string sourceFullPath,
        bool ignoreGenericFallbacks = false)
    {
        foreach (var rule in rules)
        {
            if (!rule.IsEnabled || string.IsNullOrWhiteSpace(rule.DestinationPath))
            {
                continue;
            }

            if (ignoreGenericFallbacks && IsGenericFallbackPattern(rule.KeywordPattern))
            {
                continue;
            }

            if (!IsRuleApplicableToPath(rule.WatchPath, sourceFullPath))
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

    private static bool IsRuleApplicableToPath(string? watchPath, string sourceFullPath)
    {
        if (string.IsNullOrWhiteSpace(watchPath) || watchPath.Trim() == "*")
        {
            return true;
        }

        try
        {
            var scope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(watchPath.Trim()));
            var fileDir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(sourceFullPath)) ?? string.Empty);

            if (string.Equals(fileDir, scope, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Drive root like "D:\" keeps trailing backslash after TrimEndingDirectorySeparator
            if (scope.EndsWith(Path.DirectorySeparatorChar))
            {
                return fileDir.StartsWith(scope, StringComparison.OrdinalIgnoreCase);
            }

            return fileDir.StartsWith(scope + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsInsideAnyRuleDestination(string fullPath, IReadOnlyList<AutoWatchRule> rules)
    {
        string fileDir;
        try
        {
            fileDir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(fullPath)) ?? string.Empty);
        }
        catch
        {
            return false;
        }

        foreach (var rule in rules)
        {
            if (!rule.IsEnabled || string.IsNullOrWhiteSpace(rule.DestinationPath))
            {
                continue;
            }

            try
            {
                var dest = Path.GetFullPath(rule.DestinationPath);
                if (!string.Equals(Path.GetPathRoot(dest), dest, StringComparison.OrdinalIgnoreCase))
                {
                    dest = Path.TrimEndingDirectorySeparator(dest);
                }
                if (string.Equals(fileDir, dest, StringComparison.OrdinalIgnoreCase) ||
                    (dest.EndsWith(Path.DirectorySeparatorChar)
                        ? fileDir.StartsWith(dest, StringComparison.OrdinalIgnoreCase)
                        : fileDir.StartsWith(dest + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore invalid destination paths
            }
        }

        return false;
    }

    private static bool IsProtectedOrIgnoredPath(string fullPath)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath);
        }
        catch
        {
            return true;
        }

        string[] blockedSegments =
        {
            @"\Windows\",
            @"\Program Files\",
            @"\Program Files (x86)\",
            @"\ProgramData\",
            @"\AppData\",
            @"\$Recycle.Bin\",
            @"\System Volume Information\",
            @"\Recovery\",
            @"\PerfLogs\",
            @"\.git\",
            @"\node_modules\",
            @"\WindowsApps\"
        };

        foreach (var segment in blockedSegments)
        {
            if (normalized.Contains(segment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public string ExtractPreviewTextForTest(string fullPath) => ExtractSearchableTextSnippet(fullPath);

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
        for (int attempt = 0; attempt < 45; attempt++)
        {
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    using var roFs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    return true;
                }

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
            watcher.Changed -= OnFileActivity;
            watcher.Renamed -= OnFileRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        _watchers.Clear();
        _watcherInfos.Clear();
        _retryCooldowns.Clear();
    }

    public AutoWatchScanResult ScanExistingFiles(long? sourceId = null, bool specificRulesOnly = true)
    {
        if (Interlocked.CompareExchange(ref _scanInProgress, 1, 0) != 0)
        {
            return new AutoWatchScanResult(0, 0, 0, Array.Empty<AutoWatchHistoryEntry>(), new[] { "A scan is already running." });
        }

        try
        {
            return ScanExistingFilesCore(sourceId, specificRulesOnly);
        }
        finally
        {
            Interlocked.Exchange(ref _scanInProgress, 0);
        }
    }

    private AutoWatchScanResult ScanExistingFilesCore(long? sourceId, bool specificRulesOnly)
    {
        var rules = _database.GetAutoWatchRules();
        var sources = _database.GetAutoWatchSources()
            .Where(s => sourceId.HasValue ? s.Id == sourceId.Value : s.IsEnabled)
            .ToList();

        int scannedCount = 0;
        int movedCount = 0;
        int skippedLockedCount = 0;
        var movedEntries = new List<AutoWatchHistoryEntry>();
        var errors = new List<string>();

        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source.FolderPath) || !Directory.Exists(source.FolderPath))
            {
                continue;
            }

            foreach (var filePath in EnumerateCandidateFiles(source.FolderPath, source.IncludeSubdirectories))
            {
                if (_disposed)
                {
                    break;
                }

                if (IsProtectedOrIgnoredPath(filePath) || IsTemporaryOrHiddenName(filePath))
                {
                    continue;
                }

                if (IsInsideAnyRuleDestination(filePath, rules))
                {
                    continue;
                }

                if (!_inFlightPaths.TryAdd(filePath, 0))
                {
                    continue;
                }
                try
                {

                scannedCount++;
                var fileName = Path.GetFileName(filePath);
                var matched = MatchRules(fileName, rules, filePath, ignoreGenericFallbacks: specificRulesOnly);

                bool alreadyUnlocked = false;
                if (matched is null)
                {
                    if (!TryOpenFileExclusive(filePath))
                    {
                        skippedLockedCount++;
                        continue;
                    }
                    alreadyUnlocked = true;

                    var snippet = ExtractSearchableTextSnippet(filePath);
                    if (!string.IsNullOrWhiteSpace(snippet))
                    {
                        matched = MatchRules(snippet, rules, filePath, ignoreGenericFallbacks: true);
                    }
                }

                if (matched is null)
                {
                    continue;
                }

                var currentDir = Path.GetDirectoryName(filePath) ?? string.Empty;
                if (string.Equals(
                    Path.TrimEndingDirectorySeparator(currentDir),
                    Path.TrimEndingDirectorySeparator(matched.DestinationPath),
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!alreadyUnlocked && !TryOpenFileExclusive(filePath))
                {
                    skippedLockedCount++;
                    continue;
                }

                try
                {
                    var finalPath = _fileSystem.MoveItemSafe(filePath, matched.DestinationPath);
                    _retryCooldowns.TryRemove(filePath, out _);
                    _database.UpdateTagAndNotePath(filePath, finalPath);

                    var ruleLabel = string.IsNullOrWhiteSpace(matched.RuleName)
                        ? matched.KeywordPattern
                        : matched.RuleName;

                    var entry = _database.AddAutoWatchHistory(filePath, finalPath, ruleLabel);
                    _lastOrganizedSummary = $"{fileName} → {matched.DestinationPath}";
                    AppendEngineLog($"Scan moved '{fileName}' → '{matched.DestinationPath}' ({ruleLabel})");
                    _undoService.Record(new UndoableOperation(
                        Description: $"Auto-organized {fileName}",
                        CurrentPath: finalPath,
                        PreviousPath: filePath,
                        AutoWatchHistoryId: entry.Id));

                    movedEntries.Add(entry);
                    movedCount++;
                    FileOrganized?.Invoke(this, entry);
                }
                catch (Exception ex)
                {
                    var err = $"Move failed ({fileName}): {ex.Message}";
                    _lastError = err;
                    AppendEngineLog(err);
                    errors.Add(err);
                }
                }
                finally
                {
                    _inFlightPaths.TryRemove(filePath, out _);
                }
            }
        }

        return new AutoWatchScanResult(scannedCount, movedCount, skippedLockedCount, movedEntries, errors);
    }

    private static IEnumerable<string> EnumerateCandidateFiles(string rootPath, bool includeSubdirectories)
    {
        var dirs = new Stack<string>();
        dirs.Push(rootPath);

        while (dirs.Count > 0)
        {
            var currentDir = dirs.Pop();
            if (IsProtectedOrIgnoredPath(currentDir + Path.DirectorySeparatorChar))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            if (!includeSubdirectories)
            {
                continue;
            }

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(currentDir))
                {
                    if (!IsProtectedOrIgnoredPath(sub + Path.DirectorySeparatorChar))
                    {
                        dirs.Push(sub);
                    }
                }
            }
            catch
            {
                // Ignore inaccessible directories
            }
        }
    }

    private static bool TryOpenFileExclusive(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch
        {
            return false;
        }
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

public sealed record AutoWatchEngineWatcherInfo(
    long SourceId,
    string FolderPath,
    bool IncludeSubdirectories,
    bool IsWatching,
    string StatusMessage);

public sealed record AutoWatchEngineStatus(
    bool IsEnabled,
    int ActiveWatcherCount,
    int InFlightCount,
    string? LastOrganizedSummary,
    string? LastError,
    IReadOnlyList<AutoWatchEngineWatcherInfo> Watchers);

public sealed record AutoWatchScanResult(
    int ScannedCount,
    int MovedCount,
    int SkippedLockedCount,
    IReadOnlyList<AutoWatchHistoryEntry> MovedEntries,
    IReadOnlyList<string> Errors);

public sealed record AutoWatchRuleTraceEntry(
    long RuleId,
    string RuleName,
    string KeywordPattern,
    string DestinationPath,
    bool Matched,
    string Reason);

public sealed record AutoWatchMatchTraceResult(
    AutoWatchRule? WinningRule,
    string MatchedVia,
    bool BlockedByLoopGuard,
    string Summary,
    IReadOnlyList<AutoWatchRuleTraceEntry> Trace);
