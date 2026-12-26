using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;

namespace Hydrogen.Core.Services;

/// <summary>
/// Thread-safe, low-RAM PDFium engine for Uranium Docs.
/// Caps PDFium rendering concurrency via SemaphoreSlim(1, 1), supports CancellationToken,
/// viewport-only matrix tile rendering above 150% zoom, bounded 30-thumbnail LRU cache,
/// and deterministic FPDF_CloseDocument / FPDF_ClosePage / FPDFBitmap_Destroy cleanup.
/// </summary>
public sealed class PdfiumService : IDisposable
{
    public const int MaxThumbnailCacheItems = 30;
    internal static readonly SemaphoreSlim GlobalPdfGate = new(1, 1);
    private static readonly object LibraryInitLock = new();
    private static bool _libraryInitialized;
    private static int _activeInstances;

    private readonly SemaphoreSlim _pdfGate = GlobalPdfGate;
    private readonly object _thumbCacheLock = new();
    private readonly Dictionary<ThumbKey, LinkedListNode<ThumbCacheEntry>> _thumbMap = new();
    private readonly LinkedList<ThumbCacheEntry> _thumbLru = new();
    private bool _disposed;

    public PdfiumService()
    {
        AcquireLibrary();
    }

    public static void AcquireLibrary()
    {
        lock (LibraryInitLock)
        {
            if (!_libraryInitialized)
            {
                var config = new PdfiumNative.FPDF_LIBRARY_CONFIG
                {
                    version = 2,
                    m_pUserFontPaths = IntPtr.Zero,
                    m_pIsolate = IntPtr.Zero,
                    m_v8EmbedderSlot = 0
                };
                PdfiumNative.FPDF_InitLibraryWithConfig(ref config);
                _libraryInitialized = true;
            }
            _activeInstances++;
        }
    }

    public static void ReleaseLibrary()
    {
        lock (LibraryInitLock)
        {
            _activeInstances = Math.Max(0, _activeInstances - 1);
            if (_activeInstances == 0 && _libraryInitialized)
            {
                PdfiumNative.FPDF_DestroyLibrary();
                _libraryInitialized = false;
            }
        }
    }

    public async Task<(IntPtr DocumentHandle, int PageCount, float FirstPageWidthPt, float FirstPageHeightPt)> OpenDocumentAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                IntPtr doc = PdfiumNative.FPDF_LoadDocument(filePath, null);
                if (doc == IntPtr.Zero)
                {
                    uint err = PdfiumNative.FPDF_GetLastError();
                    throw new IOException($"Failed to open PDF (PDFium error {err}): {Path.GetFileName(filePath)}");
                }

