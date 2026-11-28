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

namespace BagaGame.ViewModels;

/// <summary>Rename, delete, uninstall, favorite, launch and folder.</summary>
public partial class MainViewModel
{    public bool RenameGame(Game game, string title)
    {
        var clean = title.Trim();
        if (clean.Length == 0 || string.Equals(clean, game.Title, StringComparison.Ordinal))
        {
            return false;
        }

        _store.Rename(game.Id, clean);
        game.Title = clean;
        ApplyGroups();
        RefreshView();
        return true;
    }
    public void RemoveGame(Game game)
    {
        _store.Hide(game.Id, game.Title);
        Games.Remove(game);
        NotifyHiddenChanged();
    }
    public void DeleteGame(Game game)
    {
        var title = game.Title;

        _store.Unhide(game.Id);
        _store.RemoveManualGame(game.Id);
        _store.ForgetGame(game.Id);

        try
        {
            _libraryService.ForgetGameArt(game, Games.Where(item => !ReferenceEquals(item, game)).ToList());
        }
        catch
        {
            // Cached art is decorative; the removal itself already happened.
        }

        Games.Remove(game);
        NotifyHiddenChanged();
        SetStatus("Loc.Status.Deleted", title);
    }
    public GameUninstallPlan BuildUninstallPlan(Game game)
        => GameUninstallService.Build(game, GetSteamAppId(game));
    public bool UninstallGame(Game game, GameUninstallPlan plan, out string error)
    {
        error = string.Empty;

        var install = plan.Targets.FirstOrDefault(
            target => target.Kind == UninstallTargetKind.Install);

        if (install is not null && !IsSafeGameFolder(install.Path))
        {
            error = Loc.T("Loc.Delete.Unsafe");
            return false;
        }

        var errors = GameUninstallService.Delete(plan);
        if (errors.Count > 0)
        {
            error = Loc.Format(
                "Loc.Delete.Error",
                string.Join(Environment.NewLine, errors));
            return false;
        }

        DeleteGame(game);
        return true;
    }
    private bool IsSafeGameFolder(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath)?
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.IsNullOrWhiteSpace(root) ||
            string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Steam library folders are allowed even under Program Files.
        if (fullPath.IndexOf(
                Path.DirectorySeparatorChar + "steamapps" +
                Path.DirectorySeparatorChar + "common" +
                Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return true;
        }

        var critical = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            AppPaths.DataDirectory,
            AppDomain.CurrentDomain.BaseDirectory,
        };

        foreach (var protectedPath in critical)
        {
            if (string.IsNullOrWhiteSpace(protectedPath))
            {
                continue;
            }

            var normalized = Path.GetFullPath(protectedPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(fullPath, normalized, StringComparison.OrdinalIgnoreCase) ||
                IsChildOf(fullPath, normalized))
            {
                return false;
            }
        }

