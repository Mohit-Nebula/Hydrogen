namespace Hydrogen.Core.Models;

public sealed class PdfChapterFolder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public string Icon { get; set; } = "📘";
    public bool IsPinned { get; set; } = true;
    public int SortOrder { get; set; }
    public string CreatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
}

public sealed class PdfNoteEntry
{
    public string FilePath { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string UpdatedUtc { get; set; } = DateTime.UtcNow.ToString("O");
}

public sealed class UraniumDocsPreferences
{
    public string ThemeId { get; set; } = "mica-dark";
    public string AccentId { get; set; } = "uranium-cyan";
    public string BackdropMaterial { get; set; } = "mica";
    public int PopupBlurRadius { get; set; } = 22;
    public int GlassOpacity { get; set; } = 84;
    public bool PopupGlowEnabled { get; set; } = true;
    public int AutoHibernateSeconds { get; set; } = 30;
    public int RamLimitMb { get; set; } = 300;
    public int TileRenderThreshold { get; set; } = 150;
    public bool FsTimerAutoShow { get; set; } = true;
    public string FsTimerPosition { get; set; } = "top-right";
    public double FsTimerCustomX { get; set; } = -1;
    public double FsTimerCustomY { get; set; } = -1;
    public bool FsTimerCompact { get; set; }
    public bool FsTimerGhost { get; set; }
    public string UiPhase { get; set; } = "tools-hub";
    public bool BetaThemeInitialized { get; set; }
    public bool AutoReplaceAndRecycleOnExit { get; set; } = true;

    public UraniumDocsPreferences Clone() => new()
    {
        ThemeId = ThemeId,
        AccentId = AccentId,
        BackdropMaterial = BackdropMaterial,
        PopupBlurRadius = Math.Clamp(PopupBlurRadius, 0, 40),
        GlassOpacity = Math.Clamp(GlassOpacity, 55, 98),
        PopupGlowEnabled = PopupGlowEnabled,
        AutoHibernateSeconds = Math.Clamp(AutoHibernateSeconds, 0, 86400),
        RamLimitMb = Math.Clamp(RamLimitMb, 200, 600),
        TileRenderThreshold = Math.Clamp(TileRenderThreshold, 125, 200),
        FsTimerAutoShow = FsTimerAutoShow,
        FsTimerPosition = FsTimerPosition,
        FsTimerCustomX = double.IsFinite(FsTimerCustomX) ? FsTimerCustomX : -1,
        FsTimerCustomY = double.IsFinite(FsTimerCustomY) ? FsTimerCustomY : -1,
        FsTimerCompact = FsTimerCompact,
        FsTimerGhost = FsTimerGhost,
        UiPhase = UiPhase,
        BetaThemeInitialized = BetaThemeInitialized,
        AutoReplaceAndRecycleOnExit = AutoReplaceAndRecycleOnExit
    };
}
