using Hydrogen.Core.Data;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI.Xaml;

namespace Hydrogen;

public partial class App : Application
{
    private Window? _mainWindow;
    private Mutex? _singleInstanceMutex;
    private bool _servicesInitialized;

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
        string? initialFolder = Environment.GetCommandLineArgs()
            .Skip(1)
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p));

        _singleInstanceMutex = new Mutex(initiallyOwned: true, "HydrogenSuite_Hydrogen_SingleInstance_v1", out bool isFirstInstance);
        if (!isFirstInstance)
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

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Environment.Exit(0);
            return;
        }

        EnsureServicesInitialized();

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
            initialFolder);

        _mainWindow.Closed += OnMainWindowClosed;
        _mainWindow.Activate();
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        PdfIndex.Dispose();
        AutoWatch.Dispose();
        RamGovernor.Dispose();
        Thumbnails.Dispose();
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }
}
