using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BagaGame.Compat;
using System.Text.Json;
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

namespace BagaGame.Services;

/// <summary>Cover/hero search, download and cache.</summary>
public partial class GameLibraryService
{    public async Task<System.Windows.Media.ImageSource?> GetCoverAsync(
        Game game,
        CancellationToken cancellationToken)
    {
        if (game.AppId > 0)
        {
            var steamCover = await GetSteamCoverAsync(game.AppId, cancellationToken);
            if (steamCover is not null)
            {
                return steamCover;
            }
        }

        if (!string.IsNullOrWhiteSpace(game.InstallPath))
        {
            var localPath = FindLocalCover(game.InstallPath);
            if (localPath is not null)
            {
                try
                {
                    return LoadFrozen(localPath);
                }
                catch
                {
                    // A broken image simply means: try the store lookup below.
                }
            }
        }

        var resolvedAppId = await ResolveSteamAppIdAsync(game, cancellationToken);
        return resolvedAppId > 0
            ? await GetSteamCoverAsync(resolvedAppId, cancellationToken)
            : null;
    }
    public Task<byte[]?> DownloadCoverBytesAsync(string url, CancellationToken cancellationToken)
        => IsAllowedImageUrl(url)
            ? DownloadImageAsync(url, cancellationToken)
            : Task.FromResult<byte[]?>(null);
    public async Task<IReadOnlyList<CoverCandidate>> SearchSteamGridDbAsync(
        Game game,
        string? query,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var results = new List<CoverCandidate>();

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return results;
        }

        var term = string.IsNullOrWhiteSpace(query) ? game.Title : query.Trim();
        if (string.IsNullOrWhiteSpace(term))
        {
            return results;
        }

