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

/// <summary>Achievement list, selection and percentage loading.</summary>
public partial class MainViewModel
{    public void RefreshAchievementGames()
    {
        var selectedId = _selectedAchievementGame?.Game.Id;

        AchievementGames.Clear();

        var items = new List<AchievementGameItem>();

        foreach (var game in Games)
        {
            try
            {
                var support = AchievementSupportService.Describe(
                    game,
                    GetSteamAppId(game),
                    _store.IsAchievementVerified(game.Id));
                if (support is null)
                {
                    continue;
                }

                items.Add(new AchievementGameItem(
                    game,
                    support.Platform,
                    support.HasCatalog,
                    support.Verified,
                    support.LocalCount,
                    support.StatusText));
            }
            catch
            {
                // One unreadable game only skips the row.
            }
        }

        foreach (var item in items
                     .OrderBy(item => item.Game.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            AchievementGames.Add(item);
        }

        OnPropertyChanged(nameof(AchievementGamesCount));
        OnPropertyChanged(nameof(HasAchievementGames));
        OnPropertyChanged(nameof(AchievementGamesCountText));

        var keep = selectedId is null
            ? null
            : AchievementGames.FirstOrDefault(item =>
                string.Equals(item.Game.Id, selectedId, StringComparison.OrdinalIgnoreCase));

        SelectedAchievementGame = keep ?? AchievementGames.FirstOrDefault();
    }
    public void MarkAchievementVerified(Game game)
    {
        if (game is null || string.IsNullOrWhiteSpace(game.Id))
        {
            return;
        }

        _store.MarkAchievementVerified(game.Id);

        for (var index = 0; index < AchievementGames.Count; index++)
        {
            var item = AchievementGames[index];
            if (!string.Equals(item.Game.Id, game.Id, StringComparison.OrdinalIgnoreCase) ||
                item.Verified)
            {
                continue;
            }

            var updated = item with
            {
                Verified = true,
                StatusText = Loc.T("Loc.Achievements.Verified"),
            };

            AchievementGames[index] = updated;

            if (ReferenceEquals(_selectedAchievementGame, item))
            {
                _selectedAchievementGame = updated;
                OnPropertyChanged(nameof(SelectedAchievementGame));
            }

            break;
        }
    }
    private async Task LoadSelectedAchievementsAsync()
    {
        var item = _selectedAchievementGame;
        if (item is null)
        {
            AchievementTiles.Clear();
            SelectedAchievementProgress = string.Empty;
            SelectedAchievementStatus = string.Empty;
            OnPropertyChanged(nameof(HasAchievementTiles));
            return;
        }

        var appId = GetSteamAppId(item.Game);
        if (appId <= 0)
        {
            AchievementTiles.Clear();
            SelectedAchievementProgress = string.Empty;
            SelectedAchievementStatus = Loc.T("Loc.Achievements.NoCatalog");
            OnPropertyChanged(nameof(HasAchievementTiles));
            return;
        }

        IsLoadingAchievements = true;

        try
        {
            // Rarity comes from a different Steam endpoint, so it runs next to
            // the profile and catalogue requests instead of after them.
            var percentagesTask = SteamGlobalStatsService.Shared
                .GetAsync(appId, _lifetime.Token);

            var result = await SteamAchievementsService.Shared
                .GetAsync(appId, _lifetime.Token)
                .ConfigureAwait(true);

            // Another game was selected while the catalogue was loading.
            if (!ReferenceEquals(_selectedAchievementGame, item))
            {
                return;
            }

            var catalog = await SteamAchievementCatalogService.Shared
                .GetAsync(appId, SteamAchievementCatalogService.Language, _lifetime.Token)
                .ConfigureAwait(true);

            if (!ReferenceEquals(_selectedAchievementGame, item))
            {
                return;
            }

            var local = new LocalAchievementsService().Get(item.Game, appId);
            var hasCatalog = catalog.Count > 0;

            var merged = AchievementMergeService
                .BuildAchievements(result, local, catalog)
                .OrderByDescending(achievement => achievement.Unlocked)
                .ToList();

            AchievementTimeService.Apply(item.Game, merged, _store);

            AchievementTiles.Clear();
            foreach (var achievement in merged)
            {
                AchievementTiles.Add(achievement);
            }

            var unlocked = merged.Count(achievement => achievement.Unlocked);
            SelectedAchievementProgress = result.Status == SteamAchievementsStatus.Success || hasCatalog
                ? Loc.Format("Loc.Achievements.Progress", unlocked, merged.Count)
                : string.Empty;

            SelectedAchievementStatus = merged.Count > 0
                ? result.Status switch
                {
                    SteamAchievementsStatus.NoSteam => Loc.T("Loc.Achievements.NoSteamNote"),
                    SteamAchievementsStatus.PrivateProfile => Loc.T("Loc.Achievements.PrivateNote"),
                    SteamAchievementsStatus.Error => Loc.T("Loc.Achievements.ErrorNote"),
                    _ => string.Empty,
                }
                : result.Status switch
                {
                    SteamAchievementsStatus.Success => Loc.T("Loc.Achievements.None"),
                    SteamAchievementsStatus.NoSteam => Loc.T("Loc.Achievements.NoSteam"),
                    SteamAchievementsStatus.PrivateProfile => Loc.T("Loc.Achievements.Private"),
                    SteamAchievementsStatus.NoAppId => Loc.T("Loc.Achievements.NoAppId"),
                    _ => Loc.T("Loc.Achievements.Error"),
                };

            // The list is already visible; rarity fills in as soon as it arrives.
            _ = AssignPercentagesAsync(item, percentagesTask);
        }
        catch (OperationCanceledException)
        {
            // The window closed or the selection changed.
        }
        catch
        {
            SelectedAchievementStatus = Loc.T("Loc.Achievements.Error");
        }
        finally
        {
            IsLoadingAchievements = false;
            OnPropertyChanged(nameof(HasAchievementTiles));
        }
    }
    private async Task AssignPercentagesAsync(
        AchievementGameItem item,
        Task<IReadOnlyDictionary<string, double>> percentagesTask)
    {
        try
        {
            var percentages = await percentagesTask.ConfigureAwait(true);
            if (!ReferenceEquals(_selectedAchievementGame, item))
            {
                return;
            }

            SteamGlobalStatsService.Assign(AchievementTiles, percentages);
        }
        catch (OperationCanceledException)
        {
            // The window closed or the selection changed.
        }
        catch
        {
            // Rarity is optional; the tiles keep the "no data" tooltip.
        }
    }
}
