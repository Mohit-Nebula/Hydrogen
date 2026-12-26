using System.ComponentModel;
using System.Runtime.CompilerServices;
using Hydrogen.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace UraniumDocs.Themes;

public sealed class ThemeState : INotifyPropertyChanged
{
    private ElementTheme _elementTheme = ElementTheme.Dark;
    private SolidColorBrush _windowBackground = new(Color.FromArgb(0xDC, 0x14, 0x17, 0x1D));
    private SolidColorBrush _chromeBackground = new(Color.FromArgb(0xE0, 0x18, 0x1C, 0x24));
    private SolidColorBrush _sidebarBackground = new(Color.FromArgb(0xD2, 0x14, 0x18, 0x1F));
    private SolidColorBrush _toolbarBackground = new(Color.FromArgb(0xE0, 0x18, 0x1C, 0x24));
    private SolidColorBrush _canvasBackground = new(Color.FromArgb(0xFF, 0x0E, 0x11, 0x16));
    private SolidColorBrush _surfaceBackground = new(Color.FromArgb(0xB0, 0x1E, 0x24, 0x30));
    private SolidColorBrush _cardBackground = new(Color.FromArgb(0xA6, 0x22, 0x28, 0x34));
    private SolidColorBrush _cardHoverBackground = new(Color.FromArgb(0xD1, 0x30, 0x38, 0x48));
    private SolidColorBrush _borderBrush = new(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
    private SolidColorBrush _strongBorderBrush = new(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    private SolidColorBrush _accentBrush = new(Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8));
    private SolidColorBrush _accentSoftBrush = new(Color.FromArgb(0x29, 0x38, 0xBD, 0xF8));
    private SolidColorBrush _accentBorderBrush = new(Color.FromArgb(0x70, 0x38, 0xBD, 0xF8));
    private SolidColorBrush _accentTextOnBrush = new(Color.FromArgb(0xFF, 0x04, 0x13, 0x1C));
    private SolidColorBrush _primaryText = new(Color.FromArgb(0xFF, 0xF1, 0xF5, 0xF9));
    private SolidColorBrush _secondaryText = new(Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8));
    private SolidColorBrush _mutedText = new(Color.FromArgb(0xFF, 0x64, 0x74, 0x8B));
    private SolidColorBrush _settingsPanelBackground = new(Color.FromArgb(0xEB, 0x16, 0x1A, 0x23));
    private Brush _popoverBackground = new SolidColorBrush(Color.FromArgb(0xD6, 0x16, 0x1A, 0x23));
    private SolidColorBrush _popoverBorderBrush = new(Color.FromArgb(0x45, 0x38, 0xBD, 0xF8));
    private SolidColorBrush _ramDotBrush = new(Color.FromArgb(0xFF, 0x34, 0xD3, 0x99));
    private SolidColorBrush _subtleTintBackground = new(Color.FromArgb(0x14, 0xE5, 0x32, 0x2D));
    private bool _isLightTheme;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ElementTheme ElementTheme { get => _elementTheme; private set => SetField(ref _elementTheme, value); }
    public SolidColorBrush WindowBackground { get => _windowBackground; private set => SetField(ref _windowBackground, value); }
    public SolidColorBrush ChromeBackground { get => _chromeBackground; private set => SetField(ref _chromeBackground, value); }
    public SolidColorBrush SidebarBackground { get => _sidebarBackground; private set => SetField(ref _sidebarBackground, value); }
    public SolidColorBrush ToolbarBackground { get => _toolbarBackground; private set => SetField(ref _toolbarBackground, value); }
    public SolidColorBrush CanvasBackground { get => _canvasBackground; private set => SetField(ref _canvasBackground, value); }
    public SolidColorBrush SurfaceBackground { get => _surfaceBackground; private set => SetField(ref _surfaceBackground, value); }
    public SolidColorBrush CardBackground { get => _cardBackground; private set => SetField(ref _cardBackground, value); }
    public SolidColorBrush CardHoverBackground { get => _cardHoverBackground; private set => SetField(ref _cardHoverBackground, value); }
    public SolidColorBrush BorderBrush { get => _borderBrush; private set => SetField(ref _borderBrush, value); }
    public SolidColorBrush StrongBorderBrush { get => _strongBorderBrush; private set => SetField(ref _strongBorderBrush, value); }
    public SolidColorBrush AccentBrush { get => _accentBrush; private set => SetField(ref _accentBrush, value); }
    public SolidColorBrush AccentSoftBrush { get => _accentSoftBrush; private set => SetField(ref _accentSoftBrush, value); }
    public SolidColorBrush AccentBorderBrush { get => _accentBorderBrush; private set => SetField(ref _accentBorderBrush, value); }
    public SolidColorBrush AccentTextOnBrush { get => _accentTextOnBrush; private set => SetField(ref _accentTextOnBrush, value); }
    public SolidColorBrush PrimaryText { get => _primaryText; private set => SetField(ref _primaryText, value); }
    public SolidColorBrush SecondaryText { get => _secondaryText; private set => SetField(ref _secondaryText, value); }
    public SolidColorBrush MutedText { get => _mutedText; private set => SetField(ref _mutedText, value); }
    public SolidColorBrush SettingsPanelBackground { get => _settingsPanelBackground; private set => SetField(ref _settingsPanelBackground, value); }
    public Brush PopoverBackground { get => _popoverBackground; private set => SetField(ref _popoverBackground, value); }
    public SolidColorBrush PopoverBorderBrush { get => _popoverBorderBrush; private set => SetField(ref _popoverBorderBrush, value); }
    public SolidColorBrush RamDotBrush { get => _ramDotBrush; set => SetField(ref _ramDotBrush, value); }
    public SolidColorBrush SubtleTintBackground { get => _subtleTintBackground; private set => SetField(ref _subtleTintBackground, value); }
    public bool IsLightTheme { get => _isLightTheme; private set => SetField(ref _isLightTheme, value); }