        try
        {
            var searchUrl =
                "https://www.steamgriddb.com/api/v2/search/autocomplete/"
                + Uri.EscapeDataString(term);

            using var searchResponse = await GetWithRetryAsync(
                    searchUrl,
                    cancellationToken,
                    bearerToken: apiKey)
                .ConfigureAwait(false);

            if (searchResponse is null || !searchResponse.IsSuccessStatusCode)
            {
                return results;
            }

            using var searchStream = await searchResponse.Content
                .ReadAsStreamAsync()
                .ConfigureAwait(false);

            using var searchDocument = await JsonDocument.ParseAsync(
                    searchStream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!searchDocument.RootElement.TryGetProperty("data", out var games) ||
                games.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            // Autocomplete is relevance-sorted. Taking only the first entry
            // keeps artwork of other games out of the picker.
            var gameId = 0;
            var name = string.Empty;

            foreach (var item in games.EnumerateArray())
            {
                var id = GetJsonInt(item, "id");
                var title = GetJsonString(item, "name") ?? string.Empty;

                if (id > 0 && title.Length > 0)
                {
                    gameId = id;
                    name = title;
                    break;
                }
            }

            if (gameId <= 0)
            {
                return results;
            }

            var found = new List<(string Url, string Thumb)>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var page = 0; page < 3 && found.Count < 36; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var gridsUrl =
                    "https://www.steamgriddb.com/api/v2/grids/game/"
                    + gameId
                    + "?page="
                    + page
                    + "&dimensions=600x900&types=static&nsfw=false&humor=false&epilepsy=false";

                using var gridResponse = await GetWithRetryAsync(
                        gridsUrl,
                        cancellationToken,
                        bearerToken: apiKey)
                    .ConfigureAwait(false);

                if (gridResponse is null || !gridResponse.IsSuccessStatusCode)
                {
                    break;
                }

                using var gridStream = await gridResponse.Content
                    .ReadAsStreamAsync()
                    .ConfigureAwait(false);

                using var gridDocument = await JsonDocument.ParseAsync(
                        gridStream,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (!gridDocument.RootElement.TryGetProperty("data", out var grids) ||
                    grids.ValueKind != JsonValueKind.Array ||
                    grids.GetArrayLength() == 0)
                {
                    break;
                }

                foreach (var grid in grids.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (found.Count >= 36)
                    {
                        break;
                    }

                    var url = GetJsonString(grid, "url");
                    if (url is null || !IsAllowedImageUrl(url) || !seenUrls.Add(url))
                    {
                        continue;
                    }

                    var width = GetJsonInt(grid, "width");
                    var height = GetJsonInt(grid, "height");

                    // SteamGridDB can return landscape assets even when the
                    // dimension filter is present; keep only 2:3 posters.
                    if (width > 0 && height > 0 &&
                        Math.Abs((double)width / height - 2.0 / 3.0) > 0.02)
                    {
                        continue;
                    }

                    found.Add((url, GetJsonString(grid, "thumb") ?? url));
                }
            }

            // Resolve previews in parallel; DownloadImageAsync already limits
            // the number of simultaneous requests.
            var previewTasks = found.Select(async item =>
            {
                var bytes = await DownloadImageAsync(item.Thumb, cancellationToken)
                    .ConfigureAwait(false);

                var preview = bytes is null
                    ? null
                    : CoverImage.LoadBytes(bytes, 320);

                return preview is null
                    ? null
                    : new CoverCandidate(item.Url, name, preview);
            });

            foreach (var candidate in await Task.WhenAll(previewTasks).ConfigureAwait(false))
            {
                if (candidate is not null)
                {
                    results.Add(candidate);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Invalid key, offline API or changed response: the picker simply
            // shows no SteamGridDB results.
        }

        return results;
    }
    public async Task<IReadOnlyList<CoverCandidate>> SearchSteamGridDbHeroesAsync(
        Game game,
        string? query,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var results = new List<CoverCandidate>();

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return results;
        }

        var term = string.IsNullOrWhiteSpace(query) ? game.Title : query.Trim();
        if (string.IsNullOrWhiteSpace(term))
        {
            return results;
        }

        try
        {
            var searchUrl =
                "https://www.steamgriddb.com/api/v2/search/autocomplete/"
                + Uri.EscapeDataString(term);

            using var searchResponse = await GetWithRetryAsync(
                    searchUrl,
                    cancellationToken,
                    bearerToken: apiKey)
                .ConfigureAwait(false);

            if (searchResponse is null || !searchResponse.IsSuccessStatusCode)
            {
                return results;
            }

            using var searchStream = await searchResponse.Content
                .ReadAsStreamAsync()
                .ConfigureAwait(false);

            using var searchDocument = await JsonDocument.ParseAsync(
                    searchStream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!searchDocument.RootElement.TryGetProperty("data", out var games) ||
                games.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            var gameId = 0;
            var name = string.Empty;

            foreach (var item in games.EnumerateArray())
            {
                var id = GetJsonInt(item, "id");
                var title = GetJsonString(item, "name") ?? string.Empty;

                if (id > 0 && title.Length > 0)
                {
                    gameId = id;
                    name = title;
                    break;
                }
            }

            if (gameId <= 0)
            {
                return results;
            }

            var found = new List<(string Url, string Thumb)>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var page = 0; page < 2 && found.Count < 30; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var heroesUrl =
                    "https://www.steamgriddb.com/api/v2/heroes/game/"
                    + gameId
                    + "?page="
                    + page
                    + "&types=static&nsfw=false&humor=false&epilepsy=false";

                using var heroResponse = await GetWithRetryAsync(
                        heroesUrl,
                        cancellationToken,
                        bearerToken: apiKey)
                    .ConfigureAwait(false);

                if (heroResponse is null || !heroResponse.IsSuccessStatusCode)
                {
                    break;
                }

                using var heroStream = await heroResponse.Content
                    .ReadAsStreamAsync()
                    .ConfigureAwait(false);

                using var heroDocument = await JsonDocument.ParseAsync(
                        heroStream,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (!heroDocument.RootElement.TryGetProperty("data", out var heroes) ||
                    heroes.ValueKind != JsonValueKind.Array ||
                    heroes.GetArrayLength() == 0)
                {
                    break;
                }

                foreach (var hero in heroes.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (found.Count >= 30)
                    {
                        break;
                    }

                    var url = GetJsonString(hero, "url");
                    if (url is null || !IsAllowedImageUrl(url) || !seenUrls.Add(url))
                    {
                        continue;
                    }

                    var width = GetJsonInt(hero, "width");
                    var height = GetJsonInt(hero, "height");

                    // The hero panel is full-screen wide; square artwork would
                    // be cropped into an unreadable strip.
                    if (width > 0 && height > 0 &&
                        (width < 1280 || height < 480 ||
                         (double)width / height < 2.0))
                    {
                        continue;
                    }

                    found.Add((url, GetJsonString(hero, "thumb") ?? url));
                }
            }

            var previewTasks = found.Select(async item =>
            {
                var bytes = await DownloadImageAsync(item.Thumb, cancellationToken)
                    .ConfigureAwait(false);

                var preview = bytes is null
                    ? null
                    : CoverImage.LoadBytes(bytes, 640);

                return preview is null
                    ? null
                    : new CoverCandidate(item.Url, name, preview);
            });

            foreach (var candidate in await Task.WhenAll(previewTasks).ConfigureAwait(false))
            {
                if (candidate is not null)
                {
                    results.Add(candidate);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Invalid key, offline API or changed response: no banner results.
        }

        return results;
    }
    public void InvalidateHeroArtwork(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return;
        }

        try
        {
            var path = Path.Combine(_coverCacheDirectory, "heroes", HeroFileName(gameId));
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A cached banner is harmless; the custom one is already removed.
        }
    }
    public async Task<string?> GetHeroArtworkAsync(
        Game game,
        string? steamGridDbKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(game.Id))
        {
            return null;
        }

        var directory = Path.Combine(_coverCacheDirectory, "heroes");

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch
        {
            return null;
        }

        var path = Path.Combine(directory, HeroFileName(game.Id));

        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 4096)
            {
                return path;
            }
        }
        catch
        {
            // A locked cache file is simply rebuilt.
        }

        var appId = game.AppId;
        if (appId <= 0)
        {
            appId = await ResolveSteamAppIdAsync(game, cancellationToken).ConfigureAwait(false);
        }

        if (appId > 0)
        {
            var steamUrl =
                $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/library_hero.jpg";

            if (IsAllowedImageUrl(steamUrl))
            {
                var bytes = await DownloadImageAsync(steamUrl, cancellationToken).ConfigureAwait(false);
                if (LooksLikeImage(bytes) && TrySave(file: path, bytes!))
                {
                    return path;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(steamGridDbKey))
        {
            var heroUrl = await FindSteamGridDbHeroAsync(
                    game.Title,
                    steamGridDbKey,
                    cancellationToken)
                .ConfigureAwait(false);

            if (heroUrl is not null)
            {
                var bytes = await DownloadImageAsync(heroUrl, cancellationToken).ConfigureAwait(false);
                if (LooksLikeImage(bytes) && TrySave(file: path, bytes!))
                {
                    return path;
                }
            }
        }

        return null;
    }
    private async Task<string?> FindSteamGridDbHeroAsync(
        string title,
        string apiKey,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        try
        {
            var searchUrl =
                "https://www.steamgriddb.com/api/v2/search/autocomplete/"
                + Uri.EscapeDataString(title.Trim());

            using var searchResponse = await GetWithRetryAsync(
                    searchUrl,
                    cancellationToken,
                    bearerToken: apiKey)
                .ConfigureAwait(false);

            if (searchResponse is null || !searchResponse.IsSuccessStatusCode)
            {
                return null;
            }

            using var searchStream = await searchResponse.Content
                .ReadAsStreamAsync()
                .ConfigureAwait(false);

            using var searchDocument = await JsonDocument.ParseAsync(
                    searchStream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!searchDocument.RootElement.TryGetProperty("data", out var games) ||
                games.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var gameId = 0;
            foreach (var item in games.EnumerateArray())
            {
                gameId = GetJsonInt(item, "id");
                if (gameId > 0)
                {
                    break;
                }
            }

            if (gameId <= 0)
            {
                return null;
            }

            var heroesUrl =
                "https://www.steamgriddb.com/api/v2/heroes/game/"
                + gameId
                + "?types=static&nsfw=false&humor=false&epilepsy=false";

            using var heroesResponse = await GetWithRetryAsync(
                    heroesUrl,
                    cancellationToken,
                    bearerToken: apiKey)
                .ConfigureAwait(false);

            if (heroesResponse is null || !heroesResponse.IsSuccessStatusCode)
            {
                return null;
            }

            using var heroesStream = await heroesResponse.Content
                .ReadAsStreamAsync()
                .ConfigureAwait(false);

            using var heroesDocument = await JsonDocument.ParseAsync(
                    heroesStream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!heroesDocument.RootElement.TryGetProperty("data", out var heroes) ||
                heroes.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? best = null;
            var bestArea = 0;

            foreach (var hero in heroes.EnumerateArray())
            {
                var url = GetJsonString(hero, "url");
                if (url is null || !IsAllowedImageUrl(url))
                {
                    continue;
                }

                var width = GetJsonInt(hero, "width");
                var height = GetJsonInt(hero, "height");

                // Prefer true wide art; a square thumbnail would look blurry.
                if (width < 1280 || height < 480)
                {
                    continue;
                }

                var area = width * height;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = url;
                }
            }

            return best;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
    private static bool LooksLikeImage(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 512)
        {
            return false;
        }

        var jpeg = bytes[0] == 0xFF && bytes[1] == 0xD8;
        var png = bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
        return jpeg || png;
    }
    private static bool TrySave(string file, byte[] bytes)
    {
        try
        {
            var temp = file + ".tmp";
            File.WriteAllBytes(temp, bytes);
            FileEx.MoveOverwrite(temp, file);
            return true;
        }
        catch
        {
            return false;
        }
    }
    private static string HeroFileName(string id)
    {
        // Game ids contain paths and punctuation; a short hash keeps the file
        // name valid and under the Windows path limit.
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(id));
        var text = BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();

        return text.Substring(0, 24) + ".jpg";
    }
    private async Task<System.Windows.Media.ImageSource?> GetSteamCoverAsync(
        int appId,
        CancellationToken cancellationToken)
    {
        if (appId <= 0)
        {
            return null;
        }

        var cachePath = Path.Combine(_coverCacheDirectory, $"{appId}.jpg");

        // Older builds cached a 460x215 header for newly announced games, which
        // looks blurry stretched into a 180x260 card. Such files are replaced.
        var cacheIsUsable = File.Exists(cachePath) &&
                            new FileInfo(cachePath).Length > 0 &&
                            IsPortraitCover(cachePath);

        if (!cacheIsUsable && File.Exists(cachePath))
        {
            TryDelete(cachePath);
        }

        if (!cacheIsUsable)
        {
            var downloaded = await TryDownloadCoverAsync(appId, cachePath, cancellationToken)
                             && IsPortraitCover(cachePath);

            if (!downloaded)
            {
                TryDelete(cachePath);

                // Portrait caps from the store API; the predictable CDN paths are
                // missing for games that are announced but not released yet.
                downloaded = await TryDownloadStoreBrowseCoverAsync(
                    appId,
                    cachePath,
                    cancellationToken);
            }

            if (!downloaded)
            {
                // Last resort: any store artwork (may be a landscape header).
                downloaded = await TryDownloadAppDetailsCoverAsync(
                    appId,
                    cachePath,
                    cancellationToken);
            }

            if (!downloaded)
            {
                return null;
            }
        }

        try
        {
            return LoadFrozen(cachePath);
        }
        catch
        {
            // A corrupt cache entry should never break the library.
            try { File.Delete(cachePath); } catch { /* ignored */ }
            return null;
        }
    }
    private async Task<bool> TryDownloadCoverAsync(
        int appId,
        string cachePath,
        CancellationToken cancellationToken)
    {
        foreach (var template in CoverUrls)
        {
            try
            {
                var url = string.Format(template, appId);
                var bytes = await DownloadImageAsync(url, cancellationToken)
                    .ConfigureAwait(false);

                if (bytes is null)
                {
                    continue;
                }

                // Unique suffix: two scans may download the same cover at once.
                var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await FileEx.WriteAllBytesAsync(tempPath, bytes, cancellationToken)
                        .ConfigureAwait(false);
                    FileEx.MoveOverwrite(tempPath, cachePath);
                    return true;
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath))
                        {
                            File.Delete(tempPath);
                        }
                    }
                    catch
                    {
                        // A leftover temp file is harmless.
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Try the next URL; the card falls back to its placeholder.
            }
        }

        return false;
    }
    private async Task<bool> TryDownloadStoreBrowseCoverAsync(
        int appId,
        string cachePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var input = "{\"ids\":[{\"appid\":" + appId + "}],"
                        + "\"context\":{\"language\":\"english\",\"country_code\":\"US\"},"
                        + "\"data_request\":{\"include_assets\":true}}";

            var apiUrl = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json="
                         + Uri.EscapeDataString(input);

            using var response = await GetWithRetryAsync(apiUrl, cancellationToken)
                .ConfigureAwait(false);

            if (response is null || !response.IsSuccessStatusCode)
            {
                return false;
            }

            using var stream = await response.Content
                .ReadAsStreamAsync()
                .ConfigureAwait(false);

            using var document = await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!document.RootElement.TryGetProperty("response", out var payload) ||
                !payload.TryGetProperty("store_items", out var items) ||
                items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() == 0)
            {
                return false;
            }

            var item = items[0];
            if (!item.TryGetProperty("assets", out var assets) ||
                !assets.TryGetProperty("asset_url_format", out var formatElement))
            {
                return false;
            }

            var assetFormat = formatElement.GetString();
            if (string.IsNullOrWhiteSpace(assetFormat))
            {
                return false;
            }

            foreach (var key in new[] { "library_capsule_2x", "library_capsule" })
            {
                if (!assets.TryGetProperty(key, out var fileElement))
                {
                    continue;
                }

                var fileName = fileElement.GetString();
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    continue;
                }

                var imageUrl = "https://shared.akamai.steamstatic.com/store_item_assets/"
                               + assetFormat.Replace("${FILENAME}", fileName);

                if (await TryDownloadPortraitAsync(imageUrl, cachePath, cancellationToken)
                    .ConfigureAwait(false))
                {
                    return true;
                }
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }
    private async Task<bool> TryDownloadPortraitAsync(
        string url,
        string cachePath,
        CancellationToken cancellationToken)
    {
        if (!IsAllowedImageUrl(url))
        {
            return false;
        }

        try
        {
            using var response = await GetWithRetryAsync(url, cancellationToken)
                .ConfigureAwait(false);

            if (response is null || !response.IsSuccessStatusCode)
            {
                return false;
            }

            var declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength.HasValue && declaredLength.Value > MaxCoverBytes)
            {
                return false;
            }

            var bytes = await response.Content
                .ReadAsByteArrayAsync()
                .ConfigureAwait(false);

            if (bytes.Length < 512 || bytes.Length > MaxCoverBytes)
            {
                return false;
            }

            var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await FileEx.WriteAllBytesAsync(tempPath, bytes, cancellationToken)
                    .ConfigureAwait(false);

                if (!IsPortraitCover(tempPath))
                {
                    return false;
                }

                FileEx.MoveOverwrite(tempPath, cachePath);
                return true;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // A leftover temp file is harmless.
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }
    private static bool IsPortraitCover(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.None,
                BitmapCacheOption.OnLoad);

