using System.Runtime.InteropServices.WindowsRuntime;
using Hydrogen.Core.Data;
using Hydrogen.Core.Services;
using Hydrogen.Themes;
using Hydrogen.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Hydrogen.Controls;

public sealed partial class InspectorPane : UserControl
{
    private ThemeState _theme = new();
    private DatabaseService? _database;
    private ShellThumbnailService? _thumbnails;
    private FileItemViewModel? _currentItem;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _noteSaveCts;
    private bool _suppressNoteChange;

    public InspectorPane()
    {
        InitializeComponent();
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

    public event EventHandler? CloseRequested;
    public event EventHandler<string>? TagsChanged;

    public void Initialize(ThemeState theme, DatabaseService database, ShellThumbnailService thumbnails)
    {
        Theme = theme;
        _database = database;
        _thumbnails = thumbnails;
    }

    public void ClearPreview()
    {
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = null;

        PreviewThumbImage.Source = null;
        PreviewThumbImage.Visibility = Visibility.Collapsed;
        PreviewFallbackIcon.Visibility = Visibility.Visible;
        _currentItem = null;
        ItemNameText.Text = "Select a file or folder";
        ItemMetaText.Text = "Press Alt+P anytime to toggle Inspector";
        ItemPathText.Text = string.Empty;
        TagsSection.Visibility = Visibility.Collapsed;
        NotesSection.Visibility = Visibility.Collapsed;
    }

    public async Task InspectItemAsync(FileItemViewModel? item)
    {
        if (Visibility != Visibility.Visible)
        {
            return;
        }

        if (item is null)
        {
            ClearPreview();
            return;
        }

        _currentItem = item;
        ItemNameText.Text = item.Name;
        ItemMetaText.Text = item.ListMetaLine;
        ItemPathText.Text = item.FullPath;
        PreviewFallbackIcon.Glyph = item.Glyph;

        bool canAnnotate = !item.IsDrive;
        TagsSection.Visibility = canAnnotate ? Visibility.Visible : Visibility.Collapsed;
        NotesSection.Visibility = canAnnotate ? Visibility.Visible : Visibility.Collapsed;

        if (canAnnotate && _database is not null)
        {
            RefreshTagButtons();
            _suppressNoteChange = true;
            NoteEditor.Text = _database.GetFileNote(item.FullPath);
            NoteSavedBadge.Visibility = Visibility.Collapsed;
            _suppressNoteChange = false;
        }

        await LoadPreviewThumbnailAsync(item);
    }

    private async Task LoadPreviewThumbnailAsync(FileItemViewModel item)
    {
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        var cts = new CancellationTokenSource();
        _thumbCts = cts;

        PreviewThumbImage.Source = null;
        PreviewThumbImage.Visibility = Visibility.Collapsed;
        PreviewFallbackIcon.Visibility = Visibility.Visible;

        if (_thumbnails is null || item.IsDrive || item.IsCloudOnly)
        {
            return;
        }

        try
        {
            using var lease = await _thumbnails.GetThumbnailAsync(item.FullPath, 220, cts.Token);
            if (lease is null || cts.IsCancellationRequested)
            {
                return;
            }

            var wb = new WriteableBitmap(lease.Width, lease.Height);
            using (var s = wb.PixelBuffer.AsStream())
            {
                s.Write(lease.Pixels);
            }
            wb.Invalidate();

            PreviewThumbImage.Source = wb;
            PreviewThumbImage.Visibility = Visibility.Visible;
            PreviewFallbackIcon.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // Keep fallback glyph
        }
    }

    private void RefreshTagButtons()
    {
        if (_database is null || _currentItem is null)
        {
            return;
        }

        var activeTags = new HashSet<string>(
            _database.GetTagsForFile(_currentItem.FullPath).Select(t => t.TagName),
            StringComparer.OrdinalIgnoreCase);

        Button[] buttons = { TagImportantBtn, TagPendingBtn, TagRevisedBtn, TagFormulaBtn };
        foreach (var btn in buttons)
        {
            var tagName = (btn.Tag?.ToString() ?? string.Empty).Split('|')[0];
            bool active = activeTags.Contains(tagName);
            btn.BorderBrush = active ? Theme.AccentBrush : Theme.BorderBrush;
            btn.BorderThickness = active ? new Thickness(2) : new Thickness(1);
            btn.Background = active ? Theme.CardHoverBackground : Theme.CardBackground;
        }
    }

    private void OnTagToggleClick(object sender, RoutedEventArgs e)
    {
        if (_database is null || _currentItem is null || sender is not Button btn || btn.Tag is not string raw)
        {
            return;
        }

        var parts = raw.Split('|');
        if (parts.Length < 2)
        {
            return;
        }

        _database.ToggleFileTag(_currentItem.FullPath, parts[0], parts[1]);
        RefreshTagButtons();
        TagsChanged?.Invoke(this, _currentItem.FullPath);
    }

    private void OnNoteTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressNoteChange || _database is null || _currentItem is null)
        {
            return;
        }

        var path = _currentItem.FullPath;
        var text = NoteEditor.Text ?? string.Empty;

        _noteSaveCts?.Cancel();
        _noteSaveCts?.Dispose();
        var cts = new CancellationTokenSource();
        _noteSaveCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, cts.Token).ConfigureAwait(false);
                _database.SaveFileNote(path, text);
                DispatcherQueue.TryEnqueue(() => NoteSavedBadge.Visibility = Visibility.Visible);
            }
            catch (OperationCanceledException)
            {
                // Debounced
            }
        });
    }

    private void OnNoteLostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressNoteChange || _database is null || _currentItem is null)
        {
            return;
        }

        _noteSaveCts?.Cancel();
        _database.SaveFileNote(_currentItem.FullPath, NoteEditor.Text ?? string.Empty);
        NoteSavedBadge.Visibility = Visibility.Visible;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        ClearPreview();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
