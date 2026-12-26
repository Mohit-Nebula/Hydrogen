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
    private bool _servicesInitialized;
    private bool _isShuttingDown;

    public DatabaseService Database { get; private set; } = null!;
    public FileSystemService FileSystem { get; private set; } = null!;
    public ShellThumbnailService Thumbnails { get; private set; } = null!;
    public RamGovernorService RamGovernor { get; private set; } = null!;
    public UndoService Undo { get; private set; } = null!;
    public AutoWatchService AutoWatch { get; private set; } = null!;
    public SpotlightSearchService Spotlight { get; private set; } = null!;
    public DuplicateFinderService DuplicateFinder { get; private set; } = null!;
    public PdfContentIndexService PdfIndex { get; private set; } = null!;
    public AppSettings Settings { get; private set; } = new();

    public App()
    {
        InitializeComponent();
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
        Undo = new UndoService(Database, FileSystem);
        AutoWatch = new AutoWatchService(Database, FileSystem, Undo);
        Spotlight = new SpotlightSearchService(Database, FileSystem);
        DuplicateFinder = new DuplicateFinderService();
        PdfIndex = new PdfContentIndexService(Database);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs().Skip(1).ToList();
        bool isBackgroundMode = cmdArgs.Any(a =>
            a.Equals("--background", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--watch-only", StringComparison.OrdinalIgnoreCase));
        bool isQuitMode = cmdArgs.Any(a =>
            a.Equals("--quit", StringComparison.OrdinalIgnoreCase));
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

        _ipcServer = new IpcBridgeService();
        _ipcServer.MessageReceived += OnIpcMessageReceived;
        var ipc = _ipcServer;
        var autoWatch = AutoWatch;
        bool autoWatchEnabled = Settings.AutoWatchEnabled;
        _ = Task.Run(() =>
        {
            if (_isShuttingDown) return;
            autoWatch.SetEnabled(autoWatchEnabled);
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
            }
        });
    }

    private void EnsureMainWindowShown(string? folderPath)
    {
        if (_mainWindow is null)
        {
            // Refresh settings from DB so latest changes are always reflected
            Settings = Database.LoadSettings();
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

        // If Auto-Watcher is paused or we're shutting down explicitly, exit cleanly.
        // Otherwise keep the lightweight headless watcher process alive (WebView2 RAM is freed!).
        if (_isShuttingDown || !AutoWatch.IsEnabled)
        {
            ShutdownApp();
        }
    }

    private void ShutdownApp()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;

        _ipcServer?.Dispose();
        _ipcServer = null;

        try { _mainWindow?.Close(); } catch { }
        _mainWindow = null;

        PdfIndex.Dispose();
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
