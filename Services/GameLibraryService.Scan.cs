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

/// <summary>Steam, Epic, GOG and folder scanning.</summary>
public partial class GameLibraryService
{    public Task<ScanOutcome> ScanAsync(
        IReadOnlyCollection<string> extraFolders,
        CancellationToken cancellationToken)
        => Task.Run(() => ScanAll(extraFolders, cancellationToken), cancellationToken);
    private static ScanOutcome ScanAll(
        IReadOnlyCollection<string> extraFolders,
        CancellationToken cancellationToken)
    {
        var games = new List<Game>();

        Collect(games, "Steam", () => ScanSteam(cancellationToken), cancellationToken);
        Collect(games, "Epic Games", () => ScanEpic(cancellationToken), cancellationToken);
        Collect(games, "GOG Galaxy", () => ScanGog(cancellationToken), cancellationToken);
        Collect(games, FolderSource, () => ScanFolders(extraFolders, cancellationToken), cancellationToken);

        var unique = games
            .Where(game => !string.IsNullOrWhiteSpace(game.Id))
            .GroupBy(game => game.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        // A folder scan can report the same game twice when one executable
        // sits in the game root and another one in a nested build folder
        // (reported on Pikabu). Folder entries are therefore deduplicated by
        // title, preferring the shortest install path; store entries keep
        // their own ids and are never merged with each other.
        var chosenFolderIds = unique
            .Where(game => game.Source == FolderSource)
            .GroupBy(game => game.Title.Trim(), StringComparer.CurrentCultureIgnoreCase)
            .Select(group => group
                .OrderBy(game => (game.InstallPath ?? string.Empty).Length)
                .First()
                .Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        unique = unique
            .Where(game => game.Source != FolderSource || chosenFolderIds.Contains(game.Id))
            .OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // Repacks carry their real Steam AppID in the emulator config, and the
        // emulators need a storage folder before they can write achievements.
        // Doing it here means the card already has an AppID when it appears.
        RepackSupportService.Prepare(unique, cancellationToken);
        PlatformAchievementService.Prepare(unique, cancellationToken);

        var counts = unique
            .GroupBy(game => game.Source)
            .ToDictionary(group => group.Key, group => group.Count());

        return new ScanOutcome(unique, counts);
    }
    private static void Collect(
        List<Game> games,
        string source,
        Func<IEnumerable<Game>> scan,
        CancellationToken cancellationToken)
    {
        try
        {
            games.AddRange(scan());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A missing or locked store must not abort the rest of the scan.
            Debug.WriteLine($"{source} scan failed: {exception.Message}");
        }
    }
    private static IEnumerable<Game> ScanSteam(CancellationToken cancellationToken)
    {
        var games = new List<Game>();

        foreach (var steamRoot in GetSteamLibraryFolders())
        {
            var steamApps = Path.Combine(steamRoot, "steamapps");
            if (!Directory.Exists(steamApps))
            {
                continue;
            }

            IEnumerable<string> manifests;
            try
            {
                manifests = Directory.EnumerateFiles(steamApps, "appmanifest_*.acf");
            }
            catch
            {
                continue;
            }

            foreach (var manifest in manifests)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var content = File.ReadAllText(manifest);
                    var appIdText = ReadAcfValue(content, "appid");
                    var title = ReadAcfValue(content, "name");
                    var installDir = ReadAcfValue(content, "installdir");

                    if (!int.TryParse(appIdText, out var appId) ||
                        appId <= 0 ||
                        string.IsNullOrWhiteSpace(title) ||
                        string.IsNullOrWhiteSpace(installDir))
                    {
                        continue;
                    }

                    if (NonGameSteamApps.Contains(appId) ||
                        NonGameSteamNames.Any(name => title.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        continue;
                    }

                    var installPath = Path.Combine(steamApps, "common", installDir);
                    if (!Directory.Exists(installPath))
                    {
                        continue;
                    }

                    games.Add(new Game
                    {
                        Id = $"steam:{appId}",
                        AppId = appId,
                        Source = SteamSource,
                        Title = title,
                        InstallPath = installPath,
                    });
                }
                catch
                {
                    // A malformed manifest must not abort the whole scan.
                }
            }
        }

        return games;
    }
    private static IEnumerable<string> GetSteamLibraryFolders()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var steamPath = ReadRegistryValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath")
                        ?? ReadRegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath")
                        ?? ReadRegistryValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath");

        if (!string.IsNullOrWhiteSpace(steamPath))
        {
            steamPath = steamPath.Replace('/', '\\');
            roots.Add(steamPath);
        }

        // Portable and re-installed Steam clients may be missing from the
        // registry on someone else's machine, so common locations are probed.
        foreach (var candidate in GetDefaultSteamPaths())
        {
            if (Directory.Exists(candidate))
            {
                roots.Add(candidate);
            }
        }

        foreach (var root in roots.ToList())
        {
            foreach (var libraryFile in new[]
                     {
                         Path.Combine(root, "steamapps", "libraryfolders.vdf"),
                         Path.Combine(root, "config", "libraryfolders.vdf"),
                     })
            {
                if (!File.Exists(libraryFile))
                {
                    continue;
                }

                try
                {
                    var content = File.ReadAllText(libraryFile);
                    foreach (Match match in Regex.Matches(content, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        var path = match.Groups[1].Value.Replace("\\\\", "\\");
                        if (Directory.Exists(path))
                        {
                            roots.Add(path);
                        }
                    }
                }
                catch
                {
                    // Keep the main Steam folder even if the VDF is unreadable.
                }
            }
        }

        return roots;
    }
    private static IEnumerable<string> GetDefaultSteamPaths()
    {
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            candidates.Add(Path.Combine(programFilesX86, "Steam"));
        }

        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            candidates.Add(Path.Combine(programFiles, "Steam"));
        }