    public void Apply(Window window, FrameworkElement rootElement, AppTheme theme, BackdropMode backdrop)
    {
        var prefs = new UraniumDocsPreferences
        {
            ThemeId = MapAppThemeToThemeId(theme),
            BackdropMaterial = MapBackdropToMaterial(backdrop)
        };
        Apply(window, rootElement, prefs);
    }

    public void Apply(Window window, FrameworkElement rootElement, UraniumDocsPreferences prefs)
    {
        var palette = GetPalette(prefs.ThemeId);
        var accent = GetAccent(prefs.AccentId);
        bool isSolid = string.Equals(prefs.BackdropMaterial, "solid", StringComparison.OrdinalIgnoreCase);

        ApplyBackdrop(window, prefs.BackdropMaterial);

        ElementTheme = palette.ElementTheme;
        rootElement.RequestedTheme = palette.ElementTheme;
        IsLightTheme = palette.ElementTheme == ElementTheme.Light;

        byte winAlpha = isSolid ? (byte)0xFF : palette.BackdropTintAlpha;
        byte chromeAlpha = isSolid ? (byte)0xFF : (byte)Math.Min(245, palette.BackdropTintAlpha + 22);
        byte sidebarAlpha = isSolid ? (byte)0xFF : (byte)Math.Min(240, palette.BackdropTintAlpha + 12);

        WindowBackground = new SolidColorBrush(WithAlpha(palette.WindowBase, winAlpha));
        ChromeBackground = new SolidColorBrush(WithAlpha(palette.ChromeBase, chromeAlpha));
        SidebarBackground = new SolidColorBrush(WithAlpha(palette.SidebarBase, sidebarAlpha));
        ToolbarBackground = new SolidColorBrush(WithAlpha(palette.ChromeBase, chromeAlpha));
        CanvasBackground = new SolidColorBrush(palette.CanvasBase);
        SurfaceBackground = new SolidColorBrush(WithAlpha(palette.CardBase, isSolid ? (byte)0xFF : (byte)0xB8));
        CardBackground = new SolidColorBrush(WithAlpha(palette.CardBase, isSolid ? (byte)0xFF : (byte)0xA6));
        CardHoverBackground = new SolidColorBrush(WithAlpha(palette.CardHoverBase, isSolid ? (byte)0xFF : (byte)0xD8));
        BorderBrush = new SolidColorBrush(palette.BorderHairline);
        StrongBorderBrush = new SolidColorBrush(palette.BorderStrong);

        AccentBrush = new SolidColorBrush(accent.Primary);
        AccentSoftBrush = new SolidColorBrush(WithAlpha(accent.Primary, IsLightTheme ? (byte)0x18 : (byte)0x2B));
        AccentBorderBrush = new SolidColorBrush(WithAlpha(accent.Primary, IsLightTheme ? (byte)0x55 : (byte)0x72));
        AccentTextOnBrush = new SolidColorBrush(accent.TextOn);
        SubtleTintBackground = new SolidColorBrush(WithAlpha(accent.Primary, IsLightTheme ? (byte)0x10 : (byte)0x1E));

        PrimaryText = new SolidColorBrush(palette.PrimaryText);
        SecondaryText = new SolidColorBrush(palette.SecondaryText);
        MutedText = new SolidColorBrush(palette.MutedText);

        double glassAlpha = isSolid ? 0.98 : Math.Clamp(prefs.GlassOpacity / 100.0, 0.55, 0.98);
        byte glassByte = (byte)Math.Clamp((int)Math.Round(glassAlpha * 255), 140, 252);
        int blurRadius = isSolid ? 0 : Math.Clamp(prefs.PopupBlurRadius, 0, 40);

        SettingsPanelBackground = new SolidColorBrush(WithAlpha(palette.PopoverRgb, glassByte));
        PopoverBackground = CreatePopoverBrush(palette.PopoverRgb, glassAlpha, blurRadius, isSolid);
        PopoverBorderBrush = new SolidColorBrush(prefs.PopupGlowEnabled
            ? WithAlpha(accent.Primary, 0x9E)
            : palette.BorderStrong);

        ApplyTitleBarColors(window, palette);
    }

