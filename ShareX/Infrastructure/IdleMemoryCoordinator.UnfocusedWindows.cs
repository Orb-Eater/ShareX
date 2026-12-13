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
    // Test seam: posts the unfocused-window check instead of the UI dispatcher (null in use).
    internal static Action<Action>? UnfocusedWindowCheckPostOverride { get; set; }

    private static readonly ConditionalWeakTable<Window, WindowFocusSubscription> WindowFocusSubscriptions = new();
    private static readonly ConditionalWeakTable<Window, object> HelperWindows = new();
    private static readonly object HelperWindowMarker = new();
    private static CancellationTokenSource? _unfocusedReleaseCts;
    private static long _unfocusedReleaseTicket;
    // The idle release that comes back once the last ShareX window has gone, after the settle after a fullscreen window.
    private static CancellationTokenSource? _releaseAfterSettleCts;
    private static long _releaseAfterSettleTicket;
    private static long _lastPagedOutTicket;
    // The idle period in which a ShareX window took focus (and maybe stopped the release): when the last one goes, the
    // release comes back by itself. -1: none (idle periods count from 0).
    private static long _windowFocusTicket = -1;
    // The idle period in which the unfocused-window release stopped looking because a mouse hook stayed installed past
    // its retry limit: removing the hooks looks again. -1: none.
    private static long _unfocusedHookGaveUpTicket = -1;
    // A context loss in this idle period started no new one because a window wait held a fullscreen wait (under Sync).
    private static bool _contextLossHeldByWindowWait;
    private static int _unfocusedCheckQueued;
    private static int _unfocusedWindowPageOutCount;
    private static int _unfocusedMouseHookRetryAttempt;

    private sealed class WindowFocusSubscription
    {
        public EventHandler? ActivatedHandler;
        public EventHandler? DeactivatedHandler;
    }

    // The timers that watch open ShareX windows (and the quiet GPU recheck for image windows, which a new idle period ends
    // with them), taken under Sync and cancelled after it.
    private readonly struct WindowWatchTimers
    {
        public CancellationTokenSource? UnfocusedRelease { get; init; }
        public CancellationTokenSource? AutoHide { get; init; }
        public CancellationTokenSource? ReleaseAfterSettle { get; init; }
        public CancellationTokenSource? QuietRecheck { get; init; }

        public void Cancel()
        {
            CancelQuietly(UnfocusedRelease);
            CancelQuietly(AutoHide);
            CancelQuietly(ReleaseAfterSettle);
            CancelQuietly(QuietRecheck);
        }
    }

    private static bool IsCaptureOverlayOrToast(Window window) => window.GetType().Name is
        "RegionCaptureWindow" or "RegionCaptureTransparentWindow" or "ScrollingCaptureRegionWindow" or "NotificationWindow";

    /// <summary>
    /// Leaves a helper window ShareX opens for itself (the tray menu's invisible anchor) out of the watch on open ShareX
    /// windows: its focus is not the user opening a window, so it neither stops the idle release nor waits for one.
    /// Call before the window is shown.
    /// </summary>
    internal static void IgnoreHelperWindow(Window window) => HelperWindows.AddOrUpdate(window, HelperWindowMarker);

    private static bool IsHelperWindow(Window window) => HelperWindows.TryGetValue(window, out _);

    // Windows the watch on open ShareX windows leaves out.
    private static bool IsOutsideWindowWatch(Window window) =>
        ReferenceEquals(window, _activeJanitorWindow) ||
        RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window) ||
        IsCaptureOverlayOrToast(window) ||
        IsHelperWindow(window);

    // Busy ShareX work that schedules its own release when it ends (a scrolling capture session included).
    private static bool IsBusyForWindowWatch() =>
        RegionCaptureIntegration.IsCaptureInFlight ||
        RegionCaptureIntegration.ActiveWindowCount > 0 ||
        ScrollingCaptureWindowIntegration.IsSessionActive ||
        TaskManager.IsBusy ||
        ScreenRecordManager.IsRecording;

    private static void AttachWindowFocusHandlers(Window window)
    {
        if (IsOutsideWindowWatch(window))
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
        if (IsOutsideWindowWatch(window) ||
            Volatile.Read(ref _shutdown) != 0 ||
            ApplicationLifecycle.IsClosing)
        {
            return;
        }

        // Nothing of the window watch runs during a scrolling capture (it schedules its own release when it ends).
        if (ScrollingCaptureWindowIntegration.IsSessionActive)
        {
            return;
        }

        CancelUnfocusedWindowMonitors();

        if (IsFullscreenWaitRunningOnActivation())
        {
            // A fullscreen wait (or the settle after one) is running, and Windows activates a ShareX window left open when
            // a game closes: that does not end the wait, nor read the paged-out pages back in bulk while the game exits.
            // The pages this window touches are still not learned as capture pages. Leaving the window looks again.
            Volatile.Write(ref _otherSinceRelease, 1);
            Volatile.Write(ref _windowFocusTicket, Volatile.Read(ref _ticket));
            return;
        }

        // Always mark non-capture activity when a normal ShareX window takes focus (even if MainWindowIntegration.Activate
        // already called Wake() and cleared _pagedOut beforehand), cancelling any pending deferred tidy or drift monitor
        // and prefetching any paged-out pages back into standby RAM in bulk.
        NotifyOtherActivity();
        Volatile.Write(ref _windowFocusTicket, Volatile.Read(ref _ticket));
    }

    private static void OnTrackedWindowDeactivated(Window window)
    {
        if (IsOutsideWindowWatch(window) ||
            Volatile.Read(ref _shutdown) != 0 ||
            ApplicationLifecycle.IsClosing)
        {
            return;
        }

        // Hiding/closing the last window must NOT bump _ticket or interfere with CaptureBase's HideToTray + NotifyActivity:
        // the check only brings the release back when the window's own focus stopped it.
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

        Action check = static () =>
        {
            Volatile.Write(ref _unfocusedCheckQueued, 0);
            EvaluateUnfocusedWindowsOnUi();
        };

        try
        {
            if (UnfocusedWindowCheckPostOverride is { } post)
            {
                post(check);
            }
            else
            {
                Dispatcher.UIThread.Post(check, DispatcherPriority.Background);
            }
        }
        catch (Exception ex)
        {
            // Not queued: the next window event queues it again.
            Volatile.Write(ref _unfocusedCheckQueued, 0);
            DebugHelper.WriteException(ex, "Unfocused-window idle check could not be queued.");
        }
    }

    private static void EvaluateUnfocusedWindowsOnUi()
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        if (AnyWindowActive() || IsBusyForWindowWatch())
        {
            CancelUnfocusedWindowMonitors();
            return;
        }

        long ticket = Volatile.Read(ref _ticket);
        if (!HasVisibleNonMaintenanceWindow())
        {
            if (!ResumeReleaseAfterLastWindow(ticket))
            {
                CancelUnfocusedWindowMonitors();
            }

            return;
        }

        // A window is open again: its own release takes over from the one waiting for the last window to go.
        CancelReleaseAfterSettle();

        // If the primary release already deferred for fullscreen/mouse-hook on this ticket, let that deferral
        // own the 45 s post-fullscreen settle and page-out rather than arming a competing unfocused timer.
        if (!Volatile.Read(ref _tidyDeferred) && !IsAlreadyPagedOutForTicket(ticket))
        {
            ArmUnfocusedReleaseTimer(ticket, Math.Max(0, UnfocusedWindowReleaseDelayMilliseconds), keepIfArmed: true);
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
            if (!window.IsVisible || IsOutsideWindowWatch(window)) continue;
            return true;
        }

        return false;
    }

    // The last open ShareX window (or the tray menu) went, with nothing busy and none active. When this idle period's
    // release was stopped or read back by it (a window took focus; the tray menu read the paged-out pages back) or a
    // window's own release was waiting on a fullscreen window, and nothing else will release (no release pending or
    // deferred, nothing paged out now), the idle release comes back: now, or once the settle after a fullscreen window is
    // over. Returns whether it did (or already waits to).
    private static bool ResumeReleaseAfterLastWindow(long ticket)
    {
        bool resume;
        bool waitForSettle;
        WindowWatchTimers previous = default;
        lock (Sync)
        {
            if (ticket != Volatile.Read(ref _ticket) || Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
            {
                return false;
            }

            if (_releaseAfterSettleCts != null && _releaseAfterSettleTicket == ticket)
            {
                return true;
            }

            bool windowWaitHeld = _fullscreenWatchSeen &&
                ((_unfocusedReleaseCts != null && _unfocusedReleaseTicket == ticket) ||
                 (_autoHideCtsField != null && _autoHideTicket == ticket));
            bool stoppedByWindow = Volatile.Read(ref _windowFocusTicket) == ticket;
            // (Idle period 0 is before any release: nothing of it was paged out.)
            bool readBack = ticket != 0 && Volatile.Read(ref _pagedOut) == null && Volatile.Read(ref _lastPagedOutTicket) == ticket;
            resume = (stoppedByWindow || windowWaitHeld || readBack) &&
                _delayCts == null &&
                !Volatile.Read(ref _tidyDeferred) &&
                !IsAlreadyPagedOutForTicket(ticket);
            waitForSettle = resume && _fullscreenWatchSeen;
            if (waitForSettle)
            {
                // No window is left for these.
                previous = TakeWindowTimersLocked();
            }
        }

        if (!resume)
        {
            return false;
        }

        if (waitForSettle)
        {
            previous.Cancel();
            ArmReleaseAfterSettle(ticket, Math.Max(1, FullscreenSettleCheckMilliseconds));
            return true;
        }

        Schedule();
        return true;
    }

    private static void ArmReleaseAfterSettle(long ticket, int delayMs)
    {
        CancellationTokenSource cts;
        CancellationTokenSource? previous;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing ||
                ticket != Volatile.Read(ref _ticket))
            {
                return;
            }

            cts = new CancellationTokenSource();
            previous = _releaseAfterSettleCts;
            _releaseAfterSettleCts = cts;
            _releaseAfterSettleTicket = ticket;
        }

        CancelQuietly(previous);
        _ = RunReleaseAfterSettleAsync(ticket, cts, delayMs);
    }

    private static void CancelReleaseAfterSettle()
    {
        CancellationTokenSource? previous;
        lock (Sync)
        {
            previous = _releaseAfterSettleCts;
            _releaseAfterSettleCts = null;
            _releaseAfterSettleTicket = 0;
        }

        CancelQuietly(previous);
    }

    private static async Task RunReleaseAfterSettleAsync(long ticket, CancellationTokenSource cts, int delayMs)
    {
        CancellationToken token = cts.Token;
        try
        {
            while (delayMs >= 0)
            {
                await Task.Delay(Math.Max(1, delayMs), token).ConfigureAwait(false);
                if (token.IsCancellationRequested ||
                    Volatile.Read(ref _shutdown) != 0 ||
                    ApplicationLifecycle.IsClosing ||
                    ticket != Volatile.Read(ref _ticket))
                {
                    return;
                }

                delayMs = await Dispatcher.UIThread.InvokeAsync(() => LookBeforeReleaseAfterSettleOnUi(ticket, token));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Idle memory release after the last window failed.");
        }
        finally
        {
            lock (Sync)
            {
                if (ReferenceEquals(_releaseAfterSettleCts, cts))
                {
                    _releaseAfterSettleCts = null;
                    _releaseAfterSettleTicket = 0;
                }
            }

            cts.Dispose();
        }
    }

    // The ms until the next look, or -1 once released (or something else took over: busy ShareX work schedules its own
    // release, a window open again has its own, a deferred release owns the wait).
    private static int LookBeforeReleaseAfterSettleOnUi(long ticket, CancellationToken token)
    {
        if (token.IsCancellationRequested ||
            Volatile.Read(ref _shutdown) != 0 ||
            ApplicationLifecycle.IsClosing ||
            ticket != Volatile.Read(ref _ticket) ||
            IsBusyForWindowWatch() ||
            HasVisibleNonMaintenanceWindow() ||
            Volatile.Read(ref _tidyDeferred))
        {
            return -1;
        }

        if (IsHeldByFullscreenWatch(writeLine: true, out bool inFront, out long settleLeftMs))
        {
            return inFront
                ? Math.Max(1, TidyRetryDelayMilliseconds)
                : (int)Math.Min(settleLeftMs, Math.Max(1, FullscreenSettleCheckMilliseconds));
        }

        Schedule();
        return -1;
    }

    private static void ArmUnfocusedReleaseTimer(long ticket, int delayMs, bool keepIfArmed)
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

            if (keepIfArmed && _unfocusedReleaseCts != null && _unfocusedReleaseTicket == ticket)
            {
                return;
            }

            // A fresh wait (not a retry): its mouse-hook retries count from zero. What a fullscreen window left behind is
            // kept in the fullscreen watch.
            if (keepIfArmed)
            {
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

            // If a fullscreen window was in front (seen by this wait or any other in this idle period), wait until none has
            // been for the settle time before paging out, looking at the settle check's spacing.
            long settleLeftMs = FullscreenWatchSettleLeftMilliseconds();
            if (settleLeftMs > 0)
            {
                ArmUnfocusedReleaseTimer(
                    ticket,
                    (int)Math.Min(settleLeftMs, Math.Max(1, FullscreenSettleCheckMilliseconds)),
                    keepIfArmed: false);
                return;
            }

            // A context loss a window wait held back (see OnCompositorContextDisposed): now that the settle is over, a new
            // idle release sweeps for it (with an image window open, its quiet maintenance does), and this wait starts again
            // after that release.
            if (ScheduleForHeldContextLoss(ticket))
            {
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

    // A context loss came while a window wait (the release while windows stay open, the auto-hide sweep, the release after
    // the last window) held a fullscreen wait or its settle, so it started no new idle period (OnCompositorContextDisposed).
    // Once that wait is over, the idle release sweeps for it. Returns whether it was scheduled.
    private static bool ScheduleForHeldContextLoss(long ticket)
    {
        bool held;
        lock (Sync)
        {
            held = _contextLossHeldByWindowWait &&
                ticket == Volatile.Read(ref _ticket) &&
                Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0;
        }

        if (held)
        {
            Schedule();
        }

        return held;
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

            if (!fullscreen && byMouseHook)
            {
                _unfocusedMouseHookRetryAttempt++;
                if (_unfocusedMouseHookRetryAttempt > maxMouseAttempts)
                {
                    shouldRetry = false;
                    exhaustedCts = _unfocusedReleaseCts;
                    _unfocusedReleaseCts = null;
                    Volatile.Write(ref _unfocusedHookGaveUpTicket, ticket);
                }
            }
        }

        // A fullscreen window in front: no limit, and the settle after it starts over. Held back by a mouse hook alone: the
        // next look comes only after the retry delay, so the settle after a fullscreen window starts over too.
        if (fullscreen)
        {
            NoteFullscreenWatchInFront(writeLine: true);
        }
        else
        {
            RestartFullscreenWatch();
        }

        if (shouldRetry)
        {
            ArmUnfocusedReleaseTimer(ticket, Math.Max(0, TidyRetryDelayMilliseconds), keepIfArmed: false);
        }
        else
        {
            CancelQuietly(exhaustedCts);
        }
    }

    // The watch's timers stop (a window is active, ShareX is busy, or no window is left); the fullscreen watch itself goes
    // on until a new idle period.
    private static void CancelUnfocusedWindowMonitors()
    {
        WindowWatchTimers previous;
        lock (Sync)
        {
            previous = TakeWindowTimersLocked();
        }

        previous.Cancel();
    }

    // Must be called while holding Sync.
    private static WindowWatchTimers TakeWindowTimersLocked()
    {
        CancellationTokenSource? previousRelease = _unfocusedReleaseCts;
        _unfocusedReleaseCts = null;
        _unfocusedReleaseTicket = 0;
        _unfocusedMouseHookRetryAttempt = 0;
        CancellationTokenSource? previousAfterSettle = _releaseAfterSettleCts;
        _releaseAfterSettleCts = null;
        _releaseAfterSettleTicket = 0;
        CancellationTokenSource? previousAutoHide = ClearAutoHideTimerLocked();
        return new WindowWatchTimers
        {
            UnfocusedRelease = previousRelease,
            AutoHide = previousAutoHide,
            ReleaseAfterSettle = previousAfterSettle
        };
    }

    // Must be called while holding Sync. A new idle period (activity, a new release, shutdown): every watch of the old one
    // ends, the fullscreen watch and the quiet GPU recheck for image windows included.
    private static WindowWatchTimers EndWindowWatchesLocked()
    {
        WindowWatchTimers timers = TakeWindowTimersLocked();
        CancellationTokenSource? previousRecheck = _quietRecheckCts;
        _quietRecheckCts = null;
        _contextLossHeldByWindowWait = false;
        EndFullscreenWatchLocked();
        return timers with { QuietRecheck = previousRecheck };
    }

    private static void ResetUnfocusedWindowsForTesting()
    {
        UnfocusedWindowReleaseDelayMilliseconds = DefaultUnfocusedWindowReleaseDelayMilliseconds;
        UnfocusedWindowCheckPostOverride = null;
        Volatile.Write(ref _unfocusedWindowPageOutCount, 0);
        Volatile.Write(ref _unfocusedCheckQueued, 0);
        Volatile.Write(ref _lastPagedOutTicket, 0);
        Volatile.Write(ref _windowFocusTicket, -1);
        Volatile.Write(ref _unfocusedHookGaveUpTicket, -1);
        ResetAutoHideForTesting();
    }

    // Stubs filled in by the opt-in auto-hide feature (separate commit).
    private static int _autoHideSweepInProgress;
    private static bool IsAutoHideSweepInProgress => Volatile.Read(ref _autoHideSweepInProgress) != 0;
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
