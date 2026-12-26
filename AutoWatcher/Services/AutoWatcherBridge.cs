using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hydrogen.Core.Data;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AutoWatcher.Services;

public sealed class AutoWatcherBridge
{
    private const string KeyTheme = "AutoWatcherTheme";
    private const string KeyGlass = "AutoWatcherGlass";
    private const string KeyMinimizeToTray = "AutoWatcherMinimizeToTray";
    private const string KeyNotifications = "AutoWatcherNotifications";
    private const string StartupShortcutName = "Hydrogen Auto-Watcher.lnk";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly App _app;
    private readonly Window _window;
    private readonly DatabaseService _database;
    private readonly FileSystemService _fileSystem;
    private readonly UndoService _undoService;
    private readonly AutoWatchService _autoWatch;
    private readonly RamGovernorService _ramGovernor;
    private readonly Action<string> _postJsonEvent;
    private int _simCounter;

    public AutoWatcherBridge(
        App app,
        Window window,
        DatabaseService database,
        FileSystemService fileSystem,
        UndoService undoService,
        AutoWatchService autoWatch,
        RamGovernorService ramGovernor,
        Action<string> postJsonEvent)
    {
        _app = app;
        _window = window;
        _database = database;
        _fileSystem = fileSystem;
        _undoService = undoService;
        _autoWatch = autoWatch;
        _ramGovernor = ramGovernor;
        _postJsonEvent = postJsonEvent;
    }

    public async Task<string> HandleMessageAsync(string rawJson)
    {
        RpcRequest? req = null;
        try
        {
            req = JsonSerializer.Deserialize<RpcRequest>(rawJson, JsonOptions);
            if (req is null || string.IsNullOrWhiteSpace(req.Method))
            {
                return SerializeResponse(req?.Id, ok: false, result: null, error: "Invalid RPC request.");
            }

            object? result = await DispatchAsync(req.Method, req.Params).ConfigureAwait(false);
            return SerializeResponse(req.Id, ok: true, result: result, error: null);
        }
        catch (Exception ex)
        {
            return SerializeResponse(req?.Id, ok: false, result: null, error: ex.Message);
        }
    }

