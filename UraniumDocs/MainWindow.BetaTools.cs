using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using UraniumDocs.Models;
using UraniumDocs.Themes;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.UI;
using WinRT.Interop;

namespace UraniumDocs;

public sealed partial class MainWindow
{
    public ObservableCollection<BetaToolCardItem> FilteredBetaTools { get; } = new();
    public ObservableCollection<BetaToolFileEntry> BetaToolFiles { get; } = new();

    private readonly List<BetaToolCardItem> _allBetaTools = new();
    private string _activeBetaCategory = "All";
    private string _activeBetaToolId = "merge";
    private int _betaRotateQuarters = 1; // +1 = 90 CW, -1 = 90 CCW, +2 = 180
    private bool _betaSplitBurstMode;
    private string? _lastBetaResultFilePath;
    private string? _lastBetaResultFolderPath;
    private bool _betaToolBusy;

    private bool IsBetaPhase => !string.Equals(_prefs.UiPhase, "classic", StringComparison.OrdinalIgnoreCase);

    private void InitializeBetaCatalog()
    {
        if (_allBetaTools.Count > 0) return;

        _allBetaTools.AddRange(new[]
        {
            new BetaToolCardItem
            {
                Id = "merge",
                Title = "Merge PDF",
                Description = "Combine PDFs in the exact order you want with native offline PDFium.",
                Category = "Organize",
                Glyph = "\uE8F4",
                BadgeText = "POPULAR",
                IconBgColor = Color.FromArgb(0xFF, 0xE5, 0x32, 0x2D),
                IconTintSoftColor = Color.FromArgb(0x1C, 0xE5, 0x32, 0x2D),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "split",
                Title = "Split PDF",
                Description = "Separate one page range or burst every page into individual PDF files.",
                Category = "Organize",
                Glyph = "\uE8C6",
                IconBgColor = Color.FromArgb(0xFF, 0xF9, 0x73, 0x16),
                IconTintSoftColor = Color.FromArgb(0x1C, 0xF9, 0x73, 0x16),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "remove",
                Title = "Remove pages",
                Description = "Delete unwanted pages from any PDF and export a clean copy instantly.",
                Category = "Organize",
                Glyph = "\uE74D",
                IconBgColor = Color.FromArgb(0xFF, 0xDC, 0x26, 0x26),
                IconTintSoftColor = Color.FromArgb(0x1C, 0xDC, 0x26, 0x26),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "extract",
                Title = "Extract pages",
                Description = "Pull specific pages (e.g. 1-5, 8) into a brand new standalone PDF.",
                Category = "Organize",
                Glyph = "\uE8DE",
                IconBgColor = Color.FromArgb(0xFF, 0xEA, 0x58, 0x0C),
                IconTintSoftColor = Color.FromArgb(0x1C, 0xEA, 0x58, 0x0C),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "organize",
                Title = "Organize PDF",
                Description = "Visual thumbnail grid to reorder, rotate, delete, merge & extract pages.",
                Category = "Organize",
                Glyph = "\uE8FD",
                IconBgColor = Color.FromArgb(0xFF, 0xE1, 0x1D, 0x48),
                IconTintSoftColor = Color.FromArgb(0x1C, 0xE1, 0x1D, 0x48),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "rotate",
                Title = "Rotate PDF",
                Description = "Rotate all or chosen pages 90° CW, 90° CCW, or 180° and save offline.",
                Category = "Organize",
                Glyph = "\uE7AD",
                IconBgColor = Color.FromArgb(0xFF, 0x93, 0x33, 0xEA),
                IconTintSoftColor = Color.FromArgb(0x1C, 0x93, 0x33, 0xEA),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "pdf2png",
                Title = "PDF to PNG",
                Description = "Convert every PDF page into crisp lossless PNG images up to 300 DPI.",
                Category = "Convert",
                Glyph = "\uEB9F",
                BadgeText = "NEW",
                IconBgColor = Color.FromArgb(0xFF, 0xD9, 0x77, 0x06),
                IconTintSoftColor = Color.FromArgb(0x1C, 0xD9, 0x77, 0x06),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "pdf2jpg",
                Title = "PDF to JPG",
                Description = "Export lightweight high-quality JPG images from any PDF page range.",
                Category = "Convert",
                Glyph = "\uE91B",
                BadgeText = "NEW",
                IconBgColor = Color.FromArgb(0xFF, 0xCA, 0x8A, 0x04),
                IconTintSoftColor = Color.FromArgb(0x1C, 0xCA, 0x8A, 0x04),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "annotate",
                Title = "Edit & Annotate",
                Description = "Highlight, draw, whiteout, add text boxes & sticky notes right on PDFs.",
                Category = "Edit",
                Glyph = "\uED63",
                IconBgColor = Color.FromArgb(0xFF, 0x7C, 0x3A, 0xED),
                IconTintSoftColor = Color.FromArgb(0x1C, 0x7C, 0x3A, 0xED),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "compare",
                Title = "Compare PDF",
                Description = "Open two PDFs side by side in Uranium Docs low-RAM Split View mode.",
                Category = "View",
                Glyph = "\uE8A9",
                IconBgColor = Color.FromArgb(0xFF, 0x25, 0x63, 0xEB),
                IconTintSoftColor = Color.FromArgb(0x1C, 0x25, 0x63, 0xEB),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "search",
                Title = "Search All PDFs",
                Description = "Instant offline SQLite FTS5 keyword search across your indexed books.",
                Category = "View",
                Glyph = "\uE721",
                IconBgColor = Color.FromArgb(0xFF, 0x05, 0x96, 0x69),
                IconTintSoftColor = Color.FromArgb(0x1C, 0x05, 0x96, 0x69),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "read",
                Title = "Read & Focus",
                Description = "Low-RAM reader with dark invert, warm tint, bookmarks & study timer.",
                Category = "View",
                Glyph = "\uE736",
                IconBgColor = Color.FromArgb(0xFF, 0x0D, 0x94, 0x88),
                IconTintSoftColor = Color.FromArgb(0x1C, 0x0D, 0x94, 0x88),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "open",
                Title = "Open PDF(s)",
                Description = "Open local PDFs with smart tab hibernation and exact auto-resume.",
                Category = "View",
                Glyph = "\uE8E5",
                IconBgColor = Color.FromArgb(0xFF, 0xE5, 0x32, 0x2D),
                IconTintSoftColor = Color.FromArgb(0x1C, 0xE5, 0x32, 0x2D),
                Theme = Theme
            },
            new BetaToolCardItem
            {
                Id = "folders",
                Title = "Chapter Folders",
                Description = "Pin subject folders and open entire chapters without wasting RAM.",
                Category = "Edit",
                Glyph = "\uE8B7",
                IconBgColor = Color.FromArgb(0xFF, 0x4F, 0x46, 0xE5),
                IconTintSoftColor = Color.FromArgb(0x1C, 0x4F, 0x46, 0xE5),
                Theme = Theme
            }
        });

        FilterBetaTools("All");
    }

