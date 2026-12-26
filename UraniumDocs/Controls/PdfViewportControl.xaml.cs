using System.Runtime.InteropServices.WindowsRuntime;
using Hydrogen.Core.Interop;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using UraniumDocs.Models;
using UraniumDocs.Themes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace UraniumDocs.Controls;

public sealed partial class PdfViewportControl : UserControl
{
    private const double BaseDipScale = 96.0 / 72.0; // PDF points (72 DPI) -> WinUI DIPs (96 DPI)

    private readonly List<PageSlot> _slots = new();
    private readonly Dictionary<int, List<(PdfSearchMatch Match, int GlobalIdx)>> _matchesByPage = new();
    private readonly Dictionary<int, List<PdfAnnotationItem>> _pageAnnotations = new();
    private readonly HashSet<int> _annotationCacheLoading = new();

    private PdfiumService? _pdfium;
    private ThemeState _theme = new();
    private PdfTabSession? _session;
    private PdfReadingMode _readingMode = PdfReadingMode.Normal;

    private CancellationTokenSource? _renderCts;
    private CancellationTokenSource? _scrollDebounceCts;
    private CancellationTokenSource? _selectionPreviewCts;
    private int _inFlightCenterPage = -1;
    private string _inFlightCenterKey = string.Empty;
    private int _activeMatchGlobalIndex = -1;
    private bool _suppressViewChanged;
    private int _effectiveZoomPercent = 100;
    private int _tileRenderThreshold = 150;
    private bool _hasRealViewportSize;
    private double _lastViewportWidth;
    private double _lastViewportHeight;
    private int _dragGeneration;
    private bool _dragCheckingTextLayer;
    private bool _dragReleasedDuringTextCheck;
    private Point _dragPendingEndDip;
    private bool _isAnnotateModeActive;

    // Right-click context menu target
    private PageSlot? _ctxSlot;
    private Point _ctxClickDip;
    private double _ctxNormX;
    private double _ctxNormY;
    private PdfAnnotationItem? _ctxHitAnnot;

    // Phase 4 Tool & Markup State
    private PdfEditorTool _activeTool = PdfEditorTool.Select;
    private PdfAnnotationColor _activeColor = PdfAnnotationColor.DefaultPalette[0];
    private float _strokeWidthPt = 2.5f;
    private float _highlighterWidthPt = 18f;
    private float _freeTextFontSizePt = 14f;
    private bool _isHandlingViewportResize;
    private Point _lastStrokeDip;
    private PageSlot? _eraserHoverSlot;
    private PdfAnnotationItem? _eraserHoverAnnot;

    // Active drag state
    private PageSlot? _dragSlot;
    private uint _dragPointerId;
    private Point _dragStartDip;
    private Point _dragCurrentDip;
    private bool _dragIsSmartMarkerFallback;
    private readonly List<(double NormX, double NormY)> _activeStrokeNorm = new();
    private Polyline? _previewPolyline;
    private UIElement? _previewShape;
    private DateTime _lastSelectQueryUtc = DateTime.MinValue;
    private PdfTextSelectionResult? _activeSelection;

    // Annotation selection / move / inline edit state
    private PdfAnnotationItem? _selectedAnnot;
    private bool _isMovingSelectedAnnot;
    private bool _inlineEditExisting;
    private PdfAnnotationItem? _inlineTargetAnnot;
    private int _inlinePageIndex;
    private double _inlineNormX;
    private double _inlineNormY;
    private double _inlineBoxNormW;
    private double _inlineBoxNormH;
    private bool _inlineIsStickyNote;

