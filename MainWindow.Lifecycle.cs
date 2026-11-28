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

/// <summary>Startup, cleanup, scan animation and window lifecycle.</summary>
public partial class MainWindow
{    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;

        // Restore the saved layout and make the toggle buttons match it.
        GridViewButton.IsChecked = _store.GridView;
        ListViewButton.IsChecked = !_store.GridView;
        ApplyViewMode(_store.GridView);
        SelectGrouping(_viewModel.Grouping);

        // The checked radio button mirrors the language applied at startup.
        LanguageRuButton.IsChecked = Loc.Current == AppLanguage.Russian;
        LanguageEnButton.IsChecked = Loc.Current == AppLanguage.English;

        // Performance controls follow the capabilities of this PC. Unsupported
        // modes stay visible but disabled, so the same settings page is usable
        // on every machine.
        SyncPerformanceControls();

        // The release check runs next to the scan and never blocks it. It
        // ignores the 12-hour cache once per launch, so a release published
        // since the previous start shows up in the sidebar right away.
        _ = _viewModel.CheckForUpdatesAsync(force: true);

        // Covers stream in after the window is already visible.
        await _viewModel.InitializeAsync();

        // Plugins load after the first frame, so a slow plugin cannot delay
        // the launcher window. Tabs appear in the sidebar as they are added.
        _ = Dispatcher.BeginInvoke(
            new Action(() => _pluginHost?.LoadAll()),
            DispatcherPriority.ApplicationIdle);

        ScheduleCleanup();
    }
    private async void ScheduleCleanup()
    {
        var last = _store.LastCleanupUtc;
        if (last.HasValue && DateTime.UtcNow - last.Value < TimeSpan.FromHours(24))
        {
            return;
        }

        try
        {
            await CleanupService.RunAsync(CancellationToken.None);
            _store.LastCleanupUtc = DateTime.UtcNow;
        }
        catch
        {
            // Cleanup is optional and never blocks the launcher.
        }
    }
    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsScanning))
        {
            UpdateScanAnimation();
        }
        else if (e.PropertyName == nameof(MainViewModel.BigPictureOnGamepad))
        {
            UpdateGamepadWatcher();
        }
        else if (e.PropertyName is nameof(MainViewModel.CpuMode)
                 or nameof(MainViewModel.GamePriority))
        {
            SyncPerformanceControls();
        }
    }
    private void SyncPerformanceControls()
    {
        // Show only the modes this CPU actually supports. A non-hybrid CPU
        // gets a single Auto segment instead of greyed-out P/E buttons.
        CpuPerformanceButton.Visibility = _viewModel.CanUsePerformanceCores
            ? Visibility.Visible
            : Visibility.Collapsed;
        CpuEfficiencyButton.Visibility = _viewModel.CanUseEfficiencyCores
            ? Visibility.Visible
            : Visibility.Collapsed;
        CpuL3Button.Visibility = _viewModel.CanSelectL3Domain
            ? Visibility.Visible
            : Visibility.Collapsed;

        var visibleModes = 1 +
            (_viewModel.CanUsePerformanceCores ? 1 : 0) +
            (_viewModel.CanUseEfficiencyCores ? 1 : 0) +
            (_viewModel.CanSelectL3Domain ? 1 : 0);

        CpuModeGrid.Columns = visibleModes;
        CpuModeGrid.Width = visibleModes * 70;

        CpuAutoButton.IsChecked = _viewModel.CpuMode == CpuOptimizationMode.Auto;
        CpuPerformanceButton.IsChecked = _viewModel.CpuMode == CpuOptimizationMode.PerformanceCores;
        CpuEfficiencyButton.IsChecked = _viewModel.CpuMode == CpuOptimizationMode.EfficiencyCores;
        CpuL3Button.IsChecked = _viewModel.CpuMode == CpuOptimizationMode.PreferredL3Domain;

        PriorityNormalButton.IsChecked = _viewModel.GamePriority == GameProcessPriority.Normal;
        PriorityAboveButton.IsChecked = _viewModel.GamePriority == GameProcessPriority.AboveNormal;
        PriorityHighButton.IsChecked = _viewModel.GamePriority == GameProcessPriority.High;

        TimerOffButton.IsChecked = _viewModel.TimerResolution == GameTimerResolution.Off;
        TimerOneButton.IsChecked = _viewModel.TimerResolution == GameTimerResolution.OneMs;
        TimerHalfButton.IsChecked = _viewModel.TimerResolution == GameTimerResolution.HalfMs;
    }
    private void UpdateGamepadWatcher()
    {
        var active = IsVisible && IsActive && WindowState != WindowState.Minimized;
        var bigPictureClosed = _bigPicture is null || !_bigPicture.IsVisible;

        if (_store.BigPictureOnGamepad && active && bigPictureClosed)
        {
            _gamepadWatchStartedUtc = DateTime.UtcNow;
            _gamepadWatcher.Start();
            return;
        }

        _gamepadWatcher.Stop();
    }
    private void OnGamepadWatcherConnection(bool connected)
    {
        if (!connected ||
            !_store.BigPictureOnGamepad ||
            !IsActive ||
            WindowState == WindowState.Minimized ||
            _bigPicture is { IsVisible: true })
        {
            return;
        }

        // A controller that was already attached when the watcher started is a
        // baseline, not a connection event.
        if ((DateTime.UtcNow - _gamepadWatchStartedUtc).TotalMilliseconds < 800)
        {
            return;
        }

        OpenBigPicture();
    }
    private void UpdateScanAnimation()
    {
        if (_viewModel.IsScanning)
        {
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            RefreshRotation.BeginAnimation(RotateTransform.AngleProperty, spin);
        }
        else
        {
            RefreshRotation.BeginAnimation(RotateTransform.AngleProperty, null);
            RefreshRotation.Angle = 0;
        }
    }
    private static void FadeIn(UIElement element)
    {
        element.Opacity = 1;
        element.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
    }
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowClose)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        HideInTray(notify: true);
    }
    protected override void OnClosed(EventArgs e)
    {
        Application.Current.SessionEnding -= App_SessionEnding;

        StopBigPictureLaunchWatch();
        StopGamePlacementWatch();
        StopAchievementNotifications();
        _achievementNotifier?.Dispose();
        _achievementNotifier = null;

        _bigPicture?.CloseApproved();
        _bigPicture = null;

        _tray?.Dispose();
        _tray = null;
        _pluginHost?.Dispose();
        _pluginHost = null;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.GameStopped -= ViewModel_GameStopped;
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