    private void FilterBetaTools(string category)
    {
        _activeBetaCategory = category;
        FilteredBetaTools.Clear();
        foreach (var tool in _allBetaTools)
        {
            if (category == "All" || string.Equals(tool.Category, category, StringComparison.OrdinalIgnoreCase))
            {
                FilteredBetaTools.Add(tool);
            }
        }
        UpdateBetaCategoryPillVisuals();
    }

    private void UpdateBetaCategoryPillVisuals()
    {
        void StylePill(Button btn, bool active)
        {
            btn.Background = active ? Theme.AccentBrush : Theme.CardBackground;
            btn.Foreground = active ? Theme.AccentTextOnBrush : Theme.SecondaryText;
            btn.BorderBrush = active ? Theme.AccentBrush : Theme.BorderBrush;
            btn.BorderThickness = new Thickness(1);
        }

        StylePill(BetaCatAllBtn, _activeBetaCategory == "All");
        StylePill(BetaCatOrganizeBtn, _activeBetaCategory == "Organize");
        StylePill(BetaCatConvertBtn, _activeBetaCategory == "Convert");
        StylePill(BetaCatEditBtn, _activeBetaCategory == "Edit");
        StylePill(BetaCatViewBtn, _activeBetaCategory == "View");
    }

    private void RefreshBetaThemeVisuals()
    {
        foreach (var tool in _allBetaTools)
        {
            tool.RefreshThemeBindings();
        }
        UpdateBetaCategoryPillVisuals();
        UpdateLightDarkToggleVisuals();
        UpdateUiPhaseVisuals();
    }

