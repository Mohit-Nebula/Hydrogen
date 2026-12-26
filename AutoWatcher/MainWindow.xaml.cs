using System.Diagnostics;
using System.Text.Json;
using AutoWatcher.Services;
using Hydrogen.Core.Data;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using WinRT.Interop;

namespace AutoWatcher;

public sealed partial class MainWindow : Window
{
    private const string LocalAppOrigin = "https://autowatcher.local/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly App _app;
    private readonly DatabaseService _database;
    private readonly AutoWatchService _autoWatch;
    private readonly RamGovernorService _ramGovernor;
    private readonly AutoWatcherBridge _bridge;
    private uint _webViewBrowserPid;
    private volatile bool _webReady;
    private volatile bool _disposed;
    private int _disposedFlag;
    private long _lastWebViewFootprintBytes;
    private DateTime _lastWebViewSampleUtc = DateTime.MinValue;

    public MainWindow(
        App app,
        DatabaseService database,
        FileSystemService fileSystem,
        UndoService undoService,
        AutoWatchService autoWatch,
        RamGovernorService ramGovernor)
    {
        _app = app;
        _database = database;
        _autoWatch = autoWatch;
        _ramGovernor = ramGovernor;

        InitializeComponent();

        _bridge = new AutoWatcherBridge(
            app,
            this,
            database,
            fileSystem,
            undoService,
            autoWatch,
            ramGovernor,
            PostJsonEvent);

        ConfigureWindow();
        HookEvents();
        _ = InitializeWebViewAsync();
    }

