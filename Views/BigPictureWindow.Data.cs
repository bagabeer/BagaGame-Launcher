using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BagaGame.Models;
using BagaGame.Services;

namespace BagaGame.Views;

/// <summary>Details, hero artwork and recent-achievement loading.</summary>
public partial class BigPictureWindow
{    private void ScheduleDetailsLoad()
    {
        _detailsToken?.Cancel();
        _detailsToken?.Dispose();

        var token = new CancellationTokenSource();
        _detailsToken = token;

        var game = _viewModel.SelectedGame;

        if (game is null)
        {
            _viewModel.SetHero(null);
            _viewModel.SetMetadata(null, null, null);
            return;
        }

        // Cached cards appear instantly and do not replay the fade-in.
        var hasMetadata = _metadataCache.TryGetValue(game.Id, out var cachedMetadata);
        var hasHero = _heroCache.TryGetValue(game.Id, out var cachedHero);

        if (hasMetadata)
        {
            _viewModel.SetMetadata(cachedMetadata?.Description, cachedMetadata?.Details, cachedMetadata?.Genres);
        }

        if (hasHero)
        {
            _viewModel.SetHero(cachedHero);
        }

        if (hasMetadata && hasHero && cachedHero is not null)
        {
            return;
        }

        if (!hasHero)
        {
            _viewModel.SetHero(null);
        }

        if (!hasMetadata)
        {
            _viewModel.SetMetadata(null, null, null);
        }

        _ = LoadDetailsAsync(game, token.Token);
    }
    private async Task LoadDetailsAsync(Game game, CancellationToken cancellationToken)
    {
        try
        {
            // Small debounce: holding an arrow key must not spam the store API.
            await Task.Delay(160, cancellationToken);

            if (!_metadataCache.ContainsKey(game.Id))
            {
                var metadata = await _library.GetGameMetadataAsync(game, cancellationToken);
                _metadataCache[game.Id] = metadata;

                if (!cancellationToken.IsCancellationRequested &&
                    ReferenceEquals(_viewModel.SelectedGame, game))
                {
                    _viewModel.SetMetadata(metadata?.Description, metadata?.Details, metadata?.Genres);
                }
            }

            if (_heroCache.ContainsKey(game.Id) && _heroCache[game.Id] is not null)
            {
                return;
            }

            var heroPath = _store.GetCustomHeroPath(game.Id);
            if (heroPath is null)
            {
                heroPath = await _library.GetHeroArtworkAsync(
                    game,
                    _store.SteamGridDbApiKey,
                    cancellationToken);
            }

            var hero = LoadBitmap(heroPath);
            _heroCache[game.Id] = hero;

            if (!cancellationToken.IsCancellationRequested &&
                ReferenceEquals(_viewModel.SelectedGame, game))
            {
                _viewModel.SetHero(hero);
            }
        }
        catch (OperationCanceledException)
        {
            // The selection changed; the newer request owns the banner.
        }
        catch
        {
            // Offline or a store hiccup: the poster fallback stays.
        }
    }
    private void ScheduleAchievementsLoad()
    {
        _achievementToken?.Cancel();
        _achievementToken?.Dispose();

        var token = new CancellationTokenSource();
        _achievementToken = token;

        var game = _viewModel.SelectedGame;
        if (game is null)
        {
            _viewModel.SetRecentAchievements(Array.Empty<RecentAchievementItem>());
            return;
        }

        if (_achievementCache.TryGetValue(game.Id, out var cached))
        {
            _viewModel.SetRecentAchievements(cached);
            return;
        }

        _viewModel.SetRecentAchievements(Array.Empty<RecentAchievementItem>());
        _ = LoadAchievementsAsync(game, token.Token);
    }
    private async Task LoadAchievementsAsync(Game game, CancellationToken cancellationToken)
    {
        try
        {
            // A short debounce: scrolling the carousel must not query Steam.
            await Task.Delay(280, cancellationToken);

            IReadOnlyList<RecentAchievementItem> items;
            var appId = _library.GetCachedSteamAppId(game);

            if (appId <= 0)
            {
                items = Array.Empty<RecentAchievementItem>();
            }
            else
            {
                var achievements = await RecentAchievementsService
                    .GetAsync(game, appId, cancellationToken)
                    .ConfigureAwait(true);

                AchievementTimeService.Apply(game, achievements, _store);

                items = achievements
                    .Take(5)
                    .Select(item => new RecentAchievementItem(item))
                    .ToList();
            }

            _achievementCache[game.Id] = items;

            if (!cancellationToken.IsCancellationRequested &&
                ReferenceEquals(_viewModel.SelectedGame, game))
            {
                _viewModel.SetRecentAchievements(items);
            }
        }
        catch (OperationCanceledException)
        {
            // The selection changed again.
        }
        catch
        {
            _achievementCache[game.Id] = Array.Empty<RecentAchievementItem>();
        }
    }
    private void OnLanguageChangedAchievements()
    {
        _achievementCache.Clear();
        ScheduleAchievementsLoad();
    }
    private static ImageSource? LoadBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bitmap.DecodePixelWidth = HeroDecodeWidth;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
    private static int HeroDecodeWidth
    {
        get
        {
            try
            {
                var width = System.Windows.Forms.Screen.PrimaryScreen?.Bounds.Width ?? 1920;
                return width >= 3000 ? 2560 : 1920;
            }
            catch
            {
                return 1920;
            }
        }
    }
}
