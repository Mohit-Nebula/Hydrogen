using Hydrogen.Core.Data;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI.Xaml;

namespace UraniumDocs;

public partial class App : Application
{
    private Window? _mainWindow;
    private Mutex? _singleInstanceMutex;
    private bool _servicesInitialized;

    public DatabaseService Database { get; private set; } = null!;
    public PdfiumService Pdfium { get; private set; } = null!;
    public RamGovernorService RamGovernor { get; private set; } = null!;
    public PdfContentIndexService PdfIndex { get; private set; } = null!;
    public StudyTimerService StudyTimer { get; private set; } = null!;
    public PdfFileAssociationService FileAssociation { get; private set; } = null!;
    public AppSettings Settings { get; private set; } = new();
    public UraniumDocsPreferences UraniumPreferences { get; private set; } = new();

    public App()
    {
        UnhandledException += OnAppUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        InitializeComponent();
    }

    private void EnsureServicesInitialized()
    {
        if (_servicesInitialized) return;
        _servicesInitialized = true;

        Database = new DatabaseService();
        Database.Initialize();
        Settings = Database.LoadSettings();
        UraniumPreferences = Database.LoadUraniumPreferences();

        Pdfium = new PdfiumService();
        PdfIndex = new PdfContentIndexService(Database);
        StudyTimer = new StudyTimerService();
        FileAssociation = new PdfFileAssociationService();
        RamGovernor = new RamGovernorService(
            evictCacheCallback: fraction => Pdfium.EvictThumbnailCache(fraction),
            cacheStatsProvider: () => (0, 0));
    }

    private static void LogFatalException(string source, Exception? ex)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Hydrogen");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "uranium_startup_error.log");
            string text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}\r\n\r\n";
            File.AppendAllText(logPath, text);
        }
        catch
        {
            // Ignore logging failures
        }
    }

    private void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogFatalException("XamlUnhandledException", e.Exception);
    }

    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        LogFatalException("DomainUnhandledException", e.ExceptionObject as Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var rawArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
        int? targetPage = null;
        string? searchQuery = null;
        var pdfList = new List<string>();

        foreach (var arg in rawArgs)
        {
            if (string.IsNullOrWhiteSpace(arg)) continue;
            if (string.Equals(arg, "--resume-state", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (arg.StartsWith("--page=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(arg.Substring(7), out int p))
            {
                targetPage = Math.Max(0, p);
            }
            else if (arg.StartsWith("--search=", StringComparison.OrdinalIgnoreCase))
            {
                searchQuery = arg.Substring(9).Trim('"');
            }
            else if (arg.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && File.Exists(arg))
            {
                pdfList.Add(Path.GetFullPath(arg));
            }
        }

        var cliPaths = pdfList.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        _singleInstanceMutex = new Mutex(initiallyOwned: true, "HydrogenSuite_UraniumDocs_SingleInstance_v1", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            var msg = cliPaths.Length > 0
                ? new IpcBridgeMessage
                {
                    Action = IpcBridgeService.ActionOpenPdfs,
                    Paths = cliPaths,
                    TargetPageIndex = targetPage,
                    SearchQuery = searchQuery
                }
                : new IpcBridgeMessage
                {
                    Action = IpcBridgeService.ActionFocusWindow
                };

            try
            {
                IpcBridgeService.TrySendAsync(IpcBridgeService.UraniumDocsPipeName, msg, timeoutMs: 750)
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

        try
        {
            EnsureServicesInitialized();

            _mainWindow = new MainWindow(
                Database,
                Pdfium,
                RamGovernor,
                PdfIndex,
                StudyTimer,
                FileAssociation,
                Settings,
                UraniumPreferences,
                cliPaths,
                targetPage,
                searchQuery);
            _mainWindow.Closed += OnMainWindowClosed;
            _mainWindow.Activate();
        }
        catch (Exception ex)
        {
            LogFatalException("OnLaunched", ex);
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            throw;
        }
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        StudyTimer.Dispose();
        PdfIndex.Dispose();
        RamGovernor.Dispose();
        Pdfium.Dispose();
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }
}
