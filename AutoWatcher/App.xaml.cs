using System.Security.Cryptography;
using System.Text;
using AutoWatcher.Services;
using Hydrogen.Core.Data;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace AutoWatcher;

public partial class App : Application
{
    private const string KeyMinimizeToTray = "AutoWatcherMinimizeToTray";
    private const string KeyNotifications = "AutoWatcherNotifications";

    private Window? _keepAliveWindow;
    private MainWindow? _mainWindow;
    private TrayIconService? _tray;
    private Mutex? _singleInstanceMutex;
    private Mutex? _engineMutex;
    private IpcBridgeService? _ipcServer;
    private DispatcherQueue? _uiDispatcher;
    private string? _customDbPath;
    private string? _pendingSection;
    private bool _noTray;
    private bool _servicesInitialized;
    private volatile bool _isShuttingDown;
    private int _engineMutexOwnerThreadId;
    private int _singleInstanceOwnerThreadId;
    private volatile bool _isEngineOwner;
    private string? _engineOwnershipWarning;

    public DatabaseService Database { get; private set; } = null!;
    public FileSystemService FileSystem { get; private set; } = null!;
    public UndoService Undo { get; private set; } = null!;
    public AutoWatchService AutoWatch { get; private set; } = null!;
    public RamGovernorService RamGovernor { get; private set; } = null!;
    public AppSettings Settings { get; private set; } = new();

