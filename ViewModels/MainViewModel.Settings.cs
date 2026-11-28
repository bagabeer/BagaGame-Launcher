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

/// <summary>CPU boost and update checking.</summary>
public partial class MainViewModel
{    public void ResetPerformanceDefaults()
    {
        CpuMode = CpuOptimizationMode.Auto;
        GamePriority = GameProcessPriority.Normal;
        DisableEcoQos = false;
        LauncherBackground = false;
        TimerResolution = GameTimerResolution.Off;
    }
    private GameBoostSettings CreateBoostSettings()
        => new(
            _store.OptimizeGames,
            CpuMode,
            _store.GamePriority,
            _store.DisableEcoQos,
            _store.LauncherBackground,
            _store.TimerResolution,
            false);
    private string BuildCpuSummary()
    {
        var model = string.IsNullOrWhiteSpace(_cpuTopology.Model)
            ? "CPU"
            : _cpuTopology.Model;
        var logical = _cpuTopology.LogicalProcessors;

        if (_cpuTopology.IsHybrid)
        {
            var performance = _cpuTopology.Cores
                .Where(core => core.IsPerformance)
                .Select(core => (core.Group, core.CoreIndex))
                .Distinct()
                .Count();
            var efficiency = _cpuTopology.Cores
                .Where(core => !core.IsPerformance)
                .Select(core => (core.Group, core.CoreIndex))
                .Distinct()
                .Count();

            return Loc.Format(
                "Loc.Performance.CpuHybrid",
                model,
                performance,
                efficiency,
                logical);
        }

        if (_cpuTopology.CanSelectL3Domain)
        {
            return Loc.Format(
                "Loc.Performance.CpuCcd",
                model,
                _cpuTopology.PhysicalCores,
                _cpuTopology.L3Domains.Count,
                logical);
        }

        return Loc.Format(
            "Loc.Performance.CpuBasic",
            model,
            _cpuTopology.PhysicalCores,
            logical);
    }
    public async Task CheckForUpdatesAsync(bool force = false, bool revealDismissed = false)
    {
        if (!_store.CheckForUpdates || IsCheckingUpdate)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var last = _store.LastUpdateCheckUtc;

        if (!force && last > 0 && now - last < UpdateCacheSeconds)
        {
            RestoreKnownUpdate(revealDismissed);
            return;
        }

        IsCheckingUpdate = true;
        SetUpdateStatus("Loc.Update.Checking");

        try
        {
            var result = await _updates.CheckAsync(_lifetime.Token).ConfigureAwait(true);

            if (!result.Success)
            {
                SetUpdateStatus("Loc.Update.Failed");
                return;
            }

            _store.RecordUpdateCheck(
                result.Update?.Version ?? string.Empty,
                result.Update?.Url ?? string.Empty,
                now);

            RestoreKnownUpdate(revealDismissed);

            if (result.Update is null)
            {
                SetUpdateStatus("Loc.Update.UpToDate");
            }
            else if (HasUpdate)
            {
                SetUpdateStatus("Loc.Update.Available", result.Update.Version);
            }
            else
            {
                SetUpdateStatus("Loc.Update.Dismissed", result.Update.Version);
            }
        }
        catch (OperationCanceledException)
        {
            // The window is closing; the next launch checks again.
        }
        catch
        {
            SetUpdateStatus("Loc.Update.Failed");
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }
    public void DismissUpdate()
    {
        if (!HasUpdate)
        {
            return;
        }

        var version = _updateVersion;
        _store.DismissUpdate(version);

        _updateVersion = string.Empty;
        _updateUrl = string.Empty;
        HasUpdate = false;
        SetUpdateStatus("Loc.Update.Dismissed", version);

        OnPropertyChanged(nameof(UpdateVersionText));
        OnPropertyChanged(nameof(UpdateTipText));
        OnPropertyChanged(nameof(HasHiddenUpdate));
        OnPropertyChanged(nameof(UpdateDownloadText));
    }
    public void OpenUpdatePage()
    {
        if (!HasUpdate || string.IsNullOrWhiteSpace(_updateUrl))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _updateUrl,
                UseShellExecute = true,
            });
        }
        catch
        {
            SetStatus("Loc.Update.OpenFailed");
        }
    }
    public void OpenKnownUpdatePage()
    {
        var url = _store.LatestKnownUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            url = UpdateService.PageUrl;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch
        {
            SetStatus("Loc.Update.OpenFailed");
        }
    }
    private void RestoreKnownUpdate(bool ignoreDismissed = false)
    {
        var known = _store.LatestKnownVersion;
        var visible = UpdateService.IsNewer(known) &&
                      (ignoreDismissed ||
                       !string.Equals(
                           known,
                           _store.DismissedUpdateVersion,
                           StringComparison.OrdinalIgnoreCase));

        _updateVersion = visible ? known : string.Empty;
        _updateUrl = visible ? _store.LatestKnownUrl : string.Empty;

        if (visible && string.IsNullOrWhiteSpace(_updateUrl))
        {
            _updateUrl = UpdateService.PageUrl;
        }

        HasUpdate = visible;

        OnPropertyChanged(nameof(UpdateVersionText));
        OnPropertyChanged(nameof(UpdateTipText));
        OnPropertyChanged(nameof(HasHiddenUpdate));
        OnPropertyChanged(nameof(UpdateDownloadText));

        // A cached check already has an answer for Settings; leave a running
        // check's "Checking..." text alone.
        if (_updateStatusKey is null && _store.LastUpdateCheckUtc > 0)
        {
            if (visible)
            {
                SetUpdateStatus("Loc.Update.Available", _updateVersion);
            }
            else if (UpdateService.IsNewer(known))
            {
                SetUpdateStatus("Loc.Update.Dismissed", known);
            }
            else
            {
                SetUpdateStatus("Loc.Update.UpToDate");
            }
        }
    }
    private void SetUpdateStatus(string key, params object?[] args)
    {
        _updateStatusKey = key;
        _updateStatusArgs = args;
        UpdateStatusText = Loc.Format(key, args);
    }
    private void ClearUpdateStatus()
    {
        _updateStatusKey = null;
        _updateStatusArgs = null;
        UpdateStatusText = string.Empty;
    }
}