    private async Task<object?> DispatchAsync(string method, JsonElement args)
    {
        switch (method)
        {
            // Window Controls
            case "window.minimize":
                RunOnUiThread(() =>
                {
                    if (_window.AppWindow.Presenter is OverlappedPresenter p) p.Minimize();
                });
                return new { ok = true };

            case "window.toggleMaximize":
                return await RunOnUiThreadAsync(() =>
                {
                    bool maximized = false;
                    if (_window.AppWindow.Presenter is OverlappedPresenter p)
                    {
                        if (p.State == OverlappedPresenterState.Maximized)
                        {
                            p.Restore();
                            maximized = false;
                        }
                        else
                        {
                            p.Maximize();
                            maximized = true;
                        }
                    }
                    return (object)new { isMaximized = maximized };
                }).ConfigureAwait(false);

            case "window.startDrag":
                RunOnUiThread(() => WindowFocusHelper.BeginDragMove(WindowNative.GetWindowHandle(_window)));
                return new { ok = true };

            case "window.close":
                RunOnUiThread(() => _window.Close());
                return new { ok = true };

            case "window.hideToTray":
                RunOnUiThread(() => _app.HideMainWindowToTray());
                return new { ok = true };

            case "window.quitApp":
                RunOnUiThread(() => _app.ShutdownApp());
                return new { ok = true };

            // App Bootstrap & Settings
            case "app.bootstrap":
                return await Task.Run(() => (object)new
                {
                    version = "1.0.0",
                    dbPath = _database.DatabasePath,
                    initialSection = _app.ConsumePendingSection() ?? "overview",
                    machineName = Environment.MachineName,
                    engineOwned = _app.IsEngineOwner,
                    engineWarning = _app.EngineOwnershipWarning,
                    trayActive = _app.IsTrayActive,
                    hasHydrogen = IpcBridgeService.ResolveCompanionExecutable("Hydrogen", "Hydrogen.exe") is not null,
                    hasUranium = IpcBridgeService.ResolveCompanionExecutable("UraniumDocs", "UraniumDocs.exe") is not null,
                    settings = BuildAppSettingsPayload(),
                    quickPaths = BuildQuickPaths(),
                    drives = BuildDrivesPayload(),
                    watcher = BuildWatcherStatePayload(),
                    ram = FormatMemoryStats(_ramGovernor.GetMemoryStats())
                }).ConfigureAwait(false);

            case "app.getSettings":
                return await Task.Run(BuildAppSettingsPayload).ConfigureAwait(false);

            case "app.saveSettings":
                return await Task.Run(() =>
                {
                    string? theme = GetString(args, "theme");
                    bool? glass = GetBool(args, "glass");
                    bool? minToTray = GetBool(args, "minimizeToTray");
                    bool? notifications = GetBool(args, "notifications");

                    if (!string.IsNullOrWhiteSpace(theme)) _database.SaveSetting(KeyTheme, theme);
                    if (glass.HasValue) _database.SaveSetting(KeyGlass, glass.Value ? "on" : "off");
                    if (minToTray.HasValue)
                    {
                        _database.SaveSetting(KeyMinimizeToTray, minToTray.Value ? "true" : "false");
                        _app.MinimizeToTray = minToTray.Value;
                    }
                    if (notifications.HasValue)
                    {
                        _database.SaveSetting(KeyNotifications, notifications.Value ? "true" : "false");
                        _app.NotificationsEnabled = notifications.Value;
                    }
                    return (object)new { ok = true, settings = BuildAppSettingsPayload() };
                }).ConfigureAwait(false);

            case "app.setStartWithWindows":
            {
                bool enable = GetBool(args, "enabled") ?? false;
                return await Task.Run(() =>
                {
                    var (ok, message) = SetStartWithWindows(enable);
                    return (object)new { ok, message, enabled = IsStartWithWindowsEnabled() };
                }).ConfigureAwait(false);
            }

            case "app.retryEngineOwnership":
                return await Task.Run(() =>
                {
                    bool acquired = _app.TryAcquireEngineOwnershipAndStart();
                    return (object)new
                    {
                        ok = acquired,
                        engineOwned = _app.IsEngineOwner,
                        engineWarning = _app.EngineOwnershipWarning,
                        watcher = BuildWatcherStatePayload()
                    };
                }).ConfigureAwait(false);

            case "app.openHydrogen":
            {
                string? folder = GetString(args, "folderPath");
                string target = !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder)
                    ? folder
                    : _database.DefaultStudyVaultRoot;
                var (ok, msg) = await IpcBridgeService.RevealInHydrogenAsync(target).ConfigureAwait(false);
                return new { ok, message = msg };
            }

            case "app.openUraniumDocs":
            {
                string? filePath = GetString(args, "filePath");
                if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
                {
                    var (ok, msg) = await IpcBridgeService.OpenInUraniumDocsAsync(new[] { filePath }).ConfigureAwait(false);
                    return new { ok, message = msg };
                }
                string? exe = IpcBridgeService.ResolveCompanionExecutable("UraniumDocs", "UraniumDocs.exe");
                if (exe is null) return new { ok = false, message = "UraniumDocs.exe not found." };
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
                    UseShellExecute = false
                });
                return new { ok = true, message = "Launched Uranium Docs" };
            }

            // RAM
            case "ram.getStats":
                return await Task.Run(() => FormatMemoryStats(_ramGovernor.GetMemoryStats())).ConfigureAwait(false);

            case "ram.optimize":
                if (_window is MainWindow mw)
                {
                    await mw.ClearWebCacheAsync().ConfigureAwait(false);
                }
                var after = await Task.Run(() => _ramGovernor.TrimMemory(evictThumbnailsFraction: 1.0)).ConfigureAwait(false);
                return FormatMemoryStats(after);

            // Watcher State & Controls
            case "watcher.getState":
                return await Task.Run(BuildWatcherStatePayload).ConfigureAwait(false);

            case "watcher.getLogs":
                return new { logs = _autoWatch.GetEngineLogs() };

            case "watcher.clearLogs":
                _autoWatch.ClearEngineLogs();
                return new { ok = true, logs = _autoWatch.GetEngineLogs() };

            case "watcher.setActive":
            {
                bool active = GetBool(args, "active") ?? true;
                return await Task.Run(() =>
                {
                    _app.SetWatchingEnabled(active);
                    return (object)new { active = _autoWatch.IsEnabled, watcher = BuildWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.scanNow":
            {
                long? sourceId = GetLong(args, "sourceId");
                bool specificRulesOnly = GetBool(args, "specificRulesOnly") ?? true;
                return await Task.Run(() =>
                {
                    var result = _autoWatch.ScanExistingFiles(sourceId, specificRulesOnly);
                    return (object)new
                    {
                        ok = true,
                        scannedCount = result.ScannedCount,
                        movedCount = result.MovedCount,
                        skippedLockedCount = result.SkippedLockedCount,
                        errors = result.Errors,
                        watcher = BuildWatcherStatePayload()
                    };
                }).ConfigureAwait(false);
            }

            case "watcher.simulateDownload":
            {
                string? sourcePath = GetString(args, "sourcePath");
                return await Task.Run(() => SimulateTestFilePayload(sourcePath)).ConfigureAwait(false);
            }

            // Sources CRUD
            case "watcher.pickSourceFolder":
            {
                long replaceId = GetLong(args, "replaceId") ?? 0;
                bool includeSubdirs = GetBool(args, "includeSubdirectories") ?? false;
                var picked = await PickFolderOnUiThreadAsync(PickerLocationId.ComputerFolder).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(picked)) return new { ok = false, cancelled = true };
                return await Task.Run(() =>
                {
                    if (replaceId > 0) _database.RemoveAutoWatchSource(replaceId);
                    _database.AddAutoWatchSource(picked, includeSubdirs);
                    _autoWatch.ReloadWatchers();
                    _app.RefreshTrayStatus();
                    return (object)new { ok = true, folderPath = picked, watcher = BuildWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.addSourcePath":
            {
                string? folderPath = GetString(args, "folderPath");
                bool includeSubdirs = GetBool(args, "includeSubdirectories") ?? false;
                return await Task.Run(() =>
                {
                    if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                    {
                        return (object)new { ok = false, error = "Folder or drive path does not exist." };
                    }
                    var added = _database.AddAutoWatchSource(folderPath, includeSubdirs);
                    _autoWatch.ReloadWatchers();
                    _app.RefreshTrayStatus();
                    return (object)new
                    {
                        ok = added is not null,
                        folderPath = added?.FolderPath ?? folderPath,
                        watcher = BuildWatcherStatePayload()
                    };
                }).ConfigureAwait(false);
            }

            case "watcher.toggleSource":
            {
                long id = GetLong(args, "id") ?? 0;
                bool isEnabled = GetBool(args, "isEnabled") ?? true;
                return await Task.Run(() =>
                {
                    if (id > 0)
                    {
                        _database.SetAutoWatchSourceEnabled(id, isEnabled);
                        _autoWatch.ReloadWatchers();
                        _app.RefreshTrayStatus();
                    }
                    return (object)new { ok = true, watcher = BuildWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.setSourceSubdirs":
            {
                long id = GetLong(args, "id") ?? 0;
                bool includeSubdirs = GetBool(args, "includeSubdirectories") ?? false;
                return await Task.Run(() =>
                {
                    if (id > 0)
                    {
                        _database.SetAutoWatchSourceSubdirectories(id, includeSubdirs);
                        _autoWatch.ReloadWatchers();
                    }
                    return (object)new { ok = true, watcher = BuildWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.removeSource":
            {
                long id = GetLong(args, "id") ?? 0;
                return await Task.Run(() =>
                {
                    if (id > 0)
                    {
                        _database.RemoveAutoWatchSource(id);
                        _autoWatch.ReloadWatchers();
                        _app.RefreshTrayStatus();
                    }
                    return (object)new { ok = true, watcher = BuildWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.pickDestFolder":
            {
                var picked = await PickFolderOnUiThreadAsync(PickerLocationId.DocumentsLibrary).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(picked)) return new { ok = false, cancelled = true };
                string trimmed = Path.TrimEndingDirectorySeparator(picked);
                string name = Path.GetFileName(trimmed);
                if (string.IsNullOrWhiteSpace(name)) name = picked;
                return new { ok = true, path = picked, name };
            }

            // Rules CRUD & Testing
            case "watcher.saveRule":
            {
                long id = GetLong(args, "id") ?? 0;
                string ruleName = (GetString(args, "ruleName") ?? string.Empty).Trim();
                string watchPath = GetString(args, "watchPath") ?? "*";
                string rawKeyword = GetString(args, "keyword") ?? string.Empty;
                string destPath = (GetString(args, "destPath") ?? string.Empty).Trim();
                bool isEnabled = GetBool(args, "isEnabled") ?? true;
                int? sortOrderArg = GetInt(args, "sortOrder");

                string normalizedKeyword = AutoWatchService.NormalizeKeywordPatternInput(rawKeyword);
                if (string.IsNullOrWhiteSpace(normalizedKeyword))
                {
                    throw new ArgumentException("Please enter at least one valid keyword pattern.");
                }
                if (string.IsNullOrWhiteSpace(destPath))
                {
                    throw new ArgumentException("Please select a destination folder.");
                }

                return await Task.Run(() =>
                {
                    int sortOrder = sortOrderArg ?? 0;
                    if (id > 0 && sortOrder <= 0)
                    {
                        var existing = _database.GetAutoWatchRules().FirstOrDefault(r => r.Id == id);
                        if (existing is not null) sortOrder = existing.SortOrder;
                    }
                    var saved = _database.SaveAutoWatchRule(new AutoWatchRule
                    {
                        Id = id,
                        RuleName = ruleName,
                        WatchPath = string.IsNullOrWhiteSpace(watchPath) ? "*" : watchPath.Trim(),
                        KeywordPattern = normalizedKeyword,
                        DestinationPath = destPath,
                        SortOrder = sortOrder,
                        IsEnabled = isEnabled
                    });
                    return (object)new { rule = MapRule(saved), watcher = BuildWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.toggleRule":
            {
                long id = GetLong(args, "id") ?? 0;
                bool isEnabled = GetBool(args, "isEnabled") ?? true;
                return await Task.Run(() =>
                {
                    if (id > 0) _database.SetAutoWatchRuleEnabled(id, isEnabled);
                    return (object)new { ok = true, watcher = BuildWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.reorderRules":
            {
                var orderedIds = GetLongArray(args, "orderedIds");
                return await Task.Run(() =>
                {
                    if (orderedIds.Count > 0) _database.UpdateAutoWatchRuleOrder(orderedIds);
                    return (object)new { ok = true, watcher = BuildWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.deleteRule":
            {
                long id = GetLong(args, "id") ?? 0;
                return await Task.Run(() =>
                {
                    if (id > 0) _database.DeleteAutoWatchRule(id);
                    return (object)new { ok = true, watcher = BuildWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.testRule":
            {
                string fileName = GetString(args, "fileName") ?? string.Empty;
                string? keyword = GetString(args, "keyword");
                string? contentSnippet = GetString(args, "contentSnippet");
                string? sourceFullPath = GetString(args, "sourcePath");
                bool specificOnly = GetBool(args, "specificRulesOnly") ?? false;

                return await Task.Run(() =>
                {
                    if (!string.IsNullOrWhiteSpace(keyword))
                    {
                        bool matched = AutoWatchService.MatchesKeywordPattern(fileName, keyword) ||
                                       (!string.IsNullOrWhiteSpace(contentSnippet) &&
                                        AutoWatchService.MatchesKeywordPattern(contentSnippet, keyword));
                        return (object)new
                        {
                            mode = "single",
                            matched,
                            fileName,
                            keyword,
                            normalizedPattern = AutoWatchService.NormalizeKeywordPatternInput(keyword)
                        };
                    }

                    var traceResult = _autoWatch.MatchRuleWithTrace(fileName, contentSnippet, sourceFullPath, specificOnly);
                    return (object)new
                    {
                        mode = "trace",
                        matched = traceResult.WinningRule is not null,
                        matchedVia = traceResult.MatchedVia,
                        blockedByLoopGuard = traceResult.BlockedByLoopGuard,
                        summary = traceResult.Summary,
                        winningRule = traceResult.WinningRule is null ? null : MapRule(traceResult.WinningRule),
                        trace = traceResult.Trace.Select(t => new
                        {
                            ruleId = t.RuleId,
                            ruleName = t.RuleName,
                            keyword = t.KeywordPattern,
                            destPath = t.DestinationPath,
                            matched = t.Matched,
                            reason = t.Reason
                        }).ToList()
                    };
                }).ConfigureAwait(false);
            }

            case "watcher.pickTestFile":
            {
                var picked = await PickFileOnUiThreadAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked)) return new { ok = false, cancelled = true };
                return await Task.Run(() =>
                {
                    string snippet = _autoWatch.ExtractPreviewTextForTest(picked);
                    return (object)new
                    {
                        ok = true,
                        filePath = picked,
                        fileName = Path.GetFileName(picked),
                        contentSnippet = snippet.Length > 1000 ? snippet[..1000] : snippet
                    };
                }).ConfigureAwait(false);
            }

            case "watcher.exportRules":
                return await ExportRulesAsync().ConfigureAwait(false);

            case "watcher.importRules":
                return await ImportRulesAsync().ConfigureAwait(false);

            // History (Paginated, filtered, Undo, Clear Undone, Open/Locate)
            case "watcher.getHistory":
            {
                int limit = GetInt(args, "limit") ?? 100;
                int offset = GetInt(args, "offset") ?? 0;
                string? search = GetString(args, "search");
                string status = (GetString(args, "status") ?? "all").ToLowerInvariant();
                bool includeUndone = status != "active";
                bool onlyUndone = status == "undone";

                return await Task.Run(() =>
                {
                    if (status == "missing")
                    {
                        var allMissing = _database.GetAutoWatchHistoryPage(500, 0, search, includeUndone: true, onlyUndone: false)
                            .Select(BuildHistoryItem)
                            .Where(x => x.IsMissing)
                            .ToList();
                        var sliced = allMissing.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 500)).ToList();
                        return (object)new
                        {
                            items = sliced,
                            total = allMissing.Count,
                            totalAll = _database.GetAutoWatchHistoryCount(null, null),
                            totalActive = _database.GetAutoWatchHistoryCount(false, null),
                            totalUndone = _database.GetAutoWatchHistoryCount(true, null)
                        };
                    }

                    var page = _database.GetAutoWatchHistoryPage(limit, offset, search, includeUndone, onlyUndone);
                    int total = _database.GetAutoWatchHistoryCount(
                        status == "active" ? false : (status == "undone" ? true : null), search);
                    var items = page.Select(BuildHistoryItem).ToList();
                    return (object)new
                    {
                        items,
                        total,
                        totalAll = _database.GetAutoWatchHistoryCount(null, null),
                        totalActive = _database.GetAutoWatchHistoryCount(false, null),
                        totalUndone = _database.GetAutoWatchHistoryCount(true, null)
                    };
                }).ConfigureAwait(false);
            }

            case "watcher.undo":
            {
                long historyId = GetLong(args, "historyId") ?? 0;
                var (ok, msg) = await Task.Run(() => _undoService.UndoAutoWatchEntry(historyId)).ConfigureAwait(false);
                return new { ok, message = msg };
            }

            case "watcher.undoBatch":
            {
                var ids = GetLongArray(args, "historyIds");
                return await Task.Run(() =>
                {
                    int restored = 0;
                    int failed = 0;
                    foreach (var id in ids)
                    {
                        var (ok, _) = _undoService.UndoAutoWatchEntry(id);
                        if (ok) restored++;
                        else failed++;
                    }
                    return (object)new
                    {
                        ok = failed == 0,
                        restored,
                        failed,
                        message = failed == 0
                            ? $"Restored {restored} file(s)."
                            : $"Restored {restored} file(s), {failed} failed."
                    };
                }).ConfigureAwait(false);
            }

            case "watcher.clearUndoneHistory":
                return await Task.Run(() =>
                {
                    int deleted = _database.ClearUndoneAutoWatchHistory();
                    return (object)new { ok = true, deleted, message = $"Removed {deleted} undone log row(s)." };
                }).ConfigureAwait(false);

            case "watcher.openFile":
            {
                string? path = GetString(args, "path");
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    return new { ok = false, message = "File no longer exists at this location." };
                }
                if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) &&
                    IpcBridgeService.ResolveCompanionExecutable("UraniumDocs", "UraniumDocs.exe") is not null)
                {
                    var (ok, msg) = await IpcBridgeService.OpenInUraniumDocsAsync(new[] { path }).ConfigureAwait(false);
                    return new { ok, message = msg };
                }
                return await Task.Run(() =>
                {
                    _fileSystem.OpenWithDefaultApp(path);
                    return (object)new { ok = true, message = $"Opened {Path.GetFileName(path)}" };
                }).ConfigureAwait(false);
            }

            case "watcher.locateFile":
            {
                string? path = GetString(args, "path");
                if (string.IsNullOrWhiteSpace(path)) return new { ok = false, message = "Missing path." };
                string folder = File.Exists(path) ? (Path.GetDirectoryName(path) ?? path) : path;
                if (!Directory.Exists(folder))
                {
                    return new { ok = false, message = "Folder no longer exists." };
                }

                if (IpcBridgeService.ResolveCompanionExecutable("Hydrogen", "Hydrogen.exe") is not null)
                {
                    var (ok, msg) = await IpcBridgeService.RevealInHydrogenAsync(folder).ConfigureAwait(false);
                    return new { ok, message = msg };
                }

                return await Task.Run(() =>
                {
                    string explorerArgs = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{folder}\"";
                    Process.Start(new ProcessStartInfo("explorer.exe", explorerArgs) { UseShellExecute = true });
                    return (object)new { ok = true, message = "Opened in File Explorer" };
                }).ConfigureAwait(false);
            }

            default:
                throw new NotSupportedException($"Unknown bridge method: {method}");
        }
    }

    public object FormatMemoryStats(MemoryStats stats) => new
    {
        privateMb = Math.Round(stats.PrivateWorkingSetMegabytes, 1),
        workingSetMb = Math.Round(stats.WorkingSetMegabytes, 1),
        webViewMb = Math.Round(stats.WebViewMegabytes, 1),
        totalAppMb = Math.Round(stats.TotalAppMegabytes, 1),
        systemLoadPct = stats.SystemMemoryLoadPercent
    };

    public object FormatHistoryEntry(AutoWatchHistoryEntry entry) => BuildHistoryItem(entry);

    private static HistoryItemDto BuildHistoryItem(AutoWatchHistoryEntry entry)
    {
        string currentExpectedPath = entry.IsUndone ? entry.OriginalPath : entry.DestinationPath;
        bool existsNow = !string.IsNullOrWhiteSpace(currentExpectedPath) && File.Exists(currentExpectedPath);
        return new HistoryItemDto(
            entry.Id,
            entry.FileName,
            entry.OriginalPath,
            entry.DestinationPath,
            entry.TargetFolderDisplay,
            entry.RuleName,
            entry.MovedUtc,
            entry.IsUndone,
            !entry.IsUndone && !existsNow,
            existsNow);
    }

    private object BuildAppSettingsPayload() => new
    {
        theme = _database.GetSetting(KeyTheme) ?? "hydrogen-emerald",
        glass = (_database.GetSetting(KeyGlass) ?? "on") != "off",
        minimizeToTray = _app.MinimizeToTray,
        notifications = _app.NotificationsEnabled,
        startWithWindows = IsStartWithWindowsEnabled()
    };

    private List<object> BuildQuickPaths()
    {
        var list = new List<object>();
        void Add(string label, string? path, string icon)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                list.Add(new { label, path, icon });
            }
        }
        Add("Downloads", _fileSystem.GetDownloadsPath(), "download");
        Add("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "monitor");
        Add("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "file-text");
        Add("Pictures", _fileSystem.GetPicturesPath(), "image");
        return list;
    }

    private List<object> BuildDrivesPayload()
    {
        var list = new List<object>();
        foreach (var d in _fileSystem.GetDrives())
        {
            list.Add(new { name = d.Name, path = d.FullPath });
        }
        return list;
    }

    private object BuildWatcherStatePayload()
    {
        var rules = _database.GetAutoWatchRules().Select(MapRule).ToList();
        var sources = _database.GetAutoWatchSources().Select(s => new
        {
            id = s.Id,
            folderPath = s.FolderPath,
            isEnabled = s.IsEnabled,
            includeSubdirectories = s.IncludeSubdirectories,
            exists = Directory.Exists(s.FolderPath)
        }).ToList();
        var destinations = GetDestinationOptions();
        var engine = _autoWatch.GetEngineStatus();
        int totalHistory = _database.GetAutoWatchHistoryCount(null, null);
        int activeMoved = _database.GetAutoWatchHistoryCount(false, null);
        int undoneCount = _database.GetAutoWatchHistoryCount(true, null);
        var recentHistory = _database.GetAutoWatchHistoryPage(25, 0).Select(FormatHistoryEntry).ToList();

        return new
        {
            active = _autoWatch.IsEnabled,
            engineOwned = _app.IsEngineOwner,
            engineWarning = _app.EngineOwnershipWarning,
            sources,
            rules,
            destinations,
            recentHistory,
            historyStats = new
            {
                total = totalHistory,
                activeMoved,
                undone = undoneCount
            },
            engine = new
            {
                isEnabled = engine.IsEnabled,
                activeWatcherCount = engine.ActiveWatcherCount,
                inFlightCount = engine.InFlightCount,
                lastOrganizedSummary = engine.LastOrganizedSummary,
                lastError = engine.LastError,
                watchers = engine.Watchers.Select(w => new
                {
                    sourceId = w.SourceId,
                    folderPath = w.FolderPath,
                    includeSubdirectories = w.IncludeSubdirectories,
                    isWatching = w.IsWatching,
                    statusMessage = w.StatusMessage
                }).ToList(),
                logs = _autoWatch.GetEngineLogs()
            }
        };
    }

    private List<object> GetDestinationOptions()
    {
        var list = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddOpt(string? path, string? label = null)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            string norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!seen.Add(norm)) return;
            string name = label ?? Path.GetFileName(norm);
            if (string.IsNullOrWhiteSpace(name)) name = norm;
            list.Add(new { name, path = norm });
        }

        string vault = _database.DefaultStudyVaultRoot;
        if (Directory.Exists(vault))
        {
            try
            {
                foreach (var d in Directory.EnumerateDirectories(vault).Take(25)) AddOpt(d);
            }
            catch { }
        }
        foreach (var r in _database.GetAutoWatchRules())
        {
            if (!string.IsNullOrWhiteSpace(r.DestinationPath)) AddOpt(r.DestinationPath);
        }
        AddOpt(_fileSystem.GetScreenshotsPath(), "Screenshots");
        AddOpt(_fileSystem.GetPicturesPath(), "Pictures");
        AddOpt(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Documents");
        AddOpt(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Desktop");
        return list;
    }

    private object SimulateTestFilePayload(string? requestedSourcePath)
    {
        string? targetFolder = null;
        if (!string.IsNullOrWhiteSpace(requestedSourcePath) && Directory.Exists(requestedSourcePath))
        {
            targetFolder = requestedSourcePath;
        }
        else
        {
            var enabledSources = _database.GetAutoWatchSources()
                .Where(s => s.IsEnabled && Directory.Exists(s.FolderPath))
                .ToList();
            targetFolder = enabledSources
                .OrderBy(s => string.Equals(Path.GetPathRoot(Environment.SystemDirectory), s.FolderPath, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .Select(s => s.FolderPath)
                .FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(targetFolder))
        {
            targetFolder = _fileSystem.GetDownloadsPath();
            Directory.CreateDirectory(targetFolder);
        }

        (string FileName, string Content)[] samples =
        {
            ("HC_Verma_Optics_Sample.txt", "Wave optics interference and diffraction notes for Physics."),
            ("Organic_Chemistry_GOC_Summary.txt", "Carbocation stability order and hyperconjugation chemistry notes."),
            ("Calculus_Definite_Integration_Set.txt", "Mathematics definite integration King property practice problems."),
            ("AutoWatcher_Sample_Screenshot.png", "")
        };

        var pick = samples[(Interlocked.Increment(ref _simCounter) - 1) % samples.Length];
        string target = FileSystemService.GetCollisionSafePath(targetFolder, pick.FileName);

        try
        {
            WriteSampleFile(target, pick.FileName, pick.Content);
        }
        catch (UnauthorizedAccessException)
        {
            targetFolder = _fileSystem.GetDownloadsPath();
            Directory.CreateDirectory(targetFolder);
            target = FileSystemService.GetCollisionSafePath(targetFolder, pick.FileName);
            WriteSampleFile(target, pick.FileName, pick.Content);
        }

        if (!_autoWatch.IsEnabled && _app.IsEngineOwner)
        {
            _app.SetWatchingEnabled(true);
        }

        return new
        {
            createdPath = target,
            sourceFolder = targetFolder,
            fileName = Path.GetFileName(target)
        };
    }

    private static void WriteSampleFile(string target, string sampleName, string content)
    {
        if (sampleName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            byte[] png1x1 = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
            File.WriteAllBytes(target, png1x1);
        }
        else
        {
            File.WriteAllText(target, content);
        }
    }

    private async Task<object> ExportRulesAsync()
    {
        string? savePath = await RunOnUiThreadAsync(async () =>
        {
            var picker = new FileSavePicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            picker.FileTypeChoices.Add("JSON Backup", new List<string> { ".json" });
            picker.SuggestedFileName = $"AutoWatcher-Rules-{DateTime.Now:yyyyMMdd}";
            var file = await picker.PickSaveFileAsync();
            return file?.Path;
        }).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(savePath)) return new { ok = false, cancelled = true };

        var rules = _database.GetAutoWatchRules().Select(r => new RuleBackupDto
        {
            RuleName = r.RuleName,
            WatchPath = string.IsNullOrWhiteSpace(r.WatchPath) ? "*" : r.WatchPath,
            KeywordPattern = r.KeywordPattern,
            DestinationPath = r.DestinationPath,
            SortOrder = r.SortOrder,
            IsEnabled = r.IsEnabled
        }).ToList();

        var doc = new RuleBackupEnvelope
        {
            ExportedUtc = DateTime.UtcNow.ToString("O"),
            App = "AutoWatcher",
            Version = "1.0.0",
            Rules = rules
        };

        string json = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(savePath, json).ConfigureAwait(false);
        return new { ok = true, path = savePath, count = rules.Count, message = $"Exported {rules.Count} rule(s)." };
    }

    private async Task<object> ImportRulesAsync()
    {
        string? openPath = await RunOnUiThreadAsync(async () =>
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            picker.FileTypeFilter.Add(".json");
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(openPath) || !File.Exists(openPath))
        {
            return new { ok = false, cancelled = true };
        }

        string json = await File.ReadAllTextAsync(openPath).ConfigureAwait(false);
        RuleBackupEnvelope? envelope = JsonSerializer.Deserialize<RuleBackupEnvelope>(json, JsonOptions);
        if (envelope?.Rules is null || envelope.Rules.Count == 0)
        {
            return new { ok = false, message = "No valid rules found in JSON file." };
        }

        var existing = _database.GetAutoWatchRules();
        int imported = 0;
        int skipped = 0;
        foreach (var r in envelope.Rules)
        {
            string pattern = AutoWatchService.NormalizeKeywordPatternInput(r.KeywordPattern ?? string.Empty);
            string dest = (r.DestinationPath ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(dest))
            {
                skipped++;
                continue;
            }
            bool duplicate = existing.Any(e =>
                string.Equals(e.KeywordPattern, pattern, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.DestinationPath, dest, StringComparison.OrdinalIgnoreCase));
            if (duplicate)
            {
                skipped++;
                continue;
            }
            _database.SaveAutoWatchRule(new AutoWatchRule
            {
                RuleName = string.IsNullOrWhiteSpace(r.RuleName) ? Path.GetFileName(dest) : r.RuleName.Trim(),
                WatchPath = string.IsNullOrWhiteSpace(r.WatchPath) ? "*" : r.WatchPath.Trim(),
                KeywordPattern = pattern,
                DestinationPath = dest,
                SortOrder = r.SortOrder,
                IsEnabled = r.IsEnabled
            });
            imported++;
        }

        return new
        {
            ok = true,
            imported,
            skipped,
            message = $"Imported {imported} rule(s) ({skipped} duplicate/invalid skipped).",
            watcher = BuildWatcherStatePayload()
        };
    }

    private static string StartupShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Startup),
        StartupShortcutName);

    private static bool IsStartWithWindowsEnabled()
    {
        try
        {
            if (!File.Exists(StartupShortcutPath)) return false;
            var info = ReadShortcutTarget(StartupShortcutPath);
            return info.TargetPath.Contains("AutoWatcher.exe", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static (bool Ok, string Message) SetStartWithWindows(bool enable)
    {
        try
        {
            if (!enable)
            {
                if (File.Exists(StartupShortcutPath)) File.Delete(StartupShortcutPath);
                return (true, "Removed AutoWatcher from Windows Startup.");
            }

            string currentExe = Environment.ProcessPath
                ?? Path.Combine(AppContext.BaseDirectory, "AutoWatcher.exe");
            string workDir = Path.GetDirectoryName(currentExe) ?? AppContext.BaseDirectory;
            string iconPath = Path.Combine(workDir, "Assets", "AutoWatcher.ico");
            Directory.CreateDirectory(Environment.GetFolderPath(Environment.SpecialFolder.Startup));
            CreateShortcut(StartupShortcutPath, currentExe, "--background", workDir, iconPath,
                "AutoWatcher - Background File Organizer");
            return (true, "AutoWatcher will start silently with Windows.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not update Windows Startup: {ex.Message}");
        }
    }

    private static (string TargetPath, string Arguments) ReadShortcutTarget(string shortcutPath)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) return (string.Empty, string.Empty);
        object? shell = Activator.CreateInstance(shellType);
        if (shell is null) return (string.Empty, string.Empty);
        try
        {
            dynamic wsh = shell;
            dynamic lnk = wsh.CreateShortcut(shortcutPath);
            return ((string?)lnk.TargetPath ?? string.Empty, (string?)lnk.Arguments ?? string.Empty);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void CreateShortcut(string shortcutPath, string targetExe, string args, string workDir, string iconPath, string description)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) throw new InvalidOperationException("WScript.Shell unavailable.");
        object? shell = Activator.CreateInstance(shellType);
        if (shell is null) throw new InvalidOperationException("Could not create WScript.Shell.");
        try
        {
            dynamic wsh = shell;
            dynamic lnk = wsh.CreateShortcut(shortcutPath);
            lnk.TargetPath = targetExe;
            lnk.Arguments = args;
            lnk.WorkingDirectory = workDir;
            lnk.Description = description;
            if (File.Exists(iconPath)) lnk.IconLocation = $"{iconPath},0";
            lnk.Save();
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private static object MapRule(AutoWatchRule r) => new
    {
        id = r.Id,
        ruleName = r.RuleName,
        watchPath = string.IsNullOrWhiteSpace(r.WatchPath) ? "*" : r.WatchPath,
        keyword = r.KeywordPattern,
        destPath = r.DestinationPath,
        destName = Path.GetFileName(Path.TrimEndingDirectorySeparator(r.DestinationPath)),
        sortOrder = r.SortOrder,
        isEnabled = r.IsEnabled
    };

    private Task<string?> PickFolderOnUiThreadAsync(PickerLocationId startLocation) =>
        RunOnUiThreadAsync(async () =>
        {
            var picker = new FolderPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
            picker.SuggestedStartLocation = startLocation;
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        });

    private Task<string?> PickFileOnUiThreadAsync() =>
        RunOnUiThreadAsync(async () =>
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
            picker.SuggestedStartLocation = PickerLocationId.Downloads;
            picker.FileTypeFilter.Add("*");
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        });

    private void RunOnUiThread(Action action)
    {
        if (_window.DispatcherQueue.HasThreadAccess) action();
        else _window.DispatcherQueue.TryEnqueue(() => action());
    }

    private Task<T> RunOnUiThreadAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>();
        if (_window.DispatcherQueue.HasThreadAccess)
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }
        else if (!_window.DispatcherQueue.TryEnqueue(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }))
        {
            tcs.SetException(new InvalidOperationException("UI dispatcher unavailable."));
        }
        return tcs.Task;
    }

    private Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> func)
    {
        var tcs = new TaskCompletionSource<T>();
        if (!_window.DispatcherQueue.TryEnqueue(async () =>
        {
            try { tcs.SetResult(await func().ConfigureAwait(true)); }
            catch (Exception ex) { tcs.SetException(ex); }
        }))
        {
            tcs.SetException(new InvalidOperationException("UI dispatcher unavailable."));
        }
        return tcs.Task;
    }

    private static string SerializeResponse(string? id, bool ok, object? result, string? error) =>
        JsonSerializer.Serialize(new { id, ok, result, error }, JsonOptions);

    private static string? GetString(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool? GetBool(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        return null;
    }

    private static int? GetInt(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt32(out int i)
            ? i
            : null;

    private static long? GetLong(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt64(out long l)
            ? l
            : null;

    private static List<long> GetLongArray(JsonElement el, string prop)
    {
        var list = new List<long>();
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.TryGetInt64(out long id)) list.Add(id);
            }
        }
        return list;
    }

    private sealed record HistoryItemDto(
        long Id,
        string FileName,
        string OriginalPath,
        string DestinationPath,
        string TargetFolder,
        string RuleName,
        string MovedUtc,
        bool IsUndone,
        bool IsMissing,
        bool ExistsNow);

    private sealed class RpcRequest
    {
        public string? Id { get; set; }
        public string Method { get; set; } = string.Empty;
        public JsonElement Params { get; set; }
    }

    private sealed class RuleBackupEnvelope
    {
        public string? ExportedUtc { get; set; }
        public string? App { get; set; }
        public string? Version { get; set; }
        public List<RuleBackupDto> Rules { get; set; } = new();
    }

    private sealed class RuleBackupDto
    {
        public string? RuleName { get; set; }
        public string? WatchPath { get; set; }
        public string? KeywordPattern { get; set; }
        public string? DestinationPath { get; set; }
        public int SortOrder { get; set; }
        public bool IsEnabled { get; set; } = true;
    }
}
