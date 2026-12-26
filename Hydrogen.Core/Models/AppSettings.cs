namespace Hydrogen.Core.Models;

public sealed class AppSettings
{
    public const int MinUiScalePercent = 80;
    public const int MaxUiScalePercent = 140;
    public const int DefaultUiScalePercent = 100;

    public const int MinThumbnailSizePx = 100;
    public const int MaxThumbnailSizePx = 240;
    public const int DefaultThumbnailSizePx = 160;

    public const int MinPdfZoomPercent = 25;
    public const int MaxPdfZoomPercent = 300;
    public const int DefaultPdfZoomPercent = 100;
    public const int DefaultPdfZoomStepValue = 20;

    public AppTheme Theme { get; set; } = AppTheme.CosmicDark;
    public BackdropMode Backdrop { get; set; } = BackdropMode.Acrylic;
    public int UiScalePercent { get; set; } = DefaultUiScalePercent;
    public int ThumbnailSizePx { get; set; } = DefaultThumbnailSizePx;
    public ExplorerViewMode ViewMode { get; set; } = ExplorerViewMode.Grid;
    public AppLayoutMode LayoutMode { get; set; } = AppLayoutMode.Classic;
    public AnimationSpeedMode AnimationSpeed { get; set; } = AnimationSpeedMode.Smooth;
    public CursorEffectMode CursorEffect { get; set; } = CursorEffectMode.SpotlightGlow;
    public bool AutoWatchEnabled { get; set; } = true;
    public bool UltraFastMode { get; set; } = false;
    public bool UltraFastSkipThumbnails { get; set; } = true;
    public bool ShowPreviewPane { get; set; } = false;
    public int DefaultPdfZoom { get; set; } = DefaultPdfZoomPercent;
    public int PdfZoomStep { get; set; } = DefaultPdfZoomStepValue;
    public PdfReadingMode ReadingMode { get; set; } = PdfReadingMode.Normal;
    public string LastPath { get; set; } = FileSystemVirtualPaths.ThisPC;
    public string UiPhase { get; set; } = "v3-beta";
    public bool BetaInitialized { get; set; }
    public int RamLimitMb { get; set; } = 300;

    public AppSettings Clone() => new()
    {
        Theme = Theme,
        Backdrop = Backdrop,
        UiScalePercent = Math.Clamp(UiScalePercent, MinUiScalePercent, MaxUiScalePercent),
        ThumbnailSizePx = Math.Clamp(ThumbnailSizePx, MinThumbnailSizePx, MaxThumbnailSizePx),
        ViewMode = ViewMode,
        LayoutMode = LayoutMode,
        AnimationSpeed = AnimationSpeed,
        CursorEffect = CursorEffect,
        AutoWatchEnabled = AutoWatchEnabled,
        UltraFastMode = UltraFastMode,
        UltraFastSkipThumbnails = UltraFastSkipThumbnails,
        ShowPreviewPane = ShowPreviewPane,
        DefaultPdfZoom = Math.Clamp(DefaultPdfZoom, MinPdfZoomPercent, MaxPdfZoomPercent),
        PdfZoomStep = Math.Clamp(PdfZoomStep, 5, 50),
        ReadingMode = ReadingMode,
        LastPath = LastPath,
        UiPhase = string.Equals(UiPhase, "v2-classic", StringComparison.OrdinalIgnoreCase) ? "v2-classic" : "v3-beta",
        BetaInitialized = BetaInitialized,
        RamLimitMb = Math.Clamp(RamLimitMb, 200, 600)
    };
}

public static class FileSystemVirtualPaths
{
    public const string ThisPC = "THIS_PC";
    public const string TagFilterPrefix = "TAG://";
}
