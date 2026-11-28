using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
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
using BagaGame.Services.Input;
using BagaGame.ViewModels;
using BagaGame.Views;
using Microsoft.Win32;

namespace BagaGame;

public partial class MainWindow : BagaGame.Controls.BagaWindow
{
    /// <summary>The launcher does not resize by dragging its edges.</summary>
    protected override bool AllowEdgeResize => false;
    private readonly MainViewModel _viewModel;
    private readonly LibraryStore _store;
    private Game? _renameTarget;
    private Game? _launchArgsTarget;
    private Game? _deleteGameTarget;
    private GameUninstallPlan? _deletePlan;
    private TrayIcon? _tray;
    private bool _allowClose;
    private bool _trayHintShown;
    private BigPictureWindow? _bigPicture;
    private DispatcherTimer? _bigPictureLaunchWatch;
    private Process? _bigPictureLaunchedProcess;
    private Game? _bigPictureGame;
    private readonly GamepadService _gamepadWatcher;
    private DateTime _gamepadWatchStartedUtc;
    private bool _leavingBigPicture;
    private DispatcherTimer? _gamePlacementWatch;
    private readonly SteamAchievementsService _steamAchievements = new();
    private readonly LocalAchievementsService _localAchievements = new();
    private SteamAchievementNotifier? _achievementNotifier;
    private bool _syncingGrouping;
    private Game? _coverTarget;
    private Game? _cardPressGame;
    private Point _cardPressPoint;
    private Game? _notificationGame;
    private System.Drawing.Rectangle? _notificationWorkArea;
    private PluginHost? _pluginHost;
    private readonly Dictionary<string, RadioButton> _pluginNavButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FrameworkElement> _pluginPages = new(StringComparer.OrdinalIgnoreCase);
    private string? _activePluginTabId;
    private bool _heroMode;
    private BitmapSource? _cropSource;
    private bool _cropDragging;
    private Point _cropDragStart;
    private double _cropStartX;
    private double _cropStartY;
    private double _cropZoom = 1;

    public MainWindow()
        : this(new LibraryStore())
    {
    }

    public MainWindow(LibraryStore store)
    {
        InitializeComponent();

        _store = store;

        // Keep the designed size, but never open larger than the usable desktop
        // (important on 125–200% DPI laptops).
        var workArea = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(Width, workArea.Width - 24));
        Height = Math.Max(MinHeight, Math.Min(Height, workArea.Height - 24));

        // Center on the primary screen: Windows otherwise may place the window
        // on another monitor (or off-screen) when the splash owned the
        // foreground during startup.
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + (workArea.Height - Height) / 2;

        _viewModel = new MainViewModel(
            new GameLibraryService(store.CoverCacheDirectory),
            store);
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.GameStopped += ViewModel_GameStopped;
        DataContext = _viewModel;

        _pluginHost = new PluginHost(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BagaGame"),
            Dispatcher);
        _pluginHost.TabAdded += PluginHost_TabAdded;
        _pluginHost.TabRemoved += PluginHost_TabRemoved;
        _pluginHost.TabUpdated += PluginHost_TabUpdated;
        PluginsFolderText.Text = _pluginHost.PluginsDirectory;

        // Windows logoff/shutdown must close the app for real; the cross in
        // the title bar only hides it.
        Application.Current.SessionEnding += App_SessionEnding;

        // Setting IsChecked before Loaded does not trigger a theme swap; the
        // startup theme was already applied by App.OnStartup.
        ThemeToggle.IsChecked = store.IsLightTheme;

        // Automatic Big Picture: a slow poll that reacts only while this window
        // is active, so a controller connected elsewhere never opens the mode.
        _gamepadWatcher = new GamepadService(TimeSpan.FromMilliseconds(250));
        _gamepadWatcher.ConnectedChanged += OnGamepadWatcherConnection;

        Activated += (_, _) => UpdateGamepadWatcher();
        Deactivated += (_, _) => _gamepadWatcher.Stop();
        StateChanged += (_, _) =>
        {
            // A double-click on the title bar toggles the window state on the
            // second mouse-down; the trailing mouse-up can land on a card that
            // moved under the pointer. Never treat that up as a launch.
            _cardPressGame = null;
            UpdateGamepadWatcher();
        };

        Loaded += MainWindow_Loaded;
        PreviewKeyDown += MainWindow_PreviewKeyDown;

