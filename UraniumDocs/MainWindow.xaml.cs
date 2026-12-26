using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Hydrogen.Core.Data;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UraniumDocs.Controls;
using UraniumDocs.Models;
using UraniumDocs.Themes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;

namespace UraniumDocs;

public sealed partial class MainWindow : Window
{
    private readonly DatabaseService _database;
    private readonly PdfiumService _pdfium;
    private readonly RamGovernorService _ramGovernor;
    private readonly PdfContentIndexService _pdfIndex;
    private readonly PdfFileAssociationService _fileAssociation;
    private readonly FileSystemService _fileSystem = new();
    private readonly IpcBridgeService _ipcServer = new();
    private readonly AppSettings _settings;
    private readonly UraniumDocsPreferences _prefs;

    private readonly Stack<ClosedPdfTabEntry> _closedTabs = new();
    private readonly DispatcherTimer _autoHibernateTimer = new();

    private PdfViewportControl _activePane;
    private PdfTabSession? _primaryTab;
    private PdfTabSession? _secondaryTab;
    private bool _isSplitView;
    private bool _isSidebarOpen = true;
    private bool _isHomeViewVisible = true;
    private bool _isNotesOpen;
    private bool _isZenMode;
    private bool _wasMaximizedBeforeZen;
    private bool _isEditStripOpen;
    private bool _isDarkInvert;
    private bool _isWarmTint;
    private bool _suppressUiEvents;
    private bool _suppressSplitSelection;
    private bool _suppressNotesSave;
    private bool _forceCloseConfirmed;
    private bool _closingPromptOpen;
    private bool _isWindowClosed;
    private int _primaryActivationSeq;
    private int _secondaryActivationSeq;
    private string _activeSidebarTab = "folders";
    private string _activeSettingsTab = "appearance";
    private string _selectedFolderIcon = "⚛️";

    private PdfEditorTool _activeTool = PdfEditorTool.Select;
    private int _activeColorIndex;
    private float _strokeWidthPt = 2.5f;
    private float _highlighterWidthPt = 18f;
    private float _freeTextFontSizePt = 14f;
    private bool _suppressAnnotSizeEvent;
    private bool _annotPopupPlaced;
    private bool _isDraggingAnnotPopup;
    private uint _annotDragPointerId;
    private Windows.Foundation.Point _annotDragStartRoot;
    private double _annotDragStartLeft;
    private double _annotDragStartTop;
    private double _annotPopupLeft;
    private double _annotPopupTop;