    private void ConfigureWindow()
    {
        try
        {
            AppWindow.Resize(new SizeInt32(1140, 740));
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AutoWatcher.ico");
            if (File.Exists(icoPath))
            {
                AppWindow.SetIcon(icoPath);
            }

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
            }

            AppWindow.Changed += OnAppWindowChanged;
        }
        catch { }
    }

    private void HookEvents()
    {
        _autoWatch.FileOrganized += OnFileOrganized;
        _autoWatch.EnabledStateChanged += OnEngineEnabledChanged;
        _ramGovernor.MemoryUpdated += OnMemoryUpdated;
        Closed += OnWindowClosed;
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Hydrogen",
                "AutoWatcherWebView2Profile");
            Directory.CreateDirectory(userDataDir);

            var envOptions = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--js-flags=--max-old-space-size=64 --renderer-process-limit=1 " +
                    "--disk-cache-size=8388608 --media-cache-size=4194304 " +
                    "--disable-features=msSmartScreenProtection,Translate,OptimizationHints,MediaRouter " +
                    "--disable-background-networking --disable-component-update --no-pings " +
                    "--disable-default-apps --disable-extensions --disable-sync --disable-translate"
            };

            var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, userDataDir, envOptions);
            if (_disposed) return;

            await AppWebView.EnsureCoreWebView2Async(env);
            if (_disposed) return;

            var core = AppWebView.CoreWebView2;
            _webViewBrowserPid = core.BrowserProcessId;
            _ramGovernor.SetExtraFootprintProvider(GetWebViewFootprintBytes);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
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
                "autowatcher.local",
                webDir,
                CoreWebView2HostResourceAccessKind.DenyCors);

            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += OnNavigationCompleted;
            core.NavigationStarting += OnNavigationStarting;
            core.FrameNavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.PermissionRequested += OnPermissionRequested;
            core.DownloadStarting += OnDownloadStarting;
            core.ProcessFailed += OnWebViewProcessFailed;

            core.Navigate($"{LocalAppOrigin}index.html");
        }
        catch (Exception ex)
        {
            App.LogError("InitializeWebViewAsync", ex);
            ShowFallback($"WebView2 could not initialize: {ex.Message}");
        }
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Uri)) return;
        if (args.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return;
        if (args.Uri.StartsWith(LocalAppOrigin, StringComparison.OrdinalIgnoreCase)) return;
        args.Cancel = true;
    }

    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
        => args.Handled = true;

    private void OnPermissionRequested(CoreWebView2 sender, CoreWebView2PermissionRequestedEventArgs args)
        => args.State = CoreWebView2PermissionState.Deny;

    private void OnDownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args)
    {
        args.Cancel = true;
        args.Handled = true;
    }

    private void OnWebViewProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        App.LogError("WebView2ProcessFailed", new Exception($"{args.ProcessFailedKind} ({args.Reason})"));
        ShowFallback("AutoWatcher UI stopped unexpectedly. Click Retry to reload while background watching keeps running.");
    }

    private void ShowFallback(string message)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            var stack = new StackPanel
            {
                Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 460,
                Padding = new Thickness(28)
            };
            stack.Children.Add(new TextBlock
            {
                Text = "AutoWatcher UI Recovery",
                FontSize = 20,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold
            });
            stack.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
            var btn = new Button { Content = "Retry" };
            btn.Click += (_, _) =>
            {
                Content = AppWebView;
                try { AppWebView.CoreWebView2?.Navigate($"{LocalAppOrigin}index.html"); }
                catch { _ = InitializeWebViewAsync(); }
            };
            stack.Children.Add(btn);
            Content = new Grid { Children = { stack } };
        });
    }

    private void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess)
        {
            App.LogError("NavigationCompleted", new Exception($"WebErrorStatus: {args.WebErrorStatus}"));
            return;
        }
        _webReady = true;
        PushWindowState();
        PostEvent("ramUpdate", _bridge.FormatMemoryStats(_ramGovernor.GetMemoryStats()));
    }

    private async void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(args.Source) ||
                !args.Source.StartsWith(LocalAppOrigin, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _ramGovernor.NotifyUserActivity();
            string raw = args.WebMessageAsJson;
            if (string.IsNullOrWhiteSpace(raw)) return;
            if (raw.StartsWith('"'))
            {
                try { raw = JsonSerializer.Deserialize<string>(raw) ?? raw; } catch { }
            }
            string resp = await _bridge.HandleMessageAsync(raw).ConfigureAwait(false);
            PostJsonEvent(resp);
        }
        catch (Exception ex)
        {
            App.LogError("OnWebMessageReceived", ex);
        }
    }

    private void OnFileOrganized(object? sender, AutoWatchHistoryEntry entry)
    {
        if (_disposed || !_webReady) return;
        PostEvent("watcherOrganized", _bridge.FormatHistoryEntry(entry));
    }

    private void OnEngineEnabledChanged(object? sender, bool enabled)
    {
        if (_disposed || !_webReady) return;
        PostEvent("engineStateChanged", new { active = enabled });
    }

    private void OnMemoryUpdated(object? sender, MemoryStats stats)
    {
        if (_disposed || !_webReady) return;
        PostEvent("ramUpdate", _bridge.FormatMemoryStats(stats));
    }

    internal void NavigateToSectionFromHost(string section)
    {
        if (_disposed || !_webReady || string.IsNullOrWhiteSpace(section)) return;
        PostEvent("navigateSection", new { section });
    }

    internal void BringToFront()
    {
        try
        {
            WindowFocusHelper.BringToForeground(WindowNative.GetWindowHandle(this));
            Activate();
        }
        catch { }
    }

    internal async Task ClearWebCacheAsync()
    {
        var tcs = new TaskCompletionSource<bool>();
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (!_disposed && AppWebView?.CoreWebView2?.Profile is { } profile)
                {
                    await profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
                }
            }
            catch { }
            finally { tcs.TrySetResult(true); }
        }))
        {
            tcs.TrySetResult(false);
        }
        await tcs.Task.ConfigureAwait(false);
    }

    private long GetWebViewFootprintBytes()
    {
        if (_webViewBrowserPid == 0) return 0;
        var now = DateTime.UtcNow;
        if (now - _lastWebViewSampleUtc < TimeSpan.FromSeconds(8)) return _lastWebViewFootprintBytes;
        try
        {
            long total = 0;
            using (var proc = Process.GetProcessById((int)_webViewBrowserPid))
            {
                total += proc.WorkingSet64;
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

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (sender.Presenter is OverlappedPresenter p)
        {
            bool minimized = p.State == OverlappedPresenterState.Minimized;
            _ramGovernor.SetMinimized(minimized);
            if (AppWebView?.CoreWebView2 is { } core)
            {
                try
                {
                    core.MemoryUsageTargetLevel = minimized
                        ? CoreWebView2MemoryUsageTargetLevel.Low
                        : CoreWebView2MemoryUsageTargetLevel.Normal;
                }
                catch { }
            }
            if (args.DidSizeChange || args.DidPresenterChange) PushWindowState();
        }
    }

    private void PushWindowState()
    {
        if (_disposed || !_webReady) return;
        bool isMax = AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Maximized;
        PostEvent("windowState", new { isMaximized = isMax });
    }

    private void PostEvent(string eventName, object data)
    {
        PostJsonEvent(JsonSerializer.Serialize(new { @event = eventName, data }, JsonOptions));
    }

    private void PostJsonEvent(string json)
    {
        if (_disposed) return;
        void Dispatch()
        {
            if (_disposed) return;
            try { AppWebView.CoreWebView2?.PostWebMessageAsJson(json); } catch { }
        }
        if (DispatcherQueue.HasThreadAccess) Dispatch();
        else DispatcherQueue.TryEnqueue(Dispatch);
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        _disposed = true;
        _webReady = false;

        _autoWatch.FileOrganized -= OnFileOrganized;
        _autoWatch.EnabledStateChanged -= OnEngineEnabledChanged;
        _ramGovernor.MemoryUpdated -= OnMemoryUpdated;
        _ramGovernor.SetExtraFootprintProvider(null);
        try { AppWindow.Changed -= OnAppWindowChanged; } catch { }

        try
        {
            if (AppWebView.CoreWebView2 is not null)
            {
                AppWebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                AppWebView.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
                AppWebView.CoreWebView2.NavigationStarting -= OnNavigationStarting;
                AppWebView.CoreWebView2.FrameNavigationStarting -= OnNavigationStarting;
                AppWebView.CoreWebView2.NewWindowRequested -= OnNewWindowRequested;
                AppWebView.CoreWebView2.PermissionRequested -= OnPermissionRequested;
                AppWebView.CoreWebView2.DownloadStarting -= OnDownloadStarting;
                AppWebView.CoreWebView2.ProcessFailed -= OnWebViewProcessFailed;
            }
            AppWebView.Close();
        }
        catch { }
    }
}
