using System.Collections.ObjectModel;
using Hydrogen.Core.Models;
using Hydrogen.Core.Services;
using Hydrogen.Themes;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace Hydrogen.Controls;

public sealed partial class SpotlightModal : UserControl
{
    private ThemeState _theme = new();
    private SpotlightSearchService? _spotlightService;

    public SpotlightModal()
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
    public ObservableCollection<SpotlightSearchResult> Results { get; } = new();

    public event EventHandler<(SpotlightSearchResult Result, bool RevealFolder)>? ResultActivated;

    public void Initialize(ThemeState theme, SpotlightSearchService spotlightService)
    {
        Theme = theme;
        _spotlightService = spotlightService;
    }

    public void Open()
    {
        Visibility = Visibility.Visible;
        QueryBox.Text = string.Empty;
        Results.Clear();
        SpotlightStatusText.Text = "Type to search indexed vaults • Enter: Open • Ctrl+Enter: Reveal Folder";
        QueryBox.Focus(FocusState.Programmatic);
    }

    public void Close()
    {
        Visibility = Visibility.Collapsed;
        Results.Clear();
    }

    private void OnQueryTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_spotlightService is null)
        {
            return;
        }

        var query = QueryBox.Text?.Trim() ?? string.Empty;
        Results.Clear();

        if (string.IsNullOrEmpty(query))
        {
            SpotlightStatusText.Text = "Type to search indexed vaults • Enter: Open • Ctrl+Enter: Reveal Folder";
            return;
        }

        var matches = _spotlightService.Search(query, 40);
        foreach (var match in matches)
        {
            Results.Add(match);
        }

        if (Results.Count > 0)
        {
            ResultsList.SelectedIndex = 0;
        }

        SpotlightStatusText.Text = $"{Results.Count} match{(Results.Count == 1 ? "" : "es")} • Enter: Open • Ctrl+Enter: Reveal Folder";
    }

    private void OnQueryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Down && Results.Count > 0)
        {
            ResultsList.SelectedIndex = Math.Min(Results.Count - 1, Math.Max(0, ResultsList.SelectedIndex + 1));
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Up && Results.Count > 0)
        {
            ResultsList.SelectedIndex = Math.Max(0, ResultsList.SelectedIndex - 1);
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Enter && ResultsList.SelectedItem is SpotlightSearchResult selected)
        {
            bool reveal = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(CoreVirtualKeyStates.Down);
            Close();
            ResultActivated?.Invoke(this, (selected, reveal));
            e.Handled = true;
        }
    }

    private void OnResultItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SpotlightSearchResult selected)
        {
            bool reveal = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(CoreVirtualKeyStates.Down);
            Close();
            ResultActivated?.Invoke(this, (selected, reveal));
        }
    }

    private async void OnReindexClick(object sender, RoutedEventArgs e)
    {
        if (_spotlightService is null)
        {
            return;
        }

        ReindexButton.IsEnabled = false;
        SpotlightStatusText.Text = "Indexing vaults...";
        try
        {
            int count = await _spotlightService.RebuildIndexAsync();
            SpotlightStatusText.Text = $"Indexed {count:N0} items across watched & pinned vaults.";
            OnQueryTextChanged(QueryBox, null!);
        }
        finally
        {
            ReindexButton.IsEnabled = true;
        }
    }

    private void OnScrimTapped(object sender, TappedRoutedEventArgs e) => Close();
    private void OnCardTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;
}