    private static Brush CreatePopoverBrush(Color tintRgb, double glassAlpha, int blurRadius, bool isSolid)
    {
        if (isSolid || blurRadius <= 1)
        {
            byte solidAlpha = (byte)Math.Clamp((int)Math.Round(glassAlpha * 255), 140, 250);
            return new SolidColorBrush(WithAlpha(tintRgb, solidAlpha));
        }

        try
        {
            // Keep luminosity balanced (0.34..0.76) so Acrylic frosted blur stays visible and crisp along card edges.
            double blurNorm = Math.Clamp(blurRadius / 40.0, 0.0, 1.0);
            double tintOpacity = Math.Clamp(glassAlpha * 0.88, 0.45, 0.92);
            double luminosity = Math.Clamp(0.34 + (blurNorm * 0.42), 0.34, 0.78);
            return new AcrylicBrush
            {
                TintColor = tintRgb,
                TintOpacity = tintOpacity,
                TintLuminosityOpacity = luminosity,
                FallbackColor = WithAlpha(tintRgb, (byte)Math.Clamp((int)Math.Round(glassAlpha * 255), 185, 248))
            };
        }
        catch
        {
            byte fallbackAlpha = (byte)Math.Clamp((int)Math.Round(glassAlpha * 255), 160, 245);
            return new SolidColorBrush(WithAlpha(tintRgb, fallbackAlpha));
        }
    }

    public static string MapAppThemeToThemeId(AppTheme theme) => theme switch
    {
        AppTheme.CrispLight => "mica-light",
        AppTheme.DeepBlack => "pure-oled",
        AppTheme.EyeComfort => "warm-paper",
        AppTheme.ForestSlate => "emerald-study",
        _ => "mica-dark"
    };

