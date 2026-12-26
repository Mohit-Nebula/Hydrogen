using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hydrogen.Core.Data;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Data.Pdf;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Hydrogen.Services;

/// <summary>
/// Handles JSON-RPC calls from the WebView2 frontend (hydrogen.html) and dispatches
/// them to real Windows OS / Hydrogen.Core services (FileSystem, RAM Governor, Auto-Watch, SQLite).
/// </summary>
public sealed class WebHostBridge : IDisposable
{
    public const int MaxPinnedFolders = 8;
    private const int MaxUploadBase64Chars = 35_000_000; // ~25 MB binary
    private const int MaxSettingsJsonChars = 512 * 1024;

    private static readonly HashSet<string> DangerousExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse",
        ".wsh", ".wsf", ".hta", ".lnk", ".reg", ".msi", ".msp", ".scr", ".com", ".pif"
    };

    private static readonly HashSet<string> AllowedImageSaveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".avif", ".ico"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly string[] DriveGradients =
    {
        "from-blue-500 to-cyan-400",
        "from-emerald-500 to-teal-400",
        "from-violet-500 to-blue-500",
        "from-amber-500 to-orange-400"
    };

    private readonly Window _window;
    private readonly DatabaseService _database;
    private readonly FileSystemService _fileSystem;
    private readonly ShellThumbnailService _thumbnails;
    private readonly RamGovernorService _ramGovernor;
    private readonly UndoService _undoService;
    private readonly AutoWatchService _autoWatch;
    private readonly SpotlightSearchService _spotlight;
    private readonly DuplicateFinderService _duplicateFinder;
    private readonly PdfContentIndexService _pdfIndex;
    private readonly PdfFileAssociationService _pdfAssoc = new();
    private readonly AppSettings _settings;
    private readonly Action<string> _postJsonEvent;
    private readonly SystemMonitorService _systemMonitor = new();

    private readonly object _settingsLock = new();
    private readonly object _seedLock = new();
    private readonly object _dupesLock = new();
    private CancellationTokenSource? _dupesCts;
    private int _simCounter;
    private readonly object _pdfCacheLock = new();
    private List<FileItem>? _universalPdfCache;
    private DateTime _universalPdfCacheUtc = DateTime.MinValue;
    private readonly object _countsCacheLock = new();
    private object? _cachedCounts;
    private DateTime _cachedCountsUtc = DateTime.MinValue;
    private bool _disposed;

    public WebHostBridge(
        Window window,
        DatabaseService database,
        FileSystemService fileSystem,
        ShellThumbnailService thumbnails,
        RamGovernorService ramGovernor,
        UndoService undoService,
        AutoWatchService autoWatch,
        SpotlightSearchService spotlight,
        DuplicateFinderService duplicateFinder,
        PdfContentIndexService pdfIndex,
        AppSettings settings,
        Action<string> postJsonEvent)
    {
        _window = window;
        _database = database;
        _fileSystem = fileSystem;
        _thumbnails = thumbnails;
        _ramGovernor = ramGovernor;
        _undoService = undoService;
        _autoWatch = autoWatch;
        _spotlight = spotlight;
        _duplicateFinder = duplicateFinder;
        _pdfIndex = pdfIndex;
        _settings = settings;
        _postJsonEvent = postJsonEvent;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelDuplicateScan();
    }

    private void CancelDuplicateScan()
    {
        lock (_dupesLock)
        {
            try { _dupesCts?.Cancel(); } catch { }
            _dupesCts?.Dispose();
            _dupesCts = null;
        }
    }

    private static bool IsRecycleBinPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(@"::{645FF040-5081-101B-9F08-00AA002F954E}", StringComparison.OrdinalIgnoreCase);
    }

    private string GetSettingsKeyForPhase(string? phase)
    {
        string target = phase ?? ((_window as MainWindow)?.ActiveUiPhase ?? "v3");
        return string.Equals(target, "v2-classic", StringComparison.OrdinalIgnoreCase)
            ? "WebUiState"
            : "WebUiState_v3";
    }

    public string StudyVaultRoot => _database.DefaultStudyVaultRoot;
    public string ScreenshotsFolderPath => _fileSystem.GetScreenshotsPath() ?? _fileSystem.GetPicturesPath();
    public string DownloadsFolderPath => _fileSystem.GetDownloadsPath();
    public string PicturesFolderPath => _fileSystem.GetPicturesPath();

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
                    if (_window.AppWindow.Presenter is OverlappedPresenter p)
                    {
                        p.Minimize();
                    }
                });
                return new { ok = true };

            case "window.toggleMaximize":
                return await RunOnUiThreadAsync(() =>
                {
                    bool maximized = false;
                    if (_window.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
                    {
                        _window.AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                        if (_window.AppWindow.Presenter is OverlappedPresenter p0)
                        {
                            p0.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                        }
                    }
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
                    return (object)new
                    {
                        isMaximized = maximized,
                        isFullscreen = _window.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
                    };
                }).ConfigureAwait(false);

            case "window.toggleFullscreen":
                return await RunOnUiThreadAsync(() =>
                {
                    if (_window is MainWindow mw)
                    {
                        var (isFull, isMax) = mw.ToggleFullscreen();
                        return (object)new { isFullscreen = isFull, isMaximized = isMax };
                    }
                    bool currentlyFull = _window.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
                    if (currentlyFull)
                    {
                        _window.AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                        if (_window.AppWindow.Presenter is OverlappedPresenter p)
                        {
                            p.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                        }
                    }
                    else
                    {
                        _window.AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                    }
                    bool isF = _window.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
                    bool isM = _window.AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Maximized;
                    return (object)new { isFullscreen = isF, isMaximized = isM };
                }).ConfigureAwait(false);

            case "window.setWindowMode":
            {
                string mode = GetString(args, "mode") ?? "maximized";
                return await RunOnUiThreadAsync(() =>
                {
                    if (mode.Equals("fullscreen", StringComparison.OrdinalIgnoreCase))
                    {
                        if (_window.AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen)
                        {
                            _window.AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                        }
                    }
                    else
                    {
                        if (_window.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
                        {
                            _window.AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                        }
                        if (_window.AppWindow.Presenter is OverlappedPresenter p)
                        {
                            p.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                            if (mode.Equals("windowed", StringComparison.OrdinalIgnoreCase))
                            {
                                p.Restore();
                                (_window as MainWindow)?.SetWasMaximizedBeforeFullscreen(false);
                            }
                            else
                            {
                                p.Maximize();
                                (_window as MainWindow)?.SetWasMaximizedBeforeFullscreen(true);
                            }
                        }
                    }
                    bool isF = _window.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
                    bool isM = _window.AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Maximized;
                    return (object)new { isFullscreen = isF, isMaximized = isM };
                }).ConfigureAwait(false);
            }

            case "window.startDrag":
                RunOnUiThread(() =>
                {
                    var hwnd = WindowNative.GetWindowHandle(_window);
                    WindowFocusHelper.BeginDragMove(hwnd);
                });
                return new { ok = true };

            case "window.close":
                RunOnUiThread(() => _window.Close());
                return new { ok = true };

            case "window.getState":
                return await RunOnUiThreadAsync(() =>
                {
                    bool maximized = _window.AppWindow.Presenter is OverlappedPresenter p &&
                                     p.State == OverlappedPresenterState.Maximized;
                    bool fullscreen = _window.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
                    return (object)new
                    {
                        isMaximized = maximized,
                        isFullscreen = fullscreen,
                        machineName = Environment.MachineName,
                        userName = Environment.UserName
                    };
                }).ConfigureAwait(false);

            // Bootstrap & Phase Switching
            case "app.bootstrap":
                return await Task.Run(() => BuildBootstrapPayload(GetString(args, "phase"))).ConfigureAwait(false);

            case "app.getVersionInfo":
                return BuildVersionInfoPayload();

            case "app.getWindowsTheme":
                return (_window as MainWindow)?.GetWindowsThemeInfo()
                    ?? new
                    {
                        isDark = true,
                        accentHex = "#4cc2ff",
                        accentHoverHex = "#70d0ff",
                        accentLightHex = "#0067c0",
                        accentLightHoverHex = "#1876cc"
                    };

            case "app.setHostSurfaceTheme":
            {
                string? bgHex = GetString(args, "bgHex");
                bool isLight = GetBool(args, "isLight") ?? false;
                (_window as MainWindow)?.SetHostSurfaceTheme(bgHex, isLight);
                return new { ok = true };
            }

            case "app.setUiPhase":
            {
                string phase = GetString(args, "phase") ?? "v3";
                if (_window is MainWindow mainWin)
                {
                    await mainWin.SwitchUiPhaseAsync(phase).ConfigureAwait(false);
                    return BuildVersionInfoPayload();
                }
                return new { ok = false, message = "Host window unavailable." };
            }

            // File System & Drives
            case "fs.getDrives":
                return await Task.Run(GetDrivesPayload).ConfigureAwait(false);

            case "fs.list":
            {
                string? path = GetString(args, "path");
                string? nav = GetString(args, "nav");
                bool includeSubfolders = GetBool(args, "includeSubfolders") ?? false;
                string? activePath = GetString(args, "activePath");
                var excludedFolders = GetStringArray(args, "excludedFolders");
                bool forceRefresh = GetBool(args, "forceRefresh") ?? false;
                bool skipCounts = GetBool(args, "skipCounts") ?? false;
                if (_window is MainWindow watchWin)
                {
                    string? targetWatch = !string.IsNullOrWhiteSpace(path) && Directory.Exists(path)
                        ? path
                        : (!string.IsNullOrWhiteSpace(activePath) && Directory.Exists(activePath) ? activePath : null);
                    watchWin.WatchActiveFolder(targetWatch);
                }
                return await Task.Run(() => ListItemsPayload(path, nav, includeSubfolders, activePath, excludedFolders, forceRefresh, skipCounts)).ConfigureAwait(false);
            }

            case "fs.search":
            {
                string query = GetString(args, "query") ?? string.Empty;
                string? scopePath = GetString(args, "scopePath");
                bool includeSubfolders = GetBool(args, "includeSubfolders") ?? true;
                var excludedFolders = GetStringArray(args, "excludedFolders");
                return await Task.Run(() => SearchItemsPayload(query, scopePath, includeSubfolders, excludedFolders)).ConfigureAwait(false);
            }

            case "fs.getLatestPdfs":
            {
                var excludedFolders = GetStringArray(args, "excludedFolders");
                bool forceRefresh = GetBool(args, "forceRefresh") ?? false;
                int limit = Math.Clamp(GetInt(args, "limit") ?? 12, 1, 24);
                bool hideTiny = GetBool(args, "hideTiny") ?? false;
                return await Task.Run(() => GetLatestPdfsPayload(excludedFolders, forceRefresh, limit, hideTiny)).ConfigureAwait(false);
            }

            case "fs.getOrganizedTree":
            {
                string? rootPath = GetString(args, "rootPath");
                return await Task.Run(() => BuildOrganizedTreePayload(rootPath)).ConfigureAwait(false);
            }

            case "fs.pickFolder":
                return await PickAnyFolderAsync().ConfigureAwait(false);

            case "fs.createFolder":
            {
                string parentPath = GetString(args, "parentPath") ?? StudyVaultRoot;
                string name = GetString(args, "name") ?? "New folder";
                return await Task.Run(() => CreateFolderPayload(parentPath, name)).ConfigureAwait(false);
            }

            case "fs.rename":
            {
                string path = GetString(args, "path") ?? throw new ArgumentException("Missing path");
                string newName = GetString(args, "newName") ?? throw new ArgumentException("Missing newName");
                return await Task.Run(() => RenamePayload(path, newName)).ConfigureAwait(false);
            }

            case "fs.move":
            {
                string destDir = GetString(args, "destDir")
                    ?? GetString(args, "destinationPath")
                    ?? throw new ArgumentException("Missing destDir");
                var sourcePaths = GetStringArray(args, "sourcePaths");
                string? singleSource = GetString(args, "sourcePath") ?? GetString(args, "path");
                if (sourcePaths.Count == 0 && !string.IsNullOrWhiteSpace(singleSource))
                {
                    sourcePaths.Add(singleSource);
                }
                if (sourcePaths.Count == 0)
                {
                    throw new ArgumentException("Missing sourcePath");
                }
                return await Task.Run(() => MoveItemsPayload(sourcePaths, destDir)).ConfigureAwait(false);
            }

            case "fs.openInExplorer":
            {
                string? path = GetString(args, "path");
                return await Task.Run(() => OpenInExplorerPayload(path)).ConfigureAwait(false);
            }

            case "fs.delete":
            {
                string path = GetString(args, "path") ?? throw new ArgumentException("Missing path");
                bool permanent = GetBool(args, "permanent") ?? false;
                return await Task.Run(() => DeletePayload(path, permanent)).ConfigureAwait(false);
            }

            case "fs.restore":
            {
                string recyclePath = GetString(args, "recyclePath") ?? throw new ArgumentException("Missing recyclePath");
                return await Task.Run(() =>
                {
                    var ok = _fileSystem.RestoreFromRecycleBin(recyclePath);
                    if (ok) InvalidateUniversalPdfCache();
                    return (object)new { ok };
                }).ConfigureAwait(false);
            }

            case "fs.emptyTrash":
            {
                var hwnd = WindowNative.GetWindowHandle(_window);
                return await Task.Run(() =>
                {
                    var ok = _fileSystem.EmptyRecycleBin(hwnd);
                    if (ok) InvalidateUniversalPdfCache();
                    return (object)new { ok };
                }).ConfigureAwait(false);
            }

            case "fs.readPreview":
            {
                string path = GetString(args, "path") ?? throw new ArgumentException("Missing path");
                return await ReadPreviewPayloadAsync(path).ConfigureAwait(false);
            }

            case "fs.openExternal":
            {
                string path = GetString(args, "path") ?? throw new ArgumentException("Missing path");
                return await OpenExternalAsync(path).ConfigureAwait(false);
            }

            case "fs.saveUpload":
            {
                string destDir = GetString(args, "destDir") ?? DownloadsFolderPath;
                string fileName = GetString(args, "fileName") ?? "upload.bin";
                string base64 = GetString(args, "base64") ?? string.Empty;
                return await Task.Run(() => SaveUploadPayload(destDir, fileName, base64)).ConfigureAwait(false);
            }

            case "fs.saveAsPhoto":
            {
                string sourcePath = GetString(args, "sourcePath") ?? throw new ArgumentException("Missing sourcePath");
                return await SaveAsPhotoAsync(sourcePath).ConfigureAwait(false);
            }

            case "fs.toggleTag":
            {
                string path = GetString(args, "path") ?? throw new ArgumentException("Missing path");
                string tagName = (GetString(args, "tagName") ?? "Starred").Trim();
                if (tagName.Length == 0 || tagName.Length > 40) throw new ArgumentException("Invalid tag name.");
                string colorHex = (GetString(args, "colorHex") ?? "#F59E0B").Trim();
                if (colorHex.Length > 16 || !colorHex.StartsWith('#')) colorHex = "#F59E0B";
                return await Task.Run(() =>
                {
                    _database.ToggleFileTag(path, tagName, colorHex);
                    var tags = _database.GetTagsForFile(path);
                    bool hasTag = tags.Any(t => t.TagName.Equals(tagName, StringComparison.OrdinalIgnoreCase));
                    return (object)new
                    {
                        active = hasTag,
                        tags = tags.Select(t => new { name = t.TagName, color = t.ColorHex }).ToList()
                    };
                }).ConfigureAwait(false);
            }

            case "fs.getTags":
            {
                string path = GetString(args, "path") ?? throw new ArgumentException("Missing path");
                return await Task.Run(() =>
                {
                    var tags = _database.GetTagsForFile(path);
                    return (object)new
                    {
                        tags = tags.Select(t => new { name = t.TagName, color = t.ColorHex }).ToList()
                    };
                }).ConfigureAwait(false);
            }

            case "fs.undo":
            {
                var (ok, message) = await Task.Run(() => _undoService.UndoLast()).ConfigureAwait(false);
                if (ok) InvalidateUniversalPdfCache();
                return new
                {
                    ok,
                    message,
                    canUndo = _undoService.CanUndo,
                    nextDescription = _undoService.PeekDescription
                };
            }

            case "fs.canUndo":
                return new
                {
                    canUndo = _undoService.CanUndo,
                    nextDescription = _undoService.PeekDescription
                };

            case "fs.batchRename":
            {
                var items = new List<(string Path, string NewName)>();
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        string? p = GetString(el, "path");
                        string? nn = GetString(el, "newName");
                        if (!string.IsNullOrWhiteSpace(p) && !string.IsNullOrWhiteSpace(nn))
                        {
                            items.Add((p, nn));
                        }
                    }
                }
                return await Task.Run(() => BatchRenamePayload(items)).ConfigureAwait(false);
            }

            case "fs.openInUranium":
            {
                string path = GetString(args, "path") ?? throw new ArgumentException("Missing path");
                int? pageIndex = GetInt(args, "pageIndex");
                string? searchQuery = GetString(args, "searchQuery");
                var (ok, msg) = await IpcBridgeService.OpenInUraniumDocsAsync(new[] { path }, pageIndex, searchQuery).ConfigureAwait(false);
                return new { ok, message = msg };
            }

            // Duplicate & Heavy File Finder (3-stage full SHA-256)
            case "dupes.scan":
            {
                var folders = GetStringArray(args, "folders");
                if (folders.Count == 0)
                {
                    if (Directory.Exists(StudyVaultRoot)) folders.Add(StudyVaultRoot);
                    if (Directory.Exists(DownloadsFolderPath)) folders.Add(DownloadsFolderPath);
                }
                return await RunDuplicateScanAsync(folders).ConfigureAwait(false);
            }

            case "dupes.cancel":
                CancelDuplicateScan();
                return new { ok = true };

            // Full-Text PDF Content Search (SQLite FTS5)
            case "pdfIndex.search":
            {
                string query = GetString(args, "query") ?? string.Empty;
                int limit = Math.Clamp(GetInt(args, "limit") ?? 50, 1, 200);
                return await Task.Run(() =>
                {
                    var results = _database.QueryPdfContentIndex(query, limit);
                    var (files, pages) = _database.GetPdfContentIndexStats();
                    return (object)new
                    {
                        results = results.Select(r => new
                        {
                            filePath = r.FilePath,
                            fileName = r.FileName,
                            pageIndex = r.PageIndex,
                            pageNumber = r.PageIndex + 1,
                            pageCount = r.PageCount,
                            snippet = r.Snippet
                        }).ToList(),
                        indexedFiles = files,
                        indexedPages = pages
                    };
                }).ConfigureAwait(false);
            }

            case "pdfIndex.enqueueFolder":
            {
                string folder = GetString(args, "folderPath") ?? StudyVaultRoot;
                if (!Directory.Exists(folder))
                {
                    return new { ok = false, queued = 0, message = "Folder not found." };
                }
                int queued = await _pdfIndex.EnqueueFolderAsync(folder, recursive: true).ConfigureAwait(false);
                return new { ok = true, queued, message = $"Queued {queued} PDF(s) for offline full-text indexing." };
            }

            case "pdfIndex.stats":
                return await Task.Run(() =>
                {
                    var (files, pages) = _database.GetPdfContentIndexStats();
                    return (object)new { indexedFiles = files, indexedPages = pages };
                }).ConfigureAwait(false);

            // Uranium Docs Default PDF Association
            case "pdfAssoc.status":
                return await Task.Run(() => (object)new
                {
                    isRegistered = _pdfAssoc.IsRegistered(),
                    isDefault = _pdfAssoc.IsWindowsDefaultPdfHandler()
                }).ConfigureAwait(false);

            case "pdfAssoc.setDefault":
                return await Task.Run(() =>
                {
                    var (ok, msg) = _pdfAssoc.Register();
                    if (ok) _pdfAssoc.OpenWindowsDefaultApps();
                    return (object)new { ok, message = msg, isRegistered = _pdfAssoc.IsRegistered() };
                }).ConfigureAwait(false);

            // Pinned Folders (Enforces 8-folder max limit)
            case "pins.pin":
            {
                string path = GetString(args, "path") ?? throw new ArgumentException("Missing path");
                string? name = GetString(args, "name");
                return await Task.Run(() => PinFolderPayload(path, name)).ConfigureAwait(false);
            }

            case "pins.unpin":
            {
                string path = GetString(args, "path") ?? throw new ArgumentException("Missing path");
                return await Task.Run(() =>
                {
                    _database.RemovePinnedFolder(path);
                    return (object)new { pinned = GetPinnedFoldersPayload() };
                }).ConfigureAwait(false);
            }

            case "pins.getCandidates":
            {
                string? currentPath = GetString(args, "currentPath");
                return await Task.Run(() => GetPinCandidatesPayload(currentPath)).ConfigureAwait(false);
            }

            // RAM Telemetry & System Health (all offloaded off UI thread)
            case "ram.getStats":
                return await Task.Run(() => FormatMemoryStats(_ramGovernor.GetMemoryStats())).ConfigureAwait(false);

            case "ram.getLimit":
                return new { limitMb = _ramGovernor.LimitMegabytes, minMb = RamGovernorService.MinRamLimitMegabytes, maxMb = RamGovernorService.MaxRamLimitMegabytes };

            case "ram.setLimit":
            {
                int requested = GetInt(args, "limitMb") ?? RamGovernorService.DefaultRamLimitMegabytes;
                return await Task.Run(() =>
                {
                    int applied = _ramGovernor.SetLimitMegabytes(requested);
                    lock (_settingsLock)
                    {
                        _settings.RamLimitMb = applied;
                        _database.SaveSettings(_settings);
                    }
                    return (object)new { ok = true, limitMb = applied };
                }).ConfigureAwait(false);
            }

            case "ram.optimize":
            {
                InvalidateUniversalPdfCache();
                if (_window is MainWindow mw)
                {
                    await mw.ClearWebCacheAsync().ConfigureAwait(false);
                }
                _thumbnails.ClearCache();
                var after = await Task.Run(() => _ramGovernor.TrimMemory(evictThumbnailsFraction: 1.0)).ConfigureAwait(false);
                return FormatMemoryStats(after);
            }

            case "system.getHealth":
            {
                return await Task.Run(() =>
                {
                    var ram = FormatMemoryStats(_ramGovernor.GetMemoryStats());
                    var battery = _systemMonitor.GetBatteryStats();
                    int procCount;
                    var allProcs = Process.GetProcesses();
                    procCount = allProcs.Length;
                    foreach (var p in allProcs) p.Dispose();
                    return (object)new
                    {
                        ram,
                        battery = new
                        {
                            hasBattery = battery.HasBattery,
                            chargePercent = battery.ChargePercent,
                            isPluggedIn = battery.IsPluggedIn,
                            isCharging = battery.IsCharging,
                            isBatterySaverOn = battery.IsBatterySaverOn,
                            remainingMinutes = battery.RemainingMinutes,
                            drainRatePctPerHour = battery.DrainRatePercentPerHour,
                            statusText = battery.StatusText
                        },
                        processCount = procCount
                    };
                }).ConfigureAwait(false);
            }

            case "system.getBackgroundApps":
            {
                int limit = GetInt(args, "limit") ?? 35;
                return await Task.Run(() => _systemMonitor.ScanBackgroundProcesses(limit)).ConfigureAwait(false);
            }

            case "system.killProcess":
            {
                int pid = GetInt(args, "pid") ?? 0;
                string? expectedName = GetString(args, "name");
                var (ok, message) = await Task.Run(() => _systemMonitor.TerminateBackgroundProcess(pid, expectedName)).ConfigureAwait(false);
                return new { ok, message };
            }

            // Auto-Watcher
            case "watcher.openApp":
            {
                string? section = GetString(args, "section");
                var (ok, msg) = await IpcBridgeService.OpenAutoWatcherAsync(section).ConfigureAwait(false);
                return new { ok, message = msg };
            }

            case "watcher.getState":
                return await Task.Run(GetWatcherStatePayload).ConfigureAwait(false);

            case "watcher.setActive":
            {
                bool active = GetBool(args, "active") ?? true;
                return await Task.Run(async () =>
                {
                    lock (_settingsLock)
                    {
                        _settings.AutoWatchEnabled = active;
                        _database.SaveSettings(_settings);
                    }
                    if (IpcBridgeService.IsAutoWatcherRunning())
                    {
                        await IpcBridgeService.TrySendAsync(
                            IpcBridgeService.AutoWatcherPipeName,
                            new IpcBridgeMessage { Action = IpcBridgeService.ActionSetActive, Theme = active ? "on" : "off" },
                            timeoutMs: 500).ConfigureAwait(false);
                    }
                    else if (!IpcBridgeService.IsAutoWatcherInstalled())
                    {
                        _autoWatch.SetEnabled(active);
                    }
                    return (object)new { active, watcher = GetWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.testRule":
            {
                string fileName = GetString(args, "fileName") ?? string.Empty;
                string keyword = GetString(args, "keyword") ?? string.Empty;
                bool matched = AutoWatchService.MatchesKeywordPattern(fileName, keyword);
                return new { matched, fileName, keyword };
            }

            case "watcher.saveRule":
            {
                long id = GetLong(args, "id") ?? 0;
                string ruleName = GetString(args, "ruleName") ?? string.Empty;
                string watchPath = GetString(args, "watchPath") ?? "*";
                string keyword = GetString(args, "keyword") ?? string.Empty;
                string destPath = GetString(args, "destPath") ?? StudyVaultRoot;
                bool isEnabled = GetBool(args, "isEnabled") ?? true;
                int? sortOrderArg = GetInt(args, "sortOrder");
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
                        WatchPath = string.IsNullOrWhiteSpace(watchPath) ? "*" : watchPath,
                        KeywordPattern = AutoWatchService.NormalizeKeywordPatternInput(keyword),
                        DestinationPath = destPath,
                        SortOrder = sortOrder,
                        IsEnabled = isEnabled
                    });
                    return (object)new { rule = MapRule(saved), watcher = GetWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.toggleRule":
            {
                long id = GetLong(args, "id") ?? 0;
                bool isEnabled = GetBool(args, "isEnabled") ?? true;
                return await Task.Run(() =>
                {
                    if (id > 0) _database.SetAutoWatchRuleEnabled(id, isEnabled);
                    return (object)new { ok = true, watcher = GetWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.reorderRules":
            {
                var orderedIds = GetLongArray(args, "orderedIds");
                return await Task.Run(() =>
                {
                    if (orderedIds.Count > 0) _database.UpdateAutoWatchRuleOrder(orderedIds);
                    return (object)new { ok = true, watcher = GetWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.deleteRule":
            {
                long id = GetLong(args, "id") ?? 0;
                return await Task.Run(() =>
                {
                    if (id > 0) _database.DeleteAutoWatchRule(id);
                    return (object)new { ok = true, watcher = GetWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.undo":
            {
                long historyId = GetLong(args, "historyId") ?? 0;
                var (ok, msg) = await Task.Run(() => _undoService.UndoAutoWatchEntry(historyId)).ConfigureAwait(false);
                if (ok) InvalidateUniversalPdfCache();
                return new { ok, message = msg };
            }

            case "watcher.pickSourceFolder":
            {
                long replaceId = GetLong(args, "replaceId") ?? 0;
                bool includeSubdirs = GetBool(args, "includeSubdirectories") ?? false;
                return await PickWatcherSourceFolderAsync(replaceId, includeSubdirs).ConfigureAwait(false);
            }

            case "watcher.addSourcePath":
            {
                string? folderPath = GetString(args, "folderPath");
                bool includeSubdirs = GetBool(args, "includeSubdirectories") ?? false;
                return await Task.Run(() => AddWatcherSourcePathPayload(folderPath, includeSubdirs)).ConfigureAwait(false);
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
                    }
                    return (object)new { ok = true, watcher = GetWatcherStatePayload() };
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
                    return (object)new { ok = true, watcher = GetWatcherStatePayload() };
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
                    }
                    return (object)new { ok = true, watcher = GetWatcherStatePayload() };
                }).ConfigureAwait(false);
            }

            case "watcher.pickDestFolder":
                return await PickWatcherDestFolderAsync().ConfigureAwait(false);

            case "watcher.simulateDownload":
            {
                string? sourcePath = GetString(args, "sourcePath");
                return await Task.Run(() => SimulateRealDownloadPayload(sourcePath)).ConfigureAwait(false);
            }

            case "watcher.scanNow":
            {
                long? sourceId = GetLong(args, "sourceId");
                bool specificRulesOnly = GetBool(args, "specificRulesOnly") ?? true;
                return await Task.Run(() =>
                {
                    var result = _autoWatch.ScanExistingFiles(sourceId, specificRulesOnly);
                    if (result.MovedCount > 0) InvalidateUniversalPdfCache();
                    return (object)new
                    {
                        ok = true,
                        scannedCount = result.ScannedCount,
                        movedCount = result.MovedCount,
                        skippedLockedCount = result.SkippedLockedCount,
                        errors = result.Errors,
                        watcher = GetWatcherStatePayload()
                    };
                }).ConfigureAwait(false);
            }

            // Persisted Web UI Settings
            case "perf.setMode":
            {
                bool? ultraFastArg = GetBool(args, "ultraFastMode");
                bool? skipThumbsArg = GetBool(args, "skipThumbnails");
                return await Task.Run(() =>
                {
                    bool ultraFast, skipThumbs;
                    lock (_settingsLock)
                    {
                        _settings.UltraFastMode = ultraFastArg ?? _settings.UltraFastMode;
                        _settings.UltraFastSkipThumbnails = skipThumbsArg ?? _settings.UltraFastSkipThumbnails;
                        ultraFast = _settings.UltraFastMode;
                        skipThumbs = _settings.UltraFastSkipThumbnails;
                        _database.SaveSettings(_settings);
                    }
                    if (ultraFast && skipThumbs)
                    {
                        _thumbnails.ClearCache();
                        _ = Task.Run(() => _ramGovernor.TrimMemory(evictThumbnailsFraction: 1.0));
                    }
                    return (object)new
                    {
                        ultraFastMode = ultraFast,
                        ultraFastSkipThumbnails = skipThumbs
                    };
                }).ConfigureAwait(false);
            }

            case "settings.load":
            {
                string key = GetSettingsKeyForPhase(GetString(args, "phase"));
                return await Task.Run(() => (object)new { json = _database.GetSetting(key) }).ConfigureAwait(false);
            }

            case "settings.save":
            {
                string json = GetString(args, "json") ?? "{}";
                if (json.Length > MaxSettingsJsonChars)
                {
                    throw new ArgumentException("Settings payload too large.");
                }
                using (JsonDocument.Parse(json)) { }
                string key = GetSettingsKeyForPhase(GetString(args, "phase"));
                await Task.Run(() => _database.SaveSetting(key, json)).ConfigureAwait(false);
                return new { ok = true };
            }

            default:
                throw new NotSupportedException($"Unknown bridge method: {method}");
        }
    }

    public object FormatMemoryStats(MemoryStats stats)
    {
        return new
        {
            privateMb = Math.Round(stats.PrivateWorkingSetMegabytes, 1),
            workingSetMb = Math.Round(stats.WorkingSetMegabytes, 1),
            committedMb = Math.Round(stats.CommittedMegabytes, 1),
            webViewMb = Math.Round(stats.WebViewMegabytes, 1),
            totalAppMb = Math.Round(stats.TotalAppMegabytes, 1),
            systemTotalGb = Math.Round(stats.SystemTotalGigabytes, 1),
            systemUsedGb = Math.Round(stats.SystemUsedGigabytes, 1),
            systemLoadPct = stats.SystemMemoryLoadPercent,
            cachedThumbCount = stats.CachedThumbnailCount,
            cachedThumbMb = Math.Round(stats.CachedThumbnailBytes / (1024.0 * 1024.0), 2)
        };
    }

    public object FormatHistoryEntry(AutoWatchHistoryEntry entry)
    {
        return new
        {
            id = entry.Id,
            fileName = entry.FileName,
            originalPath = entry.OriginalPath,
            destinationPath = entry.DestinationPath,
            targetFolder = entry.TargetFolderDisplay,
            ruleName = entry.RuleName,
            movedUtc = entry.MovedUtc,
            isUndone = entry.IsUndone
        };
    }

    private void PostEvent(string eventName, object? data)
    {
        try
        {
            _postJsonEvent(JsonSerializer.Serialize(new { @event = eventName, data }, JsonOptions));
        }
        catch
        {
            // Ignore if WebView disposed
        }
    }

    private object BuildVersionInfoPayload()
    {
        var asm = typeof(WebHostBridge).Assembly;
        string hostVersion = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion?.Split('+')[0]
            ?? asm.GetName().Version?.ToString(3)
            ?? "3.0.0";
        string activePhase = (_window as MainWindow)?.ActiveUiPhase ?? "v3";
        string dbBak = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Hydrogen", "hydrogen.db.v2.bak");
        return new
        {
            hostVersion,
            uiPhase = activePhase,
            availablePhases = new[] { "v2-classic", "v3" },
            hasV2Backup = File.Exists(dbBak),
            ramLimitMb = _ramGovernor.LimitMegabytes,
            capabilities = new[]
            {
                "uiPhaseSwitch", "undo", "dupesSha256", "pdfContentSearch",
                "batchRename", "studyTags", "ruleTester", "liveFolderWatch", "ramLimit"
            }
        };
    }

    private object BuildBootstrapPayload(string? requestedPhase = null)
    {
        lock (_seedLock)
        {
            if (!string.Equals(_database.GetSetting("WebBootSeeded"), "1", StringComparison.Ordinal))
            {
                EnsureCoreStudyFolders();
                EnsureSeededPinnedFolders();
                EnsurePhotoAutoWatchRule();
                _database.SaveSetting("WebBootSeeded", "1");
            }
        }

        string activePhase = !string.IsNullOrWhiteSpace(requestedPhase)
            ? requestedPhase
            : ((_window as MainWindow)?.ActiveUiPhase ?? "v3");
        bool isV3 = !string.Equals(activePhase, "v2-classic", StringComparison.OrdinalIgnoreCase);

        string? uiStateJson = isV3
            ? (_database.GetSetting("WebUiState_v3")
                ?? _database.GetSetting("WebUiState_v3beta")
                ?? _database.GetSetting("WebUiState"))
            : _database.GetSetting("WebUiState");

        var pinned = GetPinnedFoldersPayload();
        var drives = GetDrivesPayload();
        var watcher = GetWatcherStatePayload();
        var ram = FormatMemoryStats(_ramGovernor.GetMemoryStats());
        var studyFolders = GetStudyFoldersPayload();

        object countsSnapshot;
        lock (_countsCacheLock)
        {
            countsSnapshot = _cachedCounts ?? new
            {
                photos = 0,
                screenshots = 0,
                pdfs = 0,
                inbox = 0,
                starred = 0,
                trash = 0
            };
        }

        // Compute heavy directory/Recycle Bin counts and power status off the critical startup path
        _ = Task.Run(() =>
        {
            try
            {
                bool ultraFast;
                lock (_settingsLock) { ultraFast = _settings.UltraFastMode; }
                var freshCounts = GetSidebarCounts();
                var organizedTree = ultraFast ? null : BuildOrganizedTreePayload();
                BatteryStats? battery = ultraFast ? null : _systemMonitor.GetBatteryStats();
                PostEvent("bootstrapDetails", new
                {
                    counts = freshCounts,
                    organizedTree,
                    battery = battery is { } b ? new
                    {
                        hasBattery = b.HasBattery,
                        chargePercent = b.ChargePercent,
                        isPluggedIn = b.IsPluggedIn,
                        isCharging = b.IsCharging,
                        isBatterySaverOn = b.IsBatterySaverOn,
                        remainingMinutes = b.RemainingMinutes,
                        drainRatePctPerHour = b.DrainRatePercentPerHour,
                        statusText = b.StatusText
                    } : null
                });
            }
            catch
            {
                // Non-fatal background enrichment
            }
        });

        return new
        {
            machineName = Environment.MachineName,
            versionInfo = BuildVersionInfoPayload(),
            windowsTheme = (_window as MainWindow)?.GetWindowsThemeInfo(),
            studyVaultRoot = StudyVaultRoot,
            screenshotsPath = ScreenshotsFolderPath,
            picturesPath = PicturesFolderPath,
            downloadsPath = DownloadsFolderPath,
            documentsPath = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            drives,
            studyFolders,
            pinnedFolders = pinned,
            counts = countsSnapshot,
            watcher,
            ram,
            ramLimitMb = _ramGovernor.LimitMegabytes,
            canUndo = _undoService.CanUndo,
            ultraFastMode = _settings.UltraFastMode,
            ultraFastSkipThumbnails = _settings.UltraFastSkipThumbnails,
            battery = new
            {
                hasBattery = false,
                chargePercent = 100,
                isPluggedIn = true,
                isCharging = false,
                isBatterySaverOn = false,
                remainingMinutes = 0,
                drainRatePctPerHour = 0.0,
                statusText = "Checking battery..."
            },
            uiStateJson
        };
    }

    private List<object> GetStudyFoldersPayload()
    {
        var list = new List<object>();
        if (!Directory.Exists(StudyVaultRoot)) return list;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(StudyVaultRoot).Take(8))
            {
                var name = Path.GetFileName(dir);
                var (icon, accent) = InferFolderVisuals(name, dir);
                list.Add(new
                {
                    id = dir,
                    path = dir,
                    name,
                    icon,
                    accent
                });
            }
        }
        catch { }
        return list;
    }

    private sealed class OrganizedTreeNode
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public int Count { get; set; }
        public List<OrganizedTreeNode> Children { get; } = new();
    }

    private object BuildOrganizedTreePayload(string? rootPath = null)
    {
        string root = string.IsNullOrWhiteSpace(rootPath) ? StudyVaultRoot : rootPath;
        string? rootVol = Path.GetPathRoot(root);
        string driveLabel = (!string.IsNullOrWhiteSpace(rootVol) && char.IsLetter(rootVol[0]))
            ? $"Drive {char.ToUpperInvariant(rootVol[0])}: Size"
            : "Vault Size";

        if (!Directory.Exists(root))
        {
            return new
            {
                name = "All Organized Files",
                path = root,
                count = 0,
                studyDocsCount = 0,
                folderCount = 0,
                totalBytes = 0L,
                sizeDisplay = "0 B",
                driveLabel,
                children = Array.Empty<object>()
            };
        }

        int nodeBudget = 300;
        int studyDocsCount = 0;
        int folderCount = 0;
        long totalBytes = 0;
        var studyDocExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".doc", ".docx", ".txt", ".md", ".rtf", ".ppt", ".pptx", ".xls", ".xlsx", ".csv", ".epub"
        };

        var dirOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        };
        var fileOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
        };

        OrganizedTreeNode BuildNode(string dirPath, string displayName, int depth)
        {
            var node = new OrganizedTreeNode
            {
                Name = displayName,
                Path = dirPath
            };

            int totalFiles = 0;
            try
            {
                foreach (var fi in new DirectoryInfo(dirPath).EnumerateFiles("*", fileOpts))
                {
                    totalFiles++;
                    totalBytes += fi.Length;
                    if (studyDocExts.Contains(fi.Extension))
                    {
                        studyDocsCount++;
                    }
                }
            }
            catch { }

            if (depth < 5 && nodeBudget > 0)
            {
                try
                {
                    var subDirs = Directory.EnumerateDirectories(dirPath, "*", dirOpts)
                        .Where(d =>
                        {
                            var n = Path.GetFileName(d);
                            return !string.IsNullOrWhiteSpace(n) && !n.StartsWith('.');
                        })
                        .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    foreach (var sub in subDirs)
                    {
                        if (nodeBudget <= 0) break;
                        nodeBudget--;
                        folderCount++;
                        var child = BuildNode(sub, Path.GetFileName(sub), depth + 1);
                        totalFiles += child.Count;
                        node.Children.Add(child);
                    }
                }
                catch { }
            }

            node.Count = totalFiles;
            return node;
        }

        var rootNode = BuildNode(root, "All Organized Files", 0);
        return new
        {
            name = rootNode.Name,
            path = rootNode.Path,
            count = rootNode.Count,
            studyDocsCount,
            folderCount,
            totalBytes,
            sizeDisplay = FileSystemService.FormatBytes(totalBytes),
            driveLabel,
            children = rootNode.Children
        };
    }

    private void EnsureCoreStudyFolders()
    {
        try
        {
            Directory.CreateDirectory(StudyVaultRoot);
            Directory.CreateDirectory(Path.Combine(StudyVaultRoot, "Physics"));
            Directory.CreateDirectory(Path.Combine(StudyVaultRoot, "Chemistry"));
            Directory.CreateDirectory(Path.Combine(StudyVaultRoot, "Maths"));
            Directory.CreateDirectory(Path.Combine(StudyVaultRoot, "PYQs & Mock Tests"));
            Directory.CreateDirectory(Path.Combine(StudyVaultRoot, "Formulas & Short Notes"));
            Directory.CreateDirectory(ScreenshotsFolderPath);
        }
        catch
        {
            // Best-effort folder creation
        }
    }

    private void EnsureSeededPinnedFolders()
    {
        var existing = _database.GetPinnedFolders();
        if (existing.Count > 0 || string.Equals(_database.GetSetting("WebPinnedSeeded"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var seeds = new (string Name, string Path)[]
        {
            ("Physics", Path.Combine(StudyVaultRoot, "Physics")),
            ("Chemistry", Path.Combine(StudyVaultRoot, "Chemistry")),
            ("Maths", Path.Combine(StudyVaultRoot, "Maths")),
            ("PYQs & Mock Tests", Path.Combine(StudyVaultRoot, "PYQs & Mock Tests")),
            ("Screenshots & Photos", ScreenshotsFolderPath),
            ("Formulas & Short Notes", Path.Combine(StudyVaultRoot, "Formulas & Short Notes"))
        };

        foreach (var (name, path) in seeds)
        {
            if (Directory.Exists(path))
            {
                _database.AddPinnedFolder(name, path);
            }
        }

        _database.SaveSetting("WebPinnedSeeded", "1");
    }

    private void EnsurePhotoAutoWatchRule()
    {
        if (string.Equals(_database.GetSetting("WebPhotoRuleSeeded"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var rules = _database.GetAutoWatchRules();
        bool hasPhotoRule = rules.Any(r =>
            r.RuleName.Contains("Screenshot", StringComparison.OrdinalIgnoreCase) ||
            r.KeywordPattern.Contains(".png", StringComparison.OrdinalIgnoreCase));

        if (!hasPhotoRule && Directory.Exists(ScreenshotsFolderPath))
        {
            _database.SaveAutoWatchRule(new AutoWatchRule
            {
                RuleName = "Screenshots & Photos",
                KeywordPattern = "screenshot | photo | wallpaper | .png | .jpg | .jpeg | .webp",
                DestinationPath = ScreenshotsFolderPath,
                IsEnabled = true
            });
        }

        _database.SaveSetting("WebPhotoRuleSeeded", "1");
    }

    private List<object> GetDrivesPayload()
    {
        var drives = _fileSystem.GetDrives();
        var list = new List<object>(drives.Count);
        int idx = 0;
        foreach (var d in drives)
        {
            double totalGb = d.DriveTotalBytes is > 0 ? Math.Round(d.DriveTotalBytes.Value / (1024.0 * 1024.0 * 1024.0), 1) : 0;
            double freeGb = d.DriveFreeBytes is > 0 ? Math.Round(d.DriveFreeBytes.Value / (1024.0 * 1024.0 * 1024.0), 1) : 0;
            double usedGb = Math.Max(0, Math.Round(totalGb - freeGb, 1));
            string subtitle = string.Equals(Path.GetPathRoot(Environment.SystemDirectory), d.FullPath, StringComparison.OrdinalIgnoreCase)
                ? $"Windows OS • {d.TypeBadge} • {d.SizeDisplay}"
                : $"Local Volume • {d.TypeBadge} • {d.SizeDisplay}";

            string icon = d.FullPath.StartsWith("C:", StringComparison.OrdinalIgnoreCase)
                ? "hard-drive"
                : d.TypeBadge.Contains("REM", StringComparison.OrdinalIgnoreCase) ? "usb" : "database";

            list.Add(new
            {
                id = d.FullPath,
                path = d.FullPath,
                name = d.Name,
                subtitle,
                usedGB = usedGb,
                totalGB = totalGb,
                freeGB = freeGb,
                color = DriveGradients[idx % DriveGradients.Length],
                icon
            });
            idx++;
        }
        return list;
    }

    private List<object> GetPinnedFoldersPayload()
    {
        var pinned = _database.GetPinnedFolders();
        var result = new List<object>();

        foreach (var p in pinned)
        {
            if (!Directory.Exists(p.Path))
            {
                continue;
            }

            int itemCount = 0;
            try
            {
                itemCount = Directory.EnumerateFileSystemEntries(p.Path).Take(999).Count();
            }
            catch
            {
                // Ignore inaccessible count
            }

            var (icon, accent) = InferFolderVisuals(p.DisplayName, p.Path);
            result.Add(new
            {
                id = p.Path,
                path = p.Path,
                name = p.DisplayName,
                itemCount,
                icon,
                accent
            });

            if (result.Count >= MaxPinnedFolders)
            {
                break;
            }
        }

        return result;
    }

    private object GetSidebarCounts(bool forceRefresh = false)
    {
        lock (_countsCacheLock)
        {
            if (!forceRefresh &&
                _cachedCounts is not null &&
                (DateTime.UtcNow - _cachedCountsUtc) < TimeSpan.FromSeconds(25))
            {
                return _cachedCounts;
            }
        }

        int photosCount = 0;
        int screenshotsCount = 0;
        int pdfsCount = 0;
        int inboxCount = 0;
        int trashCount = 0;
        int starredCount = 0;

        Parallel.Invoke(
            () =>
            {
                try
                {
                    var ssSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var ssDir in _fileSystem.GetAllScreenshotsRoots())
                    {
                        foreach (var f in Directory.EnumerateFiles(ssDir, "*", new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 2 }).Take(2000))
                        {
                            if (FileSystemService.ClassifyFile(Path.GetExtension(f)) == FileEntryKind.Image && ssSeen.Add(f))
                            {
                                screenshotsCount++;
                            }
                        }
                    }

                    var picSeen = new HashSet<string>(ssSeen, StringComparer.OrdinalIgnoreCase);
                    foreach (var picDir in _fileSystem.GetAllPicturesRoots())
                    {
                        foreach (var f in Directory.EnumerateFiles(picDir, "*", new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 3 }).Take(4000))
                        {
                            if (FileSystemService.ClassifyFile(Path.GetExtension(f)) == FileEntryKind.Image && picSeen.Add(f))
                            {
                                // counted into photosCount
                            }
                        }
                    }
                    photosCount = picSeen.Count;
                }
                catch { }
            },
            () =>
            {
                try
                {
                    List<FileItem>? cachedPdfs;
                    lock (_pdfCacheLock)
                    {
                        cachedPdfs = _universalPdfCache;
                    }
                    if (cachedPdfs is not null)
                    {
                        pdfsCount = cachedPdfs.Count;
                    }
                    else
                    {
                        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                        foreach (var root in new[] { StudyVaultRoot, DownloadsFolderPath, docs }.Distinct(StringComparer.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                            {
                                pdfsCount += Directory.EnumerateFiles(root, "*.pdf", new EnumerationOptions
                                {
                                    IgnoreInaccessible = true,
                                    RecurseSubdirectories = true,
                                    MaxRecursionDepth = 3
                                }).Take(1000).Count();
                            }
                        }
                    }
                }
                catch { }
            },
            () =>
            {
                try
                {
                    if (Directory.Exists(DownloadsFolderPath))
                    {
                        inboxCount = Directory.EnumerateFileSystemEntries(DownloadsFolderPath).Take(999).Count();
                    }
                }
                catch { }
            },
            () =>
            {
                try
                {
                    starredCount = _database.GetFilesByTag("Starred").Count(p => File.Exists(p) || Directory.Exists(p));
                }
                catch { }
            },
            () =>
            {
                try
                {
                    trashCount = _fileSystem.GetRecycleBinItems(100).Count;
                }
                catch { }
            });

        var result = new
        {
            photos = photosCount,
            screenshots = screenshotsCount,
            pdfs = pdfsCount,
            inbox = inboxCount,
            starred = starredCount,
            trash = trashCount
        };

        lock (_countsCacheLock)
        {
            _cachedCounts = result;
            _cachedCountsUtc = DateTime.UtcNow;
        }

        return result;
    }

    private object? GetCachedSidebarCountsOrNull()
    {
        lock (_countsCacheLock)
        {
            return _cachedCounts;
        }
    }

    private object ListItemsPayload(
        string? path,
        string? nav,
        bool includeSubfolders = false,
        string? activePath = null,
        IReadOnlyList<string>? excludedFolders = null,
        bool forceRefresh = false,
        bool skipCounts = false)
    {
        var pinnedSet = new HashSet<string>(
            _database.GetPinnedFolders().Select(p => NormalizePath(p.Path)),
            StringComparer.OrdinalIgnoreCase);

        var excludedList = (excludedFolders ?? Array.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.Equals(nav, "trash", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(path))
        {
            var rbItems = _fileSystem.GetRecycleBinItems(150);
            var mapped = rbItems.Select(r => new
            {
                id = r.RecyclePath,
                path = r.RecyclePath,
                recyclePath = r.RecyclePath,
                parentId = "trash",
                sourceFolder = "Recycle Bin",
                name = r.Name,
                isFolder = r.IsFolder,
                type = r.IsFolder ? "folder" : MapKind(FileSystemService.ClassifyFile(Path.GetExtension(r.Name))),
                ext = r.IsFolder ? "FOLDER" : Path.GetExtension(r.Name).TrimStart('.').ToUpperInvariant(),
                size = r.SizeBytes,
                modified = 0L,
                modifiedLabel = string.IsNullOrWhiteSpace(r.DeletedDateDisplay) ? r.OriginalLocation : r.DeletedDateDisplay,
                modifiedDateLabel = string.IsNullOrWhiteSpace(r.DeletedDateDisplay) ? r.OriginalLocation : r.DeletedDateDisplay,
                originalLocation = r.OriginalLocation,
                pinned = false,
                starred = false,
                trashed = true,
                revised = false,
                icon = r.IsFolder ? "folder" : (string?)null,
                accent = r.IsFolder ? "text-blue-400 bg-blue-500/20" : (string?)null,
                imgUrl = (string?)null,
                fullImgUrl = (string?)null,
                res = (string?)null
            }).ToList();

            return new
            {
                currentPath = "trash",
                breadcrumbs = Array.Empty<object>(),
                items = mapped,
                folderCount = 1,
                availableSubfolders = Array.Empty<object>(),
                counts = new
                {
                    photos = 0,
                    screenshots = 0,
                    pdfs = 0,
                    inbox = 0,
                    starred = 0,
                    trash = rbItems.Count
                },
                pinnedFolders = GetPinnedFoldersPayload()
            };
        }

        IReadOnlyList<FileItem> rawItems;
        string resolvedPath;

        if (!string.IsNullOrWhiteSpace(path))
        {
            if (path.Length == 2 && path[1] == ':') path += "\\";
            resolvedPath = path;
            if (string.Equals(path, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase))
            {
                rawItems = _fileSystem.GetDrives();
            }
            else
            {
                rawItems = includeSubfolders
                    ? EnumerateRecursiveItems(path, maxItems: 4000, maxDepth: 5)
                    : _fileSystem.GetDirectoryContents(path);
            }
        }
        else if (string.Equals(nav, "thispc", StringComparison.OrdinalIgnoreCase))
        {
            resolvedPath = FileSystemVirtualPaths.ThisPC;
            rawItems = _fileSystem.GetDrives();
        }
        else if (string.Equals(nav, "photos", StringComparison.OrdinalIgnoreCase))
        {
            resolvedPath = "photos";
            rawItems = GatherLaptopPhotos(includeSubfolders, activePath, maxItems: 5000);
        }
        else if (string.Equals(nav, "screenshots", StringComparison.OrdinalIgnoreCase))
        {
            resolvedPath = ScreenshotsFolderPath;
            rawItems = GatherScreenshots(includeSubfolders, maxItems: 3500);
        }
        else if (string.Equals(nav, "pdfs", StringComparison.OrdinalIgnoreCase))
        {
            resolvedPath = "pdfs";
            rawItems = GetUniversalPdfsCached(forceRefresh, maxItems: 8000);
        }
        else if (string.Equals(nav, "inbox", StringComparison.OrdinalIgnoreCase))
        {
            resolvedPath = DownloadsFolderPath;
            rawItems = includeSubfolders
                ? EnumerateRecursiveItems(resolvedPath, maxItems: 2000, maxDepth: 4)
                : _fileSystem.GetDirectoryContents(resolvedPath);
        }
        else if (string.Equals(nav, "starred", StringComparison.OrdinalIgnoreCase))
        {
            resolvedPath = "starred";
            var starredPaths = _database.GetFilesByTag("Starred");
            rawItems = _fileSystem.BuildFileItemsFromPaths(starredPaths);
        }
        else if (string.Equals(nav, "all", StringComparison.OrdinalIgnoreCase))
        {
            resolvedPath = "all";
            rawItems = GatherAllFiles(maxItems: includeSubfolders ? 1500 : 500);
        }
        else
        {
            // Home view: show Study Vault root contents (folders + files)
            resolvedPath = StudyVaultRoot;
            rawItems = includeSubfolders
                ? EnumerateRecursiveItems(resolvedPath, maxItems: 2000, maxDepth: 4)
                : _fileSystem.GetDirectoryContents(resolvedPath);
        }

        // Build selectable subfolder list BEFORE applying exclusions so excluded folders can always be re-enabled
        bool isAggregateView = string.IsNullOrWhiteSpace(path) &&
            (string.Equals(nav, "pdfs", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(nav, "photos", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(nav, "screenshots", StringComparison.OrdinalIgnoreCase));

        var availableSubfolders = CollectAvailableSubfolders(resolvedPath, isAggregateView, rawItems, includeSubfolders, excludedList);

        var effectiveExclusions = excludedList;
        if (!isAggregateView && excludedList.Count > 0 && !string.IsNullOrWhiteSpace(resolvedPath))
        {
            string normResolved = NormalizePath(resolvedPath);
            // Only apply exclusions that are strictly inside resolvedPath (so explicitly opening an excluded folder still shows it)
            string resolvedPrefix = normResolved.EndsWith(Path.DirectorySeparatorChar) ? normResolved : normResolved + Path.DirectorySeparatorChar;
            effectiveExclusions = excludedList
                .Where(ex => ex.StartsWith(resolvedPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (effectiveExclusions.Count > 0)
        {
            rawItems = rawItems
                .Where(it => !IsPathExcluded(it.FullPath, effectiveExclusions))
                .ToList();
        }

        var itemsList = MapFileItems(rawItems, pinnedSet);
        var distinctFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawItems)
        {
            if (raw.IsDirectory) distinctFolders.Add(raw.FullPath);
            else
            {
                var p = Path.GetDirectoryName(raw.FullPath);
                if (!string.IsNullOrEmpty(p)) distinctFolders.Add(p);
            }
        }

        bool isHomeRoot = string.IsNullOrWhiteSpace(path) &&
            (string.IsNullOrWhiteSpace(nav) || string.Equals(nav, "home", StringComparison.OrdinalIgnoreCase));

        List<object>? warmLatestPdfs = null;
        if (isHomeRoot)
        {
            warmLatestPdfs = TryGetWarmLatestPdfs(pinnedSet, excludedList, limit: 12);
        }

        return new
        {
            currentPath = resolvedPath,
            breadcrumbs = BuildBreadcrumbs(resolvedPath),
            items = itemsList,
            folderCount = Math.Max(1, distinctFolders.Count),
            availableSubfolders,
            counts = skipCounts ? GetCachedSidebarCountsOrNull() : GetSidebarCounts(forceRefresh),
            pinnedFolders = GetPinnedFoldersPayload(),
            latestPdfs = warmLatestPdfs
        };
    }

    private List<object>? TryGetWarmLatestPdfs(HashSet<string> pinnedSet, List<string> excludedList, int limit)
    {
        IReadOnlyList<FileItem>? snapshot;
        lock (_pdfCacheLock)
        {
            if (_universalPdfCache is null ||
                (DateTime.UtcNow - _universalPdfCacheUtc) >= TimeSpan.FromSeconds(120))
            {
                return null;
            }
            snapshot = _universalPdfCache;
        }

        var filtered = snapshot
            .Where(it => excludedList.Count == 0 || !IsPathExcluded(it.FullPath, excludedList))
            .OrderByDescending(it => it.LastModifiedLocal)
            .Take(limit)
            .ToList();
        return MapFileItems(filtered, pinnedSet);
    }

    private object GetLatestPdfsPayload(
        IReadOnlyList<string>? excludedFolders,
        bool forceRefresh,
        int limit,
        bool hideTiny)
    {
        var pinnedSet = new HashSet<string>(
            _database.GetPinnedFolders().Select(p => NormalizePath(p.Path)),
            StringComparer.OrdinalIgnoreCase);

        var excludedList = (excludedFolders ?? Array.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var allPdfs = GetUniversalPdfsCached(forceRefresh, maxItems: 8000);
        var query = allPdfs
            .Where(it => (!hideTiny || it.SizeBytes >= 10240) &&
                         (excludedList.Count == 0 || !IsPathExcluded(it.FullPath, excludedList)))
            .OrderByDescending(it => it.LastModifiedLocal);

        var totalMatched = query.Count();
        var topItems = query.Take(limit).ToList();
        return new
        {
            items = MapFileItems(topItems, pinnedSet),
            totalCount = totalMatched
        };
    }

    private static bool IsPathExcluded(string fullPath, List<string> excludedList)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || excludedList.Count == 0) return false;
        string norm = NormalizePath(fullPath);
        foreach (var ex in excludedList)
        {
            if (norm.Equals(ex, StringComparison.OrdinalIgnoreCase)) return true;
            string prefix = ex.EndsWith(Path.DirectorySeparatorChar) ? ex : ex + Path.DirectorySeparatorChar;
            if (norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private List<object> CollectAvailableSubfolders(
        string resolvedPath,
        bool isAggregateView,
        IReadOnlyList<FileItem> unfilteredItems,
        bool includeSubfolders,
        List<string> excludedList)
    {
        var list = new List<object>();

        // Multi-folder aggregate views (PDFs, Photos, Screenshots): group by parent directory
        if (isAggregateView)
        {
            var countsByDir = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in unfilteredItems)
            {
                if (it.IsDirectory) continue;
                var dir = Path.GetDirectoryName(it.FullPath);
                if (string.IsNullOrWhiteSpace(dir)) continue;
                var norm = NormalizePath(dir);
                countsByDir[norm] = countsByDir.TryGetValue(norm, out var c) ? c + 1 : 1;
            }

            foreach (var kv in countsByDir.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Take(250))
            {
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(kv.Key));
                if (string.IsNullOrWhiteSpace(name)) name = kv.Key;
                list.Add(new
                {
                    path = kv.Key,
                    name,
                    parentLabel = kv.Key,
                    count = kv.Value,
                    depth = 0
                });
            }
            return list;
        }

        // Standard directory view: list direct subfolders (and depth 2 if deep scan is active)
        if (!string.IsNullOrWhiteSpace(resolvedPath) &&
            !string.Equals(resolvedPath, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(resolvedPath))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false
            };

            try
            {
                foreach (var dir in new DirectoryInfo(resolvedPath).EnumerateDirectories("*", opts).Take(200))
                {
                    if (SkipFolderNames.Contains(dir.Name)) continue;
                    var norm = NormalizePath(dir.FullName);
                    if (!seen.Add(norm)) continue;
                    list.Add(new
                    {
                        path = norm,
                        name = dir.Name,
                        parentLabel = resolvedPath,
                        count = (int?)null,
                        depth = 0
                    });

                    if (includeSubfolders && list.Count < 240)
                    {
                        try
                        {
                            foreach (var sub in dir.EnumerateDirectories("*", opts).Take(30))
                            {
                                if (SkipFolderNames.Contains(sub.Name)) continue;
                                var subNorm = NormalizePath(sub.FullName);
                                if (!seen.Add(subNorm)) continue;
                                list.Add(new
                                {
                                    path = subNorm,
                                    name = sub.Name,
                                    parentLabel = dir.Name,
                                    count = (int?)null,
                                    depth = 1
                                });
                                if (list.Count >= 240) break;
                            }
                        }
                        catch { }
                    }
                    if (list.Count >= 240) break;
                }
            }
            catch { }

            string normRoot = NormalizePath(resolvedPath);
            string rootPrefix = normRoot.EndsWith(Path.DirectorySeparatorChar) ? normRoot : normRoot + Path.DirectorySeparatorChar;
            foreach (var ex in excludedList)
            {
                if (ex.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) && seen.Add(ex) && Directory.Exists(ex))
                {
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(ex));
                    list.Add(new
                    {
                        path = ex,
                        name = string.IsNullOrWhiteSpace(name) ? ex : name,
                        parentLabel = Path.GetDirectoryName(ex) ?? resolvedPath,
                        count = (int?)null,
                        depth = 0
                    });
                }
            }
        }

        return list;
    }

    private static readonly HashSet<string> SkipFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin", "System Volume Information", "Recovery", "Windows", "Windows.old",
        "$GetCurrent", "$WINDOWS.~BT", "$WinREAgent", "System32", "SysWOW64", "WinSxS",
        "ProgramData", "Program Files", "Program Files (x86)", "PerfLogs", "MSOCache", "Config.Msi",
        "Intel", "AMD", "NVIDIA", "AppData", "OneDriveTemp", "SoftwareDistribution", "Logs",
        "SteamLibrary", "Epic Games", "Riot Games", "Microsoft",
        "node_modules", ".git", ".vs", ".vscode", ".nuget", ".cargo", ".gradle", ".m2",
        ".venv", "venv", "__pycache__", "bin", "obj", "packages", ".cache", "Caches", "Cache", "Temp", "tmp"
    };

    private IReadOnlyList<FileItem> EnumerateRecursiveItems(string root, int maxItems, int maxDepth, Func<FileItem, bool>? predicate = null)
    {
        var collected = new List<FileItem>();
        if (string.IsNullOrWhiteSpace(root)) return collected;
        if (root.Length == 2 && root[1] == ':') root += "\\";
        if (!Directory.Exists(root)) return collected;

        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0 && collected.Count < maxItems)
        {
            var (dir, depth) = queue.Dequeue();
            foreach (var item in _fileSystem.GetDirectoryContents(dir))
            {
                if (item.IsDirectory)
                {
                    if (SkipFolderNames.Contains(item.Name)) continue;
                    if (predicate is null || predicate(item))
                    {
                        collected.Add(item);
                        if (collected.Count >= maxItems) break;
                    }
                    if (depth < maxDepth)
                    {
                        queue.Enqueue((item.FullPath, depth + 1));
                    }
                }
                else
                {
                    if (predicate is null || predicate(item))
                    {
                        collected.Add(item);
                        if (collected.Count >= maxItems) break;
                    }
                }
            }
        }
        return collected;
    }

    private IReadOnlyList<FileItem> GatherScreenshots(bool deep, int maxItems)
    {
        var roots = _fileSystem.GetAllScreenshotsRoots();
        var collected = new List<FileItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int depth = deep ? 4 : 2;
        foreach (var root in roots)
        {
            if (collected.Count >= maxItems) break;
            var items = EnumerateRecursiveItems(root, maxItems - collected.Count, maxDepth: depth, item =>
                !item.IsDirectory && item.Kind == FileEntryKind.Image);
            foreach (var it in items)
            {
                if (seen.Add(it.FullPath))
                {
                    collected.Add(it);
                    if (collected.Count >= maxItems) break;
                }
            }
        }
        return collected;
    }

    private IReadOnlyList<FileItem> GatherLaptopPhotos(bool includeSubfolders, string? activePath, int maxItems)
    {
        var roots = new List<string>();
        roots.AddRange(_fileSystem.GetAllPicturesRoots());
        roots.AddRange(_fileSystem.GetAllScreenshotsRoots());
        roots.Add(DownloadsFolderPath);
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        roots.Add(StudyVaultRoot);
        if (includeSubfolders && !string.IsNullOrWhiteSpace(activePath) && Directory.Exists(activePath))
        {
            roots.Add(activePath);
        }

        var collected = new List<FileItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int depth = includeSubfolders ? 5 : 3;
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (collected.Count >= maxItems || !Directory.Exists(root)) continue;
            var items = EnumerateRecursiveItems(root, maxItems - collected.Count, maxDepth: depth, item =>
                !item.IsDirectory && item.Kind == FileEntryKind.Image);
            foreach (var it in items)
            {
                if (seen.Add(it.FullPath))
                {
                    collected.Add(it);
                    if (collected.Count >= maxItems) break;
                }
            }
        }
        return collected;
    }

    private void InvalidateUniversalPdfCache()
    {
        lock (_pdfCacheLock)
        {
            _universalPdfCache = null;
            _universalPdfCacheUtc = DateTime.MinValue;
        }
        lock (_countsCacheLock)
        {
            _cachedCountsUtc = DateTime.MinValue;
        }
    }

    private readonly object _pdfScanLock = new();

    private IReadOnlyList<FileItem> GetUniversalPdfsCached(bool forceRefresh, int maxItems = 2000)
    {
        lock (_pdfCacheLock)
        {
            if (!forceRefresh &&
                _universalPdfCache is not null &&
                (DateTime.UtcNow - _universalPdfCacheUtc) < TimeSpan.FromMinutes(5))
            {
                return _universalPdfCache;
            }
        }

        // Single-flight guard so concurrent home/PDF calls never scan all drives twice
        lock (_pdfScanLock)
        {
            lock (_pdfCacheLock)
            {
                if (!forceRefresh &&
                    _universalPdfCache is not null &&
                    (DateTime.UtcNow - _universalPdfCacheUtc) < TimeSpan.FromMinutes(5))
                {
                    return _universalPdfCache;
                }
            }

            var scanned = ScanAllLaptopPdfs(maxItems);
            lock (_pdfCacheLock)
            {
                _universalPdfCache = scanned;
                _universalPdfCacheUtc = DateTime.UtcNow;
            }
            lock (_countsCacheLock)
            {
                _cachedCountsUtc = DateTime.MinValue;
            }
            return scanned;
        }
    }

    private List<FileItem> ScanAllLaptopPdfs(int maxItems)
    {
        var driveRoots = new List<string>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.IsReady && (drive.DriveType == DriveType.Fixed || drive.DriveType == DriveType.Removable))
                {
                    driveRoots.Add(drive.RootDirectory.FullName);
                }
            }
        }
        catch { }

        if (driveRoots.Count == 0)
        {
            driveRoots.Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }

        var bag = new ConcurrentBag<List<FileItem>>();
        Parallel.ForEach(driveRoots, root =>
        {
            bag.Add(ScanPdfsInDrive(root, maxItems, maxDepth: 14));
        });

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<FileItem>();
        foreach (var chunk in bag)
        {
            foreach (var item in chunk)
            {
                if (seen.Add(item.FullPath))
                {
                    merged.Add(item);
                    if (merged.Count >= maxItems) break;
                }
            }
            if (merged.Count >= maxItems) break;
        }

        merged.Sort((a, b) => b.LastModifiedLocal.CompareTo(a.LastModifiedLocal));
        return merged;
    }

    private static List<FileItem> ScanPdfsInDrive(string root, int maxItems, int maxDepth)
    {
        var collected = new List<FileItem>();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return collected;

        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };

        var stack = new Stack<(DirectoryInfo Dir, int Depth)>();
        stack.Push((new DirectoryInfo(root), 0));

        while (stack.Count > 0 && collected.Count < maxItems)
        {
            var (dir, depth) = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = dir.EnumerateFileSystemInfos("*", opts);
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo subDir)
                {
                    if (depth < maxDepth && !SkipFolderNames.Contains(subDir.Name))
                    {
                        stack.Push((subDir, depth + 1));
                    }
                }
                else if (entry is FileInfo fi && fi.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    collected.Add(new FileItem
                    {
                        Name = fi.Name,
                        FullPath = fi.FullName,
                        Kind = FileEntryKind.Pdf,
                        IsDirectory = false,
                        SizeBytes = fi.Length,
                        LastModifiedLocal = fi.LastWriteTime,
                        Extension = ".pdf",
                        TypeBadge = "PDF"
                    });
                    if (collected.Count >= maxItems) break;
                }
            }
        }

        return collected;
    }

    private IReadOnlyList<FileItem> GatherAllFiles(int maxItems)
    {
        var roots = new[]
        {
            StudyVaultRoot,
            ScreenshotsFolderPath,
            DownloadsFolderPath,
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        var collected = new List<FileItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            foreach (var item in _fileSystem.GetDirectoryContents(root))
            {
                if (seen.Add(item.FullPath))
                {
                    collected.Add(item);
                    if (collected.Count >= maxItems) return collected;
                }
                if (item.IsDirectory && root.Equals(StudyVaultRoot, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var sub in _fileSystem.GetDirectoryContents(item.FullPath))
                    {
                        if (seen.Add(sub.FullPath))
                        {
                            collected.Add(sub);
                            if (collected.Count >= maxItems) return collected;
                        }
                    }
                }
            }
        }

        return collected;
    }

    private object SearchItemsPayload(string query, string? scopePath, bool includeSubfolders = true, IReadOnlyList<string>? excludedFolders = null)
    {
        var pinnedSet = new HashSet<string>(
            _database.GetPinnedFolders().Select(p => NormalizePath(p.Path)),
            StringComparer.OrdinalIgnoreCase);

        var excludedList = (excludedFolders ?? Array.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (string.IsNullOrWhiteSpace(query))
        {
            return ListItemsPayload(scopePath, "home", includeSubfolders, null, excludedList);
        }

        var matchedPaths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int depth = includeSubfolders ? 3 : 0;

        // 1. Search current scope directory first
        if (!string.IsNullOrWhiteSpace(scopePath) && Directory.Exists(scopePath))
        {
            SearchDirectoryShallow(scopePath, query, maxDepth: depth, matchedPaths, seen, maxResults: 200);
        }

        // 2. Search SQLite Spotlight FTS5 index
        foreach (var hit in _database.QuerySpotlightIndex(query, 80))
        {
            if (matchedPaths.Count >= 260) break;
            if ((File.Exists(hit.FullPath) || Directory.Exists(hit.FullPath)) && seen.Add(hit.FullPath))
            {
                matchedPaths.Add(hit.FullPath);
            }
        }

        // 3. Also search Study Vault, Downloads, Screenshots, Pictures if still under cap
        foreach (var root in new[] { StudyVaultRoot, ScreenshotsFolderPath, PicturesFolderPath, DownloadsFolderPath })
        {
            if (matchedPaths.Count >= 260) break;
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                SearchDirectoryShallow(root, query, maxDepth: 2, matchedPaths, seen, maxResults: 260);
            }
        }

        if (excludedList.Count > 0)
        {
            matchedPaths = matchedPaths.Where(p => !IsPathExcluded(p, excludedList)).ToList();
        }

        var items = _fileSystem.BuildFileItemsFromPaths(matchedPaths);
        return new
        {
            items = MapFileItems(items, pinnedSet)
        };
    }

    private static void SearchDirectoryShallow(
        string root,
        string query,
        int maxDepth,
        List<string> results,
        HashSet<string> seen,
        int maxResults,
        int depth = 0)
    {
        if (depth > maxDepth || results.Count >= maxResults) return;
        try
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System,
                ReturnSpecialDirectories = false
            };

            foreach (var entry in Directory.EnumerateFileSystemEntries(root, "*", opts))
            {
                if (results.Count >= maxResults) break;
                var name = Path.GetFileName(entry);
                if (name.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add(entry))
                {
                    results.Add(entry);
                }
                if (depth < maxDepth && Directory.Exists(entry))
                {
                    SearchDirectoryShallow(entry, query, maxDepth, results, seen, maxResults, depth + 1);
                }
            }
        }
        catch
        {
            // Ignore protected directories
        }
    }

    private List<object> MapFileItems(IReadOnlyList<FileItem> rawItems, HashSet<string> pinnedSet)
    {
        var tagsMap = _database.GetTagsMapForPaths(rawItems.Select(i => i.FullPath));
        var result = new List<object>(rawItems.Count);
        bool ultraFast = _settings.UltraFastMode;
        bool skipThumbs = ultraFast && _settings.UltraFastSkipThumbnails;
        int dimBudget = ultraFast ? 0 : 60;

        foreach (var item in rawItems)
        {
            string norm = NormalizePath(item.FullPath);
            bool isPinned = item.IsDirectory && pinnedSet.Contains(norm);
            tagsMap.TryGetValue(item.FullPath, out var tags);
            bool isStarred = tags?.Any(t => t.TagName.Equals("Starred", StringComparison.OrdinalIgnoreCase)) ?? false;
            bool isRevised = tags?.Any(t => t.TagName.Equals("Revised", StringComparison.OrdinalIgnoreCase)) ?? false;

            string? imgUrl = null;
            string? fullImgUrl = null;
            string? res = null;
            if (!item.IsDirectory)
            {
                long ver = item.LastModifiedLocal != default
                    ? item.LastModifiedLocal.ToUniversalTime().Ticks
                    : 0;
                string encoded = Uri.EscapeDataString(item.FullPath);
                if (item.Kind == FileEntryKind.Image)
                {
                    fullImgUrl = $"https://localimg.hydrogen/?path={encoded}&v={ver}";
                    if (!skipThumbs)
                    {
                        imgUrl = $"https://localimg.hydrogen/?path={encoded}&thumb=1&w=320&v={ver}";
                    }
                    if (dimBudget > 0)
                    {
                        dimBudget--;
                        var dims = FileSystemService.GetImageDimensions(item.FullPath);
                        if (dims.HasValue)
                        {
                            res = $"{dims.Value.Width}×{dims.Value.Height}";
                        }
                    }
                }
                else if (item.Kind == FileEntryKind.Pdf)
                {
                    if (!skipThumbs)
                    {
                        imgUrl = $"https://localimg.hydrogen/?path={encoded}&pdfpage=0&w=320&v={ver}";
                    }
                }
                else if (!skipThumbs &&
                         (item.Kind == FileEntryKind.Video ||
                          item.Extension.Equals(".docx", StringComparison.OrdinalIgnoreCase) ||
                          item.Extension.Equals(".doc", StringComparison.OrdinalIgnoreCase) ||
                          item.Extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                          item.Extension.Equals(".xls", StringComparison.OrdinalIgnoreCase) ||
                          item.Extension.Equals(".pptx", StringComparison.OrdinalIgnoreCase) ||
                          item.Extension.Equals(".ppt", StringComparison.OrdinalIgnoreCase)))
                {
                    imgUrl = $"https://localimg.hydrogen/?path={encoded}&shellthumb=1&w=256&v={ver}";
                }
            }

            string? icon = null;
            string? accent = null;
            if (item.IsDirectory)
            {
                (icon, accent) = InferFolderVisuals(item.Name, item.FullPath);
            }

            long modifiedMs = item.LastModifiedLocal != default
                ? new DateTimeOffset(item.LastModifiedLocal).ToUnixTimeMilliseconds()
                : 0;
            string parentDir = Path.GetDirectoryName(item.FullPath) ?? string.Empty;
            string sourceFolder = Path.GetFileName(parentDir);
            if (string.IsNullOrWhiteSpace(sourceFolder)) sourceFolder = parentDir;

            result.Add(new
            {
                id = item.FullPath,
                path = item.FullPath,
                parentId = parentDir,
                sourceFolder,
                name = item.Name,
                isFolder = item.IsDirectory,
                isDrive = item.IsDrive,
                type = item.IsDirectory ? "folder" : MapKind(item.Kind),
                ext = item.TypeBadge,
                size = item.SizeBytes,
                modified = modifiedMs,
                modifiedLabel = FormatRelativeDate(item.LastModifiedLocal),
                modifiedDateLabel = item.LastModifiedLocal != default ? item.LastModifiedLocal.ToString("d MMM yyyy") : string.Empty,
                pinned = isPinned,
                starred = isStarred,
                trashed = false,
                revised = isRevised,
                tags = tags?.Select(t => new { name = t.TagName, color = t.ColorHex }).ToList(),
                icon,
                accent,
                imgUrl,
                fullImgUrl,
                res
            });
        }

        return result;
    }

    private object CreateFolderPayload(string parentPath, string name)
    {
        if (!Directory.Exists(parentPath))
        {
            parentPath = StudyVaultRoot;
            Directory.CreateDirectory(parentPath);
        }

        string raw = string.IsNullOrWhiteSpace(name) ? "New folder" : name.Trim();
        if (!FileSystemService.IsSafeSingleName(raw, out var trimmed))
        {
            throw new ArgumentException("Folder name is invalid or contains disallowed path characters.");
        }

        var createdPath = _fileSystem.CreateNewFolder(parentPath, trimmed);
        return new
        {
            createdPath,
            name = Path.GetFileName(createdPath)
        };
    }

    private object BatchRenamePayload(List<(string Path, string NewName)> items)
    {
        var renamed = new List<object>();
        var errors = new List<string>();
        foreach (var (oldPath, newName) in items)
        {
            if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newName)) continue;
            try
            {
                var updated = _fileSystem.RenameItem(oldPath, newName);
                _database.UpdateTagAndNotePath(oldPath, updated);
                _database.UpdatePinnedFolderPath(oldPath, updated);
                _undoService.Record(new UndoableOperation(
                    Description: $"Rename {Path.GetFileName(oldPath)}",
                    CurrentPath: updated,
                    PreviousPath: oldPath));
                renamed.Add(new { oldPath, newPath = updated, name = Path.GetFileName(updated) });
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(oldPath)}: {ex.Message}");
            }
        }
        if (renamed.Count > 0) InvalidateUniversalPdfCache();
        return new { ok = errors.Count == 0, renamedCount = renamed.Count, renamed, errors, canUndo = _undoService.CanUndo };
    }

    private async Task<object> RunDuplicateScanAsync(List<string> folders)
    {
        CancelDuplicateScan();
        CancellationTokenSource cts;
        lock (_dupesLock)
        {
            cts = new CancellationTokenSource();
            _dupesCts = cts;
        }
        try
        {
            var result = await _duplicateFinder.ScanFoldersAsync(folders, null, cts.Token).ConfigureAwait(false);
            long reclaimable = result.DuplicateGroups.Sum(g => g.SizeBytes * Math.Max(0, g.Files.Count - 1));
            return new
            {
                ok = true,
                scannedFiles = result.ScannedFiles,
                reclaimableBytes = reclaimable,
                reclaimableDisplay = FileSystemService.FormatBytesCompact(reclaimable),
                groups = result.DuplicateGroups.Select(g => new
                {
                    hash = g.PartialHash,
                    sizeBytes = g.SizeBytes,
                    sizeDisplay = g.SizeDisplay,
                    wastedBytes = g.SizeBytes * Math.Max(0, g.Files.Count - 1),
                    wastedDisplay = FileSystemService.FormatBytesCompact(g.SizeBytes * Math.Max(0, g.Files.Count - 1)),
                    files = g.Files.Select(f => new
                    {
                        fullPath = f.FullPath,
                        name = f.Name,
                        directory = f.Directory,
                        sizeBytes = f.SizeBytes,
                        sizeDisplay = f.SizeDisplay,
                        lastModified = f.LastModified.ToString("d MMM yyyy")
                    }).ToList()
                }).ToList(),
                heavyFiles = result.HeavyFiles.Select(h => new
                {
                    fullPath = h.FullPath,
                    name = h.Name,
                    directory = h.Directory,
                    sizeBytes = h.SizeBytes,
                    sizeDisplay = h.SizeDisplay,
                    lastModified = h.LastModified.ToString("d MMM yyyy")
                }).ToList()
            };
        }
        catch (OperationCanceledException)
        {
            return new { ok = false, cancelled = true, message = "Duplicate scan cancelled." };
        }
        finally
        {
            lock (_dupesLock)
            {
                if (ReferenceEquals(_dupesCts, cts))
                {
                    _dupesCts = null;
                }
            }
            cts.Dispose();
        }
    }

    private object MoveItemsPayload(List<string> sourcePaths, string destDir)
    {
        if (!Directory.Exists(destDir))
        {
            throw new DirectoryNotFoundException($"Destination folder not found: {destDir}");
        }

        var moved = new List<object>();
        var errors = new List<string>();
        var normDest = NormalizePath(destDir);
        foreach (var src in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(src)) continue;
            var normSrc = NormalizePath(src);
            if (normSrc.Equals(normDest, StringComparison.OrdinalIgnoreCase)) continue;
            var currentParent = NormalizePath(Path.GetDirectoryName(normSrc) ?? string.Empty);
            if (currentParent.Equals(normDest, StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                var newPath = _fileSystem.MoveItemSafe(src, destDir);
                _database.UpdateTagAndNotePath(src, newPath);
                _database.UpdatePinnedFolderPath(src, newPath);
                _undoService.Record(new UndoableOperation(
                    Description: $"Move {Path.GetFileName(src)}",
                    CurrentPath: newPath,
                    PreviousPath: src));
                moved.Add(new { oldPath = src, newPath, name = Path.GetFileName(newPath) });
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(src)}: {ex.Message}");
            }
        }

        if (moved.Count > 0) InvalidateUniversalPdfCache();

        string destLabel = Path.GetFileName(normDest);
        if (string.IsNullOrWhiteSpace(destLabel)) destLabel = normDest;

        return new
        {
            ok = errors.Count == 0,
            movedCount = moved.Count,
            destFolder = destLabel,
            moved,
            errors,
            canUndo = _undoService.CanUndo,
            counts = GetSidebarCounts(),
            pinnedFolders = GetPinnedFoldersPayload()
        };
    }

    private object OpenInExplorerPayload(string? path)
    {
        string target = path ?? string.Empty;
        if (string.IsNullOrWhiteSpace(target) || target is "all" or "starred" or "trash" or "pdfs")
        {
            target = StudyVaultRoot;
        }
        else if (target == "photos")
        {
            target = Directory.Exists(PicturesFolderPath) ? PicturesFolderPath : ScreenshotsFolderPath;
        }
        else if (target == FileSystemVirtualPaths.ThisPC)
        {
            var myComp = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            myComp.ArgumentList.Add("shell:MyComputerFolder");
            Process.Start(myComp);
            return new { ok = true };
        }

        if (target.Contains('"') || target.Contains('\0'))
        {
            throw new ArgumentException("Invalid path.");
        }

        var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        if (File.Exists(target))
        {
            psi.ArgumentList.Add($"/select,{Path.GetFullPath(target)}");
        }
        else if (Directory.Exists(target))
        {
            psi.ArgumentList.Add(Path.GetFullPath(target));
        }
        else
        {
            psi.ArgumentList.Add(StudyVaultRoot);
        }
        Process.Start(psi);

        return new { ok = true, path = target };
    }

    private object RenamePayload(string path, string newName)
    {
        var updatedPath = _fileSystem.RenameItem(path, newName);
        _database.UpdateTagAndNotePath(path, updatedPath);
        _database.UpdatePinnedFolderPath(path, updatedPath);
        InvalidateUniversalPdfCache();
        _undoService.Record(new UndoableOperation(
            Description: $"Rename {Path.GetFileName(path)}",
            CurrentPath: updatedPath,
            PreviousPath: path));

        return new
        {
            oldPath = path,
            newPath = updatedPath,
            name = Path.GetFileName(updatedPath)
        };
    }

    private object DeletePayload(string path, bool permanent)
    {
        if (FileSystemService.IsProtectedSystemPath(path))
        {
            return new
            {
                ok = false,
                message = "Refused to delete a protected system or application path.",
                counts = GetSidebarCounts(),
                pinnedFolders = GetPinnedFoldersPayload()
            };
        }

        bool ok;
        bool isPermanent = permanent || IsRecycleBinPath(path);
        if (isPermanent)
        {
            ok = _fileSystem.DeletePermanently(path);
            if (ok)
            {
                _database.DeleteMetadataForPath(path);
                _database.RemovePinnedFolder(path);
            }
        }
        else
        {
            ok = _fileSystem.DeleteToRecycleBin(path);
            if (ok)
            {
                _database.RemovePinnedFolder(path);
            }
        }

        if (ok)
        {
            InvalidateUniversalPdfCache();
        }

        return new
        {
            ok,
            counts = GetSidebarCounts(),
            pinnedFolders = GetPinnedFoldersPayload()
        };
    }

    private async Task<object> ReadPreviewPayloadAsync(string path)
    {
        if (!File.Exists(path))
        {
            return new { kind = "text", content = "File not found on disk." };
        }

        var fi = new FileInfo(path);
        var ext = fi.Extension.ToLowerInvariant();
        string encoded = Uri.EscapeDataString(path);
        long ver = fi.LastWriteTime.Ticks;
        string sizeDisplay = FileSystemService.FormatBytes(fi.Length);
        string modifiedDisplay = fi.LastWriteTime.ToString("d MMM yyyy, HH:mm");

        if (ext == ".pdf")
        {
            int pageCount = 1;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var ras = fs.AsRandomAccessStream();
                var doc = await PdfDocument.LoadFromStreamAsync(ras);
                pageCount = Math.Max(1, (int)doc.PageCount);
            }
            catch { }

            var pdfText = await Task.Run(() => FileSystemService.ReadPdfPreview(path, maxPages: 4, maxChars: 8000)).ConfigureAwait(false);
            return new
            {
                kind = "pdf",
                pageCount,
                pageBaseUrl = $"https://localimg.hydrogen/?path={encoded}&w=1050&v={ver}",
                sizeDisplay,
                modifiedDisplay,
                content = string.IsNullOrWhiteSpace(pdfText)
                    ? "PDF document (no embedded selectable text on first pages)."
                    : pdfText
            };
        }

        var fileKind = FileSystemService.ClassifyFile(ext);
        if (fileKind == FileEntryKind.Video)
        {
            return new
            {
                kind = "video",
                mediaUrl = $"https://localimg.hydrogen/?path={encoded}&v={ver}",
                thumbUrl = $"https://localimg.hydrogen/?path={encoded}&shellthumb=1&w=256&v={ver}",
                sizeDisplay,
                modifiedDisplay
            };
        }

        if (fileKind == FileEntryKind.Audio)
        {
            return new
            {
                kind = "audio",
                mediaUrl = $"https://localimg.hydrogen/?path={encoded}&v={ver}",
                sizeDisplay,
                modifiedDisplay
            };
        }

        if (ext == ".zip")
        {
            var entries = new List<object>();
            try
            {
                using var zip = ZipFile.OpenRead(path);
                foreach (var entry in zip.Entries.Take(150))
                {
                    entries.Add(new
                    {
                        name = entry.FullName,
                        sizeDisplay = FileSystemService.FormatBytes(entry.Length),
                        isDir = string.IsNullOrEmpty(entry.Name)
                    });
                }
            }
            catch { }

            return new
            {
                kind = "archive",
                entries,
                sizeDisplay,
                modifiedDisplay,
                content = $"ZIP Archive ({entries.Count} items shown)"
            };
        }

        bool isPlainTextDoc = ext is ".txt" or ".md" or ".csv" or ".rtf" or ".log" or ".ini" or ".cfg" or ".yml" or ".yaml";
        if (fileKind == FileEntryKind.Code || isPlainTextDoc)
        {
            var text = await Task.Run(() => _fileSystem.ReadTextPreview(path, maxBytes: 131072)).ConfigureAwait(false);
            return new
            {
                kind = "text",
                sizeDisplay,
                modifiedDisplay,
                content = text
            };
        }

        return new
        {
            kind = "file",
            thumbUrl = $"https://localimg.hydrogen/?path={encoded}&shellthumb=1&w=256&v={ver}",
            sizeDisplay,
            modifiedDisplay,
            content = $"File: {fi.Name}\nPath: {fi.FullName}\nSize: {sizeDisplay}\nModified: {modifiedDisplay}\n\nClick 'Open in Default App' to launch this file."
        };
    }

    private async Task<object> OpenExternalAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new { ok = false, message = "File not found." };
        }
        string full = Path.GetFullPath(path);
        string ext = Path.GetExtension(full);
        if (DangerousExtensions.Contains(ext))
        {
            return new { ok = false, message = $"Blocked launching executable/script type '{ext}' from inside Hydrogen for safety. Use 'Show in Explorer' instead." };
        }

        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var (ok, msg) = await IpcBridgeService.OpenInUraniumDocsAsync(new[] { full }).ConfigureAwait(false);
            if (ok)
            {
                return new { ok = true, message = msg };
            }
        }

        _fileSystem.OpenWithDefaultApp(full);
        return new { ok = true, message = $"Opened {Path.GetFileName(full)}" };
    }

    private object SaveUploadPayload(string destDir, string fileName, string base64)
    {
        if (base64.Length > MaxUploadBase64Chars)
        {
            throw new InvalidOperationException("Uploaded file exceeds the 25 MB safety limit.");
        }
        if (FileSystemService.IsProtectedSystemPath(destDir))
        {
            throw new UnauthorizedAccessException("Cannot upload files into a protected system folder.");
        }
        if (!Directory.Exists(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        var cleanName = Path.GetFileName(fileName);
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            cleanName = cleanName.Replace(c, '_');
        }
        if (!FileSystemService.IsSafeSingleName(cleanName, out cleanName))
        {
            cleanName = "uploaded_file.bin";
        }
        string ext = Path.GetExtension(cleanName);
        if (DangerousExtensions.Contains(ext))
        {
            throw new UnauthorizedAccessException($"Uploading '{ext}' files is blocked for safety.");
        }

        var targetPath = FileSystemService.GetCollisionSafePath(destDir, cleanName);
        byte[] bytes = string.IsNullOrEmpty(base64) ? Array.Empty<byte>() : Convert.FromBase64String(base64);
        File.WriteAllBytes(targetPath, bytes);
        if (targetPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            InvalidateUniversalPdfCache();
        }

        return new
        {
            path = targetPath,
            name = Path.GetFileName(targetPath),
            destFolder = Path.GetFileName(NormalizePath(destDir)) is { Length: > 0 } leaf ? leaf : destDir
        };
    }

    private async Task<object> SaveAsPhotoAsync(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return new { ok = false, message = "Source image not found." };
        }
        string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (!AllowedImageSaveExtensions.Contains(ext))
        {
            return new { ok = false, message = "Only supported image files can be exported with Save As." };
        }

        string? pickedDest = await RunOnUiThreadAsync(async () =>
        {
            var picker = new FileSavePicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
            picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
            picker.SuggestedFileName = Path.GetFileNameWithoutExtension(sourcePath);
            picker.FileTypeChoices.Add("Image", new List<string> { ext });

            var file = await picker.PickSaveFileAsync();
            return file?.Path;
        }).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(pickedDest))
        {
            return new { ok = false, cancelled = true };
        }

        await Task.Run(() => File.Copy(sourcePath, pickedDest, overwrite: true)).ConfigureAwait(false);
        return new { ok = true, savedPath = pickedDest };
    }

    private object PinFolderPayload(string path, string? name)
    {
        if (!Directory.Exists(path))
        {
            return new { ok = false, message = "Folder does not exist on disk." };
        }

        var allDbPins = _database.GetPinnedFolders();
        string norm = NormalizePath(path);
        if (allDbPins.Count >= MaxPinnedFolders &&
            !allDbPins.Any(p => NormalizePath(p.Path).Equals(norm, StringComparison.OrdinalIgnoreCase)))
        {
            return new
            {
                ok = false,
                limitReached = true,
                message = $"Quick Access limit reached ({allDbPins.Count}/{MaxPinnedFolders}). Unpin a folder first (some may be on disconnected drives).",
                pinned = GetPinnedFoldersPayload()
            };
        }

        var display = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(norm) : name;
        if (string.IsNullOrWhiteSpace(display)) display = path;
        _database.AddPinnedFolder(display, path);

        return new
        {
            ok = true,
            pinned = GetPinnedFoldersPayload()
        };
    }

    private List<object> GetPinCandidatesPayload(string? currentPath)
    {
        var pinnedSet = new HashSet<string>(
            _database.GetPinnedFolders().Select(p => NormalizePath(p.Path)),
            StringComparer.OrdinalIgnoreCase);

        var candidates = new List<(string Name, string Path)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string p)
        {
            if (string.IsNullOrWhiteSpace(p) || !Directory.Exists(p)) return;
            var norm = NormalizePath(p);
            if (pinnedSet.Contains(norm) || !seen.Add(norm)) return;
            var name = Path.GetFileName(norm);
            if (string.IsNullOrWhiteSpace(name)) name = norm;
            candidates.Add((name, p));
        }

        if (!string.IsNullOrWhiteSpace(currentPath) && Directory.Exists(currentPath))
        {
            TryAdd(currentPath);
            try
            {
                foreach (var d in Directory.EnumerateDirectories(currentPath).Take(20)) TryAdd(d);
            }
            catch { }
        }

        if (Directory.Exists(StudyVaultRoot))
        {
            try
            {
                foreach (var d in Directory.EnumerateDirectories(StudyVaultRoot).Take(20)) TryAdd(d);
            }
            catch { }
        }

        TryAdd(DownloadsFolderPath);
        TryAdd(PicturesFolderPath);
        TryAdd(ScreenshotsFolderPath);
        TryAdd(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        TryAdd(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));

        return candidates.Select(c =>
        {
            var (icon, accent) = InferFolderVisuals(c.Name, c.Path);
            return (object)new { name = c.Name, path = c.Path, icon, accent };
        }).ToList();
    }

    private object GetWatcherStatePayload()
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
        var history = _database.GetAutoWatchHistory(50).Select(FormatHistoryEntry).ToList();
        var destinations = GetWatcherDestinationOptions();
        var engine = _autoWatch.GetEngineStatus();

        return new
        {
            active = _settings.AutoWatchEnabled,
            standaloneInstalled = IpcBridgeService.IsAutoWatcherInstalled(),
            standaloneRunning = IpcBridgeService.IsAutoWatcherRunning(),
            sources,
            rules,
            history,
            destinations,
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
                }).ToList()
            }
        };
    }

    private List<object> GetWatcherDestinationOptions()
    {
        var list = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddOpt(string path, string? label = null)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            var norm = NormalizePath(path);
            if (!seen.Add(norm)) return;
            var name = label ?? Path.GetFileName(norm);
            if (string.IsNullOrWhiteSpace(name)) name = norm;
            list.Add(new { name, path });
        }

        if (Directory.Exists(StudyVaultRoot))
        {
            try
            {
                foreach (var d in Directory.EnumerateDirectories(StudyVaultRoot).Take(20)) AddOpt(d);
            }
            catch { }
        }
        foreach (var ss in _fileSystem.GetAllScreenshotsRoots()) AddOpt(ss, "Screenshots");
        AddOpt(PicturesFolderPath, "Pictures");
        AddOpt(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Documents");
        AddOpt(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Desktop");
        foreach (var p in _database.GetPinnedFolders()) AddOpt(p.Path, p.DisplayName);
        return list;
    }

    private async Task<object> PickWatcherSourceFolderAsync(long replaceId, bool includeSubdirs = false)
    {
        var picked = await PickFolderOnUiThreadAsync(PickerLocationId.ComputerFolder).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(picked))
        {
            return new { ok = false, cancelled = true };
        }

        if (replaceId > 0)
        {
            _database.RemoveAutoWatchSource(replaceId);
        }

        _database.AddAutoWatchSource(picked, includeSubdirs);
        _autoWatch.ReloadWatchers();

        return new
        {
            ok = true,
            folderPath = picked,
            watcher = GetWatcherStatePayload()
        };
    }

    private object AddWatcherSourcePathPayload(string? folderPath, bool includeSubdirs)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return new { ok = false, error = "Folder or drive path does not exist." };
        }

        var added = _database.AddAutoWatchSource(folderPath, includeSubdirs);
        _autoWatch.ReloadWatchers();
        return new
        {
            ok = added is not null,
            folderPath = added?.FolderPath ?? folderPath,
            watcher = GetWatcherStatePayload()
        };
    }

    private async Task<object> PickAnyFolderAsync()
    {
        var picked = await PickFolderOnUiThreadAsync(PickerLocationId.ComputerFolder).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(picked))
        {
            return new { ok = false, cancelled = true };
        }
        var norm = NormalizePath(picked);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(norm));
        if (string.IsNullOrWhiteSpace(name)) name = norm;
        var (icon, accent) = InferFolderVisuals(name, norm);
        return new { ok = true, path = norm, name, icon, accent };
    }

    private async Task<object> PickWatcherDestFolderAsync()
    {
        var picked = await PickFolderOnUiThreadAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(picked))
        {
            return new { ok = false, cancelled = true };
        }
        var name = Path.GetFileName(NormalizePath(picked));
        if (string.IsNullOrWhiteSpace(name)) name = picked;
        return new { ok = true, path = picked, name };
    }

    private Task<string?> PickFolderOnUiThreadAsync(PickerLocationId startLocation = PickerLocationId.Downloads)
    {
        return RunOnUiThreadAsync(async () =>
        {
            var picker = new FolderPicker();
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
            picker.SuggestedStartLocation = startLocation;
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        });
    }

    private object SimulateRealDownloadPayload(string? requestedSourcePath = null)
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

            // Prefer non-C:\-root enabled sources first (C:\ root often requires elevation for direct file writes)
            targetFolder = enabledSources
                .OrderBy(s => string.Equals(Path.GetPathRoot(Environment.SystemDirectory), s.FolderPath, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .Select(s => s.FolderPath)
                .FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(targetFolder))
        {
            Directory.CreateDirectory(DownloadsFolderPath);
            targetFolder = DownloadsFolderPath;
        }

        (string FileName, string Content)[] samples =
        {
            ("HC_Verma_Optics_Sample.txt", "Wave optics interference and diffraction notes for Physics."),
            ("Organic_Chemistry_GOC_Summary.txt", "Carbocation stability order and hyperconjugation chemistry notes."),
            ("Calculus_Definite_Integration_Set.txt", "Mathematics definite integration King property practice problems."),
            ("Hydrogen_Sample_Screenshot.png", "")
        };

        var pick = samples[(Interlocked.Increment(ref _simCounter) - 1) % samples.Length];
        string target = FileSystemService.GetCollisionSafePath(targetFolder, pick.Item1);

        try
        {
            WriteSampleFile(target, pick.Item1, pick.Item2);
        }
        catch (UnauthorizedAccessException)
        {
            Directory.CreateDirectory(DownloadsFolderPath);
            targetFolder = DownloadsFolderPath;
            target = FileSystemService.GetCollisionSafePath(targetFolder, pick.Item1);
            WriteSampleFile(target, pick.Item1, pick.Item2);
        }

        lock (_settingsLock)
        {
            if (!_settings.AutoWatchEnabled)
            {
                _settings.AutoWatchEnabled = true;
                _autoWatch.SetEnabled(true);
                _database.SaveSettings(_settings);
            }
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

    private static List<object> BuildBreadcrumbs(string path)
    {
        var list = new List<object>();
        if (string.IsNullOrWhiteSpace(path) ||
            path is "all" or "starred" or "trash" or "photos" or "pdfs" or "thispc" ||
            string.Equals(path, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase))
        {
            return list;
        }

        if (path.Length == 2 && path[1] == ':') path += "\\";
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root))
        {
            list.Add(new { label = root.TrimEnd('\\'), path = root });
            var rem = path[root.Length..].Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(rem))
            {
                var cur = root;
                foreach (var seg in rem.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    cur = Path.Combine(cur, seg);
                    list.Add(new { label = seg, path = cur });
                }
            }
        }
        return list;
    }

    private static string MapKind(FileEntryKind kind) => kind switch
    {
        FileEntryKind.Folder => "folder",
        FileEntryKind.Image => "media",
        FileEntryKind.Pdf => "pdf",
        FileEntryKind.Code => "code",
        _ => "file"
    };

    private static (string Icon, string Accent) InferFolderVisuals(string name, string path)
    {
        string lower = (name + " " + path).ToLowerInvariant();
        if (lower.Contains("physics")) return ("atom", "text-blue-400 bg-blue-500/20");
        if (lower.Contains("chem")) return ("flask-conical", "text-emerald-400 bg-emerald-500/20");
        if (lower.Contains("math")) return ("sigma", "text-purple-400 bg-purple-500/20");
        if (lower.Contains("pyq") || lower.Contains("mock") || lower.Contains("exam") || lower.Contains("jee") || lower.Contains("neet")) return ("trophy", "text-amber-400 bg-amber-500/20");
        if (lower.Contains("book") || lower.Contains("ncert") || lower.Contains("module")) return ("book-open", "text-indigo-400 bg-indigo-500/20");
        if (lower.Contains("pdf") || lower.Contains("paper") || lower.Contains("sheet")) return ("file-text", "text-rose-400 bg-rose-500/20");
        if (lower.Contains("video") || lower.Contains("lecture") || lower.Contains("class")) return ("clapperboard", "text-pink-400 bg-pink-500/20");
        if (lower.Contains("code") || lower.Contains("dev") || lower.Contains("project") || lower.Contains("src")) return ("code-2", "text-cyan-400 bg-cyan-500/20");
        if (lower.Contains("screenshot") || lower.Contains("picture") || lower.Contains("photo")) return ("images", "text-cyan-400 bg-cyan-500/20");
        if (lower.Contains("formula") || lower.Contains("note")) return ("zap", "text-pink-400 bg-pink-500/20");
        if (lower.Contains("download")) return ("download", "text-sky-400 bg-sky-500/20");
        if (lower.Contains("hydrogen")) return ("sparkles", "text-cyan-400 bg-cyan-500/20");
        return ("folder", "text-blue-400 bg-blue-500/20");
    }

    private static string FormatRelativeDate(DateTime local)
    {
        if (local == default) return string.Empty;
        var today = DateTime.Today;
        var d = local.Date;
        if (d == today) return "Today";
        if (d == today.AddDays(-1)) return "Yesterday";
        int diff = (today - d).Days;
        if (diff > 1 && diff <= 6) return $"{diff}d ago";
        return local.ToString("MMM d");
    }

    private static string NormalizePath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var trimmed = Path.TrimEndingDirectorySeparator(full);
            return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + Path.DirectorySeparatorChar : trimmed;
        }
        catch
        {
            return path;
        }
    }

    private void RunOnUiThread(Action action)
    {
        if (_window.DispatcherQueue.HasThreadAccess)
        {
            action();
        }
        else
        {
            _window.DispatcherQueue.TryEnqueue(() => action());
        }
    }

    private Task<T> RunOnUiThreadAsync<T>(Func<T> func)
    {
        if (_window.DispatcherQueue.HasThreadAccess)
        {
            return Task.FromResult(func());
        }

        var tcs = new TaskCompletionSource<T>();
        if (!_window.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetCanceled();
        }
        return tcs.Task;
    }

    private Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> func)
    {
        var tcs = new TaskCompletionSource<T>();
        if (!_window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                tcs.TrySetResult(await func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetCanceled();
        }
        return tcs.Task;
    }

    private static List<long> GetLongArray(JsonElement el, string prop)
    {
        var list = new List<long>();
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in v.EnumerateArray())
            {
                if (item.TryGetInt64(out var n)) list.Add(n);
            }
        }
        return list;
    }

    private static List<string> GetStringArray(JsonElement el, string prop)
    {
        var list = new List<string>();
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in v.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                }
            }
        }
        return list;
    }

    private static string? GetString(JsonElement el, string prop)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String)
        {
            return v.GetString();
        }
        return null;
    }

    private static bool? GetBool(JsonElement el, string prop)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return null;
    }

    private static int? GetInt(JsonElement el, string prop)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var n))
        {
            return n;
        }
        return null;
    }

    private static long? GetLong(JsonElement el, string prop)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt64(out var n))
        {
            return n;
        }
        return null;
    }

    private static string SerializeResponse(string? id, bool ok, object? result, string? error)
    {
        return JsonSerializer.Serialize(new
        {
            id,
            ok,
            result,
            error
        }, JsonOptions);
    }

    private sealed class RpcRequest
    {
        public string? Id { get; set; }
        public string? Method { get; set; }
        public JsonElement Params { get; set; }
    }
}
