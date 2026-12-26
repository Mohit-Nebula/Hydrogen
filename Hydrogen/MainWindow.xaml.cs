using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Hydrogen.Core.Data;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Hydrogen.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Data.Pdf;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace Hydrogen;

public sealed partial class MainWindow : Window
{
    private const string LocalAppOrigin = "https://hydrogen.local/";
    private const string LocalImgHost = "localimg.hydrogen";

    private static readonly HashSet<string> AllowedLocalMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".svg", ".ico", ".tif", ".tiff", ".avif",
        ".pdf",
        ".mp4", ".m4v", ".webm", ".mov", ".mkv", ".avi", ".wmv",
        ".mp3", ".wav", ".ogg", ".m4a", ".aac", ".flac"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly DatabaseService _database;
    private readonly FileSystemService _fileSystem;
    private readonly ShellThumbnailService _thumbnails;
    private readonly RamGovernorService _ramGovernor;
    private readonly UndoService _undoService;
    private readonly AutoWatchService _autoWatch;
    private readonly SpotlightSearchService _spotlight;
    private readonly DuplicateFinderService _duplicateFinder;
    private readonly PdfContentIndexService _pdfIndex;
    private readonly AppSettings _settings;
    private readonly string? _initialFolderPath;
    private readonly WebHostBridge _bridge;
    private readonly DebouncedWatcherService _activeFolderWatcher = new(debounceMs: 350);
    private readonly SemaphoreSlim _thumbSemaphore = new(2, 2);
    private readonly object _spotlightDebounceLock = new();
    private Timer? _spotlightDebounceTimer;
    private readonly object _themeDebounceLock = new();
    private Timer? _themeDebounceTimer;
    private UISettings? _uiSettings;
    private uint _webViewBrowserPid;
    private string? _pendingRevealFolder;
    private string _activeUiPhase;
    private bool? _lastPushedMaximized;
    private bool? _lastPushedFullscreen;

    private volatile bool _webReady;
    private volatile bool _disposed;
    private volatile bool _isMinimized;
    private int _disposedFlag;
    private bool _wasMaximizedBeforeFullscreen = true;

