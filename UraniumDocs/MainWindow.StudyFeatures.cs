using System.Runtime.InteropServices.WindowsRuntime;
using Hydrogen.Core.Data;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using UraniumDocs.Models;
using UraniumDocs.Themes;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace UraniumDocs;

public sealed partial class MainWindow
{
    // =========================================================================
    // 4-Tab Sidebar: Pinned Chapter Folders, Thumbnails, Hierarchical TOC, Saved
    // =========================================================================

    private void OnToggleSidebarClick(object sender, RoutedEventArgs e)
    {
        _isSidebarOpen = !_isSidebarOpen;
        UpdateWorkspaceVisibility();
        UpdateSidebarTabVisuals();
    }

    private void OnShowSidebarFoldersClick(object sender, RoutedEventArgs e) => SwitchSidebarTab("folders");
    private void OnShowSidebarThumbsClick(object sender, RoutedEventArgs e) => SwitchSidebarTab("thumbs");
    private void OnShowSidebarTocClick(object sender, RoutedEventArgs e) => SwitchSidebarTab("toc");
    private void OnShowSidebarBookmarksClick(object sender, RoutedEventArgs e) => SwitchSidebarTab("bookmarks");

    private void SwitchSidebarTab(string tabId)
    {
        _activeSidebarTab = tabId;
        SidebarFoldersPanel.Visibility = tabId == "folders" ? Visibility.Visible : Visibility.Collapsed;
        ThumbnailsList.Visibility = tabId == "thumbs" ? Visibility.Visible : Visibility.Collapsed;
        SidebarTocPanel.Visibility = tabId == "toc" ? Visibility.Visible : Visibility.Collapsed;
        SidebarSavedPanel.Visibility = tabId == "bookmarks" ? Visibility.Visible : Visibility.Collapsed;

        if (tabId == "bookmarks" && _activePane.Session is { } s)
        {
            _ = RefreshAnnotationsSidebarAsync(s);
        }
        UpdateSidebarTabVisuals();
    }

    private void UpdateSidebarTabVisuals()
    {
        SidebarToggleBtn.Background = _isSidebarOpen ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);

        void StyleTab(Button btn, bool active)
        {
            btn.Background = active ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
            btn.BorderBrush = active ? Theme.AccentBorderBrush : new SolidColorBrush(Colors.Transparent);
            btn.BorderThickness = new Thickness(1);
        }