    private void UpdateLightDarkToggleVisuals()
    {
        if (QuickThemeIcon is not null)
        {
            QuickThemeIcon.Glyph = Theme.IsLightTheme ? "\uE708" : "\uE706";
        }
        if (QuickThemeToggleBtn is not null)
        {
            ToolTipService.SetToolTip(
                QuickThemeToggleBtn,
                Theme.IsLightTheme ? "Switch to iLovePDF Dark Mode" : "Switch to iLovePDF Light Mode");
        }
    }

    private void UpdateUiPhaseVisuals()
    {
        bool beta = IsBetaPhase;
        BetaHomeHeroSection.Visibility = beta ? Visibility.Visible : Visibility.Collapsed;
        BetaToolsShowcaseSection.Visibility = beta ? Visibility.Visible : Visibility.Collapsed;
        ClassicHomeHeroCard.Visibility = beta ? Visibility.Collapsed : Visibility.Visible;

        if (PhaseBtnBeta is not null && PhaseBtnClassic is not null)
        {
            PhaseBtnBeta.BorderBrush = beta ? Theme.AccentBrush : Theme.BorderBrush;
            PhaseBtnBeta.BorderThickness = new Thickness(beta ? 2 : 1);
            PhaseBtnBeta.Background = beta ? Theme.AccentSoftBrush : Theme.CardBackground;

            PhaseBtnClassic.BorderBrush = !beta ? Theme.AccentBrush : Theme.BorderBrush;
            PhaseBtnClassic.BorderThickness = new Thickness(!beta ? 2 : 1);
            PhaseBtnClassic.Background = !beta ? Theme.AccentSoftBrush : Theme.CardBackground;
        }
    }