    public PdfViewportControl()
    {
        InitializeComponent();

        PdfScrollViewer.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnViewportPointerWheelChanged),
            handledEventsToo: true);
        PdfScrollViewer.RightTapped += OnViewportRightTapped;
    }

    public PdfTabSession? Session => _session;
    public int EffectiveZoomPercent => _effectiveZoomPercent;
    public int CurrentPageIndex => _session?.CurrentPageIndex ?? 0;
    public double ScrollOffsetRatio => _session?.ScrollOffsetRatio ?? 0.0;
    public int TileRenderThreshold => _tileRenderThreshold;
    public bool IsUsingViewportTile => _effectiveZoomPercent >= _tileRenderThreshold;
    public PdfEditorTool ActiveTool => _activeTool;

    public void SetTileRenderThreshold(int thresholdPercent)
    {
        int clamped = Math.Clamp(thresholdPercent, 125, 200);
        if (_tileRenderThreshold == clamped) return;
        _tileRenderThreshold = clamped;
        foreach (var slot in _slots)
        {
            slot.RenderedKey = string.Empty;
        }
        ScheduleRender(immediate: true);
    }

    public (int BufferedPages, long EstimatedBytes, int MinPage, int CenterPage, int MaxPage) GetSlidingBufferSnapshot()
    {
        if (_session is null || _slots.Count == 0)
        {
            return (0, 0, -1, -1, -1);
        }

        int center = Math.Clamp(_session.CurrentPageIndex, 0, _slots.Count - 1);
        int minPage = Math.Max(0, center - 1);
        int maxPage = Math.Min(_slots.Count - 1, center + 1);
        int buffered = 0;
        long bytes = 0;

        for (int i = minPage; i <= maxPage; i++)
        {
            if (_slots[i].PageImage.Source is WriteableBitmap wb)
            {
                buffered++;
                bytes += (long)wb.PixelWidth * wb.PixelHeight * 4L;
            }
        }

        return (buffered, bytes, minPage, center, maxPage);
    }

    public event EventHandler? Activated;
    public event EventHandler? PageOrZoomChanged;
    public event EventHandler<int>? ZoomDeltaRequested;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler? AnnotationsModified;
    public event EventHandler? ToggleAnnotateModeRequested;
    public event EventHandler<PdfEditorTool>? AnnotationToolRequested;

    public void SetAnnotateModeActive(bool active) => _isAnnotateModeActive = active;

    public void Initialize(PdfiumService pdfium, ThemeState theme)
    {
        _pdfium = pdfium;
        _theme = theme;
        UpdateOverlayTheme();
    }

    public void UpdateOverlayTheme()
    {
        SelectionMiniBar.Background = _theme.PopoverBackground;
        SelectionMiniBar.BorderBrush = _theme.PopoverBorderBrush;
        InlineTextPopup.Background = _theme.PopoverBackground;
        InlineTextPopup.BorderBrush = _theme.PopoverBorderBrush;
        InlinePopupHeader.Foreground = _theme.PrimaryText;
    }

    public void SetEditorOptions(PdfEditorTool tool, PdfAnnotationColor color, float strokeWidthPt, float fontSizePt)
        => SetEditorOptions(tool, color, strokeWidthPt, Math.Max(10f, strokeWidthPt * 4.5f), fontSizePt);

    public void SetEditorOptions(PdfEditorTool tool, PdfAnnotationColor color, float strokeWidthPt, float highlighterWidthPt, float fontSizePt)
    {
        _activeTool = tool;
        _activeColor = color;
        _strokeWidthPt = Math.Clamp(strokeWidthPt, 0.8f, 14f);
        _highlighterWidthPt = Math.Clamp(highlighterWidthPt, 6f, 48f);
        _freeTextFontSizePt = Math.Clamp(fontSizePt, 8f, 40f);

        if (_eraserHoverSlot is not null && tool != PdfEditorTool.Eraser)
        {
            ClearPreviewShapes(_eraserHoverSlot);
            _eraserHoverSlot = null;
            _eraserHoverAnnot = null;
        }

        if (tool != PdfEditorTool.Select)
        {
            DismissSelectionAndPopups();
        }
    }

    public void SetActiveBorder(bool isActive, bool showSplitChrome)
    {
        PaneBorder.BorderBrush = showSplitChrome && isActive
            ? _theme.AccentBrush
            : new SolidColorBrush(Colors.Transparent);
    }

    public void SetReadingMode(PdfReadingMode mode)
    {
        if (_readingMode == mode) return;
        _readingMode = mode;

        foreach (var slot in _slots)
        {
            slot.PageImage.Source = null;
            slot.RenderedKey = string.Empty;
        }
        ScheduleRender(immediate: true);
    }

    private static void CancelSafely(ref CancellationTokenSource? slot)
    {
        var old = Interlocked.Exchange(ref slot, null);
        if (old is null) return;
        try { old.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void ClearDocument()
    {
        CancelSafely(ref _renderCts);
        CancelSafely(ref _scrollDebounceCts);
        CancelSafely(ref _selectionPreviewCts);

        _inFlightCenterPage = -1;
        _inFlightCenterKey = string.Empty;
        _ctxSlot = null;
        _ctxHitAnnot = null;
        PdfContextMenu?.Hide();

        DismissSelectionAndPopups();

        foreach (var slot in _slots)
        {
            slot.PageImage.Source = null;
        }

        _slots.Clear();
        PagesStack.Children.Clear();
        _matchesByPage.Clear();
        _pageAnnotations.Clear();
        _annotationCacheLoading.Clear();
        _hasRealViewportSize = false;
        _lastViewportWidth = 0;
        _lastViewportHeight = 0;
        _dragSlot = null;
        _dragCheckingTextLayer = false;
        _dragReleasedDuringTextCheck = false;
        _session = null;
    }

    public async Task LoadSessionAsync(PdfTabSession session, PdfReadingMode readingMode)
    {
        ClearDocument();
        _session = session;
        _readingMode = readingMode;

        if (_pdfium is null || session.DocumentHandle == IntPtr.Zero)
        {
            return;
        }

        var pageSizes = await _pdfium.GetAllPageSizesAsync(session.DocumentHandle, session.TotalPages);

        if (!ReferenceEquals(_session, session) || session.DocumentHandle == IntPtr.Zero)
        {
            return;
        }

        if (pageSizes.Count == 0)
        {
            StatusMessage?.Invoke(this, $"Could not read pages for {session.Title}");
            return;
        }

        ComputeEffectiveZoom();

        for (int i = 0; i < pageSizes.Count; i++)
        {
            var (wPt, hPt) = pageSizes[i];
            var slot = CreatePageSlot(i, wPt, hPt);
            _slots.Add(slot);
            PagesStack.Children.Add(slot.Container);
        }

        UpdateAllSlotDimensions();

        // Restore saved page / scroll ratio / offset safely without losing anchor page
        int savedPage = Math.Clamp(session.CurrentPageIndex, 0, Math.Max(0, _slots.Count - 1));
        session.CurrentPageIndex = savedPage;

        _suppressViewChanged = true;
        try
        {
            PagesStack.UpdateLayout();

            double targetOffset = 0;
            if (session.ScrollOffsetRatio > 0.0001 && PdfScrollViewer.ScrollableHeight > 0)
            {
                targetOffset = session.ScrollOffsetRatio * PdfScrollViewer.ScrollableHeight;
            }
            else if (session.ScrollOffsetY > 0)
            {
                targetOffset = Math.Clamp(session.ScrollOffsetY, 0, Math.Max(0, PdfScrollViewer.ScrollableHeight));
            }
            else if (savedPage > 0)
            {
                targetOffset = EstimatePageTopOffset(savedPage);
            }

            PdfScrollViewer.ChangeView(null, Math.Max(0, targetOffset), null, disableAnimation: true);
        }
        finally
        {
            _suppressViewChanged = false;
        }

        PageOrZoomChanged?.Invoke(this, EventArgs.Empty);
        ScheduleRender(immediate: true);

        // If layout had not settled with real viewport dimensions yet, schedule a follow-up check & render
        if (!_hasRealViewportSize)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!ReferenceEquals(_session, session) || _slots.Count == 0) return;
                var (_, _, hasReal) = GetAvailableViewportSize();
                if (hasReal && !_hasRealViewportSize)
                {
                    OnScrollViewerSizeChanged(PdfScrollViewer, null!);
                }
                else if (_slots[Math.Clamp(_session.CurrentPageIndex, 0, _slots.Count - 1)].PageImage.Source is null)
                {
                    ScheduleRender(immediate: true);
                }
            });
        }
    }

    public void ApplyZoom(PdfZoomMode zoomMode, int customZoomPercent)
    {
        if (_session is null) return;

        int anchorPage = _session.CurrentPageIndex;
        double oldOffset = PdfScrollViewer.VerticalOffset;
        double oldAnchorTop = EstimatePageTopOffset(anchorPage);
        double relInPage = oldOffset - oldAnchorTop;
        double oldPageHeight = anchorPage >= 0 && anchorPage < _slots.Count ? _slots[anchorPage].ScaledHeight : 1.0;
        double frac = Math.Clamp(relInPage / Math.Max(1.0, oldPageHeight), 0.0, 1.0);

        _session.ZoomMode = zoomMode;
        _session.ZoomPercent = Math.Clamp(customZoomPercent, AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent);

        ComputeEffectiveZoom();
        UpdateAllSlotDimensions();
        RedrawAllSearchHighlights();
        PagesStack.UpdateLayout();

        double newTop = EstimatePageTopOffset(anchorPage);
        double newPageH = anchorPage >= 0 && anchorPage < _slots.Count ? _slots[anchorPage].ScaledHeight : 1.0;

        _suppressViewChanged = true;
        PdfScrollViewer.ChangeView(null, Math.Max(0, newTop + (frac * newPageH)), null, disableAnimation: true);
        _suppressViewChanged = false;

        foreach (var slot in _slots)
        {
            slot.RenderedKey = string.Empty;
        }

        PageOrZoomChanged?.Invoke(this, EventArgs.Empty);
        ScheduleRender(immediate: true);
    }

    public void JumpToPage(int pageIndex)
    {
        if (_session is null || _slots.Count == 0) return;

        int clamped = Math.Clamp(pageIndex, 0, _slots.Count - 1);
        _session.CurrentPageIndex = clamped;

        double top = EstimatePageTopOffset(clamped);
        _suppressViewChanged = true;
        PdfScrollViewer.ChangeView(null, Math.Max(0, top - 12), null, disableAnimation: true);
        _suppressViewChanged = false;

        _session.ScrollOffsetY = PdfScrollViewer.VerticalOffset;
        PageOrZoomChanged?.Invoke(this, EventArgs.Empty);
        ScheduleRender(immediate: true);
    }

    public void SetSearchMatches(IReadOnlyList<PdfSearchMatch> matches, int activeGlobalIndex)
    {
        _matchesByPage.Clear();
        _activeMatchGlobalIndex = activeGlobalIndex;

        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            if (!_matchesByPage.TryGetValue(m.PageIndex, out var list))
            {
                list = new List<(PdfSearchMatch, int)>();
                _matchesByPage[m.PageIndex] = list;
            }
            list.Add((m, i));
        }

        RedrawAllSearchHighlights();

        if (activeGlobalIndex >= 0 && activeGlobalIndex < matches.Count)
        {
            var active = matches[activeGlobalIndex];
            JumpToMatch(active);
        }
    }

    private void JumpToMatch(PdfSearchMatch match)
    {
        if (match.PageIndex < 0 || match.PageIndex >= _slots.Count) return;

        var slot = _slots[match.PageIndex];
        double pageTop = EstimatePageTopOffset(match.PageIndex);
        double rectTopPx = match.Rects.Count > 0 ? match.Rects[0].Top * slot.ScaledHeight : 0;

        double targetY = Math.Max(0, pageTop + rectTopPx - Math.Max(80, PdfScrollViewer.ViewportHeight * 0.35));

        if (_session is not null)
        {
            _session.CurrentPageIndex = match.PageIndex;
        }

        _suppressViewChanged = true;
        PdfScrollViewer.ChangeView(null, targetY, null, disableAnimation: true);
        _suppressViewChanged = false;

        if (_session is not null)
        {
            _session.ScrollOffsetY = PdfScrollViewer.VerticalOffset;
        }

        PageOrZoomChanged?.Invoke(this, EventArgs.Empty);
        ScheduleRender(immediate: true);
    }

    private (double AvailW, double AvailH, bool HasRealSize) GetAvailableViewportSize()
    {
        double rawW = PdfScrollViewer.ViewportWidth > 20 ? PdfScrollViewer.ViewportWidth : PdfScrollViewer.ActualWidth;
        double rawH = PdfScrollViewer.ViewportHeight > 20 ? PdfScrollViewer.ViewportHeight : PdfScrollViewer.ActualHeight;
        bool hasReal = rawW > 80 && rawH > 80;

        // Account for PagesStack padding (18 left/right, 14 top/bottom) + border (2px) + scrollbar breathing room
        double availW = hasReal ? Math.Max(120, rawW - 56) : 920;
        double availH = hasReal ? Math.Max(120, rawH - 36) : 660;
        return (availW, availH, hasReal);
    }

    private void OnScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isHandlingViewportResize || _session is null || _slots.Count == 0) return;

        var (availW, availH, hasReal) = GetAvailableViewportSize();
        if (!hasReal) return;

        bool firstRealLayout = !_hasRealViewportSize;
        bool sizeChanged = Math.Abs(availW - _lastViewportWidth) > 1.5 || Math.Abs(availH - _lastViewportHeight) > 1.5;

        if (!firstRealLayout && !sizeChanged) return;

        _hasRealViewportSize = true;
        _lastViewportWidth = availW;
        _lastViewportHeight = availH;

        if (_session.ZoomMode is not (PdfZoomMode.FitWidth or PdfZoomMode.FitPage)) return;

        _isHandlingViewportResize = true;
        try
        {
            int anchorPage = Math.Clamp(_session.CurrentPageIndex, 0, _slots.Count - 1);
            double oldOffset = PdfScrollViewer.VerticalOffset;
            double oldAnchorTop = EstimatePageTopOffset(anchorPage);
            double relInPage = oldOffset - oldAnchorTop;
            double oldPageHeight = Math.Max(1.0, _slots[anchorPage].ScaledHeight);
            double frac = Math.Clamp(relInPage / oldPageHeight, 0.0, 1.0);

            ComputeEffectiveZoom();
            UpdateAllSlotDimensions();
            RedrawAllSearchHighlights();
            PagesStack.UpdateLayout();

            _suppressViewChanged = true;
            if (firstRealLayout)
            {
                double targetOffset = 0;
                if (_session.ScrollOffsetRatio > 0.0001 && PdfScrollViewer.ScrollableHeight > 0)
                {
                    targetOffset = _session.ScrollOffsetRatio * PdfScrollViewer.ScrollableHeight;
                }
                else if (_session.CurrentPageIndex > 0)
                {
                    targetOffset = Math.Max(0, EstimatePageTopOffset(anchorPage) - 10);
                }
                PdfScrollViewer.ChangeView(null, targetOffset, null, disableAnimation: true);
            }
            else
            {
                double newTop = EstimatePageTopOffset(anchorPage);
                double newPageH = Math.Max(1.0, _slots[anchorPage].ScaledHeight);
                PdfScrollViewer.ChangeView(null, Math.Max(0, newTop + (frac * newPageH)), null, disableAnimation: true);
            }
            _suppressViewChanged = false;

            foreach (var slot in _slots)
            {
                slot.RenderedKey = string.Empty;
            }

            PageOrZoomChanged?.Invoke(this, EventArgs.Empty);
            ScheduleRender(immediate: true);
        }
        finally
        {
            _isHandlingViewportResize = false;
        }
    }

    private void ComputeEffectiveZoom()
    {
        if (_session is null || _slots.Count == 0 && _session.TotalPages == 0)
        {
            _effectiveZoomPercent = _session?.ZoomPercent ?? 100;
            return;
        }

        var (availW, availH, hasReal) = GetAvailableViewportSize();
        if (hasReal)
        {
            _hasRealViewportSize = true;
            _lastViewportWidth = availW;
            _lastViewportHeight = availH;
        }

        var refSlot = _slots.Count > 0 ? _slots[Math.Clamp(_session.CurrentPageIndex, 0, _slots.Count - 1)] : null;
        double refW = refSlot?.WidthPt ?? 595f;
        double refH = refSlot?.HeightPt ?? 842f;
        double dipW = Math.Max(1.0, refW * BaseDipScale);
        double dipH = Math.Max(1.0, refH * BaseDipScale);

        int pct = _session.ZoomMode switch
        {
            PdfZoomMode.FitWidth => (int)Math.Round((availW / dipW) * 100.0),
            PdfZoomMode.FitPage => (int)Math.Round(Math.Min(availW / dipW, availH / dipH) * 100.0),
            _ => _session.ZoomPercent
        };

        _effectiveZoomPercent = _session.ZoomMode == PdfZoomMode.Custom
            ? Math.Clamp(pct, AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent)
            : Math.Clamp(pct, 10, 500);
        _session.ZoomPercent = Math.Clamp(_effectiveZoomPercent, AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent);
    }

    private PageSlot CreatePageSlot(int pageIndex, float widthPt, float heightPt)
    {
        var pageImage = new Image
        {
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };

        var highlightCanvas = new Canvas { IsHitTestVisible = false };
        var drawingCanvas = new Canvas
        {
            Background = new SolidColorBrush(Colors.Transparent)
        };

        var pageCanvas = new Canvas();
        pageCanvas.Children.Add(pageImage);
        pageCanvas.Children.Add(highlightCanvas);
        pageCanvas.Children.Add(drawingCanvas);

        var container = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = pageCanvas
        };

        var slot = new PageSlot(pageIndex, widthPt, heightPt, container, pageCanvas, pageImage, highlightCanvas, drawingCanvas);
        drawingCanvas.Tag = slot;
        drawingCanvas.PointerPressed += OnPageCanvasPointerPressed;
        drawingCanvas.PointerMoved += OnPageCanvasPointerMoved;
        drawingCanvas.PointerReleased += OnPageCanvasPointerReleased;
        drawingCanvas.PointerCanceled += OnPageCanvasPointerCanceled;
        drawingCanvas.PointerExited += OnPageCanvasPointerExited;
        drawingCanvas.DoubleTapped += OnPageCanvasDoubleTapped;
        return slot;
    }

    private void UpdateAllSlotDimensions()
    {
        var (availW, availH, _) = GetAvailableViewportSize();
        PdfZoomMode mode = _session?.ZoomMode ?? PdfZoomMode.Custom;
        double customScale = (_effectiveZoomPercent / 100.0) * BaseDipScale;

        foreach (var slot in _slots)
        {
            double wPt = Math.Max(1.0, slot.WidthPt);
            double hPt = Math.Max(1.0, slot.HeightPt);
            double dipW = wPt * BaseDipScale;
            double dipH = hPt * BaseDipScale;

            double scale = mode switch
            {
                PdfZoomMode.FitWidth => availW / dipW,
                PdfZoomMode.FitPage => Math.Min(availW / dipW, availH / dipH),
                _ => customScale / BaseDipScale
            };

            // Clamp fit scale to sane bounds while preserving exact aspect ratio for every PDF page size
            if (mode != PdfZoomMode.Custom)
            {
                scale = Math.Clamp(scale, 0.10, 5.0);
            }

            double w = Math.Max(60, Math.Round(dipW * scale));
            double h = Math.Max(60, Math.Round(dipH * scale));

            slot.ScaledWidth = w;
            slot.ScaledHeight = h;
            slot.Container.Width = w + 2;
            slot.Container.Height = h + 2;
            slot.PageCanvas.Width = w;
            slot.PageCanvas.Height = h;
            slot.HighlightCanvas.Width = w;
            slot.HighlightCanvas.Height = h;
            slot.DrawingCanvas.Width = w;
            slot.DrawingCanvas.Height = h;
        }
    }

    private void RedrawAllSearchHighlights()
    {
        foreach (var slot in _slots)
        {
            slot.HighlightCanvas.Children.Clear();
            if (_matchesByPage.TryGetValue(slot.PageIndex, out var list))
            {
                foreach (var (match, globalIdx) in list)
                {
                    bool isCurrent = globalIdx == _activeMatchGlobalIndex;
                    var fill = new SolidColorBrush(isCurrent
                        ? Color.FromArgb(0x88, 0xF9, 0x73, 0x16)
                        : Color.FromArgb(0x55, 0xFA, 0xCC, 0x15));
                    var stroke = new SolidColorBrush(isCurrent
                        ? Color.FromArgb(0xFF, 0xEA, 0x58, 0x0C)
                        : Color.FromArgb(0xAA, 0xCA, 0x8A, 0x04));

                    foreach (var rect in match.Rects)
                    {
                        AddOverlayRect(slot.HighlightCanvas, slot, rect, fill, stroke, isCurrent ? 1.5 : 0.5);
                    }
                }
            }

            if (_activeSelection is { } sel && sel.PageIndex == slot.PageIndex)
            {
                var selFill = new SolidColorBrush(Color.FromArgb(0x48, 0x3B, 0x82, 0xF6));
                var selStroke = new SolidColorBrush(Color.FromArgb(0xAA, 0x25, 0x63, 0xEB));
                foreach (var rect in sel.NormalizedRects)
                {
                    AddOverlayRect(slot.HighlightCanvas, slot, rect, selFill, selStroke, 0.8);
                }
            }

            if (_selectedAnnot is { } annot && annot.PageIndex == slot.PageIndex)
            {
                var box = new Border
                {
                    Width = Math.Max(14, (annot.NormalizedRect.Right - annot.NormalizedRect.Left) * slot.ScaledWidth + 6),
                    Height = Math.Max(14, (annot.NormalizedRect.Bottom - annot.NormalizedRect.Top) * slot.ScaledHeight + 6),
                    BorderBrush = _theme.AccentBrush,
                    BorderThickness = new Thickness(1.5),
                    CornerRadius = new CornerRadius(3),
                    Background = new SolidColorBrush(Color.FromArgb(0x18, 0x60, 0xA5, 0xFA))
                };
                Canvas.SetLeft(box, Math.Max(0, annot.NormalizedRect.Left * slot.ScaledWidth - 3));
                Canvas.SetTop(box, Math.Max(0, annot.NormalizedRect.Top * slot.ScaledHeight - 3));
                slot.HighlightCanvas.Children.Add(box);
            }
        }
    }

    private static void AddOverlayRect(
        Canvas canvas,
        PageSlot slot,
        PdfNormalizedRect rect,
        Brush fill,
        Brush stroke,
        double thickness)
    {
        double x = rect.Left * slot.ScaledWidth;
        double y = rect.Top * slot.ScaledHeight;
        double w = Math.Max(4, (rect.Right - rect.Left) * slot.ScaledWidth);
        double h = Math.Max(4, (rect.Bottom - rect.Top) * slot.ScaledHeight);

        var box = new Border
        {
            Width = w,
            Height = h,
            Background = fill,
            BorderBrush = stroke,
            BorderThickness = new Thickness(thickness),
            CornerRadius = new CornerRadius(2)
        };
        Canvas.SetLeft(box, x);
        Canvas.SetTop(box, y);
        canvas.Children.Add(box);
    }

    private double EstimatePageTopOffset(int pageIndex)
    {
        double y = 14; // Top padding of PagesStack (Padding="18,14")
        double spacing = 14;
        for (int i = 0; i < pageIndex && i < _slots.Count; i++)
        {
            y += _slots[i].ScaledHeight + 2 + spacing;
        }
        return y;
    }

    private int FindPrimaryVisiblePageIndex()
    {
        if (_slots.Count == 0) return 0;

        double viewMid = PdfScrollViewer.VerticalOffset + (Math.Max(200, PdfScrollViewer.ViewportHeight) * 0.45);
        double y = 14;
        double spacing = 14;

        for (int i = 0; i < _slots.Count; i++)
        {
            double bottom = y + _slots[i].ScaledHeight + 2;
            if (viewMid <= bottom)
            {
                return i;
            }
            y = bottom + spacing;
        }

        return _slots.Count - 1;
    }

    private void OnScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_suppressViewChanged || _session is null)
        {
            return;
        }

        SelectionMiniBar.Visibility = Visibility.Collapsed;

        if (_session.ZoomMode != PdfZoomMode.Custom && !e.IsIntermediate)
        {
            // Keep FitWidth/FitPage responsive on resize if needed
        }

        int current = FindPrimaryVisiblePageIndex();
        bool pageChanged = current != _session.CurrentPageIndex;
        _session.CurrentPageIndex = current;
        _session.ScrollOffsetY = PdfScrollViewer.VerticalOffset;
        _session.ScrollOffsetRatio = PdfScrollViewer.ScrollableHeight > 0
            ? Math.Clamp(PdfScrollViewer.VerticalOffset / PdfScrollViewer.ScrollableHeight, 0.0, 1.0)
            : 0.0;

        // Keep effective zoom percentage accurate when scrolling between differently sized pages
        if (pageChanged && _session.ZoomMode is PdfZoomMode.FitWidth or PdfZoomMode.FitPage)
        {
            ComputeEffectiveZoom();
        }

        PageOrZoomChanged?.Invoke(this, EventArgs.Empty);
        ScheduleRender(immediate: !e.IsIntermediate);
    }

    private void ScheduleRender(bool immediate)
    {
        CancelSafely(ref _scrollDebounceCts);

        if (immediate)
        {
            _ = RenderSlidingWindowAsync();
            return;
        }

        var debounceCts = new CancellationTokenSource();
        _scrollDebounceCts = debounceCts;
        var token = debounceCts.Token;

        _ = Task.Run(async () =>
        {
            bool handedOff = false;
            try
            {
                await Task.Delay(45, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                handedOff = DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (!token.IsCancellationRequested && ReferenceEquals(_scrollDebounceCts, debounceCts))
                        {
                            _scrollDebounceCts = null;
                            _ = RenderSlidingWindowAsync();
                        }
                    }
                    finally
                    {
                        Interlocked.CompareExchange(ref _scrollDebounceCts, null, debounceCts);
                        debounceCts.Dispose();
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer scroll tick
            }
            finally
            {
                if (!handedOff)
                {
                    Interlocked.CompareExchange(ref _scrollDebounceCts, null, debounceCts);
                    debounceCts.Dispose();
                }
            }
        });
    }

    private string BuildRenderKey(PageSlot slot, int pageIdx, double rasterScale, double vw, double vh, out int fullW, out int fullH, out int clipLeft, out int clipTop, out int clipW, out int clipH, out bool tileThisPage)
    {
        bool pageExceedsViewport = slot.ScaledWidth > vw + 40 || slot.ScaledHeight > vh + 40;
        bool useViewportTile = _effectiveZoomPercent >= _tileRenderThreshold && pageExceedsViewport;
        fullW = Math.Max(32, (int)Math.Round(slot.ScaledWidth * rasterScale));
        fullH = Math.Max(32, (int)Math.Round(slot.ScaledHeight * rasterScale));

        clipLeft = 0;
        clipTop = 0;
        clipW = fullW;
        clipH = fullH;
        tileThisPage = false;

        if (useViewportTile)
        {
            double pageTopDip = EstimatePageTopOffset(pageIdx);
            double pageBottomDip = pageTopDip + slot.ScaledHeight;
            double viewTopDip = PdfScrollViewer.VerticalOffset;
            double viewBottomDip = viewTopDip + Math.Max(300, PdfScrollViewer.ViewportHeight);

            if (pageBottomDip >= viewTopDip && pageTopDip <= viewBottomDip)
            {
                double pageLeftDip = Math.Max(0, (PagesStack.ActualWidth - slot.ScaledWidth) / 2.0);
                double viewLeftDip = PdfScrollViewer.HorizontalOffset;
                double viewWidthDip = Math.Max(300, PdfScrollViewer.ViewportWidth);

                double visLeftInPageDip = Math.Clamp(viewLeftDip - pageLeftDip, 0, slot.ScaledWidth);
                double visRightInPageDip = Math.Clamp(viewLeftDip + viewWidthDip - pageLeftDip, 0, slot.ScaledWidth);
                double visTopInPageDip = Math.Clamp(viewTopDip - pageTopDip, 0, slot.ScaledHeight);
                double visBottomInPageDip = Math.Clamp(viewBottomDip - pageTopDip, 0, slot.ScaledHeight);

                const double marginDip = 48.0;
                visLeftInPageDip = Math.Max(0, visLeftInPageDip - marginDip);
                visTopInPageDip = Math.Max(0, visTopInPageDip - marginDip);
                visRightInPageDip = Math.Min(slot.ScaledWidth, visRightInPageDip + marginDip);
                visBottomInPageDip = Math.Min(slot.ScaledHeight, visBottomInPageDip + marginDip);

                clipLeft = (int)Math.Floor(visLeftInPageDip * rasterScale);
                clipTop = (int)Math.Floor(visTopInPageDip * rasterScale);
                clipW = Math.Max(32, (int)Math.Ceiling((visRightInPageDip - visLeftInPageDip) * rasterScale));
                clipH = Math.Max(32, (int)Math.Ceiling((visBottomInPageDip - visTopInPageDip) * rasterScale));
                tileThisPage = true;
            }
        }

        return $"{fullW}x{fullH}|{_readingMode}|{tileThisPage}|{clipLeft},{clipTop},{clipW},{clipH}";
    }

    private async Task RenderSlidingWindowAsync()
    {
        if (_pdfium is null || _session is null || _session.DocumentHandle == IntPtr.Zero || _slots.Count == 0)
        {
            return;
        }

        var sessionSnapshot = _session;
        IntPtr docHandleSnapshot = sessionSnapshot.DocumentHandle;

        int center = Math.Clamp(sessionSnapshot.CurrentPageIndex, 0, _slots.Count - 1);
        double rasterScale = Math.Clamp(XamlRoot?.RasterizationScale ?? 1.0, 1.0, 2.0);
        double vw = Math.Max(240, PdfScrollViewer.ViewportWidth > 0 ? PdfScrollViewer.ViewportWidth : 920);
        double vh = Math.Max(240, PdfScrollViewer.ViewportHeight > 0 ? PdfScrollViewer.ViewportHeight : 660);

        // Avoid cancelling and thrashing if the exact same center-page render is already in flight
        string centerKeyPreview = BuildRenderKey(_slots[center], center, rasterScale, vw, vh, out _, out _, out _, out _, out _, out _, out _);
        if (_renderCts is not null && _inFlightCenterPage == center && _inFlightCenterKey == centerKeyPreview)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var oldRender = Interlocked.Exchange(ref _renderCts, cts);
        _inFlightCenterPage = center;
        _inFlightCenterKey = centerKeyPreview;
        if (oldRender is not null)
        {
            try { oldRender.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        var ct = cts.Token;

        try
        {
            int minPage = Math.Max(0, center - 1);
            int maxPage = Math.Min(_slots.Count - 1, center + 1);

            // Strictly buffer MAX 3 rendered pages (current - 1, current, current + 1): release all others!
            for (int i = 0; i < _slots.Count; i++)
            {
                if (i < minPage || i > maxPage)
                {
                    _slots[i].PageImage.Source = null;
                    _slots[i].RenderedKey = string.Empty;
                }
            }

            // Render center page first, then neighbors
            int[] order = minPage == maxPage
                ? new[] { center }
                : minPage == center
                    ? new[] { center, center + 1 }
                    : maxPage == center
                        ? new[] { center, center - 1 }
                        : new[] { center, center + 1, center - 1 };

            foreach (int pageIdx in order)
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_session, sessionSnapshot) || sessionSnapshot.DocumentHandle != docHandleSnapshot || docHandleSnapshot == IntPtr.Zero)
                {
                    return;
                }

                // Pre-cache annotations asynchronously so Select/Eraser feel instant
                if (!_pageAnnotations.ContainsKey(pageIdx) && _annotationCacheLoading.Add(pageIdx))
                {
                    _ = RefreshPageAnnotationCacheAsync(pageIdx);
                }

                var slot = _slots[pageIdx];
                bool pageExceedsViewport = slot.ScaledWidth > vw + 40 || slot.ScaledHeight > vh + 40;
                bool useViewportTile = _effectiveZoomPercent >= _tileRenderThreshold && pageExceedsViewport;

                string renderKey = BuildRenderKey(
                    slot, pageIdx, rasterScale, vw, vh,
                    out int fullW, out int fullH,
                    out int clipLeft, out int clipTop, out int clipW, out int clipH,
                    out bool tileThisPage);

                if (useViewportTile && !tileThisPage)
                {
                    // If active page still has no image (e.g. ChangeView offset hasn't settled on wake), render full page instead of leaving it blank white!
                    if (pageIdx == center && slot.PageImage.Source is null)
                    {
                        tileThisPage = false;
                        renderKey = $"{fullW}x{fullH}|{_readingMode}|False|0,0,{fullW},{fullH}";
                    }
                    else
                    {
                        continue;
                    }
                }

                if (slot.RenderedKey == renderKey && slot.PageImage.Source is not null)
                {
                    continue;
                }

                try
                {
                    using var rendered = await _pdfium.RenderPageAsync(
                        docHandleSnapshot,
                        pageIdx,
                        fullW,
                        fullH,
                        clipLeft,
                        clipTop,
                        clipW,
                        clipH,
                        tileThisPage,
                        _readingMode,
                        ct);

                    if (rendered is null || ct.IsCancellationRequested || !ReferenceEquals(_renderCts, cts) || !ReferenceEquals(_session, sessionSnapshot))
                    {
                        return;
                    }

                    if (rendered.Width <= 0 || rendered.Height <= 0 || rendered.DataLength < rendered.Width * rendered.Height * 4)
                    {
                        continue;
                    }

                    // Ensure UI-thread WriteableBitmap creation & assignment
                    var wb = new WriteableBitmap(rendered.Width, rendered.Height);
                    using (var stream = wb.PixelBuffer.AsStream())
                    {
                        stream.Write(rendered.Pixels);
                    }
                    wb.Invalidate();

                    if (ct.IsCancellationRequested || !ReferenceEquals(_renderCts, cts) || !ReferenceEquals(_session, sessionSnapshot))
                    {
                        return;
                    }

                    if (rendered.IsViewportTile)
                    {
                        double dipX = rendered.ClipLeftPx / rasterScale;
                        double dipY = rendered.ClipTopPx / rasterScale;
                        slot.PageImage.Width = rendered.Width / rasterScale;
                        slot.PageImage.Height = rendered.Height / rasterScale;
                        Canvas.SetLeft(slot.PageImage, dipX);
                        Canvas.SetTop(slot.PageImage, dipY);
                    }
                    else
                    {
                        slot.PageImage.Width = slot.ScaledWidth;
                        slot.PageImage.Height = slot.ScaledHeight;
                        Canvas.SetLeft(slot.PageImage, 0);
                        Canvas.SetTop(slot.PageImage, 0);
                    }

                    slot.PageImage.Visibility = Visibility.Visible;
                    slot.PageImage.Opacity = 1.0;
                    slot.PageImage.Source = wb;
                    slot.RenderedKey = renderKey;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    StatusMessage?.Invoke(this, $"Render error on page {pageIdx + 1}: {ex.Message}");
                }
            }
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _renderCts, null, cts) == cts)
            {
                _inFlightCenterPage = -1;
                _inFlightCenterKey = string.Empty;
            }
            cts.Dispose();
        }
    }

    private void OnViewportPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down))
        {
            int delta = e.GetCurrentPoint(PdfScrollViewer).Properties.MouseWheelDelta;
            if (delta != 0)
            {
                ZoomDeltaRequested?.Invoke(this, delta > 0 ? +1 : -1);
                e.Handled = true;
            }
        }
    }

    private void OnPanePointerPressed(object sender, PointerRoutedEventArgs e) => Activated?.Invoke(this, EventArgs.Empty);

    private void OnViewportRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);

        // Guard safely when no PDF is open or session handle is hibernated
        if (_pdfium is null || _session is null || _session.DocumentHandle == IntPtr.Zero || _slots.Count == 0)
        {
            e.Handled = true;
            return;
        }

        // Resolve clicked page slot and normalized page coordinates without triggering drag/pan
        PageSlot? hitSlot = null;
        Point hitDip = default;
        foreach (var slot in _slots)
        {
            Point p = e.GetPosition(slot.DrawingCanvas);
            if (p.X >= 0 && p.Y >= 0 && p.X <= slot.ScaledWidth && p.Y <= slot.ScaledHeight)
            {
                hitSlot = slot;
                hitDip = p;
                break;
            }
        }

        if (hitSlot is null)
        {
            int fallbackIdx = Math.Clamp(_session.CurrentPageIndex, 0, _slots.Count - 1);
            hitSlot = _slots[fallbackIdx];
            hitDip = new Point(hitSlot.ScaledWidth * 0.5, Math.Min(120, hitSlot.ScaledHeight * 0.25));
        }

        _ctxSlot = hitSlot;
        _ctxClickDip = hitDip;
        (_ctxNormX, _ctxNormY) = ToNorm(hitSlot, hitDip);

        if (!_pageAnnotations.ContainsKey(hitSlot.PageIndex) && _annotationCacheLoading.Add(hitSlot.PageIndex))
        {
            _ = RefreshPageAnnotationCacheAsync(hitSlot.PageIndex);
        }
        _ctxHitAnnot = HitTestAnnotation(hitSlot.PageIndex, _ctxNormX, _ctxNormY);

        CtxToggleAnnotateMode.IsChecked = _isAnnotateModeActive;
        CtxStickyNote.IsEnabled = _ctxSlot is not null;
        CtxClearAnnotation.Text = _ctxHitAnnot is not null
            ? $"Delete {_ctxHitAnnot.SubtypeLabel}"
            : "Clear Page Ink";
        CtxUndo.IsEnabled = _session.UndoStack.Count > 0;
        CtxRedo.IsEnabled = _session.RedoStack.Count > 0;

        PdfContextMenu.ShowAt(PdfScrollViewer, e.GetPosition(PdfScrollViewer));
        e.Handled = true;
    }

    private void OnCtxToggleAnnotateModeClick(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        ToggleAnnotateModeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnCtxHighlightClick(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        AnnotationToolRequested?.Invoke(this, PdfEditorTool.Highlight);
        StatusMessage?.Invoke(this, "Highlight tool active — drag across text or scanned region");
    }

    private void OnCtxPenClick(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        AnnotationToolRequested?.Invoke(this, PdfEditorTool.Pen);
        StatusMessage?.Invoke(this, "Pen tool active — draw directly on page (hold Shift for straight line)");
    }

    private void OnCtxStickyNoteClick(object sender, RoutedEventArgs e)
    {
        if (_session is null || _session.DocumentHandle == IntPtr.Zero || _ctxSlot is null) return;
        var slot = _ctxSlot;
        var clickDip = _ctxClickDip;
        var nx = _ctxNormX;
        var ny = _ctxNormY;
        var editing = _ctxHitAnnot is { Subtype: PdfiumNative.FPDF_ANNOT_TEXT or PdfiumNative.FPDF_ANNOT_FREETEXT }
            ? _ctxHitAnnot
            : null;

        // Switch tool first so SetEditorOptions does not immediately dismiss the popup we open next
        AnnotationToolRequested?.Invoke(this, PdfEditorTool.StickyNote);
        OpenInlinePopup(slot, clickDip, nx, ny, 0.24, 0.12, isSticky: true, editingAnnot: editing);
    }

    private void OnCtxEraserClick(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        AnnotationToolRequested?.Invoke(this, PdfEditorTool.Eraser);
        StatusMessage?.Invoke(this, "Eraser tool active — hover and click any annotation to delete");
    }

    private async void OnCtxClearAnnotationClick(object sender, RoutedEventArgs e)
    {
        if (_session is null || _session.DocumentHandle == IntPtr.Zero) return;

        if (_ctxHitAnnot is not null)
        {
            var target = _ctxHitAnnot;
            _ctxHitAnnot = null;
            await DeleteAnnotationAsync(target.PageIndex, target.Key, target.AnnotIndex);
            return;
        }

        int pageIdx = _ctxSlot?.PageIndex ?? _session.CurrentPageIndex;
        int removed = await _pdfium!.RemoveInkAnnotationsOnPageAsync(_session.DocumentHandle, pageIdx);
        if (removed > 0)
        {
            _selectedAnnot = null;
            RedrawAllSearchHighlights();
            MarkSessionModified(pageIdx, $"Cleared {removed} ink annotation(s) on page {pageIdx + 1}");
        }
        else
        {
            StatusMessage?.Invoke(this, "No ink annotation found on this page to clear");
        }
    }

    private async void OnCtxUndoClick(object sender, RoutedEventArgs e)
    {
        if (_session is null || _session.DocumentHandle == IntPtr.Zero) return;
        await UndoLastAnnotationAsync();
    }

    private async void OnCtxRedoClick(object sender, RoutedEventArgs e)
    {
        if (_session is null || _session.DocumentHandle == IntPtr.Zero) return;
        await RedoLastAnnotationAsync();
    }

    // =========================================================================
    // Phase 4: Interactive Highlights, Scanned Marker, FreeText, Shapes & Edit
    // =========================================================================

    public void RefreshPageSlotSize(int pageIndex, float widthPt, float heightPt)
    {
        if (pageIndex < 0 || pageIndex >= _slots.Count) return;
        _slots[pageIndex].WidthPt = Math.Max(72f, widthPt);
        _slots[pageIndex].HeightPt = Math.Max(72f, heightPt);
        _slots[pageIndex].RenderedKey = string.Empty;
        UpdateAllSlotDimensions();
        InvalidatePageAndRender(pageIndex);
    }

    public void InvalidatePageAndRender(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= _slots.Count) return;
        _slots[pageIndex].RenderedKey = string.Empty;
        _ = RefreshPageAnnotationCacheAsync(pageIndex);
        ScheduleRender(immediate: true);
    }

    public void ScrollToAnnotation(PdfAnnotationViewItem item)
    {
        if (item.PageIndex < 0 || item.PageIndex >= _slots.Count) return;
        JumpToPage(item.PageIndex);
        if (_pageAnnotations.TryGetValue(item.PageIndex, out var list))
        {
            _selectedAnnot = list.FirstOrDefault(a => a.Key == item.Key || a.AnnotIndex == item.AnnotIndex);
            RedrawAllSearchHighlights();
        }
    }

    public async Task<int> ClearCurrentPageInkAsync()
    {
        if (_session is null || _session.DocumentHandle == IntPtr.Zero || _pdfium is null) return 0;
        int pageIdx = _session.CurrentPageIndex;
        int removed = await _pdfium.RemoveInkAnnotationsOnPageAsync(_session.DocumentHandle, pageIdx);
        if (removed > 0)
        {
            _selectedAnnot = null;
            RedrawAllSearchHighlights();
            MarkSessionModified(pageIdx, $"Cleared {removed} ink stroke(s) on page {pageIdx + 1}");
        }
        return removed;
    }

    public async Task<bool> DeleteSelectedAnnotationAsync()
    {
        if (_selectedAnnot is null || _session is null || _session.DocumentHandle == IntPtr.Zero || _pdfium is null)
        {
            return false;
        }

        var target = _selectedAnnot;
        bool ok = await _pdfium.RemoveAnnotationAsync(_session.DocumentHandle, target.PageIndex, target.Key, target.AnnotIndex);
        if (ok)
        {
            _selectedAnnot = null;
            RedrawAllSearchHighlights();
            MarkSessionModified(target.PageIndex, "Deleted annotation");
        }
        return ok;
    }

    public async Task<bool> DeleteAnnotationAsync(int pageIndex, string key, int fallbackAnnotIndex)
    {
        if (_session is null || _session.DocumentHandle == IntPtr.Zero || _pdfium is null) return false;

        bool ok = await _pdfium.RemoveAnnotationAsync(_session.DocumentHandle, pageIndex, key, fallbackAnnotIndex);
        if (ok)
        {
            if (_selectedAnnot is not null && _selectedAnnot.PageIndex == pageIndex &&
                (_selectedAnnot.Key == key || _selectedAnnot.AnnotIndex == fallbackAnnotIndex))
            {
                _selectedAnnot = null;
                RedrawAllSearchHighlights();
            }
            MarkSessionModified(pageIndex, "Removed annotation");
        }
        return ok;
    }

    public async Task<bool> UndoLastAnnotationAsync()
    {
        if (_session is null || _session.DocumentHandle == IntPtr.Zero || _pdfium is null || _session.UndoStack.Count == 0)
        {
            return false;
        }

        var action = _session.UndoStack.Pop();
        bool changed = false;

        if (action.Kind == PdfAnnotActionKind.MoveAnnot)
        {
            changed = await _pdfium.MoveAnnotationAsync(
                _session.DocumentHandle, action.PageIndex, action.AnnotKey, action.AnnotIndex,
                -action.DeltaNormX, -action.DeltaNormY);
        }
        else
        {
            changed = await _pdfium.RemoveAnnotationAsync(
                _session.DocumentHandle, action.PageIndex, action.AnnotKey, action.AnnotIndex);
        }

        if (changed)
        {
            _session.RedoStack.Push(action);
            _selectedAnnot = null;
            RedrawAllSearchHighlights();
            MarkSessionModified(action.PageIndex, "Undid last markup");
        }
        return changed;
    }

    public async Task<bool> RedoLastAnnotationAsync()
    {
        if (_session is null || _session.DocumentHandle == IntPtr.Zero || _pdfium is null || _session.RedoStack.Count == 0)
        {
            return false;
        }

        var action = _session.RedoStack.Pop();
        string? newKey = null;
        bool changed = false;

        switch (action.Kind)
        {
            case PdfAnnotActionKind.CreateMarkup:
                newKey = await _pdfium.AddTextMarkupAnnotationAsync(
                    _session.DocumentHandle, action.PageIndex, action.Subtype,
                    action.Quads, action.Contents, action.R, action.G, action.B, action.A);
                changed = newKey is not null;
                break;

            case PdfAnnotActionKind.CreateInk:
                newKey = await _pdfium.AddInkAnnotationAsync(
                    _session.DocumentHandle, action.PageIndex, action.InkStrokesNorm,
                    action.R, action.G, action.B, action.A, action.StrokeOrFontSizePt, action.SubjLabel);
                changed = newKey is not null;
                break;

            case PdfAnnotActionKind.CreateShape:
                newKey = await _pdfium.AddShapeAnnotationAsync(
                    _session.DocumentHandle, action.PageIndex, action.Subtype,
                    action.StartNormX, action.StartNormY, action.EndNormX, action.EndNormY,
                    action.R, action.G, action.B, action.A,
                    action.HasFill, action.FillR, action.FillG, action.FillB, action.FillA,
                    action.StrokeOrFontSizePt, action.SubjLabel);
                changed = newKey is not null;
                break;

            case PdfAnnotActionKind.CreateFreeText:
                newKey = await _pdfium.AddFreeTextAnnotationAsync(
                    _session.DocumentHandle, action.PageIndex,
                    action.StartNormX, action.StartNormY,
                    action.EndNormX - action.StartNormX, action.EndNormY - action.StartNormY,
                    action.Contents, action.StrokeOrFontSizePt, action.R, action.G, action.B);
                changed = newKey is not null;
                break;

            case PdfAnnotActionKind.CreateStickyNote:
                newKey = await _pdfium.AddStickyNoteAnnotationAsync(
                    _session.DocumentHandle, action.PageIndex,
                    action.StartNormX, action.StartNormY, action.Contents, action.R, action.G, action.B);
                changed = newKey is not null;
                break;

            case PdfAnnotActionKind.MoveAnnot:
                changed = await _pdfium.MoveAnnotationAsync(
                    _session.DocumentHandle, action.PageIndex, action.AnnotKey, action.AnnotIndex,
                    action.DeltaNormX, action.DeltaNormY);
                newKey = action.AnnotKey;
                break;
        }

        if (changed)
        {
            if (newKey is not null) action.AnnotKey = newKey;
            _session.UndoStack.Push(action);
            MarkSessionModified(action.PageIndex, "Redid markup");
        }
        return changed;
    }

    private async Task RefreshPageAnnotationCacheAsync(int pageIndex)
    {
        if (_pdfium is null || _session is null || _session.DocumentHandle == IntPtr.Zero)
        {
            _annotationCacheLoading.Remove(pageIndex);
            return;
        }
        try
        {
            var annots = await _pdfium.GetPageAnnotationsAsync(_session.DocumentHandle, pageIndex);
            _pageAnnotations[pageIndex] = annots.ToList();
        }
        catch
        {
            // Ignore transient read failure
        }
        finally
        {
            _annotationCacheLoading.Remove(pageIndex);
        }
    }

    private void MarkSessionModified(int pageIndex, string statusMsg)
    {
        if (_session is not null)
        {
            _session.IsDirty = true;
        }
        InvalidatePageAndRender(pageIndex);
        AnnotationsModified?.Invoke(this, EventArgs.Empty);
        StatusMessage?.Invoke(this, statusMsg);
    }

    private void DismissSelectionAndPopups()
    {
        CancelSafely(ref _selectionPreviewCts);
        _activeSelection = null;
        SelectionMiniBar.Visibility = Visibility.Collapsed;
        InlineTextPopup.Visibility = Visibility.Collapsed;
        RedrawAllSearchHighlights();
    }

    private static (double NormX, double NormY) ToNorm(PageSlot slot, Point ptDip)
    {
        return (Math.Clamp(ptDip.X / Math.Max(1.0, slot.ScaledWidth), 0.0, 1.0),
                Math.Clamp(ptDip.Y / Math.Max(1.0, slot.ScaledHeight), 0.0, 1.0));
    }

    private void OnPageCanvasPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        Activated?.Invoke(this, EventArgs.Empty);

        if (_pdfium is null || _session is null || _session.DocumentHandle == IntPtr.Zero) return;
        if (sender is not Canvas canvas || canvas.Tag is not PageSlot slot) return;

        var ptProps = e.GetCurrentPoint(canvas).Properties;
        if (!ptProps.IsLeftButtonPressed) return;

        Point pt = e.GetCurrentPoint(canvas).Position;
        var (nx, ny) = ToNorm(slot, pt);

        // Kick off non-blocking annotation cache fetch if missing (never await before CapturePointer!)
        if (!_pageAnnotations.ContainsKey(slot.PageIndex) && _annotationCacheLoading.Add(slot.PageIndex))
        {
            _ = RefreshPageAnnotationCacheAsync(slot.PageIndex);
        }

        // Eraser tool: instant delete of clicked annotation
        if (_activeTool == PdfEditorTool.Eraser)
        {
            var hit = HitTestAnnotation(slot.PageIndex, nx, ny);
            if (hit is not null)
            {
                _eraserHoverAnnot = null;
                _eraserHoverSlot = null;
                ClearPreviewShapes(slot);
                _ = DeleteAnnotationAsync(slot.PageIndex, hit.Key, hit.AnnotIndex);
            }
            else if (!_pageAnnotations.ContainsKey(slot.PageIndex))
            {
                _ = TryDeleteAfterCacheLoadAsync(slot, nx, ny);
            }
            e.Handled = true;
            return;
        }

        // Sticky Note tool: open inline note editor right away
        if (_activeTool == PdfEditorTool.StickyNote)
        {
            var existing = HitTestAnnotation(slot.PageIndex, nx, ny);
            OpenInlinePopup(slot, pt, nx, ny, 0.24, 0.12, isSticky: true, editingAnnot: existing);
            e.Handled = true;
            return;
        }

        // Select tool: check if user clicked an existing annotation to select/move it
        if (_activeTool == PdfEditorTool.Select)
        {
            DismissSelectionAndPopups();
            var hit = HitTestAnnotation(slot.PageIndex, nx, ny);
            if (hit is not null)
            {
                _selectedAnnot = hit;
                _isMovingSelectedAnnot = true;
                RedrawAllSearchHighlights();
            }
            else
            {
                _selectedAnnot = null;
                _isMovingSelectedAnnot = false;
            }
        }
        else
        {
            DismissSelectionAndPopups();
        }

        // Capture pointer and initialize drag state SYNCHRONOUSLY to eliminate fast-drag race conditions!
        _dragGeneration++;
        int myGen = _dragGeneration;
        _dragSlot = slot;
        _dragPointerId = e.Pointer.PointerId;
        _dragStartDip = pt;
        _dragCurrentDip = pt;
        _lastStrokeDip = pt;
        _dragIsSmartMarkerFallback = false;
        _dragCheckingTextLayer = false;
        _dragReleasedDuringTextCheck = false;
        _activeStrokeNorm.Clear();
        _activeStrokeNorm.Add((nx, ny));
        canvas.CapturePointer(e.Pointer);
        e.Handled = true;

        if (_activeTool is PdfEditorTool.Pen or PdfEditorTool.MarkerInk)
        {
            StartLiveInkPolyline(slot, pt);
        }
        else if (_activeTool is PdfEditorTool.MarkerBox or PdfEditorTool.Whiteout or PdfEditorTool.Rectangle or PdfEditorTool.Circle or PdfEditorTool.Line)
        {
            StartLiveShapePreview(slot, pt);
        }
        else if (_activeTool == PdfEditorTool.Highlight)
        {
            _dragCheckingTextLayer = true;
            _ = DetectHighlightTextLayerAsync(slot, myGen, e.Pointer, nx, ny);
        }
    }

    private async Task TryDeleteAfterCacheLoadAsync(PageSlot slot, double nx, double ny)
    {
        await RefreshPageAnnotationCacheAsync(slot.PageIndex);
        var hit = HitTestAnnotation(slot.PageIndex, nx, ny);
        if (hit is not null)
        {
            await DeleteAnnotationAsync(slot.PageIndex, hit.Key, hit.AnnotIndex);
        }
    }

    private async Task DetectHighlightTextLayerAsync(PageSlot slot, int gen, Pointer pointer, double nx, double ny)
    {
        if (_pdfium is null || _session is null || _session.DocumentHandle == IntPtr.Zero) return;

        bool hasText = await _pdfium.HasSelectableTextAtPointAsync(_session.DocumentHandle, slot.PageIndex, nx, ny);
        if (gen != _dragGeneration) return;

        _dragCheckingTextLayer = false;
        if (!hasText)
        {
            _dragIsSmartMarkerFallback = true;
            CancelSafely(ref _selectionPreviewCts);
            _activeSelection = null;
            RedrawAllSearchHighlights();
            StatusMessage?.Invoke(this, "Scanned/non-text region detected — Marker Highlighter active");

            if (!_dragReleasedDuringTextCheck && ReferenceEquals(_dragSlot, slot))
            {
                // Draw all points already moved while the check ran!
                StartLiveInkPolyline(slot, _dragStartDip);
                if (_previewPolyline is not null)
                {
                    _previewPolyline.Points.Clear();
                    foreach (var p in _activeStrokeNorm)
                    {
                        _previewPolyline.Points.Add(new Point(p.NormX * slot.ScaledWidth, p.NormY * slot.ScaledHeight));
                    }
                }
            }
        }

        // If user already released before the text check returned, finalize immediately!
        if (_dragReleasedDuringTextCheck && ReferenceEquals(_dragSlot, slot))
        {
            await FinalizePointerReleaseAsync(slot, _dragStartDip, _dragPendingEndDip, _dragIsSmartMarkerFallback, pointer);
        }
    }

    private void OnPageCanvasPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragSlot is null && _activeTool == PdfEditorTool.Eraser && sender is Canvas hoverCanvas && hoverCanvas.Tag is PageSlot hoverSlot)
        {
            if (!_pageAnnotations.ContainsKey(hoverSlot.PageIndex) && _annotationCacheLoading.Add(hoverSlot.PageIndex))
            {
                _ = RefreshPageAnnotationCacheAsync(hoverSlot.PageIndex);
            }
            UpdateEraserHoverPreview(hoverSlot, e.GetCurrentPoint(hoverCanvas).Position);
            return;
        }

        if (_dragSlot is null || e.Pointer.PointerId != _dragPointerId || sender is not Canvas canvas || !ReferenceEquals(canvas, _dragSlot.DrawingCanvas))
        {
            return;
        }

        if (_session is null || _session.DocumentHandle == IntPtr.Zero || _pdfium is null) return;

        Point pt = e.GetCurrentPoint(canvas).Position;
        pt = new Point(Math.Clamp(pt.X, 0, _dragSlot.ScaledWidth), Math.Clamp(pt.Y, 0, _dragSlot.ScaledHeight));
        _dragCurrentDip = pt;
        var (nx, ny) = ToNorm(_dragSlot, pt);

        // Moving selected annotation
        if (_activeTool == PdfEditorTool.Select && _isMovingSelectedAnnot && _selectedAnnot is not null)
        {
            UpdateMovePreviewOverlay(_dragSlot, _selectedAnnot, pt.X - _dragStartDip.X, pt.Y - _dragStartDip.Y);
            return;
        }

        // Record stroke points even while Highlight is detecting whether the page is scanned!
        if (_dragCheckingTextLayer)
        {
            double ddx0 = pt.X - _lastStrokeDip.X;
            double ddy0 = pt.Y - _lastStrokeDip.Y;
            if ((ddx0 * ddx0) + (ddy0 * ddy0) >= 3.2)
            {
                _lastStrokeDip = pt;
                _activeStrokeNorm.Add((nx, ny));
            }
            return;
        }

        // Ink / Scanned Marker live stroke (Shift = straight line snap for neat highlights/underlines!)
        if (_activeTool is PdfEditorTool.Pen or PdfEditorTool.MarkerInk || _dragIsSmartMarkerFallback)
        {
            bool shiftHeld = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            if (shiftHeld)
            {
                Point snapped = SnapLinePoint(_dragStartDip, pt);
                var (snx, sny) = ToNorm(_dragSlot, _dragStartDip);
                var (enx, eny) = ToNorm(_dragSlot, snapped);
                _activeStrokeNorm.Clear();
                _activeStrokeNorm.Add((snx, sny));
                _activeStrokeNorm.Add((enx, eny));
                if (_previewPolyline is not null)
                {
                    _previewPolyline.Points.Clear();
                    _previewPolyline.Points.Add(_dragStartDip);
                    _previewPolyline.Points.Add(snapped);
                }
                return;
            }

            double ddx = pt.X - _lastStrokeDip.X;
            double ddy = pt.Y - _lastStrokeDip.Y;
            if ((ddx * ddx) + (ddy * ddy) >= 3.2) // ~1.8 DIP jitter filter
            {
                _lastStrokeDip = pt;
                _activeStrokeNorm.Add((nx, ny));
                _previewPolyline?.Points.Add(pt);
            }
            return;
        }

        // Rubber-band box / circle / line preview
        if (_activeTool is PdfEditorTool.MarkerBox or PdfEditorTool.Whiteout or PdfEditorTool.Rectangle or PdfEditorTool.Circle or PdfEditorTool.Line)
        {
            UpdateLiveShapePreview(_dragStartDip, pt);
            return;
        }

        // Live text selection / highlight / underline / strikeout preview (throttled ~45ms)
        if (_activeTool is PdfEditorTool.Select or PdfEditorTool.Highlight or PdfEditorTool.Underline or PdfEditorTool.Strikeout)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastSelectQueryUtc).TotalMilliseconds < 45) return;
            _lastSelectQueryUtc = now;

            var (snx, sny) = ToNorm(_dragSlot, _dragStartDip);
            UpdateLiveTextSelectionAsync(_dragSlot, snx, sny, nx, ny, showPreviewOnly: true);
        }
    }

    private async void OnPageCanvasPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragSlot is null || e.Pointer.PointerId != _dragPointerId) return;

        var slot = _dragSlot;
        Point endDip = new(
            Math.Clamp(e.GetCurrentPoint(slot.DrawingCanvas).Position.X, 0, slot.ScaledWidth),
            Math.Clamp(e.GetCurrentPoint(slot.DrawingCanvas).Position.Y, 0, slot.ScaledHeight));

        if (_dragCheckingTextLayer)
        {
            _dragReleasedDuringTextCheck = true;
            _dragPendingEndDip = endDip;
            try { slot.DrawingCanvas.ReleasePointerCapture(e.Pointer); } catch { }
            return;
        }

        await FinalizePointerReleaseAsync(slot, _dragStartDip, endDip, _dragIsSmartMarkerFallback, e.Pointer);
    }

    private async Task FinalizePointerReleaseAsync(PageSlot slot, Point startDip, Point endDip, bool wasSmartMarker, Pointer pointer)
    {
        bool shiftHeld = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (shiftHeld && (_activeTool is PdfEditorTool.Pen or PdfEditorTool.MarkerInk || wasSmartMarker))
        {
            Point snapped = SnapLinePoint(startDip, endDip);
            var (snx0, sny0) = ToNorm(slot, startDip);
            var (enx0, eny0) = ToNorm(slot, snapped);
            _activeStrokeNorm.Clear();
            _activeStrokeNorm.Add((snx0, sny0));
            _activeStrokeNorm.Add((enx0, eny0));
        }

        ReleaseActiveDrag(slot, pointer);

        if (_pdfium is null || _session is null || _session.DocumentHandle == IntPtr.Zero) return;

        var (snx, sny) = ToNorm(slot, startDip);
        var (enx, eny) = ToNorm(slot, endDip);
        double dx = endDip.X - startDip.X;
        double dy = endDip.Y - startDip.Y;
        double distDip = Math.Sqrt((dx * dx) + (dy * dy));

        // Finish moving an existing annotation
        if (_activeTool == PdfEditorTool.Select && _isMovingSelectedAnnot && _selectedAnnot is not null)
        {
            _isMovingSelectedAnnot = false;
            ClearPreviewShapes(slot);
            if (distDip >= 4)
            {
                double dnx = enx - snx;
                double dny = eny - sny;
                var target = _selectedAnnot;
                if (await _pdfium.MoveAnnotationAsync(_session.DocumentHandle, target.PageIndex, target.Key, target.AnnotIndex, dnx, dny))
                {
                    _session.UndoStack.Push(new PdfAnnotEditAction
                    {
                        Kind = PdfAnnotActionKind.MoveAnnot,
                        PageIndex = target.PageIndex,
                        AnnotKey = target.Key,
                        AnnotIndex = target.AnnotIndex,
                        DeltaNormX = dnx,
                        DeltaNormY = dny
                    });
                    _session.RedoStack.Clear();
                    MarkSessionModified(slot.PageIndex, $"Moved {target.SubtypeLabel}");
                }
            }
            return;
        }

        // FreeText tool: click or drag opens inline input positioned cleanly at box
        if (_activeTool == PdfEditorTool.FreeText)
        {
            double boxW = Math.Abs(enx - snx);
            double boxH = Math.Abs(eny - sny);
            OpenInlinePopup(
                slot,
                new Point(Math.Min(startDip.X, endDip.X), Math.Min(startDip.Y, endDip.Y)),
                Math.Min(snx, enx),
                Math.Min(sny, eny),
                boxW >= 0.08 ? boxW : 0.28,
                boxH >= 0.04 ? boxH : 0.08,
                isSticky: false,
                editingAnnot: null);
            return;
        }

        // Ink Pen or Scanned-PDF Marker
        if (_activeTool is PdfEditorTool.Pen or PdfEditorTool.MarkerInk || wasSmartMarker)
        {
            ClearPreviewShapes(slot);
            if (_activeStrokeNorm.Count >= 2)
            {
                bool isMarker = _activeTool == PdfEditorTool.MarkerInk || wasSmartMarker;
                byte alpha = isMarker ? _activeColor.HighlightAlpha : _activeColor.InkAlpha;
                float widthPt = isMarker ? _highlighterWidthPt : _strokeWidthPt;
                string subj = isMarker ? "Marker" : "Pen";
                var smoothed = SmoothInkStroke(_activeStrokeNorm);
                var strokeCopy = new List<IReadOnlyList<(double, double)>> { smoothed };

                string? key = await _pdfium.AddInkAnnotationAsync(
                    _session.DocumentHandle, slot.PageIndex, strokeCopy,
                    _activeColor.R, _activeColor.G, _activeColor.B, alpha, widthPt, subj);

                if (key is not null)
                {
                    _session.UndoStack.Push(new PdfAnnotEditAction
                    {
                        Kind = PdfAnnotActionKind.CreateInk,
                        PageIndex = slot.PageIndex,
                        AnnotKey = key,
                        SubjLabel = subj,
                        R = _activeColor.R,
                        G = _activeColor.G,
                        B = _activeColor.B,
                        A = alpha,
                        StrokeOrFontSizePt = widthPt,
                        InkStrokesNorm = strokeCopy
                    });
                    _session.RedoStack.Clear();
                    MarkSessionModified(slot.PageIndex, $"Added {subj}");
                }
            }
            return;
        }

        // Geometric Shapes, Whiteout, and Scanned Marker Box
        if (_activeTool is PdfEditorTool.MarkerBox or PdfEditorTool.Whiteout or PdfEditorTool.Rectangle or PdfEditorTool.Circle or PdfEditorTool.Line)
        {
            ClearPreviewShapes(slot);
            if (distDip < 6) return;

            int subtype = _activeTool switch
            {
                PdfEditorTool.Circle => PdfiumNative.FPDF_ANNOT_CIRCLE,
                PdfEditorTool.Line => PdfiumNative.FPDF_ANNOT_LINE,
                _ => PdfiumNative.FPDF_ANNOT_SQUARE
            };

            bool isWhiteout = _activeTool == PdfEditorTool.Whiteout;
            bool isMarkerBox = _activeTool == PdfEditorTool.MarkerBox;

            byte sr = isWhiteout ? (byte)255 : _activeColor.R;
            byte sg = isWhiteout ? (byte)255 : _activeColor.G;
            byte sb = isWhiteout ? (byte)255 : _activeColor.B;
            byte sa = isMarkerBox ? _activeColor.HighlightAlpha : (byte)255;

            bool hasFill = isWhiteout || isMarkerBox;
            byte fr = sr, fg = sg, fb = sb, fa = isWhiteout ? (byte)255 : _activeColor.HighlightAlpha;
            float borderW = isWhiteout || isMarkerBox ? 0f : _strokeWidthPt;
            string subj = _activeTool switch
            {
                PdfEditorTool.Whiteout => "Whiteout",
                PdfEditorTool.MarkerBox => "Marker Box",
                PdfEditorTool.Circle => "Circle",
                PdfEditorTool.Line => "Line",
                _ => "Rectangle"
            };

            string? key = await _pdfium.AddShapeAnnotationAsync(
                _session.DocumentHandle, slot.PageIndex, subtype,
                snx, sny, enx, eny, sr, sg, sb, sa, hasFill, fr, fg, fb, fa, borderW, subj);

            if (key is not null)
            {
                _session.UndoStack.Push(new PdfAnnotEditAction
                {
                    Kind = PdfAnnotActionKind.CreateShape,
                    PageIndex = slot.PageIndex,
                    AnnotKey = key,
                    Subtype = subtype,
                    SubjLabel = subj,
                    R = sr,
                    G = sg,
                    B = sb,
                    A = sa,
                    HasFill = hasFill,
                    FillR = fr,
                    FillG = fg,
                    FillB = fb,
                    FillA = fa,
                    StrokeOrFontSizePt = borderW,
                    StartNormX = snx,
                    StartNormY = sny,
                    EndNormX = enx,
                    EndNormY = eny
                });
                _session.RedoStack.Clear();
                MarkSessionModified(slot.PageIndex, $"Added {subj}");
            }
            return;
        }

        // Text Selection & Text Markup Commit (Select / Highlight / Underline / Strikeout)
        if (_activeTool is PdfEditorTool.Select or PdfEditorTool.Highlight or PdfEditorTool.Underline or PdfEditorTool.Strikeout)
        {
            if (distDip < 4)
            {
                _activeSelection = null;
                RedrawAllSearchHighlights();
                return;
            }

            var sel = await _pdfium.SelectTextRangeAsync(_session.DocumentHandle, slot.PageIndex, snx, sny, enx, eny);
            if (sel is null || sel.UserQuads.Count == 0)
            {
                _activeSelection = null;
                RedrawAllSearchHighlights();
                return;
            }

            if (_activeTool == PdfEditorTool.Select)
            {
                _activeSelection = sel;
                RedrawAllSearchHighlights();
                ShowSelectionMiniBar(slot, sel);
            }
            else
            {
                int subtype = _activeTool switch
                {
                    PdfEditorTool.Underline => PdfiumNative.FPDF_ANNOT_UNDERLINE,
                    PdfEditorTool.Strikeout => PdfiumNative.FPDF_ANNOT_STRIKEOUT,
                    _ => PdfiumNative.FPDF_ANNOT_HIGHLIGHT
                };

                byte alpha = subtype == PdfiumNative.FPDF_ANNOT_HIGHLIGHT ? _activeColor.HighlightAlpha : (byte)245;
                await CommitSelectionMarkupAsync(sel, subtype, _activeColor.R, _activeColor.G, _activeColor.B, alpha);
            }
        }
    }

    private void OnPageCanvasPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_dragSlot is not null)
        {
            _dragGeneration++;
            _dragCheckingTextLayer = false;
            _dragReleasedDuringTextCheck = false;
            ClearPreviewShapes(_dragSlot);
            ReleaseActiveDrag(_dragSlot, e.Pointer);
        }
    }

    private void OnPageCanvasPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_dragSlot is null && _activeTool == PdfEditorTool.Eraser && _eraserHoverSlot is not null)
        {
            ClearPreviewShapes(_eraserHoverSlot);
            _eraserHoverSlot = null;
            _eraserHoverAnnot = null;
        }
    }

    private async void OnPageCanvasDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_activeTool != PdfEditorTool.Select || sender is not Canvas canvas || canvas.Tag is not PageSlot slot)
        {
            return;
        }

        Point pt = e.GetPosition(canvas);
        var (nx, ny) = ToNorm(slot, pt);
        if (!_pageAnnotations.ContainsKey(slot.PageIndex))
        {
            await RefreshPageAnnotationCacheAsync(slot.PageIndex);
        }

        var hit = HitTestAnnotation(slot.PageIndex, nx, ny);
        if (hit is not null && (hit.Subtype == PdfiumNative.FPDF_ANNOT_TEXT || hit.Subtype == PdfiumNative.FPDF_ANNOT_FREETEXT))
        {
            OpenInlinePopup(slot, pt, nx, ny, 0.26, 0.10, hit.Subtype == PdfiumNative.FPDF_ANNOT_TEXT, hit);
            e.Handled = true;
        }
    }

    private void ReleaseActiveDrag(PageSlot slot, Pointer pointer)
    {
        try { slot.DrawingCanvas.ReleasePointerCapture(pointer); } catch { }
        _dragSlot = null;
        _previewPolyline = null;
        _previewShape = null;
    }

    private void ClearPreviewShapes(PageSlot slot)
    {
        slot.DrawingCanvas.Children.Clear();
        _previewPolyline = null;
        _previewShape = null;
    }

    private void StartLiveInkPolyline(PageSlot slot, Point startPt)
    {
        bool isMarker = _activeTool == PdfEditorTool.MarkerInk || _dragIsSmartMarkerFallback;
        byte alpha = isMarker ? (byte)112 : (byte)242;
        double dipScale = (_effectiveZoomPercent / 100.0) * BaseDipScale;
        double thickness = Math.Max(1.4, (isMarker ? _highlighterWidthPt : _strokeWidthPt) * dipScale);

        var poly = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromArgb(alpha, _activeColor.R, _activeColor.G, _activeColor.B)),
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            UseLayoutRounding = false,
            IsHitTestVisible = false
        };
        poly.Points.Add(startPt);
        _previewPolyline = poly;
        slot.DrawingCanvas.Children.Add(poly);
    }

    private static Point SnapLinePoint(Point start, Point end)
    {
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        if (Math.Abs(dy) <= Math.Abs(dx) * 0.14)
        {
            return new Point(end.X, start.Y);
        }
        if (Math.Abs(dx) <= Math.Abs(dy) * 0.14)
        {
            return new Point(start.X, end.Y);
        }
        return end;
    }

    private static List<(double, double)> SmoothInkStroke(IReadOnlyList<(double NormX, double NormY)> raw)
    {
        if (raw.Count < 4)
        {
            return raw.ToList();
        }

        var result = new List<(double, double)>(raw.Count + 2) { raw[0] };
        for (int i = 0; i < raw.Count - 1; i++)
        {
            var p0 = raw[i];
            var p1 = raw[i + 1];
            if (i > 0)
            {
                result.Add((0.75 * p0.NormX + 0.25 * p1.NormX, 0.75 * p0.NormY + 0.25 * p1.NormY));
            }
            if (i < raw.Count - 2)
            {
                result.Add((0.25 * p0.NormX + 0.75 * p1.NormX, 0.25 * p0.NormY + 0.75 * p1.NormY));
            }
        }
        result.Add(raw[^1]);
        return result;
    }

    private void UpdateEraserHoverPreview(PageSlot slot, Point pt)
    {
        var (nx, ny) = ToNorm(slot, pt);
        var hit = HitTestAnnotation(slot.PageIndex, nx, ny);

        if (_eraserHoverSlot is not null && !ReferenceEquals(_eraserHoverSlot, slot))
        {
            ClearPreviewShapes(_eraserHoverSlot);
        }

        if (hit is null)
        {
            if (_eraserHoverAnnot is not null)
            {
                ClearPreviewShapes(slot);
            }
            _eraserHoverSlot = null;
            _eraserHoverAnnot = null;
            return;
        }

        if (_eraserHoverAnnot is not null && _eraserHoverAnnot.Key == hit.Key && ReferenceEquals(_eraserHoverSlot, slot))
        {
            return;
        }

        _eraserHoverSlot = slot;
        _eraserHoverAnnot = hit;
        ClearPreviewShapes(slot);

        var rect = hit.NormalizedRect;
        var box = new Border
        {
            Width = Math.Max(14, (rect.Right - rect.Left) * slot.ScaledWidth + 6),
            Height = Math.Max(14, (rect.Bottom - rect.Top) * slot.ScaledHeight + 6),
            CornerRadius = new CornerRadius(4),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xEE, 0xEF, 0x44, 0x44)),
            BorderThickness = new Thickness(1.8),
            Background = new SolidColorBrush(Color.FromArgb(0x28, 0xEF, 0x44, 0x44)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(box, Math.Max(0, rect.Left * slot.ScaledWidth - 3));
        Canvas.SetTop(box, Math.Max(0, rect.Top * slot.ScaledHeight - 3));
        slot.DrawingCanvas.Children.Add(box);
    }

    private void StartLiveShapePreview(PageSlot slot, Point startPt)
    {
        double dipScale = (_effectiveZoomPercent / 100.0) * BaseDipScale;
        double thickness = Math.Max(1.0, _strokeWidthPt * dipScale);
        var color = _activeTool == PdfEditorTool.Whiteout
            ? Color.FromArgb(230, 255, 255, 255)
            : Color.FromArgb(_activeTool == PdfEditorTool.MarkerBox ? (byte)110 : (byte)240, _activeColor.R, _activeColor.G, _activeColor.B);

        if (_activeTool == PdfEditorTool.Line)
        {
            var line = new Line
            {
                X1 = startPt.X,
                Y1 = startPt.Y,
                X2 = startPt.X,
                Y2 = startPt.Y,
                Stroke = new SolidColorBrush(color),
                StrokeThickness = thickness,
                IsHitTestVisible = false
            };
            _previewShape = line;
            slot.DrawingCanvas.Children.Add(line);
            return;
        }

        Shape shape = _activeTool == PdfEditorTool.Circle ? new Ellipse() : new Microsoft.UI.Xaml.Shapes.Rectangle();
        shape.Width = 2;
        shape.Height = 2;
        shape.IsHitTestVisible = false;

        if (_activeTool is PdfEditorTool.Whiteout or PdfEditorTool.MarkerBox)
        {
            shape.Fill = new SolidColorBrush(color);
        }
        else
        {
            shape.Stroke = new SolidColorBrush(color);
            shape.StrokeThickness = thickness;
        }

        Canvas.SetLeft(shape, startPt.X);
        Canvas.SetTop(shape, startPt.Y);
        _previewShape = shape;
        slot.DrawingCanvas.Children.Add(shape);
    }

    private void UpdateLiveShapePreview(Point startPt, Point currPt)
    {
        if (_previewShape is Line line)
        {
            line.X2 = currPt.X;
            line.Y2 = currPt.Y;
        }
        else if (_previewShape is FrameworkElement fe)
        {
            double x = Math.Min(startPt.X, currPt.X);
            double y = Math.Min(startPt.Y, currPt.Y);
            double w = Math.Max(2, Math.Abs(currPt.X - startPt.X));
            double h = Math.Max(2, Math.Abs(currPt.Y - startPt.Y));
            Canvas.SetLeft(fe, x);
            Canvas.SetTop(fe, y);
            fe.Width = w;
            fe.Height = h;
        }
    }

    private void UpdateMovePreviewOverlay(PageSlot slot, PdfAnnotationItem annot, double dx, double dy)
    {
        slot.DrawingCanvas.Children.Clear();
        var box = new Border
        {
            Width = Math.Max(14, (annot.NormalizedRect.Right - annot.NormalizedRect.Left) * slot.ScaledWidth),
            Height = Math.Max(14, (annot.NormalizedRect.Bottom - annot.NormalizedRect.Top) * slot.ScaledHeight),
            BorderBrush = _theme.AccentBrush,
            BorderThickness = new Thickness(1.5),
            Background = new SolidColorBrush(Color.FromArgb(0x28, 0x60, 0xA5, 0xFA)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(box, Math.Clamp(annot.NormalizedRect.Left * slot.ScaledWidth + dx, 0, slot.ScaledWidth));
        Canvas.SetTop(box, Math.Clamp(annot.NormalizedRect.Top * slot.ScaledHeight + dy, 0, slot.ScaledHeight));
        slot.DrawingCanvas.Children.Add(box);
    }

    private async void UpdateLiveTextSelectionAsync(PageSlot slot, double snx, double sny, double enx, double eny, bool showPreviewOnly)
    {
        if (_pdfium is null || _session is null || _session.DocumentHandle == IntPtr.Zero) return;

        CancelSafely(ref _selectionPreviewCts);
        var cts = new CancellationTokenSource();
        _selectionPreviewCts = cts;
        var token = cts.Token;

        try
        {
            var sel = await _pdfium.SelectTextRangeAsync(_session.DocumentHandle, slot.PageIndex, snx, sny, enx, eny, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_selectionPreviewCts, cts) || sel is null) return;
            _activeSelection = sel;
            RedrawAllSearchHighlights();
        }
        catch (OperationCanceledException)
        {
            // Superseded
        }
        catch (ObjectDisposedException)
        {
            // Superseded during dispose
        }
        finally
        {
            Interlocked.CompareExchange(ref _selectionPreviewCts, null, cts);
            cts.Dispose();
        }
    }

    private PdfAnnotationItem? HitTestAnnotation(int pageIndex, double normX, double normY)
    {
        if (!_pageAnnotations.TryGetValue(pageIndex, out var list) || list.Count == 0)
        {
            return null;
        }

        const double pad = 0.018;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var a = list[i];
            if (normX >= a.NormalizedRect.Left - pad && normX <= a.NormalizedRect.Right + pad &&
                normY >= a.NormalizedRect.Top - pad && normY <= a.NormalizedRect.Bottom + pad)
            {
                return a;
            }
        }
        return null;
    }

    private void ShowSelectionMiniBar(PageSlot slot, PdfTextSelectionResult sel)
    {
        if (sel.NormalizedRects.Count == 0) return;

        var first = sel.NormalizedRects[0];
        double pageX = first.Left * slot.ScaledWidth;
        double pageY = Math.Max(0, first.Top * slot.ScaledHeight - 46);

        var transform = slot.PageCanvas.TransformToVisual(ViewportRootGrid);
        Point pos = transform.TransformPoint(new Point(pageX, pageY));

        double maxX = Math.Max(12, ViewportRootGrid.ActualWidth - 290);
        double maxY = Math.Max(12, ViewportRootGrid.ActualHeight - 52);

        SelectionMiniBar.Margin = new Thickness(
            Math.Clamp(pos.X, 12, maxX),
            Math.Clamp(pos.Y, 12, maxY),
            0,
            0);
        SelectionMiniBar.Visibility = Visibility.Visible;
    }

    private async Task CommitSelectionMarkupAsync(
        PdfTextSelectionResult sel,
        int subtype,
        byte r,
        byte g,
        byte b,
        byte a)
    {
        if (_pdfium is null || _session is null || _session.DocumentHandle == IntPtr.Zero) return;

        CancelSafely(ref _selectionPreviewCts);

        string? key = await _pdfium.AddTextMarkupAnnotationAsync(
            _session.DocumentHandle,
            sel.PageIndex,
            subtype,
            sel.UserQuads,
            sel.SelectedText,
            r, g, b, a);

        _activeSelection = null;
        SelectionMiniBar.Visibility = Visibility.Collapsed;
        RedrawAllSearchHighlights();

        if (key is not null)
        {
            string label = subtype switch
            {
                PdfiumNative.FPDF_ANNOT_UNDERLINE => "Underline",
                PdfiumNative.FPDF_ANNOT_STRIKEOUT => "Strikeout",
                _ => "Highlight"
            };
            _session.UndoStack.Push(new PdfAnnotEditAction
            {
                Kind = PdfAnnotActionKind.CreateMarkup,
                PageIndex = sel.PageIndex,
                AnnotKey = key,
                Subtype = subtype,
                Contents = sel.SelectedText,
                Quads = sel.UserQuads,
                R = r,
                G = g,
                B = b,
                A = a
            });
            _session.RedoStack.Clear();
            MarkSessionModified(sel.PageIndex, $"Added {label}");
        }
    }

    private async void OnMiniHighlightColorClick(object sender, RoutedEventArgs e)
    {
        if (_activeSelection is null || sender is not Button btn) return;
        int idx = int.TryParse(btn.Tag?.ToString(), out int parsed) ? parsed : 0;
        var color = PdfAnnotationColor.DefaultPalette[Math.Clamp(idx, 0, PdfAnnotationColor.DefaultPalette.Count - 1)];
        await CommitSelectionMarkupAsync(_activeSelection, PdfiumNative.FPDF_ANNOT_HIGHLIGHT, color.R, color.G, color.B, color.HighlightAlpha);
    }

    private async void OnMiniUnderlineClick(object sender, RoutedEventArgs e)
    {
        if (_activeSelection is null) return;
        await CommitSelectionMarkupAsync(_activeSelection, PdfiumNative.FPDF_ANNOT_UNDERLINE, _activeColor.R, _activeColor.G, _activeColor.B, 245);
    }

    private async void OnMiniStrikeoutClick(object sender, RoutedEventArgs e)
    {
        if (_activeSelection is null) return;
        await CommitSelectionMarkupAsync(_activeSelection, PdfiumNative.FPDF_ANNOT_STRIKEOUT, 0xEF, 0x44, 0x44, 245);
    }

    private void OnMiniCopyClick(object sender, RoutedEventArgs e)
    {
        if (_activeSelection is null) return;
        var dp = new DataPackage();
        dp.SetText(_activeSelection.SelectedText ?? string.Empty);
        Clipboard.SetContent(dp);
        StatusMessage?.Invoke(this, "Copied selected text to clipboard");
        DismissSelectionAndPopups();
    }

    private void OpenInlinePopup(
        PageSlot slot,
        Point clickDip,
        double normX,
        double normY,
        double boxW,
        double boxH,
        bool isSticky,
        PdfAnnotationItem? editingAnnot)
    {
        _inlinePageIndex = slot.PageIndex;
        _inlineNormX = normX;
        _inlineNormY = normY;
        _inlineBoxNormW = boxW;
        _inlineBoxNormH = boxH;
        _inlineIsStickyNote = isSticky;
        _inlineEditExisting = editingAnnot is not null;
        _inlineTargetAnnot = editingAnnot;

        InlinePopupHeader.Text = editingAnnot is not null
            ? $"Edit {editingAnnot.SubtypeLabel}"
            : isSticky
                ? "Add Sticky Note"
                : "Add Text Box (FreeText)";
        InlinePopupInput.Text = editingAnnot?.Contents ?? string.Empty;

        var transform = slot.PageCanvas.TransformToVisual(ViewportRootGrid);
        Point pos = transform.TransformPoint(clickDip);

        double maxX = Math.Max(12, ViewportRootGrid.ActualWidth - 285);
        double maxY = Math.Max(12, ViewportRootGrid.ActualHeight - 165);
        InlineTextPopup.Margin = new Thickness(
            Math.Clamp(pos.X, 12, maxX),
            Math.Clamp(pos.Y, 12, maxY),
            0,
            0);
        InlineTextPopup.Visibility = Visibility.Visible;
        InlinePopupInput.Focus(FocusState.Programmatic);
    }

    private void OnInlinePopupCancelClick(object sender, RoutedEventArgs e) => InlineTextPopup.Visibility = Visibility.Collapsed;

    private async void OnInlinePopupApplyClick(object sender, RoutedEventArgs e) => await CommitInlinePopupAsync();

    private async void OnInlinePopupKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            InlineTextPopup.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Enter &&
            InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down))
        {
            await CommitInlinePopupAsync();
            e.Handled = true;
        }
    }

    private async Task CommitInlinePopupAsync()
    {
        string text = InlinePopupInput.Text?.Trim() ?? string.Empty;
        InlineTextPopup.Visibility = Visibility.Collapsed;

        if (_pdfium is null || _session is null || _session.DocumentHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (_inlineEditExisting && _inlineTargetAnnot is not null)
        {
            if (await _pdfium.UpdateAnnotationContentsAsync(
                    _session.DocumentHandle, _inlineTargetAnnot.PageIndex, _inlineTargetAnnot.Key, _inlineTargetAnnot.AnnotIndex, text))
            {
                MarkSessionModified(_inlineTargetAnnot.PageIndex, $"Updated {_inlineTargetAnnot.SubtypeLabel}");
            }
            return;
        }

        if (_inlineIsStickyNote)
        {
            string? key = await _pdfium.AddStickyNoteAnnotationAsync(
                _session.DocumentHandle, _inlinePageIndex, _inlineNormX, _inlineNormY,
                text, _activeColor.R, _activeColor.G, _activeColor.B);
            if (key is not null)
            {
                _session.UndoStack.Push(new PdfAnnotEditAction
                {
                    Kind = PdfAnnotActionKind.CreateStickyNote,
                    PageIndex = _inlinePageIndex,
                    AnnotKey = key,
                    Contents = text,
                    R = _activeColor.R,
                    G = _activeColor.G,
                    B = _activeColor.B,
                    StartNormX = _inlineNormX,
                    StartNormY = _inlineNormY
                });
                _session.RedoStack.Clear();
                MarkSessionModified(_inlinePageIndex, "Added Sticky Note");
            }
        }
        else
        {
            // Dark readable ink default if user currently has pale yellow selected for highlight
            byte r = _activeColor.Name == "Yellow" ? (byte)0x1E : _activeColor.R;
            byte g = _activeColor.Name == "Yellow" ? (byte)0x29 : _activeColor.G;
            byte b = _activeColor.Name == "Yellow" ? (byte)0x3B : _activeColor.B;

            string? key = await _pdfium.AddFreeTextAnnotationAsync(
                _session.DocumentHandle, _inlinePageIndex, _inlineNormX, _inlineNormY,
                _inlineBoxNormW, _inlineBoxNormH, text, _freeTextFontSizePt, r, g, b);

            if (key is not null)
            {
                _session.UndoStack.Push(new PdfAnnotEditAction
                {
                    Kind = PdfAnnotActionKind.CreateFreeText,
                    PageIndex = _inlinePageIndex,
                    AnnotKey = key,
                    Contents = text,
                    StrokeOrFontSizePt = _freeTextFontSizePt,
                    R = r,
                    G = g,
                    B = b,
                    StartNormX = _inlineNormX,
                    StartNormY = _inlineNormY,
                    EndNormX = _inlineNormX + _inlineBoxNormW,
                    EndNormY = _inlineNormY + _inlineBoxNormH
                });
                _session.RedoStack.Clear();
                MarkSessionModified(_inlinePageIndex, "Added FreeText");
            }
        }
    }

    private sealed class PageSlot
    {
        public PageSlot(
            int pageIndex,
            float widthPt,
            float heightPt,
            Border container,
            Canvas pageCanvas,
            Image pageImage,
            Canvas highlightCanvas,
            Canvas drawingCanvas)
        {
            PageIndex = pageIndex;
            WidthPt = widthPt;
            HeightPt = heightPt;
            Container = container;
            PageCanvas = pageCanvas;
            PageImage = pageImage;
            HighlightCanvas = highlightCanvas;
            DrawingCanvas = drawingCanvas;
        }

        public int PageIndex { get; }
        public float WidthPt { get; set; }
        public float HeightPt { get; set; }
        public double ScaledWidth { get; set; }
        public double ScaledHeight { get; set; }
        public Border Container { get; }
        public Canvas PageCanvas { get; }
        public Image PageImage { get; }
        public Canvas HighlightCanvas { get; }
        public Canvas DrawingCanvas { get; }
        public string RenderedKey { get; set; } = string.Empty;
    }
}
