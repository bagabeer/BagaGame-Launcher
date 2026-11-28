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

namespace BagaGame.ViewModels;

/// <summary>Grouping, filtering and genres.</summary>
public partial class MainViewModel
{    public async Task SetGroupingAsync(LibraryGrouping grouping)
    {
        if (_grouping == grouping)
        {
            return;
        }

        _grouping = grouping;
        OnPropertyChanged(nameof(Grouping));

        _view.GroupDescriptions.Clear();
        if (grouping != LibraryGrouping.None)
        {
            _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Game.Group)));
        }

        ApplyGroups();
        RefreshView();

        if (grouping == LibraryGrouping.Genre)
        {
            await LoadGenresAsync();
        }
    }
    private void ApplyGroups()
    {
        var series = _grouping == LibraryGrouping.Series
            ? LibraryGroupingHelper.BuildSeriesMap(Games)
            : null;

        foreach (var game in Games)
        {
            game.Group = _grouping switch
            {
                LibraryGrouping.Alphabet => LibraryGroupingHelper.AlphabetGroup(game.Title),
                LibraryGrouping.Genre => Loc.GenreName(_store.GetGenre(game.Id)),
                LibraryGrouping.Series => series!.TryGetValue(game.Id, out var name)
                    ? name
                    : LibraryGroupingHelper.NoSeries,
                _ => string.Empty,
            };
        }
    }
    private void RefreshView()
    {
        _view.Refresh();

        OnPropertyChanged(nameof(VisibleCount));
        OnPropertyChanged(nameof(VisibleCountText));
        OnPropertyChanged(nameof(HasVisibleGames));
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(IsNarrowed));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(LibrarySummary));
    }
    private bool FilterGame(object item)
    {
        if (item is not Game game)
        {
            return false;
        }

        if (FavoritesOnly && !game.IsFavorite)
        {
            return false;
        }

        if (!IsFiltered)
        {
            return true;
        }

        var query = _searchQuery.Trim();

        return Matches(game.Title) ||
               Matches(game.Source) ||
               Matches(game.Group) ||
               Matches(game.InstallPath);

        bool Matches(string? value)
            => !string.IsNullOrWhiteSpace(value) &&
               value.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
    }
    public Task EnsureGenresAsync() => LoadGenresAsync(showStatus: false);
    private int GroupRank(string? group) => _grouping switch
    {
        LibraryGrouping.Series when group == LibraryGroupingHelper.NoSeries => 1,
        LibraryGrouping.Genre when group == LibraryGroupingHelper.OtherGenre => 1,
        _ => 0,
    };
}
