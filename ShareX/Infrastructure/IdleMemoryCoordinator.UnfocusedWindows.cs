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
    // A context loss in this idle period started no new one because a fullscreen window was in front or its settle ran (the
    // fullscreen watch or the fullscreen record; see OnCompositorContextDisposed). Under Sync.
    private static bool _contextLossHeldForFullscreen;
    // The idle period in which a release is owed once the wait that holds it is over (see OweReleaseAfterWait): an image
    // window or the main window went, an auto-hide sweep closed windows, or a context loss came, while a fullscreen wait,
    // the settle after one, or another path's wait held this period. -1: none. Under Sync.
    private static long _releaseOwedTicket = -1;
    // The look that starts the owed release once nothing holds it. Not one of the window timers: a ShareX window taking
    // focus does not end it; a new idle period does (the release it owed is then that period's).
    private static CancellationTokenSource? _owedReleaseCts;
    private static long _owedReleaseLookTicket;
    // The idle period in which a command was picked from a ShareX menu (the tray menu's included): the tray menu's anchor
    // closing for it does not bring the idle release back; the command manages the idle release itself, as before change A
    // (a capture with a screenshot delay counts down first). -1: none.
    private static long _menuCommandTicket = -1;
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
        public CancellationTokenSource? OwedRelease { get; init; }

        public void Cancel()
        {
            CancelQuietly(UnfocusedRelease);
            CancelQuietly(AutoHide);
            CancelQuietly(ReleaseAfterSettle);
            CancelQuietly(QuietRecheck);
            CancelQuietly(OwedRelease);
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

    // A ShareX window the window watch follows is in use (the tray menu's anchor and capture overlays are not counted).
    private static bool AnyWatchedWindowActive()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        foreach (Window window in desktop.Windows)
        {
            if (window.IsVisible && window.IsActive && !IsOutsideWindowWatch(window))
            {
                return true;
            }
        }

        return false;
    }

    // The deferred release waits after a fullscreen window it saw.
    private static bool IsDeferralAfterFullscreen()
    {
        lock (Sync)
        {
            return Volatile.Read(ref _tidyDeferred) && _fullscreenSeenInDeferral;
        }
    }

    // Must be called while holding Sync.
    private static bool IsReleaseOwedLocked(long ticket) =>
        _releaseOwedTicket == ticket && ticket == Volatile.Read(ref _ticket);

    // Must be called while holding Sync. The release while windows stay open is waiting for a mouse hook to go (its retries
    // for a hook are counting).
    private static bool IsWindowReleaseHeldByMouseHookLocked(long ticket) =>
        _unfocusedReleaseCts != null && _unfocusedReleaseTicket == ticket && _unfocusedMouseHookRetryAttempt > 0;

    /// <summary>
    /// An image window or the main window went (closed, or hidden to the tray): the idle release, as before change A, unless
    /// a fullscreen wait or the settle after one holds this idle period. Then the release comes once that is over, as for a
    /// plain window closing: such a close ends no wait.
    /// </summary>
    internal static void ScheduleAfterWindowGone() => ScheduleOrOweRelease();

    // The idle release now, unless a fullscreen wait or the settle after one holds this idle period (the fullscreen watch, the
    // fullscreen record, or a deferred release waiting after a fullscreen window): then it is owed and starts once that is
    // over. Starts no new idle period inside such a hold.
    private static void ScheduleOrOweRelease()
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        long ticket;
        bool held;
        lock (Sync)
        {
            ticket = Volatile.Read(ref _ticket);
            held = IsFullscreenWaitHeldLocked(Environment.TickCount64);
        }

        if (held)
        {
            OweReleaseAfterWait(ticket);
        }
        else
        {
            Schedule();
        }
    }

    // A release is owed in this idle period once the wait that holds it is over. A deferred release of this period starts
    // it when it ends (ClearDeferredTidyOnComplete, or its retry limit); otherwise the owed-release look does, once neither
    // a fullscreen window nor the settle after one nor the window release's wait for a mouse hook holds it.
    private static void OweReleaseAfterWait(long ticket)
    {
        bool armLook;
        lock (Sync)
        {
            if (ticket != Volatile.Read(ref _ticket) || Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
            {
                return;
            }

            _releaseOwedTicket = ticket;
            armLook = !Volatile.Read(ref _tidyDeferred);
        }

        if (armLook)
        {
            ArmOwedReleaseLook(ticket, Math.Max(1, FullscreenSettleCheckMilliseconds));
        }
    }

    private static void ArmOwedReleaseLook(long ticket, int delayMs)
    {
        CancellationTokenSource cts;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing ||
                ticket != Volatile.Read(ref _ticket) ||
                (_owedReleaseCts != null && _owedReleaseLookTicket == ticket))
            {
                return;
            }

            cts = new CancellationTokenSource();
            _owedReleaseCts = cts;
            _owedReleaseLookTicket = ticket;
        }

        _ = RunOwedReleaseLookAsync(ticket, cts, delayMs);
    }

    private static async Task RunOwedReleaseLookAsync(long ticket, CancellationTokenSource cts, int delayMs)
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

                delayMs = await Dispatcher.UIThread.InvokeAsync(() => LookBeforeOwedReleaseOnUi(ticket, token));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Owed idle memory release failed.");
        }
        finally
        {
            lock (Sync)
            {
                if (ReferenceEquals(_owedReleaseCts, cts))
                {
                    _owedReleaseCts = null;
                    _owedReleaseLookTicket = 0;
                }
            }

            cts.Dispose();
        }
    }

    // The ms until the next look, or -1 once the owed release started (or something else owns it: a release pending or a
    // deferred release of this period, busy ShareX work that schedules its own release when it ends).
    private static int LookBeforeOwedReleaseOnUi(long ticket, CancellationToken token)
    {
        if (token.IsCancellationRequested ||
            Volatile.Read(ref _shutdown) != 0 ||
            ApplicationLifecycle.IsClosing ||
            ticket != Volatile.Read(ref _ticket))
        {
            return -1;
        }

        lock (Sync)
        {
            if (!IsReleaseOwedLocked(ticket) || _delayCts != null || Volatile.Read(ref _tidyDeferred))
            {
                return -1;
            }

            if (IsWindowReleaseHeldByMouseHookLocked(ticket))
            {
                return Math.Max(1, TidyRetryDelayMilliseconds);
            }
        }

        if (IsBusyForWindowWatch())
        {
            return -1;
        }

        if (IsHeldByFullscreenWatch(ticket, writeLine: true, out bool inFront, out long settleLeftMs))
        {
            return NextFullscreenWatchLookMilliseconds(inFront, settleLeftMs);
        }

        // The settle is over, but a ShareX window is in use (Windows activates one left open when a game closes): no release,
        // with its blocking collections, while it is, as for the deferred release. Looked at again after the retry delay.
        if (AnyWatchedWindowActive())
        {
            return Math.Max(1, TidyRetryDelayMilliseconds);
        }

        Schedule();
        return -1;
    }

    /// <summary>A command was picked from a ShareX menu: the tray menu's anchor closing for it does not bring the idle
    /// release back (the command manages it, as before change A).</summary>
    internal static void NoteMenuCommandPicked() => Volatile.Write(ref _menuCommandTicket, Volatile.Read(ref _ticket));

    /// <summary>A fresh tray menu: only a command picked from it counts (a mark a pick in another ShareX menu left does not
    /// silence it).</summary>
    internal static void ClearMenuCommandMark() => Volatile.Write(ref _menuCommandTicket, -1);

    // The tray menu's anchor closed for the command picked from it: the mark is used up here, so a later tray menu dismissed
    // with nothing picked in the same idle period still brings the release back.
    private static bool IsTrayMenuGoneForItsCommand(Window window)
    {
        if (!IsHelperWindow(window)) return false;
        long ticket = Volatile.Read(ref _ticket);
        return Interlocked.CompareExchange(ref _menuCommandTicket, -1, ticket) == ticket;
    }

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
            // Inside a fullscreen wait or its settle (a ShareX window had focus during it, so the timers stopped), the first
            // look comes at the settle check's spacing, not after the unfocused delay: a quick switch back into the game is
            // seen, so the 45 s count only unbroken time with no fullscreen window in front.
            bool watchHeld;
            lock (Sync)
            {
                watchHeld = ticket == Volatile.Read(ref _ticket) && IsFullscreenWatchHeldLocked(Environment.TickCount64);
            }

            ArmUnfocusedReleaseTimer(
                ticket,
                watchHeld ? Math.Max(1, FullscreenSettleCheckMilliseconds) : Math.Max(0, UnfocusedWindowReleaseDelayMilliseconds),
                keepIfArmed: true);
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

            if ((_releaseAfterSettleCts != null && _releaseAfterSettleTicket == ticket) || IsReleaseOwedLocked(ticket))
            {
                // Already waiting to release (an owed release starts once nothing holds it).
                return true;
            }

            // (The fullscreen watch or the fullscreen record.)
            bool watchHeld = IsFullscreenHoldLocked(Environment.TickCount64);
            bool windowWaitHeld = watchHeld &&
                ((_unfocusedReleaseCts != null && _unfocusedReleaseTicket == ticket) ||
                 (_autoHideCtsField != null && _autoHideTicket == ticket));
            bool stoppedByWindow = Volatile.Read(ref _windowFocusTicket) == ticket;
            // (Idle period 0 is before any release: nothing of it was paged out.)
            bool readBack = ticket != 0 && Volatile.Read(ref _pagedOut) == null && Volatile.Read(ref _lastPagedOutTicket) == ticket;
            resume = (stoppedByWindow || windowWaitHeld || readBack) &&
                _delayCts == null &&
                !Volatile.Read(ref _tidyDeferred) &&
                !IsAlreadyPagedOutForTicket(ticket);
            waitForSettle = resume && watchHeld;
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

        if (IsHeldByFullscreenWatch(ticket, writeLine: true, out bool inFront, out long settleLeftMs))
        {
            return NextFullscreenWatchLookMilliseconds(inFront, settleLeftMs);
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

            // The mouse highlighter is on (the idle release holds back for it too): look again after the retry delay, by
            // itself (as the auto-hide sweep does). That look is the next one, so the settle after a fullscreen window starts
            // over at it.
            if (ShareX.Tools.MouseHighlighterManager.IsManuallyActive)
            {
                RetryUnfocusedWhileHighlighterOn(ticket);
                return;
            }

            if (TryGetDeferredWaitReason(out string? waitReason, out bool byMouseHook))
            {
                RetryUnfocusedAfterWait(ticket, waitReason, byMouseHook);
                return;
            }

            // If a fullscreen window was in front (seen by this wait or any other in this idle period), wait until none has
            // been for the settle time before paging out, looking at the settle check's spacing.
            long settleLeftMs = FullscreenWatchSettleLeftMilliseconds(ticket);
            if (settleLeftMs > 0)
            {
                ArmUnfocusedReleaseTimer(
                    ticket,
                    (int)Math.Min(settleLeftMs, Math.Max(1, FullscreenSettleCheckMilliseconds)),
                    keepIfArmed: false);
                return;
            }

            // A context loss held for a fullscreen window (see OnCompositorContextDisposed): now that the settle is over, a
            // new idle release sweeps for it (with an image window open, its quiet maintenance does), and this wait starts
            // again after that release.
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

            CountGpuTrim();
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
                CountGpuTrim();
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
                Volatile.Read(ref _tidyDeferred))
            {
                return;
            }

            if (ShareX.Tools.MouseHighlighterManager.IsManuallyActive)
            {
                RetryUnfocusedWhileHighlighterOn(ticket);
                return;
            }

            if (TryGetDeferredWaitReason(out string? lateWaitReason, out bool lateByMouseHook))
            {
                RetryUnfocusedAfterWait(ticket, lateWaitReason, lateByMouseHook);
                return;
            }

            // A fullscreen window that came in front (and maybe went) during this pass, seen by another wait: the settle
            // after it holds the page-out too.
            long lateSettleLeftMs = FullscreenWatchSettleLeftMilliseconds(ticket);
            if (lateSettleLeftMs > 0)
            {
                ArmUnfocusedReleaseTimer(ticket, NextFullscreenWatchLookMilliseconds(inFront: false, lateSettleLeftMs), keepIfArmed: false);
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

    // A context loss came while a fullscreen window was in front or its settle ran, so it started no new idle period
    // (OnCompositorContextDisposed). Once a window wait (the release while windows stay open, the auto-hide sweep) finds
    // that over, the idle release sweeps for it. Returns whether it was scheduled.
    private static bool ScheduleForHeldContextLoss(long ticket)
    {
        bool held;
        lock (Sync)
        {
            held = _contextLossHeldForFullscreen &&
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
            NoteFullscreenWatchInFront(ticket, writeLine: true);
        }
        else
        {
            RestartFullscreenWatch(ticket);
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

    // The mouse highlighter is on: no limit (it is the user's own tool), the next look after the retry delay, and the settle
    // after a fullscreen window starts over at it.
    private static void RetryUnfocusedWhileHighlighterOn(long ticket)
    {
        RestartFullscreenWatch(ticket);
        ArmUnfocusedReleaseTimer(ticket, Math.Max(0, TidyRetryDelayMilliseconds), keepIfArmed: false);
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
        CancellationTokenSource? previousOwed = _owedReleaseCts;
        _owedReleaseCts = null;
        _owedReleaseLookTicket = 0;
        _releaseOwedTicket = -1;
        _contextLossHeldForFullscreen = false;
        EndFullscreenWatchLocked();
        return timers with { QuietRecheck = previousRecheck, OwedRelease = previousOwed };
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
        Volatile.Write(ref _menuCommandTicket, -1);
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
