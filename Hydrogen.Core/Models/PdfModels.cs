using System.Buffers;

namespace Hydrogen.Core.Models;

public sealed class PdfReadingState
{
    public string FilePath { get; set; } = string.Empty;
    public int LastPageIndex { get; set; }
    public int ZoomPercent { get; set; } = 100;
    public PdfZoomMode ZoomMode { get; set; } = PdfZoomMode.FitWidth;
    public double ScrollOffsetY { get; set; }
    public double ScrollOffsetRatio { get; set; }
    public int TotalPages { get; set; }
    public string LastOpenedUtc { get; set; } = string.Empty;

    public string FileName => Path.GetFileName(FilePath);
    public string DirectoryDisplay => Path.GetDirectoryName(FilePath) ?? string.Empty;
    public double ProgressPercent => TotalPages > 0
        ? Math.Clamp(Math.Round(((LastPageIndex + 1) * 100.0) / TotalPages, 1), 0, 100)
        : 0;
    public string ResumeBadge => TotalPages > 0
        ? $"Page {LastPageIndex + 1} / {TotalPages}"
        : $"Page {LastPageIndex + 1}";
}

public sealed class PdfBookmarkEntry
{
    public long Id { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public int PageIndex { get; set; }
    public string Title { get; set; } = string.Empty;
    public string CreatedUtc { get; set; } = string.Empty;

    public string PageLabel => $"Page {PageIndex + 1}";
}

public sealed class PdfTocEntry
{
    public string Title { get; set; } = string.Empty;
    public int PageIndex { get; set; }
    public int Depth { get; set; }
    public List<PdfTocEntry> Children { get; } = new();

    public string IndentedTitle => Depth <= 0 ? Title : $"{new string(' ', Depth * 3)}• {Title}";
    public string PageLabel => PageIndex >= 0 ? $"p.{PageIndex + 1}" : string.Empty;
}

public readonly record struct PdfNormalizedRect(double Left, double Top, double Right, double Bottom);

public readonly record struct PdfUserRect(float Left, float Top, float Right, float Bottom);

public readonly record struct PdfQuadPoints(
    float X1, float Y1,
    float X2, float Y2,
    float X3, float Y3,
    float X4, float Y4);

public sealed class PdfTextSelectionResult
{
    public int PageIndex { get; set; }
    public int StartCharIndex { get; set; }
    public int EndCharIndex { get; set; }
    public string SelectedText { get; set; } = string.Empty;
    public List<PdfNormalizedRect> NormalizedRects { get; set; } = new();
    public List<PdfQuadPoints> UserQuads { get; set; } = new();
    public PdfUserRect UserBounds { get; set; }
}

public sealed class PdfAnnotationItem
{
    public string Key { get; set; } = string.Empty;
    public int PageIndex { get; set; }
    public int AnnotIndex { get; set; }
    public int Subtype { get; set; }
    public string SubtypeLabel { get; set; } = string.Empty;
    public PdfNormalizedRect NormalizedRect { get; set; }
    public PdfUserRect UserRect { get; set; }
    public List<PdfNormalizedRect> NormalizedQuads { get; set; } = new();
    public string Contents { get; set; } = string.Empty;
    public byte R { get; set; }
    public byte G { get; set; }
    public byte B { get; set; }
    public byte A { get; set; } = 255;

    public string PageLabel => $"p.{PageIndex + 1}";
    public string PreviewText => string.IsNullOrWhiteSpace(Contents)
        ? $"{SubtypeLabel} on page {PageIndex + 1}"
        : Contents.Trim();
}

public sealed class PdfAnnotationColor
{
    public string Name { get; set; } = string.Empty;
    public byte R { get; set; }
    public byte G { get; set; }
    public byte B { get; set; }
    public byte HighlightAlpha { get; set; } = 115;
    public byte InkAlpha { get; set; } = 255;

    public static IReadOnlyList<PdfAnnotationColor> DefaultPalette { get; } = new[]
    {
        new PdfAnnotationColor { Name = "Yellow", R = 0xFD, G = 0xE0, B = 0x47, HighlightAlpha = 115, InkAlpha = 235 },
        new PdfAnnotationColor { Name = "Green", R = 0x4A, G = 0xDE, B = 0x80, HighlightAlpha = 110, InkAlpha = 235 },
        new PdfAnnotationColor { Name = "Pink", R = 0xF4, G = 0x72, B = 0xB6, HighlightAlpha = 115, InkAlpha = 235 },
        new PdfAnnotationColor { Name = "Blue", R = 0x60, G = 0xA5, B = 0xFA, HighlightAlpha = 115, InkAlpha = 235 },
        new PdfAnnotationColor { Name = "Crimson", R = 0xEF, G = 0x44, B = 0x44, HighlightAlpha = 115, InkAlpha = 245 },
        new PdfAnnotationColor { Name = "Ink Slate", R = 0x1E, G = 0x29, B = 0x3B, HighlightAlpha = 140, InkAlpha = 255 }
    };
}

public sealed class PdfSearchMatch
{
    public int PageIndex { get; set; }
    public int CharIndex { get; set; }
    public int CharCount { get; set; }
    public List<PdfNormalizedRect> Rects { get; set; } = new();
}

public sealed class PdfContentSearchResult
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public int PageIndex { get; set; }
    public int PageCount { get; set; }
    public string Snippet { get; set; } = string.Empty;

    public string PageLabel => PageCount > 0 ? $"Page {PageIndex + 1} / {PageCount}" : $"Page {PageIndex + 1}";
    public string DirectoryDisplay => Path.GetDirectoryName(FilePath) ?? string.Empty;
}

public sealed class IpcBridgeMessage
{
    public string Action { get; set; } = string.Empty;
    public string[] Paths { get; set; } = Array.Empty<string>();
    public int? TargetPageIndex { get; set; }
    public string? SearchQuery { get; set; }
    public string? Theme { get; set; }
    public string? Backdrop { get; set; }
}

/// <summary>
/// Disposable BGRA32 rendered PDF bitmap buffer backed by ArrayPool&lt;byte&gt;.Shared.
/// </summary>
public sealed class PdfRenderedBitmap : IDisposable
{
    private byte[]? _buffer;
    private int _disposed;

    public PdfRenderedBitmap(
        int width,
        int height,
        int fullPageWidthPx,
        int fullPageHeightPx,
        int clipLeftPx,
        int clipTopPx,
        bool isViewportTile,
        byte[] pooledBuffer,
        int dataLength)
    {
        Width = width;
        Height = height;
        FullPageWidthPx = fullPageWidthPx;
        FullPageHeightPx = fullPageHeightPx;
        ClipLeftPx = clipLeftPx;
        ClipTopPx = clipTopPx;
        IsViewportTile = isViewportTile;
        _buffer = pooledBuffer;
        DataLength = dataLength;
    }

    public int Width { get; }
    public int Height { get; }
    public int FullPageWidthPx { get; }
    public int FullPageHeightPx { get; }
    public int ClipLeftPx { get; }
    public int ClipTopPx { get; }
    public bool IsViewportTile { get; }
    public int DataLength { get; }

    public ReadOnlySpan<byte> Pixels
    {
        get
        {
            var buf = Volatile.Read(ref _buffer);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0 || buf is null, this);
            return buf.AsSpan(0, DataLength);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            var buf = Interlocked.Exchange(ref _buffer, null);
            if (buf is not null)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }
}