    public bool IsEngineOwner => _isEngineOwner;
    public string? EngineOwnershipWarning => _engineOwnershipWarning;
    public bool IsTrayActive => _tray?.IsActive == true;
    public bool MinimizeToTray { get; set; } = true;
    public bool NotificationsEnabled { get; set; } = true;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnXamlUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    internal static void LogError(string context, Exception? ex)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Hydrogen");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "autowatcher_error.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {context}: {ex}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch { }
    }

    private void OnXamlUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        => LogError("XamlUnhandledException", e.Exception);

    private void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
        => LogError("DomainUnhandledException", e.ExceptionObject as Exception);

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogError("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    internal string? ConsumePendingSection()
    {
        string? s = _pendingSection;
        _pendingSection = null;
        return s;
    }

    private static string ScopeMutexOrPipeName(string baseName, string? customDbPath)
    {
        if (string.IsNullOrWhiteSpace(customDbPath)) return baseName;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(customDbPath).ToLowerInvariant()));
        return $"{baseName}_{Convert.ToHexString(hash)[..8]}";
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs().Skip(1).ToList();
        bool isBackgroundMode = cmdArgs.Any(a =>
            a.Equals("--background", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--watch-only", StringComparison.OrdinalIgnoreCase));
        bool isQuitMode = cmdArgs.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase));
        bool isScanNowMode = cmdArgs.Any(a => a.Equals("--scan-now", StringComparison.OrdinalIgnoreCase));
        _noTray = cmdArgs.Any(a => a.Equals("--no-tray", StringComparison.OrdinalIgnoreCase));

        foreach (var a in cmdArgs)
        {
            if (a.StartsWith("--db=", StringComparison.OrdinalIgnoreCase))
            {
                _customDbPath = a["--db=".Length..].Trim().Trim('"');
            }
            else if (a.StartsWith("--section=", StringComparison.OrdinalIgnoreCase))
            {
                _pendingSection = a["--section=".Length..].Trim().ToLowerInvariant();
            }
        }

        string singleInstanceName = ScopeMutexOrPipeName("HydrogenSuite_AutoWatcher_SingleInstance_v1", _customDbPath);
        string pipeName = ScopeMutexOrPipeName(IpcBridgeService.AutoWatcherPipeName, _customDbPath);

        if (isQuitMode)
        {
            try
            {
                IpcBridgeService.TrySendAsync(pipeName, new IpcBridgeMessage { Action = IpcBridgeService.ActionQuit }, timeoutMs: 750)
                    .GetAwaiter().GetResult();
            }
            catch { }
            Environment.Exit(0);
            return;
        }

        if (isScanNowMode)
        {
            bool sent = false;
            try
            {
                sent = IpcBridgeService.TrySendAsync(pipeName, new IpcBridgeMessage { Action = IpcBridgeService.ActionScanNow }, timeoutMs: 750)
                    .GetAwaiter().GetResult();
            }
            catch { }
            if (sent)
            {
                Environment.Exit(0);
                return;
            }
            // No running instance -> execute single headless scan & exit cleanly
            EnsureServicesInitialized();
            AutoWatch.ScanExistingFiles(null, specificRulesOnly: true);
            Environment.Exit(0);
            return;
        }

        _singleInstanceMutex = new Mutex(initiallyOwned: true, singleInstanceName, out bool isFirstInstance);
        _singleInstanceOwnerThreadId = Environment.CurrentManagedThreadId;
        if (!isFirstInstance)
        {
            if (!isBackgroundMode)
            {
                try
                {
                    IpcBridgeService.TrySendAsync(pipeName, new IpcBridgeMessage
                    {
                        Action = IpcBridgeService.ActionOpenAutoWatcher,
                        SearchQuery = _pendingSection
                    }, timeoutMs: 750).GetAwaiter().GetResult();
                }
                catch { }
            }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Environment.Exit(0);
            return;
        }

        _uiDispatcher = DispatcherQueue.GetForCurrentThread();
        EnsureServicesInitialized();

        _keepAliveWindow = new Window();
        _keepAliveWindow.AppWindow.Hide();

        if (!_noTray)
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AutoWatcher.ico");
            _tray = new TrayIconService(
                icoPath,
                () => AutoWatch.IsEnabled,
                () => Database.GetAutoWatchSources().Count(s => s.IsEnabled));
            _tray.OpenRequested += (_, _) => _uiDispatcher?.TryEnqueue(() => EnsureMainWindowShown(null));
            _tray.ToggleWatchRequested += (_, _) => _ = Task.Run(() => SetWatchingEnabled(!AutoWatch.IsEnabled));
            _tray.ScanNowRequested += (_, _) => _ = Task.Run(RunScanFromTray);
            _tray.TestMoveRequested += (_, _) => _ = Task.Run(RunTestMoveFromTray);
            _tray.OpenHydrogenRequested += (_, _) => _ = Task.Run(() => IpcBridgeService.RevealInHydrogenAsync(Database.DefaultStudyVaultRoot));
            _tray.QuitRequested += (_, _) => _uiDispatcher?.TryEnqueue(ShutdownApp);
            _tray.Start();
        }

        _ipcServer = new IpcBridgeService();
        _ipcServer.MessageReceived += OnIpcMessageReceived;
        var ipc = _ipcServer;
        _ = Task.Run(() =>
        {
            if (_isShuttingDown) return;
            TryAcquireEngineOwnershipAndStart();
            if (_isShuttingDown) return;
            ipc.StartServer(pipeName);
        });

        if (!isBackgroundMode)
        {
            EnsureMainWindowShown(_pendingSection);
        }
    }

    private void EnsureServicesInitialized()
    {
        if (_servicesInitialized) return;
        _servicesInitialized = true;

        Database = new DatabaseService(_customDbPath);
        Database.Initialize();
        Settings = Database.LoadSettings();

        MinimizeToTray = !string.Equals(Database.GetSetting(KeyMinimizeToTray), "false", StringComparison.OrdinalIgnoreCase);
        NotificationsEnabled = !string.Equals(Database.GetSetting(KeyNotifications), "false", StringComparison.OrdinalIgnoreCase);

        FileSystem = new FileSystemService();
        Undo = new UndoService(Database, FileSystem);
        AutoWatch = new AutoWatchService(Database, FileSystem, Undo);
        AutoWatch.FileOrganized += OnAutoWatchFileOrganized;
        AutoWatch.EnabledStateChanged += OnAutoWatchEnabledChanged;
        RamGovernor = new RamGovernorService(_ => { }, () => (0, 0));
        RamGovernor.SetLimitMegabytes(200);
    }

    public bool TryAcquireEngineOwnershipAndStart()
    {
        string engineMutexName = ScopeMutexOrPipeName(IpcBridgeService.AutoWatcherEngineMutexName, _customDbPath);
        if (_isEngineOwner)
        {
            RefreshTrayStatus();
            return true;
        }

        try
        {
            _engineMutex = new Mutex(initiallyOwned: true, engineMutexName, out bool acquired);
            if (!acquired)
            {
                _engineMutex.Dispose();
                _engineMutex = null;
                _isEngineOwner = false;
                _engineOwnershipWarning = "Another process (e.g., legacy Hydrogen background watcher) currently holds the AutoWatcher engine lock. Close Hydrogen or click Retry so files are never double-moved.";
                RefreshTrayStatus();
                return false;
            }

            _engineMutexOwnerThreadId = Environment.CurrentManagedThreadId;
            _isEngineOwner = true;
            _engineOwnershipWarning = null;
            bool shouldEnable = Database.LoadSettings().AutoWatchEnabled;
            AutoWatch.SetEnabled(shouldEnable);
            RefreshTrayStatus();
            return true;
        }
        catch (Exception ex)
        {
            _isEngineOwner = false;
            _engineOwnershipWarning = $"Could not acquire engine lock: {ex.Message}";
            LogError("TryAcquireEngineOwnershipAndStart", ex);
            return false;
        }
    }

    public void SetWatchingEnabled(bool enabled)
    {
        Settings.AutoWatchEnabled = enabled;
        Database.SaveSettings(Settings);
        if (enabled && !_isEngineOwner)
        {
            if (!TryAcquireEngineOwnershipAndStart()) return;
        }
        AutoWatch.SetEnabled(enabled);
        RefreshTrayStatus();
    }

    public void RefreshTrayStatus()
    {
        if (_tray is null || _isShuttingDown) return;
        try
        {
            int activeSources = Database.GetAutoWatchSources().Count(s => s.IsEnabled);
            _tray.UpdateStatus(AutoWatch.IsEnabled && _isEngineOwner, activeSources);
        }
        catch { }
    }

    private void OnAutoWatchEnabledChanged(object? sender, bool enabled)
        => RefreshTrayStatus();

    private void OnAutoWatchFileOrganized(object? sender, AutoWatchHistoryEntry entry)
    {
        if (!NotificationsEnabled || _tray is null || _mainWindow is not null) return;
        _tray.ShowBalloon("AutoWatcher Organized File", $"{entry.FileName} → {entry.TargetFolderDisplay}");
    }

    private void RunScanFromTray()
    {
        if (!_isEngineOwner && !TryAcquireEngineOwnershipAndStart())
        {
            _tray?.ShowBalloon("AutoWatcher", _engineOwnershipWarning ?? "Engine locked by another process.");
            return;
        }
        var result = AutoWatch.ScanExistingFiles(null, specificRulesOnly: true);
        _tray?.ShowBalloon(
            "AutoWatcher Scan Complete",
            result.MovedCount > 0
                ? $"Moved {result.MovedCount} file(s) ({result.ScannedCount} checked)."
                : $"No matching files to move ({result.ScannedCount} checked).");
    }

    private void RunTestMoveFromTray()
    {
        if (!_isEngineOwner && !TryAcquireEngineOwnershipAndStart())
        {
            _tray?.ShowBalloon("AutoWatcher", _engineOwnershipWarning ?? "Engine locked by another process.");
            return;
        }
        var src = Database.GetAutoWatchSources().FirstOrDefault(s => s.IsEnabled && Directory.Exists(s.FolderPath))?.FolderPath
            ?? FileSystem.GetDownloadsPath();
        Directory.CreateDirectory(src);
        string target = FileSystemService.GetCollisionSafePath(src, "HC_Verma_Optics_Sample.txt");
        try
        {
            File.WriteAllText(target, "Wave optics interference and diffraction notes for Physics.");
            _tray?.ShowBalloon("AutoWatcher Test Dropped", $"Created {Path.GetFileName(target)} in {src}");
        }
        catch (Exception ex)
        {
            _tray?.ShowBalloon("AutoWatcher Test Failed", ex.Message);
        }
    }

    private void OnIpcMessageReceived(object? sender, IpcBridgeMessage msg)
    {
        if (_isShuttingDown || _uiDispatcher is null) return;
        _uiDispatcher.TryEnqueue(() =>
        {
            if (_isShuttingDown) return;
            switch (msg.Action)
            {
                case IpcBridgeService.ActionQuit:
                    ShutdownApp();
                    break;
                case IpcBridgeService.ActionOpenAutoWatcher:
                case IpcBridgeService.ActionFocusWindow:
                    EnsureMainWindowShown(msg.SearchQuery);
                    break;
                case IpcBridgeService.ActionScanNow:
                    _ = Task.Run(() =>
                    {
                        if (_isEngineOwner || TryAcquireEngineOwnershipAndStart())
                        {
                            AutoWatch.ScanExistingFiles(null, specificRulesOnly: true);
                        }
                    });
                    break;
                case IpcBridgeService.ActionSetActive:
                    bool enable = !string.Equals(msg.Theme, "off", StringComparison.OrdinalIgnoreCase);
                    _ = Task.Run(() => SetWatchingEnabled(enable));
                    break;
            }
        });
    }

    internal void EnsureMainWindowShown(string? section)
    {
        if (!string.IsNullOrWhiteSpace(section)) _pendingSection = section;
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(this, Database, FileSystem, Undo, AutoWatch, RamGovernor);
            _mainWindow.Closed += OnMainWindowClosed;
            _mainWindow.Activate();
            return;
        }
        if (!string.IsNullOrWhiteSpace(section))
        {
            _mainWindow.NavigateToSectionFromHost(section);
        }
        _mainWindow.BringToFront();
    }

    internal void HideMainWindowToTray()
    {
        if (_mainWindow is null) return;
        if (!_noTray && _tray?.IsActive == true)
        {
            _mainWindow.Close(); // Triggers OnMainWindowClosed -> frees WebView2 RAM while tray & watcher stay alive
        }
        else if (_mainWindow.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p)
        {
            p.Minimize();
        }
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (_mainWindow is not null)
        {
            _mainWindow.Closed -= OnMainWindowClosed;
            _mainWindow = null;
        }

        if (_isShuttingDown || _noTray || !MinimizeToTray || _tray?.IsActive != true)
        {
            ShutdownApp();
            return;
        }

        // Trim managed & OS working set after WebView2 tears down so idle tray RAM stays tiny
        _ = Task.Run(() => RamGovernor.TrimMemory(evictThumbnailsFraction: 1.0));
    }

    internal void ShutdownApp()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;

        if (_ipcServer is not null)
        {
            _ipcServer.MessageReceived -= OnIpcMessageReceived;
            _ipcServer.Dispose();
            _ipcServer = null;
        }

        if (_mainWindow is not null)
        {
            _mainWindow.Closed -= OnMainWindowClosed;
            try { _mainWindow.Close(); } catch { }
            _mainWindow = null;
        }

        if (AutoWatch is not null)
        {
            AutoWatch.FileOrganized -= OnAutoWatchFileOrganized;
            AutoWatch.EnabledStateChanged -= OnAutoWatchEnabledChanged;
            AutoWatch.Dispose();
        }

        RamGovernor?.Dispose();
        _tray?.Dispose();
        _tray = null;

        try { _keepAliveWindow?.Close(); } catch { }
        _keepAliveWindow = null;

        if (_isEngineOwner)
        {
            _isEngineOwner = false;
            if (_engineMutexOwnerThreadId == Environment.CurrentManagedThreadId)
            {
                try { _engineMutex?.ReleaseMutex(); } catch { }
            }
        }
        _engineMutex?.Dispose();
        _engineMutex = null;

        if (_singleInstanceOwnerThreadId == Environment.CurrentManagedThreadId)
        {
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        Exit();
    }
}
