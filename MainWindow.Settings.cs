using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;
using BagaGame.Models;
using BagaGame.Services;
using BagaGame.Services.Audio;
using BagaGame.Services.Input;
using BagaGame.ViewModels;
using BagaGame.Views;
using Microsoft.Win32;

namespace BagaGame;

/// <summary>Toggles, view/group mode, plugins nav and cache folder.</summary>
public partial class MainWindow
{    private void OpenSteamGridDbKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(
                "https://www.steamgriddb.com/profile/preferences/api")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // The browser may be unavailable; the key can still be pasted.
        }
    }
    private void ThemeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        var light = ThemeToggle.IsChecked == true;
        ThemeService.Apply(light ? AppTheme.Light : AppTheme.Dark);
        _store.IsLightTheme = light;
        _tray?.RefreshTheme();
    }
    private void Language_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded ||
            (sender as FrameworkElement)?.Tag is not string tag ||
            !Enum.TryParse<AppLanguage>(tag, ignoreCase: true, out var language) ||
            Loc.Current == language)
        {
            return;
        }

        _store.Language = language;
        Loc.Apply(language);
        _tray?.RefreshTexts();
    }
    private void CpuMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded ||
            (sender as FrameworkElement)?.Tag is not string tag ||
            !Enum.TryParse<CpuOptimizationMode>(tag, ignoreCase: true, out var mode))
        {
            return;
        }

        _viewModel.CpuMode = mode;
    }
    private void Priority_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded ||
            (sender as FrameworkElement)?.Tag is not string tag ||
            !Enum.TryParse<GameProcessPriority>(tag, ignoreCase: true, out var priority))
        {
            return;
        }

        _viewModel.GamePriority = priority;
    }
    private void Timer_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded ||
            (sender as FrameworkElement)?.Tag is not string tag ||
            !Enum.TryParse<GameTimerResolution>(tag, ignoreCase: true, out var resolution))
        {
            return;
        }

        _viewModel.TimerResolution = resolution;
    }
    private async void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (CoverOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;

                if (CoverCropPanel.Visibility == Visibility.Visible)
                {
                    ShowCoverGallery();
                }
                else
                {
                    CloseCoverOverlay();
                }
            }

            return;
        }

        if (RenameOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseRenameOverlay();
            }

            return;
        }

        if (AddGameOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseAddGameOverlay();
            }

            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            LibraryNav.IsChecked = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
            return;
        }

        if (e.Key == Key.Escape && _viewModel.IsFiltered)
        {
            e.Handled = true;
            _viewModel.SearchQuery = string.Empty;
            return;
        }

        if (e.Key == Key.Escape && _viewModel.FavoritesOnly)
        {
            e.Handled = true;
            _viewModel.FavoritesOnly = false;
            return;
        }

        if (e.Key == Key.F11)
        {
            e.Handled = true;
            OpenBigPicture();
            return;
        }

        if (e.Key == Key.F5)
        {
            e.Handled = true;
            await _viewModel.RescanAsync();
        }
    }
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        // This event also fires while InitializeComponent is still running.
        if (!IsLoaded || LibraryPage is null)
        {
            return;
        }

        var page = (sender as FrameworkElement)?.Tag as string;

        PluginPageHost.Visibility = Visibility.Collapsed;
        _activePluginTabId = null;

        foreach (var pluginButton in _pluginNavButtons.Values)
        {
            pluginButton.IsChecked = false;
        }

        LibraryPage.Visibility = page == "Library" ? Visibility.Visible : Visibility.Collapsed;
        AchievementsPage.Visibility = page == "Achievements" ? Visibility.Visible : Visibility.Collapsed;
        ScanPage.Visibility = page == "Scan" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;

        switch (page)
        {
            case "Library":
                FadeIn(LibraryPage);
                break;
            case "Achievements":
                _viewModel.RefreshAchievementGames();
                FadeIn(AchievementsPage);
                break;
            case "Scan":
                FadeIn(ScanPage);
                break;
            case "Settings":
                FadeIn(SettingsPage);
                break;
        }
    }
    private void PluginHost_TabAdded(PluginHost.HostedTab tab)
    {
        if (PluginNavPanel is null)
        {
            return;
        }

        var button = BuildPluginNavButton(tab);
        _pluginNavButtons[tab.Id] = button;
        PluginNavItems.Children.Add(button);
        SortPluginNavButtons();
        PluginNavPanel.Visibility = Visibility.Visible;

        // Adding a tab must not steal the current page. Keep the library on
        // screen until the user actually opens the new tab.
        if (_activePluginTabId is null && LibraryNav.IsChecked != true)
        {
            LibraryNav.IsChecked = true;
        }
    }
    private void PluginHost_TabRemoved(string id)
    {
        if (_pluginNavButtons.TryGetValue(id, out var button))
        {
            _pluginNavButtons.Remove(id);
            button.Checked -= PluginNav_Checked;
            PluginNavItems.Children.Remove(button);
        }

        _pluginPages.Remove(id);

        if (string.Equals(_activePluginTabId, id, StringComparison.OrdinalIgnoreCase))
        {
            _activePluginTabId = null;
            PluginPageHost.Content = null;
            PluginPageHost.Visibility = Visibility.Collapsed;
            LibraryNav.IsChecked = true;
        }

        if (PluginNavItems.Children.Count == 0)
        {
            PluginNavPanel.Visibility = Visibility.Collapsed;
        }
    }
    private void PluginHost_TabUpdated(PluginHost.HostedTab tab)
    {
        if (!_pluginNavButtons.TryGetValue(tab.Id, out var button))
        {
            return;
        }

        button.Content = BuildPluginTabContent(tab);
        button.ToolTip = tab.Title;
        System.Windows.Automation.AutomationProperties.SetName(button, tab.Title);
    }
    private RadioButton BuildPluginNavButton(PluginHost.HostedTab tab)
    {
        var button = new RadioButton
        {
            IsChecked = false,
            Style = (Style)FindResource("NavItemStyle"),
            Tag = tab.Id,
            Content = BuildPluginTabContent(tab),
            ToolTip = tab.Title,
        };

        System.Windows.Automation.AutomationProperties.SetName(button, tab.Title);
        button.Checked += PluginNav_Checked;
        return button;
    }
    private static FrameworkElement BuildPluginTabContent(PluginHost.HostedTab tab)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };

        if (tab.Icon is { } icon)
        {
            panel.Children.Add(new Image
            {
                Source = icon,
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        else
        {
            var glyph = new BagaGame.Controls.SymbolIcon
            {
                Symbol = "Grid24",
                FontSize = 18,
            };

            glyph.SetBinding(
                TextBlock.ForegroundProperty,
                new Binding("Foreground")
                {
                    RelativeSource = new RelativeSource(
                        RelativeSourceMode.FindAncestor,
                        typeof(RadioButton),
                        1),
                });

            panel.Children.Add(glyph);
        }

        panel.Children.Add(new TextBlock
        {
            Text = tab.Title,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13.5,
        });

        return panel;
    }
    private void SortPluginNavButtons()
    {
        if (_pluginHost is null)
        {
            return;
        }

        PluginNavItems.Children.Clear();

        foreach (var tab in _pluginHost.Tabs)
        {
            if (_pluginNavButtons.TryGetValue(tab.Id, out var button))
            {
                PluginNavItems.Children.Add(button);
            }
        }
    }
    private void PluginNav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded ||
            sender is not RadioButton { Tag: string id } ||
            _pluginHost is null)
        {
            return;
        }

        var tab = _pluginHost.Tabs.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, id, StringComparison.OrdinalIgnoreCase));

        if (tab is null)
        {
            return;
        }

        if (!_pluginPages.TryGetValue(id, out var page))
        {
            page = tab.GetContent();
            _pluginPages[id] = page;
        }

        foreach (var pair in _pluginNavButtons)
        {
            if (!string.Equals(pair.Key, id, StringComparison.OrdinalIgnoreCase))
            {
                pair.Value.IsChecked = false;
            }
        }

        LibraryNav.IsChecked = false;
        AchievementsNav.IsChecked = false;
        ScanNav.IsChecked = false;
        SettingsNav.IsChecked = false;

        _activePluginTabId = id;
        LibraryPage.Visibility = Visibility.Collapsed;
        AchievementsPage.Visibility = Visibility.Collapsed;
        ScanPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
        PluginPageHost.Content = page;
        PluginPageHost.Visibility = Visibility.Visible;
        FadeIn(PluginPageHost);
    }
    private void ViewMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || GamesItems is null)
        {
            return;
        }

        var isGrid = ReferenceEquals(sender, GridViewButton);
        ApplyViewMode(isGrid);
        _store.GridView = isGrid;

        ScrollHost.ScrollToTop();
    }
    private void ApplyViewMode(bool isGrid)
    {
        GamesItems.ItemsPanel = (ItemsPanelTemplate)FindResource(
            isGrid ? "GamesGridPanel" : "GamesListPanel");
        GamesItems.ItemTemplate = (DataTemplate)FindResource(
            isGrid ? "GameCardTemplate" : "GameRowTemplate");
    }
    private async void GroupMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingGrouping || !IsLoaded || GamesItems is null)
        {
            return;
        }

        if ((sender as FrameworkElement)?.Tag is not string tag ||
            !Enum.TryParse<LibraryGrouping>(tag, out var grouping))
        {
            return;
        }

        await _viewModel.SetGroupingAsync(grouping);
        ScrollHost.ScrollToTop();
    }
    private void SelectGrouping(LibraryGrouping grouping)
    {
        _syncingGrouping = true;
        try
        {
            switch (grouping)
            {
                case LibraryGrouping.Alphabet:
                    GroupAlphaButton.IsChecked = true;
                    break;
                case LibraryGrouping.Genre:
                    GroupGenreButton.IsChecked = true;
                    break;
                case LibraryGrouping.Series:
                    GroupSeriesButton.IsChecked = true;
                    break;
                default:
                    GroupAllButton.IsChecked = true;
                    break;
            }
        }
        finally
        {
            _syncingGrouping = false;
        }
    }
    private void OpenCacheFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = _viewModel.CoverCacheDirectory;
            Directory.CreateDirectory(directory);

            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true,
            });
        }
        catch
        {
            // Explorer is unavailable in rare environments; nothing critical.
        }
    }
    private async void ChangeCacheFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = FolderPicker.Pick(
            this,
            Loc.T("Loc.Dialog.CacheFolder"),
            _viewModel.CoverCacheDirectory);

        if (folder is null)
        {
            return;
        }

        await _viewModel.ChangeCoverCacheDirectoryAsync(folder);
    }
    private async void ResetCacheFolder_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.ChangeCoverCacheDirectoryAsync(null);
    }
}
