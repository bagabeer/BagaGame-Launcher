using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BagaGame.Models;
using BagaGame.Services;
using BagaGame.Services.Audio;
using BagaGame.Services.Input;
using BagaGame.ViewModels;

namespace BagaGame.Views;

/// <summary>
/// Fullscreen television interface. It shares the library with the main window
/// and adds only presentation: large artwork, one horizontal row of covers and
/// keyboard/pad driven navigation. The veil covers the window during the switch
/// from the library so the mode change reads as a fade, not as a window popup.
/// </summary>
public partial class BigPictureWindow : Window
{
    private readonly GameLibraryService _library;
    private readonly LibraryStore _store;
    private readonly BigPictureViewModel _viewModel;
    private readonly GamepadService _gamepad = new();
    private readonly Dictionary<string, GameMetadata?> _metadataCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImageSource?> _heroCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<RecentAchievementItem>> _achievementCache =
        new(StringComparer.Ordinal);
    private CancellationTokenSource? _detailsToken;
    private CancellationTokenSource? _achievementToken;
    private DispatcherTimer? _introTimer;
    private bool _cursorHidden;
    private Point _lastMousePosition;
    private bool _closeApproved;
    private bool _ready;
    private Game? _lastTickGame;
    private string? _lastGenreKey;
    private bool _suppressGenreSound;
    private bool _suppressGameSound;
    private bool _syncingGroupPills;
    private DispatcherTimer? _favoriteToastTimer;
    private int _favoriteToastVersion;

    private const double DetailsScrollStep = 80;
    private const double DetailsScrollPage = 280;

    private static readonly BpSection[] Sections =
    {
        BpSection.All,
        BpSection.Alphabet,
        BpSection.Genre,
        BpSection.Favorites,
    };

