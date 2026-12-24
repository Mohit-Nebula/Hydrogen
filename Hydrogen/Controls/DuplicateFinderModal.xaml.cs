using System.Collections.ObjectModel;
using Hydrogen.Core.Data;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Hydrogen.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Hydrogen.Controls;

public sealed partial class DuplicateFinderModal : UserControl
{
    private ThemeState _theme = new();
    private DuplicateFinderService? _finder;
    private FileSystemService? _fileSystem;
    private DatabaseService? _database;
    private CancellationTokenSource? _scanCts;
    private Func<string>? _currentFolderProvider;

    public DuplicateFinderModal()
    {
        InitializeComponent();
        if (Resources.TryGetValue("ThemeProxy", out var proxyObj) && proxyObj is ThemeBindingProxy proxy)
        {
            proxy.Theme = _theme;
        }
    }

    public ThemeState Theme
    {
        get => _theme;
        set
        {
            _theme = value;
            if (Resources.TryGetValue("ThemeProxy", out var proxyObj) && proxyObj is ThemeBindingProxy proxy)
            {
                proxy.Theme = value;
            }
            Bindings.Update();
        }
    }

    public bool IsOpen => Visibility == Visibility.Visible;
    public ObservableCollection<DuplicateFileInfo> DuplicateRows { get; } = new();
    public ObservableCollection<HeavyFileInfo> HeavyRows { get; } = new();

    public event EventHandler? FilesDeleted;

    public void Initialize(
        ThemeState theme,
        DuplicateFinderService finder,
        FileSystemService fileSystem,
        DatabaseService database,
        Func<string> currentFolderProvider)
    {
        Theme = theme;
        _finder = finder;
        _fileSystem = fileSystem;
        _database = database;
        _currentFolderProvider = currentFolderProvider;
    }

    public void Open()
    {
        Visibility = Visibility.Visible;
    }

    public void Close()
    {
        _scanCts?.Cancel();
        Visibility = Visibility.Collapsed;
    }

    private async void OnScanCurrentClick(object sender, RoutedEventArgs e)
    {
        if (_currentFolderProvider is null) return;
        var path = _currentFolderProvider();
        if (string.Equals(path, FileSystemVirtualPaths.ThisPC, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(FileSystemVirtualPaths.TagFilterPrefix, StringComparison.OrdinalIgnoreCase))
        {
            ScanSummaryText.Text = "Open a real folder first, or scan Downloads + Vaults.";
            return;
        }

        await RunScanAsync(new[] { path });
    }

    private async void OnScanVaultsClick(object sender, RoutedEventArgs e)
    {
        if (_fileSystem is null || _database is null) return;

        var roots = new List<string>
        {
            _fileSystem.GetDownloadsPath(),
            _database.DefaultStudyVaultRoot
        };
        foreach (var src in _database.GetAutoWatchSources())
        {
            roots.Add(src.FolderPath);
        }
        foreach (var pin in _database.GetPinnedFolders())
        {
            roots.Add(pin.Path);
        }

        await RunScanAsync(roots);
    }

    private async Task RunScanAsync(IEnumerable<string> roots)
    {
        if (_finder is null) return;

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;

        ScanCurrentBtn.IsEnabled = false;
        ScanVaultsBtn.IsEnabled = false;
        DeleteCheckedBtn.IsEnabled = false;
        DuplicateRows.Clear();
        HeavyRows.Clear();
        ScanSummaryText.Text = "Scanning files...";

        try
        {
            var progress = new Progress<int>(n => ScanSummaryText.Text = $"Scanned {n:N0} files...");
            var result = await _finder.ScanFoldersAsync(roots, progress, cts.Token);

            foreach (var grp in result.DuplicateGroups)
            {
                foreach (var file in grp.Files)
                {
                    DuplicateRows.Add(file);
                }
            }

            foreach (var heavy in result.HeavyFiles)
            {
                HeavyRows.Add(heavy);
            }

            TabDuplicatesBtn.Content = $"Duplicates ({DuplicateRows.Count})";
            TabHeavyBtn.Content = $"Heavy Files >10 MB ({HeavyRows.Count})";
            DeleteCheckedBtn.IsEnabled = DuplicateRows.Count > 0;
            ScanSummaryText.Text = $"Scanned {result.ScannedFiles:N0} files • {result.DuplicateGroups.Count} duplicate groups";
        }
        catch (OperationCanceledException)
        {
            ScanSummaryText.Text = "Scan cancelled.";
        }
        finally
        {
            ScanCurrentBtn.IsEnabled = true;
            ScanVaultsBtn.IsEnabled = true;
        }
    }

    private void OnDeleteCheckedClick(object sender, RoutedEventArgs e)
    {
        if (_fileSystem is null) return;

        var toDelete = DuplicateRows.Where(r => r.IsCheckedForDeletion).ToList();
        int deleted = 0;
        foreach (var item in toDelete)
        {
            if (_fileSystem.DeleteToRecycleBin(item.FullPath))
            {
                DuplicateRows.Remove(item);
                deleted++;
            }
        }

        TabDuplicatesBtn.Content = $"Duplicates ({DuplicateRows.Count})";
        ScanSummaryText.Text = $"Moved {deleted} duplicate file(s) to Recycle Bin.";
        if (deleted > 0)
        {
            FilesDeleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnRecycleHeavyItemClick(object sender, RoutedEventArgs e)
    {
        if (_fileSystem is null || sender is not Button btn || btn.Tag is not string path)
        {
            return;
        }

        if (_fileSystem.DeleteToRecycleBin(path))
        {
            var match = HeavyRows.FirstOrDefault(h => string.Equals(h.FullPath, path, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                HeavyRows.Remove(match);
            }
            TabHeavyBtn.Content = $"Heavy Files >10 MB ({HeavyRows.Count})";
            ScanSummaryText.Text = $"Moved {Path.GetFileName(path)} to Recycle Bin.";
            FilesDeleted?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnShowDuplicatesTabClick(object sender, RoutedEventArgs e)
    {
        DuplicatesList.Visibility = Visibility.Visible;
        HeavyList.Visibility = Visibility.Collapsed;
    }

    private void OnShowHeavyTabClick(object sender, RoutedEventArgs e)
    {
        DuplicatesList.Visibility = Visibility.Collapsed;
        HeavyList.Visibility = Visibility.Visible;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
    private void OnScrimTapped(object sender, TappedRoutedEventArgs e) => Close();
    private void OnCardTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;
}
