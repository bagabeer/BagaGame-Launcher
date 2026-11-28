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

/// <summary>Game cards, launch, rename, delete and launch arguments.</summary>
public partial class MainWindow
{    private void GameCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _cardPressGame = (sender as FrameworkElement)?.DataContext as Game;
        _cardPressPoint = e.GetPosition(this);
    }
    private void GameCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Game game)
        {
            return;
        }

        // Launch only when this exact card received the matching mouse-down.
        // Maximizing the window can move a card under the pointer between the
        // down and the up, and the trailing up must not start a game.
        var pressedGame = _cardPressGame;
        _cardPressGame = null;

        if (!ReferenceEquals(pressedGame, game))
        {
            return;
        }

        var point = e.GetPosition(this);
        if (Math.Abs(point.X - _cardPressPoint.X) > 6 ||
            Math.Abs(point.Y - _cardPressPoint.Y) > 6)
        {
            return;
        }

        LaunchGameFromLibrary(game);
    }
    private void LaunchGame_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is Game game)
        {
            LaunchGameFromLibrary(game);
        }
    }
    private void LaunchGameFromLibrary(Game game)
    {
        var monitor = GetMonitorBounds(this);
        _notificationWorkArea = GetMonitorWorkArea(this);
        StopGamePlacementWatch();

        if (!_viewModel.LaunchGame(game))
        {
            return;
        }

        if (monitor is { } target)
        {
            StartGamePlacementWatch(game, target);
        }

        HideInTray();
        StartAchievementNotifications(game);
    }
    private void RenameGame_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not Game game)
        {
            return;
        }

        _renameTarget = game;
        var source = Loc.SourceName(game.Source);
        RenameSubtitle.Text = string.IsNullOrWhiteSpace(game.InstallPath)
            ? source
            : $"{source} · {game.InstallPath}";
        RenameBox.Text = game.Title;

        RenameOverlay.Visibility = Visibility.Visible;
        RenameBox.Focus();
        RenameBox.CaretIndex = RenameBox.Text.Length;
    }
    private void RemoveGame_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is Game game)
        {
            _viewModel.RemoveGame(game);
        }
    }
    private void DeleteGame_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not Game game)
        {
            return;
        }

        _deleteGameTarget = game;
        _deletePlan = _viewModel.BuildUninstallPlan(game);

        DeleteGameTitle.Text = game.Title;
        DeleteTargetsText.Text = _deletePlan.Targets.Count == 0
            ? Loc.T("Loc.Delete.NoFiles")
            : string.Join(
                Environment.NewLine,
                _deletePlan.Targets.Select(target =>
                    DeleteKindLabel(target.Kind) + ": " + target.Path));

        DeleteErrorText.Text = string.Empty;
        DeleteErrorText.Visibility = Visibility.Collapsed;
        DeleteGameOverlay.Visibility = Visibility.Visible;
    }
    private void DeleteGameConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_deleteGameTarget is null || _deletePlan is null)
        {
            CloseDeleteGameOverlay();
            return;
        }

        if (_viewModel.UninstallGame(_deleteGameTarget, _deletePlan, out var error))
        {
            CloseDeleteGameOverlay();
            return;
        }

        DeleteErrorText.Text = error;
        DeleteErrorText.Visibility = Visibility.Visible;
    }
    private static string DeleteKindLabel(UninstallTargetKind kind)
        => Loc.T(kind switch
        {
            UninstallTargetKind.Install => "Loc.Delete.Kind.Install",
            UninstallTargetKind.Emulator => "Loc.Delete.Kind.Emulator",
            UninstallTargetKind.Save => "Loc.Delete.Kind.Save",
            _ => "Loc.Delete.Kind.Steam",
        });
    private void DeleteGameCancel_Click(object sender, RoutedEventArgs e)
        => CloseDeleteGameOverlay();
    private void DeleteGameOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, DeleteGameOverlay))
        {
            CloseDeleteGameOverlay();
        }
    }
    private void CloseDeleteGameOverlay()
    {
        DeleteGameOverlay.Visibility = Visibility.Collapsed;
        _deleteGameTarget = null;
        _deletePlan = null;
    }
    private void RenameSave_Click(object sender, RoutedEventArgs e) => CommitRename();
    private void RenameCancel_Click(object sender, RoutedEventArgs e) => CloseRenameOverlay();
    private void RenameOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking the dimmed backdrop cancels; clicks inside the card do not.
        if (ReferenceEquals(e.OriginalSource, RenameOverlay))
        {
            CloseRenameOverlay();
        }
    }
    private void RenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitRename();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseRenameOverlay();
        }
    }
    private void CommitRename()
    {
        if (_renameTarget is null)
        {
            CloseRenameOverlay();
            return;
        }

        if (!_viewModel.RenameGame(_renameTarget, RenameBox.Text))
        {
            // Empty or unchanged name: keep the dialog open.
            RenameBox.Focus();
            return;
        }

        CloseRenameOverlay();
    }
    private void CloseRenameOverlay()
    {
        RenameOverlay.Visibility = Visibility.Collapsed;
        _renameTarget = null;
    }
    private void LaunchArguments_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not Game game)
        {
            return;
        }

        _launchArgsTarget = game;
        LaunchArgsSubtitle.Text = game.Title;
        LaunchArgsBox.Text = _viewModel.GetLaunchArguments(game);

        LaunchArgsOverlay.Visibility = Visibility.Visible;
        LaunchArgsBox.Focus();
        LaunchArgsBox.CaretIndex = LaunchArgsBox.Text.Length;
    }
    private void LaunchArgsSave_Click(object sender, RoutedEventArgs e) => CommitLaunchArgs();
    private void LaunchArgsCancel_Click(object sender, RoutedEventArgs e) => CloseLaunchArgsOverlay();
    private void LaunchArgsOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, LaunchArgsOverlay))
        {
            CloseLaunchArgsOverlay();
        }
    }
    private void LaunchArgsBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitLaunchArgs();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseLaunchArgsOverlay();
        }
    }
    private void CommitLaunchArgs()
    {
        if (_launchArgsTarget is null)
        {
            CloseLaunchArgsOverlay();
            return;
        }

        _viewModel.SetLaunchArguments(_launchArgsTarget, LaunchArgsBox.Text);
        CloseLaunchArgsOverlay();
    }
    private void CloseLaunchArgsOverlay()
    {
        LaunchArgsOverlay.Visibility = Visibility.Collapsed;
        _launchArgsTarget = null;
    }
}