    public MainWindow(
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
        string? initialFolderPath = null)
    {
        _database = database;
        _fileSystem = fileSystem;
        _thumbnails = thumbnails;
        _ramGovernor = ramGovernor;
        _undoService = undoService;
        _autoWatch = autoWatch;
        _spotlight = spotlight;
        _duplicateFinder = duplicateFinder;
        _pdfIndex = pdfIndex;
        _settings = settings.Clone();
        _activeUiPhase = string.Equals(_settings.UiPhase, "v2-classic", StringComparison.OrdinalIgnoreCase)
            ? "v2-classic"
            : "v3";
        _initialFolderPath = initialFolderPath;
        _pendingRevealFolder = !string.IsNullOrWhiteSpace(initialFolderPath) && Directory.Exists(initialFolderPath)
            ? Path.GetFullPath(initialFolderPath)
            : null;

        InitializeComponent();

        _bridge = new WebHostBridge(
            this,
            _database,
            _fileSystem,
            _thumbnails,
            _ramGovernor,
            _undoService,
            _autoWatch,
            _spotlight,
            _duplicateFinder,
            _pdfIndex,
            _settings,
            PostJsonEvent);

        ConfigureFramelessWindow();
        HookEvents();

        _ = InitializeWebViewAsync();
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000).ConfigureAwait(false);
            if (_disposed || _settings.UltraFastMode) return;
            await _spotlight.RebuildIndexAsync().ConfigureAwait(false);
        });
    }

    internal string ActiveUiPhase => _activeUiPhase;

    internal void WatchActiveFolder(string? folderPath)
    {
        if (_disposed) return;
        _activeFolderWatcher.Watch(folderPath);
    }

    internal void EnsureV2BackupsOnce()
    {
        try
        {
            string dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Hydrogen");
            string dbBak = Path.Combine(dataDir, "hydrogen.db.v2.bak");
            if (!File.Exists(dbBak))
            {
                _database.BackupDatabaseTo(dbBak);
            }
            string? v2State = _database.GetSetting("WebUiState");
            if (!string.IsNullOrWhiteSpace(v2State) && string.IsNullOrWhiteSpace(_database.GetSetting("WebUiState_v2_backup")))
            {
                _database.SaveSetting("WebUiState_v2_backup", v2State);
            }
        }
        catch (Exception ex)
        {
            App.LogError("EnsureV2BackupsOnce", ex);
        }
    }

    internal Task SwitchUiPhaseAsync(string phase)
    {
        string normalized = string.Equals(phase, "v2-classic", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(phase, "v2", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(phase, "classic", StringComparison.OrdinalIgnoreCase)
            ? "v2-classic"
            : "v3";

        if (normalized == "v3")
        {
            EnsureV2BackupsOnce();
        }

        _activeUiPhase = normalized;
        _settings.UiPhase = normalized;
        if (normalized == "v3")
        {
            _settings.BetaInitialized = true;
        }
        _database.SaveSettings(_settings);

        var tcs = new TaskCompletionSource<bool>();
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (!_disposed && ExplorerWebView?.CoreWebView2 is { } core)
                {
                    _webReady = false;
                    core.Navigate(GetPhasePageUri(normalized));
                }
            }
            catch (Exception ex)
            {
                App.LogError("SwitchUiPhaseAsync", ex);
            }
            finally
            {
                tcs.TrySetResult(true);
            }
        }))
        {
            tcs.TrySetResult(false);
        }

        return tcs.Task;
    }

    private string GetPhasePageUri(string phase)
    {
        if (!string.Equals(phase, "v2-classic", StringComparison.OrdinalIgnoreCase))
        {
            string v3Path = Path.Combine(AppContext.BaseDirectory, "Web", "hydrogen-v3.html");
            if (File.Exists(v3Path))
            {
                return $"{LocalAppOrigin}hydrogen-v3.html";
            }
        }
        return $"{LocalAppOrigin}hydrogen.html";
    }

    internal object GetWindowsThemeInfo()
    {
        bool isDark = true;
        string accentHex = "#4cc2ff";
        string accentHoverHex = "#70d0ff";
        string accentLightHex = "#0067c0";
        string accentLightHoverHex = "#1876cc";
        try
        {
            var ui = _uiSettings ?? new UISettings();
            var bg = ui.GetColorValue(UIColorType.Background);
            double luma = (0.299 * bg.R) + (0.587 * bg.G) + (0.114 * bg.B);
            isDark = luma < 128.0;

            var acc = ui.GetColorValue(UIColorType.Accent);
            var accLight2 = ui.GetColorValue(UIColorType.AccentLight2);
            var accDark1 = ui.GetColorValue(UIColorType.AccentDark1);

            accentHex = $"#{accLight2.R:x2}{accLight2.G:x2}{accLight2.B:x2}";
            var accLight1 = ui.GetColorValue(UIColorType.AccentLight1);
            accentHoverHex = $"#{accLight1.R:x2}{accLight1.G:x2}{accLight1.B:x2}";
            accentLightHex = $"#{acc.R:x2}{acc.G:x2}{acc.B:x2}";
            accentLightHoverHex = $"#{accDark1.R:x2}{accDark1.G:x2}{accDark1.B:x2}";
        }
        catch
        {
            // Fallback to default Windows 11 colors
        }

        return new
        {
            isDark,
            accentHex,
            accentHoverHex,
            accentLightHex,
            accentLightHoverHex
        };
    }

    internal void SetHostSurfaceTheme(string? bgHex, bool isLight)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            try
            {
                if (!TryParseHexColor(bgHex, out var color))
                {
                    color = isLight
                        ? Windows.UI.Color.FromArgb(255, 243, 243, 243)
                        : Windows.UI.Color.FromArgb(255, 32, 32, 32);
                }
                if (RootGrid is not null)
                {
                    RootGrid.Background = new SolidColorBrush(color);
                }
                if (ExplorerWebView is not null)
                {
                    ExplorerWebView.DefaultBackgroundColor = color;
                }
                if (RootGrid is not null)
                {
                    RootGrid.RequestedTheme = isLight ? ElementTheme.Light : ElementTheme.Dark;
                }
            }
            catch
            {
                // Ignore if window shutting down
            }
        });
    }

    private static bool TryParseHexColor(string? hex, out Windows.UI.Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s[..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            color = Windows.UI.Color.FromArgb(255, r, g, b);
            return true;
        }
        return false;
    }

    private string ReadSavedStartupWindowMode()
    {
        try
        {
            string? json = _database.GetSetting("WebUiState_v3")
                ?? _database.GetSetting("WebUiState_v3beta")
                ?? _database.GetSetting("WebUiState");
            if (!string.IsNullOrWhiteSpace(json))
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("startupWindowMode", out var modeProp) &&
                    modeProp.ValueKind == JsonValueKind.String)
                {
                    string? mode = modeProp.GetString();
                    if (!string.IsNullOrWhiteSpace(mode))
                    {
                        return mode.Trim().ToLowerInvariant();
                    }
                }
            }
        }
        catch
        {
            // Default to maximized
        }
        return "maximized";
    }

    private void ConfigureFramelessWindow()
    {
        try
        {
            string startupMode = ReadSavedStartupWindowMode();
            AppWindow.Resize(new SizeInt32(1320, 840));
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Hydrogen.ico");
            if (File.Exists(icoPath))
            {
                AppWindow.SetIcon(icoPath);
            }

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                presenter.PreferredMinimumWidth = 820;
                presenter.PreferredMinimumHeight = 540;
                if (startupMode == "maximized")
                {
                    _wasMaximizedBeforeFullscreen = true;
                    presenter.Maximize();
                }
                else if (startupMode == "windowed")
                {
                    _wasMaximizedBeforeFullscreen = false;
                }
            }

            if (startupMode == "fullscreen")
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            }

            AppWindow.Changed += OnAppWindowChanged;
        }
        catch
        {
            // Ignore on older shells
        }
    }

    private void HookEvents()
    {
        _ramGovernor.MemoryUpdated += OnMemoryUpdated;
        _autoWatch.FileOrganized += OnAutoWatchFileOrganized;
        _activeFolderWatcher.FolderChanged += OnActiveFolderChanged;
        try
        {
            _uiSettings = new UISettings();
            _uiSettings.ColorValuesChanged += OnWindowsColorValuesChanged;
        }
        catch
        {
            // Older shells may not support UISettings change notifications
        }
        Closed += OnWindowClosed;
    }

    private void OnWindowsColorValuesChanged(UISettings sender, object args)
    {
        if (_disposed || !_webReady) return;
        lock (_themeDebounceLock)
        {
            _themeDebounceTimer ??= new Timer(_ =>
            {
                if (_disposed || !_webReady) return;
                PostEvent("windowsThemeChanged", GetWindowsThemeInfo());
            }, null, Timeout.Infinite, Timeout.Infinite);
            _themeDebounceTimer.Change(180, Timeout.Infinite);
        }
    }

    private void OnActiveFolderChanged(object? sender, string folderPath)
    {
        if (_disposed || !_webReady || _isMinimized) return;
        PostEvent("folderChanged", new { path = folderPath });
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Hydrogen",
                "WebView2Profile");
            Directory.CreateDirectory(userDataDir);

            var envOptions = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--js-flags=--max-old-space-size=96 --renderer-process-limit=1 " +
                    "--disk-cache-size=16777216 --media-cache-size=16777216 " +
                    "--disable-features=msSmartScreenProtection,Translate,OptimizationHints,MediaRouter " +
                    "--disable-background-networking --disable-component-update --no-pings " +
                    "--disable-default-apps --disable-extensions --disable-sync --disable-translate"
            };
            var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, userDataDir, envOptions);
            if (_disposed) return;

            await ExplorerWebView.EnsureCoreWebView2Async(env);
            if (_disposed) return;

            var core = ExplorerWebView.CoreWebView2;
            _webViewBrowserPid = core.BrowserProcessId;
            _ramGovernor.SetExtraFootprintProvider(GetWebViewFootprintBytes);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = true;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
