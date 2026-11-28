using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using BagaGame.Models;
using BagaGame.Services;

namespace BagaGame.ViewModels;

/// <summary>
/// State of the main window: the scanned library, scan status, cover loading
/// and the user's renames / hidden games / extra folders.
/// </summary>
public sealed partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly GameLibraryService _libraryService;
    private readonly LibraryStore _store;
    private readonly PlaytimeTracker _playtime;
    private readonly CpuTopology _cpuTopology;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ListCollectionView _view;

    private bool _isScanning;
    private bool _initialized;
    private bool _downloadCovers;
    private bool _genresLoading;
    private LibraryGrouping _grouping;
    private string _searchQuery = string.Empty;
    private bool _favoritesOnly;
    private string _statusText = Loc.T("Loc.Status.Ready");
    private string _scanInfo = string.Empty;
    private DateTime? _lastScan;

    // The status keeps its resource key so a language switch re-renders it.
    private string? _statusKey;
    private object?[]? _statusArgs;

    // Update check: the release number is cached in library.json, so the card
    // appears immediately on the next launch without another request.
    private const long UpdateCacheSeconds = 12 * 60 * 60;

    private readonly UpdateService _updates = new();
    private bool _updateAvailable;
    private bool _checkingUpdate;
    private string _updateVersion = string.Empty;
    private string _updateUrl = string.Empty;
    private string _updateStatusText = string.Empty;
    private string? _updateStatusKey;
    private object?[]? _updateStatusArgs;

    public MainViewModel(GameLibraryService libraryService, LibraryStore store)
    {
        _libraryService = libraryService;
        _store = store;

        // Optimisation is an explicit per-session action: every launcher start
        // begins with the master switch off.
        _store.OptimizeGames = false;

        _cpuTopology = CpuTopologyService.Detect();
        _downloadCovers = store.DownloadCovers;

        // Watches a launched game and grows its played time while it runs.
        _playtime = new PlaytimeTracker(_store, _libraryService);
        _playtime.PlaytimeChanged += OnPlaytimeChanged;
        _playtime.GameStopped += OnGameStopped;

        // Every visible label is re-rendered when the language is switched.
        Loc.Changed += OnLanguageChanged;

        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(Games);
        _view.CustomSort = new LibraryComparer(this);
        _view.Filter = FilterGame;

        // The library always opens on "All games"; the grouping is a session
        // choice and is not restored from library.json.
        _grouping = LibraryGrouping.None;

        Games.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(GamesCount));
            OnPropertyChanged(nameof(GamesCountText));
            OnPropertyChanged(nameof(LibrarySummary));
            OnPropertyChanged(nameof(VisibleCount));
            OnPropertyChanged(nameof(VisibleCountText));
            OnPropertyChanged(nameof(HasVisibleGames));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyText));
        };

        Folders.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(FoldersCount));
            OnPropertyChanged(nameof(FoldersSummary));
            OnPropertyChanged(nameof(HasFolders));
        };

        foreach (var folder in store.Folders)
        {
            Folders.Add(folder);
        }

        RefreshHiddenGames();

        // Show the cached release number before the first request finishes.
        RestoreKnownUpdate();
    }

    /// <summary>Raised when a launched game closes; the window leaves the tray.</summary>
    public event Action<string>? GameStopped;

    /// <summary>New genre values were fetched and stored for one or more games.</summary>
    public event Action? GenresUpdated;

    public ObservableCollection<Game> Games { get; } = new();

    public ObservableCollection<string> Folders { get; } = new();

    /// <summary>Hidden games listed in Settings, each with its own restore button.</summary>
    public ObservableCollection<HiddenGameItem> HiddenGames { get; } = new();

    /// <summary>Online covers shown in the cover picker.</summary>
    public ObservableCollection<CoverCandidate> CoverResults { get; } = new();

    /// <summary>Wide Big Picture banners shown in the cover picker.</summary>
    public ObservableCollection<CoverCandidate> HeroResults { get; } = new();

    /// <summary>Games that can show achievements, bound to the Achievements tab.</summary>
    public ObservableCollection<AchievementGameItem> AchievementGames { get; } = new();

    /// <summary>Achievements of the selected supported game, shown as tiles.</summary>
    public ObservableCollection<SteamAchievement> AchievementTiles { get; } = new();

    private string _coverStatusText = string.Empty;

    public string CoverStatusText
    {
        get => _coverStatusText;
        set => SetField(ref _coverStatusText, value);
    }

    /// <summary>Filtered, sorted and grouped view bound to the library grid.</summary>
    public ICollectionView GamesView => _view;

    /// <summary>Artwork, metadata and store lookups used by Big Picture.</summary>
    public GameLibraryService LibraryService => _libraryService;

    public int GamesCount => Games.Count;

    public int VisibleCount => _view.Count;

    public string VersionSummary =>
        $"{Loc.Format("Loc.App.Version", AppInfo.VersionNumber)} · {AppInfo.Runtime}";

    public string GamesCountText => Loc.Format("Loc.Library.FoundGames", GamesCount);

    public string VisibleCountText => Loc.Format("Loc.Library.Shown", VisibleCount);

    public bool HasVisibleGames => !_view.IsEmpty;

    // ------------------------------------------------------------------
    // Achievements tab
    // ------------------------------------------------------------------

    public int AchievementGamesCount => AchievementGames.Count;

    public bool HasAchievementGames => AchievementGames.Count > 0;

    public string AchievementGamesCountText =>
        Loc.Format("Loc.Achievements.SupportedCount", AchievementGamesCount);

    private AchievementGameItem? _selectedAchievementGame;

    /// <summary>The game whose achievements are shown on the right.</summary>
    public AchievementGameItem? SelectedAchievementGame
    {
        get => _selectedAchievementGame;
        set
        {
            if (ReferenceEquals(_selectedAchievementGame, value))
            {
                return;
            }

            _selectedAchievementGame = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedAchievementGame));
            _ = LoadSelectedAchievementsAsync();
        }
    }

    public bool HasSelectedAchievementGame => _selectedAchievementGame is not null;

    private string _selectedAchievementProgress = string.Empty;

    public string SelectedAchievementProgress
    {
        get => _selectedAchievementProgress;
        private set => SetField(ref _selectedAchievementProgress, value);
    }

    private string _selectedAchievementStatus = string.Empty;

    public string SelectedAchievementStatus
    {
        get => _selectedAchievementStatus;
        private set => SetField(ref _selectedAchievementStatus, value);
    }

    private bool _loadingAchievements;

    public bool IsLoadingAchievements
    {
        get => _loadingAchievements;
        private set => SetField(ref _loadingAchievements, value);
    }

    public bool HasAchievementTiles => AchievementTiles.Count > 0;

    /// <summary>
    /// Rebuilds the supported-games list. Safe to call after every scan and
    /// when the user asks for a refresh; the selection is preserved by id.
    /// </summary>

    /// <summary>
    /// The notifier showed a toast, so the game really writes achievements.
    /// Persist that and flip the row badge without reloading the catalogue.
    /// </summary>



    public LibraryGrouping Grouping => _grouping;

    public bool IsFiltered => !string.IsNullOrWhiteSpace(_searchQuery);

    /// <summary>True when the cards are narrowed by search or by favourites.</summary>
    public bool IsNarrowed => IsFiltered || FavoritesOnly;

    /// <summary>Star filter: show only games the user marked as favourites.</summary>
    public bool FavoritesOnly
    {
        get => _favoritesOnly;
        set
        {
            if (!SetField(ref _favoritesOnly, value))
            {
                return;
            }

            RefreshView();
        }
    }

    public string EmptyTitle => Loc.T(
        FavoritesOnly && FavoriteCount == 0 ? "Loc.Empty.NoFavorites"
        : GamesCount == 0 ? "Loc.Empty.NoGames" : "Loc.Empty.NoMatches");

    public string EmptyText => Loc.T(
        FavoritesOnly && FavoriteCount == 0 ? "Loc.Empty.NoFavoritesHint"
        : GamesCount == 0 ? "Loc.Empty.NoGamesHint" : "Loc.Empty.NoMatchesHint");

    private int FavoriteCount => Games.Count(game => game.IsFavorite);

    /// <summary>Live search over titles, sources and group names.</summary>
    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (string.Equals(_searchQuery, value, StringComparison.Ordinal))
            {
                return;
            }

            _searchQuery = value ?? string.Empty;
            OnPropertyChanged();
            RefreshView();
        }
    }

    public int FoldersCount => Folders.Count;

    public bool HasFolders => Folders.Count > 0;

    public int HiddenCount => _store.HiddenCount;

    public bool HasHidden => HiddenCount > 0;

    public string HiddenSummary => HiddenCount == 0
        ? Loc.T("Loc.Settings.HiddenNone")
        : Loc.Format("Loc.Settings.HiddenCount", HiddenCount);

    public string FoldersSummary => FoldersCount == 0
        ? Loc.T("Loc.Folders.None")
        : Loc.Format("Loc.Folders.Count", FoldersCount);

    public string LibrarySummary
    {
        get
        {
            if (GamesCount == 0)
            {
                return Loc.T("Loc.Library.Empty");
            }

            var count = Loc.Format(
                "Loc.Library.SummaryCount",
                GamesCount,
                Loc.Plural(
                    GamesCount,
                    "Loc.Library.CountOne",
                    "Loc.Library.CountFew",
                    "Loc.Library.CountMany"));

            var text = _lastScan is null
                ? count
                : Loc.Format("Loc.Library.UpdatedAt", count, _lastScan.Value.ToString("HH:mm"));

            return IsFiltered
                ? Loc.Format("Loc.Library.Filtered", text, VisibleCount)
                : text;
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }

    public string ScanInfo
    {
        get => _scanInfo;
        private set
        {
            if (SetField(ref _scanInfo, value))
            {
                OnPropertyChanged(nameof(HasScanInfo));
            }
        }
    }

    public bool HasScanInfo => !string.IsNullOrWhiteSpace(ScanInfo);

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetField(ref _isScanning, value))
            {
                OnPropertyChanged(nameof(CanRescan));
            }
        }
    }

    public bool CanRescan => !IsScanning;

    public bool DownloadCovers
    {
        get => _downloadCovers;
        set
        {
            if (!SetField(ref _downloadCovers, value))
            {
                return;
            }

            _store.DownloadCovers = value;

            if (value)
            {
                _ = LoadCoversAsync(_lifetime.Token);
            }
            else
            {
                // Hide the posters immediately; they are re-read from the cache.
                foreach (var game in Games)
                {
                    game.Cover = null;
                }
            }
        }
    }

    /// <summary>Open Big Picture when a controller connects and the window is active.</summary>
    public bool BigPictureOnGamepad
    {
        get => _store.BigPictureOnGamepad;
        set
        {
            if (_store.BigPictureOnGamepad == value)
            {
                return;
            }

            _store.BigPictureOnGamepad = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Show the achievement status toast when a game is launched.</summary>
    public bool AchievementScanNotice
    {
        get => _store.AchievementScanNotice;
        set
        {
            if (_store.AchievementScanNotice == value)
            {
                return;
            }

            _store.AchievementScanNotice = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Detected CPU topology used by the performance settings.</summary>
    public CpuTopology CpuTopology => _cpuTopology;

    public string CpuSummary => BuildCpuSummary();

    public bool CanUsePerformanceCores => _cpuTopology.CanForcePerformanceCores;

    public bool CanUseEfficiencyCores => _cpuTopology.CanForceEfficiencyCores;

    public bool CanSelectL3Domain => _cpuTopology.CanSelectL3Domain;

    public string CpuModeHint =>
        !CanUsePerformanceCores &&
        !CanUseEfficiencyCores &&
        !CanSelectL3Domain
            ? Loc.T("Loc.Settings.CpuModeAutoOnly")
            : Loc.T("Loc.Settings.CpuModeSummary");

    public bool OptimizeGames
    {
        get => _store.OptimizeGames;
        set
        {
            if (_store.OptimizeGames == value)
            {
                return;
            }

            _store.OptimizeGames = value;
            OnPropertyChanged();

            // Turning optimisation on starts from the safe universal profile.
            if (value)
            {
                ResetPerformanceDefaults();
            }
        }
    }

    /// <summary>
    /// Auto CPU mode, Auto priority and both optional switches off. Applied
    /// when the master optimisation switch is turned on.
    /// </summary>

    /// <summary>CPU mode with unsupported values safely reduced to Auto.</summary>
    public CpuOptimizationMode CpuMode
    {
        get
        {
            var mode = _store.CpuMode;
            if (mode == CpuOptimizationMode.PerformanceCores &&
                !CanUsePerformanceCores)
            {
                return CpuOptimizationMode.Auto;
            }

            if (mode == CpuOptimizationMode.EfficiencyCores &&
                !CanUseEfficiencyCores)
            {
                return CpuOptimizationMode.Auto;
            }

            if (mode == CpuOptimizationMode.PreferredL3Domain &&
                !CanSelectL3Domain)
            {
                return CpuOptimizationMode.Auto;
            }

            return mode;
        }
        set
        {
            if (value == CpuOptimizationMode.PerformanceCores &&
                !CanUsePerformanceCores)
            {
                value = CpuOptimizationMode.Auto;
            }

            if (value == CpuOptimizationMode.EfficiencyCores &&
                !CanUseEfficiencyCores)
            {
                value = CpuOptimizationMode.Auto;
            }

            if (value == CpuOptimizationMode.PreferredL3Domain &&
                !CanSelectL3Domain)
            {
                value = CpuOptimizationMode.Auto;
            }

            if (_store.CpuMode == value)
            {
                return;
            }

            _store.CpuMode = value;
            OnPropertyChanged();
        }
    }

    public GameProcessPriority GamePriority
    {
        get => _store.GamePriority;
        set
        {
            if (_store.GamePriority == value)
            {
                return;
            }

            _store.GamePriority = value;
            OnPropertyChanged();
        }
    }

    public bool DisableEcoQos
    {
        get => _store.DisableEcoQos;
        set
        {
            if (_store.DisableEcoQos == value)
            {
                return;
            }

            _store.DisableEcoQos = value;
            OnPropertyChanged();
        }
    }

    public bool LauncherBackground
    {
        get => _store.LauncherBackground;
        set
        {
            if (_store.LauncherBackground == value)
            {
                return;
            }

            _store.LauncherBackground = value;
            OnPropertyChanged();
        }
    }

    public GameTimerResolution TimerResolution
    {
        get => _store.TimerResolution;
        set
        {
            if (_store.TimerResolution == value)
            {
                return;
            }

            _store.TimerResolution = value;
            OnPropertyChanged();
        }
    }



    /// <summary>True when GitHub reports a stable release newer than this build.</summary>
    public bool HasUpdate
    {
        get => _updateAvailable;
        private set
        {
            if (SetField(ref _updateAvailable, value))
            {
                OnPropertyChanged(nameof(UpdateVersionText));
                OnPropertyChanged(nameof(UpdateTipText));
            }
        }
    }

    /// <summary>"Version X is available", re-rendered on a language switch.</summary>
    public string UpdateVersionText => HasUpdate
        ? Loc.Format("Loc.Update.Available", _updateVersion)
        : string.Empty;

    public string UpdateTipText => HasUpdate
        ? Loc.Format("Loc.Update.Tip", _updateVersion)
        : string.Empty;

    /// <summary>A newer release is known even though the sidebar card is hidden.</summary>
    public bool HasHiddenUpdate =>
        !HasUpdate && UpdateService.IsNewer(_store.LatestKnownVersion);

    /// <summary>Recovery action in Settings after the user hides the release card.</summary>
    public string UpdateDownloadText => HasHiddenUpdate
        ? Loc.Format("Loc.Update.Download", _store.LatestKnownVersion)
        : string.Empty;

    /// <summary>Status shown in Settings next to the update toggle.</summary>
    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetField(ref _updateStatusText, value);
    }

    public bool IsCheckingUpdate
    {
        get => _checkingUpdate;
        private set
        {
            if (SetField(ref _checkingUpdate, value))
            {
                OnPropertyChanged(nameof(CanCheckForUpdates));
            }
        }
    }

    public bool CanCheckForUpdates => _store.CheckForUpdates && !IsCheckingUpdate;

    /// <summary>Automatic check for a newer release; on by default.</summary>
    public bool CheckForUpdates
    {
        get => _store.CheckForUpdates;
        set
        {
            if (_store.CheckForUpdates == value)
            {
                return;
            }

            _store.CheckForUpdates = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanCheckForUpdates));

            if (!value)
            {
                ClearUpdateStatus();
            }
            else if (!HasUpdate)
            {
                _ = CheckForUpdatesAsync(force: true);
            }
        }
    }

    /// <summary>
    /// Asks GitHub for the newest release. A success is cached for twelve
    /// hours; a failure is not, so the next launch simply tries again.
    /// </summary>

    /// <summary>Hides this exact release; a later one is shown again.</summary>

    /// <summary>Opens the release page in the default browser; never downloads.</summary>

    /// <summary>Opens the known release page even if the sidebar card was hidden.</summary>




    /// <summary>Beta source for the cover picker.</summary>
    public bool UseSteamGridDb
    {
        get => _store.UseSteamGridDb;
        set
        {
            if (_store.UseSteamGridDb == value)
            {
                return;
            }

            _store.UseSteamGridDb = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSteamGridDbConfigured));
        }
    }

    public string SteamGridDbApiKey
    {
        get => _store.SteamGridDbApiKey;
        set
        {
            if (string.Equals(_store.SteamGridDbApiKey, value, StringComparison.Ordinal))
            {
                return;
            }

            _store.SteamGridDbApiKey = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSteamGridDbConfigured));
        }
    }

    public bool IsSteamGridDbConfigured =>
        UseSteamGridDb && !string.IsNullOrWhiteSpace(SteamGridDbApiKey);

    public string CoverCacheDirectory => _libraryService.CoverCacheDirectory;

    /// <summary>Steam AppID used by the achievements window, or 0.</summary>
    public int GetSteamAppId(Game game) => _libraryService.GetCachedSteamAppId(game);

    public bool IsCustomCoverCache => _store.CoverCacheDirectory is not null;

    /// <summary>
    /// Moves the cover cache to another folder (existing posters are copied, not
    /// re-downloaded) and reloads the cards from the new location.
    /// </summary>

    /// <summary>Scans the machine automatically on the first window load.</summary>




    /// <summary>
    /// Hides the game: it leaves the library but keeps its name and genre, and
    /// "Восстановить скрытые" in the settings brings it back.
    /// </summary>

    /// <summary>
    /// Deletes the game's record (rename, genre, played time, cached AppID and
    /// poster) and takes the card out of the library. Nothing is hidden: the
    /// full uninstall has already removed the install folder, so the next scan
    /// cannot bring the card back, and a deleted game must not linger in the
    /// "hidden" list.
    /// </summary>

    /// <summary>Builds the full list shown in the delete confirmation window.</summary>

    /// <summary>
    /// Deletes every file in the uninstall plan and then removes the library
    /// record. The install folder is validated before anything is touched.
    /// </summary>



    /// <summary>Stars or unstars a game; an active star filter updates at once.</summary>

    /// <summary>Starts the game with its executable or through the Steam client.</summary>

    /// <summary>Returns the launcher and timer to their normal state.</summary>





    /// <summary>Searches Steam for cover variants of the given game/query.</summary>

    /// <summary>Searches SteamGridDB for wide Big Picture banners.</summary>

    /// <summary>Downloads and applies a cover chosen from the online results.</summary>

    /// <summary>Downloads and applies a wide banner chosen from the online results.</summary>

    /// <summary>Applies a user image as the wide Big Picture banner.</summary>

    /// <summary>Applies a user image using the pan/zoom from the crop dialog.</summary>

    /// <summary>Removes the user cover and loads the downloaded one again.</summary>

    /// <summary>Removes the user banner and restores the store artwork.</summary>




    /// <summary>Brings back one hidden game without touching the rest of the list.</summary>

    /// <summary>
    /// Adds a single game (a folder or an .exe) to the library. The rest of the
    /// library is not rescanned; covers and genres are fetched as usual.
    /// </summary>

    /// <summary>
    /// Points an existing manual entry at a new folder (the drive letter
    /// changed, the game was moved). The id is kept, so the custom title, the
    /// hidden state and the played time stay attached to the same card.
    /// </summary>

    /// <summary>Switches the group headers for the current session.</summary>







    /// <summary>
    /// Manual entries are added on top of the scanned games. Missing paths are
    /// dropped, and an entry that is already covered by a scanned folder is
    /// merged instead of shown twice.
    /// </summary>



    /// <summary>Assigns a header to every game according to the current mode.</summary>



    /// <summary>
    /// Steam genres are fetched once per game and remembered in library.json.
    /// Group headers appear immediately and fill in as answers arrive.
    /// </summary>

    /// <summary>Fetches genres without touching the library status line (Big Picture).</summary>


    /// <summary>Orders games by group, then by title (culture-aware).</summary>
    private sealed class LibraryComparer : IComparer
    {
        private readonly MainViewModel _owner;

        public LibraryComparer(MainViewModel owner)
        {
            _owner = owner;
        }

        public int Compare(object? x, object? y)
        {
            var left = x as Game;
            var right = y as Game;

            if (ReferenceEquals(left, right))
            {
                return 0;
            }

            if (left is null)
            {
                return -1;
            }

            if (right is null)
            {
                return 1;
            }

            var rank = _owner.GroupRank(left.Group).CompareTo(_owner.GroupRank(right.Group));
            if (rank != 0)
            {
                return rank;
            }

            var group = string.Compare(
                left.Group,
                right.Group,
                StringComparison.CurrentCultureIgnoreCase);

            return group != 0
                ? group
                : string.Compare(left.Title, right.Title, StringComparison.CurrentCultureIgnoreCase);
        }
    }



    /// <summary>Rebuilds the per-item list shown in Settings.</summary>



    private static string ResolveHiddenSource(string gameId)
    {
        var separator = gameId.IndexOf(':');
        var kind = separator < 0 ? gameId : gameId.Substring(0, separator);
        var value = separator < 0 ? string.Empty : gameId.Substring(separator + 1).Trim();

        return kind.ToLowerInvariant() switch
        {
            "folder" => string.IsNullOrWhiteSpace(value)
                ? Loc.SourceName(GameLibraryService.FolderSource)
                : $"{Loc.SourceName(GameLibraryService.FolderSource)} · {value}",
            "manual" => string.IsNullOrWhiteSpace(value)
                ? Loc.SourceName(GameLibraryService.ManualSource)
                : $"{Loc.SourceName(GameLibraryService.ManualSource)} · {value}",
            "steam" => GameLibraryService.SteamSource,
            "epic" => GameLibraryService.EpicSource,
            "gog" => GameLibraryService.GogSource,
            _ => kind,
        };
    }

    /// <summary>Keeps the card and library.json in sync with the tracker.</summary>
    private void OnPlaytimeChanged(string gameId, long seconds)
    {
        _store.SetPlaytime(gameId, seconds);

        var game = Games.FirstOrDefault(
            item => string.Equals(item.Id, gameId, StringComparison.OrdinalIgnoreCase));

        if (game is not null)
        {
            game.PlaytimeSeconds = seconds;
        }
    }

    /// <summary>Stores the resource key so a language switch re-renders the text.</summary>
    private void SetStatus(string key, params object?[] args)
    {
        _statusKey = key;
        _statusArgs = args;
        StatusText = Loc.Format(key, args);
    }

    private void OnGameStopped(string gameId)
        => GameStopped?.Invoke(gameId);

    private void OnLanguageChanged()
    {
        ApplyGroups();
        RefreshView();
        RefreshAchievementGames();

        foreach (var game in Games)
        {
            game.RefreshLocalization();
        }

        if (_statusKey is not null)
        {
            StatusText = Loc.Format(_statusKey, _statusArgs ?? Array.Empty<object>());
        }

        if (_updateStatusKey is not null)
        {
            UpdateStatusText = Loc.Format(_updateStatusKey, _updateStatusArgs ?? Array.Empty<object>());
        }

        OnPropertyChanged(nameof(UpdateVersionText));
        OnPropertyChanged(nameof(UpdateTipText));
        OnPropertyChanged(nameof(HasHiddenUpdate));
        OnPropertyChanged(nameof(UpdateDownloadText));
        OnPropertyChanged(nameof(CpuSummary));
        OnPropertyChanged(nameof(CpuModeHint));

        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(GamesCountText));
        OnPropertyChanged(nameof(VisibleCountText));
        OnPropertyChanged(nameof(VersionSummary));
        OnPropertyChanged(nameof(HiddenSummary));
        OnPropertyChanged(nameof(FoldersSummary));
        OnPropertyChanged(nameof(LibrarySummary));
        RefreshHiddenGames();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();

        Loc.Changed -= OnLanguageChanged;
        _playtime.PlaytimeChanged -= OnPlaytimeChanged;
        _playtime.GameStopped -= OnGameStopped;
        _playtime.Dispose();
        GameOptimizationService.SetLauncherBackground(false);
        TimerResolutionService.Restore();
        _libraryService.Dispose();
    }
}
