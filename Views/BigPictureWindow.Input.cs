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

/// <summary>Keyboard and gamepad input, cursor hiding.</summary>
public partial class BigPictureWindow
{    private void OnPadCommand(PadCommand command)
    {
        // Any controller input is a signal to get the pointer out of the way.
        HideCursor();

        try
        {
            // The details panel is modal: the stick scrolls its text while the
            // covers, sections and grid stay put behind it.
            if (IsDetailsOpen)
            {
                switch (command)
                {
                    case PadCommand.Up:
                        ScrollDetails(-DetailsScrollStep);
                        break;

                    case PadCommand.Down:
                        ScrollDetails(DetailsScrollStep);
                        break;

                    case PadCommand.Details:
                    case PadCommand.Back:
                        CloseDetails();
                        break;
                }

                return;
            }

            switch (command)
            {
                case PadCommand.Left:
                    if (GenreBar.IsKeyboardFocusWithin)
                    {
                        MoveGenre(-1);
                    }
                    else
                    {
                        _viewModel.Move(-1);
                    }

                    break;

                case PadCommand.Right:
                    if (GenreBar.IsKeyboardFocusWithin)
                    {
                        MoveGenre(1);
                    }
                    else
                    {
                        _viewModel.Move(1);
                    }

                    break;

                case PadCommand.ToggleGrid:
                    ToggleGridView();
                    break;

                case PadCommand.GroupPrevious:
                    CycleGrouping(-1);
                    break;

                case PadCommand.GroupNext:
                    CycleGrouping(1);
                    break;

                case PadCommand.Down:
                    if (GenreBar.IsKeyboardFocusWithin)
                    {
                        FocusGames();
                    }
                    else if (_viewModel.IsGridMode)
                    {
                        MoveGridRows(1);
                    }

                    break;

                case PadCommand.Up:
                    if (GenreBar.IsKeyboardFocusWithin)
                    {
                        break;
                    }

                    if (_viewModel.IsGenreGrouping &&
                        (!_viewModel.IsGridMode || IsOnFirstGridRow()))
                    {
                        FocusGenreBar();
                    }
                    else if (_viewModel.IsGridMode)
                    {
                        MoveGridRows(-1);
                    }

                    break;

                case PadCommand.Play:
                    PlaySelected();
                    break;

                case PadCommand.Details:
                    ToggleDetails();
                    break;

                case PadCommand.Favorite:
                    ToggleFavorite();
                    break;

                case PadCommand.Menu:
                    NavigateRequested?.Invoke("Settings");
                    break;

                case PadCommand.Back:
                    ExitRequested?.Invoke(this, EventArgs.Empty);
                    break;
            }
        }
        catch
        {
            // A pad event must never take the window down.
        }
    }
    private void HideCursor()
    {
        if (_cursorHidden)
        {
            return;
        }

        _cursorHidden = true;
        Mouse.OverrideCursor = Cursors.None;
        _lastMousePosition = Mouse.GetPosition(this);
    }
    private void ShowCursor()
    {
        if (!_cursorHidden)
        {
            return;
        }

        _cursorHidden = false;
        Mouse.OverrideCursor = null;
    }
    private bool NavRateAllows(bool isRepeat)
    {
        var now = DateTime.UtcNow;
        if (isRepeat && now < _nextNavRepeatAt)
        {
            return false;
        }

        _nextNavRepeatAt = now.AddMilliseconds(130);
        return true;
    }
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // The details panel is modal: arrows scroll its text instead of the
        // covers, and section/launch keys do not leak through.
        if (IsDetailsOpen)
        {
            switch (e.Key)
            {
                case Key.Up:
                    e.Handled = true;
                    ScrollDetails(-DetailsScrollStep);
                    return;

                case Key.Down:
                    e.Handled = true;
                    ScrollDetails(DetailsScrollStep);
                    return;

                case Key.PageUp:
                    e.Handled = true;
                    ScrollDetails(-DetailsScrollPage);
                    return;

                case Key.PageDown:
                    e.Handled = true;
                    ScrollDetails(DetailsScrollPage);
                    return;

                case Key.Escape:
                case Key.Space:
                case Key.Enter:
                    e.Handled = true;
                    CloseDetails();
                    return;

                case Key.Left:
                case Key.Right:
                case Key.Q:
                case Key.E:
                    e.Handled = true;
                    return;
            }

            return;
        }

        // Arrows walk the genre chips while that bar has the focus.
        if (GenreBar.IsKeyboardFocusWithin)
        {
            switch (e.Key)
            {
                case Key.Left:
                    e.Handled = true;
                    if (NavRateAllows(e.IsRepeat)) MoveGenre(-1);
                    return;

                case Key.Right:
                    e.Handled = true;
                    if (NavRateAllows(e.IsRepeat)) MoveGenre(1);
                    return;

                case Key.Down:
                    e.Handled = true;
                    FocusGames();
                    return;

                case Key.Up:
                    e.Handled = true;
                    return;
            }
        }

        switch (e.Key)
        {
            case Key.Left:
                e.Handled = true;
                if (NavRateAllows(e.IsRepeat)) _viewModel.Move(-1);
                return;

            case Key.Right:
                e.Handled = true;
                if (NavRateAllows(e.IsRepeat)) _viewModel.Move(1);
                return;

            case Key.Up:
                if (_viewModel.IsGenreGrouping &&
                    (!_viewModel.IsGridMode || IsOnFirstGridRow()))
                {
                    e.Handled = true;
                    FocusGenreBar();
                    return;
                }

                if (_viewModel.IsGridMode)
                {
                    e.Handled = true;
                    if (NavRateAllows(e.IsRepeat)) MoveGridRows(-1);
                }

                return;

            case Key.Down:
                e.Handled = true;
                if (_viewModel.IsGridMode)
                {
                    if (NavRateAllows(e.IsRepeat)) MoveGridRows(1);
                }
                else
                {
                    EnterGrid();
                }

                return;

            case Key.Escape:
                e.Handled = true;

                if (_viewModel.IsGridMode)
                {
                    ExitGrid();
                }
                else
                {
                    ExitRequested?.Invoke(this, EventArgs.Empty);
                }

                return;

            case Key.Q:
                e.Handled = true;
                CycleGrouping(-1);
                return;

            case Key.E:
                e.Handled = true;
                CycleGrouping(1);
                return;

            case Key.F11:
                e.Handled = true;
                ExitRequested?.Invoke(this, EventArgs.Empty);
                return;

            case Key.Enter:
                e.Handled = true;
                PlaySelected();
                return;

            case Key.Space:
                e.Handled = true;
                ToggleDetails();
                return;
        }
    }
}