        StyleTab(SideTabFoldersBtn, _activeSidebarTab == "folders");
        StyleTab(SideTabThumbBtn, _activeSidebarTab == "thumbs");
        StyleTab(SideTabTocBtn, _activeSidebarTab == "toc");
        StyleTab(SideTabBookBtn, _activeSidebarTab == "bookmarks");
    }

    private void OnShowSavedBookmarksClick(object sender, RoutedEventArgs e)
    {
        BookmarksList.Visibility = Visibility.Visible;
        AnnotationsList.Visibility = Visibility.Collapsed;
        SavedFilterMarksBtn.Background = Theme.AccentSoftBrush;
        SavedFilterAnnotsBtn.Background = new SolidColorBrush(Colors.Transparent);
    }

    private void OnShowSavedAnnotationsClick(object sender, RoutedEventArgs e)
    {
        BookmarksList.Visibility = Visibility.Collapsed;
        AnnotationsList.Visibility = Visibility.Visible;
        SavedFilterAnnotsBtn.Background = Theme.AccentSoftBrush;
        SavedFilterMarksBtn.Background = new SolidColorBrush(Colors.Transparent);
        if (_activePane.Session is { } s)
        {
            _ = RefreshAnnotationsSidebarAsync(s);
        }
    }

    private void RefreshRecentPdfs()
    {
        RecentPdfs.Clear();
        foreach (var item in _database.GetRecentPdfStates(12))
        {
            RecentPdfs.Add(new RecentPdfViewItem
            {
                State = item,
                Theme = Theme
            });
        }

        HomeStatRecentText.Text = $"{RecentPdfs.Count} Recent PDF(s)";
        if (RecentPdfs.Count > 0)
        {
            var latest = RecentPdfs[0];
            HomeContinueCard.Visibility = Visibility.Visible;
            HomeLastDocTitle.Text = latest.FileName;
            HomeLastDocPath.Text = latest.DirectoryDisplay;
            HomeLastDocBadge.Text = $"{latest.ResumeBadge} • {latest.ProgressPercent:0}%";
            HomeLastDocProgress.Value = latest.ProgressPercent;
        }
        else
        {
            HomeContinueCard.Visibility = Visibility.Collapsed;
        }
    }

    private void OnHomeResumeLastClick(object sender, RoutedEventArgs e)
    {
        if (RecentPdfs.Count > 0 && File.Exists(RecentPdfs[0].FilePath))
        {
            _ = OpenPdfFilesAsync(new[] { RecentPdfs[0].FilePath });
        }
    }

    private void OnOpenDefaultPdfSettingsClick(object sender, RoutedEventArgs e)
    {
        SwitchSettingsTab("default-app");
        SettingsOverlay.Visibility = Visibility.Visible;
        UpdateDefaultPdfStatusUi();
    }

    private void RefreshChapterFolders()
    {
        ChapterFolders.Clear();
        var folders = _database.GetPdfChapterFolders();
        foreach (var folder in folders)
        {
            var vm = new ChapterFolderViewItem
            {
                Id = folder.Id,
                Name = folder.Name,
                FolderPath = folder.FolderPath,
                Icon = folder.Icon,
                IsPinned = folder.IsPinned,
                Theme = Theme
            };

            if (Directory.Exists(folder.FolderPath))
            {
                try
                {
                    var pdfFiles = Directory.EnumerateFiles(folder.FolderPath, "*.pdf", SearchOption.TopDirectoryOnly)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .Take(60);

                    foreach (var pdf in pdfFiles)
                    {
                        var st = _database.GetPdfReadingState(pdf);
                        vm.Files.Add(new ChapterFolderFileItem
                        {
                            FilePath = pdf,
                            FileName = Path.GetFileName(pdf),
                            CurrentPage = (st?.LastPageIndex ?? 0) + 1,
                            TotalPages = st?.TotalPages ?? 0,
                            ProgressPercent = st?.ProgressPercent ?? 0
                        });
                    }
                }
                catch
                {
                    // Skip unreadable directory
                }
            }

            ChapterFolders.Add(vm);
        }

        HomeStatChaptersText.Text = $"{ChapterFolders.Count} Chapter Folder(s)";
    }

    private void OnToggleFolderPinClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            var folder = ChapterFolders.FirstOrDefault(f => f.Id == id);
            if (folder is not null)
            {
                _database.SetPdfChapterFolderPinned(id, !folder.IsPinned);
                RefreshChapterFolders();
            }
        }
    }

    private void OnDeleteChapterFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            _database.DeletePdfChapterFolder(id);
            RefreshChapterFolders();
            StatusText.Text = "Removed chapter folder";
        }
    }

    private async void OnOpenAllFolderPdfsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button btn && btn.Tag is string id)
            {
                await OpenChapterFolderAsync(id);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open folder PDFs: {ex.Message}";
        }
    }

    private async Task OpenChapterFolderAsync(string id)
    {
        var folder = ChapterFolders.FirstOrDefault(f => f.Id == id);
        if (folder is null) return;

        var files = folder.Files.Select(f => f.FilePath).Where(File.Exists).ToArray();
        if (files.Length == 0)
        {
            StatusText.Text = $"No PDFs found inside \"{folder.Name}\"";
            return;
        }

        await OpenPdfFilesAsync(files, queueRemainingHibernated: true);
        UpdateMemoryTelemetry(_ramGovernor.GetMemoryStats());
    }

    private async void OnChapterFileClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button btn && btn.Tag is string filePath && File.Exists(filePath))
            {
                await OpenPdfFilesAsync(new[] { filePath });
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open chapter PDF: {ex.Message}";
        }
    }

    private void OnOpenAddFolderModalClick(object sender, RoutedEventArgs e)
    {
        InputChapterFolderPath.Text = string.Empty;
        InputChapterFolderName.Text = string.Empty;
        ChkPinFolderTop.IsChecked = true;
        _selectedFolderIcon = "⚛️";
        UpdateFolderIconButtonVisuals();
        AddFolderOverlay.Visibility = Visibility.Visible;
    }

    private void OnCloseAddFolderModalClick(object sender, RoutedEventArgs e) => AddFolderOverlay.Visibility = Visibility.Collapsed;
    private void OnAddFolderBackdropTapped(object sender, TappedRoutedEventArgs e) => AddFolderOverlay.Visibility = Visibility.Collapsed;

    private async void OnBrowseChapterFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                InputChapterFolderPath.Text = folder.Path;
                if (string.IsNullOrWhiteSpace(InputChapterFolderName.Text))
                {
                    InputChapterFolderName.Text = folder.Name;
                }
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open folder picker: {ex.Message}";
        }
    }

    private void OnSelectFolderIconClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string icon)
        {
            _selectedFolderIcon = icon;
            UpdateFolderIconButtonVisuals();
        }
    }

    private void UpdateFolderIconButtonVisuals()
    {
        foreach (var b in new[] { FiconBtn0, FiconBtn1, FiconBtn2, FiconBtn3, FiconBtn4 })
        {
            bool active = b.Tag?.ToString() == _selectedFolderIcon;
            b.BorderBrush = active ? Theme.AccentBrush : Theme.BorderBrush;
            b.Background = active ? Theme.AccentSoftBrush : Theme.CardBackground;
            b.BorderThickness = new Thickness(active ? 2 : 1);
        }
    }

    private void OnSaveChapterFolderClick(object sender, RoutedEventArgs e)
    {
        string path = InputChapterFolderPath.Text?.Trim() ?? string.Empty;
        string name = InputChapterFolderName.Text?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            StatusText.Text = "Please choose a valid local folder path.";
            return;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            name = Path.GetFileName(path);
        }

        _database.UpsertPdfChapterFolder(new PdfChapterFolder
        {
            Name = name,
            FolderPath = path,
            Icon = _selectedFolderIcon,
            IsPinned = ChkPinFolderTop.IsChecked == true
        });

        AddFolderOverlay.Visibility = Visibility.Collapsed;
        RefreshChapterFolders();
        SwitchSidebarTab("folders");
        StatusText.Text = $"📌 Added chapter folder \"{name}\"";
    }

    // =========================================================================
    // Thumbnails, Hierarchical TOC TreeView, Bookmarks & Annotations
    // =========================================================================

    private int _sidebarRefreshGen;
    private int _annotRefreshGen;

    private async Task RefreshSidebarForSessionAsync(PdfTabSession session)
    {
        int gen = Interlocked.Increment(ref _sidebarRefreshGen);
        SidebarThumbnails.Clear();
        for (int i = 0; i < session.TotalPages; i++)
        {
            SidebarThumbnails.Add(new PdfThumbnailItem { PageIndex = i, Theme = Theme });
        }

        TocRootNodes.Clear();
        if (session.DocumentHandle != IntPtr.Zero)
        {
            var capturedHandle = session.DocumentHandle;
            var flatToc = await _pdfium.GetTableOfContentsAsync(capturedHandle);
            if (gen != _sidebarRefreshGen || !ReferenceEquals(session, _activePane.Session))
            {
                return;
            }
            BuildHierarchicalToc(flatToc);
        }
        TocEmptyText.Visibility = TocRootNodes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        RefreshBookmarksList(session);
        await RefreshAnnotationsSidebarAsync(session);
    }

    private void BuildHierarchicalToc(IReadOnlyList<PdfTocEntry> flat)
    {
        var stack = new Stack<(int Depth, PdfTocNode Node)>();
        foreach (var entry in flat)
        {
            var node = new PdfTocNode
            {
                Title = entry.Title,
                PageIndex = entry.PageIndex
            };

            while (stack.Count > 0 && stack.Peek().Depth >= entry.Depth)
            {
                stack.Pop();
            }

            if (stack.Count == 0)
            {
                TocRootNodes.Add(node);
            }
            else
            {
                stack.Peek().Node.Children.Add(node);
            }

            stack.Push((entry.Depth, node));
        }
    }

    private void OnTocTreeItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is PdfTocNode node && node.PageIndex >= 0)
        {
            _activePane.JumpToPage(node.PageIndex);
        }
    }

    private async Task RefreshAnnotationsSidebarAsync(PdfTabSession session)
    {
        int gen = Interlocked.Increment(ref _annotRefreshGen);
        if (session.DocumentHandle == IntPtr.Zero)
        {
            AnnotationItems.Clear();
            return;
        }

        try
        {
            var capturedHandle = session.DocumentHandle;
            var annots = await _pdfium.GetDocumentAnnotationsAsync(capturedHandle);
            if (gen != _annotRefreshGen || !ReferenceEquals(session, _activePane.Session))
            {
                return;
            }

            AnnotationItems.Clear();
            foreach (var a in annots)
            {
                AnnotationItems.Add(new PdfAnnotationViewItem
                {
                    Key = a.Key,
                    PageIndex = a.PageIndex,
                    AnnotIndex = a.AnnotIndex,
                    Subtype = a.Subtype,
                    SubtypeLabel = a.SubtypeLabel,
                    Contents = a.Contents,
                    R = a.R,
                    G = a.G,
                    B = a.B
                });
            }
        }
        catch
        {
            // Ignore unreadable annotations
        }
    }

    private void RefreshBookmarksList(PdfTabSession session)
    {
        BookmarkItems.Clear();
        var persisted = _database.GetPdfBookmarks(session.FilePath);
        foreach (var b in session.PendingBookmarks.ResolveEffectiveBookmarks(persisted))
        {
            BookmarkItems.Add(b);
        }
        UpdateBookmarkIconState();
    }

    private void OnThumbContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var refs = GetOrCreateThumbRefs(args.ItemContainer);
        if (refs is null) return;

        if (args.InRecycleQueue)
        {
            refs.Cancel();
            refs.ThumbImage.Source = null;
            refs.ThumbImage.Visibility = Visibility.Collapsed;
            refs.Placeholder.Visibility = Visibility.Visible;
            return;
        }

        if (args.Item is not PdfThumbnailItem item) return;

        if (args.Phase == 0)
        {
            refs.Cancel();
            refs.ThumbImage.Source = null;
            refs.ThumbImage.Visibility = Visibility.Collapsed;
            refs.Placeholder.Visibility = Visibility.Visible;
            args.RegisterUpdateCallback(OnThumbContainerContentChanging);
        }
        else if (args.Phase >= 1 && _activePane.Session is { DocumentHandle: not 0 } session)
        {
            var cts = new CancellationTokenSource();
            refs.ActiveCts = cts;
            _ = LoadSidebarThumbnailAsync(session.FilePath, session.DocumentHandle, item.PageIndex, refs, cts);
        }
    }

    private async Task LoadSidebarThumbnailAsync(
        string filePath,
        IntPtr docHandle,
        int pageIndex,
        ThumbContainerRefs refs,
        CancellationTokenSource cts)
    {
        try
        {
            using var rendered = await _pdfium.RenderSidebarThumbnailAsync(
                filePath, docHandle, pageIndex, 120, _settings.ReadingMode, cts.Token);

            if (rendered is null || cts.IsCancellationRequested || !ReferenceEquals(refs.ActiveCts, cts))
            {
                return;
            }

            var wb = new WriteableBitmap(rendered.Width, rendered.Height);
            using (var s = wb.PixelBuffer.AsStream())
            {
                s.Write(rendered.Pixels);
            }
            wb.Invalidate();

            if (cts.IsCancellationRequested || !ReferenceEquals(refs.ActiveCts, cts))
            {
                return;
            }

            refs.ThumbImage.Source = wb;
            refs.ThumbImage.Visibility = Visibility.Visible;
            refs.Placeholder.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // Fast scroll
        }
        catch
        {
            // Keep placeholder
        }
    }

    private static ThumbContainerRefs? GetOrCreateThumbRefs(SelectorItem container)
    {
        if (container.Tag is ThumbContainerRefs existing) return existing;
        if (container.ContentTemplateRoot is not FrameworkElement root) return null;
        if (root.FindName("ThumbImage") is Image img && root.FindName("ThumbPlaceholder") is FontIcon icon)
        {
            var state = new ThumbContainerRefs(img, icon);
            container.Tag = state;
            return state;
        }
        return null;
    }

    private sealed class ThumbContainerRefs
    {
        public ThumbContainerRefs(Image thumbImage, FontIcon placeholder)
        {
            ThumbImage = thumbImage;
            Placeholder = placeholder;
        }

        public Image ThumbImage { get; }
        public FontIcon Placeholder { get; }
        public CancellationTokenSource? ActiveCts { get; set; }

        public void Cancel()
        {
            var old = ActiveCts;
            ActiveCts = null;
            if (old is not null)
            {
                try { old.Cancel(); } catch { }
                old.Dispose();
            }
        }
    }

    private void OnSidebarAnnotationItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PdfAnnotationViewItem item)
        {
            _activePane.ScrollToAnnotation(item);
        }
    }

    private async void OnRemoveSidebarAnnotationClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button btn && btn.Tag is string key)
            {
                var item = AnnotationItems.FirstOrDefault(a => a.Key == key);
                if (item is not null)
                {
                    await _activePane.DeleteAnnotationAsync(item.PageIndex, item.Key, item.AnnotIndex);
                }
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Remove annotation failed: {ex.Message}";
        }
    }

    private void OnThumbnailItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PdfThumbnailItem item)
        {
            _activePane.JumpToPage(item.PageIndex);
        }
    }

    private void OnBookmarkItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PdfBookmarkEntry entry)
        {
            _activePane.JumpToPage(entry.PageIndex);
        }
    }

    private void OnRemoveBookmarkClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is long id && _activePane.Session is { } session)
        {
            if (session.PendingBookmarks.HasPendingChanges)
            {
                var persisted = _database.GetPdfBookmarks(session.FilePath);
                session.PendingBookmarks.RemoveBookmark(persisted, id);
            }
            else
            {
                _database.RemovePdfBookmark(id);
            }
            RefreshBookmarksList(session);
        }
    }

    private void OnToggleBookmarkClick(object sender, RoutedEventArgs e)
    {
        if (_activePane.Session is not { } session) return;

        bool added;
        if (session.PendingBookmarks.HasPendingChanges)
        {
            var persisted = _database.GetPdfBookmarks(session.FilePath);
            added = session.PendingBookmarks.ToggleBookmark(session.FilePath, persisted, session.CurrentPageIndex);
        }
        else
        {
            added = _database.TogglePdfBookmark(session.FilePath, session.CurrentPageIndex);
        }

        RefreshBookmarksList(session);
        StatusText.Text = added ? $"🔖 Bookmarked page {session.CurrentPageIndex + 1}" : $"Removed bookmark on page {session.CurrentPageIndex + 1}";
    }

    private void UpdateBookmarkIconState()
    {
        if (_activePane.Session is not { } session) return;
        bool marked = BookmarkItems.Any(b => b.PageIndex == session.CurrentPageIndex);
        BookmarkIcon.Glyph = marked ? "\uE735" : "\uE8A4";
    }

    // =========================================================================
    // Per-PDF Study Scratchpad Drawer (PdfNotes in hydrogen.db)
    // =========================================================================

    private void OnToggleNotesDrawerClick(object sender, RoutedEventArgs e)
    {
        _isNotesOpen = !_isNotesOpen;
        NotesToggleBtn.Background = _isNotesOpen ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        NotesToggleBtn.BorderBrush = _isNotesOpen ? Theme.AccentBorderBrush : new SolidColorBrush(Colors.Transparent);
        NotesToggleBtn.BorderThickness = new Thickness(1);
        if (_isNotesOpen && _activePane.Session is { } s)
        {
            LoadNotesForSession(s);
        }
        UpdateWorkspaceVisibility();
    }

    private void LoadNotesForSession(PdfTabSession session)
    {
        _suppressNotesSave = true;
        NotesDocLabel.Text = Path.GetFileName(session.FilePath);
        NotesTextBox.Text = _database.GetPdfNote(session.FilePath);
        NotesSaveStatus.Text = "Saved ✓";
        _suppressNotesSave = false;
    }

    private string? _pendingNoteFilePath;
    private string? _pendingNoteContent;
    private readonly object _pendingNoteLock = new();

    private void FlushPendingNotesSave()
    {
        _notesSaveCts?.Cancel();
        string? path;
        string? content;
        lock (_pendingNoteLock)
        {
            path = _pendingNoteFilePath;
            content = _pendingNoteContent;
            _pendingNoteFilePath = null;
            _pendingNoteContent = null;
        }
        if (!string.IsNullOrWhiteSpace(path) && content is not null)
        {
            try
            {
                _database.SavePdfNote(path, content);
            }
            catch { }
        }
    }

    private void OnNotesTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressNotesSave || _activePane.Session is not { } session) return;

        string filePath = session.FilePath;
        string content = NotesTextBox.Text ?? string.Empty;
        NotesSaveStatus.Text = "Saving...";

        lock (_pendingNoteLock)
        {
            _pendingNoteFilePath = filePath;
            _pendingNoteContent = content;
        }

        _notesSaveCts?.Cancel();
        var cts = new CancellationTokenSource();
        _notesSaveCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token).ConfigureAwait(false);
                _database.SavePdfNote(filePath, content);
                lock (_pendingNoteLock)
                {
                    if (string.Equals(_pendingNoteFilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(_pendingNoteContent, content, StringComparison.Ordinal))
                    {
                        _pendingNoteFilePath = null;
                        _pendingNoteContent = null;
                    }
                }
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!token.IsCancellationRequested &&
                        string.Equals(_activePane.Session?.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                    {
                        NotesSaveStatus.Text = "Saved ✓";
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // Debounced
            }
            finally
            {
                cts.Dispose();
            }
        });
    }

    // =========================================================================
    // Pomodoro & Mock Test / KPP Timer HUD + Full-Screen Floating Timer
    // =========================================================================

    private void WireStudyOverlayEvents()
    {
        FloatingTimerOverlay.PlayPauseRequested += (_, _) => _studyTimer.ToggleRunning();
        FloatingTimerOverlay.ResetRequested += (_, _) => _studyTimer.Reset();
        FloatingTimerOverlay.SolveQuestionRequested += (_, _) => _studyTimer.MarkQuestionSolved();
        FloatingTimerOverlay.FlagQuestionRequested += (_, _) =>
        {
            if (_studyTimer.FlagCurrentQuestion())
            {
                StatusText.Text = $"🚩 Flagged question #{Math.Min(_studyTimer.TotalQuestions, _studyTimer.SolvedQuestions + 1)} for review";
            }
        };
        FloatingTimerOverlay.SnapPositionRequested += (_, pos) =>
        {
            _prefs.FsTimerPosition = pos;
            _database.SaveUraniumPreferences(_prefs);
            PositionFloatingTimer();
            UpdateSettingsVisuals();
        };
        FloatingTimerOverlay.PositionDragged += (_, coords) =>
        {
            _prefs.FsTimerPosition = "custom";
            _prefs.FsTimerCustomX = coords.X;
            _prefs.FsTimerCustomY = coords.Y;
            _database.SaveUraniumPreferences(_prefs);
            UpdateSettingsVisuals();
        };
        FloatingTimerOverlay.GhostModeToggled += (_, ghost) =>
        {
            _prefs.FsTimerGhost = ghost;
            _database.SaveUraniumPreferences(_prefs);
            UpdateTimerUi();
            UpdateSettingsVisuals();
        };
        FloatingTimerOverlay.CompactModeToggled += (_, compact) =>
        {
            _prefs.FsTimerCompact = compact;
            _database.SaveUraniumPreferences(_prefs);
            UpdateTimerUi();
            PositionFloatingTimer();
            UpdateSettingsVisuals();
        };
        FloatingTimerOverlay.DismissRequested += (_, _) => SetFloatingTimerVisible(false);
    }

    private void OnToggleTimerPopoverClick(object sender, RoutedEventArgs e)
    {
        RamPopoverOverlay.Visibility = Visibility.Collapsed;
        TimerPopoverOverlay.Visibility = TimerPopoverOverlay.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdateTimerUi();
    }

    private void OnTimerPopoverBackdropTapped(object sender, TappedRoutedEventArgs e) => TimerPopoverOverlay.Visibility = Visibility.Collapsed;
    private void OnTimerQuickToggleClick(object sender, RoutedEventArgs e) => _studyTimer.ToggleRunning();
    private void OnTimerResetClick(object sender, RoutedEventArgs e) => _studyTimer.Reset();
    private void OnTimerModePomodoroClick(object sender, RoutedEventArgs e) => _studyTimer.SetMode(StudyTimerMode.Pomodoro);
    private void OnTimerModeTestClick(object sender, RoutedEventArgs e) => _studyTimer.SetMode(StudyTimerMode.MockTest);
    private void OnPomodoroSwitchPhaseClick(object sender, RoutedEventArgs e) => _studyTimer.SwitchPomodoroPhase();
    private void OnSolveQuestionClick(object sender, RoutedEventArgs e) => _studyTimer.MarkQuestionSolved();

    private void OnFlagQuestionClick(object sender, RoutedEventArgs e)
    {
        if (_studyTimer.FlagCurrentQuestion())
        {
            StatusText.Text = $"🚩 Flagged question #{Math.Min(_studyTimer.TotalQuestions, _studyTimer.SolvedQuestions + 1)} for review";
        }
    }

    private void OnPomodoroPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            var parts = tag.Split(',');
            if (parts.Length == 2 && int.TryParse(parts[0], out int f) && int.TryParse(parts[1], out int b))
            {
                _studyTimer.SetPomodoroPreset(f, b);
                StatusText.Text = $"🍅 Pomodoro set to {f}m focus / {b}m break";
            }
        }
    }

    private void OnTestPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            var parts = tag.Split(',');
            if (parts.Length == 2 && int.TryParse(parts[0], out int m) && int.TryParse(parts[1], out int q))
            {
                InputTestMinutes.Text = m.ToString();
                InputTestQuestions.Text = q.ToString();
                _studyTimer.ConfigureMockTest(m, q);
                StatusText.Text = $"⏱️ Mock Test configured: {m} min • {q} Qs";
            }
        }
    }

    private void OnApplyCustomTestClick(object sender, RoutedEventArgs e)
    {
        int mins = int.TryParse(InputTestMinutes.Text, out int m) ? Math.Clamp(m, 1, 360) : 30;
        int qs = int.TryParse(InputTestQuestions.Text, out int q) ? Math.Clamp(q, 1, 500) : 30;
        _studyTimer.ConfigureMockTest(mins, qs);
        StatusText.Text = $"⏱️ Custom Mock Test: {mins} min • {qs} Qs";
    }

    private void OnPopoutFloatTimerClick(object sender, RoutedEventArgs e)
    {
        TimerPopoverOverlay.Visibility = Visibility.Collapsed;
        SetFloatingTimerVisible(!_isFloatingTimerVisible);
    }

    private void OnFinishTestClick(object sender, RoutedEventArgs e)
    {
        _studyTimer.Pause();
        TimerPopoverOverlay.Visibility = Visibility.Collapsed;
        var report = _studyTimer.GetTestReport();

        SummaryAttemptedText.Text = $"{report.AttemptedQuestions} / {report.TotalQuestions} ({report.CompletionPercent:0.0}%)";
        SummaryTimeUsedText.Text = StudyTimerService.FormatSeconds(report.TimeUsedSeconds);
        SummaryPaceText.Text = report.AverageSecondsPerQuestion is { } p ? $"{p:0.0} s/Q" : "-- s/Q";
        SummaryFlaggedText.Text = report.FlaggedQuestions.Count > 0
            ? string.Join(", ", report.FlaggedQuestions.Select(q => $"Q{q}"))
            : "None";

        TestSummaryOverlay.Visibility = Visibility.Visible;
    }

    private void OnCloseTestSummaryClick(object sender, RoutedEventArgs e) => TestSummaryOverlay.Visibility = Visibility.Collapsed;
    private void OnTestSummaryBackdropTapped(object sender, TappedRoutedEventArgs e) => TestSummaryOverlay.Visibility = Visibility.Collapsed;

    private void OnRestartTestFromSummaryClick(object sender, RoutedEventArgs e)
    {
        TestSummaryOverlay.Visibility = Visibility.Collapsed;
        _studyTimer.Reset();
        _studyTimer.ToggleRunning();
    }

    private void SetFloatingTimerVisible(bool visible)
    {
        _isFloatingTimerVisible = visible;
        FloatingTimerOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        RestoreTimerPillBtn.Visibility = _isZenMode && !visible ? Visibility.Visible : Visibility.Collapsed;

        if (visible)
        {
            UpdateTimerUi();
            PositionFloatingTimer();
        }
    }

    private void PositionFloatingTimer()
    {
        double w = FloatingTimerCanvas.ActualWidth > 0 ? FloatingTimerCanvas.ActualWidth : RootGrid.ActualWidth;
        double h = FloatingTimerCanvas.ActualHeight > 0 ? FloatingTimerCanvas.ActualHeight : RootGrid.ActualHeight;
        FloatingTimerOverlay.ApplyPosition(_prefs.FsTimerPosition, _prefs.FsTimerCustomX, _prefs.FsTimerCustomY, w, h);
    }

    private void OnFocusTopZonePointerEntered(object sender, PointerRoutedEventArgs e) => FocusTopHoverBar.Opacity = 1.0;
    private void OnFocusTopZonePointerExited(object sender, PointerRoutedEventArgs e) => FocusTopHoverBar.Opacity = 0.16;
    private void OnFocusToggleTimerClick(object sender, RoutedEventArgs e) => SetFloatingTimerVisible(!_isFloatingTimerVisible);
    private void OnRestoreFloatingTimerClick(object sender, RoutedEventArgs e) => SetFloatingTimerVisible(true);

    private void UpdateTimerUi()
    {
        bool isPomo = _studyTimer.Mode == StudyTimerMode.Pomodoro;
        string clock = _studyTimer.FormattedClock;
        string icon = isPomo ? (_studyTimer.Phase == StudyTimerPhase.Break ? "☕" : "🍅") : "⏱️";
        string phase = isPomo ? (_studyTimer.Phase == StudyTimerPhase.Break ? "BREAK" : "FOCUS") : "EXAM";

        TimerPillIcon.Text = icon;
        TimerPillClock.Text = clock;
        TimerPillBadge.Text = phase;
        BtnTimerQuickToggle.Content = _studyTimer.IsRunning ? "⏸" : "▶";

        HomeTimerClockText.Text = clock;
        HomeTimerPhaseText.Text = $"{icon} {phase}";
        HomeTimerQuickBtn.Content = _studyTimer.IsRunning ? "⏸ Pause" : "▶ Start";

        HudClockMain.Text = clock;
        HudPhaseLabel.Text = phase;
        TimerProgressRing.Value = _studyTimer.ProgressFraction * 100.0;
        PomoCompletedText.Text = $"{_studyTimer.CompletedPomodoros} 🍅";

        TimerModePomoBtn.Background = isPomo ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        TimerModeTestBtn.Background = !isPomo ? Theme.AccentSoftBrush : new SolidColorBrush(Colors.Transparent);
        PomodoroPresetPanel.Visibility = isPomo ? Visibility.Visible : Visibility.Collapsed;
        MockTestPresetPanel.Visibility = !isPomo ? Visibility.Visible : Visibility.Collapsed;
        TestPaceBox.Visibility = !isPomo ? Visibility.Visible : Visibility.Collapsed;
        BtnFinishTest.Visibility = !isPomo ? Visibility.Visible : Visibility.Collapsed;

        BtnTimerStartPause.Content = _studyTimer.IsRunning ? "⏸ Pause" : "▶ Start Session";

        if (!isPomo)
        {
            TestSolvedLabel.Text = $"Solved: {_studyTimer.SolvedQuestions} / {_studyTimer.TotalQuestions}";
            TestAvgPaceLabel.Text = _studyTimer.AverageSecondsPerQuestion is { } pace
                ? $"Pace: {pace:0.0} s/Q"
                : "Pace: -- s/Q";
            TestFlaggedLabel.Text = $"🚩 {_studyTimer.FlaggedQuestions.Count}";
        }

        // Urgency ring color
        var urgency = _studyTimer.Urgency;
        TimerProgressRing.Foreground = urgency switch
        {
            TimerUrgencyLevel.Critical => new SolidColorBrush(Color.FromArgb(0xFF, 0xEF, 0x44, 0x44)),
            TimerUrgencyLevel.Warning => new SolidColorBrush(Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B)),
            _ => Theme.AccentBrush
        };

        if (_isFloatingTimerVisible)
        {
            FloatingTimerOverlay.UpdateDisplay(_studyTimer, _prefs.FsTimerCompact, _prefs.FsTimerGhost);
        }
    }

    // =========================================================================
    // Quick Switcher Modal (Ctrl+K / Ctrl+Shift+A)
    // =========================================================================

    private void OnOpenQuickSwitcherClick(object sender, RoutedEventArgs e) => OpenTabSwitcher();

    private void OpenTabSwitcher()
    {
        TabSwitcherOverlay.Visibility = Visibility.Visible;
        TabSwitcherQueryBox.Text = string.Empty;
        FilterQuickSwitcher(string.Empty);
        TabSwitcherQueryBox.Focus(FocusState.Programmatic);
    }

    private void FilterQuickSwitcher(string query)
    {
        QuickSwitcherResults.Clear();
        var q = query?.Trim() ?? string.Empty;

        foreach (var tab in Tabs)
        {
            if (string.IsNullOrEmpty(q) || tab.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || tab.FilePath.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                QuickSwitcherResults.Add(new QuickSwitcherItem
                {
                    Kind = tab.IsSleeping ? "💤 TAB" : "TAB",
                    Title = tab.Title,
                    Subtitle = tab.SwitcherSubtitle,
                    Badge = $"P.{tab.CurrentPageIndex + 1}/{Math.Max(1, tab.TotalPages)}",
                    TabId = tab.Id,
                    FilePath = tab.FilePath
                });
            }
        }

        foreach (var folder in ChapterFolders)
        {
            if (string.IsNullOrEmpty(q) || folder.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                QuickSwitcherResults.Add(new QuickSwitcherItem
                {
                    Kind = "FOLDER",
                    Title = $"{folder.Icon} {folder.Name}",
                    Subtitle = folder.SummaryLabel,
                    Badge = "Open All",
                    FolderId = folder.Id
                });
            }
        }

        foreach (var rec in RecentPdfs)
        {
            if (Tabs.Any(t => string.Equals(t.FilePath, rec.FilePath, StringComparison.OrdinalIgnoreCase))) continue;
            if (string.IsNullOrEmpty(q) || rec.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) || rec.DirectoryDisplay.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                QuickSwitcherResults.Add(new QuickSwitcherItem
                {
                    Kind = "RECENT",
                    Title = rec.FileName,
                    Subtitle = rec.DirectoryDisplay,
                    Badge = rec.ResumeBadge,
                    FilePath = rec.FilePath
                });
            }
        }

        if (QuickSwitcherResults.Count > 0)
        {
            TabSwitcherList.SelectedIndex = 0;
        }
    }

    private void OnTabSwitcherQueryChanged(object sender, TextChangedEventArgs e) => FilterQuickSwitcher(TabSwitcherQueryBox.Text);

    private void OnTabSwitcherKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            TabSwitcherOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Down && QuickSwitcherResults.Count > 0)
        {
            TabSwitcherList.SelectedIndex = Math.Min(QuickSwitcherResults.Count - 1, Math.Max(0, TabSwitcherList.SelectedIndex + 1));
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Up && QuickSwitcherResults.Count > 0)
        {
            TabSwitcherList.SelectedIndex = Math.Max(0, TabSwitcherList.SelectedIndex - 1);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter && TabSwitcherList.SelectedItem is QuickSwitcherItem selected)
        {
            TabSwitcherOverlay.Visibility = Visibility.Collapsed;
            _ = ExecuteQuickSwitcherItemAsync(selected);
            e.Handled = true;
        }
    }

    private void OnTabSwitcherItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is QuickSwitcherItem selected)
        {
            TabSwitcherOverlay.Visibility = Visibility.Collapsed;
            _ = ExecuteQuickSwitcherItemAsync(selected);
        }
    }

    private async Task ExecuteQuickSwitcherItemAsync(QuickSwitcherItem item)
    {
        if (item.TabId is { } tabId)
        {
            var tab = Tabs.FirstOrDefault(t => t.Id == tabId);
            if (tab is not null)
            {
                await ActivateTabAsync(tab, _activePane);
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(item.FolderId))
        {
            await OpenChapterFolderAsync(item.FolderId);
            return;
        }

        if (!string.IsNullOrWhiteSpace(item.FilePath) && File.Exists(item.FilePath))
        {
            await OpenPdfFilesAsync(new[] { item.FilePath });
        }
    }

    private void OnTabSwitcherBackdropTapped(object sender, TappedRoutedEventArgs e) => TabSwitcherOverlay.Visibility = Visibility.Collapsed;
    private void OnModalCardTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    // =========================================================================
    // 5-Tab Settings Modal, Live Blur/Opacity, & Default .pdf Opener
    // =========================================================================

    private void ApplyThemeAndBackdrop()
    {
        Theme.Apply(this, RootGrid, _prefs);
        FloatingTimerOverlay.BindTheme(Theme);
        PrimaryPdfPane.UpdateOverlayTheme();
        SecondaryPdfPane.UpdateOverlayTheme();
        WindowBlueEdgeFrame.Opacity = _prefs.PopupGlowEnabled ? 0.72 : 0.0;
        foreach (var tab in Tabs)
        {
            tab.RefreshThemeBindings();
        }
        UpdateSettingsVisuals();
        UpdateEditToolbarVisuals();
        UpdateSidebarTabVisuals();
        UpdateEyeCareButtonVisuals();
        SyncToolbarFromActivePane();
    }

    private void OnToggleSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsOverlay.Visibility = SettingsOverlay.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            UpdateSettingsVisuals();
            UpdatePdfIndexStatsLabel();
            UpdateDefaultPdfStatusUi();
            UpdateMemoryTelemetry(_ramGovernor.GetMemoryStats());
        }
    }

    private void OnCloseSettingsClick(object sender, RoutedEventArgs e) => SettingsOverlay.Visibility = Visibility.Collapsed;
    private void OnSettingsBackdropTapped(object sender, TappedRoutedEventArgs e) => SettingsOverlay.Visibility = Visibility.Collapsed;

    private void OnSettingsNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tab)
        {
            SwitchSettingsTab(tab);
        }
    }

    private void OnViewShortcutsFromFooterClick(object sender, RoutedEventArgs e)
    {
        SwitchSettingsTab("shortcuts");
    }

    private void SwitchSettingsTab(string tab)
    {
        _activeSettingsTab = tab;
        SettingsPanelAppearance.Visibility = tab == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelFsTimer.Visibility = tab == "fs-timer" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelDefaultApp.Visibility = tab == "default-app" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelRamEngine.Visibility = tab == "ram-engine" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanelShortcuts.Visibility = tab == "shortcuts" ? Visibility.Visible : Visibility.Collapsed;
        SettingsTabTitleText.Text = tab switch
        {
            "fs-timer" => "Study & Full-Screen Timer HUD",
            "default-app" => "Default PDF Opener",
            "ram-engine" => "RAM & Cache",
            "shortcuts" => "Shortcuts & Gestures",
            _ => "General & Appearance"
        };
        UpdateSettingsVisuals();
    }

    private void OnThemeIdSelected(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string themeId)
        {
            _prefs.ThemeId = themeId;
            _settings.Theme = ThemeState.MapThemeIdToAppTheme(themeId);
            ApplyThemeAndBackdrop();
            _database.SaveUraniumPreferences(_prefs);
            _database.SaveSettings(_settings);
            IpcBridgeService.NotifyThemeChanged(_settings.Theme, _settings.Backdrop, fromHydrogen: false);
        }
    }

    private void OnAccentSelected(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string accentId)
        {
            _prefs.AccentId = accentId;
            ApplyThemeAndBackdrop();
            _database.SaveUraniumPreferences(_prefs);
        }
    }

    private void OnBackdropMaterialChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (BackdropMaterialCombo.SelectedItem is ComboBoxItem item && item.Tag is string mat)
        {
            _prefs.BackdropMaterial = mat;
            _settings.Backdrop = ThemeState.MapMaterialToBackdrop(mat);
            ApplyThemeAndBackdrop();
            _database.SaveUraniumPreferences(_prefs);
            _database.SaveSettings(_settings);
            IpcBridgeService.NotifyThemeChanged(_settings.Theme, _settings.Backdrop, fromHydrogen: false);
        }
    }

    private void OnPopupBlurChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _prefs.PopupBlurRadius = (int)Math.Round(e.NewValue);
        SettingsBlurValText.Text = $"{_prefs.PopupBlurRadius}px";
        Theme.Apply(this, RootGrid, _prefs);
        _database.SaveUraniumPreferences(_prefs);
    }

    private void OnGlassOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _prefs.GlassOpacity = (int)Math.Round(e.NewValue);
        SettingsOpacityValText.Text = $"{_prefs.GlassOpacity}%";
        Theme.Apply(this, RootGrid, _prefs);
        _database.SaveUraniumPreferences(_prefs);
    }

    private void OnPopupGlowToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _prefs.PopupGlowEnabled = PopupGlowToggle.IsOn;
        Theme.Apply(this, RootGrid, _prefs);
        _database.SaveUraniumPreferences(_prefs);
    }

    private void OnFsTimerSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _prefs.FsTimerAutoShow = OptFsTimerAutoShow.IsOn;
        _prefs.FsTimerGhost = OptFsTimerGhost.IsOn;
        _database.SaveUraniumPreferences(_prefs);
        UpdateTimerUi();
    }

    private void OnFsTimerPosChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (OptFsTimerPos.SelectedItem is ComboBoxItem item && item.Tag is string pos)
        {
            _prefs.FsTimerPosition = pos;
            _database.SaveUraniumPreferences(_prefs);
            if (_isFloatingTimerVisible) PositionFloatingTimer();
        }
    }

    private void OnFsTimerStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (OptFsTimerStyle.SelectedItem is ComboBoxItem item && item.Tag is string style)
        {
            _prefs.FsTimerCompact = style == "compact";
            _database.SaveUraniumPreferences(_prefs);
            UpdateTimerUi();
            if (_isFloatingTimerVisible) PositionFloatingTimer();
        }
    }

    private void OnRegisterDefaultPdfClick(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = _fileAssociation.Register();
        UpdateDefaultPdfStatusUi();
        if (ok)
        {
            _fileAssociation.OpenWindowsDefaultApps();
        }
        StatusText.Text = msg;
    }

    private void OnUnregisterDefaultPdfClick(object sender, RoutedEventArgs e)
    {
        var (_, msg) = _fileAssociation.Unregister();
        UpdateDefaultPdfStatusUi();
        StatusText.Text = msg;
    }

    private void UpdateDefaultPdfStatusUi()
    {
        bool reg = _fileAssociation.IsRegistered();
        bool winDefault = _fileAssociation.IsWindowsDefaultPdfHandler();
        string exe = _fileAssociation.ResolveExecutablePath();

        if (winDefault)
        {
            DefaultPdfStatusBadge.Text = "✓ Default .pdf App";
            HomeDefaultPdfStatusText.Text = "✓ Default .pdf App";
            StatusDefaultAssocBadge.Text = "● Default .pdf Opener";
            StatusDefaultAssocBadge.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x34, 0xD3, 0x99));
        }
        else if (reg)
        {
            DefaultPdfStatusBadge.Text = "✓ HKCU Registered";
            HomeDefaultPdfStatusText.Text = "✓ ProgID Registered";
            StatusDefaultAssocBadge.Text = "● .pdf ProgID Ready";
            StatusDefaultAssocBadge.Foreground = Theme.AccentBrush;
        }
        else
        {
            DefaultPdfStatusBadge.Text = "Not Registered";
            HomeDefaultPdfStatusText.Text = "Not Set as Default";
            StatusDefaultAssocBadge.Text = "○ Default .pdf Unset";
            StatusDefaultAssocBadge.Foreground = Theme.MutedText;
        }

        DefaultPdfRegDetails.Text =
            $"HKCU\\Software\\Classes\\.pdf\\OpenWithProgids → {PdfFileAssociationService.ProgId}\n" +
            $"Command: \"{exe}\" \"%1\" --resume-state\n" +
            $"Windows Default Apps Status: {(winDefault ? "Active Default Handler" : reg ? "Registered (Select in Windows Default Apps)" : "Not Registered")}";
    }

    private void OnAutoHibernateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        if (OptAutoHibernate.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int secs))
        {
            _prefs.AutoHibernateSeconds = secs;
            _database.SaveUraniumPreferences(_prefs);
            StatusText.Text = secs > 0
                ? $"Auto-hibernation set to {secs}s"
                : "Auto-hibernation set to Manual Only";
        }
    }

    private void OnTileThresholdChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        int val = (int)Math.Round(e.NewValue / 25.0) * 25;
        _prefs.TileRenderThreshold = Math.Clamp(val, 125, 200);
        OptTileThresholdText.Text = $"{_prefs.TileRenderThreshold}%";
        PrimaryPdfPane.SetTileRenderThreshold(_prefs.TileRenderThreshold);
        SecondaryPdfPane.SetTileRenderThreshold(_prefs.TileRenderThreshold);
        _database.SaveUraniumPreferences(_prefs);
        SyncToolbarFromActivePane();
    }

    private void OnDefaultZoomDecClick(object sender, RoutedEventArgs e)
    {
        _settings.DefaultPdfZoom = Math.Clamp(_settings.DefaultPdfZoom - 10, AppSettings.MinPdfZoomPercent, 200);
        UpdateSettingsVisuals();
        _database.SaveSettings(_settings);
    }

    private void OnDefaultZoomIncClick(object sender, RoutedEventArgs e)
    {
        _settings.DefaultPdfZoom = Math.Clamp(_settings.DefaultPdfZoom + 10, AppSettings.MinPdfZoomPercent, 200);
        UpdateSettingsVisuals();
        _database.SaveSettings(_settings);
    }

    private void OnClearDbStateClick(object sender, RoutedEventArgs e)
    {
        _database.ClearPdfReadingStates();
        RefreshRecentPdfs();
        RefreshChapterFolders();
        StatusText.Text = "Cleared saved reading positions in hydrogen.db";
    }

    private void UpdateSettingsVisuals()
    {
        _suppressUiEvents = true;
        try
        {
            void HighlightNav(Button btn, string tag)
            {
                bool active = _activeSettingsTab == tag;
                btn.Background = active ? Theme.AccentBrush : new SolidColorBrush(Colors.Transparent);
                btn.Foreground = active ? Theme.AccentTextOnBrush : Theme.SecondaryText;
                btn.BorderBrush = active ? Theme.AccentBorderBrush : new SolidColorBrush(Colors.Transparent);
                btn.BorderThickness = new Thickness(1);
            }

            HighlightNav(SetNavAppearance, "appearance");
            HighlightNav(SetNavFsTimer, "fs-timer");
            HighlightNav(SetNavDefaultApp, "default-app");
            HighlightNav(SetNavRam, "ram-engine");
            HighlightNav(SetNavShortcuts, "shortcuts");

            foreach (var btn in new[] { ThemeBtnMicaDark, ThemeBtnMicaLight, ThemeBtnPureOled, ThemeBtnWarmPaper, ThemeBtnEmeraldStudy, ThemeBtnDeepCosmos })
            {
                bool active = string.Equals(btn.Tag?.ToString(), _prefs.ThemeId, StringComparison.OrdinalIgnoreCase);
                btn.BorderBrush = active ? Theme.AccentBrush : Theme.BorderBrush;
                btn.BorderThickness = new Thickness(active ? 2 : 1);
                btn.Background = active ? Theme.CardHoverBackground : Theme.CardBackground;
            }

            foreach (var btn in new[] { AccentBtnCyan, AccentBtnGreen, AccentBtnViolet, AccentBtnAmber, AccentBtnRose })
            {
                bool active = string.Equals(btn.Tag?.ToString(), _prefs.AccentId, StringComparison.OrdinalIgnoreCase);
                btn.BorderBrush = active ? Theme.AccentBrush : Theme.BorderBrush;
                btn.BorderThickness = new Thickness(active ? 2 : 1);
                btn.Background = active ? Theme.AccentSoftBrush : Theme.CardBackground;
            }

            SelectComboByTag(BackdropMaterialCombo, _prefs.BackdropMaterial);
            PopupBlurSlider.Maximum = 40;
            PopupBlurSlider.Minimum = 0;
            PopupBlurSlider.Value = Math.Clamp(_prefs.PopupBlurRadius, 0, 40);
            SettingsBlurValText.Text = $"{_prefs.PopupBlurRadius}px";
            GlassOpacitySlider.Maximum = 98;
            GlassOpacitySlider.Minimum = 55;
            GlassOpacitySlider.Value = Math.Clamp(_prefs.GlassOpacity, 55, 98);
            SettingsOpacityValText.Text = $"{_prefs.GlassOpacity}%";
            PopupGlowToggle.IsOn = _prefs.PopupGlowEnabled;

            OptFsTimerAutoShow.IsOn = _prefs.FsTimerAutoShow;
            OptFsTimerGhost.IsOn = _prefs.FsTimerGhost;
            SelectComboByTag(OptFsTimerPos, _prefs.FsTimerPosition);
            SelectComboByTag(OptFsTimerStyle, _prefs.FsTimerCompact ? "compact" : "full");

            SelectComboByTag(OptAutoHibernate, _prefs.AutoHibernateSeconds.ToString());
            OptTileThresholdSlider.Maximum = 200;
            OptTileThresholdSlider.Minimum = 125;
            OptTileThresholdSlider.Value = Math.Clamp(_prefs.TileRenderThreshold, 125, 200);
            OptTileThresholdText.Text = $"{_prefs.TileRenderThreshold}%";
            DefaultZoomLabel.Text = $"{_settings.DefaultPdfZoom}%";
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0 && combo.SelectedIndex < 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    // =========================================================================
    // Offline PDF Content Search (SQLite FTS5)
    // =========================================================================

    private void UpdatePdfIndexStatsLabel()
    {
        var (files, pages) = _database.GetPdfContentIndexStats();
        PdfIndexStatsText.Text = $"Indexed: {files} PDF(s), {pages} page(s)";
        HomeStatIndexedText.Text = $"{pages} Indexed Page(s)";
    }

    private async void OnIndexStudyVaultClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_database.DefaultStudyVaultRoot);
            int queued = await _pdfIndex.EnqueueFolderAsync(_database.DefaultStudyVaultRoot, recursive: true);
            LibrarySearchModalStatus.Text = queued > 0
                ? $"Indexing {queued} PDF(s) in Study Vault..."
                : "Study Vault folder has no PDFs yet.";
            StatusText.Text = LibrarySearchModalStatus.Text;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Indexing failed: {ex.Message}";
        }
    }

    private void OnOpenLibrarySearchClick(object sender, RoutedEventArgs e) => OpenLibrarySearchModal();

    private void OpenLibrarySearchModal()
    {
        LibrarySearchOverlay.Visibility = Visibility.Visible;
        var (files, pages) = _database.GetPdfContentIndexStats();
        LibrarySearchModalStatus.Text = $"Indexed: {files} PDF(s), {pages} pages • Click any match to jump directly to its page.";
        LibrarySearchQueryBox.Focus(FocusState.Programmatic);
        LibrarySearchQueryBox.SelectAll();
    }

    private void OnCloseLibrarySearchClick(object sender, RoutedEventArgs e) => LibrarySearchOverlay.Visibility = Visibility.Collapsed;
    private void OnLibrarySearchBackdropTapped(object sender, TappedRoutedEventArgs e) => LibrarySearchOverlay.Visibility = Visibility.Collapsed;

    private void OnStartLibrarySearchTextChanged(object sender, TextChangedEventArgs e)
    {
        string q = StartLibrarySearchBox.Text?.Trim() ?? string.Empty;
        StartLibraryResultsList.Visibility = string.IsNullOrEmpty(q) ? Visibility.Collapsed : Visibility.Visible;
        RunLibrarySearch(q);
    }

    private void OnLibrarySearchModalTextChanged(object sender, TextChangedEventArgs e)
    {
        RunLibrarySearch(LibrarySearchQueryBox.Text?.Trim() ?? string.Empty);
    }

    private void OnLibrarySearchModalKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            LibrarySearchOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter && LibrarySearchResults.Count > 0)
        {
            var first = LibrarySearchResults[0];
            LibrarySearchOverlay.Visibility = Visibility.Collapsed;
            _ = OpenPdfFilesAsync(new[] { first.FilePath }, first.PageIndex, LibrarySearchQueryBox.Text?.Trim());
            e.Handled = true;
        }
    }

    private long _organizerThumbGen;
    private bool _organizerBusy;

    private void RunLibrarySearch(string query)
    {
        _librarySearchDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _librarySearchDebounceCts = cts;
        var token = cts.Token;

        if (string.IsNullOrWhiteSpace(query))
        {
            cts.Dispose();
            _librarySearchDebounceCts = null;
            LibrarySearchResults.Clear();
            var (files, pages) = _database.GetPdfContentIndexStats();
            LibrarySearchModalStatus.Text = $"Indexed: {files} PDF(s), {pages} pages.";
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150, token).ConfigureAwait(false);
                var hits = _database.QueryPdfContentIndex(query, 50);
                if (token.IsCancellationRequested) return;

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(_librarySearchDebounceCts, cts)) return;
                    LibrarySearchResults.Clear();
                    foreach (var h in hits) LibrarySearchResults.Add(h);
                    LibrarySearchModalStatus.Text = $"{LibrarySearchResults.Count} page match(es) for \"{query}\"";
                });
            }
            catch (OperationCanceledException)
            {
                // Debounced
            }
            finally
            {
                cts.Dispose();
            }
        });
    }

    private async void OnLibrarySearchResultClick(object sender, ItemClickEventArgs e)
    {
        try
        {
            if (e.ClickedItem is PdfContentSearchResult hit)
            {
                LibrarySearchOverlay.Visibility = Visibility.Collapsed;
                string? q = !string.IsNullOrWhiteSpace(LibrarySearchQueryBox.Text)
                    ? LibrarySearchQueryBox.Text.Trim()
                    : StartLibrarySearchBox.Text?.Trim();
                await OpenPdfFilesAsync(new[] { hit.FilePath }, hit.PageIndex, q);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open search result: {ex.Message}";
        }
    }

    // =========================================================================
    // Phase 4: Page Organizer Modal
    // =========================================================================

    private void OnOpenPageOrganizerClick(object sender, RoutedEventArgs e)
    {
        if (_activePane.Session is not { DocumentHandle: not 0 } session) return;

        Interlocked.Increment(ref _organizerThumbGen);
        OrganizerItems.Clear();
        for (int i = 0; i < session.TotalPages; i++)
        {
            OrganizerItems.Add(new PageOrganizerItem
            {
                OriginalPageIndex = i,
                DisplayOrder = i,
                IsSelected = i == session.CurrentPageIndex,
                Theme = Theme
            });
        }

        ExtractRangeBox.Text = string.Empty;
        PageOrganizerOverlay.Visibility = Visibility.Visible;
    }

    private void OnOrganizerBackdropTapped(object sender, TappedRoutedEventArgs e) => PageOrganizerOverlay.Visibility = Visibility.Collapsed;
    private void OnCloseOrganizerClick(object sender, RoutedEventArgs e) => PageOrganizerOverlay.Visibility = Visibility.Collapsed;

    private void OnOrganizerPageTileClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PageOrganizerItem item)
        {
            item.IsSelected = !(item.IsSelected == true);
        }
    }

    private void OnOrganizerContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not FrameworkElement root) return;
        var img = root.FindName("OrgThumbImage") as Image;
        var icon = root.FindName("OrgPlaceholder") as FontIcon;
        if (img is null || icon is null) return;

        if (args.InRecycleQueue)
        {
            img.Tag = null;
            img.Source = null;
            img.Visibility = Visibility.Collapsed;
            icon.Visibility = Visibility.Visible;
            return;
        }

        if (args.Item is PageOrganizerItem && args.Phase == 0)
        {
            img.Tag = null;
            img.Source = null;
            img.Visibility = Visibility.Collapsed;
            icon.Visibility = Visibility.Visible;
            args.RegisterUpdateCallback(OnOrganizerContainerContentChanging);
        }
        else if (args.Phase >= 1 && args.Item is PageOrganizerItem pageItem && _activePane.Session is { DocumentHandle: not 0 } session)
        {
            long gen = Interlocked.Read(ref _organizerThumbGen);
            string tag = $"{gen}:{session.DocumentHandle}:{pageItem.OriginalPageIndex}";
            img.Tag = tag;
            _ = LoadOrganizerThumbAsync(gen, tag, session, session.FilePath, session.DocumentHandle, pageItem.OriginalPageIndex, img, icon);
        }
    }

    private async Task LoadOrganizerThumbAsync(long gen, string expectedTag, PdfTabSession session, string filePath, IntPtr docHandle, int pageIndex, Image img, FontIcon icon)
    {
        try
        {
            using var rendered = await _pdfium.RenderSidebarThumbnailAsync(filePath, docHandle, pageIndex, 110, _settings.ReadingMode);
            if (rendered is null) return;

            if (Interlocked.Read(ref _organizerThumbGen) != gen ||
                !ReferenceEquals(_activePane.Session, session) ||
                session.DocumentHandle != docHandle ||
                !string.Equals(img.Tag as string, expectedTag, StringComparison.Ordinal))
            {
                return;
            }

            var wb = new WriteableBitmap(rendered.Width, rendered.Height);
            using (var s = wb.PixelBuffer.AsStream())
            {
                s.Write(rendered.Pixels);
            }
            wb.Invalidate();

            if (!string.Equals(img.Tag as string, expectedTag, StringComparison.Ordinal))
            {
                return;
            }

            img.Source = wb;
            img.Visibility = Visibility.Visible;
            icon.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // Ignore
        }
    }

    private void OnOrganizerMoveUpClick(object sender, RoutedEventArgs e)
    {
        for (int i = 1; i < OrganizerItems.Count; i++)
        {
            if (OrganizerItems[i].IsSelected == true && OrganizerItems[i - 1].IsSelected != true)
            {
                OrganizerItems.Move(i, i - 1);
            }
        }
        RefreshOrganizerDisplayIndices();
    }

    private void OnOrganizerMoveDownClick(object sender, RoutedEventArgs e)
    {
        for (int i = OrganizerItems.Count - 2; i >= 0; i--)
        {
            if (OrganizerItems[i].IsSelected == true && OrganizerItems[i + 1].IsSelected != true)
            {
                OrganizerItems.Move(i, i + 1);
            }
        }
        RefreshOrganizerDisplayIndices();
    }

    private void RefreshOrganizerDisplayIndices()
    {
        for (int i = 0; i < OrganizerItems.Count; i++)
        {
            OrganizerItems[i].DisplayOrder = i;
        }
    }

    private async void OnOrganizerApplyReorderClick(object sender, RoutedEventArgs e)
    {
        if (_organizerBusy) return;
        if (_activePane.Session is not { DocumentHandle: not 0 } session) return;

<<<<<<< HEAD
        _organizerBusy = true;
        try
        {
            var newOrder = OrganizerItems.Select(x => x.OriginalPageIndex).ToList();
            var oldHandle = session.DocumentHandle;
            var (newHandle, count) = await _pdfium.ReorderPagesAsync(oldHandle, newOrder);
            if (newHandle == IntPtr.Zero || count <= 0)
            {
                if (newHandle != IntPtr.Zero) await _pdfium.CloseDocumentAsync(newHandle);
                StatusText.Text = "Reorder failed.";
                return;
            }

            bool boundPrimary = ReferenceEquals(PrimaryPdfPane.Session, session);
            bool boundSecondary = ReferenceEquals(SecondaryPdfPane.Session, session);
            if (boundPrimary) PrimaryPdfPane.ClearDocument();
            if (boundSecondary) SecondaryPdfPane.ClearDocument();

            session.DocumentHandle = IntPtr.Zero;
            await _pdfium.CloseDocumentAsync(oldHandle);

            session.DocumentHandle = newHandle;
            session.TotalPages = count;
            session.CurrentPageIndex = 0;
            session.ScrollOffsetY = 0;
            session.ScrollOffsetRatio = 0;
            session.IsDirty = true;
            session.UndoStack.Clear();
            session.RedoStack.Clear();
            _pdfium.ClearThumbnailCache();

            if (boundPrimary) await PrimaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (boundSecondary) await SecondaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (ReferenceEquals(_activePane.Session, session))
            {
                await RefreshSidebarForSessionAsync(session);
                SyncToolbarFromActivePane();
            }
            PageOrganizerOverlay.Visibility = Visibility.Collapsed;
            StatusText.Text = $"Reordered {count} pages (unsaved — Ctrl+S to save)";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Reorder failed: {ex.Message}";
        }
        finally
        {
            _organizerBusy = false;
        }
=======
        var newOrder = OrganizerItems.Select(x => x.OriginalPageIndex).ToList();
        if (newOrder.Count == session.TotalPages && Enumerable.Range(0, newOrder.Count).All(i => newOrder[i] == i))
        {
            PageOrganizerOverlay.Visibility = Visibility.Collapsed;
            StatusText.Text = "Page order unchanged.";
            return;
        }

        bool boundPrimary = ReferenceEquals(session, _primaryTab);
        bool boundSecondary = _isSplitView && ReferenceEquals(session, _secondaryTab);
        if (boundPrimary) PrimaryPdfPane.ClearDocument();
        if (boundSecondary) SecondaryPdfPane.ClearDocument();
        if (!boundPrimary && !boundSecondary) _activePane.ClearDocument();

        var oldHandle = session.DocumentHandle;
        var (newHandle, count) = await _pdfium.ReorderPagesAsync(oldHandle, newOrder);
        if (newHandle == IntPtr.Zero)
        {
            if (boundPrimary) await PrimaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (boundSecondary) await SecondaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (!boundPrimary && !boundSecondary) await _activePane.LoadSessionAsync(session, _settings.ReadingMode);
            StatusText.Text = "Reorder failed.";
            return;
        }

        if (newHandle != oldHandle)
        {
            await _pdfium.CloseDocumentAsync(oldHandle);
        }

        var oldToNewMap = DatabaseService.BuildReorderPageMap(newOrder);
        int oldTotal = session.TotalPages;
        session.DocumentHandle = newHandle;
        session.TotalPages = count;
        session.CurrentPageIndex = oldToNewMap.TryGetValue(session.CurrentPageIndex, out int mappedPage)
            ? mappedPage
            : 0;
        session.ScrollOffsetY = 0;
        session.ScrollOffsetRatio = 0;
        session.IsDirty = true;
        session.UndoStack.Clear();
        session.RedoStack.Clear();
        session.PendingBookmarks.ApplyPageMap(oldTotal, oldToNewMap);
        _pdfium.ClearThumbnailCache();

        if (boundPrimary) await PrimaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
        if (boundSecondary) await SecondaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
        if (!boundPrimary && !boundSecondary) await _activePane.LoadSessionAsync(session, _settings.ReadingMode);

        await RefreshSidebarForSessionAsync(session);
        SyncToolbarFromActivePane();
        PageOrganizerOverlay.Visibility = Visibility.Collapsed;
        StatusText.Text = $"Reordered {count} pages (unsaved — Ctrl+S to save)";
>>>>>>> origin/fixes
    }

    private async void OnOrganizerRotateCcwClick(object sender, RoutedEventArgs e)
    {
        try { await RotateOrganizerSelectedAsync(-1); }
        catch (Exception ex) { StatusText.Text = $"Rotate failed: {ex.Message}"; }
    }

    private async void OnOrganizerRotateCwClick(object sender, RoutedEventArgs e)
    {
        try { await RotateOrganizerSelectedAsync(+1); }
        catch (Exception ex) { StatusText.Text = $"Rotate failed: {ex.Message}"; }
    }

    private async Task RotateOrganizerSelectedAsync(int deltaQuarters)
    {
        if (_organizerBusy) return;
        if (_activePane.Session is not { DocumentHandle: not 0 } session) return;

        var selected = OrganizerItems.Where(x => x.IsSelected == true).ToList();
        if (selected.Count == 0) return;

        _organizerBusy = true;
        try
        {
            foreach (var item in selected)
            {
                var (w, h) = await _pdfium.RotatePageAsync(session.DocumentHandle, item.OriginalPageIndex, deltaQuarters);
                if (ReferenceEquals(PrimaryPdfPane.Session, session)) PrimaryPdfPane.RefreshPageSlotSize(item.OriginalPageIndex, w, h);
                if (ReferenceEquals(SecondaryPdfPane.Session, session)) SecondaryPdfPane.RefreshPageSlotSize(item.OriginalPageIndex, w, h);
            }

            session.IsDirty = true;
            _pdfium.ClearThumbnailCache();
            OnOpenPageOrganizerClick(this, new RoutedEventArgs());
            StatusText.Text = $"Rotated {selected.Count} page(s)";
        }
        finally
        {
            _organizerBusy = false;
        }
    }

    private async void OnOrganizerDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_organizerBusy) return;
        if (_activePane.Session is not { DocumentHandle: not 0 } session) return;

        int oldTotal = session.TotalPages;
        var selectedIndices = OrganizerItems
            .Where(x => x.IsSelected == true)
            .Select(x => x.OriginalPageIndex)
            .Where(i => i >= 0 && i < oldTotal)
            .Distinct()
            .ToList();
        if (selectedIndices.Count == 0) return;

        if (selectedIndices.Count >= oldTotal)
        {
            StatusText.Text = "Cannot delete all pages of a PDF.";
            return;
        }

