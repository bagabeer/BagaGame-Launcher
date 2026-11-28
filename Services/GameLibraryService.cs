using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using BagaGame.Compat;
using BagaGame.Models;
using Microsoft.Win32;

namespace BagaGame.Services;

public sealed record ScanOutcome(
    IReadOnlyList<Game> Games,
    IReadOnlyDictionary<string, int> SourceCounts);

/// <summary>
/// Finds locally installed games (Steam, Epic Games, GOG Galaxy and
/// user-selected folders) and downloads poster art from the Steam CDN.
/// </summary>
public sealed partial class GameLibraryService : IDisposable
{
    // One options instance keeps the serializer's type metadata cached across
    // the (frequent) metadata and store-id saves.
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    public const string SteamSource = "Steam";
    public const string EpicSource = "Epic Games";
    public const string GogSource = "GOG Galaxy";
    // Stable source ids: they are stored in ScanOutcome counts and must not
    // change with the interface language. Loc.SourceName() translates them.
    public const string FolderSource = "Folder";
    public const string ManualSource = "Manual";

    private static readonly string[] CoverUrls =
    {
        "https://cdn.cloudflare.steamstatic.com/steam/apps/{0}/library_600x900.jpg",
        "https://cdn.cloudflare.steamstatic.com/steam/apps/{0}/library_600x900_2x.jpg",
        "https://cdn.cloudflare.steamstatic.com/steam/apps/{0}/header.jpg",
    };

    // Posters are decorative: a broken or hostile response must not fill the
    // disk or exhaust memory. Steam's largest capsules stay well below these.
    private const long MaxCoverBytes = 12L * 1024 * 1024;
    private const int MaxCoverDimension = 8000;
    private const long MaxCoverPixels = 40_000_000L;

