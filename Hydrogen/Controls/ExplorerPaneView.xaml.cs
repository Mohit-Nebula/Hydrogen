using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Hydrogen.Core.Data;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Hydrogen.Themes;
using Hydrogen.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;

namespace Hydrogen.Controls;

public sealed partial class ExplorerPaneView : UserControl
{
    private readonly List<FileItemViewModel> _allItems = new();
    private readonly DebouncedWatcherService _watcher = new(debounceMs: 200);

    private DatabaseService? _database;
    private FileSystemService? _fileSystem;
    private ShellThumbnailService? _thumbnails;
    private ThemeState _theme = new();
    private LayoutMetricsState _metrics = new();

    private ItemsWrapGrid? _gridWrapPanel;
    private CancellationTokenSource? _loadCts;
    private string _currentPath = FileSystemVirtualPaths.ThisPC;
    private string _filterText = string.Empty;
    private string _categoryFilter = "All";
    private string _sortField = "Name";
    private bool _sortAscending = true;
    private ExplorerViewMode _viewMode = ExplorerViewMode.Grid;
    private AppLayoutMode _layoutMode = AppLayoutMode.Classic;
    private AnimationSpeedMode _animationSpeed = AnimationSpeedMode.Smooth;
    private bool _isSplitHeaderVisible;
    private bool _isActivePane = true;

    public ExplorerPaneView()
    {
        InitializeComponent();
        _watcher.FolderChanged += OnWatchedFolderChanged;
    }

    public ThemeState Theme
    {
        get => _theme;
        private set => _theme = value;
    }

    public LayoutMetricsState Metrics
    {
        get => _metrics;
        private set => _metrics = value;
    }

    public string CurrentPath => _currentPath;
    public Stack<string> BackHistory { get; } = new();
    public Stack<string> ForwardHistory { get; } = new();
    public ObservableCollection<FileItemViewModel> FilteredItems { get; } = new();
    public IReadOnlyList<FileItemViewModel> AllItems => _allItems;

    public event EventHandler? Activated;
    public event EventHandler<string>? Navigated;
    public event EventHandler<string>? StatusUpdated;
    public event EventHandler<FileItemViewModel?>? SelectionChangedEvent;
    public event EventHandler<FileItemViewModel>? QuickLookRequested;
    public event EventHandler<FileItemViewModel>? OpenExternalRequested;
    public event EventHandler<FileItemViewModel>? RenameRequested;
    public event EventHandler<FileItemViewModel>? DeleteRequested;
    public event EventHandler<FileItemViewModel>? PinFolderRequested;
    public event EventHandler? NewFolderRequested;
    public event EventHandler<IReadOnlyList<FileItemViewModel>>? OpenInUraniumDocsRequested;
    public event EventHandler<string>? IndexPdfFolderRequested;
    public event EventHandler<(string[] SourcePaths, string DestinationFolder)>? FilesDroppedToMove;
    public event EventHandler<(int All, int Folders, int Pdfs, int Images, int Docs)>? CategoryCountsUpdated;

    public void Initialize(
        DatabaseService database,
        FileSystemService fileSystem,
        ShellThumbnailService thumbnails,
        ThemeState theme,
        LayoutMetricsState metrics)
    {
        _database = database;
        _fileSystem = fileSystem;
        _thumbnails = thumbnails;
        _theme = theme;
        _metrics = metrics;
        Bindings.Update();
    }

    public void DisposeWatcher() => _watcher.Dispose();

    public void SetActiveState(bool isActive, bool showSplitChrome)
    {
        _isActivePane = isActive;
        _isSplitHeaderVisible = showSplitChrome;
        SplitPaneHeader.Visibility = showSplitChrome ? Visibility.Visible : Visibility.Collapsed;
        PaneBorder.BorderBrush = showSplitChrome && isActive
            ? Theme.AccentBrush
            : new SolidColorBrush(Colors.Transparent);
    }

