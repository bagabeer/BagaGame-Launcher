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

/// <summary>Game metadata and genres.</summary>
public partial class GameLibraryService
{    public async Task<string?> GetGenreAsync(Game game, CancellationToken cancellationToken)
    {
        var appId = game.AppId;
        if (appId <= 0)
        {
            appId = await ResolveSteamAppIdAsync(game, cancellationToken).ConfigureAwait(false);
        }

        if (appId <= 0)
        {
            return null;
        }

        await _genreGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var detailsUrl =
                $"https://store.steampowered.com/api/appdetails?appids={appId}&l=english&cc=US";

            using var response = await GetWithRetryAsync(detailsUrl, cancellationToken)
                .ConfigureAwait(false);

            if (response is null || !response.IsSuccessStatusCode)
            {
                return null;
            }

            using var stream = await response.Content
                .ReadAsStreamAsync()
                .ConfigureAwait(false);

            using var document = await JsonDocument.ParseAsync(
                    stream,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (!document.RootElement.TryGetProperty(appId.ToString(), out var entry) ||
                !entry.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("genres", out var genres) ||
                genres.ValueKind != JsonValueKind.Array ||
                genres.GetArrayLength() == 0)
            {
                return null;
            }

            var values = new List<string>();
            foreach (var item in genres.EnumerateArray())
            {
                var value = GetJsonString(item, "description");
                if (!string.IsNullOrWhiteSpace(value))
                {
                    values.Add(value);
                }
            }

            return SelectPrimaryGenre(values);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _genreGate.Release();
        }
    }
    public async Task<GameMetadata?> GetGameMetadataAsync(Game game, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(game.Id))
        {
            return null;
        }

        EnsureMetadataLoaded();

        var cacheKey = (Loc.Current == AppLanguage.Russian ? "ru:" : "en:") + game.Id;

        lock (_metadataLock)
        {
            if (_metadata.TryGetValue(cacheKey, out var cached) &&
                !string.IsNullOrWhiteSpace(cached.Details))
            {
                return cached;
            }
        }

        var appId = game.AppId;
        if (appId <= 0)
        {
            appId = await ResolveSteamAppIdAsync(game, cancellationToken).ConfigureAwait(false);
        }

        if (appId <= 0)
        {
            return null;
        }

        var language = Loc.Current == AppLanguage.Russian ? "russian" : "english";
        var result = new GameMetadata();

        try
        {
            var url =
                $"https://store.steampowered.com/api/appdetails?appids={appId}&l={language}&cc=US";

            using var response = await GetWithRetryAsync(url, cancellationToken)
                .ConfigureAwait(false);

            if (response is null || !response.IsSuccessStatusCode)
            {
                return null;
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
                return null;
            }

            result.Description = CleanSteamText(GetJsonString(data, "short_description"));
            result.Details = CleanSteamLongText(GetJsonString(data, "detailed_description"));

            if (string.IsNullOrWhiteSpace(result.Details))
            {
                result.Details = result.Description;
            }

            if (data.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in genres.EnumerateArray())
                {
                    // 37 = Free to Play, 70 = Early Access: labels, not genres.
                    var genreId = GetJsonInt(item, "id");
                    if (genreId is 37 or 70)
                    {
                        continue;
                    }

                    var value = GetJsonString(item, "description");
                    if (string.IsNullOrWhiteSpace(value) ||
                        NonDescriptiveGenres.Contains(value, StringComparer.OrdinalIgnoreCase) ||
                        result.Genres.Contains(value, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    result.Genres.Add(value);
                    if (result.Genres.Count == 3)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(result.Description) &&
            string.IsNullOrWhiteSpace(result.Details) &&
            result.Genres.Count == 0)
        {
            return null;
        }

        lock (_metadataLock)
        {
            _metadata[cacheKey] = result;
        }

        SaveMetadata();
        return result;
    }
    private static string? CleanSteamText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var decoded = System.Net.WebUtility.HtmlDecode(text);
        var stripped = Regex.Replace(decoded, "<[^>]+>", " ");
        return Regex.Replace(stripped, @"\s+", " ").Trim();
    }
    private static string? CleanSteamLongText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var decoded = System.Net.WebUtility.HtmlDecode(text).Replace('\u00A0', ' ');
        decoded = Regex.Replace(decoded, @"<\s*br\s*/?\s*>", "\n", RegexOptions.IgnoreCase);
        decoded = Regex.Replace(decoded, @"</\s*(p|div|li|h[1-6])\s*>", "\n", RegexOptions.IgnoreCase);
        decoded = Regex.Replace(decoded, "<[^>]+>", " ");

        var lines = decoded
            .Split('\n')
            .Select(line => Regex.Replace(line, @"[ \t]+", " ").Trim())
            .Where(line => line.Length > 0);

        return string.Join("\n", lines);
    }
    private static string? SelectPrimaryGenre(IReadOnlyList<string> genres)
    {
        if (genres.Count == 0)
        {
            return null;
        }

        // Tools and demo apps only carry "Free To Play"/"Early Access"; those
        // labels do not describe a genre and would create a meaningless group.
        var meaningful = genres
            .Where(genre => !string.IsNullOrWhiteSpace(genre))
            .Where(genre => !NonDescriptiveGenres.Contains(genre, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (meaningful.Count == 0)
        {
            return null;
        }

        foreach (var candidate in new[]
                 {
                     "RPG", "Simulation", "Strategy", "Racing", "Sports", "Indie",
                     "Adventure", "Massively Multiplayer", "Casual", "Action",
                 })
        {
            if (meaningful.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return meaningful[0];
    }
    private void EnsureMetadataLoaded()
    {
        lock (_metadataLock)
        {
            if (_metadataLoaded)
            {
                return;
            }

            _metadataLoaded = true;

            try
            {
                if (!File.Exists(MetadataPath))
                {
                    return;
                }

                var values = JsonSerializer.Deserialize<Dictionary<string, GameMetadata>>(
                    File.ReadAllText(MetadataPath));

                if (values is null)
                {
                    return;
                }

                foreach (var pair in values)
                {
                    _metadata[pair.Key] = pair.Value;
                }
            }
            catch
            {
                // A corrupt metadata cache is rebuilt on demand.
            }
        }
    }
    private void SaveMetadata()
    {
        try
        {
            string json;

            lock (_metadataLock)
            {
                json = JsonSerializer.Serialize(
                    _metadata,
                    IndentedJson);
            }

            var path = MetadataPath;
            var tempPath = path + ".tmp";
            File.WriteAllText(tempPath, json);
            FileEx.MoveOverwrite(tempPath, path);
        }
        catch
        {
            // Best effort: the banner simply loads the text again next launch.
        }
    }
}
