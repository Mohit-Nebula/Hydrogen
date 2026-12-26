using System.Collections.ObjectModel;
using System.ComponentModel;
using Hydrogen.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using UraniumDocs.Themes;
using Windows.UI;

namespace UraniumDocs.Models;

/// <summary>
/// Lightweight (~50 KB) metadata representation for an open or hibernated PDF tab.
/// Only active tab(s) hold a live FPDF_DOCUMENT handle; background tabs hibernate with IntPtr.Zero.
/// </summary>
public sealed class PdfTabSession : INotifyPropertyChanged
{
    private static readonly SolidColorBrush ActiveDotColor = new(Color.FromArgb(0xFF, 0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush SleepingDotColor = new(Color.FromArgb(0xFF, 0x64, 0x74, 0x8B));

    private bool _isActive;
    private bool _isSleeping = true;
    private bool _isDirty;
    private int _currentPageIndex;
    private int _totalPages;

    public Guid Id { get; } = Guid.NewGuid();
    public string FilePath { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int ZoomPercent { get; set; } = 100;
    public PdfZoomMode ZoomMode { get; set; } = PdfZoomMode.FitWidth;
    public double ScrollOffsetY { get; set; }
    public double ScrollOffsetRatio { get; set; }
    public IntPtr DocumentHandle { get; set; } = IntPtr.Zero;
    public string? HibernatedSnapshotPath { get; set; }
    public DateTime LastActivatedUtc { get; set; } = DateTime.UtcNow;
    public ThemeState? Theme { get; set; }

    public Stack<PdfAnnotEditAction> UndoStack { get; } = new();
    public Stack<PdfAnnotEditAction> RedoStack { get; } = new();

    public bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (_isDirty != value)
            {
                _isDirty = value;
                Notify(nameof(IsDirty));
                Notify(nameof(DisplayTitle));
                Notify(nameof(DirtyVisibility));
                Notify(nameof(SwitcherSubtitle));
                Notify(nameof(TabTooltip));
            }
        }
    }

    public string DisplayTitle => _isDirty ? $"● {Title}" : Title;
    public Visibility DirtyVisibility => _isDirty ? Visibility.Visible : Visibility.Collapsed;

    public int CurrentPageIndex
    {
        get => _currentPageIndex;
        set
        {
            if (_currentPageIndex != value)
            {
                _currentPageIndex = value;
                Notify(nameof(CurrentPageIndex));
                Notify(nameof(SwitcherSubtitle));
                Notify(nameof(TabTooltip));
            }
        }
    }

    public int TotalPages
    {
        get => _totalPages;
        set
        {
            if (_totalPages != value)
            {
                _totalPages = value;
                Notify(nameof(TotalPages));
                Notify(nameof(SwitcherSubtitle));
                Notify(nameof(TabTooltip));
            }
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                Notify(nameof(IsActive));
                Notify(nameof(TabBackground));
                Notify(nameof(TabBorderBrush));
                Notify(nameof(ActiveUnderlineVisibility));
                Notify(nameof(HibernateActionVisibility));
            }
        }
    }

    public bool IsSleeping
    {
        get => _isSleeping;
        set
        {
            if (_isSleeping != value)
            {
                _isSleeping = value;
                Notify(nameof(IsSleeping));
                Notify(nameof(StateDotBrush));
                Notify(nameof(ActiveDotVisibility));
                Notify(nameof(StateLabel));
                Notify(nameof(SleepBadgeVisibility));
                Notify(nameof(HibernateActionVisibility));
                Notify(nameof(TabOpacity));
                Notify(nameof(SwitcherSubtitle));
                Notify(nameof(TabTooltip));
            }
        }
    }

    public SolidColorBrush StateDotBrush => _isSleeping ? SleepingDotColor : ActiveDotColor;
    public Visibility ActiveDotVisibility => _isSleeping ? Visibility.Collapsed : Visibility.Visible;
    public string StateLabel => _isSleeping ? "Hibernated" : "Active";
    public Visibility SleepBadgeVisibility => _isSleeping ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ActiveUnderlineVisibility => _isActive ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HibernateActionVisibility => !_isActive && !_isSleeping ? Visibility.Visible : Visibility.Collapsed;
    public double TabOpacity => _isSleeping ? 0.72 : 1.0;

    public Brush TabBackground => _isActive
        ? (Theme?.CardHoverBackground ?? new SolidColorBrush(Colors.Transparent))
        : (Theme?.SurfaceBackground ?? new SolidColorBrush(Colors.Transparent));

    public Brush TabBorderBrush => _isActive
        ? (Theme?.AccentBrush ?? new SolidColorBrush(Colors.Gray))
        : (Theme?.BorderBrush ?? new SolidColorBrush(Colors.Transparent));

    public string SwitcherSubtitle
    {
        get
        {
            string dirtyPrefix = _isDirty ? "Unsaved • " : string.Empty;
            return TotalPages > 0
                ? $"{dirtyPrefix}Page {CurrentPageIndex + 1} / {TotalPages} • {StateLabel} • {Path.GetDirectoryName(FilePath)}"
                : $"{dirtyPrefix}{StateLabel} • {Path.GetDirectoryName(FilePath)}";
        }
    }

    public string TabTooltip
    {
        get
        {
            string fileName = string.IsNullOrWhiteSpace(FilePath) ? Title : Path.GetFileName(FilePath);
            string dirtyPrefix = _isDirty ? "Unsaved • " : string.Empty;
            string pagePart = TotalPages > 0 ? $"Page {CurrentPageIndex + 1} / {TotalPages} • " : string.Empty;
            return $"{fileName}\n{FilePath}\n{dirtyPrefix}{pagePart}{StateLabel}";
        }
    }