    public BigPictureWindow(MainViewModel main, LibraryStore store)
    {
        InitializeComponent();

        _store = store;
        _library = main.LibraryService;
        _viewModel = new BigPictureViewModel(main, store);
        DataContext = _viewModel;

        Root.RenderTransformOrigin = new Point(0.5, 0.5);
        Root.RenderTransform = new ScaleTransform(1, 1);

        SizeChanged += (_, _) => ApplyScale();
        Loaded += OnLoaded;
        PreviewKeyDown += OnPreviewKeyDown;
        IsVisibleChanged += OnVisibleChanged;

        MouseMove += (_, e) =>
        {
            // WPF raises a move when a new overlay appears under a still
            // pointer; that is not real movement, so a hidden cursor stays
            // hidden when the details panel opens.
            var position = e.GetPosition(this);
            if (position == _lastMousePosition)
            {
                return;
            }

            _lastMousePosition = position;
            ShowCursor();
        };

        GamesList.PreviewMouseWheel += OnGamesListMouseWheel;
        GamesList.MouseDoubleClick += (_, _) => PlaySelected();
        GamesGrid.MouseDoubleClick += (_, _) => PlaySelected();

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loc.Changed += OnLanguageChangedAchievements;

        // Big Picture owns the pad; the main window never sees these events.
        _gamepad.Command += OnPadCommand;
        _gamepad.ConnectedChanged += connected => Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateHints(connected);
        }));
    }

    /// <summary>The user pressed Esc, F11 or closed the window: leave the mode.</summary>
    public event EventHandler? ExitRequested;

    /// <summary>"Сканирование" and "Настройки" open the same page in the library window.</summary>
    public event Action<string>? NavigateRequested;

    /// <summary>The main window starts the game and handles the tray.</summary>
    public event Action<Game>? PlayRequested;

    public BigPictureViewModel ViewModel => _viewModel;

    /// <summary>Called right before the window is shown or restored from the tray.</summary>
    public void PrepareForShow()
    {
        SnapToOwnerMonitor();
        ApplyScale();
        Veil.Opacity = 1;
        _viewModel.RefreshOrder();
        _viewModel.EnsureSelection();
        SelectCurrent();
        ScheduleDetailsLoad();
        ScheduleAchievementsLoad();
    }

    /// <summary>Fades the veil away and settles the layout with a small zoom-out.</summary>
    public void PlayEntrance()
    {
        FillMonitorPhysical();
        PlayIntro();
        Veil.Opacity = 1;

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(340))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) => Veil.Opacity = 0;
        Veil.BeginAnimation(OpacityProperty, fade);

        if (Root.RenderTransform is ScaleTransform scale)
        {
            var zoom = new DoubleAnimation(1.012, 1, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
        }

        FocusGames();
    }

    /// <summary>
    /// Shows the window instantly after a game closes: no veil, no intro logo,
    /// no re-selection animation. The player gets the same card back at once.
    /// </summary>
    public void ShowImmediate()
    {
        _introTimer?.Stop();
        _introTimer = null;
        IntroLogo.Visibility = Visibility.Collapsed;
        IntroLogo.Opacity = 0;
        Veil.Opacity = 0;

        SnapToOwnerMonitor();
        ApplyScale();
        _viewModel.RefreshOrder();
        _viewModel.EnsureSelection();
        SelectCurrent();

        Show();
        Activate();
        FillMonitorPhysical();

        Topmost = true;
        Topmost = false;

        _ready = true;
        FocusGames();
        _gamepad.Start();
        UpdateHints(_gamepad.IsConnected);
        ScheduleDetailsLoad();
        ScheduleAchievementsLoad();
    }

    /// <summary>Fades the veil in; the caller swaps the windows when it completes.</summary>
    public void PlayExit(Action completed)
    {
        ShowCursor();
        _gamepad.Stop();
        _detailsToken?.Cancel();
        _introTimer?.Stop();
        _introTimer = null;
        IntroLogo.Visibility = Visibility.Collapsed;
        Veil.Opacity = 0;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop,
        };

        fade.Completed += (_, _) => completed();
        Veil.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Closes the window without asking the owner to animate the exit.</summary>
    public void CloseApproved()
    {
        _closeApproved = true;
        Close();
    }

    /// <summary>
    /// Pins the window to the monitor that owns the library window and fills
    /// the whole screen, taskbar included. Windows would otherwise maximize on
    /// the monitor under the cursor, which can be a different display.
    /// </summary>
    private void SnapToOwnerMonitor()
    {
        try
        {
            if (Owner is not { } owner)
            {
                return;
            }

            var screen = System.Windows.Forms.Screen.FromHandle(
                new WindowInteropHelper(owner).Handle);
            var source = PresentationSource.FromVisual(owner);
            var toDevice = source?.CompositionTarget?.TransformFromDevice;
            if (toDevice is null)
            {
                return;
            }

            var topLeft = toDevice.Value.Transform(
                new Point(screen.Bounds.Left, screen.Bounds.Top));
            var bottomRight = toDevice.Value.Transform(
                new Point(screen.Bounds.Right, screen.Bounds.Bottom));

            WindowState = WindowState.Normal;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = topLeft.X;
            Top = topLeft.Y;
            Width = Math.Max(320, bottomRight.X - topLeft.X);
            Height = Math.Max(240, bottomRight.Y - topLeft.Y);
        }
        catch
        {
            // Keep the default placement if the monitor query fails.
        }
    }

    /// <summary>
    /// Pins the window to the monitor's physical bounds. DIP math can leave a
    /// one-pixel desktop stripe on displays with a different DPI.
    /// </summary>
    private void FillMonitorPhysical()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var bounds = System.Windows.Forms.Screen.FromHandle(handle).Bounds;
            SetWindowPos(
                handle,
                IntPtr.Zero,
                bounds.Left,
                bounds.Top,
                bounds.Width,
                bounds.Height,
                0x0004 | 0x0010);
        }
        catch
        {
            // Keep the managed placement if the native call fails.
        }
    }

    private void ApplyScale()
    {
        var scale = UiScale.ForHeight(ActualHeight);
        RootScale.ScaleX = scale;
        RootScale.ScaleY = scale;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyScale();
        _viewModel.EnsureSelection();
        SelectCurrent();
        SyncGroupPills();
        FocusGames();
        _ready = true;
        _gamepad.Start();
        UpdateHints(_gamepad.IsConnected);
        ScheduleDetailsLoad();
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Polling stops while a launched game owns the screen.
        if (IsVisible)
        {
            _gamepad.Start();
        }
        else
        {
            _gamepad.Stop();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BigPictureViewModel.SelectedGame))
        {
            ScheduleDetailsLoad();
            ScheduleAchievementsLoad();
        }
    }

    /// <summary>
    /// Loads the wide artwork and the store text for the selected card. A quick
    /// scroll cancels the previous request, so only the last card is fetched.
    /// </summary>


    /// <summary>
    /// Loads the latest achievements for the selected card. Results are cached
    /// per game for the lifetime of the window; a quick scroll cancels stale
    /// requests, so only the card the user settles on reaches Steam.
    /// </summary>




    /// <summary>Wide artwork is sharpest when decoded at the panel's real width.</summary>












    /// <summary>LB/RB and Q/E walk through the same four sections.</summary>



    /// <summary>One button (D-pad Down or Down) flips between both views.</summary>

    /// <summary>Carousel to compact grid; the selection stays on the same game.</summary>

    /// <summary>Grid back to the carousel, keeping the selected game.</summary>

    /// <summary>
    /// Moves one row inside the grid. The next card is picked by its actual
    /// position, so a half-filled last row and any number of columns still
    /// land on the nearest cover below or above. Edges simply stop.
    /// </summary>














    /// <summary>Scrolls the right-hand details text without touching the covers.</summary>

    /// <summary>Y stars or unstars the selected game and confirms it quietly.</summary>

    /// <summary>Fades a small message in above the hints, then lets it go.</summary>



    /// <summary>Short brand animation over the entrance veil.</summary>

    private DateTime _nextNavRepeatAt;

    /// <summary>
    /// Windows repeats KeyDown ~30 times a second while a key is held. Cap the
    /// keyboard to the gamepad's pace — one step per press, then a repeat every
    /// 130 ms — so the covers do not fly past and the move sound does not
    /// stutter. Discrete taps always pass through.
    /// </summary>


    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_closeApproved)
        {
            return;
        }

        // Alt+F4 asks the owner for the animated exit instead of closing instantly.
        e.Cancel = true;
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hwnd,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    protected override void OnClosed(EventArgs e)
    {
        ShowCursor();
        _gamepad.Dispose();

        _detailsToken?.Cancel();
        _detailsToken?.Dispose();
        _detailsToken = null;

        _achievementToken?.Cancel();
        _achievementToken?.Dispose();
        _achievementToken = null;
        Loc.Changed -= OnLanguageChangedAchievements;

        _favoriteToastTimer?.Stop();
        _favoriteToastTimer = null;

        _viewModel.Detach();
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        base.OnClosed(e);
    }
}
