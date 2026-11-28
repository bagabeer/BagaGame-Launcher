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

/// <summary>Library scan, folders, adding games and updates.</summary>
public partial class MainWindow
{    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.RescanAsync();
    }
    private async void ScanNow_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.RescanAsync();

        // Show the freshly scanned library.
        LibraryNav.IsChecked = true;
    }
    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = FolderPicker.Pick(this, Loc.T("Loc.Dialog.GamesFolder"));
        if (folder is null)
        {
            return;
        }

        await _viewModel.AddFolderAsync(folder);
        LibraryNav.IsChecked = true;
    }
    private async void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string folder)
        {
            return;
        }

        await _viewModel.RemoveFolderAsync(folder);
    }
    private async void RestoreHidden_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.RestoreHiddenAsync();
    }
    private async void RestoreHiddenGame_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string gameId)
        {
            await _viewModel.RestoreHiddenGameAsync(gameId);
        }
    }
    private void AddGame_Click(object sender, RoutedEventArgs e)
    {
        AddGameOverlay.Visibility = Visibility.Visible;
    }
    private async void AddGameFolder_Click(object sender, RoutedEventArgs e)
    {
        CloseAddGameOverlay();

        var folder = FolderPicker.Pick(this, Loc.T("Loc.Dialog.GameFolder"));
        if (folder is null)
        {
            return;
        }

        await AddGameAsync(folder);
    }
    private async void AddGameExe_Click(object sender, RoutedEventArgs e)
    {
        CloseAddGameOverlay();

        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Loc.Dialog.GameExe"),
            Filter = Loc.T("Loc.Dialog.ExeFilter"),
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        await AddGameAsync(dialog.FileName);
    }
    private void AddGameCancel_Click(object sender, RoutedEventArgs e) => CloseAddGameOverlay();
    private void AddGameOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, AddGameOverlay))
        {
            CloseAddGameOverlay();
        }
    }
    private void CloseAddGameOverlay() => AddGameOverlay.Visibility = Visibility.Collapsed;
    private async Task AddGameAsync(string path)
    {
        if (!await _viewModel.AddSingleGameAsync(path))
        {
            return;
        }

        LibraryNav.IsChecked = true;

        if (_viewModel.IsFiltered)
        {
            _viewModel.SearchQuery = string.Empty;
        }

        ScrollHost.ScrollToTop();
    }
    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SearchQuery = string.Empty;
        SearchBox.Focus();
    }
    private void UpdateCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _viewModel.OpenUpdatePage();
        e.Handled = true;
    }
    private void DismissUpdate_Click(object sender, RoutedEventArgs e)
        => _viewModel.DismissUpdate();
    private void CheckUpdates_Click(object sender, RoutedEventArgs e)
        => _ = _viewModel.CheckForUpdatesAsync(force: true, revealDismissed: true);
    private void OpenPluginsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = _pluginHost?.PluginsDirectory;
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // Opening Explorer is optional.
        }
    }
    private void DownloadUpdate_Click(object sender, RoutedEventArgs e)
        => _viewModel.OpenKnownUpdatePage();
}
