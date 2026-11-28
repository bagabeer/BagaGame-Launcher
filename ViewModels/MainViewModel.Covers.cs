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

/// <summary>Cover and hero search, apply and reset.</summary>
public partial class MainViewModel
{    public async Task ChangeCoverCacheDirectoryAsync(string? directory)
    {
        if (!_libraryService.TrySetCacheDirectory(directory))
        {
            SetStatus("Loc.Status.CacheFailed");
            return;
        }

        _store.CoverCacheDirectory = string.Equals(
            _libraryService.CoverCacheDirectory,
            GameLibraryService.DefaultCoverCacheDirectory,
            StringComparison.OrdinalIgnoreCase)
            ? null
            : directory;

        OnPropertyChanged(nameof(CoverCacheDirectory));
        OnPropertyChanged(nameof(IsCustomCoverCache));

        foreach (var game in Games)
        {
            game.Cover = null;
        }

        SetStatus("Loc.Status.CacheUpdated");
        await LoadCoversAsync(_lifetime.Token);
    }
    public async Task SearchCoversAsync(Game game, string query)
    {
        CoverResults.Clear();

        if (!IsSteamGridDbConfigured)
        {
            CoverStatusText = Loc.T("Loc.Cover.NeedKey");
            return;
        }

        CoverStatusText = Loc.T("Loc.Cover.Searching");

        try
        {
            var results = await _libraryService.SearchSteamGridDbAsync(
                game,
                query,
                SteamGridDbApiKey,
                _lifetime.Token);

            foreach (var candidate in results)
            {
                CoverResults.Add(candidate);
            }

            CoverStatusText = results.Count == 0
                ? Loc.T("Loc.Cover.SgdbNotFound")
                : Loc.Format("Loc.Cover.Found", results.Count);
        }
        catch (OperationCanceledException)
        {
            // Window closing.
        }
        catch
        {
            CoverStatusText = Loc.T("Loc.Cover.Failed");
        }
    }
    public async Task SearchHeroesAsync(Game game, string query)
    {
        HeroResults.Clear();

        if (!IsSteamGridDbConfigured)
        {
            CoverStatusText = Loc.T("Loc.Cover.NeedKey");
            return;
        }

        CoverStatusText = Loc.T("Loc.Cover.Searching");

        try
        {
            var results = await _libraryService.SearchSteamGridDbHeroesAsync(
                game,
                query,
                SteamGridDbApiKey,
                _lifetime.Token);

            foreach (var candidate in results)
            {
                HeroResults.Add(candidate);
            }

            CoverStatusText = results.Count == 0
                ? Loc.T("Loc.Cover.SgdbNotFound")
                : Loc.Format("Loc.Cover.Found", results.Count);
        }
        catch (OperationCanceledException)
        {
            // Window closing.
        }
        catch
        {
            CoverStatusText = Loc.T("Loc.Cover.Failed");
        }
    }
    public async Task<bool> ApplyCoverAsync(Game game, CoverCandidate candidate)
    {
        CoverStatusText = Loc.T("Loc.Cover.Applying");

        try
        {
            var bytes = await _libraryService.DownloadCoverBytesAsync(
                candidate.Url,
                _lifetime.Token);

            var image = bytes is null ? null : CoverImage.LoadBytes(bytes);
            var poster = image is null ? null : CoverImage.CenterCrop(image);
            return SaveCover(game, poster);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            CoverStatusText = Loc.T("Loc.Cover.Failed");
            return false;
        }
    }
    public async Task<bool> ApplyHeroAsync(Game game, CoverCandidate candidate)
    {
        CoverStatusText = Loc.T("Loc.Cover.Applying");

        try
        {
            var bytes = await _libraryService.DownloadCoverBytesAsync(
                candidate.Url,
                _lifetime.Token);

            var image = bytes is null ? null : CoverImage.LoadBytes(bytes);
            var hero = image is null ? null : CoverImage.CenterCropHero(image);
            return SaveHero(game, hero);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            CoverStatusText = Loc.T("Loc.Cover.Failed");
            return false;
        }
    }
    public bool ApplyCustomHero(
        Game game,
        BitmapSource source,
        double zoom,
        double offsetX,
        double offsetY,
        double viewportWidth,
        double viewportHeight)
    {
        var hero = CoverImage.CropToHero(
            source,
            zoom,
            offsetX,
            offsetY,
            viewportWidth,
            viewportHeight);

        return SaveHero(game, hero);
    }
    public bool ApplyCustomCover(
        Game game,
        BitmapSource source,
        double zoom,
        double offsetX,
        double offsetY,
        double viewportWidth,
        double viewportHeight)
    {
        var poster = CoverImage.CropToPoster(
            source,
            zoom,
            offsetX,
            offsetY,
            viewportWidth,
            viewportHeight);

        return SaveCover(game, poster);
    }
    public async Task ResetCoverAsync(Game game)
    {
        _store.RemoveCustomCover(game.Id);
        game.Cover = null;
        await LoadCoverAsync(game, _lifetime.Token, DownloadCovers);
    }
    public void ResetHero(Game game)
    {
        if (_store.GetCustomHeroPath(game.Id) is null)
        {
            CoverStatusText = Loc.T("Loc.Cover.Applied");
            return;
        }

        _store.RemoveCustomHero(game.Id);
        _libraryService.InvalidateHeroArtwork(game.Id);
        CoverStatusText = Loc.T("Loc.Cover.Applied");
    }
    private bool SaveHero(Game game, BitmapSource? hero)
    {
        if (hero is null)
        {
            CoverStatusText = Loc.T("Loc.Cover.Failed");
            return false;
        }

        var jpeg = CoverImage.ToJpeg(hero);
        var path = jpeg is null ? null : _store.SaveCustomHero(game.Id, jpeg);

        if (string.IsNullOrWhiteSpace(path))
        {
            CoverStatusText = Loc.T("Loc.Cover.Failed");
            return false;
        }

        CoverStatusText = Loc.T("Loc.Cover.Applied");
        return true;
    }
    private bool SaveCover(Game game, BitmapSource? poster)
    {
        if (poster is null)
        {
            CoverStatusText = Loc.T("Loc.Cover.Failed");
            return false;
        }

        var jpeg = CoverImage.ToJpeg(poster);
        var path = jpeg is null ? null : _store.SaveCustomCover(game.Id, jpeg);
        var loaded = path is null ? null : CoverImage.LoadFile(path);

        if (loaded is null)
        {
            CoverStatusText = Loc.T("Loc.Cover.Failed");
            return false;
        }

        game.Cover = loaded;
        CoverStatusText = Loc.T("Loc.Cover.Applied");
        return true;
    }
}
