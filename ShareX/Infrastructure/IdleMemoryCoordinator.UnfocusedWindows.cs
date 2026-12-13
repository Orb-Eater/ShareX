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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ShareX.HelpersLib;
using ShareX.ScreenCaptureLib;
using ShareX.ScreenCaptureLib.Presentation.RegionCapture;
using SkiaSharp;
using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX;

internal static partial class IdleMemoryCoordinator
{
    // Wait this long with all ShareX windows unfocused before releasing working-set memory while one or more windows
    // remain open in the background (e.g., forgotten MainWindow, preview, or editor window).
    internal const int DefaultUnfocusedWindowReleaseDelayMilliseconds = 30_000;

    internal static int UnfocusedWindowReleaseDelayMilliseconds { get; set; } = DefaultUnfocusedWindowReleaseDelayMilliseconds;
    internal static int UnfocusedWindowPageOutCount => Volatile.Read(ref _unfocusedWindowPageOutCount);
    internal static bool HasPagedOutMemory => Volatile.Read(ref _pagedOut) != null;

    private static readonly ConditionalWeakTable<Window, WindowFocusSubscription> WindowFocusSubscriptions = new();
    private static CancellationTokenSource? _unfocusedReleaseCts;
    private static long _unfocusedReleaseTicket;
    private static long _lastPagedOutTicket;
    private static int _unfocusedCheckQueued;
    private static int _unfocusedWindowPageOutCount;
    private static bool _unfocusedFullscreenSeen;
    private static long? _unfocusedFullscreenGoneAt;
    private static int _unfocusedMouseHookRetryAttempt;

    private sealed class WindowFocusSubscription
    {
        public EventHandler? ActivatedHandler;
        public EventHandler? DeactivatedHandler;
    }

    private static bool IsCaptureOverlayOrToast(Window window) => window.GetType().Name is
        "RegionCaptureWindow" or "RegionCaptureTransparentWindow" or "ScrollingCaptureRegionWindow" or "NotificationWindow";

    private static void AttachWindowFocusHandlers(Window window)
    {
        if (ReferenceEquals(window, _activeJanitorWindow) ||
            RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window) ||
            IsCaptureOverlayOrToast(window))
        {
            return;
        }

        if (WindowFocusSubscriptions.TryGetValue(window, out _))
        {
            return;
        }

