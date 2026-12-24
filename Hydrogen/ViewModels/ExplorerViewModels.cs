using System.ComponentModel;
using System.Runtime.CompilerServices;
using Hydrogen.Core.Models;
using Hydrogen.Themes;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Hydrogen.ViewModels;

public sealed class SidebarItem
{
    public string Title { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Glyph { get; set; } = string.Empty;
    public string SectionKey { get; set; } = string.Empty;
    public string CountText { get; set; } = string.Empty;
    public ThemeState? Theme { get; set; }
    public LayoutMetricsState? Metrics { get; set; }
    public bool IsPinned { get; set; }
    public bool IsSectionHeader { get; set; }
    public bool IsCollapsed { get; set; }
    public bool IsColorTag { get; set; }
    public bool ShowAddPinButton { get; set; }
    public SolidColorBrush? TagDotBrush { get; set; }

    public Visibility UnpinVisibility => IsPinned ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HeaderVisibility => IsSectionHeader ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RowVisibility => IsSectionHeader ? Visibility.Collapsed : Visibility.Visible;
    public Visibility GlyphVisibility => !IsSectionHeader && !IsColorTag ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TagDotVisibility => !IsSectionHeader && IsColorTag ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CountVisibility => IsSectionHeader && !string.IsNullOrEmpty(CountText) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AddPinVisibility => IsSectionHeader && ShowAddPinButton ? Visibility.Visible : Visibility.Collapsed;
    public string ChevronGlyph => IsCollapsed ? "\uE76C" : "\uE70D";
}

public sealed class BreadcrumbSegment
{
    public string Label { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public ThemeState? Theme { get; set; }
    public LayoutMetricsState? Metrics { get; set; }
    public bool ShowSeparator { get; set; }
    public Visibility SeparatorVisibility => ShowSeparator ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class TabSession : INotifyPropertyChanged
{
    private string _title = "This PC";
    private string _currentPath = FileSystemVirtualPaths.ThisPC;
    private bool _isActive;

    public Guid Id { get; } = Guid.NewGuid();
    public Stack<string> BackHistory { get; } = new();
    public Stack<string> ForwardHistory { get; } = new();
    public string FilterText { get; set; } = string.Empty;
    public ThemeState? Theme { get; set; }

    public string Title
    {
        get => _title;
        set
        {
            if (_title != value)
            {
                _title = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
            }
        }
    }

    public string CurrentPath
    {
        get => _currentPath;
        set
        {
            if (_currentPath != value)
            {
                _currentPath = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentPath)));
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
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TabBackground)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TabBorderBrush)));
            }
        }
    }

    public Brush TabBackground => _isActive
        ? (Theme?.CardHoverBackground ?? new SolidColorBrush(Colors.Transparent))
        : (Theme?.SurfaceBackground ?? new SolidColorBrush(Colors.Transparent));

    public Brush TabBorderBrush => _isActive
        ? (Theme?.AccentBrush ?? new SolidColorBrush(Colors.Gray))
        : (Theme?.BorderBrush ?? new SolidColorBrush(Colors.Transparent));

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class FileItemViewModel : INotifyPropertyChanged
{
    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);

    private SolidColorBrush _tag1Brush = TransparentBrush;
    private SolidColorBrush _tag2Brush = TransparentBrush;
    private SolidColorBrush _tag3Brush = TransparentBrush;
    private Visibility _tag1Visibility = Visibility.Collapsed;
    private Visibility _tag2Visibility = Visibility.Collapsed;
    private Visibility _tag3Visibility = Visibility.Collapsed;

    public FileItemViewModel(FileItem model, ThemeState theme, LayoutMetricsState metrics)
    {
        Model = model;
        Theme = theme;
        Metrics = metrics;
    }

    public FileItem Model { get; }
    public ThemeState Theme { get; }
    public LayoutMetricsState Metrics { get; }

    public string Name => Model.Name;
    public string FullPath => Model.FullPath;
    public string Glyph => Model.Glyph;
    public string TypeBadge => Model.TypeBadge;
    public string SizeDisplay => Model.SizeDisplay;
    public string ModifiedDisplay => Model.ModifiedDisplay;
    public bool IsDirectory => Model.IsDirectory;
    public bool IsDrive => Model.IsDrive;
    public bool IsCloudOnly => Model.IsCloudOnly;
    public FileEntryKind Kind => Model.Kind;
    public string Extension => Model.Extension;

    public Visibility BadgeVisibility => string.IsNullOrEmpty(TypeBadge) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SizeVisibility => !IsDrive && !string.IsNullOrEmpty(SizeDisplay) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DriveBarVisibility => IsDrive && Model.DriveTotalBytes > 0 ? Visibility.Visible : Visibility.Collapsed;

    public double DriveUsedPercent
    {
        get
        {
            if (!IsDrive || Model.DriveTotalBytes is not > 0 || Model.DriveFreeBytes is null)
            {
                return 0;
            }
            double used = Model.DriveTotalBytes.Value - Model.DriveFreeBytes.Value;
            return Math.Clamp((used / Model.DriveTotalBytes.Value) * 100.0, 0, 100);
        }
    }

    public SolidColorBrush Tag1Brush
    {
        get => _tag1Brush;
        private set
        {
            _tag1Brush = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tag1Brush)));
        }
    }

    public SolidColorBrush Tag2Brush
    {
        get => _tag2Brush;
        private set
        {
            _tag2Brush = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tag2Brush)));
        }
    }

    public SolidColorBrush Tag3Brush
    {
        get => _tag3Brush;
        private set
        {
            _tag3Brush = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tag3Brush)));
        }
    }

    public Visibility Tag1Visibility
    {
        get => _tag1Visibility;
        private set
        {
            _tag1Visibility = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tag1Visibility)));
        }
    }

    public Visibility Tag2Visibility
    {
        get => _tag2Visibility;
        private set
        {
            _tag2Visibility = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tag2Visibility)));
        }
    }

    public Visibility Tag3Visibility
    {
        get => _tag3Visibility;
        private set
        {
            _tag3Visibility = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Tag3Visibility)));
        }
    }

    public void ApplyTags(IReadOnlyList<FileTagEntry>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            Tag1Visibility = Visibility.Collapsed;
            Tag2Visibility = Visibility.Collapsed;
            Tag3Visibility = Visibility.Collapsed;
            return;
        }

        if (tags.Count >= 1)
        {
            Tag1Brush = new SolidColorBrush(ParseHexColor(tags[0].ColorHex));
            Tag1Visibility = Visibility.Visible;
        }
        else Tag1Visibility = Visibility.Collapsed;

        if (tags.Count >= 2)
        {
            Tag2Brush = new SolidColorBrush(ParseHexColor(tags[1].ColorHex));
            Tag2Visibility = Visibility.Visible;
        }
        else Tag2Visibility = Visibility.Collapsed;

        if (tags.Count >= 3)
        {
            Tag3Brush = new SolidColorBrush(ParseHexColor(tags[2].ColorHex));
            Tag3Visibility = Visibility.Visible;
        }
        else Tag3Visibility = Visibility.Collapsed;
    }

    public static Color ParseHexColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return Color.FromArgb(0xFF, 0x60, 0xA5, 0xFA);
        }

        var clean = hex.TrimStart('#');
        if (clean.Length == 6 &&
            byte.TryParse(clean[0..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(clean[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(clean[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            return Color.FromArgb(0xFF, r, g, b);
        }

        return Color.FromArgb(0xFF, 0x60, 0xA5, 0xFA);
    }

    public string ListMetaLine => IsDrive
        ? $"{TypeBadge} • {SizeDisplay}"
        : string.IsNullOrEmpty(SizeDisplay)
            ? $"{TypeBadge} • {ModifiedDisplay}"
            : $"{TypeBadge} • {SizeDisplay} • {ModifiedDisplay}";

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Reactive layout &amp; zoom metrics driven by UI Scale (80%–140%) and Thumbnail Size (100px–240px).
/// </summary>
public sealed class LayoutMetricsState : INotifyPropertyChanged
{
    private int _uiScalePercent = AppSettings.DefaultUiScalePercent;
    private int _thumbnailSizePx = AppSettings.DefaultThumbnailSizePx;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int UiScalePercent
    {
        get => _uiScalePercent;
        private set => SetField(ref _uiScalePercent, value);
    }

    public int ThumbnailSizePx
    {
        get => _thumbnailSizePx;
        private set => SetField(ref _thumbnailSizePx, value);
    }

    public double Scale => _uiScalePercent / 100.0;

    public double BodyFontSize => Math.Round(13.0 * Scale, 1);
    public double SmallFontSize => Math.Round(11.0 * Scale, 1);
    public double HeaderFontSize => Math.Round(15.0 * Scale, 1);
    public double SidebarGlyphSize => Math.Round(15.0 * Scale, 1);
    public GridLength SidebarColumnWidth => new(Math.Round(236.0 * Scale));
    public double ToolbarHeight => Math.Round(46.0 * Scale);

    public double GridCardWidth => _thumbnailSizePx + Math.Round(24 * Scale);
    public double GridCardHeight => _thumbnailSizePx + Math.Round(72 * Scale);
    public double GridThumbBoxSize => _thumbnailSizePx;
    public double GridFallbackGlyphSize => Math.Clamp(_thumbnailSizePx * 0.34, 28, 72);
    public double ListThumbBoxSize => Math.Clamp(Math.Round(30 * Scale), 24, 48);
    public double ListRowHeight => Math.Clamp(Math.Round(44 * Scale), 36, 64);

    public string UiScaleDisplay => $"{_uiScalePercent}%";
    public string ThumbnailSizeDisplay => $"{_thumbnailSizePx} px";

    public void Update(int uiScalePercent, int thumbnailSizePx)
    {
        int clampedScale = Math.Clamp(uiScalePercent, AppSettings.MinUiScalePercent, AppSettings.MaxUiScalePercent);
        int clampedThumb = Math.Clamp(thumbnailSizePx, AppSettings.MinThumbnailSizePx, AppSettings.MaxThumbnailSizePx);

        if (clampedScale == _uiScalePercent && clampedThumb == _thumbnailSizePx)
        {
            return;
        }

        _uiScalePercent = clampedScale;
        _thumbnailSizePx = clampedThumb;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