        foreach (var drive in new[] { "C:", "D:", "E:", "F:" })
        {
            candidates.Add($"{drive}\\Steam");
            candidates.Add($"{drive}\\SteamLibrary");
            candidates.Add($"{drive}\\Games\\Steam");
            candidates.Add($"{drive}\\SteamLibrary\\Steam");
        }

        return candidates;
    }
    private static IEnumerable<Game> ScanEpic(CancellationToken cancellationToken)
    {
        var games = new List<Game>();

        var manifestDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic",
            "EpicGamesLauncher",
            "Data",
            "Manifests");

        if (!Directory.Exists(manifestDirectory))
        {
            return games;
        }

        IEnumerable<string> manifests;
        try
        {
            manifests = Directory.EnumerateFiles(manifestDirectory, "*.item");
        }
        catch
        {
            return games;
        }

        foreach (var manifest in manifests)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                var root = document.RootElement;

                var title = GetJsonString(root, "DisplayName");
                var installPath = GetJsonString(root, "InstallLocation");
                var appName = GetJsonString(root, "AppName")
                              ?? GetJsonString(root, "CatalogItemId")
                              ?? Path.GetFileNameWithoutExtension(manifest);

                if (string.IsNullOrWhiteSpace(title) ||
                    string.IsNullOrWhiteSpace(installPath) ||
                    string.IsNullOrWhiteSpace(appName) ||
                    !Directory.Exists(installPath))
                {
                    continue;
                }

                games.Add(new Game
                {
                    Id = $"epic:{appName}",
                    Source = EpicSource,
                    Title = title,
                    InstallPath = installPath,
                    ExecutablePath = FindBestExecutable(installPath, cancellationToken: cancellationToken),
                });
            }
            catch
            {
                // Skip a single malformed Epic manifest.
            }
        }

        return games;
    }
    private static string? GetJsonString(JsonElement element, string property)
    {
        if (element.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        return null;
    }
    private static int GetJsonInt(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) &&
           value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt32(out var number)
            ? number
            : 0;
    private static IEnumerable<Game> ScanGog(CancellationToken cancellationToken)
    {
        var games = new List<Game>();

        foreach (var registryPath in new[]
                 {
                     @"SOFTWARE\WOW6432Node\GOG.com\Games",
                     @"SOFTWARE\GOG.com\Games",
                 })
        {
            try
            {
                using var root = Registry.LocalMachine.OpenSubKey(registryPath);
                if (root is null)
                {
                    continue;
                }

                foreach (var subKeyName in root.GetSubKeyNames())
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    using var gameKey = root.OpenSubKey(subKeyName);
                    if (gameKey is null)
                    {
                        continue;
                    }

                    var title = gameKey.GetValue("gameName") as string;
                    var installPath = gameKey.GetValue("path") as string;
                    var executable = gameKey.GetValue("exe") as string;
                    var gameId = gameKey.GetValue("gameID") as string ?? subKeyName;

                    if (string.IsNullOrWhiteSpace(title) ||
                        string.IsNullOrWhiteSpace(installPath) ||
                        !Directory.Exists(installPath))
                    {
                        continue;
                    }

                    games.Add(new Game
                    {
                        Id = $"gog:{gameId}",
                        Source = GogSource,
                        Title = title.Trim(),
                        InstallPath = installPath,
                        ExecutablePath = !string.IsNullOrWhiteSpace(executable) && File.Exists(executable)
                            ? executable
                            : FindBestExecutable(installPath, cancellationToken: cancellationToken),
                    });
                }
            }
            catch
            {
                // GOG is optional; keep scanning other stores.
            }
        }

        return games;
    }
    private static IEnumerable<Game> ScanFolders(
        IReadOnlyCollection<string> roots,
        CancellationToken cancellationToken)
    {
        var games = new List<Game>();

        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!Directory.Exists(root))
            {
                continue;
            }

            var found = new List<Game>();
            var knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            CollectFolderGames(root, 0, found, knownPaths, cancellationToken);

            // Nothing game-like was found below the root: the selected folder
            // itself may be one game (or hold exactly one game).
            if (found.Count == 0)
            {
                var probe = ProbeFolder(root, cancellationToken);
                if (probe.Kind == FolderKind.Game)
                {
                    AddFolderGame(found, knownPaths, probe.Game);
                }
                else if (probe.DeepExecutable is not null)
                {
                    AddFolderGame(
                        found,
                        knownPaths,
                        MakeFolderGame(
                            root,
                            probe.DeepTitle ?? CleanFolderTitle(Path.GetFileName(root)),
                            probe.DeepExecutable));
                }
            }

            games.AddRange(found);
        }

        return games;
    }
    private static void CollectFolderGames(
        string folder,
        int depth,
        List<Game> found,
        HashSet<string> knownPaths,
        CancellationToken cancellationToken)
    {
        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateDirectories(folder);
        }
        catch
        {
            return;
        }

        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var probe = ProbeFolder(child, cancellationToken);

            if (probe.Kind == FolderKind.Game)
            {
                AddFolderGame(found, knownPaths, probe.Game);
                continue;
            }

            if (probe.Kind == FolderKind.Container && depth < MaxFolderDepth)
            {
                var before = found.Count;
                CollectFolderGames(child, depth + 1, found, knownPaths, cancellationToken);

                if (found.Count > before)
                {
                    continue;
                }
            }

            // Nothing game-like inside: keep the first game the deep probe
            // found, so a real game is not lost because its wrapper is odd.
            if (probe.DeepExecutable is not null)
            {
                AddFolderGame(
                    found,
                    knownPaths,
                    MakeFolderGame(
                        child,
                        probe.DeepTitle ?? CleanFolderTitle(Path.GetFileName(child)),
                        probe.DeepExecutable));
            }
        }
    }
    private static FolderProbe ProbeFolder(string folder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // A utility that merely ships an exe at its top level (Lossless Scaling,
        // PICO Connect, ...) is not a game: skip it before the executable probe.
        if (NonGameFolderNames.Contains(Path.GetFileName(folder)))
        {
            return new FolderProbe(FolderKind.None, null, null, null);
        }

        string? shallow;
        try
        {
            shallow = FindBestExecutable(folder, 0, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            shallow = null;
        }

        if (shallow is not null)
        {
            return new FolderProbe(
                FolderKind.Game,
                MakeFolderGame(folder, CleanFolderTitle(Path.GetFileName(folder)), shallow),
                null,
                null);
        }

        if (IsSkippedScanChild(folder))
        {
            return new FolderProbe(FolderKind.None, null, null, null);
        }

        // Same lookup as "Добавить игру": it climbs out of bin\x64 and
        // Unreal "Binaries\Win64" layouts and reads the .exe metadata.
        Game? deep;
        try
        {
            deep = CreateManualGame(folder, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            deep = null;
        }

        if (deep is null || string.IsNullOrWhiteSpace(deep.ExecutablePath))
        {
            return new FolderProbe(FolderKind.None, null, null, null);
        }

        if (!string.IsNullOrWhiteSpace(deep.InstallPath) && IsInside(folder, deep.InstallPath))
        {
            return new FolderProbe(FolderKind.Container, null, deep.ExecutablePath, deep.Title);
        }

        var installPath = ClampToScannedFolder(folder, deep.InstallPath);
        return new FolderProbe(
            FolderKind.Game,
            MakeFolderGame(installPath, deep.Title, deep.ExecutablePath),
            null,
            null);
    }
    private static Game MakeFolderGame(string installPath, string title, string executable)
        => new()
        {
            Id = $"folder:{installPath.ToLowerInvariant()}",
            Source = FolderSource,
            Title = string.IsNullOrWhiteSpace(title) ? CleanFolderTitle(Path.GetFileName(installPath)) : title,
            InstallPath = installPath,
            ExecutablePath = executable,
        };
    private static void AddFolderGame(List<Game> found, HashSet<string> knownPaths, Game? game)
    {
        if (game is null ||
            string.IsNullOrWhiteSpace(game.InstallPath) ||
            string.IsNullOrWhiteSpace(game.ExecutablePath))
        {
            return;
        }

        var key = game.InstallPath
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToLowerInvariant();

        if (knownPaths.Add(key))
        {
            found.Add(game);
        }
    }
    private static bool IsInside(string parent, string candidate)
    {
        var normalized = parent.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);

        if (candidate.Length <= normalized.Length ||
            !candidate.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var separator = candidate[normalized.Length];
        return separator == Path.DirectorySeparatorChar || separator == Path.AltDirectorySeparatorChar;
    }
    private static bool IsSkippedScanChild(string folder)
    {
        var name = Path.GetFileName(folder);

        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        return IsTechnicalFolder(name) ||
               IsLibraryRootFolder(folder) ||
               SkippedSearchFolders.Contains(name) ||
               LibraryRootNames.Contains(name);
    }
    private static string ClampToScannedFolder(string folder, string? resolved)
    {
        if (string.IsNullOrWhiteSpace(resolved))
        {
            return folder;
        }

        try
        {
            var root = Path.GetFullPath(folder).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            var candidate = Path.GetFullPath(resolved).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);

            // A plain prefix check would accept C:\Games\Foobar for C:\Games\Foo.
            if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase) ||
                IsInside(root, candidate))
            {
                return resolved;
            }
        }
        catch
        {
            // An invalid path is clamped to the scanned folder below.
        }

        return folder;
    }
    private static string? FindBestExecutable(
        string folder,
        int maxDepth = 1,
        CancellationToken cancellationToken = default)
    {
        var candidates = new List<string>();
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((folder, 0));
        var visited = 0;

        while (queue.Count > 0 && visited < 8000 && candidates.Count < 800)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (current, depth) = queue.Dequeue();
            visited++;

            try
            {
                candidates.AddRange(
                    Directory.EnumerateFiles(current, "*.exe", SearchOption.TopDirectoryOnly)
                        .Where(IsLikelyGameExecutable));
            }
            catch
            {
                // Unreadable folder: skip it.
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(current))
                {
                    if (SkippedSearchFolders.Contains(Path.GetFileName(child)))
                    {
                        continue;
                    }

                    queue.Enqueue((child, depth + 1));
                }
            }
            catch
            {
                // Only the files found above will be considered.
            }
        }

        var folderName = NormalizeName(Path.GetFileName(folder) ?? string.Empty);

        return candidates
            .Where(IsLikelyGameExecutable)
            .OrderBy(path => ScoreExecutable(path, folderName))
            .ThenBy(path => HasProductTitle(path) ? 0 : 1)
            .ThenBy(path => path.Length)
            .FirstOrDefault();
    }
    private static bool IsLikelyGameExecutable(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (IgnoredExecutableNames.Contains(name))
        {
            return false;
        }

        return !IgnoredExecutablePrefixes.Any(
            prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
    private static int ScoreExecutable(string path, string folderName)
    {
        var name = NormalizeName(Path.GetFileNameWithoutExtension(path));
        if (name.Length == 0)
        {
            return 10;
        }

        if (name == folderName)
        {
            return 0;
        }

        if (name.StartsWith(folderName, StringComparison.Ordinal) ||
            folderName.StartsWith(name, StringComparison.Ordinal))
        {
            return 1;
        }

        return 2;
    }
    private static string NormalizeName(string value)
        => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    private static string CleanFolderTitle(string folderName)
    {
        var title = CleanGameTitle(folderName);
        return string.IsNullOrWhiteSpace(title) ? folderName.Trim() : title;
    }
    private static string CleanGameTitle(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var title = value.Replace('_', ' ');
        title = Regex.Replace(title, @"[™®©]", string.Empty);
        title = RepackTagRegex.Replace(title, " ");
        title = Regex.Replace(title, @"\s+", " ").Trim();
        title = EditionSuffixRegex.Replace(title, string.Empty).Trim();
        title = VersionSuffixRegex.Replace(title, string.Empty).Trim();
        title = Regex.Replace(title, @"[:\-–—]\s*$", string.Empty).Trim();

        return title.Length == 0 ? value.Replace('_', ' ').Trim() : title;
    }
    private static string ResolveInstallRoot(string executablePath)
    {
        var folder = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(folder))
        {
            return string.Empty;
        }

        var current = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        for (var level = 0; level < 8; level++)
        {
            if (!IsTechnicalFolder(Path.GetFileName(current)) &&
                !IsEngineProjectFolder(current))
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent))
            {
                break;
            }

            parent = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            var pathRoot = Path.GetPathRoot(parent);
            if (!string.IsNullOrEmpty(pathRoot) &&
                string.Equals(
                    parent,
                    pathRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (IsLibraryRootFolder(parent))
            {
                break;
            }

            current = parent;
        }

        return current;
    }
    private static bool IsTechnicalFolder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        var trimmed = name.Trim();
        if (TechnicalFolderNames.Contains(trimmed))
        {
            return true;
        }

        // "Win64-Shipping", "Bin64", "Release_x64", "ph_ft", "v1.2.3".
        return Regex.IsMatch(
                   trimmed,
                   @"^(?:x|win|bin|binaries|build|release|retail|shipping)[\s_\-]*(?:32|64|x86|x64)?(?:[\s_\-]*(?:shipping|release|retail|final))?$",
                   RegexOptions.IgnoreCase) ||
               Regex.IsMatch(
                   trimmed,
                   @"^(?:ph|bin|binaries|win)[\s_\-]+[a-z0-9]{1,8}$",
                   RegexOptions.IgnoreCase) ||
               Regex.IsMatch(trimmed, @"^v?\d+(?:[._]\d+)*$", RegexOptions.IgnoreCase);
    }
    private static bool IsEngineProjectFolder(string folder)
    {
        try
        {
            if (!Directory.Exists(Path.Combine(folder, "Binaries")))
            {
                return false;
            }

            if (Directory.Exists(Path.Combine(folder, "Content")))
            {
                return true;
            }

            // Unreal instalments also ship a shared "Engine" folder next to
            // the project folder.
            var parent = Path.GetDirectoryName(folder);
            return !string.IsNullOrWhiteSpace(parent) &&
                   Directory.Exists(Path.Combine(parent, "Engine"));
        }
        catch
        {
            return false;
        }
    }
    private static bool IsLibraryRootFolder(string folder)
    {
        if (LibraryRootNames.Contains(Path.GetFileName(folder)))
        {
            return true;
        }

        try
        {
            return Directory.Exists(Path.Combine(folder, "steamapps"));
        }
        catch
        {
            return false;
        }
    }
    private static string ResolveManualTitle(string executablePath, string installRoot)
    {
        var productTitle = TryGetProductTitle(executablePath);
        if (!string.IsNullOrWhiteSpace(productTitle))
        {
            return productTitle;
        }

        var folderTitle = CleanFolderTitle(Path.GetFileName(installRoot));
        if (!string.IsNullOrWhiteSpace(folderTitle))
        {
            return folderTitle;
        }

        return CleanFolderTitle(Path.GetFileNameWithoutExtension(executablePath));
    }
    private static string? TryGetProductTitle(string executablePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executablePath);

            foreach (var candidate in new[] { info.ProductName, info.FileDescription })
            {
                if (!IsUsableProductTitle(candidate))
                {
                    continue;
                }

                var cleaned = CleanGameTitle(candidate!);
                if (cleaned.Length >= 2)
                {
                    return cleaned;
                }
            }
        }
        catch
        {
            // Missing or unreadable metadata: fall back to the folder name.
        }

        return null;
    }
    private static bool HasProductTitle(string executablePath)
        => !string.IsNullOrWhiteSpace(TryGetProductTitle(executablePath));
    private static bool IsUsableProductTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length < 2 || trimmed.Length > 100 || GenericProductNames.Contains(trimmed))
        {
            return false;
        }

        var lower = trimmed.ToLowerInvariant();
        return !UnusableProductFragments.Any(
            fragment => lower.IndexOf(fragment, StringComparison.Ordinal) >= 0);
    }
    public static Game? CreateManualGame(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (File.Exists(path))
            {
                if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var executable = Path.GetFullPath(path);
                var installRoot = ResolveInstallRoot(executable);

                if (string.IsNullOrWhiteSpace(installRoot))
                {
                    return null;
                }

                return new Game
                {
                    Id = $"manual:{installRoot.ToLowerInvariant()}",
                    Source = ManualSource,
                    Title = ResolveManualTitle(executable, installRoot),
                    InstallPath = installRoot,
                    ExecutablePath = executable,
                };
            }

            if (!Directory.Exists(path))
            {
                return null;
            }

            var selectedPath = Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var foundExecutable = FindBestExecutable(selectedPath, 8, cancellationToken);
            if (string.IsNullOrWhiteSpace(foundExecutable))
            {
                return null;
            }

            var installPath = ResolveInstallRoot(foundExecutable);

            return new Game
            {
                Id = $"manual:{installPath.ToLowerInvariant()}",
                Source = ManualSource,
                Title = ResolveManualTitle(foundExecutable, installPath),
                InstallPath = installPath,
                ExecutablePath = foundExecutable,
            };
        }
        catch
        {
            return null;
        }
    }
    private static bool IsExtraContent(string name)
    {
        var value = name.ToLowerInvariant();

        return value.Contains("soundtrack") ||
               value.Contains(" dlc") ||
               value.Contains("season pass") ||
               value.Contains("expansion") ||
               value.Contains(" - pack") ||
               value.Contains("upgrade") ||
               value.Contains("demo");
    }
    private static string? ReadRegistryValue(string key, string name)
    {
        try
        {
            return Registry.GetValue(key, name, null) as string;
        }
        catch
        {
            return null;
        }
    }
    private static string? ReadAcfValue(string content, string key)
    {
        var match = Regex.Match(content, $"\"{Regex.Escape(key)}\"\\s+\"([^\"]*)\"",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }
}
