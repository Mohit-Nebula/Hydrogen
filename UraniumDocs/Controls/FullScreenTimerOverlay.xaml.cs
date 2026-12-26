using Hydrogen.Core.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using UraniumDocs.Themes;
using Windows.Foundation;
using Windows.UI;

namespace UraniumDocs.Controls;

public sealed partial class FullScreenTimerOverlay : UserControl
{
    private static readonly SolidColorBrush AmberAlertBrush = new(Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush RedAlertBrush = new(Color.FromArgb(0xFF, 0xEF, 0x44, 0x44));

    private bool _isDragging;
    private uint _dragPointerId;
    private Point _dragStartInCanvas;
    private double _dragStartLeft;
    private double _dragStartTop;
    private bool _isCompact;
    private bool _isGhost;
    private bool _isHovered;

    public FullScreenTimerOverlay()
    {
        InitializeComponent();
    }

    public ThemeState Theme { get; set; } = new();

    public event EventHandler? PlayPauseRequested;
    public event EventHandler? ResetRequested;
    public event EventHandler? SolveQuestionRequested;
    public event EventHandler? FlagQuestionRequested;
    public event EventHandler<string>? SnapPositionRequested;
    public event EventHandler<(double X, double Y)>? PositionDragged;
    public event EventHandler<bool>? GhostModeToggled;
    public event EventHandler<bool>? CompactModeToggled;
    public event EventHandler? DismissRequested;

    public void BindTheme(ThemeState theme)
    {
        Theme = theme;
        Bindings.Update();
    }

    public void UpdateDisplay(StudyTimerService timer, bool isCompact, bool isGhost)
    {
        _isCompact = isCompact;
        _isGhost = isGhost;

        CompactBody.Visibility = isCompact ? Visibility.Visible : Visibility.Collapsed;
        FullBody.Visibility = isCompact ? Visibility.Collapsed : Visibility.Visible;
        CompactToggleBtn.Content = isCompact ? "⤢" : "—";
        GhostToggleBtn.Opacity = isGhost ? 1.0 : 0.6;

        string icon = timer.Mode == StudyTimerMode.Pomodoro
            ? (timer.Phase == StudyTimerPhase.Break ? "☕" : "🍅")
            : "⏱️";

        string phaseLabel = timer.Mode == StudyTimerMode.Pomodoro
            ? (timer.Phase == StudyTimerPhase.Break ? "BREAK" : "FOCUS")
            : "EXAM";

        string clock = timer.FormattedClock;
        ModePillText.Text = $"{icon} {phaseLabel}";
        CompactClockText.Text = $"{icon} {clock}";
        FullClockText.Text = clock;
        FullPhaseText.Text = timer.Mode == StudyTimerMode.Pomodoro
            ? (timer.Phase == StudyTimerPhase.Break ? "BREAK INTERVAL" : "FOCUS SESSION")
            : "MOCK TEST / KPP";

        string playGlyph = timer.IsRunning ? "⏸" : "▶";
        CompactPlayBtn.Content = playGlyph;
        FullPlayBtn.Content = playGlyph;

        bool isTest = timer.Mode == StudyTimerMode.MockTest;
        MockTestRow.Visibility = isTest ? Visibility.Visible : Visibility.Collapsed;
        if (isTest)
        {
            TestQuestionText.Text = $"Q: {timer.SolvedQuestions}/{timer.TotalQuestions}";
            TestPaceText.Text = timer.AverageSecondsPerQuestion is { } pace
                ? $"Pace: {pace:0.0} s/Q"
                : "Pace: -- s/Q";
        }

        // Urgency colors
        var urgency = timer.Urgency;
        if (urgency == TimerUrgencyLevel.Critical)
        {
            FullClockText.Foreground = RedAlertBrush;
            CompactClockText.Foreground = RedAlertBrush;
            CardRoot.BorderBrush = RedAlertBrush;
        }
        else if (urgency == TimerUrgencyLevel.Warning)
        {
            FullClockText.Foreground = AmberAlertBrush;
            CompactClockText.Foreground = AmberAlertBrush;
            CardRoot.BorderBrush = AmberAlertBrush;
        }
        else
        {
            FullClockText.Foreground = Theme.PrimaryText;
            CompactClockText.Foreground = Theme.PrimaryText;
            CardRoot.BorderBrush = Theme.PopoverBorderBrush;
        }

        ApplyGhostOpacity();
    }

    public void ApplyGhostOpacity()
    {
        Opacity = _isGhost && !_isHovered && !_isDragging ? 0.42 : 1.0;
    }

    public void ApplyPosition(string positionId, double customX, double customY, double hostWidth, double hostHeight)
    {
        if (hostWidth <= 0 || hostHeight <= 0) return;

        UpdateLayout();
        double w = ActualWidth > 10 ? ActualWidth : (_isCompact ? 200 : 254);
        double h = ActualHeight > 10 ? ActualHeight : (_isCompact ? 86 : 168);
        const double pad = 18;
        const double topOffset = 64;

        double left;
        double top;

        switch (positionId?.ToLowerInvariant())
        {
            case "top-left":
                left = pad;
                top = topOffset;
                break;
            case "top-center":
                left = Math.Max(pad, (hostWidth - w) / 2.0);
                top = topOffset;
                break;
            case "bottom-left":
                left = pad;
                top = Math.Max(pad, hostHeight - h - pad);
                break;
            case "bottom-right":
                left = Math.Max(pad, hostWidth - w - pad);
                top = Math.Max(pad, hostHeight - h - pad);
                break;
            case "custom" when customX >= 0 && customY >= 0:
                left = customX;
                top = customY;
                break;
            default: // top-right
                left = Math.Max(pad, hostWidth - w - pad);
                top = topOffset;
                break;
        }

        left = Math.Clamp(left, 8, Math.Max(8, hostWidth - w - 8));
        top = Math.Clamp(top, 8, Math.Max(8, hostHeight - h - 8));

        Canvas.SetLeft(this, left);
        Canvas.SetTop(this, top);
    }

    private void OnOverlayPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isHovered = true;
        ApplyGhostOpacity();
    }

