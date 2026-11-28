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

/// <summary>Carousel, grid and genre navigation.</summary>
public partial class BigPictureWindow
{    private void UpdateHints(bool padConnected)
    {
        KeyboardHints.Visibility = padConnected ? Visibility.Collapsed : Visibility.Visible;
        PadHints.Visibility = padConnected ? Visibility.Visible : Visibility.Collapsed;
    }
    private void SelectCurrent()
    {
        if (_viewModel.SelectedGame is not { } game)
        {
            return;
        }

        if (_viewModel.IsGridMode)
        {
            GamesGrid.SelectedItem = game;
            GamesGrid.ScrollIntoView(game);
        }
        else
        {
            GamesList.SelectedItem = game;
            ScrollToSelection();
        }
    }
    private void GenreBar_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGenreSound ||
            !_viewModel.IsGenreGrouping ||
            GenreBar.SelectedItem is not GenreFilter filter)
        {
            return;
        }

        if (string.Equals(_lastGenreKey, filter.Genre, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lastGenreKey = filter.Genre;

        if (_ready)
        {
            UiSounds.PlayMove(_store.BigPictureSounds);
        }
    }
    private void GenrePrev_Click(object sender, RoutedEventArgs e) => MoveGenre(-1);
    private void GenreNext_Click(object sender, RoutedEventArgs e) => MoveGenre(1);
    private void MoveGenre(int direction)
    {
        // A genre change rebuilds the carousel, which re-selects the first game of
        // the new genre and would otherwise play a second "move" sound on top of
        // the one GenreBar_SelectionChanged already plays. Hold the flag until the
        // rebuilt list has settled its selection.
        _suppressGameSound = true;
        try
        {
            _viewModel.MoveGenre(direction);

            if (_viewModel.SelectedGenreFilter is { } filter)
            {
                GenreBar.SelectedItem = filter;
                GenreBar.ScrollIntoView(filter);
            }
        }
        finally
        {
            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => _suppressGameSound = false));
        }

        GenreBar.Focus();
    }
    private void FocusGenreBar()
    {
        if (GenreBar.Items.Count == 0)
        {
            return;
        }

        GenreBar.SelectedItem = _viewModel.SelectedGenreFilter;
        GenreBar.Focus();

        if (_viewModel.SelectedGenreFilter is { } filter)
        {
            GenreBar.ScrollIntoView(filter);
        }
    }
    private bool IsOnFirstGridRow()
    {
        if (_viewModel.SelectedGame is not { } game ||
            GamesGrid.ItemContainerGenerator.ContainerFromItem(game) is not ListBoxItem selected)
        {
            return true;
        }

        var top = selected.TranslatePoint(new Point(0, 0), GamesGrid).Y;

        foreach (var candidate in _viewModel.Games)
        {
            if (GamesGrid.ItemContainerGenerator.ContainerFromItem(candidate) is FrameworkElement item &&
                item.TranslatePoint(new Point(0, 0), GamesGrid).Y < top - 1)
            {
                return false;
            }
        }

        return true;
    }
    private void FocusGames()
    {
        if (_viewModel.IsGridMode)
        {
            GamesGrid.Focus();
        }
        else
        {
            GamesList.Focus();
        }
    }
    private void GroupPill_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingGroupPills || !IsLoaded ||
            sender is not FrameworkElement { Tag: string tag })
        {
            return;
        }

        var section = tag switch
        {
            "Alphabet" => BpSection.Alphabet,
            "Genre" => BpSection.Genre,
            "Favorites" => BpSection.Favorites,
            _ => BpSection.All,
        };

        try
        {
            ApplySection(section);
        }
        catch
        {
            // Switching a section must never take Big Picture down.
        }
    }
    private void CycleGrouping(int direction)
    {
        var index = Array.IndexOf(Sections, _viewModel.Section);
        if (index < 0)
        {
            index = 0;
        }

        var next = (index + direction + Sections.Length) % Sections.Length;

        try
        {
            ApplySection(Sections[next]);
        }
        catch
        {
            // Keep the previous section if the switch failed.
        }
    }
    private void ApplySection(BpSection section)
    {
        var previous = _viewModel.Section;

        _suppressGenreSound = true;
        try
        {
            _viewModel.SetSection(section);
        }
        finally
        {
            _suppressGenreSound = false;
        }

        // The rebuilt chip list must not replay a sound on its own.
        _lastGenreKey = _viewModel.SelectedGenreFilter?.Genre;

        if (_ready && previous != _viewModel.Section)
        {
            UiSounds.PlayMove(_store.BigPictureSounds);
        }

        SyncGroupPills();
        SelectCurrent();
    }
    private void SyncGroupPills()
    {
        var section = _viewModel.Section;

        _syncingGroupPills = true;
        try
        {
            BpGroupAllButton.IsChecked = section == BpSection.All;
            BpGroupAlphaButton.IsChecked = section == BpSection.Alphabet;
            BpGroupGenreButton.IsChecked = section == BpSection.Genre;
            BpGroupFavoritesButton.IsChecked = section == BpSection.Favorites;
        }
        finally
        {
            _syncingGroupPills = false;
        }
    }
    private void ToggleGridView()
    {
        if (DetailsOverlay.Visibility == Visibility.Visible)
        {
            return;
        }

        if (_viewModel.IsGridMode)
        {
            ExitGrid();
        }
        else
        {
            EnterGrid();
        }
    }
    private void EnterGrid()
    {
        if (DetailsOverlay.Visibility == Visibility.Visible || _viewModel.IsGridMode)
        {
            return;
        }

        _viewModel.IsGridMode = true;

        // The list is laid out only after the trigger made it visible.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            GamesGrid.SelectedItem = _viewModel.SelectedGame;
            GamesGrid.Focus();
            if (_viewModel.SelectedGame is { } game)
            {
                GamesGrid.ScrollIntoView(game);
            }
        }), DispatcherPriority.Loaded);
    }
    private void ExitGrid()
    {
        if (!_viewModel.IsGridMode)
        {
            return;
        }

        _viewModel.IsGridMode = false;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            GamesList.SelectedItem = _viewModel.SelectedGame;
            GamesList.UpdateLayout();
            ScrollToSelection();
            FocusGames();
        }), DispatcherPriority.Loaded);
    }
    private void MoveGridRows(int direction)
    {
        if (_viewModel.SelectedGame is not { } current ||
            GamesGrid.ItemContainerGenerator.ContainerFromItem(current) is not ListBoxItem currentItem)
        {
            return;
        }

        var origin = currentItem.TranslatePoint(new Point(0, 0), GamesGrid);
        var centerX = origin.X + currentItem.ActualWidth / 2;

        Game? best = null;
        var bestRowDistance = double.MaxValue;
        var bestColumnDistance = double.MaxValue;

        foreach (var game in _viewModel.Games)
        {
            if (ReferenceEquals(game, current) ||
                GamesGrid.ItemContainerGenerator.ContainerFromItem(game) is not ListBoxItem item)
            {
                continue;
            }

            var position = item.TranslatePoint(new Point(0, 0), GamesGrid);
            var rowDistance = position.Y - origin.Y;

            if (direction > 0 ? rowDistance <= 1 : rowDistance >= -1)
            {
                continue;
            }

            rowDistance = Math.Abs(rowDistance);
            var columnDistance = Math.Abs(position.X + item.ActualWidth / 2 - centerX);

            if (rowDistance < bestRowDistance - 0.5 ||
                (Math.Abs(rowDistance - bestRowDistance) <= 0.5 &&
                 columnDistance < bestColumnDistance))
            {
                best = game;
                bestRowDistance = rowDistance;
                bestColumnDistance = columnDistance;
            }
        }

        if (best is not null)
        {
            _viewModel.SelectedGame = best;
            GamesGrid.ScrollIntoView(best);
        }
    }
    private void GamesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_viewModel.IsGridMode)
        {
            return;
        }

        if (_viewModel.SelectedGame is { } game)
        {
            GamesGrid.ScrollIntoView(game);
        }

        if (GamesGrid.SelectedItem is Game selected)
        {
            if (_ready && !_suppressGameSound && !ReferenceEquals(_lastTickGame, selected))
            {
                UiSounds.PlayMove(_store.BigPictureSounds);
            }

            _lastTickGame = selected;
        }
    }
    private void ScrollToSelection()
    {
        if (GamesList.SelectedItem is { } item)
        {
            // ScrollIntoView also works while the item container is still
            // virtualized; ContainerFromItem would be null there.
            GamesList.ScrollIntoView(item);
        }
    }
    private void GamesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // While the compact grid is shown it owns the focus, sound and scroll.
        if (_viewModel.IsGridMode || GamesList.SelectedItem is not Game game)
        {
            return;
        }

        ScrollToSelection();

        if (_ready && !_suppressGameSound && !ReferenceEquals(_lastTickGame, game))
        {
            UiSounds.PlayMove(_store.BigPictureSounds);
        }

        _lastTickGame = game;
    }
    private void OnGamesListMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0)
        {
            return;
        }

        _viewModel.Move(e.Delta > 0 ? -1 : 1);
        e.Handled = true;
    }
}