        foreach (var folder in _store.Folders)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                continue;
            }

            var normalized = Path.GetFullPath(folder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (!string.Equals(fullPath, normalized, StringComparison.OrdinalIgnoreCase) &&
                IsChildOf(fullPath, normalized))
            {
                return true;
            }
        }

        return false;
    }
    private static bool IsChildOf(string path, string parent)
        => path.StartsWith(
            parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    public void ToggleFavorite(Game game)
    {
        game.IsFavorite = !game.IsFavorite;
        _store.SetFavorite(game.Id, game.IsFavorite);

        if (FavoritesOnly)
        {
            RefreshView();
        }
    }
    public bool LaunchGame(Game game)
    {
        try
        {
            var boost = CreateBoostSettings();

            if (!string.IsNullOrWhiteSpace(game.ExecutablePath) &&
                File.Exists(game.ExecutablePath))
            {
                var process = Process.Start(new ProcessStartInfo
                {
                    FileName = game.ExecutablePath,
                    Arguments = _store.GetLaunchArguments(game.Id),
                    WorkingDirectory = Path.GetDirectoryName(game.ExecutablePath) ?? string.Empty,
                    UseShellExecute = true,
                });

                if (process is not null && boost.Enabled)
                {
                    GameOptimizationService.ApplyToProcess(process, boost, _cpuTopology);
                    GameOptimizationService.ReapplyAfterDelay(
                        process.Id,
                        boost,
                        _cpuTopology,
                        TimeSpan.FromSeconds(2));
                }

                SetStatus("Loc.Status.Launching", game.Title);
                _store.MarkPlayed(game.Id);

                // Keep the process id: a game started "as administrator" does
                // not expose its module path to a normal launcher, so the name
                // lookup alone would report it as stopped after the grace time.
                _playtime.Track(game, process?.Id ?? 0);
                ApplySessionOptimizations(boost);
                return true;
            }

            if (game.AppId > 0)
            {
                var executable = _libraryService.ResolveLaunchExecutable(game);

                Process.Start(new ProcessStartInfo
                {
                    FileName = $"steam://rungameid/{game.AppId}",
                    UseShellExecute = true,
                });

                if (boost.Enabled)
                {
                    GameOptimizationService.WatchForProcess(executable, boost, _cpuTopology);
                }

                SetStatus("Loc.Status.Launching", game.Title);
                _store.MarkPlayed(game.Id);
                _playtime.Track(game);
                ApplySessionOptimizations(boost);
                return true;
            }

            // An unplugged USB drive or an offline network share keeps its card;
            // the message explains why nothing was started.
            SetStatus(game.IsPathUnavailable && !string.IsNullOrWhiteSpace(game.InstallPath)
                ? "Loc.Status.PathUnavailable"
                : "Loc.Status.NoLaunchFile");
            return false;
        }
        catch
        {
            SetStatus("Loc.Status.LaunchFailed", game.Title);
            return false;
        }
    }
    public void RestoreLauncherBackground()
    {
        GameOptimizationService.SetLauncherBackground(false);
        TimerResolutionService.Restore();
    }
    private static void ApplySessionOptimizations(GameBoostSettings settings)
    {
        if (settings.Enabled && settings.LauncherBackground)
        {
            GameOptimizationService.SetLauncherBackground(true);
        }

        TimerResolutionService.Apply(
            settings.Enabled ? settings.TimerResolution : GameTimerResolution.Off);
    }
    public string GetLaunchArguments(Game game)
        => _store.GetLaunchArguments(game.Id);
    public void SetLaunchArguments(Game game, string arguments)
        => _store.SetLaunchArguments(game.Id, arguments);
    public void OpenGameFolder(Game game)
    {
        if (string.IsNullOrWhiteSpace(game.InstallPath) ||
            !Directory.Exists(game.InstallPath))
        {
            SetStatus("Loc.Status.FolderMissing");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = game.InstallPath,
                UseShellExecute = true,
            });
        }
        catch
        {
            SetStatus("Loc.Status.OpenFolderFailed");
        }
    }
    public async Task<bool> AddSingleGameAsync(string path)
    {
        Game? game;
        try
        {
            // The folder probe walks the disk (up to eight levels) and must not
            // freeze the window on a slow or temporarily unavailable drive.
            SetStatus("Loc.Status.Searching");
            game = await Task.Run(
                () => GameLibraryService.CreateManualGame(path, _lifetime.Token),
                _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (game is null)
        {
            SetStatus("Loc.Status.NoExeFound");
            return false;
        }

        var existing = Games.FirstOrDefault(item => SameGamePath(item, game));
        if (existing is not null)
        {
            SetStatus("Loc.Status.AlreadyInLibrary", existing.Title);
            return false;
        }

        _store.AddManualGame(new ManualGameEntry
        {
            Id = game.Id,
            Title = game.Title,
            InstallPath = game.InstallPath ?? string.Empty,
            ExecutablePath = game.ExecutablePath ?? string.Empty,
        });

        await RescanAsync();
        SetStatus("Loc.Status.Added", game.Title);
        return true;
    }
    public async Task<bool> ReassignGameFolderAsync(Game game, string folder)
    {
        Game? rebuilt;
        try
        {
            SetStatus("Loc.Status.Searching");
            rebuilt = await Task.Run(
                () => GameLibraryService.CreateManualGame(folder, _lifetime.Token),
                _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (rebuilt is null ||
            string.IsNullOrWhiteSpace(rebuilt.InstallPath) ||
            string.IsNullOrWhiteSpace(rebuilt.ExecutablePath))
        {
            SetStatus("Loc.Status.NoExeFound");
            return false;
        }

        _store.UpdateManualGame(new ManualGameEntry
        {
            Id = game.Id,
            Title = game.Title,
            InstallPath = rebuilt.InstallPath,
            ExecutablePath = rebuilt.ExecutablePath,
        });

        await RescanAsync();
        SetStatus("Loc.Status.Added", game.Title);
        return true;
    }
}
