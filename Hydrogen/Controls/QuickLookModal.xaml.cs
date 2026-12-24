using System.Runtime.InteropServices.WindowsRuntime;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Hydrogen.Themes;
using Hydrogen.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;

namespace Hydrogen.Controls;

public sealed partial class QuickLookModal : UserControl
{
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".py", ".json", ".cs", ".log", ".xml", ".csv", ".ps1", ".yaml", ".yml", ".ini", ".cfg", ".xaml", ".js", ".ts", ".html", ".css", ".sql"
    };

    private ThemeState _theme = new();
    private FileSystemService? _fileSystem;
    private FileItemViewModel? _currentItem;
    private List<FileItemViewModel> _siblingImages = new();
    private int _siblingImageIndex = -1;

    private CancellationTokenSource? _loadCts;
    private byte[]? _baseImagePixels;
    private int _imgWidth;
    private int _imgHeight;
    private bool _isInverted;
    private bool _isGrayscale;

    private PdfDocument? _pdfDoc;
    private uint _pdfPageIndex;

    public QuickLookModal()
    {
        InitializeComponent();

        ImageScrollViewer.AddHandler(
            UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(OnImagePointerWheelChanged),
            handledEventsToo: true);
    }

    public ThemeState Theme
    {
        get => _theme;
        set
        {
            _theme = value;
            Bindings.Update();
        }
    }

    public bool IsOpen => Visibility == Visibility.Visible;
    public FileItemViewModel? CurrentItem => _currentItem;

    public event EventHandler? Closed;
    public event EventHandler<FileItemViewModel>? OpenExternalRequested;
    public event EventHandler<FileItemViewModel>? RenameRequested;
    public event EventHandler<FileItemViewModel>? DeleteRequested;

    public void Initialize(ThemeState theme, FileSystemService fileSystem)
    {
        Theme = theme;
        _fileSystem = fileSystem;
    }

    public async Task ShowAsync(FileItemViewModel item, IReadOnlyList<FileItemViewModel> folderItems)
    {
        _currentItem = item;
        _siblingImages = folderItems
            .Where(i => !i.IsDirectory && i.Kind == FileEntryKind.Image)
            .ToList();
        _siblingImageIndex = _siblingImages.FindIndex(i =>
            string.Equals(i.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase));

        _isInverted = false;
        _isGrayscale = false;
        UpdateFilterButtonLabels();

        TitleText.Text = item.Name;
        MetaBadgeText.Text = string.IsNullOrWhiteSpace(item.TypeBadge) ? "ITEM" : item.TypeBadge;
        HeaderGlyph.Glyph = item.Glyph;
        FooterStatusText.Text = string.IsNullOrEmpty(item.SizeDisplay)
            ? "Esc or Space to close"
            : $"{item.SizeDisplay} • Esc or Space to close";

        Visibility = Visibility.Visible;
        await LoadItemContentAsync(item);
    }

    public void Close()
    {
        if (!IsOpen)
        {
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        PreviewImage.Source = null;
        PdfPageImage.Source = null;
        TextPreviewBlock.Text = string.Empty;

        _baseImagePixels = null;
        _imgWidth = 0;
        _imgHeight = 0;
        _pdfDoc = null;
        _currentItem = null;
        _siblingImages.Clear();

        ImageModePanel.Visibility = Visibility.Collapsed;
        PdfModePanel.Visibility = Visibility.Collapsed;
        TextModePanel.Visibility = Visibility.Collapsed;
        InfoModePanel.Visibility = Visibility.Collapsed;
        ImageControlsBar.Visibility = Visibility.Collapsed;

        Visibility = Visibility.Collapsed;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    public bool HandleKeyDown(VirtualKey key)
    {
        if (!IsOpen)
        {
            return false;
        }

        if (key == VirtualKey.Escape || key == VirtualKey.Space)
        {
            Close();
            return true;
        }

        if (_currentItem is null)
        {
            return false;
        }

        if (_currentItem.Kind == FileEntryKind.Image)
        {
            if (key == VirtualKey.Left)
            {
                _ = NavigateSiblingImageAsync(-1);
                return true;
            }
            if (key == VirtualKey.Right)
            {
                _ = NavigateSiblingImageAsync(+1);
                return true;
            }
            if (key == VirtualKey.Add || (int)key == 187)
            {
                AdjustImageZoom(1.25f);
                return true;
            }
            if (key == VirtualKey.Subtract || (int)key == 189)
            {
                AdjustImageZoom(0.8f);
                return true;
            }
        }
        else if (_currentItem.Kind == FileEntryKind.Pdf && _pdfDoc is not null)
        {
            if (key == VirtualKey.Left || key == VirtualKey.PageUp)
            {
                _ = RenderPdfPageAsync(_pdfPageIndex > 0 ? _pdfPageIndex - 1 : 0);
                return true;
            }
            if (key == VirtualKey.Right || key == VirtualKey.PageDown)
            {
                if (_pdfPageIndex + 1 < _pdfDoc.PageCount)
                {
                    _ = RenderPdfPageAsync(_pdfPageIndex + 1);
                }
                return true;
            }
        }

        if (key == VirtualKey.F2)
        {
            RenameRequested?.Invoke(this, _currentItem);
            return true;
        }

        if (key == VirtualKey.Delete)
        {
            DeleteRequested?.Invoke(this, _currentItem);
            return true;
        }

        return false;
    }

    private async Task LoadItemContentAsync(FileItemViewModel item)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        ImageModePanel.Visibility = Visibility.Collapsed;
        PdfModePanel.Visibility = Visibility.Collapsed;
        TextModePanel.Visibility = Visibility.Collapsed;
        InfoModePanel.Visibility = Visibility.Collapsed;
        ImageControlsBar.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = true;
        LoadingRing.Visibility = Visibility.Visible;

        try
        {
            if (item.IsDirectory)
            {
                await LoadFolderSummaryAsync(item, cts.Token);
            }
            else if (item.Kind == FileEntryKind.Image)
            {
                await LoadImageAsync(item, cts.Token);
            }
            else if (item.Kind == FileEntryKind.Pdf)
            {
                await LoadPdfAsync(item, cts.Token);
            }
            else if (TextExtensions.Contains(item.Extension) || item.Kind == FileEntryKind.Code)
            {
                await LoadTextAsync(item, cts.Token);
            }
            else
            {
                ShowGenericInfo(item);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled
        }
        catch (Exception ex)
        {
            InfoModePanel.Visibility = Visibility.Visible;
            InfoLargeGlyph.Glyph = "\uE783";
            InfoTitleText.Text = item.Name;
            InfoSummaryText.Text = $"Could not preview file:\n{ex.Message}";
        }
        finally
        {
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private async Task LoadImageAsync(FileItemViewModel item, CancellationToken ct)
    {
        var file = await StorageFile.GetFileFromPathAsync(item.FullPath);
        using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read);
        var decoder = await BitmapDecoder.CreateAsync(stream);

        uint targetW = decoder.PixelWidth;
        uint targetH = decoder.PixelHeight;

        const uint maxDim = 2400;
        if (targetW > maxDim || targetH > maxDim)
        {
            double ratio = Math.Min((double)maxDim / targetW, (double)maxDim / targetH);
            targetW = Math.Max(1, (uint)Math.Round(targetW * ratio));
            targetH = Math.Max(1, (uint)Math.Round(targetH * ratio));
        }

        var transform = new BitmapTransform
        {
            ScaledWidth = targetW,
            ScaledHeight = targetH,
            InterpolationMode = BitmapInterpolationMode.Fant
        };

        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);

        ct.ThrowIfCancellationRequested();

        _baseImagePixels = pixelData.DetachPixelData();
        _imgWidth = (int)targetW;
        _imgHeight = (int)targetH;

        ApplyPixelBufferToPreviewImage();

        ImageModePanel.Visibility = Visibility.Visible;
        ImageControlsBar.Visibility = Visibility.Visible;
        PrevImageButton.Visibility = _siblingImages.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        NextImageButton.Visibility = _siblingImages.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        ImageScrollViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
        ImageZoomLabel.Text = "100%";
        FooterStatusText.Text = $"{decoder.PixelWidth} × {decoder.PixelHeight} • {item.SizeDisplay} • Esc/Space to close";
    }

    private void ApplyPixelBufferToPreviewImage()
    {
        if (_baseImagePixels is null || _imgWidth <= 0 || _imgHeight <= 0)
        {
            return;
        }

        byte[] output;
        if (!_isInverted && !_isGrayscale)
        {
            output = _baseImagePixels;
        }
        else
        {
            output = new byte[_baseImagePixels.Length];
            for (int i = 0; i < _baseImagePixels.Length; i += 4)
            {
                byte b = _baseImagePixels[i];
                byte g = _baseImagePixels[i + 1];
                byte r = _baseImagePixels[i + 2];
                byte a = _baseImagePixels[i + 3];

                if (_isGrayscale)
                {
                    byte lum = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                    r = g = b = lum;
                }

                if (_isInverted)
                {
                    r = (byte)(a > 0 ? Math.Max(0, a - r) : 255 - r);
                    g = (byte)(a > 0 ? Math.Max(0, a - g) : 255 - g);
                    b = (byte)(a > 0 ? Math.Max(0, a - b) : 255 - b);
                }

                output[i] = b;
                output[i + 1] = g;
                output[i + 2] = r;
                output[i + 3] = a;
            }
        }

        var wb = new WriteableBitmap(_imgWidth, _imgHeight);
        using (var s = wb.PixelBuffer.AsStream())
        {
            s.Write(output, 0, output.Length);
        }
        wb.Invalidate();
        PreviewImage.Source = wb;
    }

    private async Task LoadPdfAsync(FileItemViewModel item, CancellationToken ct)
    {
        var file = await StorageFile.GetFileFromPathAsync(item.FullPath);
        _pdfDoc = await PdfDocument.LoadFromFileAsync(file);
        ct.ThrowIfCancellationRequested();

        _pdfPageIndex = 0;
        PdfModePanel.Visibility = Visibility.Visible;
        await RenderPdfPageAsync(0);
    }

    private async Task RenderPdfPageAsync(uint pageIndex)
    {
        if (_pdfDoc is null || pageIndex >= _pdfDoc.PageCount)
        {
            return;
        }

        _pdfPageIndex = pageIndex;
        PdfPageStatusText.Text = $"Page {pageIndex + 1} / {_pdfDoc.PageCount}";

        using var page = _pdfDoc.GetPage(pageIndex);
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream);
        stream.Seek(0);

        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(stream);
        PdfPageImage.Source = bmp;
    }

    private async Task LoadTextAsync(FileItemViewModel item, CancellationToken ct)
    {
        if (_fileSystem is null)
        {
            return;
        }

        var content = await Task.Run(() => _fileSystem.ReadTextPreview(item.FullPath), ct);
        ct.ThrowIfCancellationRequested();

        TextPreviewBlock.Text = content;
        TextModePanel.Visibility = Visibility.Visible;
    }

    private async Task LoadFolderSummaryAsync(FileItemViewModel item, CancellationToken ct)
    {
        InfoLargeGlyph.Glyph = item.Glyph;
        InfoTitleText.Text = item.Name;

        if (item.IsDrive)
        {
            InfoSummaryText.Text = $"{item.TypeBadge}\n{item.SizeDisplay}";
            InfoModePanel.Visibility = Visibility.Visible;
            return;
        }

        InfoSummaryText.Text = "Scanning folder...";
        InfoModePanel.Visibility = Visibility.Visible;

        if (_fileSystem is not null)
        {
            var summary = await Task.Run(() => _fileSystem.GetFolderSummary(item.FullPath, ct), ct);
            ct.ThrowIfCancellationRequested();
            InfoSummaryText.Text =
                $"{summary.FileCount:N0} files • {summary.FolderCount:N0} subfolders\n" +
                $"Total Size: {FileSystemService.FormatBytes(summary.TotalBytes)}\n\n{item.FullPath}";
        }
    }

    private void ShowGenericInfo(FileItemViewModel item)
    {
        InfoLargeGlyph.Glyph = item.Glyph;
        InfoTitleText.Text = item.Name;
        InfoSummaryText.Text = $"{item.TypeBadge} • {item.SizeDisplay}\nModified: {item.ModifiedDisplay}\n\n{item.FullPath}";
        InfoModePanel.Visibility = Visibility.Visible;
    }

    private async Task NavigateSiblingImageAsync(int delta)
    {
        if (_siblingImages.Count <= 1 || _siblingImageIndex < 0)
        {
            return;
        }

        _siblingImageIndex = (_siblingImageIndex + delta + _siblingImages.Count) % _siblingImages.Count;
        var nextItem = _siblingImages[_siblingImageIndex];
        await ShowAsync(nextItem, _siblingImages);
    }

    private void OnImagePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        bool ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);

        var delta = e.GetCurrentPoint(ImageScrollViewer).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        if (ctrlDown)
        {
            AdjustImageZoom(delta > 0 ? 1.15f : 0.87f);
            e.Handled = true;
        }
        else if (_siblingImages.Count > 1)
        {
            _ = NavigateSiblingImageAsync(delta > 0 ? -1 : +1);
            e.Handled = true;
        }
    }

    private void AdjustImageZoom(float factor)
    {
        float next = Math.Clamp(ImageScrollViewer.ZoomFactor * factor, 0.25f, 5.0f);
        ImageScrollViewer.ChangeView(null, null, next, disableAnimation: true);
        ImageZoomLabel.Text = $"{Math.Round(next * 100)}%";
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e) => AdjustImageZoom(1.25f);
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => AdjustImageZoom(0.8f);

    private void OnZoomResetClick(object sender, RoutedEventArgs e)
    {
        ImageScrollViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
        ImageZoomLabel.Text = "100%";
    }

    private void OnRotateClick(object sender, RoutedEventArgs e)
    {
        if (_baseImagePixels is null || _imgWidth <= 0 || _imgHeight <= 0)
        {
            return;
        }

        int newW = _imgHeight;
        int newH = _imgWidth;
        var rotated = new byte[_baseImagePixels.Length];

        for (int y = 0; y < _imgHeight; y++)
        {
            for (int x = 0; x < _imgWidth; x++)
            {
                int srcIdx = (y * _imgWidth + x) * 4;
                int dstX = _imgHeight - 1 - y;
                int dstY = x;
                int dstIdx = (dstY * newW + dstX) * 4;
                System.Buffer.BlockCopy(_baseImagePixels, srcIdx, rotated, dstIdx, 4);
            }
        }

        _baseImagePixels = rotated;
        _imgWidth = newW;
        _imgHeight = newH;
        ApplyPixelBufferToPreviewImage();
    }

    private void OnFlipClick(object sender, RoutedEventArgs e)
    {
        if (_baseImagePixels is null || _imgWidth <= 0 || _imgHeight <= 0)
        {
            return;
        }

        var flipped = new byte[_baseImagePixels.Length];
        for (int y = 0; y < _imgHeight; y++)
        {
            for (int x = 0; x < _imgWidth; x++)
            {
                int srcIdx = (y * _imgWidth + x) * 4;
                int dstIdx = (y * _imgWidth + (_imgWidth - 1 - x)) * 4;
                System.Buffer.BlockCopy(_baseImagePixels, srcIdx, flipped, dstIdx, 4);
            }
        }

        _baseImagePixels = flipped;
        ApplyPixelBufferToPreviewImage();
    }

    private void OnToggleInvertClick(object sender, RoutedEventArgs e)
    {
        _isInverted = !_isInverted;
        UpdateFilterButtonLabels();
        ApplyPixelBufferToPreviewImage();
    }

    private void OnToggleGrayClick(object sender, RoutedEventArgs e)
    {
        _isGrayscale = !_isGrayscale;
        UpdateFilterButtonLabels();
        ApplyPixelBufferToPreviewImage();
    }

    private void UpdateFilterButtonLabels()
    {
        InvertFilterButton.Content = _isInverted ? "Invert ✓" : "Invert";
        GrayFilterButton.Content = _isGrayscale ? "B&W ✓" : "B&W";
    }

    private async void OnCopyImageClick(object sender, RoutedEventArgs e)
    {
        if (_currentItem is null)
        {
            return;
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(_currentItem.FullPath);
            var pkg = new DataPackage();
            pkg.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
            Clipboard.SetContent(pkg);
            FooterStatusText.Text = "Copied image to clipboard";
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = $"Clipboard error: {ex.Message}";
        }
    }

    private void OnPrevImageClick(object sender, RoutedEventArgs e) => _ = NavigateSiblingImageAsync(-1);
    private void OnNextImageClick(object sender, RoutedEventArgs e) => _ = NavigateSiblingImageAsync(+1);
    private void OnPdfPrevPageClick(object sender, RoutedEventArgs e) => _ = RenderPdfPageAsync(_pdfPageIndex > 0 ? _pdfPageIndex - 1 : 0);
    private void OnPdfNextPageClick(object sender, RoutedEventArgs e)
    {
        if (_pdfDoc is not null && _pdfPageIndex + 1 < _pdfDoc.PageCount)
        {
            _ = RenderPdfPageAsync(_pdfPageIndex + 1);
        }
    }

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (_currentItem is not null)
        {
            OpenExternalRequested?.Invoke(this, _currentItem);
        }
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (_currentItem is not null)
        {
            RenameRequested?.Invoke(this, _currentItem);
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_currentItem is not null)
        {
            DeleteRequested?.Invoke(this, _currentItem);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
    private void OnScrimTapped(object sender, TappedRoutedEventArgs e) => Close();
    private void OnModalCardTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;
}
