using System.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using UraniumDocs.Themes;
using Windows.UI;

namespace UraniumDocs.Models;

public sealed class BetaToolCardItem : INotifyPropertyChanged
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Category { get; set; } = "Organize"; // Organize | Convert | Edit | View
    public string Glyph { get; set; } = "\uE8A5";
    public string BadgeText { get; set; } = string.Empty;
    public Color IconBgColor { get; set; } = Color.FromArgb(0xFF, 0xE5, 0x32, 0x2D);
    public Color IconTintSoftColor { get; set; } = Color.FromArgb(0x1C, 0xE5, 0x32, 0x2D);
    public ThemeState? Theme { get; set; }

    public SolidColorBrush IconBgBrush => new(IconBgColor);
    public SolidColorBrush IconTintSoftBrush => new(IconTintSoftColor);
    public SolidColorBrush IconFgBrush => new(Colors.White);
    public Visibility BadgeVisibility => string.IsNullOrWhiteSpace(BadgeText) ? Visibility.Collapsed : Visibility.Visible;

    public Brush CardBackground => Theme?.CardBackground ?? new SolidColorBrush(Colors.White);
    public Brush CardBorderBrush => Theme?.BorderBrush ?? new SolidColorBrush(Color.FromArgb(0xFF, 0xE5, 0xE7, 0xEB));
    public Brush TitleBrush => Theme?.PrimaryText ?? new SolidColorBrush(Colors.Black);
    public Brush DescBrush => Theme?.MutedText ?? new SolidColorBrush(Colors.Gray);

    public void RefreshThemeBindings()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBackground)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBorderBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TitleBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DescBrush)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class BetaToolFileEntry : INotifyPropertyChanged
{
    private int _orderIndex;
    private int _pageCount;

    public string FilePath { get; set; } = string.Empty;
    public string FileName => Path.GetFileName(FilePath);
    public string DirectoryDisplay => Path.GetDirectoryName(FilePath) ?? string.Empty;
    public ThemeState? Theme { get; set; }

    public int OrderIndex
    {
        get => _orderIndex;
        set
        {
            if (_orderIndex != value)
            {
                _orderIndex = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OrderIndex)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OrderLabel)));
            }
        }
    }

    public int PageCount
    {
        get => _pageCount;
        set
        {
            if (_pageCount != value)
            {
                _pageCount = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PageCount)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MetaLabel)));
            }
        }
    }

    public string OrderLabel => $"{OrderIndex + 1}";
    public string MetaLabel => PageCount > 0 ? $"{PageCount} page(s) • {DirectoryDisplay}" : DirectoryDisplay;

    public event PropertyChangedEventHandler? PropertyChanged;
}
