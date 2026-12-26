using Hydrogen.Core.Data;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Hydrogen;

public partial class App : Application
{
    private Window? _keepAliveWindow;
    private MainWindow? _mainWindow;
    private Mutex? _singleInstanceMutex;
    private IpcBridgeService? _ipcServer;
    private DispatcherQueue? _uiDispatcher;
    private PdfContentIndexService? _pdfIndex;
    private string? _forcedUiPhase;
    private bool _servicesInitialized;
    private volatile bool _isShuttingDown;
    private bool _autoWatchUserChangedDuringBoot;
    private bool _autoWatchDelegatedToStandalone;

    public DatabaseService Database { get; private set; } = null!;
    public FileSystemService FileSystem { get; private set; } = null!;
    public ShellThumbnailService Thumbnails { get; private set; } = null!;
    public RamGovernorService RamGovernor { get; private set; } = null!;
    public UndoService Undo { get; private set; } = null!;
    public AutoWatchService AutoWatch { get; private set; } = null!;
    public SpotlightSearchService Spotlight { get; private set; } = null!;
    public DuplicateFinderService DuplicateFinder { get; private set; } = null!;
    public PdfContentIndexService PdfIndex => _pdfIndex ??= new PdfContentIndexService(Database);
    public AppSettings Settings { get; private set; } = new();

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
            string logPath = Path.Combine(dir, "hydrogen_error.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {context}: {ex}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
            // Never throw while logging
        }
    }

    private void OnXamlUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogError("XamlUnhandledException", e.Exception);
    }

    private void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        LogError("DomainUnhandledException", e.ExceptionObject as Exception);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogError("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private void EnsureServicesInitialized()
    {
        if (_servicesInitialized) return;
        _servicesInitialized = true;

        Database = new DatabaseService();
        Database.Initialize();
        Settings = Database.LoadSettings();

        FileSystem = new FileSystemService();
        Thumbnails = new ShellThumbnailService();
        RamGovernor = new RamGovernorService(Thumbnails);
        RamGovernor.SetLimitMegabytes(Settings.RamLimitMb);
        Undo = new UndoService(Database, FileSystem);
        AutoWatch = new AutoWatchService(Database, FileSystem, Undo);
        AutoWatch.EnabledStateChanged += OnAutoWatchEnabledChanged;
        Spotlight = new SpotlightSearchService(Database, FileSystem);
        DuplicateFinder = new DuplicateFinderService();
        // PdfIndex is lazily initialized on first UI window / search call so headless --background skips native PDFium
    }

    private void OnAutoWatchEnabledChanged(object? sender, bool enabled)
    {
        _autoWatchUserChangedDuringBoot = true;
        Settings.AutoWatchEnabled = enabled;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs().Skip(1).ToList();
        bool isBackgroundMode = cmdArgs.Any(a =>
            a.Equals("--background", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--watch-only", StringComparison.OrdinalIgnoreCase));
        bool isQuitMode = cmdArgs.Any(a =>
            a.Equals("--quit", StringComparison.OrdinalIgnoreCase));

        foreach (var a in cmdArgs)
        {
            if (a.StartsWith("--ui-phase=", StringComparison.OrdinalIgnoreCase))
            {
                var phaseVal = a["--ui-phase=".Length..].Trim();
                if (phaseVal.Equals("v2", StringComparison.OrdinalIgnoreCase) ||
                    phaseVal.Equals("v2-classic", StringComparison.OrdinalIgnoreCase) ||
                    phaseVal.Equals("classic", StringComparison.OrdinalIgnoreCase))
                {
                    _forcedUiPhase = "v2-classic";
                }
                else if (phaseVal.Equals("v3", StringComparison.OrdinalIgnoreCase) ||
                         phaseVal.Equals("v3-beta", StringComparison.OrdinalIgnoreCase) ||
                         phaseVal.Equals("beta", StringComparison.OrdinalIgnoreCase))
                {
                    _forcedUiPhase = "v3-beta";
                }
            }
        }

        string? initialFolder = cmdArgs
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && !p.StartsWith('-') && Directory.Exists(p));

        if (isQuitMode)
        {
            try
            {
                IpcBridgeService.TrySendAsync(
                    IpcBridgeService.HydrogenPipeName,
                    new IpcBridgeMessage { Action = "Quit" },
                    timeoutMs: 650).GetAwaiter().GetResult();
            }
            catch
            {
                // Already stopped
            }
            Environment.Exit(0);
            return;
        }

        if (isBackgroundMode && (IpcBridgeService.IsAutoWatcherInstalled() || IpcBridgeService.IsAutoWatcherRunning()))
        {
            if (!IpcBridgeService.IsAutoWatcherRunning())
            {
                string? awExe = IpcBridgeService.ResolveCompanionExecutable("AutoWatcher", "AutoWatcher.exe");
                if (awExe is not null)
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = awExe,
                            Arguments = "--background",
                            WorkingDirectory = Path.GetDirectoryName(awExe) ?? Environment.CurrentDirectory,
                            UseShellExecute = false
                        });
                    }
                    catch { }
                }
            }
            Environment.Exit(0);
            return;
        }

        _singleInstanceMutex = new Mutex(initiallyOwned: true, "HydrogenSuite_Hydrogen_SingleInstance_v1", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            if (!isBackgroundMode)
            {
                var msg = string.IsNullOrWhiteSpace(initialFolder)
                    ? new IpcBridgeMessage { Action = IpcBridgeService.ActionFocusWindow }
                    : new IpcBridgeMessage { Action = IpcBridgeService.ActionRevealFolder, Paths = new[] { Path.GetFullPath(initialFolder) } };

                try
                {
                    IpcBridgeService.TrySendAsync(IpcBridgeService.HydrogenPipeName, msg, timeoutMs: 650)
                        .GetAwaiter()
                        .GetResult();
                }
                catch
                {
                    // Ignore if pipe closing
                }
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Environment.Exit(0);
            return;
        }

        _uiDispatcher = DispatcherQueue.GetForCurrentThread();
        EnsureServicesInitialized();

        // Keep-alive hidden host window (no WebView2) so Auto-Watcher stays alive after closing MainWindow
        _keepAliveWindow = new Window();
        _keepAliveWindow.AppWindow.Hide();

        _autoWatchDelegatedToStandalone = IpcBridgeService.IsAutoWatcherInstalled() || IpcBridgeService.IsAutoWatcherRunning();

        _ipcServer = new IpcBridgeService();
        _ipcServer.MessageReceived += OnIpcMessageReceived;
        var ipc = _ipcServer;
        var autoWatch = AutoWatch;
        bool autoWatchEnabled = Settings.AutoWatchEnabled;
        bool delegated = _autoWatchDelegatedToStandalone;
        _ = Task.Run(() =>
        {
            if (_isShuttingDown) return;
            if (!delegated && !_autoWatchUserChangedDuringBoot)
            {
                autoWatch.SetEnabled(autoWatchEnabled);
            }
            if (_isShuttingDown) return;
            ipc?.StartServer(IpcBridgeService.HydrogenPipeName);
        });

        if (!isBackgroundMode)
        {
            EnsureMainWindowShown(initialFolder);
        }
    }

    private void OnIpcMessageReceived(object? sender, IpcBridgeMessage msg)
    {
        if (_isShuttingDown || _uiDispatcher is null) return;
        _uiDispatcher.TryEnqueue(() =>
        {
            if (_isShuttingDown) return;

            if (string.Equals(msg.Action, "Quit", StringComparison.OrdinalIgnoreCase))
            {
                ShutdownApp();
                return;
            }

            switch (msg.Action)
            {
                case IpcBridgeService.ActionRevealFolder:
                    string? folder = msg.Paths.Length > 0 && Directory.Exists(msg.Paths[0]) ? msg.Paths[0] : null;
                    EnsureMainWindowShown(folder);
                    break;

                case IpcBridgeService.ActionFocusWindow:
                    EnsureMainWindowShown(null);
                    break;

                case IpcBridgeService.ActionThemeChanged:
                    // Accepted safely so UraniumDocs theme broadcasts never log unknown-action errors
                    break;
            }
        });
    }

    private void EnsureMainWindowShown(string? folderPath)
    {
        if (_mainWindow is null)
        {
            // Refresh settings from DB so latest changes are always reflected
            Settings = Database.LoadSettings();
            if (!string.IsNullOrWhiteSpace(_forcedUiPhase))
            {
                Settings.UiPhase = _forcedUiPhase;
            }
            RamGovernor.SetLimitMegabytes(Settings.RamLimitMb);

            _mainWindow = new MainWindow(
                Database,
                FileSystem,
                Thumbnails,
                RamGovernor,
                Undo,
                AutoWatch,
                Spotlight,
                DuplicateFinder,
                PdfIndex,
                Settings,
                folderPath);
            _mainWindow.Closed += OnMainWindowClosed;
            _mainWindow.Activate();
            return;
        }

        if (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath))
        {
            _mainWindow.RevealFolderFromHost(folderPath);
        }
        _mainWindow.BringWindowToFrontFromHost();
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (_mainWindow is not null)
        {
            _mainWindow.Closed -= OnMainWindowClosed;
            _mainWindow = null;
        }

        // If Auto-Watcher is delegated to standalone AutoWatcher app or paused, exit cleanly.
        // Otherwise keep the lightweight headless watcher process alive (WebView2 RAM is freed!).
        if (_isShuttingDown || _autoWatchDelegatedToStandalone || !AutoWatch.IsEnabled)
        {
            ShutdownApp();
        }
    }

    private void ShutdownApp()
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

        AutoWatch.EnabledStateChanged -= OnAutoWatchEnabledChanged;
        _pdfIndex?.Dispose();
        _pdfIndex = null;
        AutoWatch.Dispose();
        RamGovernor.Dispose();
        Thumbnails.Dispose();

        try { _keepAliveWindow?.Close(); } catch { }
        _keepAliveWindow = null;

        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        Exit();
    }
}