<<<<<<< HEAD
        _organizerBusy = true;
        try
        {
            int remaining = await _pdfium.DeletePagesAsync(session.DocumentHandle, selectedIndices);
            if (remaining <= 0)
            {
                StatusText.Text = "Page deletion failed.";
                return;
            }

            session.TotalPages = remaining;
            session.CurrentPageIndex = Math.Clamp(session.CurrentPageIndex, 0, Math.Max(0, remaining - 1));
            session.IsDirty = true;
            session.UndoStack.Clear();
            session.RedoStack.Clear();
            _pdfium.ClearThumbnailCache();

            if (ReferenceEquals(PrimaryPdfPane.Session, session)) await PrimaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (ReferenceEquals(SecondaryPdfPane.Session, session)) await SecondaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (ReferenceEquals(_activePane.Session, session))
            {
                await RefreshSidebarForSessionAsync(session);
                SyncToolbarFromActivePane();
            }
            OnOpenPageOrganizerClick(this, new RoutedEventArgs());
            StatusText.Text = $"Deleted {selectedIndices.Count} page(s) — {remaining} remaining";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Delete pages failed: {ex.Message}";
        }
        finally
        {
            _organizerBusy = false;
        }
=======
        bool boundPrimary = ReferenceEquals(session, _primaryTab);
        bool boundSecondary = _isSplitView && ReferenceEquals(session, _secondaryTab);
        if (boundPrimary) PrimaryPdfPane.ClearDocument();
        if (boundSecondary) SecondaryPdfPane.ClearDocument();
        if (!boundPrimary && !boundSecondary) _activePane.ClearDocument();

        int remaining = await _pdfium.DeletePagesAsync(session.DocumentHandle, selectedIndices);
        if (remaining <= 0 || remaining >= oldTotal)
        {
            if (boundPrimary) await PrimaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (boundSecondary) await SecondaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (!boundPrimary && !boundSecondary) await _activePane.LoadSessionAsync(session, _settings.ReadingMode);
            StatusText.Text = "Delete failed — no pages removed.";
            return;
        }

        var oldToNewMap = DatabaseService.BuildDeletePageMap(oldTotal, selectedIndices);
        int newCurrentPage = oldToNewMap.TryGetValue(session.CurrentPageIndex, out int mappedCurrent)
            ? mappedCurrent
            : Math.Clamp(session.CurrentPageIndex - selectedIndices.Count(i => i < session.CurrentPageIndex), 0, Math.Max(0, remaining - 1));

        session.TotalPages = remaining;
        session.CurrentPageIndex = newCurrentPage;
        session.ScrollOffsetY = 0;
        session.ScrollOffsetRatio = 0;
        session.IsDirty = true;
        session.UndoStack.Clear();
        session.RedoStack.Clear();
        session.PendingBookmarks.ApplyPageMap(oldTotal, oldToNewMap);
        _pdfium.ClearThumbnailCache();

        if (boundPrimary) await PrimaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
        if (boundSecondary) await SecondaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
        if (!boundPrimary && !boundSecondary) await _activePane.LoadSessionAsync(session, _settings.ReadingMode);

        await RefreshSidebarForSessionAsync(session);
        SyncToolbarFromActivePane();
        OnOpenPageOrganizerClick(this, new RoutedEventArgs());
        StatusText.Text = $"Deleted {selectedIndices.Count} page(s) — {remaining} remaining";
