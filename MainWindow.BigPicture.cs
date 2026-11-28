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

/// <summary>Big Picture switch, window placement and tray.</summary>
public partial class MainWindow
{    private void BigPicture_Click(object sender, RoutedEventArgs e) => OpenBigPicture();
    public void OpenBigPicture()
    {
        if (_bigPicture is { IsVisible: true } visible)
        {
            visible.Activate();
            return;
        }

        if (_bigPicture is null)
        {
            var window = new BigPictureWindow(_viewModel, _store) { Owner = this };
            window.ExitRequested += (_, _) => ExitBigPicture(null);
            window.NavigateRequested += page => ExitBigPicture(page);
            window.PlayRequested += LaunchFromBigPicture;
            _bigPicture = window;
        }

        _leavingBigPicture = false;
        BigPictureTransition.Enter(this, _bigPicture, _store.BigPictureSounds);
    }
    public void ExitBigPicture(string? page)
    {
        if (_leavingBigPicture)
        {
            return;
        }

        if (_bigPicture is not { } window)
        {
            if (page is not null)
            {
                OpenMainPage(page);
            }

            return;
        }

        _leavingBigPicture = true;

        BigPictureTransition.Exit(window, this, _store.BigPictureSounds, () =>
        {
            window.CloseApproved();
            _bigPicture = null;
            _leavingBigPicture = false;

            if (page is not null)
            {
                OpenMainPage(page);
            }
        });
    }
    private void OpenMainPage(string page)
    {
        switch (page)
        {
            case "Achievements":
                AchievementsNav.IsChecked = true;
                break;

            case "Scan":
                ScanNav.IsChecked = true;
                break;

            case "Settings":
                SettingsNav.IsChecked = true;
                break;

            default:
                LibraryNav.IsChecked = true;
                break;
        }
    }
    private void LaunchFromBigPicture(Game game)
    {
        // Remember the Big Picture monitor before the game starts: its window
        // must land there, not on the primary display.
        var monitor = _bigPicture is { } window ? GetMonitorBounds(window) : null;
        _notificationWorkArea = _bigPicture is { } toastSource
            ? GetMonitorWorkArea(toastSource)
            : null;
        StopGamePlacementWatch();

        if (!_viewModel.LaunchGame(game))
        {
            return;
        }

        _bigPictureGame = game;

        // The tray icon appears right away so the app stays reachable, but no
        // balloon: Big Picture itself covers the screen until the game window
        // takes over.
        _tray ??= new TrayIcon(RestoreFromTray, ExitFromTray);
        _tray.RefreshTexts();
        _tray.Visible = true;

        StartBigPictureLaunchWatch();

        if (monitor is { } target)
        {
            StartGamePlacementWatch(game, target);
        }

        StartAchievementNotifications(game);
    }
    private static Rect? GetMonitorBounds(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            var bounds = System.Windows.Forms.Screen.FromHandle(handle).Bounds;
            return new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        }
        catch
        {
            return null;
        }
    }
    private static System.Drawing.Rectangle? GetMonitorWorkArea(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            return System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        }
        catch
        {
            return null;
        }
    }
    private System.Drawing.Rectangle? GetToastWorkArea()
    {
        var process = FindGameProcessWindow(_notificationGame);
        if (process is not null)
        {
            try
            {
                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    return System.Windows.Forms.Screen
                        .FromHandle(process.MainWindowHandle)
                        .WorkingArea;
                }
            }
            catch
            {
                // The process may exit while we inspect it.
            }
            finally
            {
                process.Dispose();
            }
        }

        return _notificationWorkArea;
    }
    private void StartGamePlacementWatch(Game game, Rect target)
    {
        var started = DateTime.UtcNow;
        var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _gamePlacementWatch = watch;

        watch.Tick += (_, _) =>
        {
            if ((DateTime.UtcNow - started).TotalSeconds > 20)
            {
                StopGamePlacementWatch();
                return;
            }

            var process = FindGameProcessWindow(game);
            if (process is null)
            {
                return;
            }

            try
            {
                PlaceGameWindow(process.MainWindowHandle, target);
            }
            finally
            {
                process.Dispose();
            }
        };

        watch.Start();
    }
    private void StopGamePlacementWatch()
    {
        _gamePlacementWatch?.Stop();
        _gamePlacementWatch = null;
    }
    private static void PlaceGameWindow(IntPtr handle, Rect target)
    {
        try
        {
            if (handle == IntPtr.Zero || !GetWindowRect(handle, out var window))
            {
                return;
            }

            var source = System.Windows.Forms.Screen.FromHandle(handle).Bounds;
            if (source.Left == (int)target.Left && source.Top == (int)target.Top)
            {
                return;
            }

            if (window.Right <= window.Left || window.Bottom <= window.Top)
            {
                return;
            }

            const uint noSize = 0x0001;
            const uint noZOrder = 0x0004;
            const uint noActivate = 0x0010;

            var width = window.Right - window.Left;
            var height = window.Bottom - window.Top;

            // A borderless or fullscreen window covers its monitor exactly:
            // fill the target monitor. A smaller window is centered on it; an
            // oversized window is shrunk to fit.
            var fillsMonitor =
                Math.Abs(window.Left - source.Left) <= 2 &&
                Math.Abs(window.Top - source.Top) <= 2 &&
                Math.Abs(window.Right - source.Right) <= 2 &&
                Math.Abs(window.Bottom - source.Bottom) <= 2;

            if (fillsMonitor ||
                width > target.Width + 2 ||
                height > target.Height + 2)
            {
                SetWindowPos(
                    handle,
                    IntPtr.Zero,
                    (int)target.Left,
                    (int)target.Top,
                    (int)target.Width,
                    (int)target.Height,
                    noZOrder | noActivate);
                return;
            }

            SetWindowPos(
                handle,
                IntPtr.Zero,
                (int)target.Left + ((int)target.Width - width) / 2,
                (int)target.Top + ((int)target.Height - height) / 2,
                0,
                0,
                noSize | noZOrder | noActivate);
        }
        catch
        {
            // The window may have been recreated between the checks; the next
            // tick tries again.
        }
    }
    private void StartBigPictureLaunchWatch()
    {
        StopBigPictureLaunchWatch();

        var started = DateTime.UtcNow;
        var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _bigPictureLaunchWatch = watch;

        watch.Tick += (_, _) =>
        {
            // Hide Big Picture only when the game window really exists. A
            // launcher that steals the foreground for a moment must not reveal
            // the desktop.
            var gameProcess = FindGameProcessWindow(_bigPictureGame);
            if (gameProcess is not null)
            {
                StopBigPictureLaunchWatch();
                _bigPicture?.Hide();
                WatchProcessExit(gameProcess);
                return;
            }

            if ((DateTime.UtcNow - started).TotalSeconds > 20)
            {
                StopBigPictureLaunchWatch();
                var foreground = GetForegroundWindow();
                _bigPicture?.Hide();
                WatchForegroundProcess(foreground);
            }
        };

        watch.Start();
    }
    private static Process? FindGameProcessWindow(Game? game)
    {
        if (game is null)
        {
            return null;
        }

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.MainWindowHandle == IntPtr.Zero)
                {
                    process.Dispose();
                    continue;
                }

                string? path = null;

                try
                {
                    path = process.MainModule?.FileName;
                }
                catch
                {
                    // An elevated process: it is not ours.
                }

                if (path is null)
                {
                    process.Dispose();
                    continue;
                }

                var matches = !string.IsNullOrWhiteSpace(game.ExecutablePath)
                    ? string.Equals(
                        Path.GetFullPath(path),
                        Path.GetFullPath(game.ExecutablePath),
                        StringComparison.OrdinalIgnoreCase)
                    : !string.IsNullOrWhiteSpace(game.InstallPath) &&
                      IsInside(game.InstallPath, path);

                if (matches)
                {
                    return process;
                }
            }
            catch
            {
                // Skip this process and keep looking.
            }

            process.Dispose();
        }

        return null;
    }
    private void WatchProcessExit(Process process)
    {
        try
        {
            _bigPictureLaunchedProcess = process;
            process.EnableRaisingEvents = true;

            process.Exited += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(_bigPictureLaunchedProcess, process))
                {
                    return;
                }

                StopBigPictureGameWatch();
                ViewModel_GameStopped(_bigPictureGame?.Id ?? string.Empty);
            }));

            if (process.HasExited)
            {
                StopBigPictureGameWatch();
            }
        }
        catch
        {
            // The tracker still reports the close shortly after.
        }
    }
    private void WatchForegroundProcess(IntPtr hwnd)
    {
        StopBigPictureGameWatch();

        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == Process.GetCurrentProcess().Id)
            {
                return;
            }

            var process = Process.GetProcessById((int)pid);
            _bigPictureLaunchedProcess = process;
            process.EnableRaisingEvents = true;

            process.Exited += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(_bigPictureLaunchedProcess, process))
                {
                    return;
                }

                StopBigPictureGameWatch();
                ViewModel_GameStopped(_bigPictureGame?.Id ?? string.Empty);
            }));

            if (process.HasExited)
            {
                StopBigPictureGameWatch();
            }
        }
        catch
        {
            // The process exited between checks: the playtime tracker still
            // reports the close a moment later.
        }
    }
    private void StopBigPictureGameWatch()
    {
        if (_bigPictureLaunchedProcess is { } process)
        {
            try
            {
                process.EnableRaisingEvents = false;
            }
            catch
            {
                // Already gone.
            }

            process.Dispose();
            _bigPictureLaunchedProcess = null;
        }

        _bigPictureGame = null;
    }
    private static bool IsInside(string folder, string path)
    {
        try
        {
            var root = Path.GetFullPath(folder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(path);

            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
    private void StopBigPictureLaunchWatch()
    {
        _bigPictureLaunchWatch?.Stop();
        _bigPictureLaunchWatch = null;
    }
    private void HideInTray(bool notify = false)
    {
        // A hidden window does not need controller polling in the background.
        _gamepadWatcher.Stop();

        _tray ??= new TrayIcon(RestoreFromTray, ExitFromTray);
        _tray.RefreshTexts();
        _tray.Visible = true;
        Hide();

        // Tell the user once where the window went, so the cross does not look
        // like "the app closed but is still in the task manager".
        if (notify && !_trayHintShown)
        {
            _trayHintShown = true;
            _tray.ShowBalloon(
                Loc.T("Loc.Tray.MinimizedTitle"),
                Loc.T("Loc.Tray.MinimizedText"));
        }
    }
    private async void ViewModel_GameStopped(string gameId)
    {
        StopBigPictureLaunchWatch();

        // Bring the window back first. The final achievement read and the list
        // refresh can run while the launcher is already visible.
        if (_tray is { Visible: true })
        {
            RestoreFromTray();
        }

        _viewModel.RestoreLauncherBackground();

        // The emulator or the game save often writes its last achievement when
        // the process exits, after the previous poll.
        if (_achievementNotifier is { } notifier)
        {
            try
            {
                await notifier.FlushLocalAsync();
            }
            catch
            {
                // A failed final read must not keep the library hidden.
            }
        }

        StopAchievementNotifications();

        // Progress, unlocked tiles and the verified badge may all have changed
        // while the launcher was hidden. Rebuild after the first paint so the
        // restored window stays responsive.
        _ = Dispatcher.BeginInvoke(
            new Action(() => _viewModel.RefreshAchievementGames()),
            DispatcherPriority.Background);
    }
    public void ShowFromExternalLaunch()
    {
        if (_bigPicture is { } bigPicture)
        {
            if (bigPicture.IsVisible)
            {
                bigPicture.Activate();
                return;
            }

            // A game is running; the tray restore brings Big Picture back.
            RestoreFromTray();
            return;
        }

        if (_tray is not null)
        {
            _tray.Visible = false;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();

        // A window restored from the tray has no foreground rights; a short
        // topmost flip is the standard way to bring it to the user's attention.
        Topmost = true;
        Topmost = false;
    }
    private void RestoreFromTray()
    {
        if (_tray is not null)
        {
            _tray.Visible = false;
        }

        // In Big Picture the game was started from the television interface,
        // so it comes back instantly - without replaying the intro animation.
        if (_bigPicture is { } bigPicture)
        {
            if (!bigPicture.IsVisible)
            {
                bigPicture.ShowImmediate();
            }
            else
            {
                bigPicture.Activate();
            }

            return;
        }

        Show();

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        UpdateGamepadWatcher();
    }
    private void ExitFromTray()
    {
        _allowClose = true;
        _tray?.Dispose();
        _tray = null;

        // Give the normal shutdown a moment to save state and stop plugins.
        // A plugin thread can keep the process alive and hold the
        // single-instance mutex, so leave for real afterwards.
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(3000);
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "BagaGame exit watchdog",
        };
        watchdog.Start();

        Close();
        Application.Current.Shutdown();
    }
    private void App_SessionEnding(object sender, SessionEndingCancelEventArgs e)
        => _allowClose = true;
}
