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
using Avalonia.Media;
using Avalonia.OpenGL.Egl;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using ShareX.HelpersLib;
using ShareX.ScreenCaptureLib;
using ShareX.ScreenCaptureLib.Presentation.RegionCapture;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX;

/// <summary>
/// Quiet-period coordinator that releases ShareX-owned transient caches (Skia resource cache, FastPngWriter
/// private buffer pool, DXGI desktop duplications/staging textures, and ANGLE D3D11 device trim) after 8 seconds
/// of inactivity, plus one compacting full collection once enough has been allocated since the last one, without
/// process-wide working-set eviction or periodic re-eviction.
/// </summary>
internal static class IdleMemoryCoordinator
{
    private const int DefaultQuietMilliseconds = 8000;
    private const int DefaultTidyRetryDelayMilliseconds = 30_000;
    internal const int DefaultMaxTidyRetryAttempts = 20;
    private const int QunsRunningD3DFullScreen = 3;
    private const uint MonitorDefaultToNearest = 2;

    /// <summary>
    /// Allocated without any full collection by the runtime itself before the heap tidy runs. One region capture with
    /// copy and save allocates about 2-30 MB. While the runtime keeps collecting the old generation on its own (the
    /// usual case), the tidy rarely runs (in no normal-use test): a tidy then gains little, and the next few captures
    /// after one are ~14 ms slower (M8 AB/BA with a forced tidy: 41.8 -> 55.6 ms; the GC restarts from small budgets, so
    /// an extra full collection lands during those captures).
    /// </summary>
    internal const long DefaultTidyAllocationThresholdBytes = 64L * 1024 * 1024;
    // Minimum GC committed bytes and excess above estimated live bytes before a post-non-capture idle release runs
    // an aggressive compacting tidy to decommit unused GC regions; 24 MiB total commit guards light capture-only runs.
    internal const long DefaultTidyCommitThresholdBytes = 24L * 1024 * 1024;
    // Calibrated at 6 MiB below the observed 7.18 MiB Gen1-retained Pass-1 excess commit (A11: 0 ColdProbe post-idle tidy firings).
    internal const long DefaultTidyExcessCommitThresholdBytes = 6L * 1024 * 1024;
    private const int IdleRetireTrimDelayMs = 300;
    private const int IdleRetireTrimRetryDelayMs = 50;
    private const int IdleRecheckMilliseconds = 5 * 60 * 1000;

    private const int JanitorOffscreenMinCoord = -32000;
    private const int JanitorOffscreenMaxCoord = 32000;

    internal const uint JanitorWindowStyleFlags = (uint)WindowStyles.WS_DISABLED;
    internal const uint JanitorWindowExStyleFlags = (uint)(
        WindowStyles.WS_EX_TOOLWINDOW |
        WindowStyles.WS_EX_NOACTIVATE |
        WindowStyles.WS_EX_TRANSPARENT);

    private static readonly object Sync = new();
    private static readonly SemaphoreSlim ReleaseGate = new(1, 1);

    private static long _ticket;
    private static int _shutdown;
    private static bool _initialized;
    private static CancellationTokenSource? _delayCts;
    private static CancellationTokenSource? _tidyRetryCts;
    private static CancellationTokenSource? _driftCts;
    private static Window? _activeJanitorWindow;
    private static MemoryRange[]? _pagedOut;

    // Pages kept in memory across idle because captures use them ("hot"), and every page the idle release paged out
    // that has not been touched or freed since ("out"). Both sorted, non-overlapping, touched only on the UI thread. A
    // page that was paged out and is back in memory when the release after a capture starts (before its own work) was
    // touched by that capture, or by work that runs anyway: it joins the hot set. Why: once other programs have used the
    // memory for a while, pages ShareX paged out may no longer be in RAM, and a capture then reads them back one by one
    // from the page files (some on hard disks on some PCs). Real use: ~1 s from hotkey to overlay after 3 h idle
    // (2026-12-05 00:09), most of it before the screen read even started; the timing line's fault and disk counters now
    // show whether paging is what it was.
    private static MemoryRange[] _hot = [];
    // _hot split by the release that learned its pages, oldest first (disjoint; together they make up _hot). When the
    // set makes room, the pages learned longest ago leave first. Touched only on the UI thread.
    private static MemoryRange[][] _hotByAge = [];
    private static MemoryRange[] _out = [];
    // Capture pages the full hot set had no room for at the last release that learned: pages the capture brought back
    // that did not fit under the cap, plus kept pages moved out to make room for them (see PagePrivateDataOut). They
    // are paged out like the rest (a subset of _out), but the next capture's Wake() reads just these back in bulk, so a
    // full hot set does not leave a capture faulting its own pages in one by one (up to the cap, see _overflowToRead).
    // Also the record of what was refused last time, which tells when captures keep needing the same pages. Touched
    // only on the UI thread.
    private static MemoryRange[] _overflow = [];
    // The part of _overflow the next capture reads back, at most HotSetCapBytes in total: the kept pages moved out to
    // make room first, then refused pages in the room left (the most the set could take at the next release). A job that brings back more than the cap
    // leaves an overflow larger than the set can ever hold; reading all of it back at a capture would only make the
    // capture's own reads wait. Touched only on the UI thread.
    private static MemoryRange[] _overflowToRead = [];
    // _overflowToRead as published by the last release for the next capture's Wake(), which takes it (like _pagedOut).
    private static MemoryRange[]? _overflowForCapture;
    // Set once the hot set's age record was found not to match the set (logged once, see KeptHotByAge).
    private static bool _hotAgeFallbackLogged;
    private static long _hotBytes;
    private static long _hotBytesLogged;
    // Set between two releases: a capture ran / something else ran (start-up counts as something else).
    private static int _captureSinceRelease;
    private static int _otherSinceRelease = 1;

    /// <summary>Maximum private RAM kept in the hot set (the cap keeps a long session with many different jobs from
    /// slowly keeping everything). On overflow, existing hot pages are kept and newly learned pages fill only the
    /// remaining headroom up to this cap; the rest, up to this cap, is read back in bulk by the next capture. Once
    /// captures bring back the same pages that did not fit twice in a row, the kept pages learned longest ago make room
    /// for them, only as many as those pages need (see PagePrivateDataOut).</summary>
    internal const long HotSetCapBytes = 64L * 1024 * 1024;
    // Below this a hot set is too small to stand for a capture (for example before the first capture or after Windows
    // trims or GC frees most of it): captures still prefetch.
    private const long HotSetMinBytes = 4L * 1024 * 1024;
    internal static long HotBytes => Volatile.Read(ref _hotBytes);

    /// <summary>Hotkey jobs that are screen captures (their pages are learned; they skip the bulk prefetch).</summary>
    internal static bool IsCaptureJob(HotkeyType job) => job is HotkeyType.PrintScreen or HotkeyType.ActiveWindow or
        HotkeyType.CustomWindow or HotkeyType.ActiveMonitor or HotkeyType.RectangleRegion or HotkeyType.RectangleTransparent or
        HotkeyType.CustomRegion or HotkeyType.LastRegion or HotkeyType.ScrollingCapture;

    private static bool _tidyDeferred;
    private static bool _tidyDeferredByMouseHook;
    private static long _tidyDeferredTicket;
    private static int _tidyRetryAttempt;
    private static bool _tidyDeferLogged;

    private static int _releaseCompletedCount;
    // Set by ScheduleStartupRelease, cleared when that release completes or once the user has captured: the first release
    // before any user capture frees every unused GPU resource (atlases too) and is followed by one usual release.
    private static int _startupReleasePending;
    private static int _releaseSkippedCount;
    private static int _heapTidyCount;
    private static int _tidyDeferredCount;
    private static int _tidyRetryAttemptCount;
    // Allocation total and full-collection count when a full collection was last seen (ours or the runtime's).
    // Counting starts when ShareX first uses this class (at start-up): starting from zero made the first idle pass
    // only take the count and skip its tidy, because start-up itself runs full collections.
    private static long _allocatedAtLastFullGc = GC.GetTotalAllocatedBytes(precise: false);
    private static int _fullGcCountSeen = GC.CollectionCount(GC.MaxGeneration);
    private static int _quietMaintenanceCompletedCount;
    private static int _pendingContextLossFinalizerSweeps;
    private static int _pendingImageWindowGpuTrim;
    private static WeakReference<object>? _hookedRenderInterfaceManager;
    private static readonly List<WeakReference<Window>> LiveWindows = [];
    private static int _compositionReflectionInitialized;
    private static PropertyInfo? _compVisualRootProp;
    private static PropertyInfo? _compTargetServerProp;
    private static FieldInfo? _serverTargetRenderTargetField;
    private static FieldInfo? _serverTargetLayerField;
    private static MethodInfo? _serverTargetResetMethod;
    private static MethodInfo? _compositorInvokeJobMethod;
    private static FieldInfo? _compositorServerField;
    private static PropertyInfo? _serverRenderInterfaceProp;
    private static EventInfo? _renderInterfaceContextDisposedEvent;
    private static PropertyInfo? _renderTargetStateProp;
    private static PropertyInfo? _renderTargetStateIsCorruptedProp;

    internal static int QuietDelayMilliseconds { get; set; } = DefaultQuietMilliseconds;
    internal static int TidyRetryDelayMilliseconds { get; set; } = DefaultTidyRetryDelayMilliseconds;
    internal static int MaxTidyRetryAttempts { get; set; } = DefaultMaxTidyRetryAttempts;
    internal static long TidyAllocationThresholdBytes { get; set; } = DefaultTidyAllocationThresholdBytes;
    internal static long TidyCommitThresholdBytes { get; set; } = DefaultTidyCommitThresholdBytes;
    internal static long TidyExcessCommitThresholdBytes { get; set; } = DefaultTidyExcessCommitThresholdBytes;
    internal static Func<bool>? FullscreenCheckOverride { get; set; }
    internal static int HeapTidyCount => Volatile.Read(ref _heapTidyCount);
    internal static int TidyDeferredCount => Volatile.Read(ref _tidyDeferredCount);
    internal static int TidyRetryAttemptCount => Volatile.Read(ref _tidyRetryAttemptCount);
    internal static bool IsTidyDeferred => Volatile.Read(ref _tidyDeferred);

    /// <summary>
    /// Disabled in the shipping scoped-cache baseline; toggled only by local M8 runtime-choice benchmarks to
    /// measure worker-thread aggressive GC independently against the scoped baseline.
    /// </summary>
    internal static bool EnableAggressiveGc { get; set; }

    internal static int ReleaseCompletedCount => Volatile.Read(ref _releaseCompletedCount);
    internal static int ReleaseSkippedCount => Volatile.Read(ref _releaseSkippedCount);
    internal static int QuietMaintenanceCompletedCount => Volatile.Read(ref _quietMaintenanceCompletedCount);

