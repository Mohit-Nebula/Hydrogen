using System.ComponentModel;
using System.Runtime.CompilerServices;
using Hydrogen.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace Hydrogen.Themes;

public sealed class ThemeState : INotifyPropertyChanged
{
    private ElementTheme _elementTheme = ElementTheme.Dark;
    private SolidColorBrush _windowBackground = new(Color.FromArgb(0xE0, 0x06, 0x0E, 0x1D));
    private SolidColorBrush _sidebarBackground = new(Color.FromArgb(0xE6, 0x0D, 0x19, 0x2E));
    private SolidColorBrush _toolbarBackground = new(Color.FromArgb(0xEB, 0x0D, 0x19, 0x2E));
    private SolidColorBrush _surfaceBackground = new(Color.FromArgb(0xE0, 0x0C, 0x17, 0x2B));
    private SolidColorBrush _cardBackground = new(Color.FromArgb(0xC7, 0x13, 0x22, 0x41));
    private SolidColorBrush _cardHoverBackground = new(Color.FromArgb(0xE6, 0x1D, 0x32, 0x5C));
    private SolidColorBrush _inputBackground = new(Color.FromArgb(0xAD, 0x07, 0x0F, 0x20));
    private SolidColorBrush _borderBrush = new(Color.FromArgb(0x33, 0x7D, 0xB9, 0xFF));
    private SolidColorBrush _accentBrush = new(Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8));
    private SolidColorBrush _secondaryAccentBrush = new(Color.FromArgb(0xFF, 0x25, 0x63, 0xEB));
    private SolidColorBrush _primaryText = new(Color.FromArgb(0xFF, 0xF1, 0xF5, 0xF9));
    private SolidColorBrush _secondaryText = new(Color.FromArgb(0xFF, 0xCB, 0xD5, 0xE1));
    private SolidColorBrush _mutedText = new(Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8));
    private SolidColorBrush _badgeBackground = new(Color.FromArgb(0x40, 0x38, 0xBD, 0xF8));
    private SolidColorBrush _badgeText = new(Color.FromArgb(0xFF, 0xBA, 0xE6, 0xFD));
    private SolidColorBrush _settingsPanelBackground = new(Color.FromArgb(0xF2, 0x0D, 0x19, 0x2E));
    private SolidColorBrush _ramDotBrush = new(Color.FromArgb(0xFF, 0x34, 0xD3, 0x99));
    private SolidColorBrush _specularRimBrush = new(Color.FromArgb(0x57, 0xFF, 0xFF, 0xFF));
    private SolidColorBrush _modalScrimBrush = new(Color.FromArgb(0xA3, 0x06, 0x14, 0x34));
    private Brush _primaryGradientBrush = CreateDiagonalGradient(
        Color.FromArgb(0xFF, 0x25, 0x63, 0xEB),
        Color.FromArgb(0xFF, 0x02, 0x84, 0xC7));
    private Brush _glassSheenBrush = CreateSheenGradient(0x1C, 0x06);
    private Brush _cardSheenBrush = CreateCardSheenGradient(0x12);
    private Brush _glowOrb1Brush = CreateOrbGradient(Color.FromArgb(0x52, 0x38, 0xBD, 0xF8));
    private Brush _glowOrb2Brush = CreateOrbGradient(Color.FromArgb(0x4A, 0x25, 0x63, 0xEB));
    private CornerRadius _shellCornerRadius = new(18);
    private CornerRadius _shellTopCornerRadius = new(18, 18, 0, 0);

    public event PropertyChangedEventHandler? PropertyChanged;

    public ElementTheme ElementTheme
    {
        get => _elementTheme;
        private set => SetField(ref _elementTheme, value);
    }

    public SolidColorBrush WindowBackground
    {
        get => _windowBackground;
        private set => SetField(ref _windowBackground, value);
    }

    public SolidColorBrush SidebarBackground
    {
        get => _sidebarBackground;
        private set => SetField(ref _sidebarBackground, value);
    }

    public SolidColorBrush ToolbarBackground
    {
        get => _toolbarBackground;
        private set => SetField(ref _toolbarBackground, value);
    }

    public SolidColorBrush SurfaceBackground
    {
        get => _surfaceBackground;
        private set => SetField(ref _surfaceBackground, value);
    }

    public SolidColorBrush CardBackground
    {
        get => _cardBackground;
        private set => SetField(ref _cardBackground, value);
    }

    public SolidColorBrush CardHoverBackground
    {
        get => _cardHoverBackground;
        private set => SetField(ref _cardHoverBackground, value);
    }

    public SolidColorBrush InputBackground
    {
        get => _inputBackground;
        private set => SetField(ref _inputBackground, value);
    }

    public SolidColorBrush BorderBrush
    {
        get => _borderBrush;
        private set => SetField(ref _borderBrush, value);
    }

    public SolidColorBrush AccentBrush
    {
        get => _accentBrush;
        private set => SetField(ref _accentBrush, value);
    }

    public SolidColorBrush SecondaryAccentBrush
    {
        get => _secondaryAccentBrush;
        private set => SetField(ref _secondaryAccentBrush, value);
    }

    public SolidColorBrush PrimaryText
    {
        get => _primaryText;
        private set => SetField(ref _primaryText, value);
    }

    public SolidColorBrush SecondaryText
    {
        get => _secondaryText;
        private set => SetField(ref _secondaryText, value);
    }

    public SolidColorBrush MutedText
    {
        get => _mutedText;
        private set => SetField(ref _mutedText, value);
    }

    public SolidColorBrush BadgeBackground
    {
        get => _badgeBackground;
        private set => SetField(ref _badgeBackground, value);
    }

    public SolidColorBrush BadgeText
    {
        get => _badgeText;
        private set => SetField(ref _badgeText, value);
    }

    public SolidColorBrush SettingsPanelBackground
    {
        get => _settingsPanelBackground;
        private set => SetField(ref _settingsPanelBackground, value);
    }

    public SolidColorBrush RamDotBrush
    {
        get => _ramDotBrush;
        set => SetField(ref _ramDotBrush, value);
    }

    public SolidColorBrush SpecularRimBrush
    {
        get => _specularRimBrush;
        private set => SetField(ref _specularRimBrush, value);
    }

    public SolidColorBrush ModalScrimBrush
    {
        get => _modalScrimBrush;
        private set => SetField(ref _modalScrimBrush, value);
    }

    public Brush PrimaryGradientBrush
    {
        get => _primaryGradientBrush;
        private set => SetField(ref _primaryGradientBrush, value);
    }

    public Brush GlassSheenBrush
    {
        get => _glassSheenBrush;
        private set => SetField(ref _glassSheenBrush, value);
    }

    public Brush CardSheenBrush
    {
        get => _cardSheenBrush;
        private set => SetField(ref _cardSheenBrush, value);
    }

    public Brush GlowOrb1Brush
    {
        get => _glowOrb1Brush;
        private set => SetField(ref _glowOrb1Brush, value);
    }

    public Brush GlowOrb2Brush
    {
        get => _glowOrb2Brush;
        private set => SetField(ref _glowOrb2Brush, value);
    }

    public CornerRadius ShellCornerRadius
    {
        get => _shellCornerRadius;
        private set => SetField(ref _shellCornerRadius, value);
    }

    public CornerRadius ShellTopCornerRadius
    {
        get => _shellTopCornerRadius;
        private set => SetField(ref _shellTopCornerRadius, value);
    }

    public void Apply(Window window, FrameworkElement rootElement, AppTheme theme, BackdropMode backdrop)
    {
        var palette = GetPalette(theme);
        bool isSolid = backdrop == BackdropMode.Off;
        bool isGlass = backdrop == BackdropMode.Acrylic;

        ApplyBackdrop(window, backdrop);

        ElementTheme = palette.ElementTheme;
        rootElement.RequestedTheme = palette.ElementTheme;

        byte winAlpha = isSolid ? (byte)0xFF : palette.WindowAlpha;
        byte panelAlpha = isSolid ? (byte)0xFF : palette.PanelAlpha;
        byte cardAlpha = isSolid ? (byte)0xFF : palette.CardAlpha;
        byte inputAlpha = isSolid ? (byte)0xFF : palette.InputAlpha;

        WindowBackground = new SolidColorBrush(WithAlpha(palette.WindowBase, winAlpha));
        SidebarBackground = new SolidColorBrush(WithAlpha(palette.PanelBase, panelAlpha));
        ToolbarBackground = new SolidColorBrush(WithAlpha(palette.PanelBase, (byte)Math.Min(255, panelAlpha + 6)));
        SurfaceBackground = new SolidColorBrush(WithAlpha(palette.SurfaceBase, panelAlpha));
        CardBackground = new SolidColorBrush(WithAlpha(palette.CardBase, cardAlpha));
        CardHoverBackground = new SolidColorBrush(WithAlpha(palette.CardHoverBase, isSolid ? (byte)0xFF : (byte)0xE8));
        InputBackground = new SolidColorBrush(WithAlpha(palette.InputBase, inputAlpha));
        BorderBrush = new SolidColorBrush(palette.Border);
        AccentBrush = new SolidColorBrush(palette.Accent);
        SecondaryAccentBrush = new SolidColorBrush(palette.SecondaryAccent);
        PrimaryText = new SolidColorBrush(palette.PrimaryText);
        SecondaryText = new SolidColorBrush(palette.SecondaryText);
        MutedText = new SolidColorBrush(palette.MutedText);
        BadgeBackground = new SolidColorBrush(palette.BadgeBg);
        BadgeText = new SolidColorBrush(palette.BadgeText);
        SettingsPanelBackground = new SolidColorBrush(WithAlpha(palette.PanelBase, isSolid ? (byte)0xFF : (byte)0xF0));

        bool isLight = palette.ElementTheme == ElementTheme.Light;
        SpecularRimBrush = new SolidColorBrush(Color.FromArgb(isLight ? (byte)0xB0 : (byte)0x57, 0xFF, 0xFF, 0xFF));
        ModalScrimBrush = new SolidColorBrush(isLight
            ? Color.FromArgb(0x78, 0x0A, 0x1E, 0x42)
            : Color.FromArgb(0xA3, 0x06, 0x14, 0x34));

        PrimaryGradientBrush = CreateDiagonalGradient(palette.SecondaryAccent, palette.Accent);
        GlassSheenBrush = CreateSheenGradient(isLight ? (byte)0x45 : (byte)0x1A, isLight ? (byte)0x14 : (byte)0x05);
        CardSheenBrush = CreateCardSheenGradient(isLight ? (byte)0x38 : (byte)0x11);
        GlowOrb1Brush = CreateOrbGradient(WithAlpha(palette.Accent, isLight ? (byte)0x42 : (byte)0x55));
        GlowOrb2Brush = CreateOrbGradient(WithAlpha(palette.SecondaryAccent, isLight ? (byte)0x34 : (byte)0x4C));

        double r = isGlass ? 18 : 16;
        ShellCornerRadius = new CornerRadius(r);
        ShellTopCornerRadius = new CornerRadius(r, r, 0, 0);

        ApplyTitleBarColors(window, palette);
    }

    private static Brush CreateDiagonalGradient(Color start, Color end)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        brush.GradientStops.Add(new GradientStop { Color = start, Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = end, Offset = 1.0 });
        return brush;
    }

    private static Brush CreateSheenGradient(byte topAlpha, byte midAlpha)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.15, 0),
            EndPoint = new Point(0.85, 1)
        };
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(topAlpha, 0xFF, 0xFF, 0xFF), Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(midAlpha, 0xFF, 0xFF, 0xFF), Offset = 0.38 });
        brush.GradientStops.Add(new GradientStop { Color = Colors.Transparent, Offset = 0.72 });
        return brush;
    }

    private static Brush CreateCardSheenGradient(byte topAlpha)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.18, 0),
            EndPoint = new Point(0.82, 1)
        };
        brush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(topAlpha, 0xFF, 0xFF, 0xFF), Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = Colors.Transparent, Offset = 0.52 });
        return brush;
    }

    private static Brush CreateOrbGradient(Color centerColor)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop { Color = centerColor, Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = WithAlpha(centerColor, (byte)(centerColor.A / 3)), Offset = 0.45 });
        brush.GradientStops.Add(new GradientStop { Color = WithAlpha(centerColor, 0x00), Offset = 1.0 });
        return brush;
    }

    private static void ApplyBackdrop(Window window, BackdropMode mode)
    {
        try
        {
            switch (mode)
            {
                case BackdropMode.Acrylic when DesktopAcrylicController.IsSupported():
                    if (window.SystemBackdrop is not DesktopAcrylicBackdrop)
                    {
                        window.SystemBackdrop = new DesktopAcrylicBackdrop();
                    }
                    break;
                case BackdropMode.Mica when MicaController.IsSupported():
                    if (window.SystemBackdrop is not MicaBackdrop)
                    {
                        window.SystemBackdrop = new MicaBackdrop();
                    }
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
            titleBar.ButtonPressedBackgroundColor = WithAlpha(palette.Accent, 0x55);
            titleBar.ButtonPressedForegroundColor = palette.PrimaryText;
        }
        catch
        {
            // Ignore on older shells without AppWindow.TitleBar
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

    private sealed record ThemePalette(
        ElementTheme ElementTheme,
        byte WindowAlpha,
        byte PanelAlpha,
        byte CardAlpha,
        byte InputAlpha,
        Color WindowBase,
        Color PanelBase,
        Color SurfaceBase,
        Color CardBase,
        Color CardHoverBase,
        Color InputBase,
        Color Border,
        Color Accent,
        Color SecondaryAccent,
        Color PrimaryText,
        Color SecondaryText,
        Color MutedText,
        Color BadgeBg,
        Color BadgeText);

    private static ThemePalette GetPalette(AppTheme theme) => theme switch
    {
        // Dark (Cosmic Navy — Default)
        AppTheme.CosmicDark => new ThemePalette(
            ElementTheme.Dark,
            WindowAlpha: 0xCF,
            PanelAlpha: 0xE6,
            CardAlpha: 0xC7,
            InputAlpha: 0xAD,
            WindowBase: Color.FromArgb(0xFF, 0x06, 0x0E, 0x1D),
            PanelBase: Color.FromArgb(0xFF, 0x0D, 0x19, 0x2E),
            SurfaceBase: Color.FromArgb(0xFF, 0x0C, 0x17, 0x2B),
            CardBase: Color.FromArgb(0xFF, 0x13, 0x22, 0x41),
            CardHoverBase: Color.FromArgb(0xFF, 0x1D, 0x32, 0x5C),
            InputBase: Color.FromArgb(0xFF, 0x07, 0x0F, 0x20),
            Border: Color.FromArgb(0x33, 0x7D, 0xB9, 0xFF),
            Accent: Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8),
            SecondaryAccent: Color.FromArgb(0xFF, 0x25, 0x63, 0xEB),
            PrimaryText: Color.FromArgb(0xFF, 0xF1, 0xF5, 0xF9),
            SecondaryText: Color.FromArgb(0xFF, 0xCB, 0xD5, 0xE1),
            MutedText: Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8),
            BadgeBg: Color.FromArgb(0x36, 0x38, 0xBD, 0xF8),
            BadgeText: Color.FromArgb(0xFF, 0xBA, 0xE6, 0xFD)),

        // Light (Crisp Frosted White)
        AppTheme.CrispLight => new ThemePalette(
            ElementTheme.Light,
            WindowAlpha: 0xCE,
            PanelAlpha: 0xE2,
            CardAlpha: 0xCC,
            InputAlpha: 0xBA,
            WindowBase: Color.FromArgb(0xFF, 0xE4, 0xEE, 0xFC),
            PanelBase: Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            SurfaceBase: Color.FromArgb(0xFF, 0xF8, 0xFB, 0xFF),
            CardBase: Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            CardHoverBase: Color.FromArgb(0xFF, 0xEC, 0xF3, 0xFE),
            InputBase: Color.FromArgb(0xFF, 0xF1, 0xF5, 0xF9),
            Border: Color.FromArgb(0x45, 0x02, 0x84, 0xC7),
            Accent: Color.FromArgb(0xFF, 0x02, 0x84, 0xC7),
            SecondaryAccent: Color.FromArgb(0xFF, 0x25, 0x63, 0xEB),
            PrimaryText: Color.FromArgb(0xFF, 0x0F, 0x17, 0x2A),
            SecondaryText: Color.FromArgb(0xFF, 0x33, 0x41, 0x55),
            MutedText: Color.FromArgb(0xFF, 0x64, 0x74, 0x8B),
            BadgeBg: Color.FromArgb(0xFF, 0xE0, 0xF2, 0xFE),
            BadgeText: Color.FromArgb(0xFF, 0x03, 0x69, 0xA1)),

        // Eye Comfort (Warm Sepia)
        AppTheme.EyeComfort => new ThemePalette(
            ElementTheme.Light,
            WindowAlpha: 0xD8,
            PanelAlpha: 0xEC,
            CardAlpha: 0xD8,
            InputAlpha: 0xC8,
            WindowBase: Color.FromArgb(0xFF, 0xED, 0xE3, 0xCF),
            PanelBase: Color.FromArgb(0xFF, 0xF9, 0xF2, 0xE5),
            SurfaceBase: Color.FromArgb(0xFF, 0xF7, 0xEF, 0xDF),
            CardBase: Color.FromArgb(0xFF, 0xF3, 0xE8, 0xD2),
            CardHoverBase: Color.FromArgb(0xFF, 0xE9, 0xD9, 0xBC),
            InputBase: Color.FromArgb(0xFF, 0xFF, 0xFB, 0xF2),
            Border: Color.FromArgb(0x4A, 0xB4, 0x53, 0x09),
            Accent: Color.FromArgb(0xFF, 0xB4, 0x53, 0x09),
            SecondaryAccent: Color.FromArgb(0xFF, 0xC2, 0x41, 0x0C),
            PrimaryText: Color.FromArgb(0xFF, 0x3B, 0x2F, 0x21),
            SecondaryText: Color.FromArgb(0xFF, 0x5C, 0x49, 0x34),
            MutedText: Color.FromArgb(0xFF, 0x7C, 0x67, 0x4E),
            BadgeBg: Color.FromArgb(0xFF, 0xFE, 0xF3, 0xC7),
            BadgeText: Color.FromArgb(0xFF, 0x92, 0x40, 0x0E)),

        // Deep Black (OLED)
        AppTheme.DeepBlack => new ThemePalette(
            ElementTheme.Dark,
            WindowAlpha: 0xEB,
            PanelAlpha: 0xEC,
            CardAlpha: 0xD2,
            InputAlpha: 0xC2,
            WindowBase: Color.FromArgb(0xFF, 0x00, 0x00, 0x00),
            PanelBase: Color.FromArgb(0xFF, 0x0D, 0x0E, 0x14),
            SurfaceBase: Color.FromArgb(0xFF, 0x0A, 0x0B, 0x10),
            CardBase: Color.FromArgb(0xFF, 0x12, 0x14, 0x1D),
            CardHoverBase: Color.FromArgb(0xFF, 0x1C, 0x1F, 0x2E),
            InputBase: Color.FromArgb(0xFF, 0x08, 0x09, 0x0D),
            Border: Color.FromArgb(0x3D, 0x81, 0x8C, 0xF8),
            Accent: Color.FromArgb(0xFF, 0x81, 0x8C, 0xF8),
            SecondaryAccent: Color.FromArgb(0xFF, 0x4F, 0x46, 0xE5),
            PrimaryText: Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFC),
            SecondaryText: Color.FromArgb(0xFF, 0xCB, 0xD5, 0xE1),
            MutedText: Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8),
            BadgeBg: Color.FromArgb(0x36, 0x81, 0x8C, 0xF8),
            BadgeText: Color.FromArgb(0xFF, 0xC7, 0xD2, 0xFE)),

        // Forest Slate (Calm Green)
        AppTheme.ForestSlate => new ThemePalette(
            ElementTheme.Dark,
            WindowAlpha: 0xD6,
            PanelAlpha: 0xE6,
            CardAlpha: 0xCC,
            InputAlpha: 0xB4,
            WindowBase: Color.FromArgb(0xFF, 0x0A, 0x17, 0x14),
            PanelBase: Color.FromArgb(0xFF, 0x14, 0x26, 0x21),
            SurfaceBase: Color.FromArgb(0xFF, 0x11, 0x21, 0x1C),
            CardBase: Color.FromArgb(0xFF, 0x19, 0x33, 0x2B),
            CardHoverBase: Color.FromArgb(0xFF, 0x22, 0x46, 0x3B),
            InputBase: Color.FromArgb(0xFF, 0x0B, 0x19, 0x15),
            Border: Color.FromArgb(0x3D, 0x34, 0xD3, 0x99),
            Accent: Color.FromArgb(0xFF, 0x34, 0xD3, 0x99),
            SecondaryAccent: Color.FromArgb(0xFF, 0x05, 0x96, 0x69),
            PrimaryText: Color.FromArgb(0xFF, 0xEC, 0xFD, 0xF5),
            SecondaryText: Color.FromArgb(0xFF, 0xA7, 0xF3, 0xD0),
            MutedText: Color.FromArgb(0xFF, 0x86, 0xB8, 0xA8),
            BadgeBg: Color.FromArgb(0x36, 0x34, 0xD3, 0x99),
            BadgeText: Color.FromArgb(0xFF, 0xA7, 0xF3, 0xD0)),

        _ => GetPalette(AppTheme.CosmicDark)
    };
}
