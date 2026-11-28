using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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

namespace BagaGame;

/// <summary>Cover picker, SGDB search and crop editor.</summary>
public partial class MainWindow
{    private async void ReassignGameFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not Game game)
        {
            return;
        }

        var folder = FolderPicker.Pick(this, Loc.T("Loc.Dialog.GameFolder"), game.InstallPath);
        if (folder is null)
        {
            return;
        }

        await _viewModel.ReassignGameFolderAsync(game, folder);
    }
    private void ChangeCover_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is Game game)
        {
            OpenCoverPicker(game);
        }
    }
    private void CoverBadge_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if ((sender as FrameworkElement)?.DataContext is Game game)
        {
            OpenCoverPicker(game);
        }
    }
    private void OpenCoverPicker(Game game)
    {
        _coverTarget = game;
        _heroMode = false;
        _cropSource = null;
        CoverModePosterButton.IsChecked = true;
        CoverTitle.Text = $"{Loc.T("Loc.Cover.Title")} · {game.Title}";
        CoverSearchBox.Text = game.Title;
        CoverCropPanel.Visibility = Visibility.Collapsed;
        CoverGalleryPanel.Visibility = Visibility.Visible;
        CoverGalleryHeroPanel.Visibility = Visibility.Collapsed;
        CoverSearchRow.Visibility = Visibility.Visible;
        CoverTitle.Visibility = Visibility.Visible;
        CropPreviewImage.Source = null;
        ResetCropTransform();
        _viewModel.CoverResults.Clear();
        _viewModel.HeroResults.Clear();
        _viewModel.CoverStatusText = string.Empty;

        CoverOverlay.Visibility = Visibility.Visible;
        UpdateCoverSourceUi();

        if (_viewModel.IsSteamGridDbConfigured)
        {
            _ = _viewModel.SearchCoversAsync(game, game.Title);
            CoverSearchBox.Focus();
            CoverSearchBox.CaretIndex = CoverSearchBox.Text.Length;
        }
    }
    private void CoverMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded ||
            (sender as FrameworkElement)?.Tag is not string tag)
        {
            return;
        }

        var hero = string.Equals(tag, "Hero", StringComparison.OrdinalIgnoreCase);
        if (_heroMode == hero)
        {
            return;
        }

        _heroMode = hero;

        if (_coverTarget is null)
        {
            return;
        }

        CoverTitle.Text =
            $"{Loc.T(_heroMode ? "Loc.Cover.HeroTitle" : "Loc.Cover.Title")} · {_coverTarget.Title}";
        _viewModel.CoverResults.Clear();
        _viewModel.HeroResults.Clear();
        _viewModel.CoverStatusText = string.Empty;
        UpdateCoverSourceUi();

        if (_viewModel.IsSteamGridDbConfigured)
        {
            _ = SearchCoversAsync();
        }
    }
    private void UpdateCoverSourceUi()
    {
        var configured = _viewModel.IsSteamGridDbConfigured;
        var cropping = CoverCropPanel.Visibility == Visibility.Visible;

        CoverModeSwitch.Visibility = cropping ? Visibility.Collapsed : Visibility.Visible;
        CoverSearchField.Visibility = configured && !cropping ? Visibility.Visible : Visibility.Collapsed;
        CoverSearchBox.Visibility = configured && !cropping ? Visibility.Visible : Visibility.Collapsed;
        CoverSearchButton.Visibility = configured && !cropping ? Visibility.Visible : Visibility.Collapsed;
        SgdbHintPanel.Visibility = configured || cropping ? Visibility.Collapsed : Visibility.Visible;

        if (cropping)
        {
            CoverGalleryPanel.Visibility = Visibility.Collapsed;
            CoverGalleryHeroPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            CoverGalleryPanel.Visibility =
                configured && !_heroMode ? Visibility.Visible : Visibility.Collapsed;
            CoverGalleryHeroPanel.Visibility =
                configured && _heroMode ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    private void OpenSgdbSettings_Click(object sender, RoutedEventArgs e)
    {
        CloseCoverOverlay();
        SettingsNav.IsChecked = true;
        SteamGridDbKeyBox.Focus();
    }
    private async void CoverSearch_Click(object sender, RoutedEventArgs e)
        => await SearchCoversAsync();
    private async void CoverSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SearchCoversAsync();
        }
    }
    private async Task SearchCoversAsync()
    {
        if (_coverTarget is null)
        {
            return;
        }

        if (_heroMode)
        {
            await _viewModel.SearchHeroesAsync(_coverTarget, CoverSearchBox.Text);
        }
        else
        {
            await _viewModel.SearchCoversAsync(_coverTarget, CoverSearchBox.Text);
        }
    }
    private async void CoverCandidate_Click(object sender, RoutedEventArgs e)
    {
        if (_coverTarget is null ||
            (sender as FrameworkElement)?.Tag is not CoverCandidate candidate)
        {
            return;
        }

        var applied = _heroMode
            ? await _viewModel.ApplyHeroAsync(_coverTarget, candidate)
            : await _viewModel.ApplyCoverAsync(_coverTarget, candidate);

        if (applied)
        {
            CloseCoverOverlay();
        }
    }
    private void UploadCover_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Loc.Cover.Upload"),
            Filter = Loc.T("Loc.Cover.FileFilter"),
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var image = CoverImage.LoadFile(dialog.FileName);
        if (image is null)
        {
            _viewModel.CoverStatusText = Loc.T("Loc.Cover.UploadFailed");
            return;
        }

        _cropSource = image;
        CropPreviewImage.Source = image;
        ResetCropTransform();
        ConfigureCropViewport(_heroMode);

        CropTitleText.Text = Loc.T(
            _heroMode ? "Loc.Cover.HeroCropTitle" : "Loc.Cover.CropTitle");
        CropHintText.Text = Loc.T(
            _heroMode ? "Loc.Cover.HeroCropHint" : "Loc.Cover.CropHint");

        CoverGalleryPanel.Visibility = Visibility.Collapsed;
        CoverGalleryHeroPanel.Visibility = Visibility.Collapsed;
        CoverCropPanel.Visibility = Visibility.Visible;
        CoverSearchRow.Visibility = Visibility.Collapsed;
        CoverModeSwitch.Visibility = Visibility.Collapsed;
        CoverTitle.Visibility = Visibility.Collapsed;
        SgdbHintPanel.Visibility = Visibility.Collapsed;
        _viewModel.CoverStatusText = string.Empty;
    }
    private void ConfigureCropViewport(bool hero)
    {
        var width = hero ? 620d : 280d;
        var height = hero ? 200d : 420d;

        CropViewport.Width = width;
        CropViewport.Height = height;
        CropPreviewImage.Width = width;
        CropPreviewImage.Height = height;
        CropClip.Rect = new Rect(0, 0, width, height);
    }
    private void CoverCropBack_Click(object sender, RoutedEventArgs e) => ShowCoverGallery();
    private void ShowCoverGallery()
    {
        _cropSource = null;
        CropPreviewImage.Source = null;
        CoverCropPanel.Visibility = Visibility.Collapsed;
        CoverSearchRow.Visibility = Visibility.Visible;
        CoverTitle.Visibility = Visibility.Visible;
        UpdateCoverSourceUi();
    }
    private void CoverCropSave_Click(object sender, RoutedEventArgs e)
    {
        if (_coverTarget is null || _cropSource is null)
        {
            return;
        }

        var width = CropViewport.ActualWidth > 0 ? CropViewport.ActualWidth : CropViewport.Width;
        var height = CropViewport.ActualHeight > 0 ? CropViewport.ActualHeight : CropViewport.Height;

        var applied = _heroMode
            ? _viewModel.ApplyCustomHero(
                _coverTarget,
                _cropSource,
                _cropZoom,
                CropOffset.X,
                CropOffset.Y,
                width,
                height)
            : _viewModel.ApplyCustomCover(
                _coverTarget,
                _cropSource,
                _cropZoom,
                CropOffset.X,
                CropOffset.Y,
                width,
                height);

        if (applied)
        {
            CloseCoverOverlay();
        }
    }
    private async void CoverReset_Click(object sender, RoutedEventArgs e)
    {
        if (_coverTarget is null)
        {
            return;
        }

        if (_heroMode)
        {
            _viewModel.ResetHero(_coverTarget);
        }
        else
        {
            await _viewModel.ResetCoverAsync(_coverTarget);
        }

        CloseCoverOverlay();
    }
    private void CoverOverlayCancel_Click(object sender, RoutedEventArgs e) => CloseCoverOverlay();
    private void CoverOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, CoverOverlay))
        {
            CloseCoverOverlay();
        }
    }
    private void CloseCoverOverlay()
    {
        CoverOverlay.Visibility = Visibility.Collapsed;
        CoverCropPanel.Visibility = Visibility.Collapsed;
        CoverGalleryPanel.Visibility = Visibility.Visible;
        CoverGalleryHeroPanel.Visibility = Visibility.Collapsed;
        CoverModeSwitch.Visibility = Visibility.Visible;
        CoverSearchRow.Visibility = Visibility.Visible;
        CoverTitle.Visibility = Visibility.Visible;
        CropPreviewImage.Source = null;
        _coverTarget = null;
        _heroMode = false;
        CoverModePosterButton.IsChecked = true;
        _cropSource = null;
        _cropDragging = false;
        _viewModel.CoverResults.Clear();
        _viewModel.HeroResults.Clear();
        _viewModel.CoverStatusText = string.Empty;
    }
    private void ResetCropTransform()
    {
        _cropZoom = 1;
        CropScale.ScaleX = 1;
        CropScale.ScaleY = 1;
        CropOffset.X = 0;
        CropOffset.Y = 0;
    }
    private void CropViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_cropSource is null)
        {
            return;
        }

        _cropDragging = true;
        _cropDragStart = e.GetPosition(CropViewport);
        _cropStartX = CropOffset.X;
        _cropStartY = CropOffset.Y;
        CropViewport.CaptureMouse();
        e.Handled = true;
    }
    private void CropViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_cropDragging || _cropSource is null)
        {
            return;
        }

        var point = e.GetPosition(CropViewport);
        CropOffset.X = _cropStartX + (point.X - _cropDragStart.X);
        CropOffset.Y = _cropStartY + (point.Y - _cropDragStart.Y);
        ClampCropOffsets();
    }
    private void CropViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_cropDragging)
        {
            return;
        }

        _cropDragging = false;
        CropViewport.ReleaseMouseCapture();
        e.Handled = true;
    }
    private void CropViewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_cropSource is null)
        {
            return;
        }

        _cropZoom = Clamp(_cropZoom + (e.Delta > 0 ? 0.1 : -0.1), 1, 4);
        CropScale.ScaleX = _cropZoom;
        CropScale.ScaleY = _cropZoom;
        ClampCropOffsets();
        e.Handled = true;
    }
    private void ClampCropOffsets()
    {
        if (_cropSource is null)
        {
            return;
        }

        var viewportWidth = CropViewport.ActualWidth > 0
            ? CropViewport.ActualWidth
            : CropViewport.Width;
        var viewportHeight = CropViewport.ActualHeight > 0
            ? CropViewport.ActualHeight
            : CropViewport.Height;

        var baseScale = Math.Max(
            viewportWidth / _cropSource.PixelWidth,
            viewportHeight / _cropSource.PixelHeight);
        var scale = baseScale * _cropZoom;

        var maxX = Math.Max(0, (_cropSource.PixelWidth * scale - viewportWidth) / 2);
        var maxY = Math.Max(0, (_cropSource.PixelHeight * scale - viewportHeight) / 2);

        CropOffset.X = Clamp(CropOffset.X, -maxX, maxX);
        CropOffset.Y = Clamp(CropOffset.Y, -maxY, maxY);
    }
    private static double Clamp(double value, double min, double max)
        => value < min ? min : value > max ? max : value;
}
