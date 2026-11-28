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

/// <summary>Details panel, play, favorite toast and intro.</summary>
public partial class BigPictureWindow
{    private void Play_Click(object sender, RoutedEventArgs e) => PlaySelected();
    private void PlaySelected()
    {
        if (_viewModel.SelectedGame is { } game)
        {
            PlayRequested?.Invoke(game);
        }
    }
    private void Details_Click(object sender, RoutedEventArgs e) => ToggleDetails();
    private void ToggleDetails()
    {
        if (IsDetailsOpen)
        {
            CloseDetails();
            return;
        }

        // A fresh panel always starts at the top of the text.
        DetailsOverlay.Visibility = Visibility.Visible;
        DetailsScroll.ScrollToTop();
        DetailsScroll.Focus();
    }
    private void CloseDetails()
    {
        DetailsOverlay.Visibility = Visibility.Collapsed;
        FocusGames();
    }
    private void CloseDetails_Click(object sender, RoutedEventArgs e) => CloseDetails();
    private bool IsDetailsOpen => DetailsOverlay.Visibility == Visibility.Visible;
    private void ScrollDetails(double delta)
    {
        DetailsScroll.ScrollToVerticalOffset(DetailsScroll.VerticalOffset + delta);
    }
    private void ToggleFavorite()
    {
        if (DetailsOverlay.Visibility == Visibility.Visible)
        {
            return;
        }

        if (_viewModel.ToggleFavorite() is not { } added)
        {
            return;
        }

        if (added)
        {
            UiSounds.PlayFavoriteAdd(_store.BigPictureSounds);
        }
        else
        {
            UiSounds.PlayFavoriteRemove(_store.BigPictureSounds);
        }

        ShowFavoriteToast(added);

        if (_viewModel.Section == BpSection.Favorites)
        {
            SelectCurrent();
        }
    }
    private void ShowFavoriteToast(bool added)
    {
        _favoriteToastTimer?.Stop();
        _favoriteToastTimer = null;

        var version = ++_favoriteToastVersion;

        FavoriteToastText.Text = Loc.T(added
            ? "Loc.BP.Toast.FavoriteAdded"
            : "Loc.BP.Toast.FavoriteRemoved");

        FavoriteToastAddedIcon.Visibility = added ? Visibility.Visible : Visibility.Collapsed;
        FavoriteToastRemovedIcon.Visibility = added ? Visibility.Collapsed : Visibility.Visible;

        FavoriteToast.BeginAnimation(OpacityProperty, null);
        FavoriteToast.Opacity = 0;
        FavoriteToast.Visibility = Visibility.Visible;

        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        FavoriteToast.BeginAnimation(OpacityProperty, fadeIn);

        _favoriteToastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _favoriteToastTimer.Tick += (_, _) =>
        {
            _favoriteToastTimer?.Stop();
            _favoriteToastTimer = null;

            if (version != _favoriteToastVersion)
            {
                return;
            }

            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(320))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            };

            fadeOut.Completed += (_, _) =>
            {
                if (version == _favoriteToastVersion)
                {
                    FavoriteToast.Visibility = Visibility.Collapsed;
                }
            };

            FavoriteToast.BeginAnimation(OpacityProperty, fadeOut);
        };

        _favoriteToastTimer.Start();
    }
    private void DetailsOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, DetailsOverlay))
        {
            CloseDetails();
        }
    }
    private void Settings_Click(object sender, RoutedEventArgs e) => NavigateRequested?.Invoke("Settings");
    private void PlayIntro()
    {
        IntroLogo.Visibility = Visibility.Visible;

        // The overlay is opaque from the first frame: the library behind it
        // must never be visible before the logo animation ends.
        IntroLogo.Opacity = 1;
        IntroLogoScale.ScaleX = 0.9;
        IntroLogoScale.ScaleY = 0.9;

        var zoom = new DoubleAnimation(0.9, 1, TimeSpan.FromMilliseconds(380))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        IntroLogoScale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
        IntroLogoScale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);

        _introTimer?.Stop();
        _introTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _introTimer.Tick += (_, _) =>
        {
            _introTimer?.Stop();
            _introTimer = null;

            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(320))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            };

            fadeOut.Completed += (_, _) =>
            {
                IntroLogo.Visibility = Visibility.Collapsed;
                IntroLogo.Opacity = 0;
            };

            IntroLogo.BeginAnimation(OpacityProperty, fadeOut);
        };

        _introTimer.Start();
    }
}
