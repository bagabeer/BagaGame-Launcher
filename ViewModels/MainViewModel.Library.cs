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

/// <summary>Scan, cover loading, folders and hidden games.</summary>
public partial class MainViewModel
{    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        await RescanAsync();
    }
    public async Task RescanAsync()
    {
        if (IsScanning)
        {
            return;
        }

        IsScanning = true;
        SetStatus("Loc.Status.Scanning");

        try
        {
            var outcome = await _libraryService.ScanAsync(
                Folders.ToList(),
                _lifetime.Token);

            var games = _store.Apply(MergeManualGames(outcome.Games));
            ReplaceGames(games);

            _lastScan = DateTime.Now;
            OnPropertyChanged(nameof(LibrarySummary));

            SetStatus(Games.Count == 0
                ? "Loc.Empty.NoGames"
                : "Loc.Status.ScanDone");

            ScanInfo = BuildScanInfo(outcome, games.Count(game => game.Source == GameLibraryService.ManualSource));
            NotifyHiddenChanged();

            await LoadCoversAsync(_lifetime.Token);

            // Goldberg needs a schema before a game can enumerate achievements.
            // It is downloaded after the library is usable, one game at a time.
            _ = ProvisionRepackSchemasAsync(games, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Loc.Status.ScanCanceled");
        }
        catch
        {
            SetStatus("Loc.Status.ScanFailed");
        }
        finally
        {
            IsScanning = false;
        }
    }
    private async Task ProvisionRepackSchemasAsync(
        IEnumerable<Game> games,
        CancellationToken cancellationToken)
    {
        try
        {
            foreach (var game in games)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var appId = GetSteamAppId(game);
                if (appId <= 0)
                {
                    continue;
                }

                await RepackSupportService.ProvisionAchievementSchemaAsync(
                    game,
                    appId,
                    SteamAchievementsService.Shared,
                    cancellationToken);

                await PlatformAchievementService.ProvisionSchemaAsync(
                    game,
                    appId,
                    SteamAchievementsService.Shared,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // The window closed while the schemas were downloading.
        }
        catch
        {
            // A schema is optional: the Steam list still shows the progress.
        }
    }
    public async Task RestoreHiddenAsync()
    {
        _store.RestoreHidden();
        NotifyHiddenChanged();
        await RescanAsync();
    }
    public async Task RestoreHiddenGameAsync(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return;
        }

        _store.Unhide(gameId);
        NotifyHiddenChanged();
        await RescanAsync();
    }
    public async Task AddFolderAsync(string path)
    {
        _store.AddFolder(path);

        Folders.Clear();
        foreach (var folder in _store.Folders)
        {
            Folders.Add(folder);
        }

        await RescanAsync();
    }
    public async Task RemoveFolderAsync(string path)
    {
        _store.RemoveFolder(path);

        var existing = Folders.FirstOrDefault(
            item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            Folders.Remove(existing);
        }

        await RescanAsync();
    }
    private static string BuildScanInfo(ScanOutcome outcome, int manualCount)
    {
        if (outcome.Games.Count == 0 && manualCount == 0)
        {
            return Loc.T("Loc.Scan.NothingFound");
        }

        var parts = new List<string>
        {
            $"{GameLibraryService.SteamSource}: {CountOf(outcome, GameLibraryService.SteamSource)}",
            $"{GameLibraryService.EpicSource}: {CountOf(outcome, GameLibraryService.EpicSource)}",
            $"{GameLibraryService.GogSource}: {CountOf(outcome, GameLibraryService.GogSource)}",
            Loc.Format("Loc.Scan.FolderCount", CountOf(outcome, GameLibraryService.FolderSource)),
        };

        if (manualCount > 0)
        {
            parts.Add($"{Loc.SourceName(GameLibraryService.ManualSource)}: {manualCount}");
        }

        return string.Join(" · ", parts);
    }
    private static int CountOf(ScanOutcome outcome, string source)
        => outcome.SourceCounts.TryGetValue(source, out var count) ? count : 0;
    private async Task LoadCoversAsync(CancellationToken cancellationToken)
    {
        // A user-picked cover is loaded even when online cover downloads are
        // turned off; only the fallback download is skipped.
        var tasks = Games
            .Where(game => game.Cover is null)
            .Select(game => LoadCoverAsync(game, cancellationToken, DownloadCovers))
            .ToArray();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // Window closing.
        }
        catch
        {
            // Covers are decorative; never fail the library because of them.
        }
    }
    private async Task LoadCoverAsync(
        Game game,
        CancellationToken cancellationToken,
        bool allowDownload = true)
    {
        if (game.Cover is not null)
        {
            return;
        }

        try
        {
            var customCover = _store.GetCustomCoverPath(game.Id);
            if (customCover is not null)
            {
                // Custom covers are the only path that decoded at full size: a
                // 4K poster cost ~100 MB in RAM while the card shows 200 DIP.
                // The same bound as every downloaded cover keeps them crisp.
                game.Cover = await Task.Run(
                    () => CoverImage.LoadFile(customCover, GameLibraryService.CoverDecodeWidth),
                    cancellationToken);

                if (game.Cover is not null)
                {
                    return;
                }
            }

            if (!allowDownload)
            {
                return;
            }

            // Decode on the thread pool: cached covers are read synchronously and
            // must not stall the UI thread while the window is showing.
            var cover = await Task.Run(
                () => _libraryService.GetCoverAsync(game, cancellationToken),
                cancellationToken);

            if (cover is not null)
            {
                game.Cover = cover;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Placeholder stays visible.
        }
    }
    private List<Game> MergeManualGames(IEnumerable<Game> scannedGames)
    {
        var result = new List<Game>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var executablePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var game in scannedGames)
        {
            if (!ids.Add(game.Id))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(game.ExecutablePath))
            {
                executablePaths.Add(game.ExecutablePath);
            }

            if (!string.IsNullOrWhiteSpace(game.InstallPath))
            {
                installPaths.Add(NormalizePath(game.InstallPath));
            }

            result.Add(game);
        }

        foreach (var entry in _store.ManualGames.ToList())
        {
            // A record without paths cannot be repaired or launched; only that
            // case is dropped.
            if (string.IsNullOrWhiteSpace(entry.InstallPath) ||
                string.IsNullOrWhiteSpace(entry.ExecutablePath))
            {
                _store.RemoveManualGame(entry.Id);
                continue;
            }

            var pathAvailable = Directory.Exists(entry.InstallPath) &&
                                File.Exists(entry.ExecutablePath);

            // An unplugged USB drive or an offline network share must not erase
            // the user's record: the card stays and explains why it cannot run.
            if (pathAvailable)
            {
                // Older builds used the executable name and the deepest
                // technical folder. Rebuild the readable title/root from the
                // executable and persist the repaired values, keeping the old
                // id so renames and hidden state still match.
                var normalized = GameLibraryService.CreateManualGame(entry.ExecutablePath);
                if (normalized is not null &&
                    (!string.Equals(entry.Title, normalized.Title, StringComparison.Ordinal) ||
                     !string.Equals(
                         entry.InstallPath,
                         normalized.InstallPath,
                         StringComparison.OrdinalIgnoreCase)))
                {
                    entry.Title = normalized.Title;
                    entry.InstallPath = normalized.InstallPath ?? entry.InstallPath;
                    _store.UpdateManualGame(entry);
                }
            }

            // The folder is now scanned automatically (possibly under a different
            // executable — e.g. a manual "activation.exe" vs the real game exe),
            // or the same .exe was added twice. Compare both the executable and
            // the install folder so no duplicate card survives.
            if (!executablePaths.Add(entry.ExecutablePath) ||
                (!string.IsNullOrWhiteSpace(entry.InstallPath) &&
                 installPaths.Contains(NormalizePath(entry.InstallPath))))
            {
                _store.RemoveManualGame(entry.Id);
                continue;
            }

            if (!ids.Add(entry.Id))
            {
                continue;
            }

            result.Add(new Game
            {
                Id = entry.Id,
                Source = GameLibraryService.ManualSource,
                Title = entry.Title,
                InstallPath = entry.InstallPath,
                ExecutablePath = entry.ExecutablePath,
            });
        }

        return result;
    }
    private static bool SameGamePath(Game left, Game right)
    {
        if (!string.IsNullOrWhiteSpace(left.ExecutablePath) &&
            string.Equals(left.ExecutablePath, right.ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(left.InstallPath) &&
               string.Equals(
                   NormalizePath(left.InstallPath),
                   NormalizePath(right.InstallPath),
                   StringComparison.OrdinalIgnoreCase);
    }
    private static string NormalizePath(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : path.Trim().TrimEnd('\\', '/');
    private async Task LoadGenresAsync(bool showStatus = true)
    {
        if (_genresLoading)
        {
            return;
        }

        var missing = Games
            .Where(game => string.IsNullOrWhiteSpace(_store.GetGenre(game.Id)))
            .ToList();

        if (missing.Count == 0)
        {
            ApplyGroups();
            RefreshView();
            return;
        }

        _genresLoading = true;
        var total = missing.Count;
        var finished = 0;
        var changed = false;

        if (showStatus)
        {
            SetStatus("Loc.Status.GenresLoading", 0, total);
        }

        try
        {
            var tasks = missing.Select(async game =>
            {
                var genre = await _libraryService.GetGenreAsync(game, _lifetime.Token);
                if (!string.IsNullOrWhiteSpace(genre))
                {
                    _store.SetGenre(game.Id, genre);
                    changed = true;
                }

                finished++;
                if (showStatus)
                {
                    SetStatus("Loc.Status.GenresLoading", finished, total);
                }
            });

            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // Window closing.
        }
        catch
        {
            // A game without a genre simply stays in "Другие".
        }
        finally
        {
            _genresLoading = false;
        }

        if (changed)
        {
            GenresUpdated?.Invoke();
        }

        if (_grouping == LibraryGrouping.Genre)
        {
            ApplyGroups();
            RefreshView();

            if (showStatus)
            {
                SetStatus("Loc.Status.GenresDone");
            }
        }
    }
    private void ReplaceGames(IEnumerable<Game> games)
    {
        Games.Clear();
        foreach (var game in games)
        {
            Games.Add(game);
        }

        // Played time is remembered per game id, so a rescan restores it.
        foreach (var game in Games)
        {
            game.PlaytimeSeconds = _store.GetPlaytime(game.Id);
        }

        ApplyGroups();
        RefreshView();
        RefreshAchievementGames();

        OnPropertyChanged(nameof(GamesCount));
        OnPropertyChanged(nameof(LibrarySummary));

        if (_grouping == LibraryGrouping.Genre &&
            Games.Any(game => string.IsNullOrWhiteSpace(_store.GetGenre(game.Id))))
        {
            _ = LoadGenresAsync();
        }
    }
    private void NotifyHiddenChanged()
    {
        RefreshHiddenGames();
        OnPropertyChanged(nameof(HiddenCount));
        OnPropertyChanged(nameof(HasHidden));
        OnPropertyChanged(nameof(HiddenSummary));
    }
    private void RefreshHiddenGames()
    {
        HiddenGames.Clear();

        foreach (var item in _store.Hidden
                     .Select(id => new HiddenGameItem(
                         id,
                         ResolveHiddenTitle(id),
                         ResolveHiddenSource(id)))
                     .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            HiddenGames.Add(item);
        }
    }
    private string ResolveHiddenTitle(string gameId)
        => _store.GetHiddenTitle(gameId)
           ?? _store.GetCustomTitle(gameId)
           ?? FallbackTitleFromId(gameId);
    private static string FallbackTitleFromId(string gameId)
    {
        var separator = gameId.IndexOf(':');
        if (separator < 0 || separator == gameId.Length - 1)
        {
            return gameId;
        }

        var kind = gameId.Substring(0, separator).ToLowerInvariant();
        var value = gameId.Substring(separator + 1).Trim();

        return kind switch
        {
            "folder" or "manual" => string.IsNullOrWhiteSpace(value)
                ? gameId
                : Path.GetFileName(value.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar)),
            "steam" => $"Steam · {value}",
            "epic" => $"Epic · {value}",
            "gog" => $"GOG · {value}",
            _ => gameId,
        };
    }
}
