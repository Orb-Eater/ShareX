#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

#nullable enable

using Avalonia.Threading;
using ShareX.HelpersLib;
using ShareX.ScreenCaptureLib;
using ShareX.ScreenCaptureLib.Presentation.RegionCapture;
using SkiaSharp;
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX;

/// <summary>
/// Single application-host owner for idle startup warmup (including tray-only startup).
/// Uses default/inert inputs, yields immediately to user capture/recording/shutdown, and retains zero idle capture windows.
/// </summary>
internal static class StartupWarmupCoordinator
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(2);
    private static readonly object Sync = new();
    private static CancellationTokenSource? _cts;
    private static bool _scheduled;

    private static int _warmupCompletedCount;
    private static int _warmupSkippedCount;

    internal static int WarmupCompletedCount => Volatile.Read(ref _warmupCompletedCount);
    internal static int WarmupSkippedCount => Volatile.Read(ref _warmupSkippedCount);

    internal static void Schedule()
    {
        CancellationTokenSource cts;
        lock (Sync)
        {
            if (_scheduled || ApplicationLifecycle.IsClosing)
            {
                return;
            }

            _scheduled = true;
            cts = new CancellationTokenSource();
            _cts = cts;
        }

        _ = RunAfterDelayAsync(cts, StartupDelay);
    }

    internal static void Cancel()
    {
        CancellationTokenSource? cts;
        lock (Sync)
        {
            cts = _cts;
            _cts = null;
        }

        if (cts != null)
        {
            // Cancel only; RunAfterDelayAsync's finally disposes cts once no caller is still awaiting it.
            try { cts.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }
    }

    internal static void ResetForTesting()
    {
        Cancel();
        lock (Sync)
        {
            _scheduled = false;
        }
        Volatile.Write(ref _warmupCompletedCount, 0);
        Volatile.Write(ref _warmupSkippedCount, 0);
    }

    private static bool ShouldSkipOffUi(CancellationToken token) =>
        token.IsCancellationRequested ||
        ApplicationLifecycle.IsClosing ||
        RegionCaptureIntegration.HasUserCaptureActivity ||
        RegionCaptureIntegration.IsCaptureInFlight ||
        RegionCaptureIntegration.ActiveWindowCount > 0 ||
        TaskManager.IsBusySnapshot ||
        ScreenRecordManager.IsRecording;

    private static bool ShouldSkipOnUi(CancellationToken token) =>
        ShouldSkipOffUi(token) || TaskManager.IsBusy;

    private static async Task RunAfterDelayAsync(CancellationTokenSource cts, TimeSpan delay)
    {
        CancellationToken token = cts.Token;
        try
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _warmupSkippedCount);
                return;
            }

            await ExecuteWarmupAsync(token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            DebugHelper.WriteException(e, "Startup warm-up failed.");
        }
        finally
        {
            lock (Sync)
            {
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                }
            }

            cts.Dispose();
        }
    }

    internal static async Task ExecuteWarmupAsync(CancellationToken token)
    {
        if (ShouldSkipOffUi(token))
        {
            Interlocked.Increment(ref _warmupSkippedCount);
            return;
        }

        long start = Stopwatch.GetTimestamp();

        // Off-UI-thread warmups: 1x1 GDI capture, M5 DXGI device warm, and M3 representative premultiplied PNG warm.
        bool offUiCompleted = await Task.Run(() =>
        {
            if (ShouldSkipOffUi(token)) return false;

            try
            {
                CaptureHelpers.GetScreenBounds();
                WindowsImageInterop.Capture(new Rectangle(0, 0, 1, 1))?.Dispose();
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e, "Screen capture warm-up failed.");
            }

            if (ShouldSkipOffUi(token)) return false;

            try
            {
                if (OperatingSystem.IsWindows())
                {
                    DxgiDesktopCapturer.WarmUpDevice();
                }
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e, "DXGI device warm-up failed.");
            }

            if (ShouldSkipOffUi(token)) return false;

            WarmUpPngEncoderInert();
            return !ShouldSkipOffUi(token);
        }, CancellationToken.None).ConfigureAwait(false);

        if (!offUiCompleted || ShouldSkipOffUi(token))
        {
            Interlocked.Increment(ref _warmupSkippedCount);
            return;
        }

        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ShouldSkipOnUi(token))
                {
                    Interlocked.Increment(ref _warmupSkippedCount);
                    return;
                }

                // Stock disposable 64x64 default-options workspace warmup; closed and disposed immediately (zero retained windows).
                RegionCaptureIntegration.WarmUp();
                Interlocked.Increment(ref _warmupCompletedCount);
                DebugHelper.WriteLine($"Region capture warm-up: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms");
                IdleMemoryCoordinator.Schedule();
            }, DispatcherPriority.ApplicationIdle);
        }
        catch (Exception e)
        {
            DebugHelper.WriteException(e, "Region capture UI warm-up failed.");
        }
    }

    /// <summary>
    /// Exercises both <see cref="SkiaImageHelpers.IsImageTransparent"/> and <see cref="FastPngWriter.WriteOpaque"/>
    /// once with a tiny inert premultiplied opaque bitmap without touching settings, clipboard, or disk.
    /// </summary>
    internal static void WarmUpPngEncoderInert()
    {
        try
        {
            using SKBitmap inert = new(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul));
            inert.Erase(new SKColor(48, 96, 144, 255));
            using MemoryStream ms = new(2048);
            SkiaImageHelpers.SavePNG(inert, ms, PNGBitDepth.Default, long.MaxValue);
        }
        catch (Exception e)
        {
            DebugHelper.WriteException(e, "PNG encoder warm-up failed.");
        }
    }
}