    public void RefreshThemeBindings()
    {
        Notify(nameof(TabBackground));
        Notify(nameof(TabBorderBrush));
    }

    private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class ClosedPdfTabEntry
{
    public string FilePath { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int CurrentPageIndex { get; set; }
    public double ScrollOffsetY { get; set; }
    public double ScrollOffsetRatio { get; set; }
    public int ZoomPercent { get; set; } = 100;
    public PdfZoomMode ZoomMode { get; set; } = PdfZoomMode.FitWidth;
    public int TotalPages { get; set; }
}

public sealed class ChapterFolderFileItem
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public int CurrentPage { get; set; } = 1;
    public int TotalPages { get; set; }
    public double ProgressPercent { get; set; }
    public string ProgressLabel => TotalPages > 0 ? $"P.{CurrentPage}/{TotalPages}" : "Unread";
}

public sealed class ChapterFolderViewItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public string Icon { get; set; } = "📘";
    public bool IsPinned { get; set; }
    public string PinGlyph => IsPinned ? "📌" : "📍";
    public string PinTooltip => IsPinned ? "Unpin Folder" : "Pin Folder to Top";
    public int FileCount => Files.Count;
    public string SummaryLabel => $"{Files.Count} PDF(s) • {FolderPath}";
    public ThemeState? Theme { get; set; }
    public ObservableCollection<ChapterFolderFileItem> Files { get; } = new();
}

public sealed class RecentPdfViewItem
{
    public PdfReadingState State { get; set; } = new();
    public string FilePath => State.FilePath;
    public string FileName => State.FileName;
    public string DirectoryDisplay => State.DirectoryDisplay;
    public string ResumeBadge => State.ResumeBadge;
    public double ProgressPercent => State.ProgressPercent;
    public ThemeState? Theme { get; set; }
}

public sealed class PdfTocNode
{
    public string Title { get; set; } = string.Empty;
    public int PageIndex { get; set; }
    public string PageLabel => PageIndex >= 0 ? $"p.{PageIndex + 1}" : string.Empty;
    public ObservableCollection<PdfTocNode> Children { get; } = new();
}

public sealed class QuickSwitcherItem
{
    public string Kind { get; set; } = "PDF"; // Tab | Recent | Folder
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Badge { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string? FolderId { get; set; }
    public Guid? TabId { get; set; }
}

public sealed class PdfThumbnailItem
{
    public int PageIndex { get; set; }
    public string PageNumberLabel => $"{PageIndex + 1}";
    public ThemeState? Theme { get; set; }
}

public sealed class PdfAnnotationViewItem
{
    public string Key { get; set; } = string.Empty;
    public int PageIndex { get; set; }
    public int AnnotIndex { get; set; }
    public int Subtype { get; set; }
    public string SubtypeLabel { get; set; } = string.Empty;
    public string Contents { get; set; } = string.Empty;
    public byte R { get; set; }
    public byte G { get; set; }
    public byte B { get; set; }
    public SolidColorBrush SwatchBrush => new(Color.FromArgb(0xFF, R, G, B));
    public string PageLabel => $"p.{PageIndex + 1}";
    public string PreviewText => string.IsNullOrWhiteSpace(Contents)
        ? $"{SubtypeLabel} on page {PageIndex + 1}"
        : Contents.Trim();
}

public sealed class PageOrganizerItem : INotifyPropertyChanged
{
    private bool? _isSelected = false;
    private int _displayOrder;

    public int OriginalPageIndex { get; set; }

    public int DisplayOrder
    {
        get => _displayOrder;
        set
        {
            if (_displayOrder != value)
            {
                _displayOrder = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayOrder)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PageNumberLabel)));
            }
        }
    }

    public bool? IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public string PageNumberLabel => $"Page {DisplayOrder + 1}";
    public ThemeState? Theme { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public enum PdfAnnotActionKind
{
    CreateMarkup,
    CreateInk,
    CreateShape,
    CreateFreeText,
    CreateStickyNote,
    MoveAnnot
}

public sealed class PdfAnnotEditAction
{
    public PdfAnnotActionKind Kind { get; set; }
    public int PageIndex { get; set; }
    public string AnnotKey { get; set; } = string.Empty;
    public int AnnotIndex { get; set; }
    public int Subtype { get; set; }
    public string Contents { get; set; } = string.Empty;
    public string SubjLabel { get; set; } = string.Empty;
    public byte R { get; set; }
    public byte G { get; set; }
    public byte B { get; set; }
    public byte A { get; set; } = 255;
    public bool HasFill { get; set; }
    public byte FillR { get; set; }
    public byte FillG { get; set; }
    public byte FillB { get; set; }
    public byte FillA { get; set; }
    public float StrokeOrFontSizePt { get; set; } = 14f;
    public IReadOnlyList<PdfQuadPoints> Quads { get; set; } = Array.Empty<PdfQuadPoints>();
    public IReadOnlyList<IReadOnlyList<(double NormX, double NormY)>> InkStrokesNorm { get; set; } = Array.Empty<IReadOnlyList<(double, double)>>();
    public double StartNormX { get; set; }
    public double StartNormY { get; set; }
    public double EndNormX { get; set; }
    public double EndNormY { get; set; }
    public double DeltaNormX { get; set; }
    public double DeltaNormY { get; set; }
}