    internal static void Initialize()
    {
        Dispatcher.UIThread.VerifyAccess();
        lock (Sync)
        {
            if (_initialized) return;
            _initialized = true;
            Volatile.Write(ref _shutdown, 0);
        }

        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => OnWindowOpened(window));
        Window.WindowClosedEvent.AddClassHandler<Window>((window, _) => OnWindowClosed(window));
        SeedExistingWindows();
        EnsureCompositorContextLossHooked(null);
        RegionCaptureIntegration.CaptureStarted += NotifyCaptureActivity;
        RegionCaptureIntegration.CaptureEnded += Schedule;
        LowLevelMouseHooks.AllRemoved += OnMouseHooksCleared;
        if (OperatingSystem.IsWindows())
        {
            UserReturnWatcher.Start(PrefetchForUserReturn);
        }
    }

    /// <summary>
    /// Prefetches any previously unlocked private pages back into working set in bulk on a worker thread so
    /// hotkeys, captures, and long-idle wakes never stall on one-page-at-a-time soft faults.
    /// For a capture (<paramref name="forCapture"/>) this is skipped once captures' own pages are kept in memory (see
    /// <see cref="HotBytes"/>): the capture needs little else, and a bulk read of everything paged out (~150 MB, partly
    /// from page files on hard disks on some PCs) can make the capture's own few reads wait behind it. Only the capture
    /// pages the hot set had no room for are read back then, at most what the set could take (<see cref="_overflowToRead"/>).
    /// </summary>
    internal static void Wake(bool forCapture = false)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (forCapture && Volatile.Read(ref _hotBytes) >= HotSetMinBytes)
        {
            MemoryRange[]? overflow = Interlocked.Exchange(ref _overflowForCapture, null);
            if (overflow != null) Prefetch(overflow);
            return;
        }

        // The overflow is part of everything paged out, read back below.
        Interlocked.Exchange(ref _overflowForCapture, null);
        MemoryRange[]? ranges = Interlocked.Exchange(ref _pagedOut, null);
        if (ranges != null) Prefetch(ranges);
    }

    /// <summary>
    /// The user is back (a screen woke up): read the paged-out private pages back from the page
    /// file now, in the background, instead of when the next hotkey needs them. After hours idle those pages can be on a
    /// hard disk, and a first capture that faults them in one at a time took 1.6 s. Prefetched pages wait in standby
    /// memory, outside the working set, so the private working set (Task Manager's Memory) stays as low as it was. The
    /// ranges are kept, so the hotkey's own Wake() still runs (cheap once the pages are in memory).
    /// </summary>
    internal static void PrefetchForUserReturn()
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _shutdown) != 0) return;
        MemoryRange[]? ranges = Volatile.Read(ref _pagedOut);
        if (ranges != null) Prefetch(ranges);

        // The screens are waking: let a screen link Windows dropped or refused while they were off be made again now, in
        // the background, rather than by the next capture.
        DxgiDesktopCapturer.NoteUserReturn();
        if (KeepScreenLinkOpen && DxgiDesktopCapturer.IsLinkWanted)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static _ => KeepScreenLink(), null);
        }
    }

    /// <summary>A capture (hotkey, region overlay, screenshot task) started: like <see cref="NotifyActivity"/>, and its
    /// pages count toward the set kept in memory for the next capture.</summary>
    internal static void NotifyCaptureActivity()
    {
        Volatile.Write(ref _captureSinceRelease, 1);
        NotifyActivityCore(forCapture: true);
    }

    /// <summary>Something other than a capture ran (an editor, the main window, a recording): its pages are not learned.</summary>
    internal static void NotifyOtherActivity()
    {
        Volatile.Write(ref _otherSinceRelease, 1);
        NotifyActivity();
    }

    internal static void NotifyActivity() => NotifyActivityCore(forCapture: false);

    private static void NotifyActivityCore(bool forCapture)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? previousRetry;
        CancellationTokenSource? previousDrift;
        lock (Sync)
        {
            Interlocked.Increment(ref _ticket);
            previous = _delayCts;
            _delayCts = null;
            previousRetry = ClearDeferredTidyLocked();
            previousDrift = _driftCts;
            _driftCts = null;
        }

        // Run Wake() AFTER incrementing _ticket under Sync so a concurrent PagePrivateDataOut() either
        // sees the new ticket and prefetches its own ranges, or already published them for Wake() to prefetch.
        Wake(forCapture);
        CancelQuietly(previous);
        CancelQuietly(previousRetry);
        CancelQuietly(previousDrift);
    }

    internal static void Schedule() => ScheduleAfter(QuietDelayMilliseconds);

    /// <summary>
    /// The start-up warm-up's release: runs <paramref name="quietDelayMs"/> after its rehearsal (already parked at 1x1), so
    /// the full-size buffers the rehearsal drew with are freed right away instead of through the first seconds of tray
    /// idle. That release also frees Skia's text and path atlases the rehearsal filled (later releases keep them, as
    /// captures reuse them), and is followed by one usual release once the rest of start-up has settled.
    /// </summary>
    internal static void ScheduleStartupRelease(int quietDelayMs)
    {
        Volatile.Write(ref _startupReleasePending, 1);
        ScheduleAfter(quietDelayMs);
    }

    /// <summary>
    /// Runs the idle release once ShareX has been quiet for <paramref name="quietDelayMs"/>.
    /// (Not a Schedule overload: tests and tools find Schedule() by name.)
    /// </summary>
    internal static void ScheduleAfter(int quietDelayMs)
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        CancellationTokenSource cts = new();
        CancellationTokenSource? previous;
        CancellationTokenSource? previousRetry;
        CancellationTokenSource? previousDrift;
        long ticket;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
            {
                cts.Dispose();
                return;
            }

            ticket = Interlocked.Increment(ref _ticket);
            previous = _delayCts;
            _delayCts = cts;
            previousRetry = ClearDeferredTidyLocked();
            previousDrift = _driftCts;
            _driftCts = null;
        }

        CancelQuietly(previous);
        CancelQuietly(previousRetry);
        CancelQuietly(previousDrift);
        _ = RunWhenQuietAsync(ticket, cts, Math.Max(0, quietDelayMs));
    }

    // The user's choice (2026-12-04): keep the screen-capture link open between captures, closed while a fullscreen app
    // or game is in front. Costs graphics memory while idle: each screen's duplication and last-frame texture in ShareX
    // plus dwm's copy for the duplication (measured ~75 MB + ~47 MB on a 1920x1080 plus 5120x1440 pair).
    internal static bool KeepScreenLinkOpen { get; set; } = true;
    private const int ScreenLinkKeeperIntervalMs = 1000;
    // After a fullscreen app or game was in front, the link opens again only once none has been for this long, so quick
    // switches out of a game and back do not open and close it each time (each can change how the game's screen is drawn).
    private const long ReopenAfterFullscreenMs = 10_000;
    private static long _fullscreenSeenAt = -ReopenAfterFullscreenMs;
    private static Timer? _screenLinkKeeper;

    private static void StartScreenLinkKeeper()
    {
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0) return;
            _screenLinkKeeper ??= new Timer(static _ => KeepScreenLink(), null, ScreenLinkKeeperIntervalMs, ScreenLinkKeeperIntervalMs);
        }
    }

    // Checked again under the lock: a DXGI capture may want the link back meanwhile, and its idle release only starts a
    // keeper when none is set.
    private static void StopScreenLinkKeeperIfUnwanted()
    {
        Timer? keeper;
        lock (Sync)
        {
            if (DxgiDesktopCapturer.IsLinkWanted) return;
            keeper = _screenLinkKeeper;
            _screenLinkKeeper = null;
        }

        keeper?.Dispose();
    }

    // Once a second: a fullscreen app or game in front closes the link (an open one can cost it frame time); otherwise
    // the link is kept usable (new frames cached, dropped links replaced), from 10 s after the last fullscreen app.
    // Captures in progress are left alone.
    private static void KeepScreenLink()
    {
        if (Volatile.Read(ref _shutdown) != 0 || !OperatingSystem.IsWindows() ||
            RegionCaptureIntegration.IsCaptureInFlight || RegionCaptureIntegration.ActiveWindowCount > 0)
        {
            return;
        }

        if (!DxgiDesktopCapturer.IsLinkWanted)
        {
            // Captures stopped using the link (HDR colour correction): the idle release closes it, so stop ticking. The
            // next idle release after a DXGI capture starts the keeper again.
            StopScreenLinkKeeperIfUnwanted();
            return;
        }

        try
        {
            long now = Environment.TickCount64;
            if (IsForegroundFullscreen())
            {
                Volatile.Write(ref _fullscreenSeenAt, now);
                DxgiDesktopCapturer.ReleaseLink();
            }
            else if (now - Volatile.Read(ref _fullscreenSeenAt) >= ReopenAfterFullscreenMs)
            {
                DxgiDesktopCapturer.RefreshLink();
            }
        }
        catch (Exception e)
        {
            DebugHelper.WriteException(e, "Screen link keeper failed.");
        }
    }

    internal static void Shutdown()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? previousRetry;
        CancellationTokenSource? previousDrift;
        Timer? linkKeeper;
        lock (Sync)
        {
            linkKeeper = _screenLinkKeeper;
            _screenLinkKeeper = null;
            Volatile.Write(ref _shutdown, 1);
            Interlocked.Increment(ref _ticket);
            previous = _delayCts;
            _delayCts = null;
            previousRetry = ClearDeferredTidyLocked();
            previousDrift = _driftCts;
            _driftCts = null;
        }

        CancelQuietly(previous);
        CancelQuietly(previousRetry);
        CancelQuietly(previousDrift);
        linkKeeper?.Dispose();
        Interlocked.Exchange(ref _pagedOut, null);
        Interlocked.Exchange(ref _overflowForCapture, null);
        if (OperatingSystem.IsWindows())
        {
            UserReturnWatcher.Stop();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Window? janitor = _activeJanitorWindow;
            if (janitor != null)
            {
                try { janitor.Close(); } catch { }
            }
        }
    }

    internal static void ResetForTesting()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? previousRetry;
        CancellationTokenSource? previousDrift;
        lock (Sync)
        {
            Volatile.Write(ref _shutdown, 0);
            Interlocked.Increment(ref _ticket);
            previous = _delayCts;
            _delayCts = null;
            previousRetry = ClearDeferredTidyLocked();
            previousDrift = _driftCts;
            _driftCts = null;
        }

        CancelQuietly(previous);
        CancelQuietly(previousRetry);
        CancelQuietly(previousDrift);
        Interlocked.Exchange(ref _pagedOut, null);
        Interlocked.Exchange(ref _overflowForCapture, null);
        _hot = [];
        _hotByAge = [];
        _out = [];
        _overflow = [];
        _overflowToRead = [];
        _hotAgeFallbackLogged = false;
        Volatile.Write(ref _hotBytes, 0);
        Volatile.Write(ref _hotBytesLogged, 0);
        Volatile.Write(ref _captureSinceRelease, 0);
        Volatile.Write(ref _otherSinceRelease, 1);
        Volatile.Write(ref _releaseCompletedCount, 0);
        Volatile.Write(ref _releaseSkippedCount, 0);
        Volatile.Write(ref _startupReleasePending, 0);
        Volatile.Write(ref _heapTidyCount, 0);
        Volatile.Write(ref _tidyDeferredCount, 0);
        Volatile.Write(ref _tidyRetryAttemptCount, 0);
        NoteFullCollection(GC.CollectionCount(GC.MaxGeneration));
        Volatile.Write(ref _quietMaintenanceCompletedCount, 0);
        Volatile.Write(ref _pendingContextLossFinalizerSweeps, 0);
        Volatile.Write(ref _pendingImageWindowGpuTrim, 0);
        lock (LiveWindows)
        {
            LiveWindows.Clear();
        }
        SeedExistingWindows();
        EnsureCompositorContextLossHooked(null);
        QuietDelayMilliseconds = DefaultQuietMilliseconds;
        TidyRetryDelayMilliseconds = DefaultTidyRetryDelayMilliseconds;
        MaxTidyRetryAttempts = DefaultMaxTidyRetryAttempts;
        TidyAllocationThresholdBytes = DefaultTidyAllocationThresholdBytes;
        TidyCommitThresholdBytes = DefaultTidyCommitThresholdBytes;
        TidyExcessCommitThresholdBytes = DefaultTidyExcessCommitThresholdBytes;
        FullscreenCheckOverride = null;
        EnableAggressiveGc = false;
    }

    // Must be called while holding Sync.
    private static CancellationTokenSource? ClearDeferredTidyLocked()
    {
        Volatile.Write(ref _tidyDeferred, false);
        Volatile.Write(ref _tidyDeferredByMouseHook, false);
        _tidyDeferredTicket = 0;
        _tidyRetryAttempt = 0;
        _tidyDeferLogged = false;
        CancellationTokenSource? previous = _tidyRetryCts;
        _tidyRetryCts = null;
        return previous;
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts != null)
        {
            // Cancel only; RunWhenQuietAsync disposes its own CTS in finally.
            try { cts.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }
    }

    private static void OnWindowOpened(Window window)
    {
        if (ReferenceEquals(window, _activeJanitorWindow)) return;
        TrackLiveWindow(window);
        EnsureCompositorContextLossHooked(ElementComposition.GetElementVisual(window)?.Compositor);
        // The overlay, scrolling capture and the task-completed toast are part of a capture; any other window (editor,
        // settings, main window) is not, and its pages are not learned as the captures' own.
        bool partOfCapture = IsPartOfCapture(window);
        if (!partOfCapture)
        {
            Volatile.Write(ref _otherSinceRelease, 1);
        }

        if (HoldsImage(window))
        {
            if (partOfCapture) NotifyCaptureActivity();
            else NotifyActivity();
        }
    }

    private static bool IsPartOfCapture(Window window) => window.GetType().Name is
        "RegionCaptureWindow" or "ScrollingCaptureWindow" or "ScrollingCaptureRegionWindow" or "NotificationWindow";

    private static void OnWindowClosed(Window window)
    {
        if (ReferenceEquals(window, _activeJanitorWindow)) return;
        UntrackLiveWindow(window);
        if (HoldsImage(window))
        {
            Schedule();
        }
    }

    private static async Task RunWhenQuietAsync(long ticket, CancellationTokenSource cts, int delayMs)
    {
        CancellationToken token = cts.Token;
        try
        {
            if (delayMs > 0)
            {
                try
                {
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }
            }

            if (token.IsCancellationRequested || Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing || ticket != Volatile.Read(ref _ticket))
            {
                Interlocked.Increment(ref _releaseSkippedCount);
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() => ExecuteScopedReleaseOnUiAsync(ticket, token));
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _releaseSkippedCount);
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Idle memory cleanup failed.");
        }
        finally
        {
            bool schedulePostReleaseLossRetry = false;
            lock (Sync)
            {
                if (ReferenceEquals(_delayCts, cts))
                {
                    _delayCts = null;
                    schedulePostReleaseLossRetry =
                        _initialized &&
                        Volatile.Read(ref _shutdown) == 0 &&
                        !ApplicationLifecycle.IsClosing &&
                        !cts.IsCancellationRequested &&
                        ticket == Volatile.Read(ref _ticket) &&
                        !Volatile.Read(ref _tidyDeferred) &&
                        Volatile.Read(ref _startupReleasePending) == 0 &&
                        Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0;
                }
            }

            if (schedulePostReleaseLossRetry)
            {
                _ = Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (CanReleaseOnUi(ticket, CancellationToken.None) &&
                        !Volatile.Read(ref _tidyDeferred) &&
                        Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0)
                    {
                        ScheduleDeferredTidyRetry(
                            ticket,
                            nextAttempt: 1,
                            Math.Max(0, TidyRetryDelayMilliseconds),
                            "context loss during idle release",
                            deferredByMouseHook: false);
                    }
                });
            }

            cts.Dispose();
        }
    }

    internal static async Task ExecuteScopedReleaseOnUiAsync(long ticket, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();

        bool acquired = false;
        // Once this release has done its own work (overlay trim, GPU flush, maybe a heap tidy) without paging out, the
        // pages it touched would look like the next capture's: that period is then not learned (see finally).
        bool releaseWorked = false;
        bool pagedOut = false;
        try
        {
            await ReleaseGate.WaitAsync(token);
            acquired = true;

            if (!CanReleaseOnUi(ticket, token))
            {
                if (CanRunQuietGpuMaintenanceOnUi(ticket, token))
                {
                    bool didQuietWork = await ExecuteImageWindowQuietMaintenanceOnUiAsync(ticket, token, periodicRecheck: false);
                    if (didQuietWork)
                    {
                        releaseWorked = true;
                        Interlocked.Increment(ref _quietMaintenanceCompletedCount);
                        return;
                    }
                }

                Interlocked.Increment(ref _releaseSkippedCount);
                return;
            }

            // The start-up release is the first release before any user capture (see ScheduleStartupRelease). Once
            // the user has captured, the atlases are that capture's and the usual release applies.
            bool startupRelease = Volatile.Read(ref _startupReleasePending) != 0;
            if (startupRelease && RegionCaptureIntegration.HasUserCaptureActivity)
            {
                Volatile.Write(ref _startupReleasePending, 0);
                startupRelease = false;
            }

            // Which paged-out pages the capture brought back, read before this release's own work (overlay trim, GPU
            // flush, heap tidy) touches more of them: only the capture's pages are learned (see _hot). The address-space
            // walk runs off the UI thread; it reads no UI state.
            MemoryRange[]? usedByCapture = null;
            double snapshotMs = 0;
            if (OperatingSystem.IsWindows() && !startupRelease &&
                Volatile.Read(ref _captureSinceRelease) != 0 && Volatile.Read(ref _otherSinceRelease) == 0)
            {
                long snapshotStart = System.Diagnostics.Stopwatch.GetTimestamp();
                MemoryRange[] residentNow = (await Task.Run(() => FindResidentPrivateRuns())).Resident;
                snapshotMs = System.Diagnostics.Stopwatch.GetElapsedTime(snapshotStart).TotalMilliseconds;
                if (!CanReleaseOnUi(ticket, token))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }

                usedByCapture = IntersectRanges(residentNow, _out);
            }

            // Release pooled snapshot tiles before the janitor frame so time passes before TrimIdle's driver trim,
            // then shrink any parked reusable overlay swapchain from full desktop size down to 1x1 off-screen.
            releaseWorked = true;
            if (OperatingSystem.IsWindows())
            {
                DxgiDesktopCapturer.ReleasePooledTilesForIdle();
            }
            await RegionCaptureIntegration.TrimParkedWindowForIdleAsync();
            if (!CanReleaseOnUi(ticket, token))
            {
                Interlocked.Increment(ref _releaseSkippedCount);
                return;
            }

            await ResetHiddenWindowsRenderTargetsAsync(token);
            if (!CanReleaseOnUi(ticket, token))
            {
                Interlocked.Increment(ref _releaseSkippedCount);
                return;
            }

            bool deferTidy = false;
            string? deferReason = null;
            bool deferredByMouseHook = false;
            if (Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0)
            {
                if (TryGetTidyWaitReason(out string? lossWaitReason, out bool lossByMouseHook))
                {
                    deferTidy = true;
                    deferReason = lossWaitReason;
                    deferredByMouseHook = lossByMouseHook;
                }
                else
                {
                    int seenLossCount = Interlocked.Exchange(ref _pendingContextLossFinalizerSweeps, 0);
                    if (!await Task.Run(CollectFinalizableGpuWrappers))
                    {
                        Interlocked.Add(ref _pendingContextLossFinalizerSweeps, seenLossCount);
                        deferTidy = true;
                        deferReason = "mouse hook installed";
                        deferredByMouseHook = true;
                    }
                    if (!CanReleaseOnUi(ticket, token))
                    {
                        Interlocked.Increment(ref _releaseSkippedCount);
                        return;
                    }
                }
            }

            // Flush Skia and trim ANGLE's D3D11 device via a nonactivating offscreen 1x1 janitor frame when
            // placement strictly outside all displays is verified.
            Volatile.Write(ref _pendingImageWindowGpuTrim, 0);
            await RenderJanitorTrimFrameAsync(ticket, token, purgeAllGpuResources: startupRelease);
            if (!CanReleaseOnUi(ticket, token))
            {
                Interlocked.Increment(ref _releaseSkippedCount);
                return;
            }

            // Release ShareX-owned caches: Skia scaled-preview resource cache, FastPngWriter private pool,
            // and idle DXGI desktop duplications/staging textures/driver trim (keeping warm D3D11 devices).
            SKGraphics.PurgeResourceCache();
            FastPngWriter.ReleaseBuffers();
            if (OperatingSystem.IsWindows())
            {
                // The screen link (desktop duplication) stays open across idle unless a fullscreen app is in front, so the
                // next capture starts warm; the keeper below closes it for fullscreen apps and keeps it usable.
                // The fullscreen check comes last, so it runs only when a link is wanted (the IdleRamPurge tests count it).
                bool keepLink = KeepScreenLinkOpen && DxgiDesktopCapturer.IsLinkWanted && !IsForegroundFullscreen();
                DxgiDesktopCapturer.TrimIdle(keepLink);
                if (KeepScreenLinkOpen && DxgiDesktopCapturer.IsLinkWanted)
                {
                    StartScreenLinkKeeper();
                }

                // Wait briefly off the blocking UI path and issue a follow-up Flush + IDXGIDevice3.Trim() so the driver
                // retires system-memory backing of recently released snapshot tiles; cancels cleanly on wake.
                if (!await WaitAndRetireIdleTrimOnUiAsync(ticket, token, quietMaintenanceOnly: false))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }
            }

            // Captures leave big finished buffers on the large-object heap (a PNG encoded into a growing stream drops
            // several 0.1-16 MB arrays), and the GC frees those only in a full collection. When the runtime stops
            // running those on its own they pile up (a copy running 17 h held 580 MB of them plus 280 MB of gaps).
            // Then one full collection here frees them, closes the gaps and gives the freed memory back to Windows.
            if (!EnableAggressiveGc && ShouldTidyHeap(Volatile.Read(ref _otherSinceRelease) != 0))
            {
                if (TryGetTidyWaitReason(out string? waitReason, out bool byMouseHook))
                {
                    deferTidy = true;
                    deferReason = waitReason;
                    deferredByMouseHook = byMouseHook;
                }
                else
                {
                    if (!CanReleaseOnUi(ticket, token))
                    {
                        Interlocked.Increment(ref _releaseSkippedCount);
                        return;
                    }

                    if (!await Task.Run(TidyHeap))
                    {
                        deferTidy = true;
                        deferReason = "mouse hook installed";
                        deferredByMouseHook = true;
                    }
                }
            }

            if (EnableAggressiveGc)
            {
                if (!CanReleaseOnUi(ticket, token))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }

                await Task.Run(() =>
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));

                if (!CanReleaseOnUi(ticket, token))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }

                await Task.Run(GC.WaitForPendingFinalizers);

                if (!CanReleaseOnUi(ticket, token))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }

                await Task.Run(() =>
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));
            }

            if (!startupRelease && !deferTidy && Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0)
            {
                deferTidy = true;
                deferReason = "context loss during idle release";
            }

            // Unlock resident non-shareable private pages into Windows standby/compressed RAM while leaving
            // R2R shared DLL mappings and the pages captures use (the hot set) resident, so idle PrivateWS drops to the
            // hot set plus a few MB and Wake() prefetches the rest in bulk.
            if (OperatingSystem.IsWindows() &&
                !deferTidy &&
                CanReleaseOnUi(ticket, token) &&
                !AnyWindowActive() &&
                !ShareX.Tools.MouseHighlighterManager.IsManuallyActive &&
                !TryGetTidyWaitReason(out _, out _))
            {
                // Learn only from a period with a capture and nothing else (never from start-up). The flags are read again
                // here: a window opened since the snapshot sets "other" without stopping this release.
                bool capture = Interlocked.Exchange(ref _captureSinceRelease, 0) != 0;
                bool other = Interlocked.Exchange(ref _otherSinceRelease, 0) != 0;
                var pagedRanges = PagePrivateDataOut(capture && !other ? usedByCapture : null, snapshotMs);
                pagedOut = true;
                bool stillQuiet;
                lock (Sync)
                {
                    stillQuiet = ticket == Volatile.Read(ref _ticket) &&
                        !token.IsCancellationRequested &&
                        Volatile.Read(ref _shutdown) == 0;
                    if (stillQuiet)
                    {
                        PublishForWake();
                    }
                }

                // After the start-up release, the follow-up release below starts its own drift monitor.
                if (stillQuiet && !startupRelease)
                {
                    int gen0AtTrim = GC.CollectionCount(0);
                    StartIdleDriftMonitor(ticket, gen0AtTrim);
                }
                else if (!stillQuiet && pagedRanges != null && Volatile.Read(ref _shutdown) == 0)
                {
                    Prefetch(pagedRanges);
                }
            }

            Interlocked.Increment(ref _releaseCompletedCount);

            if (startupRelease)
            {
                // The start-up release runs while the rest of start-up may still be finishing; that work touches pages
                // again, so one usual release after the usual quiet period trims the working set back to where it was
                // (and re-arms the drift monitor and a deferred tidy, which this one leaves to it).
                Volatile.Write(ref _startupReleasePending, 0);
                if (!token.IsCancellationRequested)
                {
                    Schedule();
                }
            }
            else if ((deferTidy || Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0) && !token.IsCancellationRequested)
            {
                ScheduleDeferredTidyRetry(
                    ticket,
                    nextAttempt: 1,
                    Math.Max(0, TidyRetryDelayMilliseconds),
                    deferReason ?? "context loss during idle release",
                    deferredByMouseHook);
            }
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _releaseSkippedCount);
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Idle memory release pass failed.");
        }
        finally
        {
            if (releaseWorked && !pagedOut)
            {
                Volatile.Write(ref _otherSinceRelease, 1);
            }

            if (acquired)
            {
                ReleaseGate.Release();
            }
        }
    }

    /// <summary>
    /// Waits <see cref="IdleRetireTrimDelayMs"/> off the blocking UI path and issues a non-blocking deferred
    /// Flush + <c>IDXGIDevice3.Trim()</c> via <see cref="DxgiDesktopCapturer.TryRetireIdleTrim"/>. If the 1 Hz
    /// screen-link keeper momentarily holds <see cref="DxgiDesktopCapturer.SyncLock"/>, retries once asynchronously
    /// after <see cref="IdleRetireTrimRetryDelayMs"/> and logs if still skipped. Returns false only if cancelled or
    /// invalidated by the UI guard during the wait.
    /// </summary>
    private static async Task<bool> WaitAndRetireIdleTrimOnUiAsync(
        long ticket,
        CancellationToken token,
        bool quietMaintenanceOnly)
    {
        try
        {
            await Task.Delay(IdleRetireTrimDelayMs, token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (!(quietMaintenanceOnly ? CanRunQuietGpuMaintenanceOnUi(ticket, token) : CanReleaseOnUi(ticket, token)))
        {
            return false;
        }

        DxgiDesktopCapturer.RetireIdleTrimOutcome outcome = DxgiDesktopCapturer.TryRetireIdleTrim();
        if (outcome == DxgiDesktopCapturer.RetireIdleTrimOutcome.LockBusy)
        {
            try
            {
                await Task.Delay(IdleRetireTrimRetryDelayMs, token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            if (!(quietMaintenanceOnly ? CanRunQuietGpuMaintenanceOnUi(ticket, token) : CanReleaseOnUi(ticket, token)))
            {
                return false;
            }

            outcome = DxgiDesktopCapturer.TryRetireIdleTrim();
            if (outcome is DxgiDesktopCapturer.RetireIdleTrimOutcome.LockBusy
                or DxgiDesktopCapturer.RetireIdleTrimOutcome.LiveSnapshot
                or DxgiDesktopCapturer.RetireIdleTrimOutcome.DeviceBeingMade)
            {
                DebugHelper.WriteLine($"DXGI deferred idle trim skipped after retry ({outcome}).");
            }
        }
        else if (outcome is DxgiDesktopCapturer.RetireIdleTrimOutcome.LiveSnapshot
            or DxgiDesktopCapturer.RetireIdleTrimOutcome.DeviceBeingMade)
        {
            DebugHelper.WriteLine($"DXGI deferred idle trim skipped ({outcome}).");
        }

        return true;
    }

    private static void ScheduleDeferredTidyRetry(
        long expectedTicket,
        int nextAttempt,
        int delayMs,
        string? reason,
        bool deferredByMouseHook,
        CancellationTokenSource? activeRetryCts = null)
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        int maxAttempts = Math.Max(0, MaxTidyRetryAttempts);
        CancellationTokenSource? cts = null;
        CancellationTokenSource? previous = null;
        bool shouldLogFirstDefer = false;
        bool shouldLogExhausted = false;
        bool shortenImmediately = false;
        int effectiveDelayMs = delayMs;

        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing ||
                expectedTicket != Volatile.Read(ref _ticket))
            {
                return;
            }

            // If an in-flight retry was already superseded (for example by OnMouseHooksCleared installing
            // a shorter retry CTS), leave the replacement untouched.
            if (activeRetryCts != null && !ReferenceEquals(_tidyRetryCts, activeRetryCts))
            {
                return;
            }

            if (nextAttempt == 1)
            {
                Interlocked.Increment(ref _tidyDeferredCount);
            }

            if (nextAttempt > maxAttempts)
            {
                previous = ClearDeferredTidyLocked();
                shouldLogExhausted = maxAttempts > 0;
            }
            else
            {
                Volatile.Write(ref _tidyDeferred, true);
                Volatile.Write(ref _tidyDeferredByMouseHook, deferredByMouseHook);
                _tidyDeferredTicket = expectedTicket;
                _tidyRetryAttempt = nextAttempt;

                // Explicit StoreLoad barrier closing the Dekker race where the last mouse hook was removed
                // between TryGetTidyWaitReason() and setting _tidyDeferredByMouseHook = true.
                if (deferredByMouseHook)
                {
                    Interlocked.MemoryBarrier();
                    if (!LowLevelMouseHooks.AnyInstalled)
                    {
                        Volatile.Write(ref _tidyDeferredByMouseHook, false);
                        effectiveDelayMs = Math.Max(0, QuietDelayMilliseconds);
                        shortenImmediately = true;
                    }
                }

                if (!_tidyDeferLogged)
                {
                    _tidyDeferLogged = true;
                    shouldLogFirstDefer = true;
                }

                cts = new CancellationTokenSource();
                previous = _tidyRetryCts;
                _tidyRetryCts = cts;
            }
        }

        if (previous != null && !ReferenceEquals(previous, activeRetryCts))
        {
            CancelQuietly(previous);
        }

        if (shouldLogFirstDefer)
        {
            string suffix = shortenImmediately ? " (mouse hook already cleared)" : string.Empty;
            DebugHelper.WriteLine(
                $"Idle heap tidy deferred ({reason ?? "busy"}); retrying in {effectiveDelayMs} ms (up to {maxAttempts} attempts){suffix}.");
        }
        else if (shouldLogExhausted)
        {
            DebugHelper.WriteLine(
                $"Idle heap tidy retry limit ({maxAttempts}) reached; waiting for next idle pass.");
        }

        if (cts != null)
        {
            _ = RunDeferredTidyRetryAsync(expectedTicket, nextAttempt, cts, effectiveDelayMs);
        }
    }

    private static void OnMouseHooksCleared()
    {
        if (!Volatile.Read(ref _tidyDeferredByMouseHook))
        {
            return;
        }

        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        CancellationTokenSource? cts;
        CancellationTokenSource? previous;
        long ticket;
        int attempt;
        int delayMs = Math.Max(0, QuietDelayMilliseconds);

        lock (Sync)
        {
            if (!Volatile.Read(ref _tidyDeferred) ||
                !Volatile.Read(ref _tidyDeferredByMouseHook) ||
                Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing)
            {
                return;
            }

            Volatile.Write(ref _tidyDeferredByMouseHook, false);
            ticket = _tidyDeferredTicket;
            if (ticket != Volatile.Read(ref _ticket))
            {
                previous = ClearDeferredTidyLocked();
                cts = null;
                attempt = 0;
            }
            else
            {
                attempt = Math.Max(1, _tidyRetryAttempt);
                cts = new CancellationTokenSource();
                previous = _tidyRetryCts;
                _tidyRetryCts = cts;
            }
        }

        CancelQuietly(previous);

        if (cts != null)
        {
            _ = RunDeferredTidyRetryAsync(ticket, attempt, cts, delayMs);
        }
    }

    // Clears deferred state only if activeRetryCts is still the active retry CTS for this ticket.
    // Prevents a superseded retry (cancelled by OnMouseHooksCleared) from killing its replacement.
    private static void ClearDeferredTidyIfActive(long ticket, CancellationTokenSource activeRetryCts)
    {
        lock (Sync)
        {
            if (_tidyDeferredTicket == ticket && ReferenceEquals(_tidyRetryCts, activeRetryCts))
            {
                ClearDeferredTidyLocked();
            }
        }
    }

    // Clears deferred state for this ticket once tidy completed or is no longer needed, cancelling any
    // replacement retry queued for the same ticket.
    private static void ClearDeferredTidyOnComplete(long ticket, CancellationTokenSource activeRetryCts)
    {
        CancellationTokenSource? previous = null;
        lock (Sync)
        {
            if (_tidyDeferredTicket == ticket)
            {
                previous = ClearDeferredTidyLocked();
            }
        }

        if (previous != null && !ReferenceEquals(previous, activeRetryCts))
        {
            CancelQuietly(previous);
        }
    }

    private static async Task RunDeferredTidyRetryAsync(long ticket, int attempt, CancellationTokenSource cts, int delayMs)
    {
        CancellationToken token = cts.Token;
        try
        {
            if (delayMs > 0)
            {
                try
                {
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            if (token.IsCancellationRequested || Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing || ticket != Volatile.Read(ref _ticket))
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() => ExecuteDeferredTidyOnUiAsync(ticket, attempt, cts, token));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ClearDeferredTidyIfActive(ticket, cts);
            DebugHelper.WriteException(ex, "Deferred idle heap tidy failed.");
        }
        finally
        {
            lock (Sync)
            {
                if (ReferenceEquals(_tidyRetryCts, cts))
                {
                    _tidyRetryCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private static async Task ExecuteDeferredTidyOnUiAsync(long ticket, int attempt, CancellationTokenSource cts, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();

        bool acquired = false;
        try
        {
            await ReleaseGate.WaitAsync(token);
            acquired = true;

            if (!CanReleaseOnUi(ticket, token))
            {
                ClearDeferredTidyIfActive(ticket, cts);
                return;
            }

            Interlocked.Increment(ref _tidyRetryAttemptCount);

            bool needsHeapTidy = !EnableAggressiveGc && ShouldTidyHeap(Volatile.Read(ref _otherSinceRelease) != 0);
            bool needsLossSweep = Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0;
            if (!needsHeapTidy && !needsLossSweep)
            {
                ClearDeferredTidyOnComplete(ticket, cts);
                return;
            }

            if (TryGetTidyWaitReason(out string? waitReason, out bool byMouseHook))
            {
                ScheduleDeferredTidyRetry(
                    ticket,
                    attempt + 1,
                    Math.Max(0, TidyRetryDelayMilliseconds),
                    waitReason,
                    byMouseHook,
                    cts);
                return;
            }

            if (!CanReleaseOnUi(ticket, token))
            {
                ClearDeferredTidyIfActive(ticket, cts);
                return;
            }

            Volatile.Write(ref _tidyDeferredByMouseHook, false);
            // A full collection touches the whole live heap: those pages must not be learned as the next capture's.
            Volatile.Write(ref _otherSinceRelease, 1);

            bool completedWork;
            int seenLossCount = needsLossSweep ? Interlocked.Exchange(ref _pendingContextLossFinalizerSweeps, 0) : 0;
            if (needsHeapTidy)
            {
                (bool tidied, bool finalizersCompleted) = await Task.Run(TidyHeapCore);
                if (seenLossCount > 0 && !finalizersCompleted)
                {
                    Interlocked.Add(ref _pendingContextLossFinalizerSweeps, seenLossCount);
                }
                completedWork = tidied && (seenLossCount == 0 || finalizersCompleted);
            }
            else
            {
                completedWork = await Task.Run(CollectFinalizableGpuWrappers);
                if (!completedWork && seenLossCount > 0)
                {
                    Interlocked.Add(ref _pendingContextLossFinalizerSweeps, seenLossCount);
                }
            }

            if (completedWork)
            {
                if (needsLossSweep && CanReleaseOnUi(ticket, token) && !IsForegroundFullscreen())
                {
                    Volatile.Write(ref _pendingImageWindowGpuTrim, 0);
                    await RenderJanitorTrimFrameAsync(ticket, token, purgeAllGpuResources: false);
                }
                if (!token.IsCancellationRequested && Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0)
                {
                    ScheduleDeferredTidyRetry(
                        ticket,
                        attempt + 1,
                        Math.Max(0, TidyRetryDelayMilliseconds),
                        "context loss during deferred GPU trim",
                        deferredByMouseHook: false,
                        cts);
                }
                else
                {
                    ClearDeferredTidyOnComplete(ticket, cts);
                }
            }
            else if (!token.IsCancellationRequested)
            {
                ScheduleDeferredTidyRetry(
                    ticket,
                    attempt + 1,
                    Math.Max(0, TidyRetryDelayMilliseconds),
                    "mouse hook installed",
                    deferredByMouseHook: true,
                    cts);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ClearDeferredTidyIfActive(ticket, cts);
            DebugHelper.WriteException(ex, "Deferred idle heap tidy pass failed.");
        }
        finally
        {
            if (acquired)
            {
                ReleaseGate.Release();
            }
        }
    }

    // Finished large buffers pile up only when the runtime stops running full collections on its own (in a copy
    // whose big font cache made the GC wait for hours). So: tidy after the allocation threshold has passed with no
    // full collection since the last one seen (any full collection the runtime ran itself resets the count), or after
    // non-capture work (editor, scrolling capture, main window) left the GC holding substantial excess committed
    // memory, which natural non-aggressive collections do not decommit back to Windows.
    internal static bool ShouldTidyHeap(bool afterOtherWork)
    {
        int fullGcs = GC.CollectionCount(GC.MaxGeneration);
        bool naturalFullGcRan = fullGcs != Volatile.Read(ref _fullGcCountSeen);
        if (naturalFullGcRan)
        {
            NoteFullCollection(fullGcs);
        }

        if (!naturalFullGcRan &&
            GC.GetTotalAllocatedBytes(precise: false) - Volatile.Read(ref _allocatedAtLastFullGc) >= TidyAllocationThresholdBytes)
        {
            return true;
        }

        if (afterOtherWork)
        {
            GCMemoryInfo info = GC.GetGCMemoryInfo();
            long committed = info.TotalCommittedBytes;
            long liveEstimate = Math.Max(0L, info.HeapSizeBytes - info.FragmentedBytes);
            if (committed >= TidyCommitThresholdBytes &&
                committed - liveEstimate >= TidyExcessCommitThresholdBytes)
            {
                return true;
            }
        }

        return false;
    }

    private static void NoteFullCollection(int fullGcCount)
    {
        Volatile.Write(ref _fullGcCountSeen, fullGcCount);
        Volatile.Write(ref _allocatedAtLastFullGc, GC.GetTotalAllocatedBytes(precise: false));
    }

    // A blocking collection pauses every managed thread, ShareX's low-level mouse hooks too (mouse hotkeys, the mouse
    // highlighter), and while one is installed Windows holds every mouse event on the PC until it answers. So the tidy
    // waits while one is installed, or while a real fullscreen app (a game or fullscreen video) is in front, then
    // retries on a bounded cooldown without running another janitor frame.
    internal static bool IsBusyForStartupTidy() => TryGetTidyWaitReason(out _, out _);

    private static bool TryGetTidyWaitReason(out string? reason, out bool byMouseHook)
    {
        if (LowLevelMouseHooks.AnyInstalled)
        {
            reason = "mouse hook installed";
            byMouseHook = true;
            return true;
        }

        if (IsForegroundFullscreenForTidy())
        {
            reason = "fullscreen window";
            byMouseHook = false;
            return true;
        }

        reason = null;
        byMouseHook = false;
        return false;
    }

    /// <summary>A game or other fullscreen app is in front (the same check the idle tidy waits on).</summary>
    internal static bool IsForegroundFullscreen() => IsForegroundFullscreenForTidy();

    private static bool IsForegroundFullscreenForTidy()
    {
        Func<bool>? testOverride = FullscreenCheckOverride;
        if (testOverride != null)
        {
            return testOverride();
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        IntPtr handle = NativeMethods.GetForegroundWindow();
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        bool isD3DFullscreen =
            SHQueryUserNotificationState(out int notificationState) == 0 &&
            notificationState == QunsRunningD3DFullScreen;
        if (isD3DFullscreen)
        {
            return true;
        }

        return IsWindowHandleFullscreenForTidy(handle);
    }

    internal static bool IsWindowHandleFullscreenForTidy(IntPtr handle)
    {
        if (!OperatingSystem.IsWindows() || handle == IntPtr.Zero ||
            NativeMethods.IsIconic(handle) || !NativeMethods.IsWindowVisible(handle) ||
            NativeMethods.IsWindowCloaked(handle))
        {
            return false;
        }

        string className = NativeMethods.GetClassName(handle);
        if (IsDesktopShellClass(className))
        {
            return false;
        }

        if (!TryGetWindowMonitorBounds(handle, out System.Drawing.Rectangle monitorRect))
        {
            return false;
        }

        System.Drawing.Rectangle windowRect = CaptureHelpers.GetWindowRectangle(handle);
        System.Drawing.Rectangle clientRect = NativeMethods.GetClientRect(handle);
        bool isMaximized = NativeMethods.IsZoomed(handle);
        uint style = unchecked((uint)NativeMethods.GetWindowLong(handle, NativeConstants.GWL_STYLE).ToInt64());
        bool hasCaption = (style & (uint)WindowStyles.WS_CAPTION) == (uint)WindowStyles.WS_CAPTION;
        bool hasThickFrame = (style & (uint)WindowStyles.WS_THICKFRAME) != 0;

        return IsWindowFullscreenForTidy(
            isD3DFullscreen: false,
            className,
            isMinimized: false,
            isMaximized,
            hasCaption,
            hasThickFrame,
            windowRect,
            clientRect,
            monitorRect);
    }

    internal static bool IsWindowFullscreenForTidy(
        bool isD3DFullscreen,
        string? className,
        bool isMinimized,
        bool isMaximized,
        bool hasCaption,
        bool hasThickFrame,
        System.Drawing.Rectangle windowRect,
        System.Drawing.Rectangle clientRect,
        System.Drawing.Rectangle monitorRect)
    {
        if (isD3DFullscreen)
        {
            return true;
        }

        if (isMinimized || !HasPositiveArea(monitorRect) || !HasPositiveArea(windowRect) || IsDesktopShellClass(className))
        {
            return false;
        }

        if (!windowRect.Contains(monitorRect))
        {
            return false;
        }

        // With Windows' auto-hide taskbar enabled (WorkingArea == Bounds), normal maximized desktop windows
        // (both standard Win32 frames and custom-chrome WM_NCCALCSIZE windows) fill the monitor bounds even
        // though they are not fullscreen games or video players.
        if (isMaximized && (hasCaption || hasThickFrame))
        {
            return false;
        }

        // Borderless / frameless window covering the full monitor (borderless games, F11 browsers, fullscreen video).
        if (!hasCaption && !hasThickFrame)
        {
            return true;
        }

        // Non-maximized window with caption/frame style bits (for example a game positioned so its chrome sits
        // off-screen, or a custom-chrome F11 window): treat as fullscreen only if the client area covers the monitor.
        return HasPositiveArea(clientRect) && clientRect.Contains(monitorRect);
    }

    private static bool HasPositiveArea(System.Drawing.Rectangle rect) => rect.Width > 0 && rect.Height > 0;

    private static bool IsDesktopShellClass(string? className) =>
        string.Equals(className, "Progman", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(className, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(className, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetWindowMonitorBounds(IntPtr handle, out System.Drawing.Rectangle monitorRect)
    {
        IntPtr monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero)
        {
            NativeMonitorInfo info = new() { cbSize = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                monitorRect = System.Drawing.Rectangle.FromLTRB(
                    info.rcMonitor.Left,
                    info.rcMonitor.Top,
                    info.rcMonitor.Right,
                    info.rcMonitor.Bottom);
                return HasPositiveArea(monitorRect);
            }
        }

        monitorRect = System.Drawing.Rectangle.Empty;
        return false;
    }

    private static bool TidyHeap() => TidyHeapCore().Tidied;

    private static (bool Tidied, bool FinalizersCompleted) TidyHeapCore()
    {
        // Re-checked on this thread just before the pause (narrows, cannot completely close, the hook-install race).
        if (LowLevelMouseHooks.AnyInstalled) return (false, false);

        bool finalizersCompleted = false;
        long before = GC.GetTotalMemory(forceFullCollection: false);
        // Aggressive compacts every generation, the large-object heap included, and decommits the freed room. A forced
        // compacting collection freed the heap but kept the room committed (probe: heap 1049 -> 363 MB, committed
        // stayed at 1010 MB), so the process's memory did not go down.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (!LowLevelMouseHooks.AnyInstalled)
        {
            GC.WaitForPendingFinalizers();
            if (!LowLevelMouseHooks.AnyInstalled)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                finalizersCompleted = true;
            }
        }
        NoteFullCollection(GC.CollectionCount(GC.MaxGeneration));
        Interlocked.Increment(ref _heapTidyCount);

        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        double pauseMs = info.PauseDurations.Length > 0 ? info.PauseDurations[0].TotalMilliseconds : -1;
        DebugHelper.WriteLine($"Idle heap tidy: pause {pauseMs:F1} ms, heap {before / 1048576.0:F1} -> " +
            $"{GC.GetTotalMemory(forceFullCollection: false) / 1048576.0:F1} MB, GC committed {info.TotalCommittedBytes / 1048576.0:F1} MB.");
        return (true, finalizersCompleted);
    }

    internal static bool CanReleaseOnUi(long ticket, CancellationToken token)
    {
        if (!CanRunQuietGpuMaintenanceOnUi(ticket, token))
        {
            return false;
        }

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        foreach (Window window in desktop.Windows)
        {
            if (ReferenceEquals(window, _activeJanitorWindow)) continue;
            if (window.IsVisible && HoldsImage(window))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CanRunQuietGpuMaintenanceOnUi(long ticket, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();

        if (token.IsCancellationRequested ||
            Volatile.Read(ref _shutdown) != 0 ||
            ApplicationLifecycle.IsClosing ||
            ticket != Volatile.Read(ref _ticket) ||
            RegionCaptureIntegration.IsCaptureInFlight ||
            RegionCaptureIntegration.ActiveWindowCount > 0 ||
            TaskManager.IsBusy ||
            ScreenRecordManager.IsRecording)
        {
            return false;
        }

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        foreach (Window window in desktop.Windows)
        {
            if (ReferenceEquals(window, _activeJanitorWindow)) continue;
            if (window.IsVisible &&
                !RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window) &&
                window.GetType().Name is "RegionCaptureWindow" or "ScrollingCaptureRegionWindow")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Non-disruptive quiet maintenance while a passive image window (such as <c>EditorWindow</c> or
    /// <c>ScrollingCaptureWindow</c>) stays open: trims any hidden full-size parked overlay down to 1x1 when not in
    /// fullscreen, resets stale render targets on hidden windows, finalizes orphaned unmanaged GPU wrappers only when a
    /// compositor context loss actually occurred, and trims ANGLE/Skia caches when not in fullscreen, without paging out
    /// resident working-set memory.
    /// </summary>
    private static async Task<bool> ExecuteImageWindowQuietMaintenanceOnUiAsync(
        long ticket,
        CancellationToken token,
        bool periodicRecheck)
    {
        EnsureCompositorContextLossHooked(null);

        if (OperatingSystem.IsWindows())
        {
            DxgiDesktopCapturer.ReleasePooledTilesForIdle();
        }

        bool trimmedOverlay = false;
        if (RegionCaptureIntegration.HasUntrimmedParkedWindow && !IsForegroundFullscreen())
        {
            Volatile.Write(ref _otherSinceRelease, 1);
            await RegionCaptureIntegration.TrimParkedWindowForIdleAsync();
            trimmedOverlay = !RegionCaptureIntegration.HasUntrimmedParkedWindow;
        }
        if (!CanRunQuietGpuMaintenanceOnUi(ticket, token)) return trimmedOverlay;

        int resetHidden = await ResetHiddenWindowsRenderTargetsAsync(token);
        if (!CanRunQuietGpuMaintenanceOnUi(ticket, token)) return trimmedOverlay || resetHidden > 0;

        bool ranFinalizerSweep = false;
        if (Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0 &&
            !TryGetTidyWaitReason(out _, out _))
        {
            Volatile.Write(ref _otherSinceRelease, 1);
            int seenLossCount = Interlocked.Exchange(ref _pendingContextLossFinalizerSweeps, 0);
            if (await Task.Run(CollectFinalizableGpuWrappers))
            {
                ranFinalizerSweep = true;
            }
            else
            {
                Interlocked.Add(ref _pendingContextLossFinalizerSweeps, seenLossCount);
            }

            if (!CanRunQuietGpuMaintenanceOnUi(ticket, token))
            {
                return trimmedOverlay || resetHidden > 0 || ranFinalizerSweep;
            }
        }

        bool needsGpuTrim = !periodicRecheck ||
            Volatile.Read(ref _pendingImageWindowGpuTrim) != 0 ||
            trimmedOverlay ||
            resetHidden > 0 ||
            ranFinalizerSweep ||
            DxgiAngleSurfaceSource.PendingDeferredCleanupCount > 0;

        bool ranGpuTrim = false;
        if (needsGpuTrim)
        {
            if (!IsForegroundFullscreen())
            {
                Volatile.Write(ref _pendingImageWindowGpuTrim, 0);
                Volatile.Write(ref _otherSinceRelease, 1);
                await RenderJanitorTrimFrameAsync(ticket, token, purgeAllGpuResources: false, allowImageWindows: true);
                ranGpuTrim = true;
                if (!CanRunQuietGpuMaintenanceOnUi(ticket, token))
                {
                    return true;
                }
            }
            else
            {
                Volatile.Write(ref _pendingImageWindowGpuTrim, 1);
            }
        }

        bool didWork = trimmedOverlay || resetHidden > 0 || ranFinalizerSweep || ranGpuTrim;
        if (didWork)
        {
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

                // Cancellation or a non-wake event (such as an upload) during the delay skips the deferred trim
                // without bypassing StartImageWindowQuietRecheck below.
                _ = await WaitAndRetireIdleTrimOnUiAsync(ticket, token, quietMaintenanceOnly: true);
            }
        }

        if (!periodicRecheck && !token.IsCancellationRequested)
        {
            StartImageWindowQuietRecheck(ticket);
        }

        return didWork;
    }

    private static bool CollectFinalizableGpuWrappers()
    {
        if (LowLevelMouseHooks.AnyInstalled) return false;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        if (LowLevelMouseHooks.AnyInstalled) return false;
        GC.WaitForPendingFinalizers();
        if (LowLevelMouseHooks.AnyInstalled) return false;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        NoteFullCollection(GC.CollectionCount(GC.MaxGeneration));
        return true;
    }

    private static void StartImageWindowQuietRecheck(long ticket)
    {
        CancellationTokenSource recheckCts = new();
        CancellationTokenSource? previous;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing || ticket != Volatile.Read(ref _ticket))
            {
                recheckCts.Dispose();
                return;
            }
            previous = _driftCts;
            _driftCts = recheckCts;
        }

        CancelQuietly(previous);
        _ = MonitorImageWindowQuietRecheckAsync(ticket, recheckCts);
    }

    private static async Task MonitorImageWindowQuietRecheckAsync(long ticket, CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        try
        {
            while (!token.IsCancellationRequested &&
                   Volatile.Read(ref _shutdown) == 0 &&
                   !ApplicationLifecycle.IsClosing &&
                   ticket == Volatile.Read(ref _ticket))
            {
                await Task.Delay(IdleRecheckMilliseconds, token).ConfigureAwait(false);
                if (token.IsCancellationRequested ||
                    Volatile.Read(ref _shutdown) != 0 ||
                    ApplicationLifecycle.IsClosing ||
                    ticket != Volatile.Read(ref _ticket))
                {
                    return;
                }

                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (!CanRunQuietGpuMaintenanceOnUi(ticket, token)) return;
                    if (!ReleaseGate.Wait(0)) return;
                    try
                    {
                        if (CanRunQuietGpuMaintenanceOnUi(ticket, token) && !CanReleaseOnUi(ticket, token))
                        {
                            bool didWork = await ExecuteImageWindowQuietMaintenanceOnUiAsync(
                                ticket,
                                token,
                                periodicRecheck: true);
                            if (didWork)
                            {
                                Volatile.Write(ref _otherSinceRelease, 1);
                                Interlocked.Increment(ref _quietMaintenanceCompletedCount);
                            }
                        }
                    }
                    finally
                    {
                        ReleaseGate.Release();
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Image-window idle GPU recheck failed.");
        }
        finally
        {
            lock (Sync)
            {
                if (ReferenceEquals(_driftCts, cts))
                {
                    _driftCts = null;
                }
            }
            cts.Dispose();
        }
    }

    internal static bool HoldsImage(Window window)
    {
        if (RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window))
        {
            return false;
        }

        return window.GetType().Name is
            "RegionCaptureWindow" or
            "ScrollingCaptureWindow" or
            "ScrollingCaptureRegionWindow" or
            "EditorWindow" or
            "PhotoEditorWindow" or
            "PixelEditorWindow" or
            "ImageViewerWindow" or
            "ImageEffectsWindow" or
            "ImageEffectsConfirmationWindow" or
            "ImageHistoryWindow" or
            "NotificationWindow" or
            "AfterCaptureWindow" or
            "BeforeUploadWindow" or
            "PinToScreenWindow";
    }

    internal static bool TrySelectOffscreenPosition(
        IReadOnlyList<PixelRect>? screenBounds,
        double maxScaling,
        out PixelPoint position)
    {
        position = default;
        if (screenBounds == null || screenBounds.Count == 0)
        {
            return false;
        }

        double clampedScale = double.IsFinite(maxScaling) && maxScaling > 1.0 ? maxScaling : 1.0;
        int boxSize = Math.Max(16, (int)Math.Ceiling(clampedScale * 4.0));

        int minLeft = int.MaxValue;
        int minTop = int.MaxValue;
        int maxRight = int.MinValue;
        int maxBottom = int.MinValue;
        for (int i = 0; i < screenBounds.Count; i++)
        {
            PixelRect rect = screenBounds[i];
            if (rect.X < minLeft) minLeft = rect.X;
            if (rect.Y < minTop) minTop = rect.Y;
            if (rect.Right > maxRight) maxRight = rect.Right;
            if (rect.Bottom > maxBottom) maxBottom = rect.Bottom;
        }

        int maxAllowed = JanitorOffscreenMaxCoord - boxSize;
        ReadOnlySpan<PixelPoint> candidates =
        [
            new(JanitorOffscreenMinCoord, JanitorOffscreenMinCoord),
            new(maxAllowed, JanitorOffscreenMinCoord),
            new(JanitorOffscreenMinCoord, maxAllowed),
            new(maxAllowed, maxAllowed),
            new(Math.Clamp(maxRight + 64, JanitorOffscreenMinCoord, maxAllowed), Math.Clamp(minTop, JanitorOffscreenMinCoord, maxAllowed)),
            new(Math.Clamp(minLeft - boxSize - 64, JanitorOffscreenMinCoord, maxAllowed), Math.Clamp(minTop, JanitorOffscreenMinCoord, maxAllowed)),
            new(Math.Clamp(minLeft, JanitorOffscreenMinCoord, maxAllowed), Math.Clamp(maxBottom + 64, JanitorOffscreenMinCoord, maxAllowed))
        ];

        for (int i = 0; i < candidates.Length; i++)
        {
            PixelPoint candidate = candidates[i];
            if (IsOffscreenBoxSafe(screenBounds, candidate.X, candidate.Y, boxSize))
            {
                position = candidate;
                return true;
            }
        }

        return false;
    }

    private static bool TrySelectOffscreenPosition(Window window, out PixelPoint position)
    {
        position = default;
        IReadOnlyList<Screen>? screens = window.Screens?.All;
        if (screens == null || screens.Count == 0)
        {
            return false;
        }

        PixelRect[] bounds = new PixelRect[screens.Count];
        double maxScaling = 1.0;
        for (int i = 0; i < screens.Count; i++)
        {
            bounds[i] = screens[i].Bounds;
            if (screens[i].Scaling > maxScaling)
            {
                maxScaling = screens[i].Scaling;
            }
        }

        return TrySelectOffscreenPosition(bounds, maxScaling, out position);
    }

    private static bool IsOffscreenBoxSafe(IReadOnlyList<PixelRect> screenBounds, int x, int y, int boxSize)
    {
        // Keep y >= -32000 and within signed 16-bit Win32 coordinates, and verify the scaled physical box
        // does not intersect any display monitor (including negative-origin, tall, and rotated layouts).
        if (y < JanitorOffscreenMinCoord || x < JanitorOffscreenMinCoord ||
            x > JanitorOffscreenMaxCoord - boxSize || y > JanitorOffscreenMaxCoord - boxSize)
        {
            return false;
        }

        PixelRect candidate = new(x, y, boxSize, boxSize);
        for (int i = 0; i < screenBounds.Count; i++)
        {
            if (screenBounds[i].Intersects(candidate))
            {
                return false;
            }
        }

        return true;
    }

    internal static Window CreateJanitorWindow(PixelPoint position)
    {
        Window window = new()
        {
            Width = 1,
            Height = 1,
            MinWidth = 1,
            MinHeight = 1,
            Position = position,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowDecorations = WindowDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            IsHitTestVisible = false,
            CanResize = false,
            Topmost = false,
            Background = Brushes.Transparent,
            Content = new AngleTrimControl { Width = 1, Height = 1 }
        };

        ApplyJanitorWindowStyles(window);
        if (ShareX.AvaloniaUI.Integration.SimHarnessGuard.IsActive)
        {
            ShareX.AvaloniaUI.Integration.SimHarnessGuard.ApplyCloakedWindowGuards(window);
        }
        return window;
    }

    private static void ApplyJanitorWindowStyles(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;

        // ShowInTaskbar=false alone leaves the HWND in Alt+Tab and IsHitTestVisible=false is Avalonia-only;
        // apply Win32 WS_DISABLED and WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT before Show().
        Win32Properties.AddWindowStylesCallback(window, (style, exStyle) =>
            (style | JanitorWindowStyleFlags, exStyle | JanitorWindowExStyleFlags));

        IntPtr handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            WindowInfo info = new(handle);
            info.Style |= WindowStyles.WS_DISABLED;
            info.ExStyle |= WindowStyles.WS_EX_TOOLWINDOW | WindowStyles.WS_EX_NOACTIVATE | WindowStyles.WS_EX_TRANSPARENT;
        }
    }

    private static async Task RenderJanitorTrimFrameAsync(
        long ticket,
        CancellationToken token,
        bool purgeAllGpuResources = false,
        bool allowImageWindows = false)
    {
        if (!OperatingSystem.IsWindows()) return;

        Window window = CreateJanitorWindow(new PixelPoint(JanitorOffscreenMinCoord, JanitorOffscreenMinCoord));
        if (window.Content is AngleTrimControl trimControl)
        {
            trimControl.PurgeAllGpuResources = purgeAllGpuResources;
        }

        if (!TrySelectOffscreenPosition(window, out PixelPoint safePosition))
        {
            window.Close();
            return;
        }

        window.Position = safePosition;
        _activeJanitorWindow = window;
        try
        {
            window.Show();
            Compositor? compositor = ElementComposition.GetElementVisual(window)?.Compositor;
            for (int i = 0; i < 2 && compositor != null &&
                (allowImageWindows ? CanRunQuietGpuMaintenanceOnUi(ticket, token) : CanReleaseOnUi(ticket, token)); i++)
            {
                (window.Content as Control)?.InvalidateVisual();
                using CancellationTokenSource frameTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                frameTimeoutCts.CancelAfter(500);
                Task rendered = compositor.RequestCompositionBatchCommitAsync().Rendered;
                Task timeoutTask = Task.Delay(Timeout.InfiniteTimeSpan, frameTimeoutCts.Token);
                Task completed = await Task.WhenAny(rendered, timeoutTask);
                frameTimeoutCts.Cancel();

                if (ReferenceEquals(completed, rendered))
                {
                    await rendered;
                }
                else
                {
                    _ = rendered.ContinueWith(
                        static t => _ = t.Exception,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Idle GPU trim frame failed.");
        }
        finally
        {
            try { window.Close(); } catch { }
            if (ReferenceEquals(_activeJanitorWindow, window))
            {
                _activeJanitorWindow = null;
            }
        }
    }

    private sealed class AngleTrimControl : Control
    {
        public bool PurgeAllGpuResources { get; set; }

        public override void Render(DrawingContext context) => context.Custom(new AngleTrimOperation(PurgeAllGpuResources));
    }

    private sealed class AngleTrimOperation(bool purgeAllGpuResources) : ICustomDrawOperation
    {
        private static readonly Guid IID_IDXGIDevice3 = new("6007896c-3244-4afd-bf18-a6d3beda5023");
        // IDXGIDevice3::Trim: IUnknown(3) + IDXGIObject(4) + IDXGIDevice(5) + IDXGIDevice1(2) + IDXGIDevice2(3) = slot 17.
        private const int TrimVtableSlot = 17;

        public Rect Bounds => new(0, 0, 1, 1);
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            ISkiaSharpApiLeaseFeature? feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature == null) return;

            using ISkiaSharpApiLease lease = feature.Lease();
            GRContext? gr = lease.GrContext;
            if (!IsGrContextAlive(gr)) return;

            gr.Flush(submit: true);
            if (purgeAllGpuResources)
            {
                // After the start-up rehearsal only: free every GPU resource nothing still uses, the text and path
                // atlases included (Skia's freeGpuResources). The rehearsal's HUD and toolbar text left them holding
                // about 18 MB of commit, which would otherwise stay through tray idle before the first capture.
                // Compiled shaders and the CPU glyph cache stay, so capture #1 only re-uploads the glyphs it draws.
                gr.PurgeResources();
            }
            else
            {
                // After captures the atlases stay, as before: the next capture reuses them (freeing them cost an
                // after-idle capture 2-3 ms in the CPU overlay path).
                gr.PurgeUnusedResources(0);
            }

            TrimAngleD3D11Device(lease);
        }

        private static void TrimAngleD3D11Device(ISkiaSharpApiLease lease)
        {
            if (!IsGrContextAlive(lease.GrContext)) return;

            try
            {
                using ISkiaSharpPlatformGraphicsApiLease? api = lease.TryLeasePlatformGraphicsApi();
                if (api?.Context is not EglContext egl || egl.IsLost || egl.Display.IsLost) return;

                DxgiAngleSurfaceSource.DrainDeferredCleanupsForCurrentContext(egl);

                IntPtr eglDisplay = egl.Display.Handle;
                if (eglDisplay == IntPtr.Zero) return;

                EglInterface eglApi = egl.Display.EglInterface;
                if (!eglApi.IsQueryDisplayAttribExtAvailable ||
                    !eglApi.IsQueryDeviceAttribExtAvailable ||
                    !eglApi.QueryDisplayAttribExt(eglDisplay, EglConsts.EGL_DEVICE_EXT, out IntPtr eglDevice) ||
                    eglDevice == IntPtr.Zero ||
                    !eglApi.QueryDeviceAttribExt(eglDevice, EglConsts.EGL_D3D11_DEVICE_ANGLE, out IntPtr d3dDevice) ||
                    d3dDevice == IntPtr.Zero)
                {
                    return;
                }

                if (Marshal.QueryInterface(d3dDevice, in IID_IDXGIDevice3, out IntPtr dxgiDevice) != 0 || dxgiDevice == IntPtr.Zero)
                {
                    return;
                }

                try
                {
                    IntPtr vtable = Marshal.ReadIntPtr(dxgiDevice);
                    IntPtr trim = Marshal.ReadIntPtr(vtable, TrimVtableSlot * IntPtr.Size);
                    Marshal.GetDelegateForFunctionPointer<TrimDelegate>(trim)(dxgiDevice);
                }
                finally
                {
                    Marshal.Release(dxgiDevice);
                }
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "ANGLE Direct3D trim failed.");
            }
        }

        private static bool IsGrContextAlive([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] GRContext? gr)
        {
            if (gr == null) return false;
            try
            {
                return gr.Handle != IntPtr.Zero && !gr.IsAbandoned;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void TrimDelegate(IntPtr self);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public uint cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    private static bool AnyWindowActive()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        foreach (Window window in desktop.Windows)
        {
            if (window.IsVisible && window.IsActive && !RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window))
            {
                return true;
            }
        }

        return false;
    }

    private static void StartIdleDriftMonitor(long ticket, int collectionsAtTrim)
    {
        CancellationTokenSource driftCts = new();
        CancellationTokenSource? previous;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing || ticket != Volatile.Read(ref _ticket))
            {
                driftCts.Dispose();
                return;
            }
            previous = _driftCts;
            _driftCts = driftCts;
        }

        CancelQuietly(previous);
        _ = MonitorIdleDriftAsync(ticket, collectionsAtTrim, driftCts);
    }

    private static async Task MonitorIdleDriftAsync(long ticket, int collectionsAtTrim, CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        int collections = collectionsAtTrim;
        try
        {
            while (Volatile.Read(ref _pagedOut) != null &&
                   !token.IsCancellationRequested &&
                   Volatile.Read(ref _shutdown) == 0 &&
                   !ApplicationLifecycle.IsClosing &&
                   ticket == Volatile.Read(ref _ticket))
            {
                await Task.Delay(IdleRecheckMilliseconds, token).ConfigureAwait(false);
                if (token.IsCancellationRequested ||
                    Volatile.Read(ref _shutdown) != 0 ||
                    ApplicationLifecycle.IsClosing ||
                    ticket != Volatile.Read(ref _ticket) ||
                    Volatile.Read(ref _pagedOut) == null)
                {
                    return;
                }

                int currentGen0 = GC.CollectionCount(0);
                if (currentGen0 == collections) continue;

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!CanReleaseOnUi(ticket, token) || AnyWindowActive() ||
                        ShareX.Tools.MouseHighlighterManager.IsManuallyActive ||
                        TryGetTidyWaitReason(out _, out _))
                    {
                        return;
                    }

                    PageOutAgain();
                    collections = GC.CollectionCount(0);
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Idle memory drift check failed.");
        }
        finally
        {
            lock (Sync)
            {
                if (ReferenceEquals(_driftCts, cts))
                {
                    _driftCts = null;
                }
            }
            cts.Dispose();
        }
    }

    // Publishes, after a release, everything that is out now (this pass and earlier ones, minus what came back or was
    // freed), for Wake() and the screen-on prefetch; and the part the next capture reads back (see _overflowToRead).
    private static void PublishForWake()
    {
        Volatile.Write(ref _overflowForCapture, _overflowToRead);
        Volatile.Write(ref _pagedOut, _out);
    }

    private static void PageOutAgain()
    {
        Dispatcher.UIThread.VerifyAccess();
        MemoryRange[]? earlier = Volatile.Read(ref _pagedOut);
        if (earlier == null) return;
        MemoryRange[] again = PagePrivateDataOut(usedByCapture: null);
        // Published even when nothing new went out: the list may have dropped freed memory or gained trimmed hot pages.
        if (Interlocked.CompareExchange(ref _pagedOut, _out, earlier) == earlier)
        {
            Volatile.Write(ref _overflowForCapture, _overflowToRead);
        }
        else if (again.Length > 0)
        {
            Prefetch(again);
        }
    }

    private static MemoryRange[] UnionRanges(MemoryRange[] a, MemoryRange[] b)
    {
        MemoryRange[] all = [.. a, .. b];
        Array.Sort(all, static (x, y) => ((long)x.VirtualAddress).CompareTo((long)y.VirtualAddress));
        List<MemoryRange> joined = new(all.Length);
        foreach (MemoryRange range in all)
        {
            long start = (long)range.VirtualAddress;
            long end = start + (long)range.NumberOfBytes;
            if (joined.Count > 0 && start < (long)joined[^1].VirtualAddress + (long)joined[^1].NumberOfBytes)
            {
                long lastStart = (long)joined[^1].VirtualAddress;
                long lastEnd = Math.Max(lastStart + (long)joined[^1].NumberOfBytes, end);
                joined[^1] = new MemoryRange { VirtualAddress = (IntPtr)lastStart, NumberOfBytes = (IntPtr)(lastEnd - lastStart) };
            }
            else
            {
                joined.Add(range);
            }
        }
        return joined.ToArray();
    }

    private static void Prefetch(MemoryRange[] ranges)
    {
        if (ranges.Length == 0) return;
        ThreadPool.UnsafeQueueUserWorkItem(
            static r => PrefetchRanges(r),
            ranges,
            preferLocal: false);
    }

    private static unsafe void PrefetchRanges(MemoryRange[] ranges)
    {
        fixed (MemoryRange* p = ranges)
        {
            PrefetchVirtualMemory(GetCurrentProcess(), (UIntPtr)ranges.Length, p, 0);
        }
    }

    /// <summary>
    /// Pages out every resident private page except the hot set, and returns what it paged out. With
    /// <paramref name="usedByCapture"/> (paged-out pages a capture brought back, read at the start of the release that
    /// follows a period with a capture and nothing else), those pages join the hot set first, as far as the cap allows;
    /// what has no room becomes the overflow the next capture reads back (see _overflow). UI thread only.
    /// </summary>
    private static MemoryRange[] PagePrivateDataOut(MemoryRange[]? usedByCapture, double snapshotMs = 0)
    {
        (MemoryRange[] resident, MemoryRange[] committed) = FindResidentPrivateRuns();
        long hotBefore = Volatile.Read(ref _hotBytes);
        // Hot pages no longer in memory (Windows trimmed them, or the memory was freed) count as paged out, so they can
        // be learned again when a capture uses them.
        MemoryRange[] hotGone = SubtractRanges(_hot, resident);
        MemoryRange[] keptHot = IntersectRanges(_hot, resident);
        List<MemoryRange[]> keptByAge = KeptHotByAge(keptHot, hotGone);
        MemoryRange[] learned = usedByCapture != null ? IntersectRanges(usedByCapture, resident) : [];
        MemoryRange[] hot = MergeHotSet(keptHot, learned, HotSetCapBytes);

        // Hot pages leave the set only when Windows trims them or the memory is freed, so a full set can hold pages
        // captures no longer use while a capture's own pages find no room. When the last two releases that learned
        // both had no room for the same 4 MB or more, the set makes room for those pages: it moves out as many kept
        // bytes as they need, the pages learned longest ago first (lowest addresses first among pages learned at the
        // same release). Hot pages give no sign of use, so the age of learning is the best guess at which are stale.
        // The kept pages moved out join the overflow: if a capture still needs them, it reads them back in bulk and
        // learns them again, and they become the newest. So the set cannot keep swapping the same pages: once every
        // page captures use is newer than the stale ones, only stale pages leave.
        MemoryRange[] refused = SubtractRanges(learned, hot);
        MemoryRange[] repeated = IntersectRanges(refused, _overflow);
        MemoryRange[] movedOut = [];
        long needed = TotalBytes(repeated);
        if (needed >= HotSetMinBytes)
        {
            foreach (MemoryRange[] layer in keptByAge)
            {
                long stillNeeded = needed - TotalBytes(movedOut);
                if (stillNeeded <= 0) break;
                movedOut = UnionRanges(movedOut, TakeUpToBytes(layer, stillNeeded));
            }

            MemoryRange[] staying = SubtractRanges(hot, movedOut);
            hot = UnionRanges(staying, TakeUpToBytes(repeated, HotSetCapBytes - TotalBytes(staying)));
            refused = SubtractRanges(learned, hot);
        }

        MemoryRange[] overflow = usedByCapture != null ? UnionRanges(refused, movedOut) : _overflow;
        // What the next capture reads back, at most the cap in total: first the kept pages moved out (a capture may
        // still need them), then refused pages in the room left; a job's refused pages beyond that stay out.
        MemoryRange[] overflowToRead = usedByCapture != null
            ? UnionRanges(movedOut, TakeUpToBytes(refused, Math.Max(0, HotSetCapBytes - TotalBytes(movedOut))))
            : _overflowToRead;

        _hot = hot;
        List<MemoryRange[]> byAge = [];
        foreach (MemoryRange[] layer in keptByAge)
        {
            MemoryRange[] left = SubtractRanges(layer, movedOut);
            if (left.Length > 0) byAge.Add(left);
        }
        MemoryRange[] joined = SubtractRanges(hot, keptHot);
        if (joined.Length > 0) byAge.Add(joined);
        _hotByAge = byAge.ToArray();
        Volatile.Write(ref _hotBytes, TotalBytes(hot));

        MemoryRange[] cold = SubtractRanges(resident, hot);
        foreach (MemoryRange range in cold)
        {
            VirtualUnlock(range.VirtualAddress, range.NumberOfBytes);
        }

        // Out = out before, minus what is in memory again, plus what was just paged out or lost from the hot set; freed
        // memory is dropped, so prefetches and learning never look at addresses that are gone.
        _out = IntersectRanges(UnionRanges(UnionRanges(SubtractRanges(_out, resident), cold), hotGone), committed);
        // At a release that learned, every overflow page is resident and not hot here, so it was paged out just now. At
        // other passes the overflow is carried over, and this drops the memory freed since.
        _overflow = IntersectRanges(overflow, _out);
        _overflowToRead = IntersectRanges(overflowToRead, _out);

        // One line when the kept set changes, or when a capture still brought a lot back; quiet otherwise.
        long hotNow = Volatile.Read(ref _hotBytes);
        long learnedBytes = TotalBytes(learned);
        if (Math.Abs(hotNow - Volatile.Read(ref _hotBytesLogged)) >= 4 * 1048576 || learnedBytes >= 4 * 1048576)
        {
            Volatile.Write(ref _hotBytesLogged, hotNow);
            long movedOutBytes = TotalBytes(movedOut);
            DebugHelper.WriteLine($"Idle memory: {hotNow / 1048576.0:0.0} MB kept in RAM for captures (was " +
                $"{hotBefore / 1048576.0:0.0}), {TotalBytes(cold) / 1048576.0:0.0} MB paged out; the last capture brought back " +
                $"{learnedBytes / 1048576.0:0.0} MB that had been paged out, {TotalBytes(refused) / 1048576.0:0.0} MB of it " +
                $"refused by the {HotSetCapBytes / 1048576} MB cap (reading that took {snapshotMs:0.0} ms)" +
                (movedOutBytes > 0 ? $"; {movedOutBytes / 1048576.0:0.0} MB of the longest-kept pages moved out to make room." : "."));
        }

        return cold;
    }

    // The kept hot pages by the release that learned them, oldest first (hotGone: hot pages no longer in memory).
    private static List<MemoryRange[]> KeptHotByAge(MemoryRange[] keptHot, MemoryRange[] hotGone)
    {
        List<MemoryRange[]> byAge = [];
        long tracked = 0;
        foreach (MemoryRange[] layer in _hotByAge)
        {
            MemoryRange[] kept = SubtractRanges(layer, hotGone);
            if (kept.Length == 0) continue;
            byAge.Add(kept);
            tracked += TotalBytes(kept);
        }

        long keptBytes = TotalBytes(keptHot);
        if (tracked == keptBytes) return byAge;

        // Defensive only, never true in the app (_hot and _hotByAge are written together): if _hot was set some other
        // way (the tests set it after ResetForTesting), its pages have no recorded age and count as equally old. Logged
        // once, so a broken age record shows in the log without repeating at every idle pass.
        if (!_hotAgeFallbackLogged)
        {
            _hotAgeFallbackLogged = true;
            DebugHelper.WriteLine($"Idle memory: the record of when kept pages were learned covers {tracked / 1048576.0:0.0} " +
                $"of {keptBytes / 1048576.0:0.0} MB kept; all kept pages now count as learned at the same release (logged once).");
        }
        return keptHot.Length > 0 ? [keptHot] : [];
    }

    // Every resident, non-shareable, unlocked, small private page, as address-ordered runs; and every committed readable
    // region walked (to drop freed addresses from the paged-out list).
    private static (MemoryRange[] Resident, MemoryRange[] Committed) FindResidentPrivateRuns()
    {
        const long pageSize = 4096;
        const ulong resident = 1;
        const ulong leaveAlone = (1UL << 15) | (1UL << 22) | (1UL << 23); // shareable, locked, large page
        const uint memCommit = 0x1000;
        const uint pageUnreadable = 0x01 | 0x100; // PAGE_NOACCESS | PAGE_GUARD

        List<MemoryRange> ranges = [];
        List<MemoryRange> committed = [];
        int infoSize = Marshal.SizeOf<MemoryBasicInformation>();
        int pageInfoSize = Marshal.SizeOf<WorkingSetPage>();
        IntPtr process = GetCurrentProcess();
        WorkingSetPage[] pages = new WorkingSetPage[4096];

        for (long address = 0; VirtualQuery((IntPtr)address, out MemoryBasicInformation region, (IntPtr)infoSize) != IntPtr.Zero;)
        {
            if (region.State == memCommit && (region.Protect & pageUnreadable) == 0)
            {
                long end = (long)region.BaseAddress + (long)region.RegionSize;
                committed.Add(new MemoryRange { VirtualAddress = region.BaseAddress, NumberOfBytes = region.RegionSize });
                for (long batch = (long)region.BaseAddress; batch < end; batch += pages.Length * pageSize)
                {
                    int count = (int)Math.Min(pages.Length, (end - batch) / pageSize);
                    for (int i = 0; i < count; i++) pages[i] = new WorkingSetPage { VirtualAddress = (IntPtr)(batch + i * pageSize) };
                    if (!QueryWorkingSetEx(process, pages, count * pageInfoSize)) continue;

                    long runStart = 0;
                    for (int i = 0; i <= count; i++)
                    {
                        bool counted = i < count && (pages[i].Attributes & resident) != 0 && (pages[i].Attributes & leaveAlone) == 0;
                        long page = batch + i * pageSize;
                        if (counted && runStart == 0)
                        {
                            runStart = page;
                        }
                        else if (!counted && runStart != 0)
                        {
                            ranges.Add(new MemoryRange { VirtualAddress = (IntPtr)runStart, NumberOfBytes = (IntPtr)(page - runStart) });
                            runStart = 0;
                        }
                    }
                }
            }

            long next = (long)region.BaseAddress + (long)region.RegionSize;
            if (next <= address) break;
            address = next;
        }

        return (ranges.ToArray(), committed.ToArray());
    }

    private static long TotalBytes(MemoryRange[] ranges)
    {
        long total = 0;
        foreach (MemoryRange range in ranges) total += (long)range.NumberOfBytes;
        return total;
    }

    // Both inputs address-ordered and non-overlapping; so is the result.
    private static MemoryRange[] IntersectRanges(MemoryRange[] a, MemoryRange[] b)
    {
        List<MemoryRange> result = [];
        int j = 0;
        foreach (MemoryRange range in a)
        {
            long start = (long)range.VirtualAddress;
            long end = start + (long)range.NumberOfBytes;
            while (j < b.Length && (long)b[j].VirtualAddress + (long)b[j].NumberOfBytes <= start) j++;
            for (int k = j; k < b.Length && (long)b[k].VirtualAddress < end; k++)
            {
                long overlapStart = Math.Max(start, (long)b[k].VirtualAddress);
                long overlapEnd = Math.Min(end, (long)b[k].VirtualAddress + (long)b[k].NumberOfBytes);
                if (overlapEnd > overlapStart)
                {
                    result.Add(new MemoryRange { VirtualAddress = (IntPtr)overlapStart, NumberOfBytes = (IntPtr)(overlapEnd - overlapStart) });
                }
            }
        }
        return result.ToArray();
    }

    // The parts of a not covered by b. Both inputs address-ordered and non-overlapping; so is the result.
    private static MemoryRange[] SubtractRanges(MemoryRange[] a, MemoryRange[] b)
    {
        List<MemoryRange> result = [];
        int j = 0;
        foreach (MemoryRange range in a)
        {
            long start = (long)range.VirtualAddress;
            long end = start + (long)range.NumberOfBytes;
            while (j < b.Length && (long)b[j].VirtualAddress + (long)b[j].NumberOfBytes <= start) j++;
            long cursor = start;
            for (int k = j; k < b.Length && (long)b[k].VirtualAddress < end; k++)
            {
                long cutStart = (long)b[k].VirtualAddress;
                long cutEnd = cutStart + (long)b[k].NumberOfBytes;
                if (cutStart > cursor)
                {
                    result.Add(new MemoryRange { VirtualAddress = (IntPtr)cursor, NumberOfBytes = (IntPtr)(cutStart - cursor) });
                }
                cursor = Math.Max(cursor, cutEnd);
            }
            if (cursor < end)
            {
                result.Add(new MemoryRange { VirtualAddress = (IntPtr)cursor, NumberOfBytes = (IntPtr)(end - cursor) });
            }
        }
        return result.ToArray();
    }

    // Combines surviving hot pages (keptHot) with newly learned capture pages without exceeding capBytes.
    // On overflow, keptHot is preserved (not wiped) and newly learned pages fill only the remaining headroom up to
    // capBytes; any learned pages that do not fit stay cold so PagePrivateDataOut keeps tracking them in _out.
    // Which learned pages get the headroom is by lowest address, not by how much the capture used them.
    // Both inputs must be address-ordered and non-overlapping; so is the result.
    private static MemoryRange[] MergeHotSet(MemoryRange[] keptHot, MemoryRange[] learned, long capBytes = HotSetCapBytes)
    {
        // Defensive only, never true in the app: the cap is HotSetCapBytes.
        if (capBytes <= 0)
        {
            return [];
        }

        // Defensive only, never true in the app: the kept set is never over the cap, as the hot set is only ever built
        // by this function and by making room in PagePrivateDataOut, which fills the room it frees and no more.
        long keptBytes = TotalBytes(keptHot);
        if (keptBytes > capBytes)
        {
            return TakeUpToBytes(keptHot, capBytes);
        }

        if (learned.Length == 0)
        {
            return keptHot;
        }

        MemoryRange[] combined = UnionRanges(keptHot, learned);
        if (TotalBytes(combined) <= capBytes)
        {
            return combined;
        }

        long headroom = capBytes - keptBytes;
        if (headroom <= 0)
        {
            return keptHot;
        }

        MemoryRange[] newPages = SubtractRanges(learned, keptHot);
        MemoryRange[] added = TakeUpToBytes(newPages, headroom);
        return added.Length > 0 ? UnionRanges(keptHot, added) : keptHot;
    }

    // Returns a prefix of ranges totaling at most maxBytes, preserving address order and non-overlapping layout.
    private static MemoryRange[] TakeUpToBytes(MemoryRange[] ranges, long maxBytes)
    {
        if (maxBytes <= 0 || ranges.Length == 0)
        {
            return [];
        }

        List<MemoryRange> taken = [];
        long remaining = maxBytes;
        foreach (MemoryRange range in ranges)
        {
            long length = (long)range.NumberOfBytes;
            if (length <= 0)
            {
                continue;
            }

            if (length <= remaining)
            {
                taken.Add(range);
                remaining -= length;
            }
            else
            {
                taken.Add(new MemoryRange
                {
                    VirtualAddress = range.VirtualAddress,
                    NumberOfBytes = (IntPtr)remaining
                });
                break;
            }

            if (remaining == 0)
            {
                break;
            }
        }

        return taken.ToArray();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State, Protect, Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WorkingSetPage
    {
        public IntPtr VirtualAddress;
        public ulong Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryRange
    {
        public IntPtr VirtualAddress;
        public IntPtr NumberOfBytes;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualQuery(IntPtr address, out MemoryBasicInformation buffer, IntPtr length);

    [DllImport("kernel32.dll", EntryPoint = "K32QueryWorkingSetEx")]
    private static extern bool QueryWorkingSetEx(IntPtr process, [In, Out] WorkingSetPage[] pages, int length);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualUnlock(IntPtr address, IntPtr size);

    [DllImport("kernel32.dll")]
    private static unsafe extern int PrefetchVirtualMemory(IntPtr process, UIntPtr count, MemoryRange* ranges, uint flags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    private static void SeedExistingWindows()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        foreach (Window w in desktop.Windows)
        {
            if (!ReferenceEquals(w, _activeJanitorWindow))
            {
                TrackLiveWindow(w);
            }
        }
    }

    private static void TrackLiveWindow(Window window)
    {
        lock (LiveWindows)
        {
            for (int i = LiveWindows.Count - 1; i >= 0; i--)
            {
                if (!LiveWindows[i].TryGetTarget(out Window? existing))
                {
                    LiveWindows.RemoveAt(i);
                }
                else if (ReferenceEquals(existing, window))
                {
                    return;
                }
            }
            LiveWindows.Add(new WeakReference<Window>(window));
        }
    }

    private static void UntrackLiveWindow(Window window)
    {
        lock (LiveWindows)
        {
            for (int i = LiveWindows.Count - 1; i >= 0; i--)
            {
                if (!LiveWindows[i].TryGetTarget(out Window? existing) || ReferenceEquals(existing, window))
                {
                    LiveWindows.RemoveAt(i);
                }
            }
        }
    }

    private static void EnsureCompositionReflectionInitialized()
    {
        if (Volatile.Read(ref _compositionReflectionInitialized) != 0) return;

        try
        {
            _compVisualRootProp = typeof(CompositionVisual).GetProperty(
                "Root", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Type? compTargetType = _compVisualRootProp?.PropertyType;
            _compTargetServerProp = compTargetType?.GetProperty(
                "Server", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            Type? serverTargetType = _compTargetServerProp?.PropertyType;
            _serverTargetRenderTargetField = serverTargetType?.GetField(
                "_renderTarget", BindingFlags.Instance | BindingFlags.NonPublic);
            _serverTargetLayerField = serverTargetType?.GetField(
                "_layer", BindingFlags.Instance | BindingFlags.NonPublic);
            _serverTargetResetMethod = serverTargetType?.GetMethod(
                "ResetRenderTarget", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);
            _compositorInvokeJobMethod = ResolveCompositorInvokeServerJobMethod();
            _compositorServerField = typeof(Compositor).GetField(
                "_server", BindingFlags.Instance | BindingFlags.NonPublic);
            _serverRenderInterfaceProp = _compositorServerField?.FieldType.GetProperty(
                "RenderInterface", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _renderInterfaceContextDisposedEvent = _serverRenderInterfaceProp?.PropertyType.GetEvent(
                "ContextDisposed", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _renderTargetStateProp = typeof(IRenderTarget).GetProperty(
                "PlatformRenderTargetState", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _renderTargetStateIsCorruptedProp = _renderTargetStateProp?.PropertyType.GetProperty(
                "IsCorrupted", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        }
        catch
        {
        }
        finally
        {
            Volatile.Write(ref _compositionReflectionInitialized, 1);
        }
    }

    private static MethodInfo? ResolveCompositorInvokeServerJobMethod()
    {
        foreach (MethodInfo method in typeof(Compositor).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (method.IsGenericMethodDefinition || !string.Equals(method.Name, "InvokeServerJobAsync", StringComparison.Ordinal))
            {
                continue;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length == 2 &&
                parameters[0].ParameterType == typeof(Action) &&
                parameters[1].ParameterType == typeof(bool))
            {
                return method;
            }
        }

        return null;
    }

    private static void OnCompositorContextDisposed()
    {
        Interlocked.Increment(ref _pendingContextLossFinalizerSweeps);
        bool shouldSchedule;
        lock (Sync)
        {
            shouldSchedule = _initialized && Volatile.Read(ref _shutdown) == 0 && _delayCts == null;
        }

        if (shouldSchedule)
        {
            Schedule();
        }
    }

    private static void EnsureCompositorContextLossHooked(Compositor? compositor)
    {
        EnsureCompositionReflectionInitialized();
        if (_compositorServerField == null || _serverRenderInterfaceProp == null || _renderInterfaceContextDisposedEvent == null)
        {
            return;
        }

        try
        {
            compositor ??= Compositor.TryGetDefaultCompositor();
            if (compositor == null) return;

            object? server = _compositorServerField.GetValue(compositor);
            object? manager = server != null ? _serverRenderInterfaceProp.GetValue(server) : null;
            if (manager == null) return;

            lock (Sync)
            {
                if (_hookedRenderInterfaceManager != null &&
                    _hookedRenderInterfaceManager.TryGetTarget(out object? existing) &&
                    ReferenceEquals(existing, manager))
                {
                    return;
                }

                _renderInterfaceContextDisposedEvent.AddEventHandler(manager, (Action)OnCompositorContextDisposed);
                _hookedRenderInterfaceManager = new WeakReference<object>(manager);
            }
        }
        catch
        {
        }
    }

    private sealed class HiddenWindowResetCandidate(Window window, object serverTarget, bool isParkedOverlay)
    {
        public Window Window { get; } = window;
        public object ServerTarget { get; } = serverTarget;
        public bool IsParkedOverlay { get; } = isParkedOverlay;
        public int BecameVisible;
        public int WasReset;
    }

    private static async Task<int> ResetHiddenWindowsRenderTargetsAsync(CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();
        EnsureCompositionReflectionInitialized();
        if (_compVisualRootProp == null || _compTargetServerProp == null ||
            _serverTargetRenderTargetField == null || _serverTargetLayerField == null ||
            _serverTargetResetMethod == null || _compositorInvokeJobMethod == null)
        {
            return 0;
        }

        List<Window> windows = [];
        lock (LiveWindows)
        {
            for (int i = LiveWindows.Count - 1; i >= 0; i--)
            {
                if (!LiveWindows[i].TryGetTarget(out Window? w))
                {
                    LiveWindows.RemoveAt(i);
                }
                else
                {
                    windows.Add(w);
                }
            }
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (Window w in desktop.Windows)
            {
                if (!windows.Contains(w))
                {
                    windows.Add(w);
                }
            }
        }

        Compositor? compositor = Compositor.TryGetDefaultCompositor();
        List<HiddenWindowResetCandidate>? candidates = null;
        foreach (Window window in windows)
        {
            if (ReferenceEquals(window, _activeJanitorWindow) || window.IsVisible) continue;

            try
            {
                CompositionVisual? visual = ElementComposition.GetElementVisual(window);
                if (visual == null) continue;
                compositor ??= visual.Compositor;

                object? compTarget = _compVisualRootProp.GetValue(visual);
                object? serverTarget = compTarget != null ? _compTargetServerProp.GetValue(compTarget) : null;
                if (serverTarget == null) continue;

                bool isParkedOverlay = RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window);
                (candidates ??= []).Add(new HiddenWindowResetCandidate(window, serverTarget, isParkedOverlay));
            }
            catch
            {
            }
        }

        if (candidates == null || candidates.Count == 0 || compositor == null)
        {
            return 0;
        }

        EnsureCompositorContextLossHooked(compositor);

        List<(Window Window, EventHandler<AvaloniaPropertyChangedEventArgs> Handler)> subscriptions = new(candidates.Count);
        foreach (HiddenWindowResetCandidate candidate in candidates)
        {
            HiddenWindowResetCandidate captured = candidate;
            EventHandler<AvaloniaPropertyChangedEventArgs> handler = (_, e) =>
            {
                if (e.Property == Visual.IsVisibleProperty && captured.Window.IsVisible)
                {
                    Volatile.Write(ref captured.BecameVisible, 1);
                }
            };
            captured.Window.PropertyChanged += handler;
            subscriptions.Add((captured.Window, handler));
            if (captured.Window.IsVisible)
            {
                Volatile.Write(ref captured.BecameVisible, 1);
            }
        }

        int actualResetCount = 0;
        int jobAbandoned = 0;
        int cleanedUp = 0;
        Task? pendingServerTask = null;

        void CleanupSubscriptionsOnUi()
        {
            if (Interlocked.Exchange(ref cleanedUp, 1) != 0) return;

            foreach ((Window win, EventHandler<AvaloniaPropertyChangedEventArgs> handler) in subscriptions)
            {
                win.PropertyChanged -= handler;
            }

            foreach (HiddenWindowResetCandidate candidate in candidates)
            {
                if (Volatile.Read(ref candidate.WasReset) != 0 && candidate.Window.IsVisible)
                {
                    try { candidate.Window.InvalidateVisual(); } catch { }
                }
            }
        }

        try
        {
            FieldInfo renderTargetField = _serverTargetRenderTargetField;
            FieldInfo layerField = _serverTargetLayerField;
            MethodInfo resetMethod = _serverTargetResetMethod;
            Action job = () =>
            {
                if (Volatile.Read(ref jobAbandoned) != 0) return;

                int count = 0;
                foreach (HiddenWindowResetCandidate candidate in candidates)
                {
                    if (Volatile.Read(ref jobAbandoned) != 0 || Volatile.Read(ref candidate.BecameVisible) != 0)
                    {
                        continue;
                    }

                    try
                    {
                        object? renderTarget = renderTargetField.GetValue(candidate.ServerTarget);
                        object? layer = layerField.GetValue(candidate.ServerTarget);
                        if (renderTarget == null && layer == null) continue;

                        bool corrupted = IsRenderTargetCorrupted(renderTarget);
                        if (candidate.IsParkedOverlay && !corrupted)
                        {
                            continue;
                        }

                        Volatile.Write(ref _otherSinceRelease, 1);
                        Volatile.Write(ref candidate.WasReset, 1);
                        resetMethod.Invoke(candidate.ServerTarget, null);
                        count++;
                        if (corrupted)
                        {
                            Interlocked.Increment(ref _pendingContextLossFinalizerSweeps);
                        }
                    }
                    catch
                    {
                    }
                }

                Volatile.Write(ref actualResetCount, count);
            };

            if (_compositorInvokeJobMethod.Invoke(compositor, [job, false]) is Task serverTask)
            {
                pendingServerTask = serverTask;
                using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(500);
                Task completed = await Task.WhenAny(serverTask, Task.Delay(Timeout.InfiniteTimeSpan, timeoutCts.Token));
                timeoutCts.Cancel();
                if (ReferenceEquals(completed, serverTask))
                {
                    await serverTask;
                    return Volatile.Read(ref actualResetCount);
                }

                Volatile.Write(ref jobAbandoned, 1);
                _ = serverTask.ContinueWith(
                    static t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                token.ThrowIfCancellationRequested();
                return 0;
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref jobAbandoned, 1);
            throw;
        }
        catch
        {
            Volatile.Write(ref jobAbandoned, 1);
            return 0;
        }
        finally
        {
            if (pendingServerTask == null || pendingServerTask.IsCompleted)
            {
                CleanupSubscriptionsOnUi();
            }
            else
            {
                Volatile.Write(ref jobAbandoned, 1);
                _ = pendingServerTask.ContinueWith(_ =>
                {
                    try
                    {
                        Dispatcher.UIThread.Post(CleanupSubscriptionsOnUi, DispatcherPriority.Send);
                    }
                    catch
                    {
                    }
                }, TaskScheduler.Default);
            }
        }
    }

    private static bool IsRenderTargetCorrupted(object? renderTarget)
    {
        if (renderTarget == null || _renderTargetStateProp == null || _renderTargetStateIsCorruptedProp == null)
        {
            return false;
        }

        try
        {
            object? state = _renderTargetStateProp.GetValue(renderTarget);
            return state != null && _renderTargetStateIsCorruptedProp.GetValue(state) is true;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref NativeMonitorInfo lpmi);
}
