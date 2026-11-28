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

/// <summary>Achievement notifications and Steam stats.</summary>
public partial class MainWindow
{    private void StartAchievementNotifications(Game game)
    {
        var appId = _viewModel.GetSteamAppId(game);
        if (appId <= 0)
        {
            return;
        }

        _notificationGame = game;
        if (_notificationWorkArea is null)
        {
            _notificationWorkArea = GetMonitorWorkArea(this);
        }

        RepackSupportService.EnsureProvisioned(game, appId);
        PlatformAchievementService.PrepareGame(game);

        if (_viewModel.AchievementScanNotice)
        {
            ShowAchievementScanNotice(game, appId);
        }

        if (_achievementNotifier is null)
        {
            _achievementNotifier = new SteamAchievementNotifier(
                _steamAchievements,
                _localAchievements,
                (title, text, icon) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    var toast = new AchievementToastWindow(
                        title,
                        text,
                        icon,
                        workArea: GetToastWorkArea());
                    toast.Show();
                })));
            _achievementNotifier.AchievementShown += OnAchievementShown;
            _achievementNotifier.AchievementsUnlocked += OnAchievementsUnlocked;
        }

        _achievementNotifier.Start(game, appId);
    }
    private void OnAchievementShown(Game game) => _viewModel.MarkAchievementVerified(game);
    private void OnAchievementsUnlocked(
        Game game,
        IReadOnlyDictionary<string, DateTimeOffset> unlocks)
        => _store.RecordAchievementUnlocks(game.Id, unlocks);
    private void ShowAchievementScanNotice(Game game, int appId)
    {
        try
        {
            var support = AchievementSupportService.Describe(game, appId, false);

            var text = support is null || string.IsNullOrWhiteSpace(support.ScanText)
                ? Loc.T("Loc.Achievements.ScanNone")
                : support.ScanText;

            var toast = new AchievementToastWindow(
                Loc.T("Loc.Achievements.ScanTitle"),
                text,
                null,
                compact: true,
                workArea: _notificationWorkArea ?? GetToastWorkArea());
            toast.Show();
        }
        catch
        {
            // The notice is optional.
        }
    }
    private void StopAchievementNotifications()
    {
        _achievementNotifier?.Stop();
        _notificationGame = null;
    }
    private void RefreshAchievements_Click(object sender, RoutedEventArgs e)
        => _viewModel.RefreshAchievementGames();
    private void AchievementGames_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (AchievementGamesScroll is null)
        {
            return;
        }

        AchievementGamesScroll.ScrollToVerticalOffset(
            AchievementGamesScroll.VerticalOffset - e.Delta / 3.0);
        e.Handled = true;
    }
    private void SteamAchievements_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not Game game)
        {
            return;
        }

        var appId = _viewModel.GetSteamAppId(game);
        if (appId <= 0)
        {
            MessageBox.Show(
                this,
                Loc.T("Loc.Achievements.NoAppId"),
                Loc.T("Loc.Achievements.Title"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        RepackSupportService.EnsureProvisioned(game, appId);
        PlatformAchievementService.PrepareGame(game);

        new SteamAchievementsWindow(game, appId, _store) { Owner = this }.ShowDialog();
    }
}
