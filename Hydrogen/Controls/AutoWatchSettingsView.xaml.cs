using System.Collections.ObjectModel;
using Hydrogen.Core.Data;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Hydrogen.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Hydrogen.Controls;

public sealed class ThemeBindingProxy : DependencyObject
{
    public static readonly DependencyProperty ThemeProperty =
        DependencyProperty.Register(
            nameof(Theme),
            typeof(ThemeState),
            typeof(ThemeBindingProxy),
            new PropertyMetadata(null));

    public ThemeState? Theme
    {
        get => (ThemeState?)GetValue(ThemeProperty);
        set => SetValue(ThemeProperty, value);
    }
}

public sealed partial class AutoWatchSettingsView : UserControl
{
    private ThemeState _theme = new();
    private DatabaseService? _database;
    private AutoWatchService? _autoWatch;
    private UndoService? _undoService;
    private Window? _hostWindow;
    private bool _suppressChecks;

    public AutoWatchSettingsView()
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

    public ObservableCollection<AutoWatchSource> Sources { get; } = new();
    public ObservableCollection<AutoWatchRule> Rules { get; } = new();
    public ObservableCollection<AutoWatchHistoryEntry> History { get; } = new();

    public event EventHandler<string>? StatusMessage;
    public event EventHandler? HistoryUndone;

    public void Initialize(
        ThemeState theme,
        DatabaseService database,
        AutoWatchService autoWatch,
        UndoService undoService,
        Window hostWindow)
    {
        Theme = theme;
        _database = database;
        _autoWatch = autoWatch;
        _undoService = undoService;
        _hostWindow = hostWindow;
        ReloadAll();
    }

    public void ReloadAll()
    {
        if (_database is null)
        {
            return;
        }

        Sources.Clear();
        foreach (var src in _database.GetAutoWatchSources())
        {
            Sources.Add(src);
        }

        _suppressChecks = true;
        Rules.Clear();
        foreach (var rule in _database.GetAutoWatchRules())
        {
            Rules.Add(rule);
        }
        _suppressChecks = false;

        ReloadHistory();
    }

    public void ReloadHistory()
    {
        if (_database is null) return;

        History.Clear();
        foreach (var h in _database.GetAutoWatchHistory(30))
        {
            History.Add(h);
        }
    }

    private async void OnAddSourceClick(object sender, RoutedEventArgs e)
    {
        if (_database is null || _autoWatch is null || _hostWindow is null) return;

        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_hostWindow));

        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null && !string.IsNullOrWhiteSpace(folder.Path))
        {
            _database.AddAutoWatchSource(folder.Path);
            _autoWatch.ReloadWatchers();
            ReloadAll();
            StatusMessage?.Invoke(this, $"Watching {folder.Name}");
        }
    }

    private void OnRemoveSourceClick(object sender, RoutedEventArgs e)
    {
        if (_database is null || _autoWatch is null || sender is not Button btn || btn.Tag is not long id) return;
        _database.RemoveAutoWatchSource(id);
        _autoWatch.ReloadWatchers();
        ReloadAll();
    }

    private async void OnAddRuleClick(object sender, RoutedEventArgs e)
    {
        var newRule = new AutoWatchRule
        {
            RuleName = "New Study Rule",
            KeywordPattern = "keyword1 + keyword2 | keyword3",
            DestinationPath = _database?.DefaultStudyVaultRoot ?? string.Empty,
            IsEnabled = true
        };
        await ShowRuleEditorDialogAsync(newRule);
    }

    private async void OnEditRuleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not long id) return;
        var existing = Rules.FirstOrDefault(r => r.Id == id);
        if (existing is not null)
        {
            await ShowRuleEditorDialogAsync(existing);
        }
    }

    private async Task ShowRuleEditorDialogAsync(AutoWatchRule rule)
    {
        if (_database is null) return;

        var nameBox = new TextBox { Header = "Rule Name", Text = rule.RuleName };
        var patternBox = new TextBox { Header = "Keyword Pattern (+ AND, | OR)", Text = rule.KeywordPattern };
        var destBox = new TextBox { Header = "Target Folder Path", Text = rule.DestinationPath };

        var browseBtn = new Button { Content = "Browse Target Folder..." };
        browseBtn.Click += async (_, _) =>
        {
            if (_hostWindow is null) return;
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_hostWindow));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                destBox.Text = folder.Path;
            }
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(nameBox);
        panel.Children.Add(patternBox);
        panel.Children.Add(destBox);
        panel.Children.Add(browseBtn);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = Theme.ElementTheme,
            Title = rule.Id > 0 ? "Edit Auto-Watch Rule" : "New Auto-Watch Rule",
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            if (string.IsNullOrWhiteSpace(patternBox.Text) || string.IsNullOrWhiteSpace(destBox.Text))
            {
                StatusMessage?.Invoke(this, "Keyword pattern and target folder are required.");
                return;
            }

            rule.RuleName = string.IsNullOrWhiteSpace(nameBox.Text) ? patternBox.Text.Trim() : nameBox.Text.Trim();
            rule.KeywordPattern = patternBox.Text.Trim();
            rule.DestinationPath = destBox.Text.Trim();
            _database.SaveAutoWatchRule(rule);
            ReloadAll();
        }
    }

    private void OnRuleEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressChecks || _database is null || sender is not CheckBox cb || cb.Tag is not long id) return;
        var rule = Rules.FirstOrDefault(r => r.Id == id);
        if (rule is not null)
        {
            rule.IsEnabled = cb.IsChecked == true;
            _database.SaveAutoWatchRule(rule);
        }
    }

    private void OnMoveRuleUpClick(object sender, RoutedEventArgs e) => MoveRule(sender, -1);
    private void OnMoveRuleDownClick(object sender, RoutedEventArgs e) => MoveRule(sender, +1);

    private void MoveRule(object sender, int delta)
    {
        if (_database is null || sender is not Button btn || btn.Tag is not long id) return;
        int idx = -1;
        for (int i = 0; i < Rules.Count; i++)
        {
            if (Rules[i].Id == id) { idx = i; break; }
        }
        int target = idx + delta;
        if (idx < 0 || target < 0 || target >= Rules.Count) return;

        var item = Rules[idx];
        Rules.RemoveAt(idx);
        Rules.Insert(target, item);
        _database.UpdateAutoWatchRuleOrder(Rules.Select(r => r.Id).ToList());
    }

    private void OnDeleteRuleClick(object sender, RoutedEventArgs e)
    {
        if (_database is null || sender is not Button btn || btn.Tag is not long id) return;
        _database.DeleteAutoWatchRule(id);
        ReloadAll();
    }

    private void OnRefreshHistoryClick(object sender, RoutedEventArgs e) => ReloadHistory();

    private void OnUndoHistoryClick(object sender, RoutedEventArgs e)
    {
        if (_undoService is null || sender is not Button btn || btn.Tag is not long id) return;
        var (ok, msg) = _undoService.UndoAutoWatchEntry(id);
        StatusMessage?.Invoke(this, msg);
        ReloadHistory();
        if (ok)
        {
            HistoryUndone?.Invoke(this, EventArgs.Empty);
        }
    }
}