        WindowFocusSubscription sub = new();
        sub.ActivatedHandler = (_, _) => OnTrackedWindowActivated(window);
        sub.DeactivatedHandler = (_, _) => OnTrackedWindowDeactivated(window);
        WindowFocusSubscriptions.Add(window, sub);
        window.Activated += sub.ActivatedHandler;
        window.Deactivated += sub.DeactivatedHandler;
    }

    private static void DetachWindowFocusHandlers(Window window)
    {
        if (WindowFocusSubscriptions.TryGetValue(window, out WindowFocusSubscription? sub))
        {
            if (sub.ActivatedHandler != null) window.Activated -= sub.ActivatedHandler;
            if (sub.DeactivatedHandler != null) window.Deactivated -= sub.DeactivatedHandler;
            WindowFocusSubscriptions.Remove(window);
        }
    }

    private static void OnTrackedWindowActivated(Window window)
    {
        if (ReferenceEquals(window, _activeJanitorWindow) ||
            RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window) ||
            IsCaptureOverlayOrToast(window) ||
            Volatile.Read(ref _shutdown) != 0 ||
            ApplicationLifecycle.IsClosing)
        {
            return;
        }

        CancelUnfocusedWindowMonitors();
        OnWindowActivityForAutoHide();

        // Always mark non-capture activity when a normal ShareX window takes focus (even if MainWindowIntegration.Activate
        // already called Wake() and cleared _pagedOut beforehand), cancelling any pending deferred tidy or drift monitor
        // and prefetching any paged-out pages back into standby RAM in bulk.
        NotifyOtherActivity();
    }

    private static void OnTrackedWindowDeactivated(Window window)
    {
        if (ReferenceEquals(window, _activeJanitorWindow) ||
            RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window) ||
            IsCaptureOverlayOrToast(window) ||
            Volatile.Read(ref _shutdown) != 0 ||
            ApplicationLifecycle.IsClosing)
        {
            return;
        }

        // Only consider unfocused-window timers when a visible non-maintenance ShareX window remains open.
        // Hiding/closing the last window must NOT bump _ticket or interfere with CaptureBase's HideToTray + NotifyActivity.
        QueueUnfocusedWindowCheck();
    }

    private static void QueueUnfocusedWindowCheck()
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        if (Interlocked.Exchange(ref _unfocusedCheckQueued, 1) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _unfocusedCheckQueued, 0);
            EvaluateUnfocusedWindowsOnUi();
        }, DispatcherPriority.Background);
    }

    private static void EvaluateUnfocusedWindowsOnUi()
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        if (AnyWindowActive() ||
            !HasVisibleNonMaintenanceWindow() ||
            RegionCaptureIntegration.IsCaptureInFlight ||
            RegionCaptureIntegration.ActiveWindowCount > 0 ||
            TaskManager.IsBusy ||
            ScreenRecordManager.IsRecording)
        {
            CancelUnfocusedWindowMonitors();
            return;
        }

        long ticket = Volatile.Read(ref _ticket);

        // If the primary release already deferred for fullscreen/mouse-hook on this ticket, let that deferral
        // own the 45 s post-fullscreen settle and page-out rather than arming a competing unfocused timer.
        if (!Volatile.Read(ref _tidyDeferred) && !IsAlreadyPagedOutForTicket(ticket))
        {
            ArmUnfocusedReleaseTimer(ticket, Math.Max(0, UnfocusedWindowReleaseDelayMilliseconds), resetState: true);
        }

        EvaluateAutoHideTimerOnUi(ticket);
    }

    private static bool IsAlreadyPagedOutForTicket(long ticket) =>
        Volatile.Read(ref _pagedOut) != null && Volatile.Read(ref _lastPagedOutTicket) == ticket;

    private static bool HasVisibleNonMaintenanceWindow()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        foreach (Window window in desktop.Windows)
        {
            if (ReferenceEquals(window, _activeJanitorWindow)) continue;
            if (!window.IsVisible || RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window)) continue;
            if (IsCaptureOverlayOrToast(window)) continue;
            return true;
        }

        return false;
    }

    private static void ArmUnfocusedReleaseTimer(long ticket, int delayMs, bool resetState)
    {
        CancellationTokenSource? previous = null;
        CancellationTokenSource cts;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing ||
                ticket != Volatile.Read(ref _ticket))
            {
                return;
            }

            if (resetState && _unfocusedReleaseCts != null && _unfocusedReleaseTicket == ticket)
            {
                return;
            }

            if (resetState)
            {
                _unfocusedFullscreenSeen = false;
                _unfocusedFullscreenGoneAt = null;
                _unfocusedMouseHookRetryAttempt = 0;
            }

            cts = new CancellationTokenSource();
            previous = _unfocusedReleaseCts;
            _unfocusedReleaseCts = cts;
            _unfocusedReleaseTicket = ticket;
        }

        CancelQuietly(previous);
        _ = RunUnfocusedWindowReleaseAsync(ticket, cts, delayMs);
    }

    private static async Task RunUnfocusedWindowReleaseAsync(long ticket, CancellationTokenSource cts, int delayMs)
    {
        CancellationToken token = cts.Token;
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
            }

            if (token.IsCancellationRequested ||
                Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing ||
                ticket != Volatile.Read(ref _ticket))
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() => ExecuteUnfocusedWindowReleaseOnUiAsync(ticket, token));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Unfocused-window idle memory release failed.");
        }
        finally
        {
            lock (Sync)
            {
                if (ReferenceEquals(_unfocusedReleaseCts, cts))
                {
                    _unfocusedReleaseCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private static async Task ExecuteUnfocusedWindowReleaseOnUiAsync(long ticket, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();

        bool acquired = false;
        try
        {
            await ReleaseGate.WaitAsync(token);
            acquired = true;

            if (!CanRunQuietGpuMaintenanceOnUi(ticket, token) ||
                AnyWindowActive() ||
                !HasVisibleNonMaintenanceWindow() ||
                Volatile.Read(ref _tidyDeferred) ||
                IsAlreadyPagedOutForTicket(ticket))
            {
                return;
            }

            if (ShareX.Tools.MouseHighlighterManager.IsManuallyActive)
            {
                return;
            }

            if (TryGetDeferredWaitReason(out string? waitReason, out bool byMouseHook))
            {
                RetryUnfocusedAfterWait(ticket, waitReason, byMouseHook);
                return;
            }

            // If a fullscreen app was previously in front, honor the same post-fullscreen settle cooldown before paging out.
            long settleLeftMs = UnfocusedFullscreenSettleLeftMilliseconds(ticket);
            if (settleLeftMs > 0)
            {
                ArmUnfocusedReleaseTimer(
                    ticket,
                    (int)Math.Min(settleLeftMs, Math.Max(1, FullscreenSettleCheckMilliseconds)),
                    resetState: false);
                return;
            }

            // Pages touched while a ShareX window stayed open are never learned as capture pages.
            Volatile.Write(ref _otherSinceRelease, 1);

            if (OperatingSystem.IsWindows())
            {
                DxgiDesktopCapturer.ReleasePooledTilesForIdle();
            }

            await RegionCaptureIntegration.TrimParkedWindowForIdleAsync();
            if (!CanRunQuietGpuMaintenanceOnUi(ticket, token) || AnyWindowActive() || !HasVisibleNonMaintenanceWindow())
            {
                return;
            }

            await ResetHiddenWindowsRenderTargetsAsync(token);
            if (!CanRunQuietGpuMaintenanceOnUi(ticket, token) || AnyWindowActive() || !HasVisibleNonMaintenanceWindow())
            {
                return;
            }

            SKGraphics.PurgeResourceCache();
            FastPngWriter.ReleaseBuffers();

            if (OperatingSystem.IsWindows())
            {
                bool keepLink = KeepScreenLinkOpen && DxgiDesktopCapturer.IsLinkWanted && !IsForegroundFullscreen();
                DxgiDesktopCapturer.TrimIdle(keepLink);
                if (KeepScreenLinkOpen && DxgiDesktopCapturer.IsLinkWanted)
                {
                    StartScreenLinkKeeper();
                }

                if (!await WaitAndRetireIdleTrimOnUiAsync(ticket, token, quietMaintenanceOnly: true))
                {
                    return;
                }
            }

            if (!CanRunQuietGpuMaintenanceOnUi(ticket, token) ||
                AnyWindowActive() ||
                !HasVisibleNonMaintenanceWindow() ||
                Volatile.Read(ref _tidyDeferred) ||
                ShareX.Tools.MouseHighlighterManager.IsManuallyActive)
            {
                return;
            }

            if (TryGetDeferredWaitReason(out string? lateWaitReason, out bool lateByMouseHook))
            {
                RetryUnfocusedAfterWait(ticket, lateWaitReason, lateByMouseHook);
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                bool hasImageWindow = !CanReleaseOnUi(ticket, token);
                if (PageOutIdle(ticket, token, usedByCapture: null, snapshotMs: 0, startWatch: true, allowUnfocusedImageWindows: hasImageWindow))
                {
                    Interlocked.Increment(ref _unfocusedWindowPageOutCount);
                    DebugHelper.WriteLine(hasImageWindow
                        ? "Idle memory: paged out working set while passive image window remained unfocused."
                        : "Idle memory: paged out working set while ShareX window remained unfocused.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Unfocused-window idle release pass failed.");
        }
        finally
        {
            if (acquired)
            {
                ReleaseGate.Release();
            }
        }
    }

    private static void RetryUnfocusedAfterWait(long ticket, string? waitReason, bool byMouseHook)
    {
        bool fullscreen = waitReason == FullscreenWaitReason;
        int maxMouseAttempts = Math.Max(0, MaxTidyRetryAttempts);
        bool shouldRetry = true;
        CancellationTokenSource? exhaustedCts = null;

        lock (Sync)
        {
            if (ticket != Volatile.Read(ref _ticket))
            {
                return;
            }

            if (fullscreen)
            {
                _unfocusedFullscreenSeen = true;
                _unfocusedFullscreenGoneAt = null;
            }
            else
            {
                _unfocusedFullscreenGoneAt = null;
                if (byMouseHook)
                {
                    _unfocusedMouseHookRetryAttempt++;
                    if (_unfocusedMouseHookRetryAttempt > maxMouseAttempts)
                    {
                        shouldRetry = false;
                        exhaustedCts = _unfocusedReleaseCts;
                        _unfocusedReleaseCts = null;
                    }
                }
            }
        }

        if (shouldRetry)
        {
            ArmUnfocusedReleaseTimer(ticket, Math.Max(0, TidyRetryDelayMilliseconds), resetState: false);
        }
        else
        {
            CancelQuietly(exhaustedCts);
        }
    }

    private static long UnfocusedFullscreenSettleLeftMilliseconds(long ticket)
    {
        lock (Sync)
        {
            if (ticket != Volatile.Read(ref _ticket) || !_unfocusedFullscreenSeen)
            {
                return 0;
            }

            long now = Environment.TickCount64;
            _unfocusedFullscreenGoneAt ??= now;
            long left = FullscreenSettleMilliseconds - (now - _unfocusedFullscreenGoneAt.Value);
            return left > 0 ? left : 0;
        }
    }

    private static void CancelUnfocusedWindowMonitors()
    {
        CancellationTokenSource? previousRelease;
        CancellationTokenSource? previousAutoHide;
        lock (Sync)
        {
            (previousRelease, previousAutoHide) = ClearUnfocusedWindowMonitorsLocked();
        }

        CancelQuietly(previousRelease);
        CancelQuietly(previousAutoHide);
    }

    // Must be called while holding Sync.
    private static (CancellationTokenSource? Release, CancellationTokenSource? AutoHide) ClearUnfocusedWindowMonitorsLocked()
    {
        CancellationTokenSource? previousRelease = _unfocusedReleaseCts;
        _unfocusedReleaseCts = null;
        _unfocusedReleaseTicket = 0;
        _unfocusedFullscreenSeen = false;
        _unfocusedFullscreenGoneAt = null;
        _unfocusedMouseHookRetryAttempt = 0;
        CancellationTokenSource? previousAutoHide = ClearAutoHideTimerLocked();
        return (previousRelease, previousAutoHide);
    }

    private static void ResetUnfocusedWindowsForTesting()
    {
        UnfocusedWindowReleaseDelayMilliseconds = DefaultUnfocusedWindowReleaseDelayMilliseconds;
        Volatile.Write(ref _unfocusedWindowPageOutCount, 0);
        Volatile.Write(ref _unfocusedCheckQueued, 0);
        Volatile.Write(ref _lastPagedOutTicket, 0);
        ResetAutoHideForTesting();
    }

    // Stubs filled in by the opt-in auto-hide feature (separate commit).
    private static int _autoHideSweepInProgress;
    private static bool IsAutoHideSweepInProgress => Volatile.Read(ref _autoHideSweepInProgress) != 0;
    static partial void OnWindowActivityForAutoHide();
    static partial void EvaluateAutoHideTimerOnUi(long ticket);
    static partial void ResetAutoHideForTesting();
    private static CancellationTokenSource? ClearAutoHideTimerLocked() => _autoHideCtsField == null ? null : TakeAutoHideCtsLocked();
    private static CancellationTokenSource? _autoHideCtsField;
    private static CancellationTokenSource? TakeAutoHideCtsLocked()
    {
        CancellationTokenSource? prev = _autoHideCtsField;
        _autoHideCtsField = null;
        return prev;
    }
}