>>>>>>> origin/fixes
    }

    private async void OnOrganizerMergePdfClick(object sender, RoutedEventArgs e)
    {
        if (_organizerBusy) return;
        if (_activePane.Session is not { DocumentHandle: not 0 } session) return;

<<<<<<< HEAD
        _organizerBusy = true;
=======
        bool boundPrimary = ReferenceEquals(session, _primaryTab);
        bool boundSecondary = _isSplitView && ReferenceEquals(session, _secondaryTab);
        bool clearedPanes = false;

>>>>>>> origin/fixes
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".pdf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            int oldTotal = session.TotalPages;
            int insertAt = Math.Clamp(
                OrganizerItems.LastOrDefault(x => x.IsSelected == true)?.OriginalPageIndex + 1 ?? oldTotal,
                0,
                oldTotal);

            if (boundPrimary) PrimaryPdfPane.ClearDocument();
            if (boundSecondary) SecondaryPdfPane.ClearDocument();
            if (!boundPrimary && !boundSecondary) _activePane.ClearDocument();
            clearedPanes = true;

            int newTotal = await _pdfium.MergeExternalPdfAsync(session.DocumentHandle, file.Path, insertAt);
<<<<<<< HEAD
            if (newTotal <= 0)
            {
                StatusText.Text = $"Merge failed: no pages added from {file.Name}";
                return;
=======
            if (newTotal > oldTotal)
            {
                var oldToNewMap = DatabaseService.BuildInsertPageMap(oldTotal, insertAt, newTotal - oldTotal);
                session.PendingBookmarks.ApplyPageMap(oldTotal, oldToNewMap);
                if (oldToNewMap.TryGetValue(session.CurrentPageIndex, out int mappedPage))
                {
                    session.CurrentPageIndex = mappedPage;
                }
                session.UndoStack.Clear();
                session.RedoStack.Clear();
>>>>>>> origin/fixes
            }

            session.TotalPages = newTotal;
            session.IsDirty = true;
            session.UndoStack.Clear();
            session.RedoStack.Clear();
            _pdfium.ClearThumbnailCache();

<<<<<<< HEAD
            if (ReferenceEquals(PrimaryPdfPane.Session, session)) await PrimaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (ReferenceEquals(SecondaryPdfPane.Session, session)) await SecondaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (ReferenceEquals(_activePane.Session, session))
            {
                await RefreshSidebarForSessionAsync(session);
                SyncToolbarFromActivePane();
            }
=======
            if (boundPrimary) await PrimaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (boundSecondary) await SecondaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
            if (!boundPrimary && !boundSecondary) await _activePane.LoadSessionAsync(session, _settings.ReadingMode);

            await RefreshSidebarForSessionAsync(session);
            SyncToolbarFromActivePane();
>>>>>>> origin/fixes
            OnOpenPageOrganizerClick(this, new RoutedEventArgs());
            StatusText.Text = $"Merged {file.Name} ({newTotal} pages total)";
        }
        catch (Exception ex)
        {
            if (clearedPanes)
            {
                if (boundPrimary) await PrimaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
                if (boundSecondary) await SecondaryPdfPane.LoadSessionAsync(session, _settings.ReadingMode);
                if (!boundPrimary && !boundSecondary) await _activePane.LoadSessionAsync(session, _settings.ReadingMode);
            }
            StatusText.Text = $"Merge failed: {ex.Message}";
        }
        finally
        {
            _organizerBusy = false;
        }
    }

    private async void OnOrganizerExtractClick(object sender, RoutedEventArgs e)
    {
        if (_organizerBusy) return;
        if (_activePane.Session is not { DocumentHandle: not 0 } session) return;

        _organizerBusy = true;
        try
        {
            string range = ExtractRangeBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(range))
            {
                var checkedPages = OrganizerItems
                    .Where(x => x.IsSelected == true)
                    .Select(x => (x.OriginalPageIndex + 1).ToString())
                    .ToList();
                range = string.Join(",", checkedPages);
            }

            if (string.IsNullOrEmpty(range))
            {
                StatusText.Text = "Enter a page range (e.g. 1-5, 8) or check pages first.";
                return;
            }

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"{session.Title}_extracted"
            };
            picker.FileTypeChoices.Add("PDF Document", new List<string> { ".pdf" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var destFile = await picker.PickSaveFileAsync();
            if (destFile is null) return;

            string destFull = Path.GetFullPath(destFile.Path);
            if (Tabs.Any(t => string.Equals(Path.GetFullPath(t.FilePath), destFull, StringComparison.OrdinalIgnoreCase)))
            {
                StatusText.Text = "Cannot extract over a currently open PDF tab. Choose a different file name.";
                return;
            }

            int extractedCount = await _pdfium.ExtractPagesToFileAsync(session.DocumentHandle, range, destFull);
            StatusText.Text = $"Extracted {extractedCount} page(s) to {destFile.Name}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Extract failed: {ex.Message}";
        }
        finally
        {
            _organizerBusy = false;
        }
    }
}