    // Image URLs come from a Steam API response, so only the Steam CDN may be
    // contacted even if the answer is tampered with.
    private static readonly HashSet<string> AllowedImageHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "shared.akamai.steamstatic.com",
        "cdn.akamai.steamstatic.com",
        "cdn.cloudflare.steamstatic.com",
        "shared.cloudflare.steamstatic.com",
        "store.steampowered.com",
        "steamcdn-a.akamaihd.net",
        "cdn2.steamgriddb.com",
        "cdn3.steamgriddb.com",
        "www.steamgriddb.com",
    };

    private static bool IsAllowedImageUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
           uri.Scheme == Uri.UriSchemeHttps &&
           AllowedImageHosts.Contains(uri.Host);

    // Steam tools/runtimes that are not games.
    private static readonly HashSet<int> NonGameSteamApps = new()
    {
        228980,  // Steamworks Common Redistributables
        1070560, // Steam Linux Runtime
        1391110, // Steam Linux Runtime - Soldier
        1493710, // Proton Experimental
        1628350, // Steam Linux Runtime - Sniper
        1887720, // Proton 7.0
        2348590, // Proton 8.0
        2805730, // Proton 9.0
    };

    private static readonly string[] NonGameSteamNames =
    {
        "Steamworks Common",
        "Steam Linux Runtime",
        "SteamVR",
        "Proton",
        "tModLoader",
        "Porthole",
    };

    // Exact names only: a substring rule used to hide real games such as
    // CrashBandicoot.exe or UpdateMe.exe. Prefixes are reserved for files that
    // always carry a version suffix (unins000.exe, vcredist_x64.exe).
    private static readonly HashSet<string> IgnoredExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "uninstall", "uninst", "setup", "install", "installer",
        "dxsetup", "dxwebsetup", "oalinst", "physx",
        "crashreportclient", "crashpad_handler",
        "unitycrashhandler32", "unitycrashhandler64",
        "update", "updater", "repair", "cleanup", "editor", "devtools",
        "activation", "activate", "register", "benchmark",
    };

    private static readonly string[] IgnoredExecutablePrefixes =
    {
        "unins", "uninstall", "vcredist", "dxsetup", "dxwebsetup",
        "ue4prereqsetup", "ue5prereqsetup", "dotnetfx", "ndp", "physx",
        "crashreport", "unitycrashhandler", "crashpad",
    };

    // Technical folders are skipped when looking for a human-readable game
    // name: "...\ph\work\bin\x64" -> "...\Dying Light 2 Stay Human".
    private static readonly HashSet<string> TechnicalFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "x64", "x86", "win64", "win32", "win", "bin", "binaries", "binary",
        "build", "builds", "release", "retail", "debug", "client", "app", "apps",
        "data", "engine", "ph", "work", "live", "shootergame", "content", "system",
        "support", "tools", "devtools", "redist", "_commonredist", "core", "modules",
        "platform", "launcher", "runtime", "packages", "shipping", "shippinggame",
        "ue4", "ue5", "gameplay", "source", "assets", "startup", "loader",
        "bootstrap", "amd64", "game",
    };

    // Climbing stops here: these folders contain many games, not one game.
    private static readonly HashSet<string> LibraryRootNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "games", "игры", "steam", "steamapps", "common", "epic games", "gog games",
        "gog galaxy", "riot games", "program files", "program files (x86)",
        "xboxgames", "ea games", "origin games", "ubisoft", "battle.net",
    };

    private static readonly HashSet<string> SkippedSearchFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "_commonredist", "redist", "redistributables", "directx", "vcredist",
        "support", "docs", "documentation", "devtools", "tools", "editor",
        "soundtrack", "mods", "sdk", "installers", "install",
    };

    // Folders that look like a game (they have an exe at the top level) but are
    // utilities, not games. Matched by folder name.
    private static readonly HashSet<string> NonGameFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "lossless scaling", "pico connect", "porthole", "tmodloader",
        "opentrack", "special k", "rtss", "msi afterburner",
    };

    private static readonly HashSet<string> GenericProductNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "game", "games", "client", "launcher", "application", "app", "unity",
        "unreal engine", "steam", "product name", "program",
    };

    private static readonly string[] UnusableProductFragments =
    {
        "redistributable", "directx", "visual c++", "dotnet", ".net runtime",
        "runtime", "framework", "installer", "setup", "uninstall", "updater",
        "crash", "report", "helper", "service", "driver", "editor", "engine",
        "benchmark", "sdk", "devtools",
    };

    // "Dying Light 2 Stay Human: Reloaded Edition" -> "Dying Light 2 Stay Human".
    private static readonly Regex EditionSuffixRegex = new(
        @"\s*[:\-–—]?\s*(?:(?:digital\s+deluxe|deluxe|ultimate|gold|definitive|complete|enhanced|standard|premium|special|collector'?s|anniversary|reloaded|limited|day\s+one)\s+edition|game\s+of\s+the\s+year(?:\s+edition)?|goty(?:\s+edition)?|director'?s\s+cut)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VersionSuffixRegex = new(
        @"\s+v\d+(?:\.\d+)+\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RepackTagRegex = new(
        @"[\[\(]\s*[^\[\]\(\)]*(?:repack|fitgirl|dodi|elamigos|xatab|rg\s+mechanics|portable|лицензия|торрент)[^\[\]\(\)]*[\]\)]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _storeSearchGate = new(3);
    private readonly SemaphoreSlim _genreGate = new(3);
    private readonly SemaphoreSlim _coverGate = new(6);
    private readonly Dictionary<string, int> _storeIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _storeSearchMisses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GameMetadata> _metadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _storeIdsLock = new();
    private readonly object _metadataLock = new();
    private string _coverCacheDirectory = DefaultCoverCacheDirectory;
    private bool _storeIdsLoaded;
    private bool _metadataLoaded;

    public GameLibraryService()
        : this(null)
    {
    }

    public GameLibraryService(string? cacheDirectory)
    {
        _coverCacheDirectory = NormalizeCacheDirectory(cacheDirectory);
        CoverDecodeWidth = ChooseCoverDecodeWidth();

        // A removed drive or a read-only folder must not stop the launcher:
        // fall back to the default cache location.
        if (!TryEnsureDirectory(_coverCacheDirectory))
        {
            _coverCacheDirectory = DefaultCoverCacheDirectory;
            TryEnsureDirectory(_coverCacheDirectory);
        }

        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        // Take the version from the assembly so a release bump cannot leave the
        // User-Agent pointing at an old build.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"BagaGame/{AppInfo.VersionNumber}");
    }

    private static bool TryEnsureDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// <c>BagaGameData\covers</c> next to the executable (portable mode) or the
    /// per-user folder when the launcher cannot write there.
    /// </summary>
    public static string DefaultCoverCacheDirectory { get; } = AppPaths.DefaultCoverCacheDirectory;

    public string CoverCacheDirectory => _coverCacheDirectory;

    /// <summary>Steam AppID already resolved for this game, or 0 when unknown.</summary>
    public int GetCachedSteamAppId(Game game)
    {
        if (game.AppId > 0)
        {
            return game.AppId;
        }

        EnsureStoreIdsLoaded();

        lock (_storeIdsLock)
        {
            return _storeIds.TryGetValue(game.Id, out var appId) ? appId : 0;
        }
    }

    /// <summary>
    /// Switches the cover cache to another folder (for example a drive with more
    /// free space), copying the existing posters so nothing is re-downloaded.
    /// Returns <c>false</c> when the folder cannot be created.</summary>
    public bool TrySetCacheDirectory(string? directory)
    {
        var target = NormalizeCacheDirectory(directory);

        if (string.Equals(target, _coverCacheDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            Directory.CreateDirectory(target);
        }
        catch
        {
            return false;
        }

        MigrateCache(_coverCacheDirectory, target);
        _coverCacheDirectory = target;

        // The store lookup cache moved with the posters.
        lock (_storeIdsLock)
        {
            _storeIds.Clear();
            _storeSearchMisses.Clear();
            _storeIdsLoaded = false;
        }

        return true;
    }

    private static string NormalizeCacheDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return DefaultCoverCacheDirectory;
        }

        try
        {
            return Path.GetFullPath(directory.Trim());
        }
        catch
        {
            return DefaultCoverCacheDirectory;
        }
    }

    private static void MigrateCache(string source, string target)
    {
        try
        {
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(source))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(source))
            {
                var name = Path.GetFileName(file);
                if (!name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var destination = Path.Combine(target, name);
                if (File.Exists(destination))
                {
                    continue;
                }

                try
                {
                    File.Copy(file, destination);
                }
                catch
                {
                    // A locked file is re-downloaded on demand.
                }
            }
        }
        catch
        {
            // Migration is best effort; the cache simply starts empty.
        }
    }

    public void Dispose()
    {
        _storeSearchGate.Dispose();
        _genreGate.Dispose();
        _coverGate.Dispose();
        _http.Dispose();
    }

    /// <summary>
    /// GET with a couple of retries for flaky connections (timeouts, dropped
    /// requests, 429 and 5xx). Without this a single hiccup on someone else's
    /// machine would leave a card without its poster until the next scan.
    /// Returns <c>null</c> when every attempt failed; the caller treats that as
    /// "no data" and the library stays usable.
    /// </summary>
    private async Task<HttpResponseMessage?> GetWithRetryAsync(
        string url,
        CancellationToken cancellationToken,
        int attempts = 3,
        string? bearerToken = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                HttpResponseMessage response;

                if (string.IsNullOrWhiteSpace(bearerToken))
                {
                    response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                    response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                }

                if (attempt < attempts && IsTransientStatus(response.StatusCode))
                {
                    response.Dispose();
                    await Task.Delay(
                            TimeSpan.FromMilliseconds(250 * attempt),
                            cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                return response;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // HttpClient timeout rather than the user closing the window.
                if (attempt >= attempts)
                {
                    return null;
                }
            }
            catch (HttpRequestException)
            {
                if (attempt >= attempts)
                {
                    return null;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static bool IsTransientStatus(System.Net.HttpStatusCode status)
        => status == System.Net.HttpStatusCode.RequestTimeout ||
           status == (System.Net.HttpStatusCode)429 ||
           (int)status >= 500;

    /// <summary>
    /// Downloads a poster while limiting how many images are fetched at once,
    /// so a library with hundreds of games does not hammer the Steam CDN.
    /// </summary>
    private async Task<byte[]?> DownloadImageAsync(
        string url,
        CancellationToken cancellationToken)
    {
        await _coverGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            using var response = await GetWithRetryAsync(url, cancellationToken)
                .ConfigureAwait(false);

            if (response is null || !response.IsSuccessStatusCode)
            {
                return null;
            }

            var declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength.HasValue && declaredLength.Value > MaxCoverBytes)
            {
                return null;
            }

            var bytes = await response.Content
                .ReadAsByteArrayAsync()
                .ConfigureAwait(false);

            return bytes.Length >= 512 && bytes.Length <= MaxCoverBytes ? bytes : null;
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
            _coverGate.Release();
        }
    }

    /// <summary>Scans every known source. Never throws because of one broken store.</summary>



    // ---------------------------------------------------------------------
    // Steam
    // ---------------------------------------------------------------------




    // ---------------------------------------------------------------------
    // Epic Games
    // ---------------------------------------------------------------------




    // ---------------------------------------------------------------------
    // GOG Galaxy
    // ---------------------------------------------------------------------


    // ---------------------------------------------------------------------
    // User folders
    // ---------------------------------------------------------------------

    private enum FolderKind
    {
        /// <summary>The folder is one game (executable inside it).</summary>
        Game,

        /// <summary>The launcher lives in a subfolder: several games may hide here.</summary>
        Container,

        /// <summary>Nothing executable found.</summary>
        None,
    }

    private sealed record FolderProbe(
        FolderKind Kind,
        Game? Game,
        string? DeepExecutable,
        string? DeepTitle);

    // How many nested wrapper folders are unwrapped while looking for games
    // ("Games\Pack\Game1", "Games\Pack\Game2" ...).
    private const int MaxFolderDepth = 4;


    /// <summary>
    /// Walks a library folder. A folder becomes a game when its launcher lives
    /// in it; when the launcher sits deeper ("...\DL2\Dying Light 2\ph\work\
    /// bin\x64\..."), the wrapper is treated as a container and its children
    /// are examined, so one wrapper can hide several games.
    /// </summary>

    /// <summary>
    /// Decides how a folder should be treated: a single game, a container that
    /// needs another level of looking, or nothing at all. Only an executable
    /// directly in the folder makes it a game here; an executable one level
    /// down may belong to a child folder that is a game of its own.
    /// </summary>



    /// <summary>True when <paramref name="candidate"/> is a real subfolder of <paramref name="parent"/>.</summary>

    /// <summary>
    /// Guards the deep probe for a folder inside a user library: engine
    /// internals and nested stores are not games.
    /// </summary>

    /// <summary>
    /// The resolved install root must stay inside the scanned folder; anything
    /// above it would merge neighbouring games into one card.
    /// </summary>

    /// <summary>
    /// Finds a game executable. Folder scans look at the folder and one level
    /// of subfolders first, then fall back to a deeper probe (see
    /// <see cref="ScanFolders"/>), while adding a game by hand may look six
    /// levels down — many games keep the launcher in "bin\x64".
    /// </summary>





    /// <summary>
    /// Removes edition/version suffixes and repack tags from a title, so
    /// "Dying Light 2 Stay Human Reloaded Edition" becomes a clean name that
    /// the Steam Store can find.
    /// </summary>

    /// <summary>
    /// Turns the folder of an executable into the game root:
    /// "...\ph\work\bin\x64" -> "...\Dying Light 2 Stay Human Reloaded Edition".
    /// </summary>


    /// <summary>
    /// Unreal Engine games keep their executables in
    /// "&lt;Project&gt;\Binaries\Win64", where "&lt;Project&gt;" is part of the
    /// engine layout rather than the install root. It is skipped, so Days Gone
    /// resolves to "...\Days Gone" and not to "...\Days Gone\BendGame".
    /// </summary>


    /// <summary>
    /// A good title comes from the executable metadata (Dying Light 2's exe
    /// reports "Dying Light 2 Stay Human"); the folder name is the fallback.
    /// </summary>




    // ---------------------------------------------------------------------
    // Games added by hand
    // ---------------------------------------------------------------------

    /// <summary>
    /// Builds a library entry from a folder or an .exe the user picked.
    /// Technical folders and executable metadata are used to show a readable
    /// title ("...\bin\x64\DyingLightGame.exe" -> "Dying Light 2 Stay Human").
    /// Returns <c>null</c> when the path is unusable or the folder has no
    /// executable that looks like a game.
    /// </summary>

    // ---------------------------------------------------------------------
    // Launch helper
    // ---------------------------------------------------------------------

    /// <summary>
    /// Returns the executable BagaGame expects to see running after starting
    /// the game. Folder and manual entries already carry it; Steam, Epic and
    /// GOG entries may not, so the install folder is probed (up to six levels,
    /// the same lookup "Добавить игру" uses). Used only to watch playtime.
    /// </summary>
    public string? ResolveLaunchExecutable(Game game)
    {
        if (!string.IsNullOrWhiteSpace(game.ExecutablePath) &&
            File.Exists(game.ExecutablePath))
        {
            return game.ExecutablePath;
        }

        if (!string.IsNullOrWhiteSpace(game.InstallPath) &&
            Directory.Exists(game.InstallPath))
        {
            try
            {
                return FindBestExecutable(game.InstallPath, 6);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------------
    // Covers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Returns a portrait cover for any library entry. Steam games use their
    /// AppID, folder games first look for artwork next to the executable and
    /// then fall back to a Steam Store search by title. Epic and GOG titles use
    /// the same title lookup. Returns <c>null</c> when nothing matches.
    /// </summary>

    /// <summary>Downloads the full-size image behind a picker preview.</summary>

    /// <summary>
    /// Cover source for the picker. SteamGridDB has community artwork for games
    /// that are absent from the Steam store. Only the best matching game is
    /// used, and every 2:3 grid from up to three pages is offered.
    /// </summary>

    /// <summary>
    /// Wide banner variants for the Big Picture hero. Mirrors the cover search:
    /// autocomplete picks the closest game, then every usable hero is offered.
    /// </summary>

    /// <summary>
    /// Forgets the downloaded hero so the next Big Picture visit picks the
    /// current store artwork after the user removed a custom banner.
    /// </summary>

    /// <summary>
    /// Returns the game's primary Steam genre as a canonical English name
    /// ("Action", "RPG", ...), or <c>null</c> when the game is not on Steam or
    /// the machine is offline. The interface translates it for display, so the
    /// stored value survives a language switch.
    /// </summary>

    /// <summary>
    /// Short store description and up to three genres for the Big Picture
    /// banner. Results are cached per game and interface language; offline or
    /// store-less games simply return <c>null</c>.
    /// </summary>

    /// <summary>
    /// Wide banner artwork for the Big Picture hero: Steam's library hero image
    /// first, then SteamGridDB heroes for games the store does not know.
    /// Returns a cached file path or <c>null</c> when nothing could be loaded.
    /// </summary>





    /// <summary>
    /// Steam descriptions may carry HTML entities and tags; the banner shows
    /// plain text, so they are decoded and stripped.
    /// </summary>

    /// <summary>
    /// Full store description: keeps paragraph breaks from the HTML instead of
    /// flattening everything into one long line.
    /// </summary>

    /// <summary>
    /// Steam lists "Action" for almost every game, so the most descriptive
    /// genre is picked first to keep the groups meaningful.
    /// </summary>

    private static readonly string[] NonDescriptiveGenres =
    {
        "Free To Play", "Early Access",
    };

    /// <summary>
    /// Downloads (once) and decodes a Steam portrait cover. Returns <c>null</c>
    /// when the app has no cover for this game or the machine is offline.
    /// </summary>


    /// <summary>
    /// Downloads a real portrait capsule (600x900 or 1200x1800) from the Steam
    /// store API. The predictable CDN paths are missing for unreleased titles,
    /// so this is the reliable source of good-quality posters.
    /// </summary>

    /// <summary>Saves the image only when it is actually a portrait poster.</summary>

    /// <summary>True when the cached image is taller than it is wide.</summary>


    /// <summary>
    /// Fallback for store pages whose artwork lives under a hashed path:
    /// ask the appdetails API for the current header image URL.
    /// </summary>

    /// <summary>
    /// Pixel width used when a poster is decoded. 360 is right for 1080p; 4K
    /// screens get a larger decode so scaled-up cards stay sharp.
    /// </summary>
    public static int CoverDecodeWidth { get; private set; } = 360;



    // ---------------------------------------------------------------------
    // Local artwork + Steam Store title lookup
    // ---------------------------------------------------------------------

    private static readonly string[] LocalCoverNames =
    {
        "cover", "poster", "boxart", "folder", "header", "thumbnail",
    };

    private static readonly string[] LocalCoverExtensions =
    {
        ".jpg", ".jpeg", ".png", ".bmp",
    };

    /// <summary>Looks for artwork shipped inside a game folder (repacks often have it).</summary>

    /// <summary>
    /// Finds the Steam AppID for a non-Steam game by searching the store, so
    /// folder / Epic / GOG entries can use the same portrait covers.
    /// The result is cached by the game's stable id in <c>covers/storeids.json</c>.
    /// </summary>

    /// <summary>
    /// Forgets the Steam AppID and cached poster of a game the user removed
    /// ("Скрыть и удалить"), so adding it again resolves everything from
    /// scratch. The poster file is kept while another card uses the same AppID.
    /// </summary>





    private string StoreIdsPath => Path.Combine(_coverCacheDirectory, "storeids.json");

    private string MetadataPath => Path.Combine(_coverCacheDirectory, "metadata-v3.json");



    private void EnsureStoreIdsLoaded()
    {
        lock (_storeIdsLock)
        {
            if (_storeIdsLoaded)
            {
                return;
            }

            _storeIdsLoaded = true;

            try
            {
                var path = StoreIdsPath;
                if (!File.Exists(path))
                {
                    return;
                }

                var values = JsonSerializer.Deserialize<Dictionary<string, int>>(
                    File.ReadAllText(path));

                if (values is null)
                {
                    return;
                }

                foreach (var pair in values)
                {
                    if (pair.Value > 0)
                    {
                        _storeIds[pair.Key] = pair.Value;
                    }
                }
            }
            catch
            {
                // A corrupt cache is simply rebuilt on demand.
            }
        }
    }

    private void SaveStoreIds()
    {
        try
        {
            string json;

            lock (_storeIdsLock)
            {
                json = JsonSerializer.Serialize(
                    _storeIds,
                    IndentedJson);
            }

            var path = StoreIdsPath;
            var tempPath = path + ".tmp";
            File.WriteAllText(tempPath, json);
            FileEx.MoveOverwrite(tempPath, path);
        }
        catch
        {
            // Best effort: the lookup is repeated next launch.
        }
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------


}