    public static AppTheme MapThemeIdToAppTheme(string? themeId) => themeId?.ToLowerInvariant() switch
    {
        "ilovepdf-light" => AppTheme.CrispLight,
        "mica-light" => AppTheme.CrispLight,
        "pure-oled" => AppTheme.DeepBlack,
        "warm-paper" => AppTheme.EyeComfort,
        "emerald-study" => AppTheme.ForestSlate,
        _ => AppTheme.CosmicDark
    };

    public static string MapBackdropToMaterial(BackdropMode mode) => mode switch
    {
        BackdropMode.Acrylic => "acrylic",
        BackdropMode.Off => "solid",
        _ => "mica"
    };

    public static BackdropMode MapMaterialToBackdrop(string? material) => material?.ToLowerInvariant() switch
    {
        "acrylic" => BackdropMode.Acrylic,
        "solid" => BackdropMode.Off,
        _ => BackdropMode.Mica
    };

    private static void ApplyBackdrop(Window window, string? material)
    {
        try
        {
            switch (material?.ToLowerInvariant())
            {
                case "acrylic" when DesktopAcrylicController.IsSupported():
                    if (window.SystemBackdrop is not DesktopAcrylicBackdrop)
                        window.SystemBackdrop = new DesktopAcrylicBackdrop();
                    break;
                case "mica-alt" when MicaController.IsSupported():
                    if (window.SystemBackdrop is not MicaBackdrop altMica || altMica.Kind != MicaKind.BaseAlt)
                        window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                    break;
                case "mica" when MicaController.IsSupported():
                    if (window.SystemBackdrop is not MicaBackdrop baseMica || baseMica.Kind != MicaKind.Base)
                        window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                    break;
                default:
                    window.SystemBackdrop = null;
                    break;
            }
        }
        catch
        {
            window.SystemBackdrop = null;
        }
    }

    private static void ApplyTitleBarColors(Window window, ThemePalette palette)
    {
        try
        {
            var titleBar = window.AppWindow.TitleBar;
            titleBar.ExtendsContentIntoTitleBar = true;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            titleBar.ButtonForegroundColor = palette.PrimaryText;
            titleBar.ButtonInactiveForegroundColor = palette.MutedText;
            titleBar.ButtonHoverBackgroundColor = WithAlpha(palette.CardHoverBase, 0x90);
            titleBar.ButtonHoverForegroundColor = palette.PrimaryText;
            titleBar.ButtonPressedBackgroundColor = WithAlpha(palette.CardHoverBase, 0xC8);
            titleBar.ButtonPressedForegroundColor = palette.PrimaryText;
        }
        catch
        {
            // Ignore
        }
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    private sealed record AccentSwatch(Color Primary, Color TextOn);

    private static AccentSwatch GetAccent(string? accentId) => accentId?.ToLowerInvariant() switch
    {
        "ilovepdf-red" => new AccentSwatch(Color.FromArgb(0xFF, 0xE5, 0x32, 0x2D), Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
        "reactor-green" => new AccentSwatch(Color.FromArgb(0xFF, 0x22, 0xC5, 0x5E), Color.FromArgb(0xFF, 0x03, 0x17, 0x0A)),
        "cosmic-violet" => new AccentSwatch(Color.FromArgb(0xFF, 0xA7, 0x8B, 0xFA), Color.FromArgb(0xFF, 0x12, 0x06, 0x29)),
        "amber-gold" => new AccentSwatch(Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B), Color.FromArgb(0xFF, 0x1F, 0x11, 0x02)),
        "rose-pulse" => new AccentSwatch(Color.FromArgb(0xFF, 0xFB, 0x71, 0x85), Color.FromArgb(0xFF, 0x21, 0x05, 0x0A)),
        _ => new AccentSwatch(Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8), Color.FromArgb(0xFF, 0x04, 0x13, 0x1C))
    };