                int count = PdfiumNative.FPDF_GetPageCount(doc);
                float w = 595f, h = 842f;
                if (count > 0 && PdfiumNative.FPDF_GetPageSizeByIndexF(doc, 0, out var sz) != 0)
                {
                    w = sz.width;
                    h = sz.height;
                }
                return (doc, count, w, h);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task CloseDocumentAsync(IntPtr docHandle)
    {
        if (docHandle == IntPtr.Zero)
        {
            return;
        }

        await _pdfGate.WaitAsync().ConfigureAwait(false);
        try
        {
            PdfiumNative.FPDF_CloseDocument(docHandle);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public void CloseDocumentSync(IntPtr docHandle)
    {
        if (_disposed || docHandle == IntPtr.Zero)
        {
            return;
        }

        _pdfGate.Wait();
        try
        {
            PdfiumNative.FPDF_CloseDocument(docHandle);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<(float WidthPt, float HeightPt)> GetPageSizeAsync(
        IntPtr docHandle,
        int pageIndex,
        CancellationToken cancellationToken = default)
    {
        if (docHandle == IntPtr.Zero) return (595f, 842f);

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (PdfiumNative.FPDF_GetPageSizeByIndexF(docHandle, pageIndex, out var sz) != 0)
            {
                return (sz.width, sz.height);
            }
            return (595f, 842f);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<List<(float WidthPt, float HeightPt)>> GetAllPageSizesAsync(
        IntPtr docHandle,
        int pageCount,
        CancellationToken cancellationToken = default)
    {
        var list = new List<(float WidthPt, float HeightPt)>(Math.Max(0, pageCount));
        if (docHandle == IntPtr.Zero || pageCount <= 0) return list;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                for (int i = 0; i < pageCount; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (PdfiumNative.FPDF_GetPageSizeByIndexF(docHandle, i, out var sz) != 0)
                    {
                        list.Add((Math.Max(72f, sz.width), Math.Max(72f, sz.height)));
                    }
                    else
                    {
                        list.Add((595f, 842f));
                    }
                }
                return list;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    /// <summary>
    /// Renders either the full page (zoom &lt;= 150%) or ONLY the visible viewport rectangle (zoom &gt; 150%)
    /// into a pooled BGRA32 buffer.
    /// </summary>
    public async Task<PdfRenderedBitmap?> RenderPageAsync(
        IntPtr docHandle,
        int pageIndex,
        int fullPageWidthPx,
        int fullPageHeightPx,
        int clipLeftPx,
        int clipTopPx,
        int clipWidthPx,
        int clipHeightPx,
        bool viewportTileOnly,
        PdfReadingMode readingMode,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero)
        {
            return null;
        }

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return RenderPageCore(
                    docHandle,
                    pageIndex,
                    fullPageWidthPx,
                    fullPageHeightPx,
                    clipLeftPx,
                    clipTopPx,
                    clipWidthPx,
                    clipHeightPx,
                    viewportTileOnly,
                    readingMode,
                    cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    private static PdfRenderedBitmap? RenderPageCore(
        IntPtr docHandle,
        int pageIndex,
        int fullPageWidthPx,
        int fullPageHeightPx,
        int clipLeftPx,
        int clipTopPx,
        int clipWidthPx,
        int clipHeightPx,
        bool viewportTileOnly,
        PdfReadingMode readingMode,
        CancellationToken ct)
    {
        IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
        if (page == IntPtr.Zero)
        {
            return null;
        }

        IntPtr pdfBitmap = IntPtr.Zero;
        byte[]? pooled = null;
        bool returnedToCaller = false;

        try
        {
            ct.ThrowIfCancellationRequested();

            float pageWPt = Math.Max(1f, PdfiumNative.FPDF_GetPageWidthF(page));
            float pageHPt = Math.Max(1f, PdfiumNative.FPDF_GetPageHeightF(page));

            int targetW = Math.Clamp(viewportTileOnly ? clipWidthPx : fullPageWidthPx, 16, 4096);
            int targetH = Math.Clamp(viewportTileOnly ? clipHeightPx : fullPageHeightPx, 16, 4096);
            int stride = targetW * 4;
            int byteLength = checked(stride * targetH);

            pooled = ArrayPool<byte>.Shared.Rent(byteLength);

            unsafe
            {
                fixed (byte* ptr = pooled)
                {
                    pdfBitmap = PdfiumNative.FPDFBitmap_CreateEx(
                        targetW,
                        targetH,
                        PdfiumNative.FPDFBitmap_BGRA,
                        (IntPtr)ptr,
                        stride);

                    if (pdfBitmap == IntPtr.Zero)
                    {
                        return null;
                    }

                    PdfiumNative.FPDFBitmap_FillRect(pdfBitmap, 0, 0, targetW, targetH, 0xFFFFFFFF);

                    const int flags = PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_LCD_TEXT;

                    if (!viewportTileOnly)
                    {
                        PdfiumNative.FPDF_RenderPageBitmap(
                            pdfBitmap,
                            page,
                            0,
                            0,
                            targetW,
                            targetH,
                            0,
                            flags);
                    }
                    else
                    {
                        var matrix = BuildTileTransformMatrix(
                            pageWPt,
                            pageHPt,
                            fullPageWidthPx,
                            fullPageHeightPx,
                            clipLeftPx,
                            clipTopPx);

                        var clip = new PdfiumNative.FS_RECTF
                        {
                            left = 0f,
                            top = 0f,
                            right = targetW,
                            bottom = targetH
                        };

                        PdfiumNative.FPDF_RenderPageBitmapWithMatrix(
                            pdfBitmap,
                            page,
                            ref matrix,
                            ref clip,
                            flags);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            ApplyReadingModeTint(pooled, byteLength, readingMode);

            returnedToCaller = true;
            return new PdfRenderedBitmap(
                targetW,
                targetH,
                fullPageWidthPx,
                fullPageHeightPx,
                viewportTileOnly ? clipLeftPx : 0,
                viewportTileOnly ? clipTopPx : 0,
                viewportTileOnly,
                pooled,
                byteLength);
        }
        finally
        {
            if (pdfBitmap != IntPtr.Zero)
            {
                PdfiumNative.FPDFBitmap_Destroy(pdfBitmap);
            }

            PdfiumNative.FPDF_ClosePage(page);

            if (!returnedToCaller && pooled is not null)
            {
                ArrayPool<byte>.Shared.Return(pooled);
            }
        }
    }

    private static void ApplyReadingModeTint(byte[] bgra, int length, PdfReadingMode mode)
    {
        if (mode == PdfReadingMode.Normal)
        {
            return;
        }

        if (mode == PdfReadingMode.NightDark || mode == PdfReadingMode.NightDarkWarm)
        {
            // Smooth dark slate inversion (#141820 background, #E6EBF2 text)
            for (int i = 0; i < length; i += 4)
            {
                byte b = bgra[i];
                byte g = bgra[i + 1];
                byte r = bgra[i + 2];

                byte invB = (byte)(238 - (b * 206 / 255));
                byte invG = (byte)(233 - (g * 209 / 255));
                byte invR = (byte)(228 - (r * 208 / 255));

                if (mode == PdfReadingMode.NightDarkWarm)
                {
                    invB = (byte)(invB * 195 / 255);
                    invG = (byte)(invG * 232 / 255);
                }

                bgra[i] = invB;
                bgra[i + 1] = invG;
                bgra[i + 2] = invR;
            }
        }
        else if (mode == PdfReadingMode.EyeComfortSepia)
        {
            for (int i = 0; i < length; i += 4)
            {
                bgra[i] = (byte)(bgra[i] * 202 / 255);     // B
                bgra[i + 1] = (byte)(bgra[i + 1] * 234 / 255); // G
                bgra[i + 2] = (byte)(bgra[i + 2] * 246 / 255); // R
            }
        }
    }

    /// <summary>
    /// Low-res sidebar thumbnail with bounded 30-item LRU cache.
    /// Caller receives a fresh ref-counted or cloned lease? Actually returns a disposable copy or lease;
    /// keeping 30 small thumbnails (~120x160x4 = 76 KB -> ~2.2 MB max!)
    /// </summary>
    public async Task<PdfRenderedBitmap?> RenderSidebarThumbnailAsync(
        string filePath,
        IntPtr docHandle,
        int pageIndex,
        int maxWidthPx = 120,
        PdfReadingMode mode = PdfReadingMode.Normal,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return null;

        var key = new ThumbKey(filePath, pageIndex, mode);
        if (TryCopyCachedThumbnail(key, out var cachedCopy))
        {
            return cachedCopy;
        }

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryCopyCachedThumbnail(key, out cachedCopy))
            {
                return cachedCopy;
            }

            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (PdfiumNative.FPDF_GetPageSizeByIndexF(docHandle, pageIndex, out var sz) == 0)
                {
                    return null;
                }

                float aspect = sz.height / Math.Max(1f, sz.width);
                int w = Math.Clamp(maxWidthPx, 48, 160);
                int h = Math.Clamp((int)Math.Round(w * aspect), 48, 260);

                var rendered = RenderPageCore(docHandle, pageIndex, w, h, 0, 0, w, h, false, mode, cancellationToken);
                if (rendered is null)
                {
                    return null;
                }

                // Clone before storing in LRU so EvictThumbnailCache/ClearThumbnailCache cannot dispose 'rendered' mid-clone.
                var copy = CloneBitmap(rendered);
                StoreThumbnailInLru(key, rendered);
                return copy;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public int EvictThumbnailCache(double fraction = 0.5)
    {
        List<PdfRenderedBitmap> evicted = new();
        lock (_thumbCacheLock)
        {
            if (_thumbLru.Count == 0) return 0;
            int target = Math.Max(1, (int)Math.Ceiling(_thumbLru.Count * Math.Clamp(fraction, 0.0, 1.0)));
            for (int i = 0; i < target && _thumbLru.Last is { } tail; i++)
            {
                _thumbLru.Remove(tail);
                _thumbMap.Remove(tail.Value.Key);
                evicted.Add(tail.Value.Bitmap);
            }
        }

        foreach (var bmp in evicted) bmp.Dispose();
        return evicted.Count;
    }

    public void ClearThumbnailCache()
    {
        List<PdfRenderedBitmap> evicted = new();
        lock (_thumbCacheLock)
        {
            while (_thumbLru.Last is { } tail)
            {
                _thumbLru.Remove(tail);
                _thumbMap.Remove(tail.Value.Key);
                evicted.Add(tail.Value.Bitmap);
            }
        }
        foreach (var bmp in evicted) bmp.Dispose();
    }

    private bool TryCopyCachedThumbnail(ThumbKey key, out PdfRenderedBitmap? clone)
    {
        lock (_thumbCacheLock)
        {
            if (_thumbMap.TryGetValue(key, out var node))
            {
                _thumbLru.Remove(node);
                _thumbLru.AddFirst(node);
                clone = CloneBitmap(node.Value.Bitmap);
                return true;
            }
        }
        clone = null;
        return false;
    }

    private void StoreThumbnailInLru(ThumbKey key, PdfRenderedBitmap bitmap)
    {
        List<PdfRenderedBitmap> evicted = new();
        lock (_thumbCacheLock)
        {
            if (_thumbMap.TryGetValue(key, out var existing))
            {
                _thumbLru.Remove(existing);
                _thumbMap.Remove(key);
                evicted.Add(existing.Value.Bitmap);
            }

            var node = new LinkedListNode<ThumbCacheEntry>(new ThumbCacheEntry(key, bitmap));
            _thumbLru.AddFirst(node);
            _thumbMap[key] = node;

            while (_thumbMap.Count > MaxThumbnailCacheItems && _thumbLru.Last is { } tail)
            {
                _thumbLru.Remove(tail);
                _thumbMap.Remove(tail.Value.Key);
                evicted.Add(tail.Value.Bitmap);
            }
        }

        foreach (var old in evicted) old.Dispose();
    }

    private static PdfRenderedBitmap CloneBitmap(PdfRenderedBitmap src)
    {
        byte[] copy = ArrayPool<byte>.Shared.Rent(src.DataLength);
        src.Pixels.CopyTo(copy);
        return new PdfRenderedBitmap(
            src.Width,
            src.Height,
            src.FullPageWidthPx,
            src.FullPageHeightPx,
            src.ClipLeftPx,
            src.ClipTopPx,
            src.IsViewportTile,
            copy,
            src.DataLength);
    }

    // =========================================================================
    // Outline / Table of Contents (FPDFBookmark_*)
    // =========================================================================

    public async Task<IReadOnlyList<PdfTocEntry>> GetTableOfContentsAsync(
        IntPtr docHandle,
        CancellationToken cancellationToken = default)
    {
        if (docHandle == IntPtr.Zero) return Array.Empty<PdfTocEntry>();

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var list = new List<PdfTocEntry>();
                TraverseBookmarkTree(docHandle, IntPtr.Zero, 0, list, cancellationToken);
                return (IReadOnlyList<PdfTocEntry>)list;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    private static void TraverseBookmarkTree(
        IntPtr docHandle,
        IntPtr parentBookmark,
        int depth,
        List<PdfTocEntry> results,
        CancellationToken ct)
    {
        if (depth > 8 || results.Count >= 1000) return;

        IntPtr node = PdfiumNative.FPDFBookmark_GetFirstChild(docHandle, parentBookmark);
        int safety = 0;
        while (node != IntPtr.Zero && safety++ < 500)
        {
            ct.ThrowIfCancellationRequested();

            string title = ReadBookmarkTitle(node);
            int pageIndex = ResolveBookmarkPage(docHandle, node);

            if (!string.IsNullOrWhiteSpace(title))
            {
                results.Add(new PdfTocEntry
                {
                    Title = title,
                    PageIndex = pageIndex,
                    Depth = depth
                });
            }

            TraverseBookmarkTree(docHandle, node, depth + 1, results, ct);
            node = PdfiumNative.FPDFBookmark_GetNextSibling(docHandle, node);
        }
    }

    private static string ReadBookmarkTitle(IntPtr bookmark)
    {
        uint len = PdfiumNative.FPDFBookmark_GetTitle(bookmark, null, 0);
        if (len <= 2) return string.Empty;

        byte[] buf = new byte[len];
        PdfiumNative.FPDFBookmark_GetTitle(bookmark, buf, len);
        return Encoding.Unicode.GetString(buf).TrimEnd('\0');
    }

    private static int ResolveBookmarkPage(IntPtr docHandle, IntPtr bookmark)
    {
        IntPtr dest = PdfiumNative.FPDFBookmark_GetDest(docHandle, bookmark);
        if (dest == IntPtr.Zero)
        {
            IntPtr action = PdfiumNative.FPDFBookmark_GetAction(bookmark);
            if (action != IntPtr.Zero)
            {
                dest = PdfiumNative.FPDFAction_GetDest(docHandle, action);
            }
        }

        if (dest != IntPtr.Zero)
        {
            return PdfiumNative.FPDFDest_GetDestPageIndex(docHandle, dest);
        }
        return -1;
    }

    // =========================================================================
    // In-PDF Text Search (FPDFText_FindStart)
    // =========================================================================

    public async Task<IReadOnlyList<PdfSearchMatch>> SearchDocumentAsync(
        IntPtr docHandle,
        string query,
        CancellationToken cancellationToken = default)
    {
        if (docHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<PdfSearchMatch>();
        }

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var matches = new List<PdfSearchMatch>();
                int pageCount = PdfiumNative.FPDF_GetPageCount(docHandle);

                for (int p = 0; p < pageCount; p++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, p);
                    if (page == IntPtr.Zero) continue;

                    IntPtr textPage = IntPtr.Zero;
                    IntPtr searchHandle = IntPtr.Zero;

                    try
                    {
                        double pageW = Math.Max(1.0, PdfiumNative.FPDF_GetPageWidthF(page));
                        double pageH = Math.Max(1.0, PdfiumNative.FPDF_GetPageHeightF(page));

                        textPage = PdfiumNative.FPDFText_LoadPage(page);
                        if (textPage == IntPtr.Zero) continue;

                        searchHandle = PdfiumNative.FPDFText_FindStart(textPage, query, 0, 0);
                        if (searchHandle == IntPtr.Zero) continue;

                        while (PdfiumNative.FPDFText_FindNext(searchHandle))
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            int startIdx = PdfiumNative.FPDFText_GetSchResultIndex(searchHandle);
                            int count = PdfiumNative.FPDFText_GetSchCount(searchHandle);
                            int rectCount = PdfiumNative.FPDFText_CountRects(textPage, startIdx, count);

                            var rects = new List<PdfNormalizedRect>(Math.Max(1, rectCount));
                            for (int r = 0; r < rectCount; r++)
                            {
                                if (PdfiumNative.FPDFText_GetRect(textPage, r, out double l, out double t, out double right, out double b))
                                {
                                    var norm = UserBoundsToNormalizedDisplay(page, pageW, pageH, l, t, right, b);
                                    if (norm.Right > norm.Left && norm.Bottom > norm.Top)
                                    {
                                        rects.Add(norm);
                                    }
                                }
                            }

                            matches.Add(new PdfSearchMatch
                            {
                                PageIndex = p,
                                CharIndex = startIdx,
                                CharCount = count,
                                Rects = rects
                            });

                            if (matches.Count >= 500)
                            {
                                return (IReadOnlyList<PdfSearchMatch>)matches;
                            }
                        }
                    }
                    finally
                    {
                        if (searchHandle != IntPtr.Zero) PdfiumNative.FPDFText_FindClose(searchHandle);
                        if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }

                return (IReadOnlyList<PdfSearchMatch>)matches;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    // =========================================================================
    // Phase 4: Exact Coordinate Mapping (50%-300%, Tile Mode & Rotations)
    // =========================================================================

    private const int CoordVirtualSpan = 100_000;

    private static PdfiumNative.FS_MATRIX BuildTileTransformMatrix(
        float pageWPt,
        float pageHPt,
        int fullPageWidthPx,
        int fullPageHeightPx,
        int clipLeftPx,
        int clipTopPx)
    {
        // FPDF_RenderPageBitmapWithMatrix already applies the page display matrix
        // (CropBox/MediaBox origin, /Rotate, and Y-flip to top-left display space),
        // so the supplied matrix only scales from display points and shifts to the tile.
        float sx = fullPageWidthPx / Math.Max(1f, pageWPt);
        float sy = fullPageHeightPx / Math.Max(1f, pageHPt);
        return new PdfiumNative.FS_MATRIX
        {
            a = sx,
            b = 0f,
            c = 0f,
            d = sy,
            e = -clipLeftPx,
            f = -clipTopPx
        };
    }

    private static (double PdfX, double PdfY) DeviceNormalizedToPdfUser(IntPtr page, double normX, double normY)
    {
        int devX = (int)Math.Round(Math.Clamp(normX, 0.0, 1.0) * CoordVirtualSpan);
        int devY = (int)Math.Round(Math.Clamp(normY, 0.0, 1.0) * CoordVirtualSpan);

        if (PdfiumNative.FPDF_DeviceToPage(page, 0, 0, CoordVirtualSpan, CoordVirtualSpan, 0, devX, devY, out double px, out double py))
        {
            return (px, py);
        }

        double w = Math.Max(1.0, PdfiumNative.FPDF_GetPageWidthF(page));
        double h = Math.Max(1.0, PdfiumNative.FPDF_GetPageHeightF(page));
        return (Math.Clamp(normX, 0.0, 1.0) * w, (1.0 - Math.Clamp(normY, 0.0, 1.0)) * h);
    }

    private static (double NormX, double NormY) PdfUserToDeviceNormalized(IntPtr page, double pageW, double pageH, double pdfX, double pdfY)
    {
        if (PdfiumNative.FPDF_PageToDevice(page, 0, 0, CoordVirtualSpan, CoordVirtualSpan, 0, pdfX, pdfY, out int dx, out int dy))
        {
            return (Math.Clamp(dx / (double)CoordVirtualSpan, 0.0, 1.0),
                    Math.Clamp(dy / (double)CoordVirtualSpan, 0.0, 1.0));
        }

        return (Math.Clamp(pdfX / Math.Max(1.0, pageW), 0.0, 1.0),
                Math.Clamp((pageH - pdfY) / Math.Max(1.0, pageH), 0.0, 1.0));
    }

    private static PdfNormalizedRect UserBoundsToNormalizedDisplay(
        IntPtr page,
        double pageW,
        double pageH,
        double left,
        double top,
        double right,
        double bottom)
    {
        var (x1, y1) = PdfUserToDeviceNormalized(page, pageW, pageH, left, top);
        var (x2, y2) = PdfUserToDeviceNormalized(page, pageW, pageH, right, top);
        var (x3, y3) = PdfUserToDeviceNormalized(page, pageW, pageH, left, bottom);
        var (x4, y4) = PdfUserToDeviceNormalized(page, pageW, pageH, right, bottom);

        double nl = Math.Min(Math.Min(x1, x2), Math.Min(x3, x4));
        double nr = Math.Max(Math.Max(x1, x2), Math.Max(x3, x4));
        double nt = Math.Min(Math.Min(y1, y2), Math.Min(y3, y4));
        double nb = Math.Max(Math.Max(y1, y2), Math.Max(y3, y4));
        return new PdfNormalizedRect(nl, nt, nr, nb);
    }

    // =========================================================================
    // Phase 4: Text Extraction & Selection Quads (FPDFText_*)
    // =========================================================================

    public async Task<bool> HasSelectableTextAtPointAsync(
        IntPtr docHandle,
        int pageIndex,
        double normX,
        double normY,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return false;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return false;
                IntPtr textPage = IntPtr.Zero;
                try
                {
                    textPage = PdfiumNative.FPDFText_LoadPage(page);
                    if (textPage == IntPtr.Zero) return false;
                    if (PdfiumNative.FPDFText_CountChars(textPage) <= 0) return false;

                    var (px, py) = DeviceNormalizedToPdfUser(page, normX, normY);
                    int idx = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, px, py, 20.0, 20.0);
                    return idx >= 0;
                }
                finally
                {
                    if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<PdfTextSelectionResult?> SelectTextRangeAsync(
        IntPtr docHandle,
        int pageIndex,
        double startNormX,
        double startNormY,
        double endNormX,
        double endNormY,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return null;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return null;
                IntPtr textPage = IntPtr.Zero;
                try
                {
                    double pageW = Math.Max(1.0, PdfiumNative.FPDF_GetPageWidthF(page));
                    double pageH = Math.Max(1.0, PdfiumNative.FPDF_GetPageHeightF(page));

                    textPage = PdfiumNative.FPDFText_LoadPage(page);
                    if (textPage == IntPtr.Zero || PdfiumNative.FPDFText_CountChars(textPage) <= 0)
                    {
                        return null;
                    }

                    var (sx, sy) = DeviceNormalizedToPdfUser(page, startNormX, startNormY);
                    var (ex, ey) = DeviceNormalizedToPdfUser(page, endNormX, endNormY);

                    int idxA = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, sx, sy, 14.0, 14.0);
                    if (idxA < 0) idxA = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, sx, sy, 32.0, 24.0);

                    int idxB = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, ex, ey, 14.0, 14.0);
                    if (idxB < 0) idxB = PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, ex, ey, 32.0, 24.0);

                    if (idxA < 0 || idxB < 0) return null;

                    int minIdx = Math.Min(idxA, idxB);
                    int maxIdx = Math.Max(idxA, idxB);
                    int count = maxIdx - minIdx + 1;
                    if (count <= 0) return null;

                    int rectCount = PdfiumNative.FPDFText_CountRects(textPage, minIdx, count);
                    if (rectCount <= 0) return null;

                    var normRects = new List<PdfNormalizedRect>(rectCount);
                    var userQuads = new List<PdfQuadPoints>(rectCount);

                    float uMinL = float.MaxValue, uMaxR = float.MinValue;
                    float uMinB = float.MaxValue, uMaxT = float.MinValue;

                    for (int r = 0; r < rectCount; r++)
                    {
                        if (!PdfiumNative.FPDFText_GetRect(textPage, r, out double l, out double t, out double right, out double b))
                        {
                            continue;
                        }

                        var norm = UserBoundsToNormalizedDisplay(page, pageW, pageH, l, t, right, b);
                        if (norm.Right > norm.Left && norm.Bottom > norm.Top)
                        {
                            normRects.Add(norm);
                        }

                        float fl = (float)Math.Min(l, right);
                        float fr = (float)Math.Max(l, right);
                        float fb = (float)Math.Min(b, t);
                        float ft = (float)Math.Max(b, t);

                        userQuads.Add(new PdfQuadPoints(fl, ft, fr, ft, fl, fb, fr, fb));

                        uMinL = Math.Min(uMinL, fl);
                        uMaxR = Math.Max(uMaxR, fr);
                        uMinB = Math.Min(uMinB, fb);
                        uMaxT = Math.Max(uMaxT, ft);
                    }

                    if (userQuads.Count == 0) return null;

                    ushort[] textBuf = new ushort[count + 2];
                    int written = PdfiumNative.FPDFText_GetText(textPage, minIdx, count, textBuf);
                    string selectedText = string.Empty;
                    if (written > 0)
                    {
                        int charLen = Math.Min(count, written);
                        Span<char> chars = stackalloc char[Math.Min(charLen, 512)];
                        if (charLen <= 512)
                        {
                            for (int i = 0; i < charLen; i++) chars[i] = (char)textBuf[i];
                            selectedText = new string(chars).TrimEnd('\0').Trim();
                        }
                        else
                        {
                            var sb = new StringBuilder(charLen);
                            for (int i = 0; i < charLen; i++)
                            {
                                if (textBuf[i] == 0) break;
                                sb.Append((char)textBuf[i]);
                            }
                            selectedText = sb.ToString().Trim();
                        }
                    }

                    return new PdfTextSelectionResult
                    {
                        PageIndex = pageIndex,
                        StartCharIndex = minIdx,
                        EndCharIndex = maxIdx,
                        SelectedText = selectedText,
                        NormalizedRects = normRects,
                        UserQuads = userQuads,
                        UserBounds = new PdfUserRect(uMinL, uMaxT, uMaxR, uMinB)
                    };
                }
                finally
                {
                    if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    // =========================================================================
    // Phase 4: Native PDF Annotation Engine (FPDFAnnot_*)
    // =========================================================================

    public async Task<IReadOnlyList<PdfAnnotationItem>> GetDocumentAnnotationsAsync(
        IntPtr docHandle,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return Array.Empty<PdfAnnotationItem>();

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var results = new List<PdfAnnotationItem>();
                int pageCount = PdfiumNative.FPDF_GetPageCount(docHandle);
                for (int p = 0; p < pageCount; p++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReadPageAnnotationsCore(docHandle, p, results);
                }
                return (IReadOnlyList<PdfAnnotationItem>)results;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<IReadOnlyList<PdfAnnotationItem>> GetPageAnnotationsAsync(
        IntPtr docHandle,
        int pageIndex,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return Array.Empty<PdfAnnotationItem>();

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var results = new List<PdfAnnotationItem>();
                ReadPageAnnotationsCore(docHandle, pageIndex, results);
                return (IReadOnlyList<PdfAnnotationItem>)results;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    private static void ReadPageAnnotationsCore(IntPtr docHandle, int pageIndex, List<PdfAnnotationItem> output)
    {
        IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
        if (page == IntPtr.Zero) return;

        IntPtr textPage = IntPtr.Zero;
        try
        {
            double pageW = Math.Max(1.0, PdfiumNative.FPDF_GetPageWidthF(page));
            double pageH = Math.Max(1.0, PdfiumNative.FPDF_GetPageHeightF(page));
            int count = PdfiumNative.FPDFPage_GetAnnotCount(page);

            for (int i = 0; i < count; i++)
            {
                IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
                if (annot == IntPtr.Zero) continue;

                try
                {
                    int subtype = PdfiumNative.FPDFAnnot_GetSubtype(annot);
                    // Skip non-user technical links/widgets/popups in sidebar annotations list
                    if (subtype is PdfiumNative.FPDF_ANNOT_LINK or PdfiumNative.FPDF_ANNOT_WIDGET or PdfiumNative.FPDF_ANNOT_POPUP)
                    {
                        continue;
                    }

                    PdfiumNative.FPDFAnnot_GetRect(annot, out var fsRect);
                    var normRect = UserBoundsToNormalizedDisplay(page, pageW, pageH, fsRect.left, fsRect.top, fsRect.right, fsRect.bottom);

                    uint r = 250, g = 204, b = 21, a = 255;
                    if (!PdfiumNative.FPDFAnnot_GetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, out r, out g, out b, out a))
                    {
                        r = 250; g = 204; b = 21; a = 255;
                    }

                    string contents = ReadAnnotString(annot, "Contents");
                    string key = ReadAnnotString(annot, "NM");
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        key = $"{pageIndex}:{i}";
                    }

                    var normQuads = new List<PdfNormalizedRect>();
                    if (PdfiumNative.FPDFAnnot_HasAttachmentPoints(annot))
                    {
                        int qCount = (int)PdfiumNative.FPDFAnnot_CountAttachmentPoints(annot);
                        for (int q = 0; q < qCount; q++)
                        {
                            if (PdfiumNative.FPDFAnnot_GetAttachmentPoints(annot, (nuint)q, out var qp))
                            {
                                double ql = Math.Min(Math.Min(qp.x1, qp.x2), Math.Min(qp.x3, qp.x4));
                                double qr = Math.Max(Math.Max(qp.x1, qp.x2), Math.Max(qp.x3, qp.x4));
                                double qb = Math.Min(Math.Min(qp.y1, qp.y2), Math.Min(qp.y3, qp.y4));
                                double qt = Math.Max(Math.Max(qp.y1, qp.y2), Math.Max(qp.y3, qp.y4));
                                normQuads.Add(UserBoundsToNormalizedDisplay(page, pageW, pageH, ql, qt, qr, qb));
                            }
                        }

                        if (string.IsNullOrWhiteSpace(contents))
                        {
                            if (textPage == IntPtr.Zero)
                            {
                                textPage = PdfiumNative.FPDFText_LoadPage(page);
                            }
                            if (textPage != IntPtr.Zero)
                            {
                                contents = ExtractBoundedText(textPage, fsRect.left - 1, fsRect.top + 1, fsRect.right + 1, fsRect.bottom - 1);
                            }
                        }
                    }

                    string subj = ReadAnnotString(annot, "Subj");
                    string label = !string.IsNullOrWhiteSpace(subj)
                        ? subj
                        : subtype switch
                        {
                            PdfiumNative.FPDF_ANNOT_HIGHLIGHT => "Highlight",
                            PdfiumNative.FPDF_ANNOT_UNDERLINE => "Underline",
                            PdfiumNative.FPDF_ANNOT_STRIKEOUT => "Strikeout",
                            PdfiumNative.FPDF_ANNOT_SQUIGGLY => "Squiggly",
                            PdfiumNative.FPDF_ANNOT_FREETEXT => "FreeText",
                            PdfiumNative.FPDF_ANNOT_TEXT => "Sticky Note",
                            PdfiumNative.FPDF_ANNOT_INK => "Pen / Marker",
                            PdfiumNative.FPDF_ANNOT_SQUARE => (r > 248 && g > 248 && b > 248) ? "Whiteout" : "Rectangle",
                            PdfiumNative.FPDF_ANNOT_CIRCLE => "Circle",
                            PdfiumNative.FPDF_ANNOT_LINE => "Line",
                            _ => "Annotation"
                        };

                    output.Add(new PdfAnnotationItem
                    {
                        Key = key,
                        PageIndex = pageIndex,
                        AnnotIndex = i,
                        Subtype = subtype,
                        SubtypeLabel = label,
                        NormalizedRect = normRect,
                        UserRect = new PdfUserRect(fsRect.left, fsRect.top, fsRect.right, fsRect.bottom),
                        NormalizedQuads = normQuads,
                        Contents = contents,
                        R = (byte)Math.Clamp(r, 0u, 255u),
                        G = (byte)Math.Clamp(g, 0u, 255u),
                        B = (byte)Math.Clamp(b, 0u, 255u),
                        A = (byte)Math.Clamp(a, 0u, 255u)
                    });
                }
                finally
                {
                    PdfiumNative.FPDFPage_CloseAnnot(annot);
                }
            }
        }
        finally
        {
            if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    private static string ReadAnnotString(IntPtr annot, string key)
    {
        uint len = PdfiumNative.FPDFAnnot_GetStringValue(annot, key, null, 0);
        if (len <= 2) return string.Empty;
        byte[] buf = new byte[len];
        PdfiumNative.FPDFAnnot_GetStringValue(annot, key, buf, len);
        return Encoding.Unicode.GetString(buf).TrimEnd('\0');
    }

    private static string ExtractBoundedText(IntPtr textPage, double left, double top, double right, double bottom)
    {
        int needed = PdfiumNative.FPDFText_GetBoundedText(textPage, left, top, right, bottom, null, 0);
        if (needed <= 0) return string.Empty;

        int cap = Math.Min(needed + 2, 1024);
        ushort[] buf = new ushort[cap];
        int copied = PdfiumNative.FPDFText_GetBoundedText(textPage, left, top, right, bottom, buf, cap);
        if (copied <= 0) return string.Empty;

        var sb = new StringBuilder(copied);
        for (int i = 0; i < copied; i++)
        {
            if (buf[i] == 0) break;
            sb.Append((char)buf[i]);
        }
        return sb.ToString().Trim();
    }

    public async Task<string?> AddTextMarkupAnnotationAsync(
        IntPtr docHandle,
        int pageIndex,
        int subtype,
        IReadOnlyList<PdfQuadPoints> quads,
        string snippet,
        byte r,
        byte g,
        byte b,
        byte a,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero || quads.Count == 0) return null;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run<string?>(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return null;
                IntPtr annot = IntPtr.Zero;
                try
                {
                    annot = PdfiumNative.FPDFPage_CreateAnnot(page, subtype);
                    if (annot == IntPtr.Zero) return null;

                    string nm = Guid.NewGuid().ToString("N");
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "NM", nm);
                    PdfiumNative.FPDFAnnot_SetFlags(annot, PdfiumNative.FPDF_ANNOT_FLAG_PRINT);
                    PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, r, g, b, a);

                    float minL = float.MaxValue, maxR = float.MinValue, minB = float.MaxValue, maxT = float.MinValue;
                    int appended = 0;
                    foreach (var q in quads)
                    {
                        var fq = new PdfiumNative.FS_QUADPOINTSF
                        {
                            x1 = q.X1,
                            y1 = q.Y1,
                            x2 = q.X2,
                            y2 = q.Y2,
                            x3 = q.X3,
                            y3 = q.Y3,
                            x4 = q.X4,
                            y4 = q.Y4
                        };
                        if (!PdfiumNative.FPDFAnnot_AppendAttachmentPoints(annot, ref fq))
                        {
                            continue;
                        }
                        appended++;

                        minL = Math.Min(minL, Math.Min(Math.Min(q.X1, q.X2), Math.Min(q.X3, q.X4)));
                        maxR = Math.Max(maxR, Math.Max(Math.Max(q.X1, q.X2), Math.Max(q.X3, q.X4)));
                        minB = Math.Min(minB, Math.Min(Math.Min(q.Y1, q.Y2), Math.Min(q.Y3, q.Y4)));
                        maxT = Math.Max(maxT, Math.Max(Math.Max(q.Y1, q.Y2), Math.Max(q.Y3, q.Y4)));
                    }

                    if (appended == 0)
                    {
                        PdfiumNative.FPDFPage_CloseAnnot(annot);
                        annot = IntPtr.Zero;
                        return null;
                    }

                    var rect = new PdfiumNative.FS_RECTF
                    {
                        left = minL,
                        top = maxT,
                        right = maxR,
                        bottom = minB
                    };
                    PdfiumNative.FPDFAnnot_SetRect(annot, ref rect);

                    if (!string.IsNullOrWhiteSpace(snippet))
                    {
                        PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", snippet);
                    }

                    return nm;
                }
                finally
                {
                    if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<string?> AddInkAnnotationAsync(
        IntPtr docHandle,
        int pageIndex,
        IReadOnlyList<IReadOnlyList<(double NormX, double NormY)>> strokesNorm,
        byte r,
        byte g,
        byte b,
        byte a,
        float strokeWidthPt,
        string? subjLabel = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero || strokesNorm.Count == 0) return null;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run<string?>(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return null;
                IntPtr annot = IntPtr.Zero;
                try
                {
                    annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_INK);
                    if (annot == IntPtr.Zero) return null;

                    string nm = Guid.NewGuid().ToString("N");
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "NM", nm);
                    if (!string.IsNullOrWhiteSpace(subjLabel))
                    {
                        PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", subjLabel);
                    }

                    PdfiumNative.FPDFAnnot_SetFlags(annot, PdfiumNative.FPDF_ANNOT_FLAG_PRINT);
                    PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, r, g, b, a);
                    PdfiumNative.FPDFAnnot_SetBorder(annot, 0f, 0f, Math.Max(0.5f, strokeWidthPt));

                    float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
                    int addedCount = 0;

                    foreach (var stroke in strokesNorm)
                    {
                        if (stroke.Count == 0) continue;
                        var pts = new PdfiumNative.FS_POINTF[stroke.Count];
                        for (int i = 0; i < stroke.Count; i++)
                        {
                            var (px, py) = DeviceNormalizedToPdfUser(page, stroke[i].NormX, stroke[i].NormY);
                            float fx = (float)px;
                            float fy = (float)py;
                            pts[i] = new PdfiumNative.FS_POINTF { x = fx, y = fy };
                            minX = Math.Min(minX, fx);
                            maxX = Math.Max(maxX, fx);
                            minY = Math.Min(minY, fy);
                            maxY = Math.Max(maxY, fy);
                        }

                        if (PdfiumNative.FPDFAnnot_AddInkStroke(annot, pts, (nuint)pts.Length) >= 0)
                        {
                            addedCount++;
                        }
                    }

                    if (addedCount == 0) return null;

                    float pad = Math.Max(2f, strokeWidthPt * 0.75f);
                    var rect = new PdfiumNative.FS_RECTF
                    {
                        left = minX - pad,
                        top = maxY + pad,
                        right = maxX + pad,
                        bottom = minY - pad
                    };
                    PdfiumNative.FPDFAnnot_SetRect(annot, ref rect);
                    return nm;
                }
                finally
                {
                    if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<string?> AddShapeAnnotationAsync(
        IntPtr docHandle,
        int pageIndex,
        int subtype,
        double startNormX,
        double startNormY,
        double endNormX,
        double endNormY,
        byte strokeR,
        byte strokeG,
        byte strokeB,
        byte strokeA,
        bool hasInteriorFill,
        byte fillR,
        byte fillG,
        byte fillB,
        byte fillA,
        float borderWidthPt,
        string? subjLabel = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return null;

        // If LINE is unsupported by FPDFPage_CreateAnnot in this PDFium build, seamlessly use straight INK stroke.
        if (subtype == PdfiumNative.FPDF_ANNOT_LINE && !PdfiumNative.FPDFAnnot_IsSupportedSubtype(PdfiumNative.FPDF_ANNOT_LINE))
        {
            return await AddInkAnnotationAsync(
                docHandle,
                pageIndex,
                new[] { new[] { (startNormX, startNormY), (endNormX, endNormY) } },
                strokeR,
                strokeG,
                strokeB,
                strokeA,
                Math.Max(1.5f, borderWidthPt),
                "Line",
                cancellationToken).ConfigureAwait(false);
        }

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run<string?>(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return null;
                IntPtr annot = IntPtr.Zero;
                try
                {
                    annot = PdfiumNative.FPDFPage_CreateAnnot(page, subtype);
                    if (annot == IntPtr.Zero) return null;

                    var (x1, y1) = DeviceNormalizedToPdfUser(page, startNormX, startNormY);
                    var (x2, y2) = DeviceNormalizedToPdfUser(page, endNormX, endNormY);

                    var rect = new PdfiumNative.FS_RECTF
                    {
                        left = (float)Math.Min(x1, x2),
                        bottom = (float)Math.Min(y1, y2),
                        right = (float)Math.Max(x1, x2),
                        top = (float)Math.Max(y1, y2)
                    };

                    string nm = Guid.NewGuid().ToString("N");
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "NM", nm);
                    if (!string.IsNullOrWhiteSpace(subjLabel))
                    {
                        PdfiumNative.FPDFAnnot_SetStringValue(annot, "Subj", subjLabel);
                    }

                    PdfiumNative.FPDFAnnot_SetFlags(annot, PdfiumNative.FPDF_ANNOT_FLAG_PRINT);
                    PdfiumNative.FPDFAnnot_SetRect(annot, ref rect);
                    PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, strokeR, strokeG, strokeB, strokeA);
                    if (hasInteriorFill)
                    {
                        PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_InteriorColor, fillR, fillG, fillB, fillA);
                    }
                    PdfiumNative.FPDFAnnot_SetBorder(annot, 0f, 0f, Math.Max(0f, borderWidthPt));
                    return nm;
                }
                finally
                {
                    if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<string?> AddFreeTextAnnotationAsync(
        IntPtr docHandle,
        int pageIndex,
        double normX,
        double normY,
        double boxNormWidth,
        double boxNormHeight,
        string text,
        float fontSizePt,
        byte r,
        byte g,
        byte b,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(text)) return null;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run<string?>(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return null;
                IntPtr annot = IntPtr.Zero;
                try
                {
                    annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_FREETEXT);
                    if (annot == IntPtr.Zero) return null;

                    var (x1, y1) = DeviceNormalizedToPdfUser(page, normX, normY);
                    var (x2, y2) = DeviceNormalizedToPdfUser(
                        page,
                        Math.Clamp(normX + Math.Max(0.18, boxNormWidth), 0, 1),
                        Math.Clamp(normY + Math.Max(0.06, boxNormHeight), 0, 1));

                    var rect = new PdfiumNative.FS_RECTF
                    {
                        left = (float)Math.Min(x1, x2),
                        bottom = (float)Math.Min(y1, y2),
                        right = (float)Math.Max(x1, x2),
                        top = (float)Math.Max(y1, y2)
                    };

                    // Ensure generous minimum bounding box in PDF points so text isn't clipped by external viewers
                    if (rect.right - rect.left < 96f) rect.right = rect.left + 160f;
                    if (rect.top - rect.bottom < 28f) rect.bottom = rect.top - Math.Max(32f, fontSizePt * 2.1f);

                    string nm = Guid.NewGuid().ToString("N");
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "NM", nm);
                    PdfiumNative.FPDFAnnot_SetFlags(annot, PdfiumNative.FPDF_ANNOT_FLAG_PRINT);
                    PdfiumNative.FPDFAnnot_SetRect(annot, ref rect);

                    string da = string.Create(
                        CultureInfo.InvariantCulture,
                        $"/Helv {Math.Clamp(fontSizePt, 8f, 48f):0.##} Tf {r / 255.0:0.###} {g / 255.0:0.###} {b / 255.0:0.###} rg");
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "DA", da);
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", text.Trim());
                    return nm;
                }
                finally
                {
                    if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<string?> AddStickyNoteAnnotationAsync(
        IntPtr docHandle,
        int pageIndex,
        double normX,
        double normY,
        string noteText,
        byte r,
        byte g,
        byte b,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(noteText)) return null;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run<string?>(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return null;
                IntPtr annot = IntPtr.Zero;
                try
                {
                    annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_TEXT);
                    if (annot == IntPtr.Zero) return null;

                    var (px, py) = DeviceNormalizedToPdfUser(page, normX, normY);
                    var rect = new PdfiumNative.FS_RECTF
                    {
                        left = (float)px,
                        bottom = (float)(py - 20.0),
                        right = (float)(px + 20.0),
                        top = (float)py
                    };

                    string nm = Guid.NewGuid().ToString("N");
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "NM", nm);
                    PdfiumNative.FPDFAnnot_SetFlags(annot, PdfiumNative.FPDF_ANNOT_FLAG_PRINT);
                    PdfiumNative.FPDFAnnot_SetRect(annot, ref rect);
                    PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, r, g, b, 255);
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "Name", "Comment");
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", noteText.Trim());
                    return nm;
                }
                finally
                {
                    if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<bool> MoveAnnotationAsync(
        IntPtr docHandle,
        int pageIndex,
        string key,
        int fallbackAnnotIndex,
        double deltaNormX,
        double deltaNormY,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return false;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return false;
                IntPtr annot = IntPtr.Zero;
                try
                {
                    int idx = FindAnnotIndex(page, key, fallbackAnnotIndex);
                    if (idx < 0) return false;

                    annot = PdfiumNative.FPDFPage_GetAnnot(page, idx);
                    if (annot == IntPtr.Zero) return false;

                    if (!PdfiumNative.FPDFAnnot_GetRect(annot, out var oldRect)) return false;

                    var (originX, originY) = DeviceNormalizedToPdfUser(page, 0.5, 0.5);
                    var (shiftedX, shiftedY) = DeviceNormalizedToPdfUser(page, 0.5 + deltaNormX, 0.5 + deltaNormY);
                    float dx = (float)(shiftedX - originX);
                    float dy = (float)(shiftedY - originY);

                    var moved = new PdfiumNative.FS_RECTF
                    {
                        left = oldRect.left + dx,
                        right = oldRect.right + dx,
                        bottom = oldRect.bottom + dy,
                        top = oldRect.top + dy
                    };
                    return PdfiumNative.FPDFAnnot_SetRect(annot, ref moved);
                }
                finally
                {
                    if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<bool> UpdateAnnotationContentsAsync(
        IntPtr docHandle,
        int pageIndex,
        string key,
        int fallbackAnnotIndex,
        string newContents,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return false;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return false;
                IntPtr annot = IntPtr.Zero;
                try
                {
                    int idx = FindAnnotIndex(page, key, fallbackAnnotIndex);
                    if (idx < 0) return false;

                    annot = PdfiumNative.FPDFPage_GetAnnot(page, idx);
                    if (annot == IntPtr.Zero) return false;
                    return PdfiumNative.FPDFAnnot_SetStringValue(annot, "Contents", newContents);
                }
                finally
                {
                    if (annot != IntPtr.Zero) PdfiumNative.FPDFPage_CloseAnnot(annot);
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<bool> RemoveAnnotationAsync(
        IntPtr docHandle,
        int pageIndex,
        string key,
        int fallbackAnnotIndex,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return false;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return false;
                try
                {
                    int idx = FindAnnotIndex(page, key, fallbackAnnotIndex);
                    return idx >= 0 && PdfiumNative.FPDFPage_RemoveAnnot(page, idx);
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<int> RemoveInkAnnotationsOnPageAsync(
        IntPtr docHandle,
        int pageIndex,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return 0;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return 0;
                try
                {
                    int removed = 0;
                    int count = PdfiumNative.FPDFPage_GetAnnotCount(page);
                    for (int i = count - 1; i >= 0; i--)
                    {
                        IntPtr annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
                        if (annot == IntPtr.Zero) continue;
                        bool isInk = false;
                        try
                        {
                            isInk = PdfiumNative.FPDFAnnot_GetSubtype(annot) == PdfiumNative.FPDF_ANNOT_INK;
                        }
                        finally
                        {
                            PdfiumNative.FPDFPage_CloseAnnot(annot);
                        }

                        if (isInk && PdfiumNative.FPDFPage_RemoveAnnot(page, i))
                        {
                            removed++;
                        }
                    }
                    return removed;
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    private static int FindAnnotIndex(IntPtr page, string key, int fallbackAnnotIndex)
    {
        int count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        if (!string.IsNullOrWhiteSpace(key))
        {
            for (int i = 0; i < count; i++)
            {
                IntPtr a = PdfiumNative.FPDFPage_GetAnnot(page, i);
                if (a == IntPtr.Zero) continue;
                try
                {
                    if (string.Equals(ReadAnnotString(a, "NM"), key, StringComparison.Ordinal))
                    {
                        return i;
                    }
                }
                finally
                {
                    PdfiumNative.FPDFPage_CloseAnnot(a);
                }
            }
        }

        return fallbackAnnotIndex >= 0 && fallbackAnnotIndex < count ? fallbackAnnotIndex : -1;
    }

    // =========================================================================
    // Phase 4: Page Organizer Engine (Rotate, Delete, Reorder, Merge, Extract)
    // =========================================================================

    public async Task<(float WidthPt, float HeightPt)> RotatePageAsync(
        IntPtr docHandle,
        int pageIndex,
        int deltaQuarters,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero) return (595f, 842f);

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr page = PdfiumNative.FPDF_LoadPage(docHandle, pageIndex);
                if (page == IntPtr.Zero) return (595f, 842f);
                try
                {
                    int rot = PdfiumNative.FPDFPage_GetRotation(page);
                    if (rot < 0) rot = 0;
                    int next = ((rot + deltaQuarters) % 4 + 4) % 4;
                    PdfiumNative.FPDFPage_SetRotation(page, next);
                    PdfiumNative.FPDFPage_GenerateContent(page);

                    float w = Math.Max(72f, PdfiumNative.FPDF_GetPageWidthF(page));
                    float h = Math.Max(72f, PdfiumNative.FPDF_GetPageHeightF(page));
                    return (w, h);
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<int> DeletePagesAsync(
        IntPtr docHandle,
        IReadOnlyList<int> pageIndices,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero || pageIndices.Count == 0) return 0;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                int total = PdfiumNative.FPDF_GetPageCount(docHandle);
                var toDelete = pageIndices
                    .Where(p => p >= 0 && p < total)
                    .Distinct()
                    .OrderByDescending(p => p)
                    .ToList();

                // Safety: prevent deleting every single page (PDF must have at least 1 page)
                if (toDelete.Count >= total)
                {
                    return total;
                }

                foreach (int idx in toDelete)
                {
                    PdfiumNative.FPDFPage_Delete(docHandle, idx);
                }

                return PdfiumNative.FPDF_GetPageCount(docHandle);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    /// <summary>
    /// Reorders pages cleanly by creating a new FPDF_DOCUMENT and importing pages via FPDF_ImportPagesByIndex.
    /// Caller receives the new document handle (and must close the previous handle).
    /// </summary>
    public async Task<(IntPtr NewDocumentHandle, int PageCount)> ReorderPagesAsync(
        IntPtr srcDocHandle,
        IReadOnlyList<int> newOrderZeroBased,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || srcDocHandle == IntPtr.Zero || newOrderZeroBased.Count == 0)
        {
            return (IntPtr.Zero, 0);
        }

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr newDoc = PdfiumNative.FPDF_CreateNewDocument();
                if (newDoc == IntPtr.Zero) return (IntPtr.Zero, 0);

                var indices = newOrderZeroBased.ToArray();
                bool ok = PdfiumNative.FPDF_ImportPagesByIndex(newDoc, srcDocHandle, indices, (uint)indices.Length, 0);
                if (!ok)
                {
                    PdfiumNative.FPDF_CloseDocument(newDoc);
                    return (IntPtr.Zero, 0);
                }

                PdfiumNative.FPDF_CopyViewerPreferences(newDoc, srcDocHandle);
                int count = PdfiumNative.FPDF_GetPageCount(newDoc);
                return (newDoc, count);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<int> MergeExternalPdfAsync(
        IntPtr destDocHandle,
        string externalPdfPath,
        int insertAtPageIndex,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || destDocHandle == IntPtr.Zero || !File.Exists(externalPdfPath))
        {
            return 0;
        }

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr srcDoc = PdfiumNative.FPDF_LoadDocument(externalPdfPath, null);
                if (srcDoc == IntPtr.Zero)
                {
                    throw new IOException($"Could not open PDF to merge: {Path.GetFileName(externalPdfPath)}");
                }

                try
                {
                    int currentTotal = PdfiumNative.FPDF_GetPageCount(destDocHandle);
                    int insertAt = Math.Clamp(insertAtPageIndex, 0, currentTotal);
                    if (!PdfiumNative.FPDF_ImportPages(destDocHandle, srcDoc, null, insertAt))
                    {
                        throw new IOException("PDFium failed to import pages from external PDF.");
                    }
                    return PdfiumNative.FPDF_GetPageCount(destDocHandle);
                }
                finally
                {
                    PdfiumNative.FPDF_CloseDocument(srcDoc);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<int> ExtractPagesToFileAsync(
        IntPtr srcDocHandle,
        string pageRangeInput,
        string outputPdfPath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || srcDocHandle == IntPtr.Zero)
        {
            throw new InvalidOperationException("No active PDF document.");
        }

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                int totalPages = PdfiumNative.FPDF_GetPageCount(srcDocHandle);
                string normalizedRange = NormalizeAndValidatePageRange(pageRangeInput, totalPages);

                IntPtr outDoc = PdfiumNative.FPDF_CreateNewDocument();
                if (outDoc == IntPtr.Zero)
                {
                    throw new IOException("Could not create destination PDF document.");
                }

                try
                {
                    if (!PdfiumNative.FPDF_ImportPages(outDoc, srcDocHandle, normalizedRange, 0))
                    {
                        throw new InvalidOperationException($"Invalid page range '{pageRangeInput}'.");
                    }

                    PdfiumNative.FPDF_CopyViewerPreferences(outDoc, srcDocHandle);
                    SaveDocumentCore(outDoc, outputPdfPath);
                    return PdfiumNative.FPDF_GetPageCount(outDoc);
                }
                finally
                {
                    PdfiumNative.FPDF_CloseDocument(outDoc);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public static string NormalizeAndValidatePageRange(string rawRange, int totalPages)
    {
        if (totalPages <= 0) throw new InvalidOperationException("Document contains no pages.");
        if (string.IsNullOrWhiteSpace(rawRange))
        {
            throw new ArgumentException("Enter a page range such as '1-5, 8, 12-15'.");
        }

        var parts = rawRange.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new ArgumentException("Page range is empty.");
        }

        var cleaned = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            int dash = part.IndexOf('-');
            if (dash < 0)
            {
                if (!int.TryParse(part, out int page) || page < 1 || page > totalPages)
                {
                    throw new ArgumentException($"Page '{part}' is out of range (1–{totalPages}).");
                }
                cleaned.Add(page.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                string leftStr = part[..dash].Trim();
                string rightStr = part[(dash + 1)..].Trim();
                if (!int.TryParse(leftStr, out int start) ||
                    !int.TryParse(rightStr, out int end) ||
                    start < 1 || end < start || end > totalPages)
                {
                    throw new ArgumentException($"Range '{part}' is invalid (valid pages: 1–{totalPages}).");
                }
                cleaned.Add($"{start}-{end}");
            }
        }

        return string.Join(',', cleaned);
    }

    // =========================================================================
    // Phase 4: Safe PDF Saving via FPDF_SaveAsCopy
    // =========================================================================

    public async Task SaveDocumentToFileAsync(
        IntPtr docHandle,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || docHandle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Document handle is closed.");
        }

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                SaveDocumentCore(docHandle, destinationPath);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    private static void SaveDocumentCore(IntPtr docHandle, string destinationPath)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        string? dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = Path.Combine(
            dir ?? Environment.CurrentDirectory,
            $".{Path.GetFileName(fullDest)}.{Guid.NewGuid():N}.tmp");
        bool committed = false;

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                Exception? writeError = null;

                PdfiumNative.FPDF_WriteBlockCallback writer = (_, pData, size) =>
                {
                    if (size == 0) return 1;
                    if (size > int.MaxValue)
                    {
                        writeError = new IOException("PDF write block exceeded supported buffer size.");
                        return 0;
                    }
                    int count = (int)size;
                    byte[] buf = ArrayPool<byte>.Shared.Rent(count);
                    try
                    {
                        Marshal.Copy(pData, buf, 0, count);
                        fs.Write(buf, 0, count);
                        return 1;
                    }
                    catch (Exception ex)
                    {
                        writeError = ex;
                        return 0;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                };

                IntPtr fnPtr = Marshal.GetFunctionPointerForDelegate(writer);
                var fileWrite = new PdfiumNative.FPDF_FILEWRITE
                {
                    version = 1,
                    WriteBlock = fnPtr
                };

                bool ok = PdfiumNative.FPDF_SaveAsCopy(docHandle, ref fileWrite, PdfiumNative.FPDF_SAVE_NO_INCREMENTAL);
                GC.KeepAlive(writer);

                if (writeError is not null)
                {
                    throw new IOException($"Error writing PDF bytes: {writeError.Message}", writeError);
                }

                if (!ok)
                {
                    throw new IOException($"PDFium FPDF_SaveAsCopy failed (error {PdfiumNative.FPDF_GetLastError()}).");
                }

                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullDest, overwrite: true);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }

    // =========================================================================
    // Beta Phase: Standalone iLovePDF-Style Batch Tool Operations
    // =========================================================================

    public async Task<int> GetPdfPageCountAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (_disposed || !File.Exists(filePath)) return 0;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr doc = PdfiumNative.FPDF_LoadDocument(filePath, null);
                if (doc == IntPtr.Zero) return 0;
                try
                {
                    return PdfiumNative.FPDF_GetPageCount(doc);
                }
                finally
                {
                    PdfiumNative.FPDF_CloseDocument(doc);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<int> MergePdfFilesToFileAsync(
        IReadOnlyList<string> inputPaths,
        string outputPdfPath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PdfiumService));
        if (inputPaths.Count < 2) throw new ArgumentException("Select at least 2 PDF files to merge.");

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr outDoc = PdfiumNative.FPDF_CreateNewDocument();
                if (outDoc == IntPtr.Zero) throw new IOException("Could not create merged PDF document.");
                try
                {
                    int insertAt = 0;
                    foreach (string path in inputPaths)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!File.Exists(path))
                            throw new FileNotFoundException($"PDF file not found: {path}");

                        IntPtr srcDoc = PdfiumNative.FPDF_LoadDocument(path, null);
                        if (srcDoc == IntPtr.Zero)
                            throw new IOException($"Could not open '{Path.GetFileName(path)}' (error {PdfiumNative.FPDF_GetLastError()}).");
                        try
                        {
                            if (!PdfiumNative.FPDF_ImportPages(outDoc, srcDoc, null, insertAt))
                                throw new IOException($"Failed to import pages from '{Path.GetFileName(path)}'.");
                            insertAt = PdfiumNative.FPDF_GetPageCount(outDoc);
                        }
                        finally
                        {
                            PdfiumNative.FPDF_CloseDocument(srcDoc);
                        }
                    }

                    SaveDocumentCore(outDoc, outputPdfPath);
                    return PdfiumNative.FPDF_GetPageCount(outDoc);
                }
                finally
                {
                    PdfiumNative.FPDF_CloseDocument(outDoc);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<int> SplitPdfByRangeToFileAsync(
        string inputPath,
        string pageRangeInput,
        string outputPdfPath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PdfiumService));
        if (!File.Exists(inputPath)) throw new FileNotFoundException("Input PDF not found.", inputPath);

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr srcDoc = PdfiumNative.FPDF_LoadDocument(inputPath, null);
                if (srcDoc == IntPtr.Zero) throw new IOException($"Could not open '{Path.GetFileName(inputPath)}'.");
                try
                {
                    int total = PdfiumNative.FPDF_GetPageCount(srcDoc);
                    string normalized = NormalizeAndValidatePageRange(pageRangeInput, total);
                    IntPtr outDoc = PdfiumNative.FPDF_CreateNewDocument();
                    if (outDoc == IntPtr.Zero) throw new IOException("Could not create destination PDF.");
                    try
                    {
                        if (!PdfiumNative.FPDF_ImportPages(outDoc, srcDoc, normalized, 0))
                            throw new InvalidOperationException($"Invalid page range '{pageRangeInput}'.");
                        PdfiumNative.FPDF_CopyViewerPreferences(outDoc, srcDoc);
                        SaveDocumentCore(outDoc, outputPdfPath);
                        return PdfiumNative.FPDF_GetPageCount(outDoc);
                    }
                    finally
                    {
                        PdfiumNative.FPDF_CloseDocument(outDoc);
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_CloseDocument(srcDoc);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<int> BurstPdfPagesToFolderAsync(
        string inputPath,
        string outputFolder,
        string? pageRangeInput = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PdfiumService));
        if (!File.Exists(inputPath)) throw new FileNotFoundException("Input PDF not found.", inputPath);

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                Directory.CreateDirectory(outputFolder);
                string baseName = Path.GetFileNameWithoutExtension(inputPath);
                IntPtr srcDoc = PdfiumNative.FPDF_LoadDocument(inputPath, null);
                if (srcDoc == IntPtr.Zero) throw new IOException($"Could not open '{Path.GetFileName(inputPath)}'.");
                try
                {
                    int total = PdfiumNative.FPDF_GetPageCount(srcDoc);
                    var targetIndices = string.IsNullOrWhiteSpace(pageRangeInput)
                        ? Enumerable.Range(0, total).ToList()
                        : ExpandPageRangeToZeroBasedIndices(pageRangeInput, total);

                    int written = 0;
                    foreach (int idx in targetIndices)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        IntPtr singleDoc = PdfiumNative.FPDF_CreateNewDocument();
                        if (singleDoc == IntPtr.Zero) throw new IOException("Could not create split page PDF.");
                        try
                        {
                            int pageNum = idx + 1;
                            if (!PdfiumNative.FPDF_ImportPages(singleDoc, srcDoc, pageNum.ToString(CultureInfo.InvariantCulture), 0))
                                throw new IOException($"Failed to extract page {pageNum}.");
                            string outPath = Path.Combine(outputFolder, $"{baseName}_page_{pageNum:D3}.pdf");
                            SaveDocumentCore(singleDoc, outPath);
                            written++;
                        }
                        finally
                        {
                            PdfiumNative.FPDF_CloseDocument(singleDoc);
                        }
                    }
                    return written;
                }
                finally
                {
                    PdfiumNative.FPDF_CloseDocument(srcDoc);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<int> RemovePagesFromPdfFileAsync(
        string inputPath,
        string pageRangeToRemove,
        string outputPdfPath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PdfiumService));
        if (!File.Exists(inputPath)) throw new FileNotFoundException("Input PDF not found.", inputPath);

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr srcDoc = PdfiumNative.FPDF_LoadDocument(inputPath, null);
                if (srcDoc == IntPtr.Zero) throw new IOException($"Could not open '{Path.GetFileName(inputPath)}'.");
                try
                {
                    int total = PdfiumNative.FPDF_GetPageCount(srcDoc);
                    var removeSet = ExpandPageRangeToZeroBasedIndices(pageRangeToRemove, total).ToHashSet();
                    var keepIndices = Enumerable.Range(0, total).Where(i => !removeSet.Contains(i)).ToArray();
                    if (keepIndices.Length == 0)
                        throw new InvalidOperationException("Cannot remove every page — at least 1 page must remain.");

                    IntPtr outDoc = PdfiumNative.FPDF_CreateNewDocument();
                    if (outDoc == IntPtr.Zero) throw new IOException("Could not create destination PDF.");
                    try
                    {
                        if (!PdfiumNative.FPDF_ImportPagesByIndex(outDoc, srcDoc, keepIndices, (uint)keepIndices.Length, 0))
                            throw new IOException("Failed to import kept pages.");
                        PdfiumNative.FPDF_CopyViewerPreferences(outDoc, srcDoc);
                        SaveDocumentCore(outDoc, outputPdfPath);
                        return keepIndices.Length;
                    }
                    finally
                    {
                        PdfiumNative.FPDF_CloseDocument(outDoc);
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_CloseDocument(srcDoc);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<int> RotatePdfFileToFileAsync(
        string inputPath,
        int deltaQuarters,
        string? pageRangeInput,
        string outputPdfPath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PdfiumService));
        if (!File.Exists(inputPath)) throw new FileNotFoundException("Input PDF not found.", inputPath);

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr doc = PdfiumNative.FPDF_LoadDocument(inputPath, null);
                if (doc == IntPtr.Zero) throw new IOException($"Could not open '{Path.GetFileName(inputPath)}'.");
                try
                {
                    int total = PdfiumNative.FPDF_GetPageCount(doc);
                    var targetIndices = string.IsNullOrWhiteSpace(pageRangeInput)
                        ? Enumerable.Range(0, total).ToList()
                        : ExpandPageRangeToZeroBasedIndices(pageRangeInput, total);

                    foreach (int idx in targetIndices)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        IntPtr page = PdfiumNative.FPDF_LoadPage(doc, idx);
                        if (page == IntPtr.Zero) continue;
                        try
                        {
                            int rot = Math.Max(0, PdfiumNative.FPDFPage_GetRotation(page));
                            int next = ((rot + deltaQuarters) % 4 + 4) % 4;
                            PdfiumNative.FPDFPage_SetRotation(page, next);
                            PdfiumNative.FPDFPage_GenerateContent(page);
                        }
                        finally
                        {
                            PdfiumNative.FPDF_ClosePage(page);
                        }
                    }

                    SaveDocumentCore(doc, outputPdfPath);
                    return targetIndices.Count;
                }
                finally
                {
                    PdfiumNative.FPDF_CloseDocument(doc);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public async Task<(byte[] BgraPixels, int Width, int Height)?> RenderFilePageToBgraAsync(
        string inputPath,
        int pageIndex,
        int dpi,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || !File.Exists(inputPath)) return null;

        await _pdfGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                IntPtr doc = PdfiumNative.FPDF_LoadDocument(inputPath, null);
                if (doc == IntPtr.Zero) return ((byte[], int, int)?)null;
                try
                {
                    IntPtr page = PdfiumNative.FPDF_LoadPage(doc, pageIndex);
                    if (page == IntPtr.Zero) return null;
                    try
                    {
                        double scale = Math.Clamp(dpi, 72, 300) / 72.0;
                        float wPt = Math.Max(72f, PdfiumNative.FPDF_GetPageWidthF(page));
                        float hPt = Math.Max(72f, PdfiumNative.FPDF_GetPageHeightF(page));
                        int w = Math.Clamp((int)Math.Round(wPt * scale), 100, 4200);
                        int h = Math.Clamp((int)Math.Round(hPt * scale), 100, 4200);
                        int stride = w * 4;
                        byte[] pixels = new byte[stride * h];

                        unsafe
                        {
                            fixed (byte* ptr = pixels)
                            {
                                IntPtr bmp = PdfiumNative.FPDFBitmap_CreateEx(w, h, PdfiumNative.FPDFBitmap_BGRA, (IntPtr)ptr, stride);
                                if (bmp == IntPtr.Zero) return null;
                                try
                                {
                                    PdfiumNative.FPDFBitmap_FillRect(bmp, 0, 0, w, h, 0xFFFFFFFF);
                                    int flags = PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_LCD_TEXT;
                                    PdfiumNative.FPDF_RenderPageBitmap(bmp, page, 0, 0, w, h, 0, flags);
                                }
                                finally
                                {
                                    PdfiumNative.FPDFBitmap_Destroy(bmp);
                                }
                            }
                        }

                        return (pixels, w, h);
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_CloseDocument(doc);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    public static List<int> ExpandPageRangeToZeroBasedIndices(string rawRange, int totalPages)
    {
        string normalized = NormalizeAndValidatePageRange(rawRange, totalPages);
        var indices = new List<int>();
        var seen = new HashSet<int>();
        foreach (string part in normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = part.IndexOf('-');
            if (dash < 0)
            {
                int idx = int.Parse(part, CultureInfo.InvariantCulture) - 1;
                if (seen.Add(idx)) indices.Add(idx);
            }
            else
            {
                int start = int.Parse(part[..dash], CultureInfo.InvariantCulture) - 1;
                int end = int.Parse(part[(dash + 1)..], CultureInfo.InvariantCulture) - 1;
                for (int idx = start; idx <= end; idx++)
                {
                    if (seen.Add(idx)) indices.Add(idx);
                }
            }
        }
        return indices;
    }

    private int _disposedFlag;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        _disposed = true;

        _pdfGate.Wait();
        try
        {
            ClearThumbnailCache();
            ReleaseLibrary();
        }
        finally
        {
            _pdfGate.Release();
        }
    }

    private readonly record struct ThumbKey(string FilePath, int PageIndex, PdfReadingMode Mode) : IEquatable<ThumbKey>
    {
        public bool Equals(ThumbKey other) =>
            PageIndex == other.PageIndex &&
            Mode == other.Mode &&
            string.Equals(FilePath, other.FilePath, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(FilePath), PageIndex, Mode);
    }

    private readonly record struct ThumbCacheEntry(ThumbKey Key, PdfRenderedBitmap Bitmap);
}