    private void OnOverlayPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isHovered = false;
        ApplyGhostOpacity();
    }

    private void OnDragHandlePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Parent is not Canvas canvas) return;
        var pt = e.GetCurrentPoint(canvas);
        if (!pt.Properties.IsLeftButtonPressed) return;

        _isDragging = true;
        _dragPointerId = e.Pointer.PointerId;
        _dragStartInCanvas = pt.Position;
        _dragStartLeft = double.IsNaN(Canvas.GetLeft(this)) ? 0 : Canvas.GetLeft(this);
        _dragStartTop = double.IsNaN(Canvas.GetTop(this)) ? 0 : Canvas.GetTop(this);
        DragHandle.CapturePointer(e.Pointer);
        ApplyGhostOpacity();
        e.Handled = true;
    }

    private void OnDragHandlePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging || e.Pointer.PointerId != _dragPointerId || Parent is not Canvas canvas) return;

        var pt = e.GetCurrentPoint(canvas).Position;
        double dx = pt.X - _dragStartInCanvas.X;
        double dy = pt.Y - _dragStartInCanvas.Y;

        double w = ActualWidth > 10 ? ActualWidth : 244;
        double h = ActualHeight > 10 ? ActualHeight : 140;
        double maxX = Math.Max(8, canvas.ActualWidth - w - 8);
        double maxY = Math.Max(8, canvas.ActualHeight - h - 8);

        double nextLeft = Math.Clamp(_dragStartLeft + dx, 8, maxX);
        double nextTop = Math.Clamp(_dragStartTop + dy, 8, maxY);

        Canvas.SetLeft(this, nextLeft);
        Canvas.SetTop(this, nextTop);
        e.Handled = true;
    }

    private void OnDragHandlePointerReleased(object sender, PointerRoutedEventArgs e) => FinishDrag(e.Pointer);
    private void OnDragHandlePointerCanceled(object sender, PointerRoutedEventArgs e) => FinishDrag(e.Pointer);

    private void FinishDrag(Pointer pointer)
    {
        if (!_isDragging) return;
        _isDragging = false;
        try { DragHandle.ReleasePointerCapture(pointer); } catch { }
        ApplyGhostOpacity();

        double x = double.IsNaN(Canvas.GetLeft(this)) ? 0 : Canvas.GetLeft(this);
        double y = double.IsNaN(Canvas.GetTop(this)) ? 0 : Canvas.GetTop(this);
        PositionDragged?.Invoke(this, (x, y));
    }

    private void OnSnapPositionClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.Tag is string pos)
        {
            SnapPositionRequested?.Invoke(this, pos);
        }
    }

    private void OnGhostToggleClick(object sender, RoutedEventArgs e) => GhostModeToggled?.Invoke(this, !_isGhost);
    private void OnCompactToggleClick(object sender, RoutedEventArgs e) => CompactModeToggled?.Invoke(this, !_isCompact);
    private void OnCloseClick(object sender, RoutedEventArgs e) => DismissRequested?.Invoke(this, EventArgs.Empty);
    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke(this, EventArgs.Empty);
    private void OnResetClick(object sender, RoutedEventArgs e) => ResetRequested?.Invoke(this, EventArgs.Empty);
    private void OnSolveQuestionClick(object sender, RoutedEventArgs e) => SolveQuestionRequested?.Invoke(this, EventArgs.Empty);
    private void OnFlagQuestionClick(object sender, RoutedEventArgs e) => FlagQuestionRequested?.Invoke(this, EventArgs.Empty);
}