    private sealed record ThemePalette(
        ElementTheme ElementTheme,
        byte BackdropTintAlpha,
        Color WindowBase,
        Color ChromeBase,
        Color SidebarBase,
        Color CanvasBase,
        Color CardBase,
        Color CardHoverBase,
        Color PopoverRgb,
        Color BorderHairline,
        Color BorderStrong,
        Color PrimaryText,
        Color SecondaryText,
        Color MutedText);

    private static ThemePalette GetPalette(string? themeId) => themeId?.ToLowerInvariant() switch
    {
        "ilovepdf-light" => new ThemePalette(
            ElementTheme.Light, 0xFF,
            Color.FromArgb(0xFF, 0xF5, 0xF5, 0xFA),
            Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xFF, 0xE8, 0xE8, 0xEE),
            Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xFF, 0xFF, 0xF2, 0xF2),
            Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xFF, 0xE5, 0xE7, 0xEB),
            Color.FromArgb(0xFF, 0xD1, 0xD5, 0xDB),
            Color.FromArgb(0xFF, 0x16, 0x16, 0x1A),
            Color.FromArgb(0xFF, 0x4B, 0x55, 0x63),
            Color.FromArgb(0xFF, 0x6B, 0x72, 0x80)),

        "ilovepdf-dark" => new ThemePalette(
            ElementTheme.Dark, 0xF5,
            Color.FromArgb(0xFF, 0x11, 0x11, 0x15),
            Color.FromArgb(0xFF, 0x18, 0x18, 0x1E),
            Color.FromArgb(0xFF, 0x15, 0x15, 0x1B),
            Color.FromArgb(0xFF, 0x0B, 0x0B, 0x0F),
            Color.FromArgb(0xFF, 0x1D, 0x1D, 0x24),
            Color.FromArgb(0xFF, 0x2B, 0x1F, 0x21),
            Color.FromArgb(0xFF, 0x1A, 0x1A, 0x22),
            Color.FromArgb(0xFF, 0x2A, 0x2A, 0x35),
            Color.FromArgb(0xFF, 0x3E, 0x3E, 0x4E),
            Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFC),
            Color.FromArgb(0xFF, 0xB4, 0xB4, 0xC2),
            Color.FromArgb(0xFF, 0x85, 0x85, 0x99)),

        "mica-light" => new ThemePalette(
            ElementTheme.Light, 0xCA,
            Color.FromArgb(0xFF, 0xEE, 0xF2, 0xF7),
            Color.FromArgb(0xFF, 0xF7, 0xF9, 0xFC),
            Color.FromArgb(0xFF, 0xF1, 0xF5, 0xFA),
            Color.FromArgb(0xFF, 0xDC, 0xE3, 0xEC),
            Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xFF, 0xE2, 0xE8, 0xF0),
            Color.FromArgb(0xFF, 0xFA, 0xFC, 0xFF),
            Color.FromArgb(0x18, 0x0F, 0x17, 0x2A),
            Color.FromArgb(0x2B, 0x0F, 0x17, 0x2A),
            Color.FromArgb(0xFF, 0x0F, 0x17, 0x2A),
            Color.FromArgb(0xFF, 0x47, 0x55, 0x69),
            Color.FromArgb(0xFF, 0x64, 0x74, 0x8B)),

        "pure-oled" => new ThemePalette(
            ElementTheme.Dark, 0xEC,
            Color.FromArgb(0xFF, 0x00, 0x00, 0x00),
            Color.FromArgb(0xFF, 0x0A, 0x0A, 0x0C),
            Color.FromArgb(0xFF, 0x07, 0x07, 0x09),
            Color.FromArgb(0xFF, 0x03, 0x03, 0x04),
            Color.FromArgb(0xFF, 0x14, 0x14, 0x18),
            Color.FromArgb(0xFF, 0x20, 0x20, 0x26),
            Color.FromArgb(0xFF, 0x0A, 0x0A, 0x0E),
            Color.FromArgb(0x1D, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xFF, 0xA1, 0xA1, 0xAA),
            Color.FromArgb(0xFF, 0x71, 0x71, 0x7A)),

        "warm-paper" => new ThemePalette(
            ElementTheme.Light, 0xD4,
            Color.FromArgb(0xFF, 0xF4, 0xEC, 0xDC),
            Color.FromArgb(0xFF, 0xFA, 0xF4, 0xE8),
            Color.FromArgb(0xFF, 0xF5, 0xEE, 0xE0),
            Color.FromArgb(0xFF, 0xE8, 0xDE, 0xC8),
            Color.FromArgb(0xFF, 0xFF, 0xFB, 0xF3),
            Color.FromArgb(0xFF, 0xF2, 0xE8, 0xD2),
            Color.FromArgb(0xFF, 0xFC, 0xF6, 0xEC),
            Color.FromArgb(0x20, 0x78, 0x35, 0x0F),
            Color.FromArgb(0x38, 0x78, 0x35, 0x0F),
            Color.FromArgb(0xFF, 0x29, 0x25, 0x24),
            Color.FromArgb(0xFF, 0x57, 0x53, 0x4E),
            Color.FromArgb(0xFF, 0x78, 0x71, 0x6C)),

        "emerald-study" => new ThemePalette(
            ElementTheme.Dark, 0xBA,
            Color.FromArgb(0xFF, 0x06, 0x16, 0x12),
            Color.FromArgb(0xFF, 0x09, 0x1E, 0x18),
            Color.FromArgb(0xFF, 0x07, 0x19, 0x14),
            Color.FromArgb(0xFF, 0x04, 0x10, 0x0D),
            Color.FromArgb(0xFF, 0x10, 0x30, 0x27),
            Color.FromArgb(0xFF, 0x18, 0x42, 0x36),
            Color.FromArgb(0xFF, 0x09, 0x20, 0x1A),
            Color.FromArgb(0x1D, 0xA7, 0xF3, 0xD0),
            Color.FromArgb(0x38, 0xA7, 0xF3, 0xD0),
            Color.FromArgb(0xFF, 0xEC, 0xFD, 0xF5),
            Color.FromArgb(0xFF, 0xA7, 0xF3, 0xD0),
            Color.FromArgb(0xFF, 0x6E, 0xE7, 0xB7)),

        "deep-cosmos" => new ThemePalette(
            ElementTheme.Dark, 0xBE,
            Color.FromArgb(0xFF, 0x0C, 0x08, 0x1A),
            Color.FromArgb(0xFF, 0x13, 0x0D, 0x28),
            Color.FromArgb(0xFF, 0x10, 0x0A, 0x22),
            Color.FromArgb(0xFF, 0x08, 0x05, 0x12),
            Color.FromArgb(0xFF, 0x22, 0x18, 0x42),
            Color.FromArgb(0xFF, 0x30, 0x22, 0x5C),
            Color.FromArgb(0xFF, 0x15, 0x0E, 0x2C),
            Color.FromArgb(0x22, 0xD8, 0xB4, 0xFE),
            Color.FromArgb(0x3E, 0xD8, 0xB4, 0xFE),
            Color.FromArgb(0xFF, 0xFA, 0xF5, 0xFF),
            Color.FromArgb(0xFF, 0xC4, 0xB5, 0xFD),
            Color.FromArgb(0xFF, 0x9B, 0x88, 0xC9)),

        _ => new ThemePalette(
            ElementTheme.Dark, 0xBA,
            Color.FromArgb(0xFF, 0x14, 0x17, 0x1D),
            Color.FromArgb(0xFF, 0x18, 0x1C, 0x24),
            Color.FromArgb(0xFF, 0x14, 0x18, 0x1F),
            Color.FromArgb(0xFF, 0x0E, 0x11, 0x16),
            Color.FromArgb(0xFF, 0x22, 0x28, 0x34),
            Color.FromArgb(0xFF, 0x30, 0x38, 0x48),
            Color.FromArgb(0xFF, 0x16, 0x1A, 0x23),
            Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xFF, 0xF1, 0xF5, 0xF9),
            Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8),
            Color.FromArgb(0xFF, 0x64, 0x74, 0x8B))
    };
}