#if !DEBUG
            core.Settings.AreDevToolsEnabled = false;
#endif

            string webDir = Path.Combine(AppContext.BaseDirectory, "Web");
            core.SetVirtualHostNameToFolderMapping(
                "hydrogen.local",
                webDir,
                CoreWebView2HostResourceAccessKind.DenyCors);

            core.AddWebResourceRequestedFilter("https://localimg.hydrogen/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnLocalImageRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += OnNavigationCompleted;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.PermissionRequested += OnPermissionRequested;
            core.DownloadStarting += OnDownloadStarting;
            core.ProcessFailed += OnWebViewProcessFailed;

            if (_activeUiPhase != "v2-classic")
            {
                EnsureV2BackupsOnce();
            }

            core.Navigate(GetPhasePageUri(_activeUiPhase));
        }
        catch (Exception ex)
        {
            App.LogError("InitializeWebViewAsync", ex);
            ShowNativeErrorFallback($"WebView2 could not initialize: {ex.Message}");
        }
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Uri)) return;
        if (args.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return;
        if (args.Uri.StartsWith(LocalAppOrigin, StringComparison.OrdinalIgnoreCase)) return;

        // Hard lock: keep privileged WebView2 strictly on https://hydrogen.local/
        args.Cancel = true;
    }

    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
    }

    private void OnPermissionRequested(CoreWebView2 sender, CoreWebView2PermissionRequestedEventArgs args)
    {
        args.State = CoreWebView2PermissionState.Deny;
    }

    private void OnDownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args)
    {
        args.Cancel = true;
        args.Handled = true;
    }

    private void OnWebViewProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        App.LogError("WebView2ProcessFailed", new Exception($"{args.ProcessFailedKind} (reason: {args.Reason})"));
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                ShowNativeErrorFallback("The Hydrogen UI renderer crashed or stopped responding. You can reload or revert to v2 Classic.");
            }
        });
    }

    private void ShowNativeErrorFallback(string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            try
            {
                var panel = new StackPanel
                {
                    Spacing = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    MaxWidth = 520,
                    Padding = new Thickness(32)
                };
                panel.Children.Add(new TextBlock
                {
                    Text = "Hydrogen UI Recovery",
                    FontSize = 22,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = new SolidColorBrush(Colors.White)
                });
                panel.Children.Add(new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(220, 203, 213, 225))
                });
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                var retryBtn = new Button { Content = "Retry" };
                retryBtn.Click += (_, _) =>
                {
                    Content = ExplorerWebView;
                    try { ExplorerWebView.CoreWebView2?.Navigate(GetPhasePageUri(_activeUiPhase)); }
                    catch { _ = InitializeWebViewAsync(); }
                };
                var v2Btn = new Button { Content = "Switch to v2 Classic" };
                v2Btn.Click += async (_, _) =>
                {
                    Content = ExplorerWebView;
                    await SwitchUiPhaseAsync("v2-classic");
                };
                buttons.Children.Add(retryBtn);
                buttons.Children.Add(v2Btn);
                panel.Children.Add(buttons);

                Content = new Grid
                {
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 6, 11, 24)),
                    Children = { panel }
                };
            }
            catch
            {
                // Best effort fallback
            }
        });
    }

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess)
        {
            App.LogError("NavigationCompleted", new Exception($"Navigation failed: {args.WebErrorStatus}"));
            return;
        }

        _webReady = true;
        _lastPushedMaximized = null;
        _lastPushedFullscreen = null;
        PushWindowState();
        PostEvent("windowsThemeChanged", GetWindowsThemeInfo());
        PostEvent("ramUpdate", _bridge.FormatMemoryStats(_ramGovernor.GetMemoryStats()));

        if (!string.IsNullOrWhiteSpace(_pendingRevealFolder) && Directory.Exists(_pendingRevealFolder))
        {
            string folder = _pendingRevealFolder;
            _pendingRevealFolder = null;
            PostEvent("revealFolder", new { path = folder });
        }
    }

    private async void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            // Origin verification: only https://hydrogen.local/ may call privileged host RPCs
            if (string.IsNullOrWhiteSpace(args.Source) ||
                !args.Source.StartsWith(LocalAppOrigin, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _ramGovernor.NotifyUserActivity();
            string raw = args.WebMessageAsJson;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            if (raw.StartsWith('"'))
            {
                try
                {
                    raw = JsonSerializer.Deserialize<string>(raw) ?? raw;
                }
                catch
                {
                    // Use raw as-is
                }
            }

            string responseJson = await _bridge.HandleMessageAsync(raw).ConfigureAwait(false);
            PostJsonEvent(responseJson);
        }
        catch (Exception ex)
        {
            App.LogError("OnWebMessageReceived", ex);
        }
    }

    internal void SetWasMaximizedBeforeFullscreen(bool maximized)
    {
        _wasMaximizedBeforeFullscreen = maximized;
    }

    internal (bool isFullscreen, bool isMaximized) ToggleFullscreen()
    {
        try
        {
            bool currentlyFull = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
            if (currentlyFull)
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                if (AppWindow.Presenter is OverlappedPresenter p)
                {
                    p.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                    if (_wasMaximizedBeforeFullscreen)
                    {
                        p.Maximize();
                    }
                }
            }
            else
            {
                _wasMaximizedBeforeFullscreen = AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Maximized;
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            }
        }
        catch (Exception ex)
        {
            App.LogError("ToggleFullscreen", ex);
        }

        bool isFull = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        bool isMax = AppWindow.Presenter is OverlappedPresenter pNow && pNow.State == OverlappedPresenterState.Maximized;
        PushWindowState();
        return (isFull, isMax);
    }

    internal async Task ClearWebCacheAsync()
    {
        var tcs = new TaskCompletionSource<bool>();
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (_disposed) return;
                if (ExplorerWebView?.CoreWebView2 is { } core)
                {
                    core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                    if (core.Profile is { } profile)
                    {
                        await profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
                    }
                    if (!_disposed && !_isMinimized)
                    {
                        core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                    }
                }
            }
            catch
            {
                // Ignore if profile unavailable
            }
            finally
            {
                tcs.TrySetResult(true);
            }
        }))
        {
            tcs.TrySetResult(false);
        }
        await tcs.Task.ConfigureAwait(false);
    }

    private static bool IsSafeLocalMediaPath(string? rawPath, out string fullPath, out string ext)
    {
        fullPath = string.Empty;
        ext = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Contains('\0')) return false;
        // Block UNC paths and device paths (prevents SMB NTLM leaks)
        if (rawPath.StartsWith(@"\\", StringComparison.Ordinal) || rawPath.StartsWith("//", StringComparison.Ordinal)) return false;

        try
        {
            fullPath = Path.GetFullPath(rawPath);
        }
        catch
        {
            return false;
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (!AllowedLocalMediaExtensions.Contains(ext)) return false;

        // Explicitly block Hydrogen app profile / DB directory
        string hydrogenDataDir = Path.TrimEndingDirectorySeparator(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hydrogen"));
        if (fullPath.StartsWith(hydrogenDataDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return File.Exists(fullPath);
    }

    private static bool IsCloudOnlyPlaceholder(string fullPath)
    {
        try
        {
            int attrs = (int)File.GetAttributes(fullPath);
            const int FileAttributeOffline = 0x00001000;
            const int FileAttributeRecallOnOpen = 0x00040000;
            const int FileAttributeRecallOnDataAccess = 0x00400000;
            const int mask = FileAttributeOffline | FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess;
            return (attrs & mask) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TrySetWebResourceResponse(
        CoreWebView2 sender,
        CoreWebView2WebResourceRequestedEventArgs args,
        IRandomAccessStream? stream,
        int status,
        string reason,
        string headers)
    {
        try
        {
            args.Response = sender.Environment.CreateWebResourceResponse(stream, status, reason, headers);
        }
        catch
        {
            stream?.Dispose();
        }
    }

    private void OnLocalImageRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        try
        {
            var uri = new Uri(args.Request.Uri);
            if (!uri.Host.Equals(LocalImgHost, StringComparison.OrdinalIgnoreCase))
            {
                TrySetWebResourceResponse(sender, args, null, 403, "Forbidden", "X-Content-Type-Options: nosniff");
                return;
            }

            string query = uri.Query.TrimStart('?');
            string? filePath = null;
            bool isThumb = false;
            bool isShellThumb = false;
            int? pdfPage = null;
            int maxWidth = 320;
            string version = "0";

            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2) continue;
                var key = kv[0];
                string val;
                try { val = Uri.UnescapeDataString(kv[1]); }
                catch { continue; }
                if (key == "path") filePath = val;
                else if (key == "thumb") isThumb = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
                else if (key == "shellthumb") isShellThumb = val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
                else if (key == "pdfpage" && int.TryParse(val, out int parsedPage)) pdfPage = Math.Max(0, parsedPage);
                else if (key == "w" && int.TryParse(val, out int parsedW)) maxWidth = Math.Clamp(parsedW, 100, 1400);
                else if (key == "v") version = val;
            }

            if (!IsSafeLocalMediaPath(filePath, out string safePath, out string ext))
            {
                TrySetWebResourceResponse(sender, args, null, 404, "Not Found", "X-Content-Type-Options: nosniff");
                return;
            }

            if (IsCloudOnlyPlaceholder(safePath))
            {
                TrySetWebResourceResponse(sender, args, null, 404, "Cloud Placeholder", "X-Content-Type-Options: nosniff");
                return;
            }

            if (pdfPage.HasValue && ext == ".pdf")
            {
                string cacheKey = $"pdf|{safePath}|{version}|{pdfPage.Value}|{maxWidth}";
                if (_thumbnails.TryGetEncodedThumbnail(cacheKey, out var cachedBytes))
                {
                    var ms = new MemoryStream(cachedBytes, writable: false);
                    TrySetWebResourceResponse(
                        sender, args, ms.AsRandomAccessStream(), 200, "OK",
                        "Content-Type: image/jpeg\r\nX-Content-Type-Options: nosniff\r\nCache-Control: private, max-age=3600");
                    return;
                }

                var deferral = args.GetDeferral();
                int capturedPage = pdfPage.Value;
                int capturedWidth = maxWidth;
                _ = Task.Run(async () =>
                {
                    byte[]? pdfBytes = await RenderPdfPageJpegAsync(safePath, capturedPage, capturedWidth).ConfigureAwait(false);
                    if (pdfBytes is { Length: > 0 })
                    {
                        _thumbnails.StoreEncodedThumbnail(cacheKey, pdfBytes);
                    }

                    bool queued = DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            if (!_disposed && pdfBytes is { Length: > 0 })
                            {
                                var ms = new MemoryStream(pdfBytes, writable: false);
                                TrySetWebResourceResponse(
                                    sender, args, ms.AsRandomAccessStream(), 200, "OK",
                                    "Content-Type: image/jpeg\r\nX-Content-Type-Options: nosniff\r\nCache-Control: private, max-age=3600");
                            }
                            else if (!_disposed)
                            {
                                TrySetWebResourceResponse(sender, args, null, 404, "Not Found", "X-Content-Type-Options: nosniff");
                            }
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    });
                    if (!queued) deferral.Complete();
                });
                return;
            }

            if (isShellThumb)
            {
                string cacheKey = $"shell|{safePath}|{version}|{maxWidth}";
                if (_thumbnails.TryGetEncodedThumbnail(cacheKey, out var cachedBytes))
                {
                    var ms = new MemoryStream(cachedBytes, writable: false);
                    TrySetWebResourceResponse(
                        sender, args, ms.AsRandomAccessStream(), 200, "OK",
                        "Content-Type: image/png\r\nX-Content-Type-Options: nosniff\r\nCache-Control: private, max-age=3600");
                    return;
                }

                var deferral = args.GetDeferral();
                int capturedWidth = Math.Min(256, maxWidth);
                _ = Task.Run(async () =>
                {
                    byte[]? pngBytes = await RenderShellThumbnailPngAsync(safePath, capturedWidth).ConfigureAwait(false);
                    if (pngBytes is { Length: > 0 })
                    {
                        _thumbnails.StoreEncodedThumbnail(cacheKey, pngBytes);
                    }

                    bool queued = DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            if (!_disposed && pngBytes is { Length: > 0 })
                            {
                                var ms = new MemoryStream(pngBytes, writable: false);
                                TrySetWebResourceResponse(
                                    sender, args, ms.AsRandomAccessStream(), 200, "OK",
                                    "Content-Type: image/png\r\nX-Content-Type-Options: nosniff\r\nCache-Control: private, max-age=3600");
                            }
                            else if (!_disposed)
                            {
                                TrySetWebResourceResponse(sender, args, null, 404, "Not Found", "X-Content-Type-Options: nosniff");
                            }
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    });
                    if (!queued) deferral.Complete();
                });
                return;
            }

            if (isThumb && ext is not ".svg" and not ".ico")
            {
                string cacheKey = $"{safePath}|{version}|{maxWidth}";
                if (_thumbnails.TryGetEncodedThumbnail(cacheKey, out var cachedBytes))
                {
                    var ms = new MemoryStream(cachedBytes, writable: false);
                    TrySetWebResourceResponse(
                        sender, args, ms.AsRandomAccessStream(), 200, "OK",
                        "Content-Type: image/jpeg\r\nX-Content-Type-Options: nosniff\r\nCache-Control: private, max-age=3600");
                    return;
                }

                var deferral = args.GetDeferral();
                int capturedWidth = maxWidth;
                _ = Task.Run(async () =>
                {
                    byte[]? thumbBytes = await CreateDownscaledJpegAsync(safePath, capturedWidth).ConfigureAwait(false);
                    if (thumbBytes is { Length: > 0 })
                    {
                        _thumbnails.StoreEncodedThumbnail(cacheKey, thumbBytes);
                    }

                    bool queued = DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            if (!_disposed && thumbBytes is { Length: > 0 })
                            {
                                var ms = new MemoryStream(thumbBytes, writable: false);
                                TrySetWebResourceResponse(
                                    sender, args, ms.AsRandomAccessStream(), 200, "OK",
                                    "Content-Type: image/jpeg\r\nX-Content-Type-Options: nosniff\r\nCache-Control: private, max-age=3600");
                            }
                            else if (!_disposed)
                            {
                                ServeRawFile(sender, args, safePath, ext);
                            }
                        }
                        finally
                        {
                            deferral.Complete();
                        }
                    });
                    if (!queued) deferral.Complete();
                });
                return;
            }

            // Offload Range reads & file opens onto thread pool so UI thread never stalls
            string? rangeHeader = null;
            try
            {
                if (args.Request.Headers.Contains("Range"))
                {
                    rangeHeader = args.Request.Headers.GetHeader("Range");
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(rangeHeader))
            {
                var rawDef = args.GetDeferral();
                _ = Task.Run(() =>
                {
                    var prepared = PrepareRangeResponse(safePath, ext, rangeHeader);
                    bool queued = DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            if (!_disposed)
                            {
                                TrySetWebResourceResponse(sender, args, prepared.Stream, prepared.Status, prepared.Reason, prepared.Headers);
                            }
                            else
                            {
                                prepared.Stream?.Dispose();
                            }
                        }
                        finally
                        {
                            rawDef.Complete();
                        }
                    });
                    if (!queued)
                    {
                        prepared.Stream?.Dispose();
                        rawDef.Complete();
                    }
                });
                return;
            }

            ServeRawFile(sender, args, safePath, ext);
        }
        catch
        {
            TrySetWebResourceResponse(sender, args, null, 500, "Error", "X-Content-Type-Options: nosniff");
        }
    }

    private static string GetMimeType(string ext) => ext switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".tif" or ".tiff" => "image/tiff",
        ".avif" => "image/avif",
        ".pdf" => "application/pdf",
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        ".mkv" => "video/x-matroska",
        ".avi" => "video/x-msvideo",
        ".wmv" => "video/x-ms-wmv",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".ogg" => "audio/ogg",
        ".m4a" or ".aac" => "audio/mp4",
        ".flac" => "audio/flac",
        _ => "application/octet-stream"
    };

    private static string BuildSecurityHeaders(string ext)
    {
        if (ext == ".svg")
        {
            return "X-Content-Type-Options: nosniff\r\nContent-Security-Policy: sandbox\r\nContent-Disposition: attachment";
        }
        return "X-Content-Type-Options: nosniff";
    }

    private static (IRandomAccessStream? Stream, int Status, string Reason, string Headers) PrepareRangeResponse(
        string filePath, string ext, string rangeHeader)
    {
        string mime = GetMimeType(ext);
        string secHeaders = BuildSecurityHeaders(ext);

        if (!File.Exists(filePath))
        {
            return (null, 404, "Not Found", secHeaders);
        }

        long totalLen;
        try { totalLen = new FileInfo(filePath).Length; }
        catch { return (null, 404, "Not Found", secHeaders); }

        if (!rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || totalLen <= 0)
        {
            return (null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\nAccept-Ranges: bytes\r\n{secHeaders}");
        }

        var spec = rangeHeader["bytes=".Length..].Split(',')[0].Trim();
        var parts = spec.Split('-', 2);
        const long MaxChunkBytes = 2L * 1024 * 1024;
        long start;
        long end;

        if (parts.Length != 2)
        {
            return (null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\nAccept-Ranges: bytes\r\n{secHeaders}");
        }

        if (string.IsNullOrWhiteSpace(parts[0]))
        {
            if (!long.TryParse(parts[1], out long suffixLen) || suffixLen <= 0)
            {
                return (null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\nAccept-Ranges: bytes\r\n{secHeaders}");
            }
            long take = Math.Min(suffixLen, Math.Min(totalLen, MaxChunkBytes));
            start = totalLen - take;
            end = totalLen - 1;
        }
        else if (long.TryParse(parts[0], out long parsedStart) && parsedStart >= 0 && parsedStart < totalLen)
        {
            start = parsedStart;
            if (string.IsNullOrWhiteSpace(parts[1]))
            {
                end = Math.Min(totalLen - 1, start + MaxChunkBytes - 1);
            }
            else if (long.TryParse(parts[1], out long parsedEnd) && parsedEnd >= parsedStart)
            {
                end = Math.Min(parsedEnd, Math.Min(totalLen - 1, start + MaxChunkBytes - 1));
            }
            else
            {
                return (null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\nAccept-Ranges: bytes\r\n{secHeaders}");
            }
        }
        else
        {
            return (null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\nAccept-Ranges: bytes\r\n{secHeaders}");
        }

        int chunkLen = (int)(end - start + 1);
        byte[] rented = ArrayPool<byte>.Shared.Rent(chunkLen);
        try
        {
            int read = 0;
            using (var rfs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                rfs.Seek(start, SeekOrigin.Begin);
                while (read < chunkLen)
                {
                    int n = rfs.Read(rented, read, chunkLen - read);
                    if (n <= 0) break;
                    read += n;
                }
            }

            if (read == 0)
            {
                return (null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{totalLen}\r\nAccept-Ranges: bytes\r\n{secHeaders}");
            }

            byte[] outBuf = new byte[read];
            System.Buffer.BlockCopy(rented, 0, outBuf, 0, read);
            end = start + read - 1;

            var ms = new MemoryStream(outBuf, writable: false);
            return (
                ms.AsRandomAccessStream(),
                206,
                "Partial Content",
                $"Content-Type: {mime}\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {start}-{end}/{totalLen}\r\nContent-Length: {read}\r\nCache-Control: no-store\r\n{secHeaders}");
        }
        catch
        {
            return (null, 404, "Not Found", secHeaders);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void ServeRawFile(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args, string filePath, string ext)
    {
        string mime = GetMimeType(ext);
        string secHeaders = BuildSecurityHeaders(ext);

        FileStream? fs = null;
        try
        {
            var fi = new FileInfo(filePath);
            long totalLen = fi.Length;
            fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var ras = fs.AsRandomAccessStream();
            fs = null; // Ownership transferred to response stream
            args.Response = sender.Environment.CreateWebResourceResponse(
                ras,
                200,
                "OK",
                $"Content-Type: {mime}\r\nAccept-Ranges: bytes\r\nContent-Length: {totalLen}\r\nCache-Control: no-store\r\n{secHeaders}");
        }
        catch
        {
            fs?.Dispose();
            TrySetWebResourceResponse(sender, args, null, 404, "Not Found", secHeaders);
        }
    }

    private async Task<byte[]?> RenderPdfPageJpegAsync(string filePath, int pageIndex, int maxWidth)
    {
        bool acquired = false;
        try
        {
            if (_disposed) return null;
            await _thumbSemaphore.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (_disposed) return null;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ras = fs.AsRandomAccessStream();
            var doc = await PdfDocument.LoadFromStreamAsync(ras);
            if (pageIndex < 0 || pageIndex >= doc.PageCount) return null;

            using var page = doc.GetPage((uint)pageIndex);
            using var outStream = new InMemoryRandomAccessStream();
            uint targetW = (uint)Math.Clamp(maxWidth, 120, 1400);
            double aspect = page.Size.Width > 0 ? page.Size.Height / page.Size.Width : 1.414;
            uint targetH = (uint)Math.Clamp(Math.Round(targetW * aspect), 120, 3200);
            var opts = new PdfPageRenderOptions
            {
                DestinationWidth = targetW,
                DestinationHeight = targetH,
                BitmapEncoderId = BitmapEncoder.JpegEncoderId,
                BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255)
            };
            await page.RenderToStreamAsync(outStream, opts);

            if (outStream.Size == 0 || outStream.Size > 25_000_000) return null;
            int len = (int)outStream.Size;
            byte[] bytes = new byte[len];
            outStream.Seek(0);
            await outStream.ReadAsync(bytes.AsBuffer(), (uint)len, InputStreamOptions.None);
            return bytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                try { _thumbSemaphore.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<byte[]?> RenderShellThumbnailPngAsync(string filePath, int maxDim)
    {
        bool acquired = false;
        try
        {
            if (_disposed) return null;
            await _thumbSemaphore.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (_disposed) return null;

            using var lease = await _thumbnails.GetThumbnailAsync(filePath, maxDim).ConfigureAwait(false);
            if (lease is null) return null;
            if (lease.Width <= 0 || lease.Height <= 0 || lease.Pixels.Length <= 0) return null;

            byte[] pixels = lease.Pixels.ToArray();
            using var outStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                (uint)lease.Width,
                (uint)lease.Height,
                96,
                96,
                pixels);
            await encoder.FlushAsync();

            if (outStream.Size == 0 || outStream.Size > 10_000_000) return null;
            int len = (int)outStream.Size;
            byte[] pngBytes = new byte[len];
            outStream.Seek(0);
            await outStream.ReadAsync(pngBytes.AsBuffer(), (uint)len, InputStreamOptions.None);
            return pngBytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                try { _thumbSemaphore.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<byte[]?> CreateDownscaledJpegAsync(string filePath, int maxDim)
    {
        bool acquired = false;
        try
        {
            if (_disposed) return null;
            await _thumbSemaphore.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (_disposed) return null;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ras = fs.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(ras);

            uint origW = decoder.PixelWidth;
            uint origH = decoder.PixelHeight;
            if (origW == 0 || origH == 0) return null;

            double scale = Math.Min(1.0, (double)maxDim / Math.Max(origW, origH));
            uint targetW = Math.Max(1, (uint)Math.Round(origW * scale));
            uint targetH = Math.Max(1, (uint)Math.Round(origH * scale));

            using var outStream = new InMemoryRandomAccessStream();
            var propSet = new BitmapPropertySet
            {
                { "ImageQuality", new BitmapTypedValue(0.80f, Windows.Foundation.PropertyType.Single) }
            };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outStream, propSet);
            var transform = new BitmapTransform
            {
                ScaledWidth = targetW,
                ScaledHeight = targetH,
                InterpolationMode = BitmapInterpolationMode.Fant
            };

            var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);

            byte[] pixels = pixelData.DetachPixelData();
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                targetW,
                targetH,
                96,
                96,
                pixels);
            await encoder.FlushAsync();

            if (outStream.Size == 0 || outStream.Size > 15_000_000) return null;
            int len = (int)outStream.Size;
            byte[] jpegBytes = new byte[len];
            outStream.Seek(0);
            await outStream.ReadAsync(jpegBytes.AsBuffer(), (uint)len, InputStreamOptions.None);
            return jpegBytes;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                try { _thumbSemaphore.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void OnMemoryUpdated(object? sender, MemoryStats stats)
    {
        if (_disposed || !_webReady || _isMinimized || _settings.UltraFastMode) return;
        PostEvent("ramUpdate", _bridge.FormatMemoryStats(stats));
    }

    private void SetWebViewMemoryTarget(bool low)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            try
            {
                if (ExplorerWebView?.CoreWebView2 is { } core)
                {
                    core.MemoryUsageTargetLevel = low
                        ? CoreWebView2MemoryUsageTargetLevel.Low
                        : CoreWebView2MemoryUsageTargetLevel.Normal;
                }
            }
            catch
            {
                // Ignore if WebView2 not ready
            }
        });
    }

    private long _lastWebViewFootprintBytes;
    private DateTime _lastWebViewSampleUtc = DateTime.MinValue;

    private long GetWebViewFootprintBytes()
    {
        if (_webViewBrowserPid == 0) return 0;
        var now = DateTime.UtcNow;
        if ((now - _lastWebViewSampleUtc) < TimeSpan.FromSeconds(9))
        {
            return _lastWebViewFootprintBytes;
        }
        try
        {
            long total = 0;
            using (var proc = Process.GetProcessById((int)_webViewBrowserPid))
            {
                total += proc.WorkingSet64;
            }
            // Include child WebView2 renderer/GPU/utility processes belonging to our profile PID
            foreach (var p in Process.GetProcessesByName("msedgewebview2"))
            {
                try
                {
                    if (p.Id == (int)_webViewBrowserPid) continue;
                    // Lightweight check: count processes launched after/with matching session is best-effort
                    if (p.SessionId == Process.GetCurrentProcess().SessionId && p.MainWindowTitle.Contains("Hydrogen", StringComparison.OrdinalIgnoreCase))
                    {
                        total += p.WorkingSet64;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
            _lastWebViewFootprintBytes = total;
            _lastWebViewSampleUtc = now;
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private void OnAutoWatchFileOrganized(object? sender, AutoWatchHistoryEntry entry)
    {
        if (_disposed || !_webReady) return;
        PostEvent("watcherOrganized", _bridge.FormatHistoryEntry(entry));
        if (!_settings.UltraFastMode)
        {
            lock (_spotlightDebounceLock)
            {
                _spotlightDebounceTimer ??= new Timer(_ =>
                {
                    if (_disposed || _settings.UltraFastMode) return;
                    _ = Task.Run(() => _spotlight.RebuildIndexAsync());
                }, null, Timeout.Infinite, Timeout.Infinite);
                _spotlightDebounceTimer.Change(3000, Timeout.Infinite);
            }
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (sender.Presenter is OverlappedPresenter overlapped)
        {
            bool minimized = overlapped.State == OverlappedPresenterState.Minimized;
            _isMinimized = minimized;
            _ramGovernor.SetMinimized(minimized);
            SetWebViewMemoryTarget(minimized);
            if (args.DidSizeChange || args.DidPresenterChange)
            {
                PushWindowState();
            }
        }
        else if (args.DidPresenterChange)
        {
            PushWindowState();
        }
    }

    private void PushWindowState()
    {
        if (_disposed || !_webReady) return;
        bool isMax = AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Maximized;
        bool isFull = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        if (_lastPushedMaximized == isMax && _lastPushedFullscreen == isFull) return;
        _lastPushedMaximized = isMax;
        _lastPushedFullscreen = isFull;
        PostEvent("windowState", new { isMaximized = isMax, isFullscreen = isFull });
    }

    internal void RevealFolderFromHost(string path)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        string full = Path.GetFullPath(path);
        if (!_webReady)
        {
            _pendingRevealFolder = full;
            return;
        }
        PostEvent("revealFolder", new { path = full });
    }

    internal void BringWindowToFrontFromHost()
    {
        BringWindowToFront();
    }

    private void BringWindowToFront()
    {
        try
        {
            WindowFocusHelper.BringToForeground(WindowNative.GetWindowHandle(this));
            Activate();
        }
        catch
        {
            // Ignore focus restrictions
        }
    }

    private void PostEvent(string eventName, object data)
    {
        string json = JsonSerializer.Serialize(new
        {
            @event = eventName,
            data
        }, JsonOptions);
        PostJsonEvent(json);
    }

    private void PostJsonEvent(string json)
    {
        if (_disposed) return;

        void Dispatch()
        {
            if (_disposed) return;
            try
            {
                ExplorerWebView.CoreWebView2?.PostWebMessageAsJson(json);
            }
            catch
            {
                // Ignore during shutdown
            }
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            Dispatch();
        }
        else
        {
            DispatcherQueue.TryEnqueue(Dispatch);
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        _disposed = true;
        _webReady = false;

        _ramGovernor.MemoryUpdated -= OnMemoryUpdated;
        _ramGovernor.SetExtraFootprintProvider(null);
        _autoWatch.FileOrganized -= OnAutoWatchFileOrganized;
        _activeFolderWatcher.FolderChanged -= OnActiveFolderChanged;
        _activeFolderWatcher.Dispose();
        lock (_spotlightDebounceLock)
        {
            _spotlightDebounceTimer?.Dispose();
            _spotlightDebounceTimer = null;
        }
        lock (_themeDebounceLock)
        {
            _themeDebounceTimer?.Dispose();
            _themeDebounceTimer = null;
        }
        if (_uiSettings is not null)
        {
            try { _uiSettings.ColorValuesChanged -= OnWindowsColorValuesChanged; } catch { }
            _uiSettings = null;
        }
        try { AppWindow.Changed -= OnAppWindowChanged; } catch { }
        _bridge.Dispose();

        // Intentionally do not dispose _thumbSemaphore synchronously while unawaited Task.Run
        // thumbnail workers may still exit their finally block (GC handles SemaphoreSlim with no wait handles safely).

        try
        {
            if (ExplorerWebView.CoreWebView2 is not null)
            {
                ExplorerWebView.CoreWebView2.WebResourceRequested -= OnLocalImageRequested;
                ExplorerWebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                ExplorerWebView.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
                ExplorerWebView.CoreWebView2.NavigationStarting -= OnNavigationStarting;
                ExplorerWebView.CoreWebView2.FrameNavigationStarting -= OnNavigationStarting;
                ExplorerWebView.CoreWebView2.NewWindowRequested -= OnNewWindowRequested;
                ExplorerWebView.CoreWebView2.PermissionRequested -= OnPermissionRequested;
                ExplorerWebView.CoreWebView2.DownloadStarting -= OnDownloadStarting;
                ExplorerWebView.CoreWebView2.ProcessFailed -= OnWebViewProcessFailed;
            }
            ExplorerWebView.Close();
        }
        catch
        {
            // Ignore cleanup errors on exit
        }
    }
}