            var frame = decoder.Frames[0];

            // A decompression bomb is rejected before the image is rendered.
            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0 ||
                frame.PixelWidth > MaxCoverDimension ||
                frame.PixelHeight > MaxCoverDimension ||
                (long)frame.PixelWidth * frame.PixelHeight > MaxCoverPixels)
            {
                return false;
            }

            return frame.PixelHeight > frame.PixelWidth;
        }
        catch
        {
            return false;
        }
    }
    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // The next download simply overwrites it.
        }
    }
    private async Task<bool> TryDownloadAppDetailsCoverAsync(
        int appId,
        string cachePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var detailsUrl = $"https://store.steampowered.com/api/appdetails?appids={appId}&l=english&cc=US";
            using var response = await GetWithRetryAsync(detailsUrl, cancellationToken)
                .ConfigureAwait(false);

            if (response is null || !response.IsSuccessStatusCode)
            {
                return false;
            }

            using var stream = await response.Content
                .ReadAsStreamAsync()
                .ConfigureAwait(false);

            using var document = await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!document.RootElement.TryGetProperty(appId.ToString(), out var entry) ||
                !entry.TryGetProperty("data", out var data))
            {
                return false;
            }

            var imageUrl = GetJsonString(data, "header_image")
                           ?? GetJsonString(data, "capsule_image");

            if (string.IsNullOrWhiteSpace(imageUrl) || !IsAllowedImageUrl(imageUrl))
            {
                return false;
            }

            using var imageResponse = await GetWithRetryAsync(imageUrl, cancellationToken)
                .ConfigureAwait(false);

            if (imageResponse is null || !imageResponse.IsSuccessStatusCode)
            {
                return false;
            }

            var declaredLength = imageResponse.Content.Headers.ContentLength;
            if (declaredLength.HasValue && declaredLength.Value > MaxCoverBytes)
            {
                return false;
            }

            var bytes = await imageResponse.Content
                .ReadAsByteArrayAsync()
                .ConfigureAwait(false);

            if (bytes.Length < 512 || bytes.Length > MaxCoverBytes)
            {
                return false;
            }

            var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await FileEx.WriteAllBytesAsync(tempPath, bytes, cancellationToken)
                    .ConfigureAwait(false);
                FileEx.MoveOverwrite(tempPath, cachePath);
                return true;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // A leftover temp file is harmless.
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }
    private static System.Windows.Media.ImageSource LoadFrozen(string path)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        bitmap.DecodePixelWidth = CoverDecodeWidth;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
    private static int ChooseCoverDecodeWidth()
    {
        try
        {
            // The largest sharp cover is the 200 DIP library card; the list,
            // the picker and the achievement thumbs are smaller, and Big
            // Picture shows the poster only as a blurred backdrop. Decode at
            // the card's physical pixel size plus a small margin, so quality is
            // unchanged while memory stays flat on large libraries.
            double dpi = 96;
            try
            {
                using var probe = new System.Drawing.Bitmap(1, 1);
                dpi = probe.HorizontalResolution;
            }
            catch
            {
                // Fall back to 96 DPI; the cover is then decoded at the card's
                // logical size, which is still crisp on this monitor.
            }

            var scale = dpi / 96.0;
            var width = (int)Math.Ceiling(200 * scale * 1.25);
            return Math.Max(200, Math.Min(720, width));
        }
        catch
        {
            return 360;
        }
    }
    private static string? FindLocalCover(string folder)
    {
        try
        {
            foreach (var name in LocalCoverNames)
            {
                foreach (var extension in LocalCoverExtensions)
                {
                    var candidate = Path.Combine(folder, name + extension);
                    var info = new FileInfo(candidate);
                    if (info.Exists && info.Length > 2048)
                    {
                        return candidate;
                    }
                }
            }

            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var extension = Path.GetExtension(file);
                if (!LocalCoverExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var stem = Path.GetFileNameWithoutExtension(file);
                if (stem.IndexOf("cover", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    stem.IndexOf("poster", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    stem.IndexOf("boxart", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var info = new FileInfo(file);
                    if (info.Length > 2048)
                    {
                        return file;
                    }
                }
            }
        }
        catch
        {
            // Unreadable folder: no local artwork.
        }

        return null;
    }
    private async Task<int> ResolveSteamAppIdAsync(Game game, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(game.Title) || string.IsNullOrWhiteSpace(game.Id))
        {
            return 0;
        }

        EnsureStoreIdsLoaded();

        lock (_storeIdsLock)
        {
            if (_storeIds.TryGetValue(game.Id, out var cached))
            {
                return cached;
            }

            if (_storeSearchMisses.Contains(game.Id))
            {
                return 0;
            }
        }

        await _storeSearchGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var query = BuildSearchQuery(game.Title);
            if (query.Length == 0)
            {
                return 0;
            }

            var uri = "https://store.steampowered.com/api/storesearch/?term="
                      + Uri.EscapeDataString(query)
                      + "&l=english&cc=US";

            using var response = await GetWithRetryAsync(uri, cancellationToken)
                .ConfigureAwait(false);

            if (response is null || !response.IsSuccessStatusCode)
            {
                return 0;
            }

            using var stream = await response.Content
                .ReadAsStreamAsync()
                .ConfigureAwait(false);

            using var document = await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var match = FindBestStoreMatch(game.Title, document.RootElement);

            lock (_storeIdsLock)
            {
                if (match > 0)
                {
                    _storeIds[game.Id] = match;
                }
                else
                {
                    _storeSearchMisses.Add(game.Id);
                }
            }

            if (match > 0)
            {
                SaveStoreIds();
            }

            return match;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Offline or a changed API: the poster placeholder stays.
            return 0;
        }
        finally
        {
            _storeSearchGate.Release();
        }
    }
    public void ForgetGameArt(Game game, IReadOnlyCollection<Game> remainingGames)
    {
        if (game is null || string.IsNullOrWhiteSpace(game.Id))
        {
            return;
        }

        EnsureStoreIdsLoaded();

        int appId;
        bool changed;

        lock (_storeIdsLock)
        {
            appId = game.AppId > 0
                ? game.AppId
                : _storeIds.TryGetValue(game.Id, out var cached) ? cached : 0;

            changed = _storeIds.Remove(game.Id);
            changed |= _storeSearchMisses.Remove(game.Id);
        }

        if (changed)
        {
            SaveStoreIds();
        }

        // The hero cache is keyed by the game id, so it always belongs to this
        // card and can be removed even when no AppID was resolved.
        TryDelete(Path.Combine(_coverCacheDirectory, "heroes", HeroFileName(game.Id)));

        if (appId <= 0)
        {
            return;
        }

        var stillUsed = remainingGames.Any(
            other => !ReferenceEquals(other, game) && other.AppId == appId);

        if (!stillUsed)
        {
            TryDelete(Path.Combine(_coverCacheDirectory, $"{appId}.jpg"));
        }
    }
    private static int FindBestStoreMatch(string title, JsonElement root)
    {
        if (!root.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        var queryTokens = TokenizeTitle(title);
        if (queryTokens.Count == 0)
        {
            return 0;
        }

        var queryText = string.Concat(queryTokens);
        var bestId = 0;
        var bestScore = 0d;

        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idElement) ||
                idElement.ValueKind != JsonValueKind.Number ||
                !idElement.TryGetInt32(out var appId) ||
                appId <= 0 ||
                !item.TryGetProperty("name", out var nameElement))
            {
                continue;
            }

            var name = nameElement.GetString();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var candidateTokens = TokenizeTitle(name);
            if (candidateTokens.Count == 0)
            {
                continue;
            }

            var overlap = queryTokens.Intersect(candidateTokens, StringComparer.Ordinal).Count();
            var coverage = overlap / (double)queryTokens.Count;
            var precision = overlap / (double)candidateTokens.Count;

            // Require most of the requested words and a reasonable share of the
            // candidate's words, so sequels and DLC are not mixed up.
            if (coverage < 0.6 || precision < 0.4)
            {
                continue;
            }

            var candidateText = string.Concat(candidateTokens);
            double score;

            if (string.Equals(queryText, candidateText, StringComparison.Ordinal))
            {
                score = 1.0;
            }
            else if (candidateText.IndexOf(queryText, StringComparison.Ordinal) >= 0 ||
                     queryText.IndexOf(candidateText, StringComparison.Ordinal) >= 0)
            {
                var shorter = Math.Min(queryText.Length, candidateText.Length);
                var longer = Math.Max(queryText.Length, candidateText.Length);
                score = 0.82 + 0.12 * (shorter / (double)longer);
            }
            else
            {
                score = coverage * 0.65 + precision * 0.35;
            }

            if (IsExtraContent(name))
            {
                score -= 0.3;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestId = appId;
            }
        }

        return bestScore >= 0.65 ? bestId : 0;
    }
    private static string BuildSearchQuery(string title)
        => string.Join(" ", TokenizeTitle(title));
    private static List<string> TokenizeTitle(string value)
    {
        var cleaned = CleanGameTitle(value)
            .Replace("'", string.Empty)
            .Replace("’", string.Empty);

        // "Lossless Scaling v3.1.0.2" -> "Lossless Scaling"
        cleaned = Regex.Replace(cleaned, @"\bv\d+(?:\.\d+)+\b", " ", RegexOptions.IgnoreCase);

        var tokens = new List<string>();

        foreach (Match match in Regex.Matches(cleaned.ToLowerInvariant(), @"[\p{L}\p{N}]+"))
        {
            var token = match.Value;

            if (Regex.IsMatch(token, @"^(19|20)\d{2}$"))
            {
                continue; // release year in a repack folder name
            }

            if (token is "remake" or "remastered")
            {
                continue; // stores usually omit this suffix
            }

            tokens.Add(token);
        }

        return tokens;
    }
}