    private static readonly string TempEditsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Hydrogen",
        "TempEdits");

    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _librarySearchDebounceCts;
    private CancellationTokenSource? _stateSaveCts;
    private CancellationTokenSource? _notesSaveCts;
    private IReadOnlyList<PdfSearchMatch> _searchMatches = Array.Empty<PdfSearchMatch>();
    private int _activeMatchIndex = -1;

    public MainWindow(
        DatabaseService database,
        PdfiumService pdfium,
        RamGovernorService ramGovernor,
        PdfContentIndexService pdfIndex,
        PdfFileAssociationService fileAssociation,
        AppSettings settings,
        UraniumDocsPreferences prefs,
        string[] initialPdfPaths,
        int? initialTargetPageIndex = null,
        string? initialSearchQuery = null)
    {
        _database = database;
        _pdfium = pdfium;
        _ramGovernor = ramGovernor;
        _pdfIndex = pdfIndex;
        _fileAssociation = fileAssociation;
        _settings = settings.Clone();
        _prefs = prefs.Clone();

        SyncEyeCareFlagsFromReadingMode();
        CleanupStaleTempSnapshots();

        Theme = new ThemeState();
        InitializeComponent();
        InitializeBetaCatalog();

        if (!string.Equals(_prefs.UiPhase, "classic", StringComparison.OrdinalIgnoreCase) && !_prefs.BetaThemeInitialized)
        {
            _prefs.UiPhase = "tools-hub";
            _prefs.BetaThemeInitialized = true;
            _prefs.ThemeId = "ilovepdf-light";
            _prefs.AccentId = "ilovepdf-red";
            _prefs.BackdropMaterial = "solid";
            _prefs.PopupGlowEnabled = false;
            _database.SaveUraniumPreferences(_prefs);
        }

        _activePane = PrimaryPdfPane;
        _ramGovernor.SetLimitMegabytes(_prefs.RamLimitMb);
        PrimaryPdfPane.Initialize(_pdfium, Theme);
        SecondaryPdfPane.Initialize(_pdfium, Theme);
        PrimaryPdfPane.SetTileRenderThreshold(_prefs.TileRenderThreshold);
        SecondaryPdfPane.SetTileRenderThreshold(_prefs.TileRenderThreshold);

        WirePaneEvents(PrimaryPdfPane);
        WirePaneEvents(SecondaryPdfPane);

        ConfigureWindow();
        HookEvents();

        ApplyThemeAndBackdrop();
        UpdateEyeCareButtonVisuals();
        UpdateSettingsVisuals();
        UpdateEditToolbarVisuals();
        UpdateSidebarTabVisuals();
        UpdateWorkspaceVisibility();
        UpdateMemoryTelemetry(_ramGovernor.GetMemoryStats());

        _ = Task.Run(() => _ipcServer.StartServer(IpcBridgeService.UraniumDocsPipeName));

        DispatcherQueue.TryEnqueue(() =>
        {
            UpdatePdfIndexStatsLabel();
            UpdateDefaultPdfStatusUi();
            RefreshChapterFolders();
            RefreshRecentPdfs();
            UpdateTitleBarPassthroughRegions();
        });

        if (initialPdfPaths.Length > 0)
        {
            _ = OpenPdfFilesAsync(initialPdfPaths, initialTargetPageIndex, initialSearchQuery);
        }
    }

    public ThemeState Theme { get; }
    public ObservableCollection<PdfTabSession> Tabs { get; } = new();
    public ObservableCollection<QuickSwitcherItem> QuickSwitcherResults { get; } = new();
    public ObservableCollection<ChapterFolderViewItem> ChapterFolders { get; } = new();
    public ObservableCollection<PdfThumbnailItem> SidebarThumbnails { get; } = new();
    public ObservableCollection<PdfTocNode> TocRootNodes { get; } = new();
    public ObservableCollection<PdfBookmarkEntry> BookmarkItems { get; } = new();
    public ObservableCollection<PdfAnnotationViewItem> AnnotationItems { get; } = new();
    public ObservableCollection<PageOrganizerItem> OrganizerItems { get; } = new();
    public ObservableCollection<PdfContentSearchResult> LibrarySearchResults { get; } = new();
    public ObservableCollection<RecentPdfViewItem> RecentPdfs { get; } = new();

    private void ConfigureWindow()
    {
        try
        {
            AppWindow.Resize(new SizeInt32(1320, 840));
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "UraniumDocs.ico");
            if (File.Exists(icoPath))
            {
                AppWindow.SetIcon(icoPath);
            }
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TopTabStripRow);
            AppWindow.Changed += OnAppWindowChanged;
            AppWindow.Closing += OnAppWindowClosingAsync;
        }
        catch
        {
            // Ignore
        }
    }

    private void HookEvents()
    {
        _ramGovernor.MemoryUpdated += OnMemoryUpdated;
        _ipcServer.MessageReceived += OnIpcMessageReceived;
        _pdfIndex.IndexUpdated += OnPdfIndexUpdated;
        Tabs.CollectionChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateTabStripScrollButtons();
            UpdateTitleBarPassthroughRegions();
        });

        _autoHibernateTimer.Interval = TimeSpan.FromSeconds(5);
        _autoHibernateTimer.Tick += OnAutoHibernateTimerTick;
        _autoHibernateTimer.Start();

        // Intercept wheel events even when hovered directly over tab buttons inside the ScrollViewer
        TabStripScrollViewer.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnTabStripPointerWheelChanged),
            handledEventsToo: true);

        Closed += OnWindowClosed;
    }

    private void OnPdfIndexUpdated(object? sender, string filePath)
    {
        DispatcherQueue.TryEnqueue(UpdatePdfIndexStatsLabel);
    }

    private void WirePaneEvents(PdfViewportControl pane)
    {
        pane.Activated += (_, _) => SetActivePane(pane);
        pane.ToggleAnnotateModeRequested += (_, _) =>
        {
            SetActivePane(pane);
            OnToggleEditStripClick(this, new RoutedEventArgs());
        };
        pane.AnnotationToolRequested += (_, tool) =>
        {
            SetActivePane(pane);
            _activeTool = tool;
            SyncEditorOptionsToPanes();
            UpdateEditToolbarVisuals();
        };
        pane.PageOrZoomChanged += (_, _) =>
        {
            if (ReferenceEquals(pane, _activePane))
            {
                SyncToolbarFromActivePane();
            }
            else if (ReferenceEquals(pane, SecondaryPdfPane) && _isSplitView)
            {
                SyncSplitPaneHeader();
            }
            ScheduleSaveReadingStates();
        };
        pane.ZoomDeltaRequested += (_, dir) =>
        {
            SetActivePane(pane);
            AdjustZoom(dir * _settings.PdfZoomStep);
        };
        pane.StatusMessage += (_, msg) => StatusText.Text = msg;
        pane.AnnotationsModified += (_, _) =>
        {
            if (ReferenceEquals(pane, _activePane) && pane.Session is { } s)
            {
                _ = RefreshAnnotationsSidebarAsync(s);
            }
        };
    }

    // =========================================================================
    // Opening PDFs (CLI, Multi-File Picker, Drag & Drop, Recent, Reopen)
    // =========================================================================

    private async void OnOpenPdfClick(object sender, RoutedEventArgs e)
    {
        _ramGovernor.NotifyUserActivity();
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".pdf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var files = await picker.PickMultipleFilesAsync();
            if (files is not null && files.Count > 0)
            {
                await OpenPdfFilesAsync(files.Select(f => f.Path).ToArray());
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open PDF picker: {ex.Message}";
        }
    }

    private void OnRecentPdfClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is RecentPdfViewItem item && File.Exists(item.FilePath))
        {
            _ = OpenPdfFilesAsync(new[] { item.FilePath });
        }
    }

    private void OnRootDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Open PDF(s) in Uranium Docs";
            DropOverlay.Visibility = Visibility.Visible;
        }
    }

    private void OnRootDragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void OnRootDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var items = await e.DataView.GetStorageItemsAsync();
        var pdfs = items
            .OfType<StorageFile>()
            .Where(f => f.Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Path)
            .ToArray();

        if (pdfs.Length > 0)
        {
            if (BetaToolOverlay.Visibility == Visibility.Visible)
            {
                await AddFilesToBetaToolAsync(pdfs);
            }
            else
            {
                await OpenPdfFilesAsync(pdfs);
            }
        }
    }

    public async Task OpenPdfFilesAsync(
        IReadOnlyList<string> paths,
        int? targetPageIndex = null,
        string? searchQuery = null,
        bool queueRemainingHibernated = false)
    {
        PdfTabSession? firstOpened = null;

        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(rawPath);
            _pdfIndex.EnqueueFile(fullPath);

            var existing = Tabs.FirstOrDefault(t => string.Equals(t.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (firstOpened is null && targetPageIndex.HasValue && targetPageIndex.Value >= 0)
                {
                    existing.CurrentPageIndex = targetPageIndex.Value;
                    existing.ScrollOffsetY = 0;
                    existing.ScrollOffsetRatio = 0;
                }
                firstOpened ??= existing;
                continue;
            }

            var saved = _database.GetPdfReadingState(fullPath);
            int startPage = firstOpened is null && targetPageIndex.HasValue && targetPageIndex.Value >= 0
                ? targetPageIndex.Value
                : saved?.LastPageIndex ?? 0;
            double startScrollY = firstOpened is null && targetPageIndex.HasValue && targetPageIndex.Value >= 0
                ? 0
                : saved?.ScrollOffsetY ?? 0;
            double startScrollRatio = firstOpened is null && targetPageIndex.HasValue && targetPageIndex.Value >= 0
                ? 0
                : saved?.ScrollOffsetRatio ?? 0;

            var session = new PdfTabSession
            {
                FilePath = fullPath,
                Title = Path.GetFileNameWithoutExtension(fullPath),
                CurrentPageIndex = startPage,
                TotalPages = saved?.TotalPages ?? 0,
                ZoomPercent = saved?.ZoomPercent ?? _settings.DefaultPdfZoom,
                ZoomMode = saved?.ZoomMode ?? PdfZoomMode.FitWidth,
                ScrollOffsetY = startScrollY,
                ScrollOffsetRatio = startScrollRatio,
                IsSleeping = true,
                Theme = Theme
            };

            Tabs.Add(session);
            firstOpened ??= session;
        }

        if (firstOpened is not null)
        {
            if (targetPageIndex.HasValue && targetPageIndex.Value >= 0)
            {
                firstOpened.CurrentPageIndex = targetPageIndex.Value;
                firstOpened.ScrollOffsetY = 0;
                firstOpened.ScrollOffsetRatio = 0;
            }

            _isHomeViewVisible = false;
            await ActivateTabAsync(firstOpened, _activePane);

            if (targetPageIndex.HasValue && targetPageIndex.Value >= 0)
            {
                _activePane.JumpToPage(targetPageIndex.Value);
            }

            if (!string.IsNullOrWhiteSpace(searchQuery))
            {
                OpenFindBar();
                FindBox.Text = searchQuery;
            }

            if (queueRemainingHibernated && paths.Count > 1)
            {
                StatusText.Text = $"Opened {firstOpened.Title}; queued {paths.Count - 1} tab(s) hibernated (💤)";
            }
        }

        RefreshSplitDocSelector();
        UpdateWorkspaceVisibility();
    }

    private async void OnReopenClosedTabClick(object sender, RoutedEventArgs e) => await ReopenLastClosedTabAsync();

    private async Task ReopenLastClosedTabAsync()
    {
        if (_closedTabs.Count == 0) return;

        var entry = _closedTabs.Pop();
        UpdateReopenButtonVisibility();

        if (!File.Exists(entry.FilePath))
        {
            StatusText.Text = $"File no longer exists: {Path.GetFileName(entry.FilePath)}";
            return;
        }

        var existing = Tabs.FirstOrDefault(t => string.Equals(t.FilePath, entry.FilePath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            _isHomeViewVisible = false;
            await ActivateTabAsync(existing, _activePane);
            return;
        }

        var session = new PdfTabSession
        {
            FilePath = entry.FilePath,
            Title = entry.Title,
            CurrentPageIndex = entry.CurrentPageIndex,
            ScrollOffsetY = entry.ScrollOffsetY,
            ScrollOffsetRatio = entry.ScrollOffsetRatio,
            ZoomPercent = entry.ZoomPercent,
            ZoomMode = entry.ZoomMode,
            TotalPages = entry.TotalPages,
            IsSleeping = true,
            Theme = Theme
        };

        Tabs.Add(session);
        _isHomeViewVisible = false;
        await ActivateTabAsync(session, _activePane);
        RefreshSplitDocSelector();
        StatusText.Text = $"Reopened {session.Title} at Page {session.CurrentPageIndex + 1}";
    }

    private void UpdateReopenButtonVisibility()
    {
        BtnReopenClosed.Visibility = _closedTabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // =========================================================================
    // Smart Tab Hibernation & Activation (~50 KB sleeping, configurable idle)
    // =========================================================================

    private async Task ActivateTabAsync(PdfTabSession tab, PdfViewportControl targetPane)
    {
        _ramGovernor.NotifyUserActivity();

        if (targetPane.Session is { } previous)
        {
            PersistTabReadingState(previous);
        }

        foreach (var t in Tabs)
        {
            t.IsActive = false;
        }

        if (ReferenceEquals(targetPane, SecondaryPdfPane) && _isSplitView)
        {
            _secondaryTab = tab;
        }
        else
        {
            _primaryTab = tab;
            _activePane = PrimaryPdfPane;
        }

        int seq = ReferenceEquals(targetPane, SecondaryPdfPane)
            ? ++_secondaryActivationSeq
            : ++_primaryActivationSeq;

        if (_primaryTab is not null) _primaryTab.IsActive = true;
        if (_isSplitView && _secondaryTab is not null) _secondaryTab.IsActive = true;

        tab.LastActivatedUtc = DateTime.UtcNow;

        if (tab.DocumentHandle == IntPtr.Zero)
        {
            try
            {
                StatusText.Text = $"Waking {tab.Title}...";
                bool usingSnapshot = !string.IsNullOrWhiteSpace(tab.HibernatedSnapshotPath) && File.Exists(tab.HibernatedSnapshotPath);
                string sourceToOpen = usingSnapshot ? tab.HibernatedSnapshotPath! : tab.FilePath;

                IntPtr handle;
                int count;
                try
                {
                    (handle, count, _, _) = await _pdfium.OpenDocumentAsync(sourceToOpen);
                }
                catch when (usingSnapshot && File.Exists(tab.FilePath))
                {
                    // Fall back cleanly to original PDF if temporary snapshot became unreadable
                    DeleteTabTempSnapshot(tab);
                    (handle, count, _, _) = await _pdfium.OpenDocumentAsync(tab.FilePath);
                }

                // Abort cleanly if a newer tab activation superseded this one while PDFium opened
                bool isStillTarget = ReferenceEquals(targetPane, SecondaryPdfPane)
                    ? seq == _secondaryActivationSeq && _isSplitView && ReferenceEquals(_secondaryTab, tab)
                    : seq == _primaryActivationSeq && ReferenceEquals(_primaryTab, tab);

                if (!isStillTarget || _isWindowClosed)
                {
                    if (!Tabs.Contains(tab) || (!ReferenceEquals(tab, _primaryTab) && !(_isSplitView && ReferenceEquals(tab, _secondaryTab))))
                    {
                        await _pdfium.CloseDocumentAsync(handle);
                    }
                    else
                    {
                        tab.DocumentHandle = handle;
                        tab.TotalPages = count;
                        tab.IsSleeping = false;
                    }
                    return;
                }

                tab.DocumentHandle = handle;
                tab.TotalPages = count;
                tab.CurrentPageIndex = Math.Clamp(tab.CurrentPageIndex, 0, Math.Max(0, count - 1));
                tab.IsSleeping = false;
            }
            catch (Exception ex)
            {
                tab.IsSleeping = true;
                StatusText.Text = $"Failed to open {tab.Title}: {ex.Message}";
                return;
            }
        }
        else
        {
            tab.IsSleeping = false;
        }

        _isHomeViewVisible = false;
        UpdateWorkspaceVisibility();
        RootGrid.UpdateLayout();

        await targetPane.LoadSessionAsync(tab, _settings.ReadingMode);

        // Verify this activation is still current after loading page sizes
        bool stillCurrent = ReferenceEquals(targetPane, SecondaryPdfPane)
            ? seq == _secondaryActivationSeq && _isSplitView && ReferenceEquals(_secondaryTab, tab)
            : seq == _primaryActivationSeq && ReferenceEquals(_primaryTab, tab);
        if (!stillCurrent || _isWindowClosed) return;

        // Honor RAM limit & hibernate excess background tabs without premature eviction under 300 MB default
        bool overLimit = _ramGovernor.GetMemoryStats().PrivateWorkingSetBytes > _ramGovernor.AutoEvictLimitBytes;
        if (overLimit || (_prefs.AutoHibernateSeconds > 0 && _prefs.AutoHibernateSeconds <= 15))
        {
            await HibernateInactiveTabsAsync();
        }
        else if (_prefs.AutoHibernateSeconds > 0)
        {
            // Keep up to 2 background handles awake while under the configured RAM limit for instant switching
            await HibernateExcessBackgroundTabsAsync(maxAwakeBackground: 2);
        }

        if (ReferenceEquals(targetPane, _activePane))
        {
            await RefreshSidebarForSessionAsync(tab);
            LoadNotesForSession(tab);
            SyncToolbarFromActivePane();
            ClearSearchHighlights();
        }
        else if (_isSplitView)
        {
            SyncSplitPaneHeader();
        }

        StatusText.Text = $"Ready • {tab.Title} ({tab.TotalPages} pg)";
        UpdateMemoryTelemetry(_ramGovernor.GetMemoryStats());
        ScrollActiveTabIntoView(tab);
        UpdateTabStripScrollButtons();
    }

    private bool IsTabBoundToViewport(PdfTabSession tab)
        => ReferenceEquals(tab, _primaryTab)
           || (_isSplitView && ReferenceEquals(tab, _secondaryTab))
           || ReferenceEquals(tab, PrimaryPdfPane.Session)
           || ReferenceEquals(tab, SecondaryPdfPane.Session);

    private async Task HibernateTabAsync(PdfTabSession tab)
    {
        if (tab.DocumentHandle == IntPtr.Zero || IsTabBoundToViewport(tab)) return;

        PersistTabReadingState(tab);

        if (tab.IsDirty)
        {
            try
            {
                Directory.CreateDirectory(TempEditsDirectory);
                string snapshotPath = Path.Combine(TempEditsDirectory, $"{tab.Id:N}.pdf");
                await _pdfium.SaveDocumentToFileAsync(tab.DocumentHandle, snapshotPath);
                tab.HibernatedSnapshotPath = snapshotPath;
            }
            catch
            {
                // Keep sleeping gracefully even if temp write failed
            }
        }

        // Re-check after async snapshot save so we never close a handle that became active mid-save
        if (tab.DocumentHandle == IntPtr.Zero || IsTabBoundToViewport(tab)) return;

        var handle = tab.DocumentHandle;
        tab.DocumentHandle = IntPtr.Zero;
        tab.IsSleeping = true;
        await _pdfium.CloseDocumentAsync(handle);
    }

    private async Task HibernateInactiveTabsAsync()
    {
        foreach (var tab in Tabs.ToList())
        {
            bool neededInPrimary = ReferenceEquals(tab, _primaryTab);
            bool neededInSecondary = _isSplitView && ReferenceEquals(tab, _secondaryTab);

            if (!neededInPrimary && !neededInSecondary && tab.DocumentHandle != IntPtr.Zero)
            {
                await HibernateTabAsync(tab);
            }
        }
    }

    private async Task HibernateExcessBackgroundTabsAsync(int maxAwakeBackground)
    {
        var awakeBackground = Tabs
            .Where(t => !ReferenceEquals(t, _primaryTab)
                        && !(_isSplitView && ReferenceEquals(t, _secondaryTab))
                        && t.DocumentHandle != IntPtr.Zero)
            .OrderByDescending(t => t.LastActivatedUtc)
            .Skip(maxAwakeBackground)
            .ToList();

        foreach (var tab in awakeBackground)
        {
            await HibernateTabAsync(tab);
        }
    }

    private async void OnAutoHibernateTimerTick(object? sender, object e)
    {
        if (_prefs.AutoHibernateSeconds <= 0 || Tabs.Count <= 1) return;

        var cutoff = DateTime.UtcNow.AddSeconds(-_prefs.AutoHibernateSeconds);
        var staleTabs = Tabs
            .Where(t => !ReferenceEquals(t, _primaryTab)
                        && !(_isSplitView && ReferenceEquals(t, _secondaryTab))
                        && t.DocumentHandle != IntPtr.Zero
                        && t.LastActivatedUtc <= cutoff)
            .ToList();

        if (staleTabs.Count == 0) return;

        try
        {
            foreach (var tab in staleTabs)
            {
                await HibernateTabAsync(tab);
            }

            UpdateMemoryTelemetry(_ramGovernor.GetMemoryStats());
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Auto-hibernate warning: {ex.Message}";
        }
    }

    private async void OnHibernateSingleTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is Guid id)
        {
            var tab = Tabs.FirstOrDefault(t => t.Id == id);
            if (tab is not null && !ReferenceEquals(tab, _primaryTab) && !(_isSplitView && ReferenceEquals(tab, _secondaryTab)))
            {
                await HibernateTabAsync(tab);
                UpdateMemoryTelemetry(_ramGovernor.GetMemoryStats());
                StatusText.Text = $"💤 Hibernated {tab.Title}";
            }
        }
    }

    private async void OnHibernateAllBackgroundClick(object sender, RoutedEventArgs e)
    {
        int before = Tabs.Count(t => !t.IsSleeping);
        await HibernateInactiveTabsAsync();
        var afterStats = await Task.Run(() => _ramGovernor.TrimMemory(evictThumbnailsFraction: 0.35));
        UpdateMemoryTelemetry(afterStats);
        int hibernatedNow = Math.Max(0, before - Tabs.Count(t => !t.IsSleeping));
        StatusText.Text = hibernatedNow > 0
            ? $"💤 Hibernated {hibernatedNow} background tab(s) • {afterStats.PrivateWorkingSetMegabytes:0.0} MB"
            : "All background tabs already hibernated";
    }

    private async Task CloseTabAsync(PdfTabSession tab, bool bypassDirtyPrompt = false)
    {
        if (!bypassDirtyPrompt && tab.IsDirty)
        {
            if (_prefs.AutoReplaceAndRecycleOnExit)
            {
                bool autoSaved = await SaveDocumentAsync(tab, moveOldToRecycleBin: true, reopenAfterSave: false);
                if (!autoSaved)
                {
                    var fallback = await PromptSaveDirtyTabAsync(tab);
                    if (fallback == ContentDialogResult.None) return;
                    if (fallback == ContentDialogResult.Primary)
                    {
                        bool retrySaved = await SaveDocumentAsync(tab, moveOldToRecycleBin: true, reopenAfterSave: false);
                        if (!retrySaved) return;
                    }
                }
            }
            else
            {
                var choice = await PromptSaveDirtyTabAsync(tab);
                if (choice == ContentDialogResult.None) return;
                if (choice == ContentDialogResult.Primary)
                {
                    bool saved = await SaveDocumentAsync(tab, moveOldToRecycleBin: false, reopenAfterSave: false);
                    if (!saved) return;
                }
            }
        }

        PersistTabReadingState(tab);

        _closedTabs.Push(new ClosedPdfTabEntry
        {
            FilePath = tab.FilePath,
            Title = tab.Title,
            CurrentPageIndex = tab.CurrentPageIndex,
            ScrollOffsetY = tab.ScrollOffsetY,
            ScrollOffsetRatio = tab.ScrollOffsetRatio,
            ZoomPercent = tab.ZoomPercent,
            ZoomMode = tab.ZoomMode,
            TotalPages = tab.TotalPages
        });
        UpdateReopenButtonVisibility();

        if (ReferenceEquals(tab, _activePane.Session))
        {
            ClearSearchHighlights();
        }
        if (ReferenceEquals(tab, _primaryTab)) PrimaryPdfPane.ClearDocument();
        if (ReferenceEquals(tab, _secondaryTab)) SecondaryPdfPane.ClearDocument();

        if (tab.DocumentHandle != IntPtr.Zero)
        {
            var handle = tab.DocumentHandle;
            tab.DocumentHandle = IntPtr.Zero;
            await _pdfium.CloseDocumentAsync(handle);
        }

        DeleteTabTempSnapshot(tab);

        int idx = Tabs.IndexOf(tab);
        Tabs.Remove(tab);

        if (ReferenceEquals(tab, _secondaryTab))
        {
            _secondaryTab = null;
        }

        if (ReferenceEquals(tab, _primaryTab))
        {
            _primaryTab = Tabs.Count > 0 ? Tabs[Math.Clamp(idx, 0, Tabs.Count - 1)] : null;
            if (_primaryTab is not null)
            {
                await ActivateTabAsync(_primaryTab, PrimaryPdfPane);
            }
            else
            {
                SidebarThumbnails.Clear();
                TocRootNodes.Clear();
                BookmarkItems.Clear();
                AnnotationItems.Clear();
                RefreshRecentPdfs();
                RefreshChapterFolders();
            }
        }

        RefreshSplitDocSelector();
        UpdateWorkspaceVisibility();
        UpdateMemoryTelemetry(_ramGovernor.GetMemoryStats());
    }

    private void PersistTabReadingState(PdfTabSession tab)
    {
        if (string.IsNullOrWhiteSpace(tab.FilePath)) return;

        _database.SavePdfReadingState(new PdfReadingState
        {
            FilePath = tab.FilePath,
            LastPageIndex = tab.CurrentPageIndex,
            ZoomPercent = tab.ZoomPercent,
            ZoomMode = tab.ZoomMode,
            ScrollOffsetY = tab.ScrollOffsetY,
            ScrollOffsetRatio = tab.ScrollOffsetRatio,
            TotalPages = tab.TotalPages
        });
    }

    private static void CancelSafely(ref CancellationTokenSource? slot)
    {
        var old = Interlocked.Exchange(ref slot, null);
        if (old is null) return;
        try { old.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void ScheduleSaveReadingStates()
    {
        CancelSafely(ref _stateSaveCts);
        var cts = new CancellationTokenSource();
        _stateSaveCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                if (_primaryTab is not null) PersistTabReadingState(_primaryTab);
                if (_isSplitView && _secondaryTab is not null) PersistTabReadingState(_secondaryTab);
            }
            catch (OperationCanceledException)
            {
                // Debounced
            }
            finally
            {
                Interlocked.CompareExchange(ref _stateSaveCts, null, cts);
                cts.Dispose();
            }
        });
    }

    private void SetActivePane(PdfViewportControl pane)
    {
        if (ReferenceEquals(_activePane, pane)) return;
        _activePane = pane;
        PrimaryPdfPane.SetActiveBorder(ReferenceEquals(pane, PrimaryPdfPane), _isSplitView);
        SecondaryPdfPane.SetActiveBorder(ReferenceEquals(pane, SecondaryPdfPane), _isSplitView);

        if (pane.Session is { } session)
        {
            _ = RefreshSidebarForSessionAsync(session);
            LoadNotesForSession(session);
        }
        SyncToolbarFromActivePane();
    }

    private void UpdateWorkspaceVisibility()
    {
        bool hasTabs = Tabs.Count > 0;
        bool showReader = hasTabs && !_isHomeViewVisible;
        ReadersHost.Visibility = showReader ? Visibility.Visible : Visibility.Collapsed;
        StartViewPanel.Visibility = showReader ? Visibility.Collapsed : Visibility.Visible;
        BtnHomeBackToReader.Visibility = hasTabs ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = _isSidebarOpen && !_isZenMode ? new GridLength(276) : new GridLength(0);
        NotesDrawerColumn.Width = _isNotesOpen && !_isZenMode && showReader ? new GridLength(296) : new GridLength(0);

        HomeNavBtn.Background = !showReader ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        HomeNavBtn.BorderBrush = !showReader ? Theme.AccentBorderBrush : new SolidColorBrush(Colors.Transparent);
        HomeNavBtn.BorderThickness = new Thickness(1);
    }

    // =========================================================================
    // Tab Strip & Quick Switcher (Ctrl+K / Ctrl+Shift+A)
    // =========================================================================

    private void OnGoHomeClick(object sender, RoutedEventArgs e)
    {
        if (Tabs.Count > 0)
        {
            _isHomeViewVisible = !_isHomeViewVisible;
        }
        else
        {
            _isHomeViewVisible = true;
        }
        if (_isHomeViewVisible)
        {
            RefreshRecentPdfs();
            RefreshChapterFolders();
        }
        UpdateWorkspaceVisibility();
    }

    private void OnBackToReaderClick(object sender, RoutedEventArgs e)
    {
        if (Tabs.Count == 0) return;
        _isHomeViewVisible = false;
        UpdateWorkspaceVisibility();
    }

    private void OnSelectTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is Guid id)
        {
            var tab = Tabs.FirstOrDefault(t => t.Id == id);
            if (tab is not null)
            {
                _ = ActivateTabAsync(tab, _activePane);
            }
        }
    }

    private void OnTopTabStripRowSizeChanged(object sender, SizeChangedEventArgs e)
        => ScheduleUpdateTitleBarPassthrough();

    private void OnTopRightControlsSizeChanged(object sender, SizeChangedEventArgs e)
        => ScheduleUpdateTitleBarPassthrough();

    private void ScheduleUpdateTitleBarPassthrough()
    {
        if (_isWindowClosed) return;
        DispatcherQueue.TryEnqueue(UpdateTitleBarPassthroughRegions);
    }

    private void UpdateTitleBarPassthroughRegions()
    {
        if (_isWindowClosed || RootGrid?.XamlRoot is null || TopTabStripRow is null)
        {
            return;
        }

        try
        {
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            if (_isZenMode)
            {
                nonClient.SetRegionRects(NonClientRegionKind.Passthrough, Array.Empty<RectInt32>());
                return;
            }

            double scale = RootGrid.XamlRoot.RasterizationScale;
            if (scale <= 0) scale = 1.0;

            var rects = new List<RectInt32>();

            void AddElementRect(FrameworkElement? el, double maxWidthOverride = -1)
            {
                if (el is null || el.Visibility != Visibility.Visible || el.ActualWidth <= 0 || el.ActualHeight <= 0)
                {
                    return;
                }

                double wDip = maxWidthOverride > 0 ? Math.Min(el.ActualWidth, maxWidthOverride) : el.ActualWidth;
                double hDip = el.ActualHeight;
                var origin = el.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));

                int x = (int)Math.Floor(origin.X * scale);
                int y = (int)Math.Floor(origin.Y * scale);
                int w = (int)Math.Ceiling(wDip * scale);
                int h = (int)Math.Ceiling(hDip * scale);

                if (w > 0 && h > 0)
                {
                    rects.Add(new RectInt32(x, y, w, h));
                }
            }

            // Mark all interactive titlebar controls & PDF tabs as client-area passthrough so clicking,
            // moving, or double-clicking on a PDF tab name NEVER un-maximizes/shrinks or drags the window.
            AddElementRect(BtnGoHome);
            AddElementRect(BtnTabsScrollLeft);
            AddElementRect(BtnTabsScrollRight);
            AddElementRect(TabStripTrailingButtons);

            if (Tabs.Count > 0 && TabStripScrollViewer.ActualWidth > 0 && TabStripScrollViewer.ActualHeight > 0)
            {
                double tabsWidth = TabStripItemsControl.ActualWidth > 0
                    ? Math.Min(TabStripScrollViewer.ActualWidth, TabStripItemsControl.ActualWidth + 16)
                    : TabStripScrollViewer.ActualWidth;
                AddElementRect(TabStripScrollViewer, maxWidthOverride: tabsWidth);
            }

            AddElementRect(TopRightControls);
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
        }
        catch
        {
            // Ignore on unsupported window hosts / early initialization
        }
    }

    private void OnTabStripHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (TabStripClipHost is not null && e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            TabStripClipHost.Clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
            };
        }
        UpdateTabStripScrollButtons();
        ScheduleUpdateTitleBarPassthrough();
    }

    private void OnTabStripScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTabStripScrollButtons();
        ScheduleUpdateTitleBarPassthrough();
    }

    private void OnTabStripPanelSizeChanged(object sender, SizeChangedEventArgs e)
        => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateTabStripScrollButtons();
            UpdateTitleBarPassthroughRegions();
        });

    private void OnTabStripViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateTabStripScrollButtons();
        ScheduleUpdateTitleBarPassthrough();
    }

    private void OnTabStripPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (TabStripScrollViewer is null || TabStripScrollViewer.ScrollableWidth <= 1) return;
        int delta = e.GetCurrentPoint(TabStripScrollViewer).Properties.MouseWheelDelta;
        if (delta == 0) return;
        double target = Math.Clamp(TabStripScrollViewer.HorizontalOffset - delta, 0, TabStripScrollViewer.ScrollableWidth);
        TabStripScrollViewer.ChangeView(target, null, null, disableAnimation: true);
        e.Handled = true;
    }

    private void OnTabsScrollLeftClick(object sender, RoutedEventArgs e)
    {
        if (TabStripScrollViewer is null) return;
        double target = Math.Max(0, TabStripScrollViewer.HorizontalOffset - 220);
        TabStripScrollViewer.ChangeView(target, null, null, disableAnimation: false);
    }

    private void OnTabsScrollRightClick(object sender, RoutedEventArgs e)
    {
        if (TabStripScrollViewer is null) return;
        double target = Math.Min(TabStripScrollViewer.ScrollableWidth, TabStripScrollViewer.HorizontalOffset + 220);
        TabStripScrollViewer.ChangeView(target, null, null, disableAnimation: false);
    }

    private void UpdateTabStripScrollButtons()
    {
        if (TabStripScrollViewer is null || BtnTabsScrollLeft is null || BtnTabsScrollRight is null) return;
        bool overflow = TabStripScrollViewer.ScrollableWidth > 2;
        var vis = overflow ? Visibility.Visible : Visibility.Collapsed;
        BtnTabsScrollLeft.Visibility = vis;
        BtnTabsScrollRight.Visibility = vis;
        if (overflow)
        {
            BtnTabsScrollLeft.IsEnabled = TabStripScrollViewer.HorizontalOffset > 1;
            BtnTabsScrollRight.IsEnabled = TabStripScrollViewer.HorizontalOffset < TabStripScrollViewer.ScrollableWidth - 1;
        }
        ScheduleUpdateTitleBarPassthrough();
    }

    private void ScrollActiveTabIntoView(PdfTabSession tab)
    {
        if (TabStripItemsControl is null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                TabStripItemsControl.UpdateLayout();
                if (TabStripItemsControl.ContainerFromItem(tab) is FrameworkElement container)
                {
                    container.StartBringIntoView(new BringIntoViewOptions
                    {
                        AnimationDesired = false,
                        HorizontalAlignmentRatio = 0.5
                    });
                }
                UpdateTabStripScrollButtons();
            }
            catch
            {
                // Non-fatal
            }
        });
    }

    private void OnCloseTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is Guid id)
        {
            var tab = Tabs.FirstOrDefault(t => t.Id == id);
            if (tab is not null)
            {
                _ = CloseTabAsync(tab);
            }
        }
    }

    private void OnTabBorderPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border b && b.Tag is Guid id &&
            e.GetCurrentPoint(b).Properties.IsMiddleButtonPressed)
        {
            var tab = Tabs.FirstOrDefault(t => t.Id == id);
            if (tab is not null)
            {
                _ = CloseTabAsync(tab);
                e.Handled = true;
            }
        }
    }

    // =========================================================================
    // Page Navigation, Zoom, Split View, Eye-Care & Full Screen (F11)
    // =========================================================================

    private void SyncToolbarFromActivePane()
    {
        var session = _activePane.Session;
        if (session is null)
        {
            PageJumpBox.Text = "0";
            TotalPagesText.Text = "/ 0";
            ZoomPercentText.Text = "100%";
            FitWidthBtn.Background = new SolidColorBrush(Colors.Transparent);
            FitWidthBtn.BorderBrush = Theme.BorderBrush;
            FitPageBtn.Background = new SolidColorBrush(Colors.Transparent);
            FitPageBtn.BorderBrush = Theme.BorderBrush;
            TileRenderBadge.Visibility = Visibility.Collapsed;
            TileModeBadge.Text = "Full-Page Render";
            StatusDocName.Text = "Uranium Docs";
            StatusScrollPos.Text = "Page 0 • 0% scroll";
            FocusDocTitle.Text = "Uranium Docs";
            FocusPageIndicator.Text = "P.0/0";
            return;
        }

        int page1 = session.CurrentPageIndex + 1;
        PageJumpBox.Text = $"{page1}";
        TotalPagesText.Text = $"/ {session.TotalPages}";
        ZoomPercentText.Text = $"{_activePane.EffectiveZoomPercent}%";

        bool isTile = _activePane.IsUsingViewportTile;
        TileRenderBadge.Visibility = isTile ? Visibility.Visible : Visibility.Collapsed;
        TileModeBadge.Text = isTile
            ? $"Viewport Tile ({_activePane.EffectiveZoomPercent}%)"
            : $"Full-Page Render ({_activePane.EffectiveZoomPercent}%)";

        int scrollPct = (int)Math.Round(session.ScrollOffsetRatio * 100.0);
        StatusDocName.Text = Path.GetFileName(session.FilePath);
        StatusScrollPos.Text = $"Page {page1} • {scrollPct}% scroll";
        FocusDocTitle.Text = Path.GetFileName(session.FilePath);
        FocusPageIndicator.Text = $"P.{page1}/{session.TotalPages}";

        FitWidthBtn.Background = session.ZoomMode == PdfZoomMode.FitWidth ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        FitWidthBtn.BorderBrush = session.ZoomMode == PdfZoomMode.FitWidth ? Theme.AccentBorderBrush : Theme.BorderBrush;
        FitPageBtn.Background = session.ZoomMode == PdfZoomMode.FitPage ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        FitPageBtn.BorderBrush = session.ZoomMode == PdfZoomMode.FitPage ? Theme.AccentBorderBrush : Theme.BorderBrush;

        UpdateBookmarkIconState();
    }

    private void OnPrevPageClick(object sender, RoutedEventArgs e)
    {
        if (_activePane.Session is { } s)
        {
            _activePane.JumpToPage(Math.Max(0, s.CurrentPageIndex - 1));
        }
    }

    private void OnNextPageClick(object sender, RoutedEventArgs e)
    {
        if (_activePane.Session is { } s)
        {
            _activePane.JumpToPage(Math.Min(Math.Max(0, s.TotalPages - 1), s.CurrentPageIndex + 1));
        }
    }

    private void OnPageJumpKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && int.TryParse(PageJumpBox.Text, out int page1Based))
        {
            _activePane.JumpToPage(page1Based - 1);
            e.Handled = true;
        }
    }

    private void AdjustZoom(int delta)
    {
        if (_activePane.Session is null) return;
        int next = Math.Clamp(_activePane.EffectiveZoomPercent + delta, AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent);
        _activePane.ApplyZoom(PdfZoomMode.Custom, next);
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e) => AdjustZoom(+_settings.PdfZoomStep);
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => AdjustZoom(-_settings.PdfZoomStep);
    private void OnZoomResetClick(object sender, RoutedEventArgs e) => _activePane.ApplyZoom(PdfZoomMode.Custom, 100);
    private void OnFitWidthClick(object sender, RoutedEventArgs e) => _activePane.ApplyZoom(PdfZoomMode.FitWidth, _activePane.EffectiveZoomPercent);
    private void OnFitPageClick(object sender, RoutedEventArgs e) => _activePane.ApplyZoom(PdfZoomMode.FitPage, _activePane.EffectiveZoomPercent);

    private void SyncEyeCareFlagsFromReadingMode()
    {
        _isDarkInvert = _settings.ReadingMode == PdfReadingMode.NightDark || _settings.ReadingMode == PdfReadingMode.NightDarkWarm;
        _isWarmTint = _settings.ReadingMode == PdfReadingMode.EyeComfortSepia || _settings.ReadingMode == PdfReadingMode.NightDarkWarm;
    }

    private void OnToggleDarkInvertClick(object sender, RoutedEventArgs e)
    {
        _isDarkInvert = !_isDarkInvert;
        ApplyEyeCareReadingMode();
        StatusText.Text = _isDarkInvert ? "🌓 Dark Page Invert ON" : "🌓 Dark Page Invert OFF";
    }

    private void OnToggleWarmTintClick(object sender, RoutedEventArgs e)
    {
        _isWarmTint = !_isWarmTint;
        ApplyEyeCareReadingMode();
        StatusText.Text = _isWarmTint ? "👁️ Eye-Care Warm Tint ON" : "👁️ Eye-Care Warm Tint OFF";
    }

    private void ApplyEyeCareReadingMode()
    {
        _settings.ReadingMode = (_isDarkInvert, _isWarmTint) switch
        {
            (true, true) => PdfReadingMode.NightDarkWarm,
            (true, false) => PdfReadingMode.NightDark,
            (false, true) => PdfReadingMode.EyeComfortSepia,
            _ => PdfReadingMode.Normal
        };

        UpdateEyeCareButtonVisuals();
        PrimaryPdfPane.SetReadingMode(_settings.ReadingMode);
        if (_isSplitView)
        {
            SecondaryPdfPane.SetReadingMode(_settings.ReadingMode);
        }
        _database.SaveSettings(_settings);
    }

    private void UpdateEyeCareButtonVisuals()
    {
        DarkInvertBtn.Background = _isDarkInvert ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        DarkInvertBtn.BorderBrush = _isDarkInvert ? Theme.AccentBorderBrush : new SolidColorBrush(Colors.Transparent);
        DarkInvertBtn.BorderThickness = new Thickness(1);

        WarmTintBtn.Background = _isWarmTint ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        WarmTintBtn.BorderBrush = _isWarmTint ? Theme.AccentBorderBrush : new SolidColorBrush(Colors.Transparent);
        WarmTintBtn.BorderThickness = new Thickness(1);
    }

    private async void OnToggleSplitViewClick(object sender, RoutedEventArgs e)
    {
        _isSplitView = !_isSplitView;
        SplitViewBtn.Background = _isSplitView ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        SplitViewBtn.BorderBrush = _isSplitView ? Theme.AccentBorderBrush : new SolidColorBrush(Colors.Transparent);
        SplitViewBtn.BorderThickness = new Thickness(1);

        if (_isSplitView)
        {
            SplitDividerCol.Width = new GridLength(1);
            SecondaryPdfCol.Width = new GridLength(1, GridUnitType.Star);
            SplitDivider.Visibility = Visibility.Visible;
            SecondarySplitContainer.Visibility = Visibility.Visible;
            RefreshSplitDocSelector();

            if (_secondaryTab is null && Tabs.Count >= 2)
            {
                var alt = Tabs.FirstOrDefault(t => !ReferenceEquals(t, _primaryTab));
                if (alt is not null)
                {
                    await ActivateTabAsync(alt, SecondaryPdfPane);
                }
            }
            else if (_secondaryTab is not null)
            {
                await ActivateTabAsync(_secondaryTab, SecondaryPdfPane);
            }
            SyncSplitPaneHeader();
        }
        else
        {
            SplitDividerCol.Width = new GridLength(0);
            SecondaryPdfCol.Width = new GridLength(0);
            SplitDivider.Visibility = Visibility.Collapsed;
            SecondarySplitContainer.Visibility = Visibility.Collapsed;
            SecondaryPdfPane.ClearDocument();
            _secondaryTab = null;
            SetActivePane(PrimaryPdfPane);
            await HibernateInactiveTabsAsync();
        }

        PrimaryPdfPane.SetActiveBorder(ReferenceEquals(_activePane, PrimaryPdfPane), _isSplitView);
        SecondaryPdfPane.SetActiveBorder(ReferenceEquals(_activePane, SecondaryPdfPane), _isSplitView);
        UpdateMemoryTelemetry(_ramGovernor.GetMemoryStats());
    }

    private void RefreshSplitDocSelector()
    {
        _suppressSplitSelection = true;
        SplitDocSelector.ItemsSource = Tabs;
        SplitDocSelector.SelectedItem = _secondaryTab ?? _primaryTab;
        _suppressSplitSelection = false;
    }

    private async void OnSplitDocSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSplitSelection || !_isSplitView) return;
        if (SplitDocSelector.SelectedItem is PdfTabSession selected && !ReferenceEquals(selected, _secondaryTab))
        {
            await ActivateTabAsync(selected, SecondaryPdfPane);
            SyncSplitPaneHeader();
        }
    }

    private void SyncSplitPaneHeader()
    {
        _suppressSplitSelection = true;
        if (_secondaryTab is not null)
        {
            SplitDocSelector.SelectedItem = _secondaryTab;
            SplitPageLabel.Text = $"{_secondaryTab.CurrentPageIndex + 1}/{Math.Max(1, _secondaryTab.TotalPages)}";
        }
        else
        {
            SplitPageLabel.Text = "0/0";
        }
        _suppressSplitSelection = false;
    }

    private void OnSplitPrevPageClick(object sender, RoutedEventArgs e)
    {
        if (SecondaryPdfPane.Session is { } s)
        {
            SecondaryPdfPane.JumpToPage(Math.Max(0, s.CurrentPageIndex - 1));
            SyncSplitPaneHeader();
        }
    }

    private void OnSplitNextPageClick(object sender, RoutedEventArgs e)
    {
        if (SecondaryPdfPane.Session is { } s)
        {
            SecondaryPdfPane.JumpToPage(Math.Min(Math.Max(0, s.TotalPages - 1), s.CurrentPageIndex + 1));
            SyncSplitPaneHeader();
        }
    }

    private void OnToggleZenModeClick(object sender, RoutedEventArgs e)
    {
        bool targetZen = !_isZenMode;
        if (targetZen)
        {
            _wasMaximizedBeforeZen = AppWindow.Presenter is OverlappedPresenter op && op.State == OverlappedPresenterState.Maximized;
        }

        ApplyZenModeUi(targetZen);

        try
        {
            if (targetZen)
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            }
            else
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                if (AppWindow.Presenter is OverlappedPresenter p && _wasMaximizedBeforeZen)
                {
                    p.Maximize();
                }
                SetTitleBar(TopTabStripRow);
            }
        }
        catch
        {
            // Ignore presenter error on unsupported hosts
        }
    }

    private void ApplyZenModeUi(bool zenMode)
    {
        _isZenMode = zenMode;
        TopTabStripRow.Visibility = _isZenMode ? Visibility.Collapsed : Visibility.Visible;
        MainToolbarRow.Visibility = _isZenMode ? Visibility.Collapsed : Visibility.Visible;
        AnnotationPopupCanvas.Visibility = _isEditStripOpen ? Visibility.Visible : Visibility.Collapsed;
        BottomStatusRow.Visibility = _isZenMode ? Visibility.Collapsed : Visibility.Visible;
        FocusTopHoverZone.Visibility = _isZenMode ? Visibility.Visible : Visibility.Collapsed;
        FocusTopHoverBar.Opacity = 0.16;

        UpdateWorkspaceVisibility();
        ScheduleUpdateTitleBarPassthrough();
    }

    // =========================================================================
    // In-PDF Text Search (Ctrl+F)
    // =========================================================================

    private void OnOpenFindClick(object sender, RoutedEventArgs e) => OpenFindBar();

    private void OpenFindBar()
    {
        if (_activePane.Session is null) return;
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();
    }

    private void OnCloseFindClick(object sender, RoutedEventArgs e) => CloseFindBar();

    private void CloseFindBar()
    {
        FindBar.Visibility = Visibility.Collapsed;
        ClearSearchHighlights();
    }

    private void ClearSearchHighlights()
    {
        CancelSafely(ref _searchCts);
        _searchMatches = Array.Empty<PdfSearchMatch>();
        _activeMatchIndex = -1;
        FindCountText.Text = "0 / 0";
        PrimaryPdfPane.SetSearchMatches(_searchMatches, -1);
        SecondaryPdfPane.SetSearchMatches(_searchMatches, -1);
    }

    private void OnFindBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        var query = FindBox.Text?.Trim() ?? string.Empty;
        CancelSafely(ref _searchCts);

        if (string.IsNullOrEmpty(query) || _activePane.Session is not { DocumentHandle: not 0 } session)
        {
            ClearSearchHighlights();
            return;
        }

        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var token = cts.Token;
        var docHandle = session.DocumentHandle;

        _ = Task.Run(async () =>
        {
            bool handedOff = false;
            try
            {
                await Task.Delay(180, token).ConfigureAwait(false);
                var matches = await _pdfium.SearchDocumentAsync(docHandle, query, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                handedOff = DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (token.IsCancellationRequested || !ReferenceEquals(_searchCts, cts)) return;
                        _searchMatches = matches;
                        _activeMatchIndex = matches.Count > 0 ? 0 : -1;
                        UpdateSearchUi();
                    }
                    finally
                    {
                        Interlocked.CompareExchange(ref _searchCts, null, cts);
                        cts.Dispose();
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // Superseded
            }
            finally
            {
                if (!handedOff)
                {
                    Interlocked.CompareExchange(ref _searchCts, null, cts);
                    cts.Dispose();
                }
            }
        });
    }

    private void OnFindBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            CloseFindBar();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            StepSearchMatch(shift ? -1 : +1);
            e.Handled = true;
        }
    }

    private void OnFindPrevClick(object sender, RoutedEventArgs e) => StepSearchMatch(-1);
    private void OnFindNextClick(object sender, RoutedEventArgs e) => StepSearchMatch(+1);

    private void StepSearchMatch(int delta)
    {
        if (_searchMatches.Count == 0) return;
        _activeMatchIndex = (_activeMatchIndex + delta + _searchMatches.Count) % _searchMatches.Count;
        UpdateSearchUi();
    }

    private void UpdateSearchUi()
    {
        FindCountText.Text = _searchMatches.Count == 0
            ? "0 / 0"
            : $"{_activeMatchIndex + 1} / {_searchMatches.Count}";
        _activePane.SetSearchMatches(_searchMatches, _activeMatchIndex);
    }

    // =========================================================================
    // Keyboard Shortcuts
    // =========================================================================

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        _ramGovernor.NotifyUserActivity();

        if (e.Key == VirtualKey.Escape)
        {
            if (TabSwitcherOverlay.Visibility == Visibility.Visible) { TabSwitcherOverlay.Visibility = Visibility.Collapsed; e.Handled = true; return; }
            if (SettingsOverlay.Visibility == Visibility.Visible) { SettingsOverlay.Visibility = Visibility.Collapsed; e.Handled = true; return; }
            if (AddFolderOverlay.Visibility == Visibility.Visible) { AddFolderOverlay.Visibility = Visibility.Collapsed; e.Handled = true; return; }
            if (PageOrganizerOverlay.Visibility == Visibility.Visible) { PageOrganizerOverlay.Visibility = Visibility.Collapsed; e.Handled = true; return; }
            if (LibrarySearchOverlay.Visibility == Visibility.Visible) { LibrarySearchOverlay.Visibility = Visibility.Collapsed; e.Handled = true; return; }
            if (FindBar.Visibility == Visibility.Visible) { CloseFindBar(); e.Handled = true; return; }
            if (AnnotationPopupCanvas.Visibility == Visibility.Visible)
            {
                _isEditStripOpen = false;
                AnnotationPopupCanvas.Visibility = Visibility.Collapsed;
                UpdateEditToolbarVisuals();
                e.Handled = true;
                return;
            }
        }

        bool inTextBox = Content?.XamlRoot is { } xamlRoot &&
            Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(xamlRoot) is TextBox or RichEditBox;

        if (e.Key == VirtualKey.Delete && !inTextBox)
        {
            _ = _activePane.DeleteSelectedAnnotationAsync();
            e.Handled = true;
            return;
        }

        if (_isZenMode && (e.Key == VirtualKey.Escape || e.Key == VirtualKey.F11))
        {
            OnToggleZenModeClick(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.F11)
        {
            OnToggleZenModeClick(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

        if (ctrl)
        {
            if (shift && e.Key == VirtualKey.T)
            {
                _ = ReopenLastClosedTabAsync();
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.K || (shift && e.Key == VirtualKey.A))
            {
                OpenTabSwitcher();
                e.Handled = true;
                return;
            }
            if (shift && e.Key == VirtualKey.S)
            {
                OnSaveCopyClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.S)
            {
                OnSaveClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Z && !inTextBox)
            {
                OnUndoClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Y && !inTextBox)
            {
                OnRedoClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.E)
            {
                OnToggleEditStripClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (shift && e.Key == VirtualKey.F)
            {
                OpenLibrarySearchModal();
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.O)
            {
                OnOpenPdfClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.W && _activePane.Session is { } activeTab)
            {
                _ = CloseTabAsync(activeTab);
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.F)
            {
                OpenFindBar();
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.B || e.Key == VirtualKey.D)
            {
                OnToggleBookmarkClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Add || (int)e.Key == 187)
            {
                AdjustZoom(+_settings.PdfZoomStep);
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Subtract || (int)e.Key == 189)
            {
                AdjustZoom(-_settings.PdfZoomStep);
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Number0 || e.Key == VirtualKey.NumberPad0)
            {
                _activePane.ApplyZoom(PdfZoomMode.Custom, 100);
                e.Handled = true;
                return;
            }
        }
        else if (!inTextBox)
        {
            if (e.Key == VirtualKey.Left)
            {
                OnPrevPageClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == VirtualKey.Right)
            {
                OnNextPageClick(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
        }
    }

    // =========================================================================
    // Guarded Settings-Only RAM Telemetry & Lifecycle
    // =========================================================================

    private void OnMemoryUpdated(object? sender, MemoryStats stats)
    {
        if (_isWindowClosed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isWindowClosed) return;
            UpdateMemoryTelemetry(stats, forceSettingsRefresh: false);
        });
    }

    private void UpdateMemoryTelemetry(MemoryStats stats, bool forceSettingsRefresh = false)
    {
        if (_isWindowClosed) return;

        int sleepingCount = Tabs.Count(t => t.IsSleeping);
        StatusHibernationCount.Text = $"{sleepingCount} Tab(s) Hibernated";

        // Only refresh heavy RAM telemetry UI controls when Settings is open (no idle UI churn)
        if (!forceSettingsRefresh && SettingsOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        double mb = stats.PrivateWorkingSetMegabytes;
        int limitMb = _ramGovernor.LimitMegabytes;
        int activeCount = Tabs.Count(t => !t.IsSleeping);

        Color dotColor = mb < limitMb * 0.75
            ? Color.FromArgb(0xFF, 0x34, 0xD3, 0x99)
            : mb <= limitMb * 0.95
                ? Color.FromArgb(0xFF, 0xFB, 0xBF, 0x24)
                : Color.FromArgb(0xFF, 0xF8, 0x71, 0x71);

        Theme.RamDotBrush = new SolidColorBrush(dotColor);

        double managedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        var (bufferedPages, bufBytes, _, _, _) = _activePane.GetSlidingBufferSnapshot();
        double bufferMb = bufBytes / (1024.0 * 1024.0);

        SettingsRamCurrentText.Text = $"{mb:0.0} / {limitMb} MB";
        SettingsRamUsageBar.Maximum = Math.Max(200, limitMb);
        SettingsRamUsageBar.Value = Math.Clamp(mb, 0, SettingsRamUsageBar.Maximum);
        SettingsRamHibCountText.Text = $"{sleepingCount} Sleeping";
        SettingsRamActiveCountText.Text = $"{activeCount} Awake";
        SettingsRamHeapText.Text = $"{managedMb:0.0} / {bufferMb:0.0} MB";
        SettingsMemorySummary.Text =
            $"Working Set: {mb:0.0} MB / {limitMb} MB limit • {bufferedPages} page(s) buffered";
        SettingsFooterRamText.Text = $"Live RAM: {mb:0.0} / {limitMb} MB • {sleepingCount} Hibernated";
    }

    private async void OnTrimMemoryNowClick(object sender, RoutedEventArgs e)
    {
        _ramGovernor.NotifyUserActivity();
        double beforeMb = _ramGovernor.GetMemoryStats().PrivateWorkingSetMegabytes;
        var after = await Task.Run(() => _ramGovernor.TrimMemory(evictThumbnailsFraction: 0.50));
        UpdateMemoryTelemetry(after, forceSettingsRefresh: true);
        StatusText.Text = $"Memory trimmed: {beforeMb:0.0} MB → {after.PrivateWorkingSetMegabytes:0.0} MB Private Working Set";
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e) => _ramGovernor.NotifyUserActivity();

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isEditStripOpen)
        {
            ClampAnnotPopupPosition();
        }
        ScheduleUpdateTitleBarPassthrough();
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (sender.Presenter is OverlappedPresenter overlapped)
        {
            _ramGovernor.SetMinimized(overlapped.State == OverlappedPresenterState.Minimized);
            if (args.DidPresenterChange || args.DidSizeChange)
            {
                ScheduleUpdateTitleBarPassthrough();
            }
        }

        if (args.DidPresenterChange)
        {
            bool isFullScreen = sender.Presenter.Kind == AppWindowPresenterKind.FullScreen;
            if (isFullScreen != _isZenMode)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    ApplyZenModeUi(isFullScreen);
                    if (!isFullScreen)
                    {
                        try
                        {
                            if (AppWindow.Presenter is OverlappedPresenter p && _wasMaximizedBeforeZen)
                            {
                                p.Maximize();
                            }
                            SetTitleBar(TopTabStripRow);
                        }
                        catch
                        {
                            // Ignore presenter restore error
                        }
                    }
                });
            }
        }
    }

    private async void OnAppWindowClosingAsync(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_forceCloseConfirmed || _closingPromptOpen || !Tabs.Any(t => t.IsDirty))
        {
            return;
        }

        args.Cancel = true;
        _closingPromptOpen = true;

        try
        {
            var dirtyTabs = Tabs.Where(t => t.IsDirty).ToList();
            foreach (var tab in dirtyTabs)
            {
                if (_prefs.AutoReplaceAndRecycleOnExit)
                {
                    bool autoSaved = await SaveDocumentAsync(tab, moveOldToRecycleBin: true, reopenAfterSave: false);
                    if (!autoSaved)
                    {
                        var fallback = await PromptSaveDirtyTabAsync(tab);
                        if (fallback == ContentDialogResult.None) return;
                        if (fallback == ContentDialogResult.Primary)
                        {
                            bool retrySaved = await SaveDocumentAsync(tab, moveOldToRecycleBin: true, reopenAfterSave: false);
                            if (!retrySaved) return;
                        }
                        else
                        {
                            tab.IsDirty = false;
                            DeleteTabTempSnapshot(tab);
                        }
                    }
                    continue;
                }

                var result = await PromptSaveDirtyTabAsync(tab);
                if (result == ContentDialogResult.None) return;
                if (result == ContentDialogResult.Primary)
                {
                    bool saved = await SaveDocumentAsync(tab, moveOldToRecycleBin: false, reopenAfterSave: false);
                    if (!saved) return;
                }
                else
                {
                    tab.IsDirty = false;
                    DeleteTabTempSnapshot(tab);
                }
            }

            _forceCloseConfirmed = true;
            Close();
        }
        finally
        {
            _closingPromptOpen = false;
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _isWindowClosed = true;
        _autoHibernateTimer.Stop();
        _autoHibernateTimer.Tick -= OnAutoHibernateTimerTick;
        _ramGovernor.MemoryUpdated -= OnMemoryUpdated;
        _ipcServer.MessageReceived -= OnIpcMessageReceived;
        _pdfIndex.IndexUpdated -= OnPdfIndexUpdated;
        try { AppWindow.Changed -= OnAppWindowChanged; } catch { }
        try { AppWindow.Closing -= OnAppWindowClosingAsync; } catch { }

        CancelSafely(ref _searchCts);
        CancelSafely(ref _librarySearchDebounceCts);
        CancelSafely(ref _stateSaveCts);
        CancelSafely(ref _notesSaveCts);

        _ipcServer.Dispose();
        foreach (var tab in Tabs)
        {
            PersistTabReadingState(tab);
            if (tab.DocumentHandle != IntPtr.Zero)
            {
                var handle = tab.DocumentHandle;
                tab.DocumentHandle = IntPtr.Zero;
                _pdfium.CloseDocumentSync(handle);
            }
            DeleteTabTempSnapshot(tab);
        }
    }

    // =========================================================================
    // Phase 4: Edit/Highlight Strip, Clear Ink, Save & Page Organizer
    // =========================================================================

    private void OnToggleEditStripClick(object sender, RoutedEventArgs e)
    {
        _isEditStripOpen = !_isEditStripOpen;
        AnnotationPopupCanvas.Visibility = _isEditStripOpen ? Visibility.Visible : Visibility.Collapsed;
        if (_isEditStripOpen)
        {
            if (!_annotPopupPlaced)
            {
                ResetAnnotPopupPosition();
            }
            else
            {
                ClampAnnotPopupPosition();
            }
        }
        UpdateEditToolbarVisuals();
    }

    private void ResetAnnotPopupPosition()
    {
        double rootW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
        double cardW = AnnotationPopupCard.ActualWidth > 0 ? AnnotationPopupCard.ActualWidth : 680;
        _annotPopupLeft = Math.Max(16, (rootW - cardW) / 2.0);
        _annotPopupTop = _isZenMode ? 62 : 96;
        _annotPopupPlaced = true;
        ClampAnnotPopupPosition();
    }

    private void ClampAnnotPopupPosition()
    {
        double rootW = AnnotationPopupCanvas.ActualWidth > 0 ? AnnotationPopupCanvas.ActualWidth : Math.Max(800, RootGrid.ActualWidth);
        double rootH = AnnotationPopupCanvas.ActualHeight > 0 ? AnnotationPopupCanvas.ActualHeight : Math.Max(600, RootGrid.ActualHeight);
        double cardW = AnnotationPopupCard.ActualWidth > 0 ? AnnotationPopupCard.ActualWidth : 680;
        double cardH = AnnotationPopupCard.ActualHeight > 0 ? AnnotationPopupCard.ActualHeight : 230;

        _annotPopupLeft = Math.Clamp(_annotPopupLeft, 12, Math.Max(12, rootW - cardW - 12));
        _annotPopupTop = Math.Clamp(_annotPopupTop, 12, Math.Max(12, rootH - cardH - 28));
        Canvas.SetLeft(AnnotationPopupCard, _annotPopupLeft);
        Canvas.SetTop(AnnotationPopupCard, _annotPopupTop);
    }

    private void OnResetAnnotPopupPosClick(object sender, RoutedEventArgs e) => ResetAnnotPopupPosition();

    private void OnAnnotHeaderPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(AnnotationPopupCard).Properties.IsLeftButtonPressed) return;
        if (e.OriginalSource is DependencyObject dep && IsButtonOrChild(dep)) return;

        _isDraggingAnnotPopup = true;
        _annotDragPointerId = e.Pointer.PointerId;
        _annotDragStartRoot = e.GetCurrentPoint(RootGrid).Position;
        _annotDragStartLeft = _annotPopupLeft;
        _annotDragStartTop = _annotPopupTop;
        if (sender is UIElement el)
        {
            el.CapturePointer(e.Pointer);
        }
        e.Handled = true;
    }

    private void OnAnnotHeaderPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingAnnotPopup || e.Pointer.PointerId != _annotDragPointerId) return;
        var pt = e.GetCurrentPoint(RootGrid).Position;
        _annotPopupLeft = _annotDragStartLeft + (pt.X - _annotDragStartRoot.X);
        _annotPopupTop = _annotDragStartTop + (pt.Y - _annotDragStartRoot.Y);
        ClampAnnotPopupPosition();
        e.Handled = true;
    }

    private void OnAnnotHeaderPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingAnnotPopup || e.Pointer.PointerId != _annotDragPointerId) return;
        _isDraggingAnnotPopup = false;
        if (sender is UIElement el)
        {
            try { el.ReleasePointerCapture(e.Pointer); } catch { }
        }
        e.Handled = true;
    }

    private static bool IsButtonOrChild(DependencyObject? obj)
    {
        while (obj is not null)
        {
            if (obj is Button) return true;
            obj = VisualTreeHelper.GetParent(obj);
        }
        return false;
    }

    private bool IsHighlighterWidthMode =>
        _activeTool is PdfEditorTool.Highlight or PdfEditorTool.MarkerInk or PdfEditorTool.MarkerBox;

    private void OnSelectToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<PdfEditorTool>(tag, out var tool))
        {
            _activeTool = tool;
            SyncEditorOptionsToPanes();
            UpdateEditToolbarVisuals();
            StatusText.Text = tool == PdfEditorTool.Highlight
                ? $"Highlight tool active ({_highlighterWidthPt:0.#}pt marker on scanned PDFs)"
                : tool is PdfEditorTool.Pen or PdfEditorTool.MarkerInk
                    ? $"Tool: {tool} • Hold Shift to draw crisp straight lines"
                    : $"Tool: {tool}";
        }
    }

    private void OnSelectMarkupColorClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
        {
            _activeColorIndex = Math.Clamp(idx, 0, PdfAnnotationColor.DefaultPalette.Count - 1);
            SyncEditorOptionsToPanes();
            UpdateEditToolbarVisuals();
        }
    }

    private void OnSelectStrokeSizeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            if (IsHighlighterWidthMode)
            {
                _highlighterWidthPt = tag switch
                {
                    "S" => 10f,
                    "L" => 28f,
                    "XL" => 38f,
                    _ => 18f
                };
            }
            else
            {
                (_strokeWidthPt, _freeTextFontSizePt) = tag switch
                {
                    "S" => (1.5f, 11f),
                    "L" => (4.5f, 20f),
                    "XL" => (7.5f, 26f),
                    _ => (2.5f, 14f)
                };
            }
            SyncEditorOptionsToPanes();
            UpdateEditToolbarVisuals();
        }
    }

    private void OnAnnotationSizeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressAnnotSizeEvent) return;
        float val = (float)e.NewValue;
        if (IsHighlighterWidthMode)
        {
            _highlighterWidthPt = Math.Clamp(val, 6f, 44f);
        }
        else
        {
            _strokeWidthPt = Math.Clamp(val, 1f, 12f);
            _freeTextFontSizePt = Math.Clamp(9f + (_strokeWidthPt * 2f), 10f, 32f);
        }
        SyncEditorOptionsToPanes();
        UpdateEditToolbarVisuals();
    }

    private void SyncEditorOptionsToPanes()
    {
        var color = PdfAnnotationColor.DefaultPalette[Math.Clamp(_activeColorIndex, 0, PdfAnnotationColor.DefaultPalette.Count - 1)];
        PrimaryPdfPane.SetEditorOptions(_activeTool, color, _strokeWidthPt, _highlighterWidthPt, _freeTextFontSizePt);
        SecondaryPdfPane.SetEditorOptions(_activeTool, color, _strokeWidthPt, _highlighterWidthPt, _freeTextFontSizePt);
    }

    private void UpdateEditToolbarVisuals()
    {
        EditToggleBtn.BorderBrush = _isEditStripOpen ? Theme.AccentBrush : new SolidColorBrush(Colors.Transparent);
        EditToggleBtn.Background = _isEditStripOpen ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        EditToggleBtn.BorderThickness = new Thickness(1);
        PrimaryPdfPane.SetAnnotateModeActive(_isEditStripOpen);
        SecondaryPdfPane.SetAnnotateModeActive(_isEditStripOpen);

        Button[] toolButtons =
        {
            ToolBtnSelect, ToolBtnHighlight, ToolBtnUnderline, ToolBtnStrikeout,
            ToolBtnMarkerInk, ToolBtnMarkerBox, ToolBtnPen, ToolBtnFreeText,
            ToolBtnStickyNote, ToolBtnWhiteout, ToolBtnRect, ToolBtnCircle,
            ToolBtnLine, ToolBtnEraser
        };

        string activeTag = _activeTool.ToString();
        foreach (var b in toolButtons)
        {
            bool active = b.Tag?.ToString() == activeTag;
            b.BorderBrush = active ? Theme.AccentBrush : Theme.BorderBrush;
            b.BorderThickness = active ? new Thickness(2) : new Thickness(1);
            b.Background = active ? Theme.AccentSoftBrush : Theme.CardBackground;
        }

        Button[] colorButtons = { ColorBtn0, ColorBtn1, ColorBtn2, ColorBtn3, ColorBtn4, ColorBtn5 };
        for (int i = 0; i < colorButtons.Length; i++)
        {
            colorButtons[i].BorderBrush = i == _activeColorIndex ? Theme.PrimaryText : Theme.BorderBrush;
            colorButtons[i].BorderThickness = i == _activeColorIndex ? new Thickness(2.5) : new Thickness(1);
        }

        bool highlightMode = IsHighlighterWidthMode;
        _suppressAnnotSizeEvent = true;
        try
        {
            if (highlightMode)
            {
                AnnotationSizeSlider.Maximum = 44;
                AnnotationSizeSlider.Minimum = 6;
                AnnotationSizeSlider.Value = Math.Clamp(_highlighterWidthPt, 6, 44);
                AnnotSizeModeLabel.Text = "Highlight Size";
                AnnotSizeValueText.Text = $"{_highlighterWidthPt:0.#}pt";
            }
            else
            {
                AnnotationSizeSlider.Maximum = 12;
                AnnotationSizeSlider.Minimum = 1;
                AnnotationSizeSlider.Value = Math.Clamp(_strokeWidthPt, 1, 12);
                AnnotSizeModeLabel.Text = _activeTool == PdfEditorTool.FreeText ? "Text Size" : "Stroke Width";
                AnnotSizeValueText.Text = _activeTool == PdfEditorTool.FreeText
                    ? $"{_freeTextFontSizePt:0}pt"
                    : $"{_strokeWidthPt:0.#}pt";
            }
        }
        finally
        {
            _suppressAnnotSizeEvent = false;
        }

        string activeSize = highlightMode
            ? (_highlighterWidthPt <= 13f ? "S" : _highlighterWidthPt >= 33f ? "XL" : _highlighterWidthPt >= 23f ? "L" : "M")
            : (_strokeWidthPt < 2.0f ? "S" : _strokeWidthPt >= 6.0f ? "XL" : _strokeWidthPt > 3.5f ? "L" : "M");

        foreach (var sb in new[] { SizeBtnSmall, SizeBtnMedium, SizeBtnLarge, SizeBtnXL })
        {
            bool active = sb.Tag?.ToString() == activeSize;
            sb.BorderBrush = active ? Theme.AccentBrush : Theme.BorderBrush;
            sb.BorderThickness = active ? new Thickness(1.5) : new Thickness(1);
            sb.Background = active ? Theme.AccentSoftBrush : Theme.CardBackground;
        }

        string colorName = PdfAnnotationColor.DefaultPalette[Math.Clamp(_activeColorIndex, 0, PdfAnnotationColor.DefaultPalette.Count - 1)].Name;
        AnnotActiveStatusText.Text = highlightMode
            ? $"{_activeTool} • {_highlighterWidthPt:0.#}pt ({colorName}) • Shift = Straight"
            : _activeTool == PdfEditorTool.Pen
                ? $"Pen • {_strokeWidthPt:0.#}pt ({colorName}) • Shift = Straight"
                : _activeTool == PdfEditorTool.Eraser
                    ? "Eraser • Hover any stroke to target & click to delete"
                    : $"{_activeTool} • {colorName}";
    }

    private async void OnUndoClick(object sender, RoutedEventArgs e) => await _activePane.UndoLastAnnotationAsync();
    private async void OnRedoClick(object sender, RoutedEventArgs e) => await _activePane.RedoLastAnnotationAsync();

    private async void OnClearPageInkClick(object sender, RoutedEventArgs e)
    {
        int removed = await _activePane.ClearCurrentPageInkAsync();
        StatusText.Text = removed > 0
            ? $"🧹 Cleared {removed} ink annotation(s) on current page"
            : "No ink strokes found on current page";
    }

    private async void OnRotateCurrentCcwClick(object sender, RoutedEventArgs e) => await RotateCurrentPageAsync(-1);
    private async void OnRotateCurrentCwClick(object sender, RoutedEventArgs e) => await RotateCurrentPageAsync(+1);

    private async Task RotateCurrentPageAsync(int deltaQuarters)
    {
        if (_activePane.Session is not { DocumentHandle: not 0 } session) return;

        int pageIdx = session.CurrentPageIndex;
        var (w, h) = await _pdfium.RotatePageAsync(session.DocumentHandle, pageIdx, deltaQuarters);
        session.IsDirty = true;
        _pdfium.ClearThumbnailCache();
        _activePane.RefreshPageSlotSize(pageIdx, w, h);
        StatusText.Text = $"Rotated page {pageIdx + 1} 90° {(deltaQuarters > 0 ? "CW" : "CCW")}";
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_activePane.Session is { } session)
        {
            await SaveDocumentAsync(session);
        }
    }

    private async void OnSaveCopyClick(object sender, RoutedEventArgs e)
    {
        if (_activePane.Session is { } session)
        {
            await SaveDocumentCopyAsync(session);
        }
    }

    private async Task<bool> SaveDocumentAsync(PdfTabSession tab, bool moveOldToRecycleBin = false, bool reopenAfterSave = true)
    {
        string targetPath = tab.FilePath;
        string swapPath = $"{targetPath}.uranium.tmp";

        try
        {
            if (tab.DocumentHandle == IntPtr.Zero)
            {
                string src = !string.IsNullOrWhiteSpace(tab.HibernatedSnapshotPath) && File.Exists(tab.HibernatedSnapshotPath)
                    ? tab.HibernatedSnapshotPath
                    : tab.FilePath;
                var (handle, count, _, _) = await _pdfium.OpenDocumentAsync(src);
                tab.DocumentHandle = handle;
                tab.TotalPages = count;
            }

            int savedPage = tab.CurrentPageIndex;
            double savedScroll = tab.ScrollOffsetY;
            double savedRatio = tab.ScrollOffsetRatio;
            int savedZoom = tab.ZoomPercent;
            PdfZoomMode savedZoomMode = tab.ZoomMode;

            StatusText.Text = moveOldToRecycleBin
                ? $"Replacing {tab.Title} & moving old PDF to Recycle Bin..."
                : $"Saving {tab.Title}...";

            await _pdfium.SaveDocumentToFileAsync(tab.DocumentHandle, swapPath);

            var tmpInfo = new FileInfo(swapPath);
            if (!tmpInfo.Exists || tmpInfo.Length == 0)
            {
                throw new IOException("Generated PDF copy was empty; original file kept untouched.");
            }

            bool boundPrimary = ReferenceEquals(tab, _primaryTab);
            bool boundSecondary = _isSplitView && ReferenceEquals(tab, _secondaryTab);
            if (boundPrimary) PrimaryPdfPane.ClearDocument();
            if (boundSecondary) SecondaryPdfPane.ClearDocument();

            var oldHandle = tab.DocumentHandle;
            tab.DocumentHandle = IntPtr.Zero;
            await _pdfium.CloseDocumentAsync(oldHandle);

            bool recycledOld = false;
            if (moveOldToRecycleBin && File.Exists(targetPath))
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (_fileSystem.DeleteToRecycleBin(targetPath))
                    {
                        recycledOld = true;
                        break;
                    }
                    await Task.Delay(90);
                }
            }

            IOException? moveErr = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    File.Move(swapPath, targetPath, overwrite: true);
                    moveErr = null;
                    break;
                }
                catch (IOException ex)
                {
                    moveErr = ex;
                    await Task.Delay(90);
                }
            }

            if (moveErr is not null) throw moveErr;

            DeleteTabTempSnapshot(tab);
            tab.IsDirty = false;
            tab.UndoStack.Clear();
            tab.RedoStack.Clear();
            _pdfium.ClearThumbnailCache();
            _pdfIndex.EnqueueFile(targetPath, force: true);

            if (reopenAfterSave)
            {
                var (reopenedHandle, pageCount, _, _) = await _pdfium.OpenDocumentAsync(targetPath);
                tab.DocumentHandle = reopenedHandle;
                tab.TotalPages = pageCount;
                tab.CurrentPageIndex = Math.Clamp(savedPage, 0, Math.Max(0, pageCount - 1));
                tab.ScrollOffsetY = savedScroll;
                tab.ScrollOffsetRatio = savedRatio;
                tab.ZoomPercent = savedZoom;
                tab.ZoomMode = savedZoomMode;
                tab.IsSleeping = false;

                if (boundPrimary) await PrimaryPdfPane.LoadSessionAsync(tab, _settings.ReadingMode);
                if (boundSecondary) await SecondaryPdfPane.LoadSessionAsync(tab, _settings.ReadingMode);
                if (ReferenceEquals(tab, _activePane.Session))
                {
                    await RefreshSidebarForSessionAsync(tab);
                    SyncToolbarFromActivePane();
                }
            }

            StatusText.Text = recycledOld
                ? $"Replaced {Path.GetFileName(targetPath)} • old PDF moved to Recycle Bin"
                : $"Saved {Path.GetFileName(targetPath)} safely";
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                if (File.Exists(swapPath)) File.Delete(swapPath);
            }
            catch
            {
                // Ignore temp cleanup failure
            }

            StatusText.Text = $"Save failed: {ex.Message}";
            return false;
        }
    }

    private async Task SaveDocumentCopyAsync(PdfTabSession tab)
    {
        try
        {
            if (tab.DocumentHandle == IntPtr.Zero)
            {
                string src = !string.IsNullOrWhiteSpace(tab.HibernatedSnapshotPath) && File.Exists(tab.HibernatedSnapshotPath)
                    ? tab.HibernatedSnapshotPath
                    : tab.FilePath;
                var (handle, count, _, _) = await _pdfium.OpenDocumentAsync(src);
                tab.DocumentHandle = handle;
                tab.TotalPages = count;
                tab.IsSleeping = false;
            }

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"{tab.Title}_annotated"
            };
            picker.FileTypeChoices.Add("PDF Document", new List<string> { ".pdf" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var destFile = await picker.PickSaveFileAsync();
            if (destFile is null) return;

            await _pdfium.SaveDocumentToFileAsync(tab.DocumentHandle, destFile.Path);
            StatusText.Text = $"💾 FPDF_SaveCopy exported \"{destFile.Name}\"";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Save Copy failed: {ex.Message}";
        }
    }

    private async Task<ContentDialogResult> PromptSaveDirtyTabAsync(PdfTabSession tab)
    {
        var dialog = new ContentDialog
        {
            Title = "Unsaved PDF Changes",
            Content = $"Save changes to \"{tab.Title}.pdf\" before closing?",
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Don't Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };
        return await dialog.ShowAsync();
    }

    private static void DeleteTabTempSnapshot(PdfTabSession tab)
    {
        if (string.IsNullOrWhiteSpace(tab.HibernatedSnapshotPath)) return;
        try
        {
            if (File.Exists(tab.HibernatedSnapshotPath))
            {
                File.Delete(tab.HibernatedSnapshotPath);
            }
        }
        catch
        {
            // Best effort cleanup
        }
        tab.HibernatedSnapshotPath = null;
    }

    private static void CleanupStaleTempSnapshots()
    {
        try
        {
            if (!Directory.Exists(TempEditsDirectory)) return;
            var cutoff = DateTime.UtcNow.AddHours(-24);
            foreach (var file in Directory.EnumerateFiles(TempEditsDirectory, "*.pdf"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
            // Ignore cleanup issues
        }
    }

    // =========================================================================
    // Named Pipe IPC & Reveal in Hydrogen
    // =========================================================================

    private void OnIpcMessageReceived(object? sender, IpcBridgeMessage msg)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            switch (msg.Action)
            {
                case IpcBridgeService.ActionOpenPdfs:
                    if (msg.Paths.Length > 0)
                    {
                        await OpenPdfFilesAsync(msg.Paths, msg.TargetPageIndex, msg.SearchQuery);
                        StatusText.Text = $"Opened {msg.Paths.Length} PDF(s) via Hydrogen handoff";
                    }
                    BringWindowToFront();
                    break;

                case IpcBridgeService.ActionFocusWindow:
                    BringWindowToFront();
                    break;

                case IpcBridgeService.ActionThemeChanged:
                    bool changed = false;
                    if (!string.IsNullOrWhiteSpace(msg.Theme) && Enum.TryParse<AppTheme>(msg.Theme, out var t))
                    {
                        _settings.Theme = t;
                        _prefs.ThemeId = ThemeState.MapAppThemeToThemeId(t);
                        changed = true;
                    }
                    if (!string.IsNullOrWhiteSpace(msg.Backdrop) && Enum.TryParse<BackdropMode>(msg.Backdrop, out var b))
                    {
                        _settings.Backdrop = b;
                        _prefs.BackdropMaterial = ThemeState.MapBackdropToMaterial(b);
                        changed = true;
                    }
                    if (changed)
                    {
                        ApplyThemeAndBackdrop();
                    }
                    break;
            }
        });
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
            // Ignore OS foreground lock restrictions
        }
    }

    private void OnTabBorderRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not Border border || border.Tag is not Guid id) return;
        var tab = Tabs.FirstOrDefault(t => t.Id == id);
        if (tab is null) return;

        var flyout = new MenuFlyout();
        if (!ReferenceEquals(tab, _primaryTab) && !(_isSplitView && ReferenceEquals(tab, _secondaryTab)) && !tab.IsSleeping)
        {
            var hibCmd = new MenuFlyoutItem { Text = "💤 Hibernate Tab" };
            hibCmd.Click += async (_, _) =>
            {
                await HibernateTabAsync(tab);
                UpdateMemoryTelemetry(_ramGovernor.GetMemoryStats());
            };
            flyout.Items.Add(hibCmd);
        }

        var revealCmd = new MenuFlyoutItem { Text = "Reveal in Hydrogen" };
        revealCmd.Click += async (_, _) => await RevealTabInHydrogenAsync(tab);
        flyout.Items.Add(revealCmd);

        var saveCmd = new MenuFlyoutItem { Text = "Save PDF (Ctrl+S)" };
        saveCmd.Click += async (_, _) => await SaveDocumentAsync(tab);
        flyout.Items.Add(saveCmd);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var closeCmd = new MenuFlyoutItem { Text = "Close Tab (Ctrl+W)" };
        closeCmd.Click += (_, _) => _ = CloseTabAsync(tab);
        flyout.Items.Add(closeCmd);

        flyout.ShowAt(border, e.GetPosition(border));
    }

    private async void OnRevealInHydrogenClick(object sender, RoutedEventArgs e)
    {
        if (_activePane.Session is { } session)
        {
            await RevealTabInHydrogenAsync(session);
        }
        else
        {
            var (_, msg) = await IpcBridgeService.RevealInHydrogenAsync(_database.DefaultStudyVaultRoot);
            StatusText.Text = msg;
        }
    }

    private async Task RevealTabInHydrogenAsync(PdfTabSession tab)
    {
        var (_, msg) = await IpcBridgeService.RevealInHydrogenAsync(tab.FilePath);
        StatusText.Text = msg;
    }
}