    public void SetViewMode(ExplorerViewMode mode)
    {
        _viewMode = mode;
        bool isGrid = mode == ExplorerViewMode.Grid;
        FilesGridView.Visibility = isGrid ? Visibility.Visible : Visibility.Collapsed;
        FilesListView.Visibility = isGrid ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetLayoutMode(AppLayoutMode layout)
    {
        _layoutMode = layout;
        RefreshHomeDashboardVisibility();
    }

    public void SetFilter(string filterText)
    {
        _filterText = filterText?.Trim() ?? string.Empty;
        ApplyFilter();
    }

    public void SetCategoryFilter(string category)
    {
        _categoryFilter = string.IsNullOrWhiteSpace(category) ? "All" : category;
        ApplyFilter();
    }

    public void SetSort(string sortField, bool ascending)
    {
        _sortField = string.IsNullOrWhiteSpace(sortField) ? "Name" : sortField;
        _sortAscending = ascending;
        ApplyFilter();
    }

    public void SetAnimationSpeed(AnimationSpeedMode mode)
    {
        _animationSpeed = mode;
    }

    public void UpdateGridWrapSizing()
    {
        if (_gridWrapPanel is not null)
        {
            _gridWrapPanel.ItemWidth = Metrics.GridCardWidth;
            _gridWrapPanel.ItemHeight = Metrics.GridCardHeight;
        }
    }

    public FileItemViewModel? GetSelectedItem()
    {
        return _viewMode == ExplorerViewMode.Grid
            ? FilesGridView.SelectedItem as FileItemViewModel
            : FilesListView.SelectedItem as FileItemViewModel;
    }

    public IReadOnlyList<FileItemViewModel> GetSelectedItems()
    {
        var list = _viewMode == ExplorerViewMode.Grid
            ? FilesGridView.SelectedItems
            : FilesListView.SelectedItems;

        var result = new List<FileItemViewModel>(list.Count);
        foreach (var obj in list)
        {
            if (obj is FileItemViewModel vm)
            {
                result.Add(vm);
            }
        }
        return result;
    }

    public async Task NavigateToAsync(string targetPath, bool recordHistory = true)
    {
        if (_fileSystem is null || _database is null)
        {
            return;
        }

        bool isTagView = targetPath.StartsWith(FileSystemVirtualPaths.TagFilterPrefix, StringComparison.OrdinalIgnoreCase);
        bool isThisPc = string.Equals(targetPath, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase);

        if (!isThisPc && !isTagView && !Directory.Exists(targetPath))
        {
            StatusUpdated?.Invoke(this, $"Folder not found: {targetPath}");
            return;
        }

        if (recordHistory && !string.Equals(_currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            BackHistory.Push(_currentPath);
            ForwardHistory.Clear();
        }

        _currentPath = targetPath;
        SplitPanePathText.Text = isThisPc
            ? "This PC"
            : isTagView
                ? $"Tag: {targetPath[FileSystemVirtualPaths.TagFilterPrefix.Length..]}"
                : Path.GetFileName(targetPath) is { Length: > 0 } leaf ? leaf : targetPath;

        if (isThisPc || isTagView)
        {
            _watcher.Stop();
        }
        else
        {
            _watcher.Watch(targetPath);
        }

        RefreshHomeDashboardVisibility();
        Navigated?.Invoke(this, targetPath);

        await ReloadCurrentDirectoryAsync();
    }

    public async Task ReloadCurrentDirectoryAsync()
    {
        if (_fileSystem is null || _database is null)
        {
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        string path = _currentPath;
        StatusUpdated?.Invoke(this, "Loading...");

        try
        {
            IReadOnlyList<FileItem> items;
            if (path.StartsWith(FileSystemVirtualPaths.TagFilterPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var tagName = path[FileSystemVirtualPaths.TagFilterPrefix.Length..];
                items = await Task.Run(() =>
                {
                    var taggedPaths = _database.GetFilesByTag(tagName);
                    return _fileSystem.BuildFileItemsFromPaths(taggedPaths);
                }, cts.Token);
            }
            else
            {
                items = await Task.Run(() => _fileSystem.GetDirectoryContents(path, cts.Token), cts.Token);
            }

            if (cts.IsCancellationRequested)
            {
                return;
            }

            var tagMap = await Task.Run(
                () => _database.GetTagsMapForPaths(items.Select(i => i.FullPath)),
                cts.Token);

            if (cts.IsCancellationRequested)
            {
                return;
            }

            _allItems.Clear();
            foreach (var item in items)
            {
                var vm = new FileItemViewModel(item, Theme, Metrics);
                if (tagMap.TryGetValue(item.FullPath, out var tags))
                {
                    vm.ApplyTags(tags);
                }
                _allItems.Add(vm);
            }

            ApplyFilter();

            if (_layoutMode == AppLayoutMode.Classic &&
                string.Equals(path, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase))
            {
                _ = PopulateHomeDashboardAsync(cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (Exception ex)
        {
            StatusUpdated?.Invoke(this, $"Error loading folder: {ex.Message}");
        }
    }

    public void RefreshTagsForPath(string filePath)
    {
        if (_database is null)
        {
            return;
        }

        var item = _allItems.FirstOrDefault(i => string.Equals(i.FullPath, filePath, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
        {
            item.ApplyTags(_database.GetTagsForFile(filePath));
        }
    }

    public void RefreshVisibleGridThumbnails()
    {
        int sizePx = Metrics.ThumbnailSizePx;
        for (int i = 0; i < FilteredItems.Count; i++)
        {
            if (FilesGridView.ContainerFromIndex(i) is SelectorItem container
                && container.Tag is ContainerThumbState refs
                && ShouldExtractThumbnail(FilteredItems[i]))
            {
                StartThumbnailLoadForContainer(FilteredItems[i], refs, sizePx);
            }
        }
    }

    public void ApplyTabSession(TabSession session)
    {
        BackHistory.Clear();
        foreach (var p in session.BackHistory.Reverse())
        {
            BackHistory.Push(p);
        }

        ForwardHistory.Clear();
        foreach (var p in session.ForwardHistory.Reverse())
        {
            ForwardHistory.Push(p);
        }

        _filterText = session.FilterText;
        _ = NavigateToAsync(session.CurrentPath, recordHistory: false);
    }

    public void SaveToTabSession(TabSession session)
    {
        session.CurrentPath = _currentPath;
        session.FilterText = _filterText;
        session.Title = string.Equals(_currentPath, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase)
            ? "This PC"
            : _currentPath.StartsWith(FileSystemVirtualPaths.TagFilterPrefix, StringComparison.OrdinalIgnoreCase)
                ? $"#{_currentPath[FileSystemVirtualPaths.TagFilterPrefix.Length..]}"
                : Path.GetFileName(_currentPath) is { Length: > 0 } leaf ? leaf : _currentPath;

        session.BackHistory.Clear();
        foreach (var p in BackHistory.Reverse())
        {
            session.BackHistory.Push(p);
        }

        session.ForwardHistory.Clear();
        foreach (var p in ForwardHistory.Reverse())
        {
            session.ForwardHistory.Push(p);
        }
    }

    public bool GoBack()
    {
        if (BackHistory.Count == 0) return false;
        ForwardHistory.Push(_currentPath);
        _ = NavigateToAsync(BackHistory.Pop(), recordHistory: false);
        return true;
    }

    public bool GoForward()
    {
        if (ForwardHistory.Count == 0) return false;
        BackHistory.Push(_currentPath);
        _ = NavigateToAsync(ForwardHistory.Pop(), recordHistory: false);
        return true;
    }

    public bool GoUp()
    {
        if (string.Equals(_currentPath, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (_currentPath.StartsWith(FileSystemVirtualPaths.TagFilterPrefix, StringComparison.OrdinalIgnoreCase))
        {
            _ = NavigateToAsync(FileSystemVirtualPaths.ThisPC);
            return true;
        }
        var parent = Directory.GetParent(_currentPath);
        _ = NavigateToAsync(parent is not null ? parent.FullName : FileSystemVirtualPaths.ThisPC);
        return true;
    }

    private void ApplyFilter()
    {
        int allCount = _allItems.Count;
        int folderCount = 0;
        int pdfCount = 0;
        int imageCount = 0;
        int docCount = 0;

        foreach (var item in _allItems)
        {
            if (item.IsDirectory || item.IsDrive) folderCount++;
            else if (item.Kind == FileEntryKind.Pdf) pdfCount++;
            else if (item.Kind == FileEntryKind.Image) imageCount++;
            else if (item.Kind == FileEntryKind.Document || item.Kind == FileEntryKind.Code) docCount++;
        }

        if (_isActivePane)
        {
            CategoryCountsUpdated?.Invoke(this, (allCount, folderCount, pdfCount, imageCount, docCount));
        }

        IEnumerable<FileItemViewModel> query = _allItems;

        if (!string.IsNullOrEmpty(_filterText))
        {
            query = query.Where(item => item.Name.Contains(_filterText, StringComparison.OrdinalIgnoreCase));
        }

        query = _categoryFilter switch
        {
            "Folders" => query.Where(item => item.IsDirectory || item.IsDrive),
            "PDFs" => query.Where(item => item.Kind == FileEntryKind.Pdf),
            "Images" => query.Where(item => item.Kind == FileEntryKind.Image),
            "Docs" => query.Where(item => item.Kind == FileEntryKind.Document || item.Kind == FileEntryKind.Code),
            _ => query
        };

        query = (_sortField, _sortAscending) switch
        {
            ("Size", true) => query.OrderByDescending(i => i.IsDrive).ThenByDescending(i => i.IsDirectory).ThenBy(i => i.Model.SizeBytes).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("Size", false) => query.OrderByDescending(i => i.IsDrive).ThenByDescending(i => i.IsDirectory).ThenByDescending(i => i.Model.SizeBytes).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("Date", true) => query.OrderByDescending(i => i.IsDrive).ThenByDescending(i => i.IsDirectory).ThenBy(i => i.Model.LastModifiedLocal).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("Date", false) => query.OrderByDescending(i => i.IsDrive).ThenByDescending(i => i.IsDirectory).ThenByDescending(i => i.Model.LastModifiedLocal).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            (_, false) => query.OrderByDescending(i => i.IsDrive).ThenByDescending(i => i.IsDirectory).ThenByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase),
            _ => query.OrderByDescending(i => i.IsDrive).ThenByDescending(i => i.IsDirectory).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        };

        FilteredItems.Clear();
        foreach (var item in query)
        {
            FilteredItems.Add(item);
        }

        bool isEmpty = FilteredItems.Count == 0;
        EmptyStatePanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateText.Text = string.IsNullOrEmpty(_filterText)
            ? (_categoryFilter == "All" ? "This folder is empty" : $"No {_categoryFilter.ToLowerInvariant()} in this folder")
            : $"No items match \"{_filterText}\"";

        var status = FilteredItems.Count == _allItems.Count
            ? $"{FilteredItems.Count} item{(FilteredItems.Count == 1 ? "" : "s")}"
            : $"{FilteredItems.Count} of {_allItems.Count} items";

        SplitPaneCountText.Text = status;
        if (_isActivePane)
        {
            StatusUpdated?.Invoke(this, status);
        }
    }

    private void RefreshHomeDashboardVisibility()
    {
        bool show = _layoutMode == AppLayoutMode.Classic
            && !_isSplitHeaderVisible
            && string.Equals(_currentPath, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase);

        HomeDashboardPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task PopulateHomeDashboardAsync(CancellationToken ct)
    {
        if (_fileSystem is null || _database is null)
        {
            return;
        }

        var roots = new List<string> { _fileSystem.GetDownloadsPath(), _database.DefaultStudyVaultRoot };
        var (recent, shots) = await Task.Run(() =>
        {
            var rec = _fileSystem.GetRecentFiles(roots, 5);
            var sc = _fileSystem.GetLatestScreenshots(5);
            return (rec, sc);
        }, ct);

        if (ct.IsCancellationRequested)
        {
            return;
        }

        RecentFilesList.ItemsSource = recent.Select(r => new FileItemViewModel(r, Theme, Metrics)).ToList();
        LatestScreenshotsList.ItemsSource = shots.Select(s => new FileItemViewModel(s, Theme, Metrics)).ToList();
    }

    // =========================================================================
    // Strictly Virtualized Thumbnail Pipeline
    // =========================================================================

    private void OnGridWrapPanelLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ItemsWrapGrid wrapGrid)
        {
            _gridWrapPanel = wrapGrid;
            UpdateGridWrapSizing();
        }
    }

    private void OnGridContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        HandleContainerContentChanging(args, Metrics.ThumbnailSizePx, isGrid: true);

    private void OnListContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        HandleContainerContentChanging(args, 64, isGrid: false);

    private void HandleContainerContentChanging(ContainerContentChangingEventArgs args, int sizePx, bool isGrid)
    {
        var refs = GetOrCreateContainerRefs(args.ItemContainer);
        if (refs is null)
        {
            return;
        }

        if (args.InRecycleQueue)
        {
            CancelContainerLoad(refs);
            refs.ThumbImage.Source = null;
            refs.ThumbImage.Visibility = Visibility.Collapsed;
            refs.FallbackIcon.Visibility = Visibility.Visible;
            return;
        }

        if (args.Item is not FileItemViewModel vm)
        {
            return;
        }

        if (args.Phase == 0)
        {
            CancelContainerLoad(refs);
            refs.ThumbImage.Source = null;
            refs.ThumbImage.Visibility = Visibility.Collapsed;
            refs.FallbackIcon.Visibility = Visibility.Visible;

            if (ShouldExtractThumbnail(vm))
            {
                args.RegisterUpdateCallback(isGrid
                    ? OnGridContainerContentChanging
                    : OnListContainerContentChanging);
            }
        }
        else if (args.Phase >= 1)
        {
            StartThumbnailLoadForContainer(vm, refs, sizePx);
        }
    }

    private void StartThumbnailLoadForContainer(FileItemViewModel vm, ContainerThumbState refs, int sizePx)
    {
        CancelContainerLoad(refs);

        var folderToken = _loadCts?.Token ?? CancellationToken.None;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(folderToken);
        refs.ActiveCts = cts;

        _ = LoadThumbnailIntoContainerAsync(vm.FullPath, refs, sizePx, cts);
    }

    private async Task LoadThumbnailIntoContainerAsync(
        string fullPath,
        ContainerThumbState refs,
        int sizePx,
        CancellationTokenSource cts)
    {
        if (_thumbnails is null)
        {
            return;
        }

        try
        {
            using var lease = await _thumbnails.GetThumbnailAsync(fullPath, sizePx, cts.Token);
            if (lease is null || cts.IsCancellationRequested || !ReferenceEquals(refs.ActiveCts, cts))
            {
                return;
            }

            var wb = new WriteableBitmap(lease.Width, lease.Height);
            using (var stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(lease.Pixels);
            }
            wb.Invalidate();

            if (cts.IsCancellationRequested || !ReferenceEquals(refs.ActiveCts, cts))
            {
                return;
            }

            refs.ThumbImage.Source = wb;
            refs.ThumbImage.Visibility = Visibility.Visible;
            refs.FallbackIcon.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // Fast scroll / folder change
        }
        catch
        {
            // Keep fallback icon
        }
    }

    private static bool ShouldExtractThumbnail(FileItemViewModel vm) => !vm.IsDrive && !vm.IsCloudOnly;

    private static ContainerThumbState? GetOrCreateContainerRefs(SelectorItem container)
    {
        if (container.Tag is ContainerThumbState existing)
        {
            return existing;
        }

        if (container.ContentTemplateRoot is not FrameworkElement root)
        {
            return null;
        }

        if (root.FindName("ThumbImage") is Image thumbImage &&
            root.FindName("FallbackIcon") is FontIcon fallbackIcon)
        {
            var state = new ContainerThumbState(thumbImage, fallbackIcon);
            container.Tag = state;
            return state;
        }

        return null;
    }

    private static void CancelContainerLoad(ContainerThumbState state)
    {
        var old = state.ActiveCts;
        state.ActiveCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    private sealed class ContainerThumbState
    {
        public ContainerThumbState(Image thumbImage, FontIcon fallbackIcon)
        {
            ThumbImage = thumbImage;
            FallbackIcon = fallbackIcon;
        }

        public Image ThumbImage { get; }
        public FontIcon FallbackIcon { get; }
        public CancellationTokenSource? ActiveCts { get; set; }
    }

    // =========================================================================
    // Interactions, Drag & Drop, Context Menu
    // =========================================================================

    private void OnPanePointerPressed(object sender, PointerRoutedEventArgs e) => Activated?.Invoke(this, EventArgs.Empty);

    private void OnFileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        SelectionChangedEvent?.Invoke(this, GetSelectedItem());
    }

    private void OnFileItemDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);
        if ((e.OriginalSource as FrameworkElement)?.DataContext is FileItemViewModel item)
        {
            if (item.IsDirectory)
            {
                _ = NavigateToAsync(item.FullPath);
            }
            else if (item.Kind == FileEntryKind.Image)
            {
                QuickLookRequested?.Invoke(this, item);
            }
            else
            {
                OpenExternalRequested?.Invoke(this, item);
            }
        }
    }

    private void OnDashboardItemClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FileItemViewModel item)
        {
            QuickLookRequested?.Invoke(this, item);
        }
    }

    private void OnQuickVaultClick(object sender, RoutedEventArgs e)
    {
        if (_database is null || sender is not Button btn || btn.Tag is not string subFolder)
        {
            return;
        }

        var target = Path.Combine(_database.DefaultStudyVaultRoot, subFolder);
        Directory.CreateDirectory(target);
        _ = NavigateToAsync(target);
    }

    private void OnFileItemRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);

        var item = (e.OriginalSource as FrameworkElement)?.DataContext as FileItemViewModel;
        var currentSelected = GetSelectedItems();
        if (item is not null && !currentSelected.Any(x => string.Equals(x.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase)))
        {
            if (_viewMode == ExplorerViewMode.Grid) FilesGridView.SelectedItem = item;
            else FilesListView.SelectedItem = item;
            currentSelected = new[] { item };
        }

        var selectedPdfs = currentSelected.Where(x => x.Kind == FileEntryKind.Pdf).ToList();
        var flyout = new MenuFlyout();

        if (selectedPdfs.Count > 0)
        {
            var uraniumCmd = new MenuFlyoutItem
            {
                Text = selectedPdfs.Count > 1
                    ? $"Open {selectedPdfs.Count} PDFs in Uranium Docs"
                    : "Open in Uranium Docs"
            };
            uraniumCmd.Click += (_, _) => OpenInUraniumDocsRequested?.Invoke(this, selectedPdfs);
            flyout.Items.Add(uraniumCmd);
        }

        if (item is not null)
        {
            if (item.IsDirectory)
            {
                var openCmd = new MenuFlyoutItem { Text = "Open Folder" };
                openCmd.Click += (_, _) => _ = NavigateToAsync(item.FullPath);
                flyout.Items.Add(openCmd);

                var idxPdfCmd = new MenuFlyoutItem { Text = "Index PDFs in Folder (Offline Search)" };
                idxPdfCmd.Click += (_, _) => IndexPdfFolderRequested?.Invoke(this, item.FullPath);
                flyout.Items.Add(idxPdfCmd);
            }
            else
            {
                var qlCmd = new MenuFlyoutItem { Text = "Quick Look (Space)" };
                qlCmd.Click += (_, _) => QuickLookRequested?.Invoke(this, item);
                flyout.Items.Add(qlCmd);

                var extCmd = new MenuFlyoutItem { Text = "Open External App" };
                extCmd.Click += (_, _) => OpenExternalRequested?.Invoke(this, item);
                flyout.Items.Add(extCmd);
            }

            if (!item.IsDrive)
            {
                if (item.IsDirectory)
                {
                    var pinCmd = new MenuFlyoutItem { Text = "Pin to Sidebar" };
                    pinCmd.Click += (_, _) => PinFolderRequested?.Invoke(this, item);
                    flyout.Items.Add(pinCmd);
                }

                var renameCmd = new MenuFlyoutItem { Text = "Rename (F2)" };
                renameCmd.Click += (_, _) => RenameRequested?.Invoke(this, item);
                flyout.Items.Add(renameCmd);

                var deleteCmd = new MenuFlyoutItem { Text = "Delete to Recycle Bin (Del)" };
                deleteCmd.Click += (_, _) => DeleteRequested?.Invoke(this, item);
                flyout.Items.Add(deleteCmd);
            }

            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        if (!string.Equals(_currentPath, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase) &&
            !_currentPath.StartsWith(FileSystemVirtualPaths.TagFilterPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var newFolderCmd = new MenuFlyoutItem { Text = "New Folder (Ctrl+Shift+N)" };
            newFolderCmd.Click += (_, _) => NewFolderRequested?.Invoke(this, EventArgs.Empty);
            flyout.Items.Add(newFolderCmd);
        }

        var refreshCmd = new MenuFlyoutItem { Text = "Refresh (F5)" };
        refreshCmd.Click += (_, _) => _ = ReloadCurrentDirectoryAsync();
        flyout.Items.Add(refreshCmd);

        if (sender is FrameworkElement target)
        {
            flyout.ShowAt(target, e.GetPosition(target));
        }
    }

    private void OnFilesDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var paths = e.Items
            .OfType<FileItemViewModel>()
            .Where(i => !i.IsDrive)
            .Select(i => i.FullPath)
            .ToArray();

        if (paths.Length == 0)
        {
            e.Cancel = true;
            return;
        }

        e.Data.RequestedOperation = DataPackageOperation.Move;
        e.Data.Properties["HydrogenPaths"] = paths;
        e.Data.Properties["HydrogenSourceFolder"] = _currentPath;
    }

    private void OnPaneDragOver(object sender, DragEventArgs e)
    {
        if (string.Equals(_currentPath, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase) ||
            _currentPath.StartsWith(FileSystemVirtualPaths.TagFilterPrefix, StringComparison.OrdinalIgnoreCase))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        if (e.DataView.Properties.TryGetValue("HydrogenPaths", out var raw) && raw is string[] paths && paths.Length > 0)
        {
            if (e.DataView.Properties.TryGetValue("HydrogenSourceFolder", out var srcFolderObj) &&
                srcFolderObj is string srcFolder &&
                string.Equals(srcFolder, _currentPath, StringComparison.OrdinalIgnoreCase))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }

            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.Caption = $"Move to {Path.GetFileName(_currentPath) ?? _currentPath}";
        }
    }

    private void OnPaneDrop(object sender, DragEventArgs e)
    {
        if (string.Equals(_currentPath, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase) ||
            _currentPath.StartsWith(FileSystemVirtualPaths.TagFilterPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (e.DataView.Properties.TryGetValue("HydrogenPaths", out var raw) && raw is string[] paths && paths.Length > 0)
        {
            FilesDroppedToMove?.Invoke(this, (paths, _currentPath));
        }
    }

    private void OnCardPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border card) return;
        card.BorderBrush = Theme.AccentBrush;
        card.Background = Theme.CardHoverBackground;

        if (_animationSpeed != AnimationSpeedMode.Off)
        {
            card.TranslationTransition ??= new Vector3Transition
            {
                Duration = _animationSpeed == AnimationSpeedMode.Fast
                    ? TimeSpan.FromMilliseconds(90)
                    : TimeSpan.FromMilliseconds(170)
            };
            card.Translation = new System.Numerics.Vector3(0, -2, 0);
        }
    }

    private void OnCardPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border card) return;
        card.BorderBrush = Theme.BorderBrush;
        card.Background = Theme.CardBackground;
        card.Translation = System.Numerics.Vector3.Zero;
    }

    private void OnPaneBackClick(object sender, RoutedEventArgs e) => GoBack();
    private void OnPaneUpClick(object sender, RoutedEventArgs e) => GoUp();

    private void OnWatchedFolderChanged(object? sender, string path)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _ = ReloadCurrentDirectoryAsync();
            }
        });
    }
}