        // Clear a stale card press after any mouse release, including releases
        // outside the card that never reach GameCard_MouseLeftButtonUp.
        AddHandler(
            Mouse.MouseUpEvent,
            new MouseButtonEventHandler((_, _) => _cardPressGame = null),
            handledEventsToo: true);
    }


    /// <summary>Runs the safe cache cleanup at most once a day, off the UI thread.</summary>



    /// <summary>
    /// Starts or stops the automatic Big Picture watcher. It only runs while
    /// this window is the active one.
    /// </summary>









    // ------------------------------------------------------------------
    // Add a single game
    // ------------------------------------------------------------------









    /// <summary>The whole update card opens the release page in the browser.</summary>




    /// <summary>Settings shortcut after the release card was hidden.</summary>

    // ------------------------------------------------------------------
    // Launch / context menu
    // ------------------------------------------------------------------




    /// <summary>
    /// Starts a game from the library window and makes sure its window lands
    /// on the monitor the launcher is on, not on the primary display.
    /// </summary>




    /// <summary>
    /// One toast before the game starts: which emulator was found and whether
    /// any achievements are already recorded. This makes a silent repack
    /// obvious before the user spends time playing it.
    /// </summary>



    /// <summary>
    /// The ListBox lives inside an overlay ScrollViewer; without forwarding the
    /// wheel event the ListBox swallows it and the list stops scrolling.
    /// </summary>


    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is Game game)
        {
            _viewModel.OpenGameFolder(game);
        }
    }

    private void ToggleFavorite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is Game game)
        {
            _viewModel.ToggleFavorite(game);
        }
    }

    // ------------------------------------------------------------------
    // Big Picture (fullscreen television mode)
    // ------------------------------------------------------------------

    /// <summary>
    /// Opens the fullscreen mode. The library window is hidden but stays alive:
    /// the view model, the playtime tracker and the tray icon live in it.
    /// </summary>

    /// <summary>Fades Big Picture out and brings the library back.</summary>




    /// <summary>Physical work area of the monitor that hosts the window.</summary>

    /// <summary>Monitor of the running game, with the launch monitor as fallback.</summary>

    /// <summary>
    /// Pulls the started game onto the Big Picture monitor. The game itself
    /// picks the primary display, so its window is moved right after it
    /// appears; a few retries catch engines that recreate or reposition the
    /// window while loading.
    /// </summary>



    /// <summary>
    /// Keeps Big Picture on screen while the game starts and hides it only when
    /// another window (the game or its launcher) takes the foreground. Hiding it
    /// immediately would flash the desktop.
    /// </summary>

    /// <summary>The first process of the launched game that owns a visible window.</summary>


    /// <summary>
    /// Watches the process that took over the screen. Its exit is the fastest
    /// reliable signal that the game closed, so Big Picture returns at once
    /// instead of waiting for the three-second playtime poll.
    /// </summary>



    // ------------------------------------------------------------------
// Tray (a launched game gets the whole screen; playtime keeps counting)
// ------------------------------------------------------------------

    /// <summary>
    /// Hides the window into the notification area after a game was started.
    /// The application is not closed: the playtime tracker lives in this
    /// process, so quitting would stop the counter. The tray icon brings the
    /// window back or exits for real.
    /// </summary>

    /// <summary>
    /// The playtime tracker reports that the game closed (or never appeared),
    /// so the window comes back on its own. A window the user already restored
    /// is left untouched.
    /// </summary>

    /// <summary>Second launch of the .exe: the running window comes to the front.</summary>










    /// <summary>
    /// Repairs a manual entry whose folder moved to another drive. The game id
    /// stays the same, so the custom title and played time survive.
    /// </summary>

    // ------------------------------------------------------------------
    // Cover picker
    // ------------------------------------------------------------------




    /// <summary>
    /// Switches the picker between the portrait card cover and the wide Big
    /// Picture banner. The same search field drives both SteamGridDB queries.
    /// </summary>

    /// <summary>
    /// Steam search is gone from the picker: with SteamGridDB disabled the
    /// dialog only offers manual upload and explains how to enable it.
    /// </summary>







    /// <summary>
    /// The crop viewport matches the target format, so the preview is honest:
    /// a tall poster for cards and a wide strip for the Big Picture banner.
    /// </summary>















    // ------------------------------------------------------------------
    // Rename
    // ------------------------------------------------------------------







































    /// <summary>
    /// The cross in the title bar (and Alt+F4) hides the launcher into the
    /// notification area instead of quitting. The playtime tracker and the
    /// background work live in this process, so closing would cut them off.
    /// The tray menu restores the window or exits for real.
    /// </summary>


    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hwnd,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
}
