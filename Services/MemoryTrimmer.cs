using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace BagaGame.Services;

/// <summary>
/// Keeps the launcher's working set from creeping up over time. WPF and the
/// cover cache can leave large heap segments and stale page-cache memory mapped
/// even after they stop being used, which is what pushes the Task Manager number
/// far above the memory the app actually needs. Once a minute, when that number
/// grows past the threshold, the process reclaims the managed heap and hands
/// unused pages back to the OS.
/// </summary>
public sealed class MemoryTrimmer : IDisposable
{
    private const long ThresholdBytes = 400L * 1024 * 1024;

    private readonly Timer _timer;

    public MemoryTrimmer()
    {
        _timer = new Timer(
            _ => Trim(),
            state: null,
            dueTime: TimeSpan.FromSeconds(60),
            period: TimeSpan.FromSeconds(45));
    }

    public void Dispose() => _timer.Dispose();

    private static void Trim()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            if (process.WorkingSet64 < ThresholdBytes)
            {
                return;
            }

            // Reclaim the managed heap first (the cover cache holds many frozen
            // bitmaps), then let the OS drop the pages the process no longer
            // touches. This trims the working set, not the committed memory.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            SetProcessWorkingSetSize(process.Handle, (IntPtr)(-1), (IntPtr)(-1));
        }
        catch
        {
            // Best effort only; a trim must never disturb the launcher.
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);
}
