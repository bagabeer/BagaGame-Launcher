using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using BagaGame.Models;

namespace BagaGame.Services;

/// <summary>
/// Persists user edits (custom titles, hidden games, extra scan folders and
/// preferences) in <c>BagaGameData\library.json</c> next to the executable, or
/// in <c>%LocalAppData%\BagaGame</c> when that folder is read-only.
/// </summary>
public sealed class LibraryStore
{
    private static readonly IReadOnlyDictionary<string, long> EmptyUnlockTimes =
        new Dictionary<string, long>();

    private static readonly JsonSerializerOptions SaveJson = new() { WriteIndented = false };

    private readonly string _filePath;
    private readonly LibraryData _data;
    private readonly object _saveGate = new();
    private DispatcherTimer? _saveTimer;
    private bool _dirty;

    public LibraryStore()
        : this(AppPaths.DataDirectory)
    {
    }

    public LibraryStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, "library.json");
        _data = Load(_filePath);
        PruneCustomArt();
    }

    /// <summary>Folder that holds library.json, covers and the backups.</summary>
    public string DataDirectory => Path.GetDirectoryName(_filePath) ?? AppPaths.DataDirectory;

    /// <summary>User-picked covers live outside the movable download cache.</summary>
    public string CustomCoverDirectory => Path.Combine(DataDirectory, "covers-custom");

    /// <summary>User-picked Big Picture banners, kept apart from the covers.</summary>
    public string CustomHeroDirectory => Path.Combine(DataDirectory, "heroes-custom");

    public IReadOnlyList<string> Folders => _data.Folders;

    public IReadOnlyList<ManualGameEntry> ManualGames => _data.ManualGames;

    public int HiddenCount => _data.Hidden.Count;

    /// <summary>Ids of every hidden game, in the order they were hidden.</summary>
    public IReadOnlyList<string> Hidden => _data.Hidden;

    /// <summary>Last used library layout: grid (true) or list (false).</summary>
    public bool GridView
    {
        get => _data.GridView;
        set
        {
            if (_data.GridView == value)
            {
                return;
            }

            _data.GridView = value;
            Save();
        }
    }

    /// <summary>UI sounds when Big Picture opens and closes; on by default.</summary>
    public bool BigPictureSounds
    {
        get => _data.BigPictureSounds;
        set
        {
            if (_data.BigPictureSounds == value)
            {
                return;
            }

            _data.BigPictureSounds = value;
            Save();
        }
    }

    /// <summary>Unix seconds of the last launch, used for "recent games".</summary>
    public long LastPlayed(string gameId)
    {
        return _data.LastPlayed.TryGetValue(gameId, out var seconds) ? seconds : 0;
    }

    /// <summary>Remembers that a game was started from the launcher.</summary>
    public void MarkPlayed(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return;
        }

        _data.LastPlayed[gameId] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Save();
    }

    public bool DownloadCovers
    {
        get => _data.DownloadCovers;
        set
        {
            if (_data.DownloadCovers == value)
            {
                return;
            }

            _data.DownloadCovers = value;
            Save();
        }
    }

    /// <summary>Show the achievement status toast when a game is launched.</summary>
    public bool AchievementScanNotice
    {
        get => _data.AchievementScanNotice;
        set
        {
            if (_data.AchievementScanNotice == value)
            {
                return;
            }

            _data.AchievementScanNotice = value;
            Save();
        }
    }

    /// <summary>Apply the universal launch optimisation to games started here.</summary>
    public bool OptimizeGames
    {
        get => _data.OptimizeGames;
        set
        {
            if (_data.OptimizeGames == value)
            {
                return;
            }

            _data.OptimizeGames = value;
            Save();
        }
    }

    /// <summary>CPU scheduling intent; unsupported modes fall back to Auto.</summary>
    public CpuOptimizationMode CpuMode
    {
        get => Enum.TryParse<CpuOptimizationMode>(_data.CpuMode, true, out var mode)
            ? mode
            : CpuOptimizationMode.Auto;
        set
        {
            var stored = value.ToString();
            if (string.Equals(_data.CpuMode, stored, StringComparison.Ordinal))
            {
                return;
            }

            _data.CpuMode = stored;
            Save();
        }
    }

    /// <summary>Priority class for the game process.</summary>
    public GameProcessPriority GamePriority
    {
        get => Enum.TryParse<GameProcessPriority>(_data.GamePriority, true, out var priority)
            ? priority
            : GameProcessPriority.AboveNormal;
        set
        {
            var stored = value.ToString();
            if (string.Equals(_data.GamePriority, stored, StringComparison.Ordinal))
            {
                return;
            }

            _data.GamePriority = stored;
            Save();
        }
    }

    /// <summary>Remove Windows power throttling from the game process.</summary>
    public bool DisableEcoQos
    {
        get => _data.DisableEcoQos;
        set
        {
            if (_data.DisableEcoQos == value)
            {
                return;
            }

            _data.DisableEcoQos = value;
            Save();
        }
    }

    /// <summary>Optional timer resolution request while a game runs.</summary>
    public GameTimerResolution TimerResolution
    {
        get => Enum.TryParse<GameTimerResolution>(_data.TimerResolution, true, out var value)
            ? value
            : GameTimerResolution.Off;
        set
        {
            var stored = value.ToString();
            if (string.Equals(_data.TimerResolution, stored, StringComparison.Ordinal))
            {
                return;
            }

            _data.TimerResolution = stored;
            Save();
        }
    }

    /// <summary>Lower the launcher priority while a game is running.</summary>
    public bool LauncherBackground
    {
        get => _data.LauncherBackground;
        set
        {
            if (_data.LauncherBackground == value)
            {
                return;
            }

            _data.LauncherBackground = value;
            Save();
        }
    }

    /// <summary>Extra command-line arguments for one game, or an empty string.</summary>
    public string GetLaunchArguments(string gameId)
    {
        return !string.IsNullOrWhiteSpace(gameId) &&
               _data.LaunchArguments.TryGetValue(gameId, out var arguments)
            ? arguments
            : string.Empty;
    }

    public void SetLaunchArguments(string gameId, string? arguments)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return;
        }

        var value = arguments?.Trim() ?? string.Empty;
        var current = GetLaunchArguments(gameId);

        if (string.Equals(current, value, StringComparison.Ordinal))
        {
            return;
        }

        if (value.Length == 0)
        {
            _data.LaunchArguments.Remove(gameId);
        }
        else
        {
            _data.LaunchArguments[gameId] = value;
        }

        Save();
    }

    /// <summary>Last successful automatic cleanup, in UTC.</summary>
    public DateTime? LastCleanupUtc
    {
        get => _data.LastCleanupUtc;
        set
        {
            if (_data.LastCleanupUtc == value)
            {
                return;
            }

            _data.LastCleanupUtc = value;
            Save();
        }
    }

    /// <summary>
    /// Open Big Picture automatically when a controller connects while the
    /// launcher window is active. Off by default.
    /// </summary>
    public bool BigPictureOnGamepad
    {
        get => _data.BigPictureOnGamepad;
        set
        {
            if (_data.BigPictureOnGamepad == value)
            {
                return;
            }

            _data.BigPictureOnGamepad = value;
            Save();
        }
    }

    /// <summary>
    /// Checks GitHub for a newer release on startup; on by default. A disabled
    /// check keeps the last known result but never contacts the network.
    /// </summary>
    public bool CheckForUpdates
    {
        get => _data.CheckForUpdates;
        set
        {
            if (_data.CheckForUpdates == value)
            {
                return;
            }

            _data.CheckForUpdates = value;
            Save();
        }
    }

    /// <summary>Unix seconds of the last successful release check.</summary>
    public long LastUpdateCheckUtc => _data.LastUpdateCheckUtc;

    public string LatestKnownVersion => _data.LatestKnownVersion ?? string.Empty;

    public string LatestKnownUrl => _data.LatestKnownUrl ?? string.Empty;

    /// <summary>Version the user hid from the sidebar; it stays hidden.</summary>
    public string DismissedUpdateVersion => _data.DismissedUpdateVersion ?? string.Empty;

    /// <summary>Saves one successful check, including "no newer release".</summary>
    public void RecordUpdateCheck(string version, string url, long checkedUtc)
    {
        _data.LatestKnownVersion = version;
        _data.LatestKnownUrl = url;
        _data.LastUpdateCheckUtc = checkedUtc;
        Save();
    }

    public void DismissUpdate(string version)
    {
        if (string.Equals(_data.DismissedUpdateVersion, version, StringComparison.Ordinal))
        {
            return;
        }

        _data.DismissedUpdateVersion = version;
        Save();
    }

    /// <summary>Beta: use SteamGridDB instead of Steam for the cover picker.</summary>
    public bool UseSteamGridDb
    {
        get => _data.UseSteamGridDb;
        set
        {
            if (_data.UseSteamGridDb == value)
            {
                return;
            }

            _data.UseSteamGridDb = value;
            Save();
        }
    }

    public string SteamGridDbApiKey
    {
        get => _data.SteamGridDbApiKey ?? string.Empty;
        set
        {
            var key = value?.Trim() ?? string.Empty;
            if (string.Equals(_data.SteamGridDbApiKey, key, StringComparison.Ordinal))
            {
                return;
            }

            _data.SteamGridDbApiKey = key;
            Save();
        }
    }

    /// <summary>Light theme is opt-in; dark stays the default.</summary>
    public bool IsLightTheme
    {
        get => string.Equals(_data.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        set
        {
            var theme = value ? "Light" : "Dark";
            if (string.Equals(_data.Theme, theme, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _data.Theme = theme;
            Save();
        }
    }

    /// <summary>
    /// Custom cover cache folder; <c>null</c> means the default
    /// %LocalAppData%\BagaGame\covers. An empty value resets the setting.
    /// </summary>
    public string? CoverCacheDirectory
    {
        get => string.IsNullOrWhiteSpace(_data.CacheDirectory) ? null : _data.CacheDirectory;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value)
                ? null
                : value.Trim();

            if (string.Equals(_data.CacheDirectory, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _data.CacheDirectory = normalized;
            Save();
        }
    }

    /// <summary>Interface language; <c>null</c> until the user picks one.</summary>
    public AppLanguage? Language
    {
        get => Enum.TryParse<AppLanguage>(_data.Language, ignoreCase: true, out var language)
            ? language
            : null;
        set
        {
            var stored = value?.ToString();

            if (string.Equals(_data.Language, stored, StringComparison.Ordinal))
            {
                return;
            }

            _data.Language = stored;
            Save();
        }
    }

    /// <summary>
    /// Canonical Steam genre remembered for a game (for example "Action"), if
    /// any. Older builds stored the Russian label; it is mapped back on read.
    /// </summary>
    public string? GetGenre(string gameId)
        => _data.Genres.TryGetValue(gameId, out var genre) && !string.IsNullOrWhiteSpace(genre)
            ? Loc.NormalizeStoredGenre(genre)
            : null;

    /// <summary>Seconds played, remembered across launches. 0 when unknown.</summary>
    public long GetPlaytime(string gameId)
        => _data.Playtime.TryGetValue(gameId, out var seconds) && seconds > 0 ? seconds : 0;

    public void SetPlaytime(string gameId, long seconds)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return;
        }

        var normalized = seconds < 0 ? 0 : seconds;
        if (_data.Playtime.TryGetValue(gameId, out var existing) && existing == normalized)
        {
            return;
        }

        if (normalized == 0)
        {
            _data.Playtime.Remove(gameId);
        }
        else
        {
            _data.Playtime[gameId] = normalized;
        }

        Save();
    }

    /// <summary>
    /// True once the launcher actually showed an achievement toast for this
    /// game. A local file with progress is not enough: the notification proves
    /// that the game writes achievements and the launcher can see them.
    /// </summary>
    public bool IsAchievementVerified(string gameId)
        => !string.IsNullOrWhiteSpace(gameId) &&
           _data.AchievementVerified.Contains(gameId, StringComparer.OrdinalIgnoreCase);

    public void MarkAchievementVerified(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId) || IsAchievementVerified(gameId))
        {
            return;
        }

        _data.AchievementVerified.Add(gameId);
        Save();
    }

    /// <summary>Stored unlock times for one game, keyed by API or display name.</summary>
    public IReadOnlyDictionary<string, long> GetAchievementUnlockTimes(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId) ||
            !_data.AchievementUnlockTimes.TryGetValue(gameId, out var times))
        {
            return EmptyUnlockTimes;
        }

        return times;
    }

    /// <summary>
    /// Remembers the first moment an achievement was seen unlocked. Existing
    /// entries are never overwritten, so a real Steam or emulator time wins.
    /// </summary>
    public bool RecordAchievementUnlocks(
        string gameId,
        IReadOnlyDictionary<string, DateTimeOffset> unlocks)
    {
        if (string.IsNullOrWhiteSpace(gameId) || unlocks.Count == 0)
        {
            return false;
        }

        if (!_data.AchievementUnlockTimes.TryGetValue(gameId, out var times))
        {
            times = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            _data.AchievementUnlockTimes[gameId] = times;
        }

        var changed = false;

        foreach (var pair in unlocks)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || times.ContainsKey(pair.Key))
            {
                continue;
            }

            times[pair.Key] = pair.Value.ToUnixTimeSeconds();
            changed = true;
        }

        if (changed)
        {
            Save();
        }

        return changed;
    }

    public void SetGenre(string gameId, string genre)
    {
        if (string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(genre))
        {
            return;
        }

        if (_data.Genres.TryGetValue(gameId, out var existing) &&
            string.Equals(existing, genre, StringComparison.Ordinal))
        {
            return;
        }

        _data.Genres[gameId] = genre;
        Save();
    }

    public bool IsHidden(string gameId)
        => _data.Hidden.Contains(gameId, StringComparer.OrdinalIgnoreCase);

    /// <summary>Human-readable title remembered when the game was hidden.</summary>
    public string? GetHiddenTitle(string gameId)
        => _data.HiddenTitles.TryGetValue(gameId, out var title) &&
           !string.IsNullOrWhiteSpace(title)
            ? title
            : null;

    /// <summary>Custom title set by the user, if any.</summary>
    public string? GetCustomTitle(string gameId)
        => _data.CustomTitles.TryGetValue(gameId, out var title) &&
           !string.IsNullOrWhiteSpace(title)
            ? title
            : null;

    public void Unhide(string gameId)
    {
        var removed = _data.Hidden.RemoveAll(
            item => string.Equals(item, gameId, StringComparison.OrdinalIgnoreCase));

        foreach (var key in _data.HiddenTitles.Keys
                     .Where(key => string.Equals(key, gameId, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            removed += _data.HiddenTitles.Remove(key) ? 1 : 0;
        }

        if (removed > 0)
        {
            Save();
        }
    }

    /// <summary>Adds (or refreshes) a manually added game.</summary>
    public void AddManualGame(ManualGameEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Id) ||
            string.IsNullOrWhiteSpace(entry.InstallPath) ||
            string.IsNullOrWhiteSpace(entry.ExecutablePath))
        {
            return;
        }

        var index = _data.ManualGames.FindIndex(
            item => string.Equals(item.Id, entry.Id, StringComparison.OrdinalIgnoreCase));

        if (index >= 0)
        {
            _data.ManualGames[index] = entry;
        }
        else
        {
            _data.ManualGames.Add(entry);
        }

        Unhide(entry.Id);
        Save();
    }

    /// <summary>
    /// Rewrites an existing manual entry (for example when its title and
    /// install folder were repaired) without unhiding it.
    /// </summary>
    public void UpdateManualGame(ManualGameEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Id) ||
            string.IsNullOrWhiteSpace(entry.InstallPath) ||
            string.IsNullOrWhiteSpace(entry.ExecutablePath))
        {
            return;
        }

        var index = _data.ManualGames.FindIndex(
            item => string.Equals(item.Id, entry.Id, StringComparison.OrdinalIgnoreCase));

        if (index < 0)
        {
            AddManualGame(entry);
            return;
        }

        _data.ManualGames[index] = entry;
        Save();
    }

    /// <summary>Removes a manually added game from the persisted list.</summary>
    public void RemoveManualGame(string gameId)
    {
        if (_data.ManualGames.RemoveAll(
                item => string.Equals(item.Id, gameId, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            Save();
        }
    }

    /// <summary>Absolute path of the user's cover for a game, if it still exists.</summary>
    public string? GetCustomCoverPath(string gameId)
    {
        if (!_data.CustomCovers.TryGetValue(gameId, out var fileName) ||
            string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        try
        {
            var path = Path.Combine(CustomCoverDirectory, fileName);
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Stores an already normalized poster JPEG and remembers it for the game.
    /// An older file for the same game is removed, so one game never keeps a
    /// pile of covers. Returns the path so the caller can update the card.
    /// </summary>
    public string? SaveCustomCover(string gameId, byte[] jpeg)
    {
        if (string.IsNullOrWhiteSpace(gameId) || jpeg.Length < 512)
        {
            return null;
        }

        var tempPath = string.Empty;

        try
        {
            Directory.CreateDirectory(CustomCoverDirectory);

            var fileName = CustomCoverFileName(gameId);
            var path = Path.Combine(CustomCoverDirectory, fileName);
            tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

            File.WriteAllBytes(tempPath, jpeg);

            if (File.Exists(path))
            {
                File.Replace(tempPath, path, null);
            }
            else
            {
                File.Move(tempPath, path);
            }

            // Only after the new file is in place: a failed write must not
            // destroy the cover the user already had.
            if (_data.CustomCovers.TryGetValue(gameId, out var previousName) &&
                !string.Equals(previousName, fileName, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteCustomCover(previousName);
            }

            _data.CustomCovers[gameId] = fileName;
            Save();
            return path;
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or System.Security.SecurityException)
        {
            Trace.TraceError($"BagaGame: could not save custom cover: {ex.Message}");
            return null;
        }
        finally
        {
            try
            {
                if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best effort; the temporary file has a unique name.
            }
        }
    }

    /// <summary>Drops the user's cover and lets the downloaded cover return.</summary>
    public void RemoveCustomCover(string gameId)
    {
        if (!_data.CustomCovers.TryGetValue(gameId, out var fileName))
        {
            return;
        }

        _data.CustomCovers.Remove(gameId);
        TryDeleteCustomCover(fileName);
        Save();
    }

    private void TryDeleteCustomCover(string fileName)
    {
        try
        {
            var path = Path.Combine(CustomCoverDirectory, fileName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A leftover image is harmless.
        }
    }

    private static string CustomCoverFileName(string gameId)
    {
        using var sha = SHA1.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(gameId));
        return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant() + ".jpg";
    }

    /// <summary>Absolute path of the user's Big Picture banner, if it still exists.</summary>
    public string? GetCustomHeroPath(string gameId)
    {
        if (!_data.CustomHeroes.TryGetValue(gameId, out var fileName) ||
            string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        try
        {
            var path = Path.Combine(CustomHeroDirectory, fileName);
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Stores a normalized wide banner JPEG for the Big Picture hero. An older
    /// banner for the same game is removed before the new file is written.
    /// </summary>
    public string? SaveCustomHero(string gameId, byte[] jpeg)
    {
        if (string.IsNullOrWhiteSpace(gameId) || jpeg.Length < 512)
        {
            return null;
        }

        var tempPath = string.Empty;

        try
        {
            Directory.CreateDirectory(CustomHeroDirectory);

            var fileName = CustomCoverFileName(gameId);
            var path = Path.Combine(CustomHeroDirectory, fileName);
            tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

            File.WriteAllBytes(tempPath, jpeg);

            if (File.Exists(path))
            {
                File.Replace(tempPath, path, null);
            }
            else
            {
                File.Move(tempPath, path);
            }

            // Only after the new banner is in place: a failed write must not
            // destroy the banner the user already had.
            if (_data.CustomHeroes.TryGetValue(gameId, out var previousName) &&
                !string.Equals(previousName, fileName, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteCustomHero(previousName);
            }

            _data.CustomHeroes[gameId] = fileName;
            Save();
            return path;
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or System.Security.SecurityException)
        {
            Trace.TraceError($"BagaGame: could not save custom hero: {ex.Message}");
            return null;
        }
        finally
        {
            try
            {
                if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best effort; the temporary file has a unique name.
            }
        }
    }

    /// <summary>Drops the user's banner and lets the downloaded hero return.</summary>
    public void RemoveCustomHero(string gameId)
    {
        if (!_data.CustomHeroes.TryGetValue(gameId, out var fileName))
        {
            return;
        }

        _data.CustomHeroes.Remove(gameId);
        TryDeleteCustomHero(fileName);
        Save();
    }

    private void TryDeleteCustomHero(string fileName)
    {
        try
        {
            var path = Path.Combine(CustomHeroDirectory, fileName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A leftover image is harmless.
        }
    }

    /// <summary>
    /// Keeps exactly the files referenced by <c>library.json</c>: stale covers
    /// and banners from older runs, changed paths or interrupted writes are
    /// deleted. A game therefore keeps one main file and one selected file.
    /// </summary>
    public void PruneCustomArt()
    {
        var changed = PruneCustomImages(_data.CustomCovers, CustomCoverDirectory);
        changed |= PruneCustomImages(_data.CustomHeroes, CustomHeroDirectory);

        if (changed)
        {
            Save();
        }
    }

    private static bool PruneCustomImages(
        Dictionary<string, string> entries,
        string directory)
    {
        var changed = false;
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in entries.ToList())
        {
            if (string.IsNullOrWhiteSpace(pair.Value) ||
                !File.Exists(Path.Combine(directory, pair.Value)))
            {
                entries.Remove(pair.Key);
                changed = true;
                continue;
            }

            referenced.Add(pair.Value);
        }

        try
        {
            if (!Directory.Exists(directory))
            {
                return changed;
            }

            foreach (var path in Directory.GetFiles(directory))
            {
                if (referenced.Contains(Path.GetFileName(path)))
                {
                    continue;
                }

                try
                {
                    File.Delete(path);
                    changed = true;
                }
                catch
                {
                    // A locked leftover is retried on the next start.
                }
            }
        }
        catch
        {
            // A missing or unavailable folder is not an error.
        }

        return changed;
    }

    /// <summary>Applies saved renames and drops games the user deleted.</summary>
    public List<Game> Apply(IEnumerable<Game> games)
    {
        var incoming = games.ToList();
        var result = new List<Game>();

        // A hidden "manual:" id only makes sense while its entry exists; the
        // entry is removed together with the game, so such leftovers would
        // inflate "Скрыто игр" forever.
        var pruned = _data.Hidden.RemoveAll(
            id => id.StartsWith("manual:", StringComparison.OrdinalIgnoreCase) &&
                  !incoming.Any(game => string.Equals(game.Id, id, StringComparison.OrdinalIgnoreCase)));

        // Builds before 1.1.0 hid every deleted game to keep the scanner from
        // bringing it back. A full uninstall removes the folder, so such a
        // leftover is dead weight in the "hidden" list and is dropped once its
        // folder is gone. Games on a disconnected drive keep their entry.
        var deletedFolders = _data.Hidden.RemoveAll(id =>
        {
            if (!id.StartsWith("folder:", StringComparison.OrdinalIgnoreCase) ||
                incoming.Any(game => string.Equals(game.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            try
            {
                var path = id.Substring("folder:".Length);
                var root = Path.GetPathRoot(path);

                // Only local drive letters: a missing network share or an
                // unplugged drive must not erase the hidden state.
                return root is { Length: >= 2 } &&
                       char.IsLetter(root[0]) &&
                       root[1] == ':' &&
                       Directory.Exists(root) &&
                       !Directory.Exists(path);
            }
            catch
            {
                return false;
            }
        });

        if (pruned + deletedFolders > 0)
        {
            Save();
        }

        var staleTitles = 0;

        foreach (var key in _data.HiddenTitles.Keys
                     .Where(key => !_data.Hidden.Contains(key, StringComparer.OrdinalIgnoreCase))
                     .ToList())
        {
            staleTitles += _data.HiddenTitles.Remove(key) ? 1 : 0;
        }

        if (staleTitles > 0)
        {
            Save();
        }

        var hiddenTitlesChanged = false;

        foreach (var game in incoming)
        {
            // Apply the rename before the hidden check, so the list of hidden
            // games shows the name the user actually gave the card.
            if (_data.CustomTitles.TryGetValue(game.Id, out var title) &&
                !string.IsNullOrWhiteSpace(title))
            {
                game.Title = title;
            }

            game.IsFavorite = _data.Favorites.Contains(
                game.Id,
                StringComparer.OrdinalIgnoreCase);

            if (_data.Hidden.Contains(game.Id, StringComparer.OrdinalIgnoreCase))
            {
                // Remember the title of games hidden by older builds, which
                // did not store one, so Settings can list them by name.
                if (!_data.HiddenTitles.TryGetValue(game.Id, out var hiddenTitle) ||
                    !string.Equals(hiddenTitle, game.Title, StringComparison.Ordinal))
                {
                    _data.HiddenTitles[game.Id] = game.Title;
                    hiddenTitlesChanged = true;
                }

                continue;
            }

            result.Add(game);
        }

        if (hiddenTitlesChanged)
        {
            Save();
        }

        return result;
    }

    public void Rename(string gameId, string title)
    {
        _data.CustomTitles[gameId] = title;
        Save();
    }

    /// <summary>
    /// Adds or removes a favourite. Ids are compared case-insensitively so a
    /// rescan of the same Steam entry cannot create a duplicate.
    /// </summary>
    public void SetFavorite(string gameId, bool favorite)
    {
        var exists = _data.Favorites.Contains(gameId, StringComparer.OrdinalIgnoreCase);

        if (favorite == exists)
        {
            return;
        }

        if (favorite)
        {
            _data.Favorites.Add(gameId);
        }
        else
        {
            _data.Favorites.RemoveAll(
                id => string.Equals(id, gameId, StringComparison.OrdinalIgnoreCase));
        }

        Save();
    }

    public void Hide(string gameId, string? title = null)
    {
        var changed = false;

        if (!_data.Hidden.Contains(gameId, StringComparer.OrdinalIgnoreCase))
        {
            _data.Hidden.Add(gameId);
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            if (!_data.HiddenTitles.TryGetValue(gameId, out var stored) ||
                !string.Equals(stored, title, StringComparison.Ordinal))
            {
                _data.HiddenTitles[gameId] = title;
                changed = true;
            }
        }

        // Hidden manual entries stay in ManualGames: "Hide" only removes the
        // card, while "Delete" calls RemoveManualGame explicitly. Otherwise a
        // hidden manual game could never be restored.

        if (changed)
        {
            Save();
        }
    }

    public void RestoreHidden()
    {
        if (_data.Hidden.Count == 0)
        {
            return;
        }

        _data.Hidden.Clear();
        _data.HiddenTitles.Clear();
        Save();
    }

    /// <summary>
    /// Drops the remembered rename and genre of one game, so the next scan
    /// rebuilds the card from scratch ("Скрыть и удалить").
    /// </summary>
    public void ForgetGame(string gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return;
        }

        var changed = false;

        foreach (var key in _data.CustomTitles.Keys
                     .Where(key => string.Equals(key, gameId, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            changed |= _data.CustomTitles.Remove(key);
        }

        foreach (var key in _data.Genres.Keys
                     .Where(key => string.Equals(key, gameId, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            changed |= _data.Genres.Remove(key);
        }

        foreach (var key in _data.Playtime.Keys
                     .Where(key => string.Equals(key, gameId, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            changed |= _data.Playtime.Remove(key);
        }

        if (_data.CustomCovers.TryGetValue(gameId, out var coverName))
        {
            _data.CustomCovers.Remove(gameId);
            TryDeleteCustomCover(coverName);
            changed = true;
        }

        if (_data.CustomHeroes.TryGetValue(gameId, out var heroName))
        {
            _data.CustomHeroes.Remove(gameId);
            TryDeleteCustomHero(heroName);
            changed = true;
        }

        foreach (var key in _data.AchievementUnlockTimes.Keys
                     .Where(key => string.Equals(key, gameId, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            changed |= _data.AchievementUnlockTimes.Remove(key);
        }

        if (changed)
        {
            Save();
        }
    }

    public void AddFolder(string path)
    {
        var normalized = NormalizeFolder(path);
        if (normalized is null)
        {
            return;
        }

        if (_data.Folders.Any(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _data.Folders.Add(normalized);
        Save();
    }

    public void RemoveFolder(string path)
    {
        var index = _data.Folders.FindIndex(
            item => string.Equals(item, path, StringComparison.OrdinalIgnoreCase));

        if (index < 0)
        {
            return;
        }

        _data.Folders.RemoveAt(index);
        Save();
    }

    private static string? NormalizeFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(path.Trim());
            return Directory.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    private static LibraryData Load(string path)
        => TryLoad(path) ?? TryLoad(path + ".bak") ?? new LibraryData();

    private static LibraryData? TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize<LibraryData>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or JsonException)
        {
            // A broken settings file must never block the app. The previous
            // successful save is available in library.json.bak.
            Trace.TraceWarning($"BagaGame: could not load settings from '{path}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Marks the store dirty and writes it once the user stops changing things.
    /// Several settings changes arrive in a burst (theme, layout, several
    /// toggles); writing on every setter hammered the disk with the full JSON.
    /// </summary>
    private void Save()
    {
        lock (_saveGate)
        {
            _dirty = true;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            // No WPF dispatcher (tools/tests): persist immediately.
            Flush();
            return;
        }

        if (_saveTimer == null)
        {
            _saveTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromSeconds(1.5),
            };
            _saveTimer.Tick += (_, _) => Flush();
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Writes any pending change now (called before the app exits).</summary>
    public void Flush()
    {
        _saveTimer?.Stop();

        lock (_saveGate)
        {
            if (!_dirty)
            {
                return;
            }

            _dirty = false;
        }

        if (!WriteNow())
        {
            // Keep it dirty so the next Save/Flush retries instead of dropping
            // the change after a transient IO error.
            lock (_saveGate)
            {
                _dirty = true;
            }
        }
    }

    private bool WriteNow()
    {
        // A unique name per save: two windows (or a crash during a save) can
        // never write into the same temporary file.
        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            var json = JsonSerializer.Serialize(_data, SaveJson);
            File.WriteAllText(tempPath, json);

            if (File.Exists(_filePath))
            {
                // Atomic replace that keeps the last valid version around.
                File.Replace(tempPath, _filePath, _filePath + ".bak");
            }
            else
            {
                File.Move(tempPath, _filePath);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or System.Security.SecurityException)
        {
            // Keep the current session alive, but leave a trace instead of
            // silently pretending that the settings were persisted.
            Trace.TraceError($"BagaGame: could not save settings to '{_filePath}': {ex}");
            return false;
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
                // A leftover uniquely named temp file cannot corrupt the store.
            }
        }
    }

    private sealed class LibraryData
    {
        public List<string> Hidden { get; set; } = new();

        /// <summary>Titles of hidden games, so Settings can list them by name.</summary>
        public Dictionary<string, string> HiddenTitles { get; set; } = new();

        /// <summary>Game id to file name in <c>covers-custom</c>.</summary>
        public Dictionary<string, string> CustomCovers { get; set; } = new();

        /// <summary>Game id to file name in <c>heroes-custom</c>.</summary>
        public Dictionary<string, string> CustomHeroes { get; set; } = new();

        public Dictionary<string, string> CustomTitles { get; set; } = new();

        /// <summary>Optional extra command-line arguments per game.</summary>
        public Dictionary<string, string> LaunchArguments { get; set; } = new();

        public List<string> Folders { get; set; } = new();

        public List<ManualGameEntry> ManualGames { get; set; } = new();

        public Dictionary<string, string> Genres { get; set; } = new();

        public Dictionary<string, long> Playtime { get; set; } = new();

        public Dictionary<string, long> LastPlayed { get; set; } = new();

        /// <summary>Ids of games that produced a real achievement toast.</summary>
        public List<string> AchievementVerified { get; set; } = new();

        /// <summary>Game id to achievement key and Unix seconds of the unlock.</summary>
        public Dictionary<string, Dictionary<string, long>> AchievementUnlockTimes { get; set; } =
            new();

        /// <summary>Ids of games the user marked with a star.</summary>
        public List<string> Favorites { get; set; } = new();

        public bool BigPictureSounds { get; set; } = true;

        public bool BigPictureOnGamepad { get; set; }

        public bool CheckForUpdates { get; set; } = true;

        public long LastUpdateCheckUtc { get; set; }

        public string? LatestKnownVersion { get; set; }

        public string? LatestKnownUrl { get; set; }

        public string? DismissedUpdateVersion { get; set; }

        public bool DownloadCovers { get; set; } = true;

        /// <summary>Show the achievement status toast when a game is launched.</summary>
        public bool AchievementScanNotice { get; set; } = true;

        public bool OptimizeGames { get; set; }

        public string CpuMode { get; set; } = "Auto";

        public string GamePriority { get; set; } = "Normal";

        public bool DisableEcoQos { get; set; }

        public bool LauncherBackground { get; set; }

        public string TimerResolution { get; set; } = "Off";

        public DateTime? LastCleanupUtc { get; set; }

        public bool UseSteamGridDb { get; set; }

        public string? SteamGridDbApiKey { get; set; }

        public string Theme { get; set; } = "Dark";

        public string? Language { get; set; }

        public string? CacheDirectory { get; set; }

        public bool GridView { get; set; } = true;
    }
}