    private void OnBetaCategoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string cat)
        {
            FilterBetaTools(cat);
        }
    }

    private void OnQuickLightDarkToggleClick(object sender, RoutedEventArgs e)
    {
        if (Theme.IsLightTheme)
        {
            _prefs.ThemeId = "ilovepdf-dark";
            _prefs.AccentId = "ilovepdf-red";
            _prefs.BackdropMaterial = "solid";
        }
        else
        {
            _prefs.ThemeId = "ilovepdf-light";
            _prefs.AccentId = "ilovepdf-red";
            _prefs.BackdropMaterial = "solid";
        }
        _prefs.PopupGlowEnabled = false;
        _database.SaveUraniumPreferences(_prefs);
        ApplyThemeAndBackdrop();
    }

    private void OnUiPhaseSelected(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string phase) return;
        _prefs.UiPhase = phase;
        if (phase is "tools-hub" or "beta-ilovepdf")
        {
            _prefs.ThemeId = "ilovepdf-light";
            _prefs.AccentId = "ilovepdf-red";
            _prefs.BackdropMaterial = "solid";
            _prefs.PopupGlowEnabled = false;
        }
        _database.SaveUraniumPreferences(_prefs);
        ApplyThemeAndBackdrop();
        UpdateWorkspaceVisibility();
        StatusText.Text = phase is "tools-hub" or "beta-ilovepdf"
            ? "Switched to Uranium Docs PDF Tools Hub"
            : "Switched to Classic Studio UI";
    }

    private void OnBetaToolCardClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is BetaToolCardItem tool)
        {
            _ = DispatchBetaToolAsync(tool.Id);
        }
    }

    private void OnBetaNavToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string toolId)
        {
            _ = DispatchBetaToolAsync(toolId);
        }
    }

    private async Task DispatchBetaToolAsync(string toolId)
    {
        switch (toolId)
        {
            case "merge":
            case "split":
            case "remove":
            case "extract":
            case "rotate":
            case "pdf2png":
            case "pdf2jpg":
                OpenBetaToolModal(toolId);
                break;

            case "organize":
                if (_activePane.Session is { DocumentHandle: not 0 })
                {
                    _isHomeViewVisible = false;
                    UpdateWorkspaceVisibility();
                    OnOpenPageOrganizerClick(this, new RoutedEventArgs());
                }
                else
                {
                    await PickPdfThenAsync(openOrganizer: true, openAnnotator: false, openSplit: false);
                }
                break;

            case "annotate":
                if (_activePane.Session is { DocumentHandle: not 0 })
                {
                    _isHomeViewVisible = false;
                    UpdateWorkspaceVisibility();
                    OpenAnnotationPopupForBeta();
                }
                else
                {
                    await PickPdfThenAsync(openOrganizer: false, openAnnotator: true, openSplit: false);
                }
                break;

            case "compare":
                if (Tabs.Count > 0)
                {
                    _isHomeViewVisible = false;
                    UpdateWorkspaceVisibility();
                    if (!_isSplitView)
                    {
                        OnToggleSplitViewClick(this, new RoutedEventArgs());
                    }
                }
                else
                {
                    await PickPdfThenAsync(openOrganizer: false, openAnnotator: false, openSplit: true);
                }
                break;

            case "search":
                OpenLibrarySearchModal();
                break;

            case "read":
                if (Tabs.Count > 0)
                {
                    _isHomeViewVisible = false;
                    UpdateWorkspaceVisibility();
                }
                else if (RecentPdfs.Count > 0 && File.Exists(RecentPdfs[0].FilePath))
                {
                    await OpenPdfFilesAsync(new[] { RecentPdfs[0].FilePath });
                }
                else
                {
                    OnOpenPdfClick(this, new RoutedEventArgs());
                }
                break;

            case "open":
                OnOpenPdfClick(this, new RoutedEventArgs());
                break;

            case "folders":
                OnOpenAddFolderModalClick(this, new RoutedEventArgs());
                break;
        }
    }

    private async Task PickPdfThenAsync(bool openOrganizer, bool openAnnotator, bool openSplit)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".pdf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            if (openSplit)
            {
                var files = await picker.PickMultipleFilesAsync();
                if (files is null || files.Count == 0) return;
                await OpenPdfFilesAsync(files.Select(f => f.Path).ToArray());
                if (!_isSplitView)
                {
                    OnToggleSplitViewClick(this, new RoutedEventArgs());
                }
                return;
            }

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            await OpenPdfFilesAsync(new[] { file.Path });
            if (openOrganizer)
            {
                OnOpenPageOrganizerClick(this, new RoutedEventArgs());
            }
            else if (openAnnotator)
            {
                OpenAnnotationPopupForBeta();
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open PDF: {ex.Message}";
        }
    }

    private void OpenAnnotationPopupForBeta()
    {
        _isEditStripOpen = true;
        AnnotationPopupCanvas.Visibility = Visibility.Visible;
        if (!_annotPopupPlaced)
        {
            ResetAnnotPopupPosition();
        }
        else
        {
            ClampAnnotPopupPosition();
        }
        UpdateEditToolbarVisuals();
    }

    // =========================================================================
    // iLovePDF-Style Beta Tool Runner Modal
    // =========================================================================

    private void OpenBetaToolModal(string toolId)
    {
        _activeBetaToolId = toolId;
        _betaSplitBurstMode = false;
        _betaRotateQuarters = 1;
        _lastBetaResultFilePath = null;
        _lastBetaResultFolderPath = null;
        BetaToolFiles.Clear();

        var tool = _allBetaTools.FirstOrDefault(t => t.Id == toolId);
        if (tool is not null)
        {
            BetaModalIconBadge.Background = tool.IconBgBrush;
            BetaModalIconGlyph.Glyph = tool.Glyph;
            BetaModalTitleText.Text = tool.Title;
            BetaModalSubtitleText.Text = tool.Description;
            BetaToolRunBtn.Background = tool.IconBgBrush;
        }

        // Configure options visibility & action label
        bool isMerge = toolId == "merge";
        bool isSplit = toolId == "split";
        bool isRemove = toolId == "remove";
        bool isExtract = toolId == "extract";
        bool isRotate = toolId == "rotate";
        bool isImage = toolId is "pdf2png" or "pdf2jpg";

        BetaOptMergeHint.Visibility = isMerge ? Visibility.Visible : Visibility.Collapsed;
        BetaOptSplitPanel.Visibility = isSplit ? Visibility.Visible : Visibility.Collapsed;
        BetaOptRangePanel.Visibility = (isSplit || isRemove || isExtract || isRotate || isImage) ? Visibility.Visible : Visibility.Collapsed;
        BetaOptRotatePanel.Visibility = isRotate ? Visibility.Visible : Visibility.Collapsed;
        BetaOptImagePanel.Visibility = isImage ? Visibility.Visible : Visibility.Collapsed;

        BetaToolRangeBox.Text = string.Empty;
        BetaToolRangeLabel.Text = toolId switch
        {
            "split" => "Page Range to Extract (e.g. 1-5, 8, 12-15)",
            "remove" => "Pages to Remove (e.g. 2, 4-6)",
            "extract" => "Pages to Extract (e.g. 1-3, 7)",
            "rotate" => "Page Range (leave blank to rotate ALL pages)",
            _ => "Page Range (leave blank to export ALL pages)"
        };

        BetaToolRunBtnLabel.Text = toolId switch
        {
            "merge" => "MERGE PDF →",
            "split" => "SPLIT PDF →",
            "remove" => "REMOVE PAGES →",
            "extract" => "EXTRACT PAGES →",
            "rotate" => "ROTATE PDF →",
            "pdf2png" => "CONVERT TO PNG →",
            "pdf2jpg" => "CONVERT TO JPG →",
            _ => "RUN TOOL →"
        };

        BetaSplitRangeModeBtn.IsChecked = true;
        BetaSplitBurstModeBtn.IsChecked = false;
        UpdateBetaRotateButtons();
        BetaToolResultBanner.Visibility = Visibility.Collapsed;
        BetaToolProgress.Visibility = Visibility.Collapsed;
        BetaToolStatusText.Text = isMerge
            ? "Add 2 or more PDF files, arrange order, and click Merge."
            : "Select a PDF file (or add your active tab) to get started.";
        BetaToolAddOpenTabsBtn.Visibility = Tabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Pre-populate with active tab for single-file tools
        if (!isMerge && _activePane.Session is { } active && File.Exists(active.FilePath))
        {
            _ = AddFilesToBetaToolAsync(new[] { active.FilePath });
        }

        BetaToolOverlay.Visibility = Visibility.Visible;
        UpdateBetaToolCountUi();
    }

    private void OnCloseBetaToolModalClick(object sender, RoutedEventArgs e)
    {
        if (_betaToolBusy) return;
        BetaToolOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnBetaToolBackdropTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_betaToolBusy) return;
        BetaToolOverlay.Visibility = Visibility.Collapsed;
    }

    private async void OnBetaToolAddFilesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".pdf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            if (_activeBetaToolId == "merge")
            {
                var files = await picker.PickMultipleFilesAsync();
                if (files is not null && files.Count > 0)
                {
                    await AddFilesToBetaToolAsync(files.Select(f => f.Path));
                }
            }
            else
            {
                var file = await picker.PickSingleFileAsync();
                if (file is not null)
                {
                    BetaToolFiles.Clear();
                    await AddFilesToBetaToolAsync(new[] { file.Path });
                }
            }
        }
        catch (Exception ex)
        {
            BetaToolStatusText.Text = $"File picker error: {ex.Message}";
        }
    }

    private async void OnBetaToolAddOpenTabsClick(object sender, RoutedEventArgs e)
    {
        if (Tabs.Count == 0) return;
        if (_activeBetaToolId == "merge")
        {
            var paths = Tabs.Select(t => t.FilePath).Where(File.Exists).ToList();
            await AddFilesToBetaToolAsync(paths);
        }
        else if (_activePane.Session is { } active && File.Exists(active.FilePath))
        {
            BetaToolFiles.Clear();
            await AddFilesToBetaToolAsync(new[] { active.FilePath });
        }
    }

    private async Task AddFilesToBetaToolAsync(IEnumerable<string> paths)
    {
        bool isMerge = _activeBetaToolId == "merge";
        foreach (string path in paths)
        {
            if (!File.Exists(path)) continue;
            if (!isMerge && BetaToolFiles.Count > 0)
            {
                BetaToolFiles.Clear();
            }
            if (isMerge && BetaToolFiles.Any(f => string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var entry = new BetaToolFileEntry
            {
                FilePath = path,
                OrderIndex = BetaToolFiles.Count,
                Theme = Theme
            };
            BetaToolFiles.Add(entry);
            int pages = await _pdfium.GetPdfPageCountAsync(path);
            entry.PageCount = pages;
        }
        RefreshBetaToolFileIndices();
        UpdateBetaToolCountUi();
    }

    private void RefreshBetaToolFileIndices()
    {
        for (int i = 0; i < BetaToolFiles.Count; i++)
        {
            BetaToolFiles[i].OrderIndex = i;
        }
    }

    private void UpdateBetaToolCountUi()
    {
        bool hasFiles = BetaToolFiles.Count > 0;
        BetaToolEmptyDropzone.Visibility = hasFiles ? Visibility.Collapsed : Visibility.Visible;
        BetaToolFilesList.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
        BetaToolFilesHeader.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
        int totalPages = BetaToolFiles.Sum(f => f.PageCount);
        BetaToolFilesSummaryText.Text = $"{BetaToolFiles.Count} file(s) • {totalPages} total page(s)";
        BetaToolRunBtn.IsEnabled = _activeBetaToolId == "merge"
            ? BetaToolFiles.Count >= 2 && !_betaToolBusy
            : BetaToolFiles.Count >= 1 && !_betaToolBusy;
    }

    private void OnBetaFileMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
        {
            int idx = BetaToolFiles.ToList().FindIndex(f => string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase));
            if (idx > 0)
            {
                BetaToolFiles.Move(idx, idx - 1);
                RefreshBetaToolFileIndices();
            }
        }
    }

    private void OnBetaFileMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
        {
            int idx = BetaToolFiles.ToList().FindIndex(f => string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx < BetaToolFiles.Count - 1)
            {
                BetaToolFiles.Move(idx, idx + 1);
                RefreshBetaToolFileIndices();
            }
        }
    }

    private void OnBetaFileRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
        {
            var entry = BetaToolFiles.FirstOrDefault(f => string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase));
            if (entry is not null)
            {
                BetaToolFiles.Remove(entry);
                RefreshBetaToolFileIndices();
                UpdateBetaToolCountUi();
            }
        }
    }

    private void OnBetaSplitModeChanged(object sender, RoutedEventArgs e)
    {
        if (BetaSplitBurstModeBtn is null || BetaToolRangeLabel is null) return;
        _betaSplitBurstMode = BetaSplitBurstModeBtn.IsChecked == true;
        BetaToolRangeLabel.Text = _betaSplitBurstMode
            ? "Optional Range to Split (leave blank to split ALL pages)"
            : "Page Range to Extract (e.g. 1-5, 8, 12-15)";
    }

    private void OnBetaRotateOptionClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int q))
        {
            _betaRotateQuarters = q;
            UpdateBetaRotateButtons();
        }
    }

    private void UpdateBetaRotateButtons()
    {
        void StyleRot(Button btn, bool active)
        {
            btn.Background = active ? Theme.AccentSoftBrush : Theme.CardBackground;
            btn.BorderBrush = active ? Theme.AccentBrush : Theme.BorderBrush;
            btn.BorderThickness = new Thickness(active ? 1.5 : 1);
        }

        StyleRot(BetaRotCw90Btn, _betaRotateQuarters == 1);
        StyleRot(BetaRotCcw90Btn, _betaRotateQuarters == -1);
        StyleRot(BetaRot180Btn, _betaRotateQuarters == 2);
    }

    private async void OnBetaToolRunClick(object sender, RoutedEventArgs e)
    {
        if (_betaToolBusy) return;
        _lastBetaResultFilePath = null;
        _lastBetaResultFolderPath = null;
        BetaToolResultBanner.Visibility = Visibility.Collapsed;

        try
        {
            _betaToolBusy = true;
            BetaToolProgress.Visibility = Visibility.Visible;
            UpdateBetaToolCountUi();

            switch (_activeBetaToolId)
            {
                case "merge":
                    await RunBetaMergeAsync();
                    break;
                case "split":
                    await RunBetaSplitAsync();
                    break;
                case "remove":
                    await RunBetaRemovePagesAsync();
                    break;
                case "extract":
                    await RunBetaExtractPagesAsync();
                    break;
                case "rotate":
                    await RunBetaRotateAsync();
                    break;
                case "pdf2png":
                    await RunBetaPdfToImagesAsync(isPng: true);
                    break;
                case "pdf2jpg":
                    await RunBetaPdfToImagesAsync(isPng: false);
                    break;
            }
        }
        catch (Exception ex)
        {
            BetaToolStatusText.Text = $"Error: {ex.Message}";
            StatusText.Text = $"Tool failed: {ex.Message}";
        }
        finally
        {
            _betaToolBusy = false;
            BetaToolProgress.Visibility = Visibility.Collapsed;
            UpdateBetaToolCountUi();
        }
    }

    private async Task RunBetaMergeAsync()
    {
        if (BetaToolFiles.Count < 2)
        {
            BetaToolStatusText.Text = "Add at least 2 PDF files to merge.";
            return;
        }

        var savePath = await PickSavePdfPathAsync("Merged_UraniumDocs");
        if (savePath is null) return;

        BetaToolStatusText.Text = $"Merging {BetaToolFiles.Count} PDF files...";
        int pages = await _pdfium.MergePdfFilesToFileAsync(BetaToolFiles.Select(f => f.FilePath).ToList(), savePath);
        ShowBetaToolSuccess($"Merged {BetaToolFiles.Count} PDFs ({pages} pages total)!", savePath, Path.GetDirectoryName(savePath));
    }

    private async Task RunBetaSplitAsync()
    {
        if (BetaToolFiles.Count == 0) return;
        string input = BetaToolFiles[0].FilePath;
        string range = BetaToolRangeBox.Text?.Trim() ?? string.Empty;

        if (_betaSplitBurstMode)
        {
            var folder = await PickOutputFolderAsync();
            if (folder is null) return;

            string sub = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(input)}_pages");
            BetaToolStatusText.Text = "Splitting pages into individual PDFs...";
            int written = await _pdfium.BurstPdfPagesToFolderAsync(input, sub, string.IsNullOrWhiteSpace(range) ? null : range);
            ShowBetaToolSuccess($"Created {written} single-page PDF file(s)!", null, sub);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(range))
            {
                BetaToolStatusText.Text = "Enter a page range (e.g. 1-5, 8) or switch to 'Split Every Page'.";
                return;
            }
            var savePath = await PickSavePdfPathAsync($"{Path.GetFileNameWithoutExtension(input)}_split");
            if (savePath is null) return;

            BetaToolStatusText.Text = $"Extracting range '{range}'...";
            int pages = await _pdfium.SplitPdfByRangeToFileAsync(input, range, savePath);
            ShowBetaToolSuccess($"Split complete — {pages} page(s) saved!", savePath, Path.GetDirectoryName(savePath));
        }
    }

    private async Task RunBetaRemovePagesAsync()
    {
        if (BetaToolFiles.Count == 0) return;
        string input = BetaToolFiles[0].FilePath;
        string range = BetaToolRangeBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(range))
        {
            BetaToolStatusText.Text = "Enter the pages you want to remove (e.g. 2, 4-6).";
            return;
        }

        var savePath = await PickSavePdfPathAsync($"{Path.GetFileNameWithoutExtension(input)}_cleaned");
        if (savePath is null) return;

        BetaToolStatusText.Text = $"Removing pages '{range}'...";
        int kept = await _pdfium.RemovePagesFromPdfFileAsync(input, range, savePath);
        ShowBetaToolSuccess($"Removed selected pages — {kept} page(s) kept!", savePath, Path.GetDirectoryName(savePath));
    }

    private async Task RunBetaExtractPagesAsync()
    {
        if (BetaToolFiles.Count == 0) return;
        string input = BetaToolFiles[0].FilePath;
        string range = BetaToolRangeBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(range))
        {
            BetaToolStatusText.Text = "Enter the pages to extract (e.g. 1-3, 7).";
            return;
        }

        var savePath = await PickSavePdfPathAsync($"{Path.GetFileNameWithoutExtension(input)}_extracted");
        if (savePath is null) return;

        BetaToolStatusText.Text = $"Extracting pages '{range}'...";
        int pages = await _pdfium.SplitPdfByRangeToFileAsync(input, range, savePath);
        ShowBetaToolSuccess($"Extracted {pages} page(s) to new PDF!", savePath, Path.GetDirectoryName(savePath));
    }

    private async Task RunBetaRotateAsync()
    {
        if (BetaToolFiles.Count == 0) return;
        string input = BetaToolFiles[0].FilePath;
        string range = BetaToolRangeBox.Text?.Trim() ?? string.Empty;

        var savePath = await PickSavePdfPathAsync($"{Path.GetFileNameWithoutExtension(input)}_rotated");
        if (savePath is null) return;

        BetaToolStatusText.Text = "Rotating PDF pages...";
        int rotated = await _pdfium.RotatePdfFileToFileAsync(
            input,
            _betaRotateQuarters,
            string.IsNullOrWhiteSpace(range) ? null : range,
            savePath);
        ShowBetaToolSuccess($"Rotated {rotated} page(s) successfully!", savePath, Path.GetDirectoryName(savePath));
    }

    private async Task RunBetaPdfToImagesAsync(bool isPng)
    {
        if (BetaToolFiles.Count == 0) return;
        string input = BetaToolFiles[0].FilePath;
        int totalPages = BetaToolFiles[0].PageCount;
        if (totalPages <= 0)
        {
            totalPages = await _pdfium.GetPdfPageCountAsync(input);
        }
        if (totalPages <= 0)
        {
            BetaToolStatusText.Text = "Could not read pages from selected PDF.";
            return;
        }

        string range = BetaToolRangeBox.Text?.Trim() ?? string.Empty;
        var indices = string.IsNullOrWhiteSpace(range)
            ? Enumerable.Range(0, totalPages).ToList()
            : Hydrogen.Core.Services.PdfiumService.ExpandPageRangeToZeroBasedIndices(range, totalPages);

        int dpi = 200;
        if (BetaImageDpiCombo.SelectedItem is ComboBoxItem dpiItem && int.TryParse(dpiItem.Tag?.ToString(), out int parsed))
        {
            dpi = parsed;
        }

        var folder = await PickOutputFolderAsync();
        if (folder is null) return;

        string ext = isPng ? "png" : "jpg";
        Guid encoderId = isPng ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId;
        string baseName = Path.GetFileNameWithoutExtension(input);
        string outDir = Path.Combine(folder, $"{baseName}_{ext}_{dpi}dpi");
        Directory.CreateDirectory(outDir);

        int exported = 0;
        for (int i = 0; i < indices.Count; i++)
        {
            int pageIdx = indices[i];
            BetaToolStatusText.Text = $"Rendering page {pageIdx + 1} ({i + 1}/{indices.Count}) at {dpi} DPI...";
            var rendered = await _pdfium.RenderFilePageToBgraAsync(input, pageIdx, dpi);
            if (rendered is null) continue;

            string outFile = Path.Combine(outDir, $"{baseName}_page_{pageIdx + 1:D3}.{ext}");
            using var fs = new FileStream(outFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            using IRandomAccessStream stream = fs.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(encoderId, stream);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                (uint)rendered.Value.Width,
                (uint)rendered.Value.Height,
                dpi,
                dpi,
                rendered.Value.BgraPixels);
            await encoder.FlushAsync();
            exported++;
        }

        ShowBetaToolSuccess($"Exported {exported} {ext.ToUpperInvariant()} image(s) at {dpi} DPI!", null, outDir);
    }

    private void ShowBetaToolSuccess(string message, string? resultFile, string? resultFolder)
    {
        _lastBetaResultFilePath = resultFile;
        _lastBetaResultFolderPath = resultFolder;
        BetaToolResultText.Text = message;
        BetaToolOpenResultPdfBtn.Visibility = !string.IsNullOrWhiteSpace(resultFile) && File.Exists(resultFile)
            ? Visibility.Visible
            : Visibility.Collapsed;
        BetaToolOpenResultFolderBtn.Visibility = !string.IsNullOrWhiteSpace(resultFolder) && Directory.Exists(resultFolder)
            ? Visibility.Visible
            : Visibility.Collapsed;
        BetaToolResultBanner.Visibility = Visibility.Visible;
        BetaToolStatusText.Text = message;
        StatusText.Text = message;
    }

    private async void OnBetaOpenResultPdfClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastBetaResultFilePath) && File.Exists(_lastBetaResultFilePath))
        {
            BetaToolOverlay.Visibility = Visibility.Collapsed;
            await OpenPdfFilesAsync(new[] { _lastBetaResultFilePath });
        }
    }

    private void OnBetaOpenResultFolderClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastBetaResultFolderPath) && Directory.Exists(_lastBetaResultFolderPath))
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_lastBetaResultFolderPath}\"")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                BetaToolStatusText.Text = $"Could not open folder: {ex.Message}";
            }
        }
    }

    private async Task<string?> PickSavePdfPathAsync(string suggestedFileName)
    {
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedFileName
        };
        picker.FileTypeChoices.Add("PDF Document", new List<string> { ".pdf" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    private async Task<string?> PickOutputFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }
}
