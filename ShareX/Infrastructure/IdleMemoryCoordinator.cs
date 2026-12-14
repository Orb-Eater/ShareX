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
/// of inactivity, plus one compacting full collection once enough has been allocated since the last one. It then pages
/// out every private page of the process, and pages out again while idle whenever the working set has grown back.
/// </summary>
internal static partial class IdleMemoryCoordinator
{
    private const int DefaultQuietMilliseconds = 8000;
    private const int DefaultTidyRetryDelayMilliseconds = 30_000;
    // Limits the retries while a mouse hook is installed (or after a context loss). A fullscreen window in front has no
    // limit, a mouse hook installed at the same time included: the retries go on every TidyRetryDelayMilliseconds for as
    // long as one is in front.
    internal const int DefaultMaxTidyRetryAttempts = 20;
    // Once no fullscreen window is in front any more, the release held back by one waits until none has been for this
    // long (the user, 2026-12-12: 30-60 s), so it does not land on a game's exit, a display-mode switch, or a quick switch
    // out of a game and back; one back in front within that time starts it over. 45 s: the middle of the user's range.
    internal const int DefaultFullscreenSettleMilliseconds = 45_000;
    // How often that wait looks for a fullscreen window back in front: short, so a quick switch back into a game is seen
    // (the user asked for an unbroken stretch with none in front).
    internal const int DefaultFullscreenSettleCheckMilliseconds = 2_000;
    private const string FullscreenWaitReason = "fullscreen window";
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
    // How often the quiet GPU maintenance looks again while an image window stays open.
    internal const int DefaultImageWindowRecheckMilliseconds = 5 * 60 * 1000;
    // How often the drift check looks at the working set while pages are paged out (one system call). Pages keep coming
    // back in steps: thread-pool, garbage-collector and Windows worker threads end 20-40 s after their last work, and
    // each ending thread brings a few hundred KB back (13 pool threads: 2.9 MB); the runtime also compiles code that
    // runs while idle again in the background, on a thread it starts and ends each time (1-4 MB; mostly in the first
    // minutes of a process, now and then for half an hour). Measured over 35 minutes with a check every 45 s, then every
    // 5 minutes once one found nothing: 1.5 MB right after a page-out, but 3.4 MB as the median.
    internal const int DefaultIdleDriftCheckMilliseconds = 15_000;
    // After a page-out the drift check waits this long before it reads the level it measures growth from: by then the
    // work that runs every second has brought its pages back (the screen-link keeper alone about 1 MB within a second).
    // Measured from the level right after the page-out instead, that 1 MB alone asked for a page-out at every check.
    internal const int DefaultIdleDriftBaselineDelayMilliseconds = 2_000;
    // The drift check pages out again once the working set has grown this much past that level.
    internal const long DefaultIdleDriftBytes = 512 * 1024;
    // At idle nothing collects what the drift checks and the work that runs anyway allocate (threads come and go and
    // heap blocks are freed between checks, so a check builds new lists, tens of KB), and the managed heap grows
    // with it until the runtime's own budget is used up: about 15 MB of commit within an hour on 105401f4e. Once this
    // much has been allocated since the last gen-0 collection, a drift check runs one just before it reads the pages
    // (so that pass pages out what the collection touched).
    internal const long DefaultIdleGarbageCollectBytes = 1024 * 1024;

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

    // Every page the idle release paged out that has not been touched or freed since ("out"). Sorted, non-overlapping,
    // touched only on the UI thread. An idle release pages out every resident private page.
    private static MemoryRange[] _out = [];

    // What FindResidentPrivateRuns works in, kept from scan to scan. The drift check scans again every time pages come
    // back: with fresh buffers and lists at every scan (and rebuilt range lists) a check left about 0.5 MB of garbage.
    private static ScanBuffers? _scanBuffers;

    private sealed class ScanBuffers
    {
        public readonly WorkingSetPage[] Pages = new WorkingSetPage[4096];
        public readonly List<MemoryRange> Resident = [];
        public readonly List<MemoryRange> Committed = [];
    }

    // The pages captures use ("capture pages"), as a list of addresses only: they are paged out at every idle release
    // like every other private page. A page that was paged out and is back in the working set when the release after a
    // capture starts (before its own work) was touched by that capture, or by work that runs anyway: it is learned. Why
    // the list: once other programs have used the memory for a while, pages ShareX paged out may no longer be in RAM,
    // and a capture then reads them back one by one from the page files (some on hard disks on some PCs). Real use: ~1 s
    // from hotkey to overlay after 3 h idle (2026-12-05 00:09), most of it before the screen read even started. So a
    // capture hotkey reads just these pages back in bulk (Wake), and while ShareX is idle the capture page guard reads
    // any of them that left RAM back into standby memory (see StartCapturePageGuard). Sorted, non-overlapping, written
    // only on the UI thread (the guard reads it).
    private static MemoryRange[] _capturePages = [];
    // _capturePages split by the learning release that last saw a capture touch the pages, oldest first (disjoint;
    // together they make up _capturePages). Past the cap the least recently touched pages leave first, and pages no
    // capture touched for CapturePageUnusedReleaseLimit learning releases leave. Touched only on the UI thread.
    private static CapturePageLayer[] _capturePageLayers = [];
    // Learning releases so far: the clock the layers' ages count in. Touched only on the UI thread.
    private static int _learningReleaseCount;
    // _capturePages as published by the last release for the next capture's Wake(), which takes it (like _pagedOut).
    private static MemoryRange[]? _capturePagesForWake;
    private static long _capturePageBytes;
    private static long _capturePageBytesLogged;
    private static int _driftPageOutCount;
    // Set between two releases: a capture ran / something else ran (start-up counts as something else).
    private static int _captureSinceRelease;
    private static int _otherSinceRelease = 1;

    /// <summary>Most capture pages listed (the cap keeps a long session with many different jobs from slowly listing
    /// everything, and bounds what a capture hotkey and the guard read back). Past it, the pages captures touched least
    /// recently leave the list first.</summary>
    internal const long HotSetCapBytes = 64L * 1024 * 1024;
    // Below this the capture-page list is too small to stand for a capture (for example before the first capture or
    // after GC freed most of it): captures still read back everything paged out.
    private const long HotSetMinBytes = 4L * 1024 * 1024;
    /// <summary>A listed capture page leaves the list once this many learning releases in a row found that the capture
    /// before them did not touch it.</summary>
    internal const int CapturePageUnusedReleaseLimit = 8;
    /// <summary>Size of the capture-page list (addresses only; the pages are paged out while idle).</summary>
    internal static long HotBytes => Volatile.Read(ref _capturePageBytes);

    private struct CapturePageLayer
    {
        public MemoryRange[] Pages;
        public int LastUsedAt;
    }

    /// <summary>Hotkey jobs that are screen captures (their pages are learned; they skip the bulk prefetch).</summary>
    internal static bool IsCaptureJob(HotkeyType job) => job is HotkeyType.PrintScreen or HotkeyType.ActiveWindow or
        HotkeyType.CustomWindow or HotkeyType.ActiveMonitor or HotkeyType.RectangleRegion or HotkeyType.RectangleTransparent or
        HotkeyType.CustomRegion or HotkeyType.LastRegion or HotkeyType.ScrollingCapture;

    private static bool _tidyDeferred;
    private static bool _tidyDeferredByMouseHook;
    private static long _tidyDeferredTicket;
    private static int _tidyRetryAttempt;
    private static bool _tidyDeferLogged;
    // For the deferral now waiting (written under Sync; all but the last cleared with it): the release left its page-out
    // to it because a fullscreen window was in front (also cleared once that page-out runs); a fullscreen window was seen
    // in front; when a look first found none in front after that (null: one was in front at the last look, or a look was
    // held back by something else); the "after other work" the release that left it decided its heap tidy with (null: no
    // release left it); when a fullscreen window was first seen (for the log).
    private static bool _pageOutWaitsForFullscreen;
    private static bool _fullscreenSeenInDeferral;
    private static long? _fullscreenGoneAt;
    private static bool? _releaseTidyAfterOtherWork;
    private static long _fullscreenDeferredAt;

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
    internal static int FullscreenSettleMilliseconds { get; set; } = DefaultFullscreenSettleMilliseconds;
    internal static int FullscreenSettleCheckMilliseconds { get; set; } = DefaultFullscreenSettleCheckMilliseconds;
    internal static int ImageWindowRecheckMilliseconds { get; set; } = DefaultImageWindowRecheckMilliseconds;
    // Idle releases whose page-out a fullscreen window held back and that paged out later, once it was gone.
    internal static int FullscreenDeferredPageOutCount => Volatile.Read(ref _fullscreenDeferredPageOutCount);
    private static int _fullscreenDeferredPageOutCount;
    internal static long TidyAllocationThresholdBytes { get; set; } = DefaultTidyAllocationThresholdBytes;
    internal static long TidyCommitThresholdBytes { get; set; } = DefaultTidyCommitThresholdBytes;
    internal static long TidyExcessCommitThresholdBytes { get; set; } = DefaultTidyExcessCommitThresholdBytes;
    internal static Func<bool>? FullscreenCheckOverride { get; set; }
    internal static int IdleDriftCheckMilliseconds { get; set; } = DefaultIdleDriftCheckMilliseconds;
    internal static int IdleDriftBaselineDelayMilliseconds { get; set; } = DefaultIdleDriftBaselineDelayMilliseconds;
    internal static long IdleDriftBytes { get; set; } = DefaultIdleDriftBytes;
    internal static long IdleGarbageCollectBytes { get; set; } = DefaultIdleGarbageCollectBytes;
    internal static int IdleGarbageCollectionCount => Volatile.Read(ref _idleGarbageCollectionCount);
    internal static int DriftPageOutCount => Volatile.Read(ref _driftPageOutCount);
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

    // Test seams: every page-out (the idle release's, the window release's, the deferred one and the drift check's), every
    // blocking collection, and every call into a GPU step (overlay trim, hidden-window reset, janitor frame, DXGI trims) this
    // class makes, so a check can prove that nothing of the kind ran in a stretch of time.
    internal static int IdlePageOutCount => Volatile.Read(ref _idlePageOutCount);
    internal static int IdleBlockingCollectionCount => Volatile.Read(ref _idleBlockingCollectionCount);
    internal static int IdleGpuTrimCount => Volatile.Read(ref _idleGpuTrimCount);
    private static int _idlePageOutCount;
    private static int _idleBlockingCollectionCount;
    private static int _idleGpuTrimCount;

    private static void CountGpuTrim() => Interlocked.Increment(ref _idleGpuTrimCount);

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
            StartFullscreenLookout();
        }
    }

    /// <summary>
    /// Reads the private pages the idle release paged out back into RAM in bulk on a worker thread (into standby
    /// memory: the pages a job touches then come back without a disk read), so hotkeys, captures and long-idle wakes do
    /// not wait on one-page-at-a-time reads from the page files.
    /// For a capture (<paramref name="forCapture"/>) with a learned capture-page list (<see cref="HotBytes"/> at least
    /// <see cref="HotSetMinBytes"/>), only the listed capture pages are read back: the capture needs little else, and a
    /// bulk read of everything paged out (~150 MB, partly from page files on hard disks on some PCs) can make the
    /// capture's own few reads wait behind it.
    /// </summary>
    internal static void Wake(bool forCapture = false)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (forCapture && Volatile.Read(ref _capturePageBytes) >= HotSetMinBytes)
        {
            MemoryRange[]? capturePages = Interlocked.Exchange(ref _capturePagesForWake, null);
            if (capturePages != null) Prefetch(capturePages);
            return;
        }

        // The capture pages are part of everything paged out, read back below.
        Interlocked.Exchange(ref _capturePagesForWake, null);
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
    /// pages are learned as capture pages at the next idle release.</summary>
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
        WindowWatchTimers previousWatches;
        Timer? previousGuard;
        bool pageOutDropped;
        lock (Sync)
        {
            Interlocked.Increment(ref _ticket);
            previous = _delayCts;
            _delayCts = null;
            previousRetry = ClearDeferredTidyLocked(out pageOutDropped);
            previousDrift = _driftCts;
            _driftCts = null;
            previousWatches = EndWindowWatchesLocked();
            previousGuard = TakeCapturePageGuardLocked();
        }

        // Run Wake() AFTER incrementing _ticket under Sync so a concurrent PagePrivateDataOut() either
        // sees the new ticket and prefetches its own ranges, or already published them for Wake() to prefetch.
        Wake(forCapture);
        CancelQuietly(previous);
        CancelQuietly(previousRetry);
        CancelQuietly(previousDrift);
        previousWatches.Cancel();
        previousGuard?.Dispose();
        if (pageOutDropped)
        {
            LogHeldPageOutDropped(forCapture ? "a capture started" : "ShareX was used again");
        }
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
        WindowWatchTimers previousWatches;
        Timer? previousGuard;
        long ticket;
        bool pageOutDropped;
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
            previousRetry = ClearDeferredTidyLocked(out pageOutDropped);
            previousDrift = _driftCts;
            _driftCts = null;
            previousWatches = EndWindowWatchesLocked();
            previousGuard = TakeCapturePageGuardLocked();
        }

        CancelQuietly(previous);
        CancelQuietly(previousRetry);
        CancelQuietly(previousDrift);
        previousWatches.Cancel();
        previousGuard?.Dispose();
        if (pageOutDropped)
        {
            LogHeldPageOutDropped("a new idle period began");
        }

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
            RegionCaptureIntegration.IsCaptureInFlight || RegionCaptureIntegration.ActiveWindowCount > 0 ||
            ScrollingCaptureWindowIntegration.IsSessionActive)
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
        WindowWatchTimers previousWatches;
        Timer? linkKeeper;
        Timer? previousGuard;
        lock (Sync)
        {
            linkKeeper = _screenLinkKeeper;
            _screenLinkKeeper = null;
            Volatile.Write(ref _shutdown, 1);
            Interlocked.Increment(ref _ticket);
            Volatile.Write(ref _lastPagedOutTicket, 0);
            previous = _delayCts;
            _delayCts = null;
            previousRetry = ClearDeferredTidyLocked();
            previousDrift = _driftCts;
            _driftCts = null;
            previousWatches = EndWindowWatchesLocked();
            previousGuard = TakeCapturePageGuardLocked();
        }

        CancelQuietly(previous);
        CancelQuietly(previousRetry);
        CancelQuietly(previousDrift);
        previousWatches.Cancel();
        previousGuard?.Dispose();
        linkKeeper?.Dispose();
        StopFullscreenLookout();
        Interlocked.Exchange(ref _pagedOut, null);
        Interlocked.Exchange(ref _capturePagesForWake, null);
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
        WindowWatchTimers previousWatches;
        Timer? previousGuard;
        lock (Sync)
        {
            Volatile.Write(ref _shutdown, 0);
            Interlocked.Increment(ref _ticket);
            Volatile.Write(ref _lastPagedOutTicket, 0);
            previous = _delayCts;
            _delayCts = null;
            previousRetry = ClearDeferredTidyLocked();
            previousDrift = _driftCts;
            _driftCts = null;
            previousWatches = EndWindowWatchesLocked();
            previousGuard = TakeCapturePageGuardLocked();
        }

        CancelQuietly(previous);
        CancelQuietly(previousRetry);
        CancelQuietly(previousDrift);
        previousWatches.Cancel();
        previousGuard?.Dispose();
        Interlocked.Exchange(ref _pagedOut, null);
        Interlocked.Exchange(ref _capturePagesForWake, null);
        _out = [];
        Volatile.Write(ref _capturePages, []);
        _capturePageLayers = [];
        _learningReleaseCount = 0;
        Volatile.Write(ref _capturePageBytes, 0);
        Volatile.Write(ref _capturePageBytesLogged, 0);
        Volatile.Write(ref _capturePageGuardCheckCount, 0);
        Volatile.Write(ref _capturePageGuardReadBackBytes, 0);
        CapturePageGuardIntervalMilliseconds = DefaultCapturePageGuardIntervalMilliseconds;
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
        ResetUnfocusedWindowsForTesting();
        lock (LiveWindows)
        {
            LiveWindows.Clear();
        }
        SeedExistingWindows();
        EnsureCompositorContextLossHooked(null);
        QuietDelayMilliseconds = DefaultQuietMilliseconds;
        TidyRetryDelayMilliseconds = DefaultTidyRetryDelayMilliseconds;
        MaxTidyRetryAttempts = DefaultMaxTidyRetryAttempts;
        FullscreenSettleMilliseconds = DefaultFullscreenSettleMilliseconds;
        FullscreenSettleCheckMilliseconds = DefaultFullscreenSettleCheckMilliseconds;
        ImageWindowRecheckMilliseconds = DefaultImageWindowRecheckMilliseconds;
        Volatile.Write(ref _fullscreenDeferredPageOutCount, 0);
        TidyAllocationThresholdBytes = DefaultTidyAllocationThresholdBytes;
        TidyCommitThresholdBytes = DefaultTidyCommitThresholdBytes;
        TidyExcessCommitThresholdBytes = DefaultTidyExcessCommitThresholdBytes;
        FullscreenCheckOverride = null;
        EnableAggressiveGc = false;
        IdleDriftCheckMilliseconds = DefaultIdleDriftCheckMilliseconds;
        IdleDriftBaselineDelayMilliseconds = DefaultIdleDriftBaselineDelayMilliseconds;
        IdleDriftBytes = DefaultIdleDriftBytes;
        IdleGarbageCollectBytes = DefaultIdleGarbageCollectBytes;
        Volatile.Write(ref _idleGarbageCollectionCount, 0);
        Volatile.Write(ref _driftPageOutCount, 0);
        Volatile.Write(ref _idlePageOutCount, 0);
        Volatile.Write(ref _idleBlockingCollectionCount, 0);
        Volatile.Write(ref _idleGpuTrimCount, 0);
        ResetFullscreenLookoutForTesting();
    }

    // Must be called while holding Sync.
    private static CancellationTokenSource? ClearDeferredTidyLocked() => ClearDeferredTidyLocked(out _);

    // Must be called while holding Sync. pageOutWasWaiting: the deferral still held a page-out back for a fullscreen window,
    // which is dropped now without running (the caller logs why, see LogHeldPageOutDropped).
    private static CancellationTokenSource? ClearDeferredTidyLocked(out bool pageOutWasWaiting)
    {
        pageOutWasWaiting = _pageOutWaitsForFullscreen;
        Volatile.Write(ref _tidyDeferred, false);
        Volatile.Write(ref _tidyDeferredByMouseHook, false);
        _tidyDeferredTicket = 0;
        _tidyRetryAttempt = 0;
        _tidyDeferLogged = false;
        _pageOutWaitsForFullscreen = false;
        _fullscreenSeenInDeferral = false;
        _fullscreenGoneAt = null;
        _releaseTidyAfterOtherWork = null;
        CancellationTokenSource? previous = _tidyRetryCts;
        _tidyRetryCts = null;
        return previous;
    }

    // One line whenever a page-out a fullscreen window held back is dropped without running (none when ShareX closes).
    private static void LogHeldPageOutDropped(string why)
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing) return;
        DebugHelper.WriteLine($"Idle memory page-out held back by a fullscreen window dropped: {why}; left to the next idle release.");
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

        if (!IsCaptureOverlayOrToast(window) && !IsHelperWindow(window))
        {
            QueueUnfocusedWindowCheck();
        }
    }

    private static bool IsPartOfCapture(Window window) => window.GetType().Name is
        "RegionCaptureWindow" or "RegionCaptureTransparentWindow" or "ScrollingCaptureWindow" or "ScrollingCaptureRegionWindow" or "NotificationWindow";

    private static void OnWindowClosed(Window window)
    {
        if (ReferenceEquals(window, _activeJanitorWindow)) return;
        UntrackLiveWindow(window);
        if (HoldsImage(window))
        {
            if (!IsAutoHideSweepInProgress)
            {
                // As before change A, unless a fullscreen wait or the settle after one holds this idle period: then the
                // release comes once it is over, as for a plain window closing (ScheduleAfterWindowGone).
                ScheduleAfterWindowGone();
            }
        }
        else if (!IsCaptureOverlayOrToast(window) && !IsTrayMenuGoneForItsCommand(window))
        {
            // The last window (or the tray menu) going may have to bring back the idle release it stopped.
            QueueUnfocusedWindowCheck();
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

            // The one funnel every Schedule() ends in: inside the settle after a fullscreen window the fullscreen record saw,
            // the release waits until it is over (it stays pending meanwhile, so whatever leaves work to a pending release
            // still does). Then no caller of Schedule() starts a release inside the settle. With one in front at the last look
            // it goes on as before: the release itself holds its tidy and page-out back for it. Once it has waited, one back in
            // front (the user went back into the game before the settle was over) keeps it waiting, looking at the record
            // again after the retry delay; only while the look-out runs, since nothing else would end that "in front".
            bool waitLogged = false;
            bool waited = false;
            while (FullscreenRecordHoldLeftMilliseconds(Environment.TickCount64, out bool inFront) is long holdLeftMs &&
                holdLeftMs > 0 && (!inFront || (waited && Volatile.Read(ref _fullscreenLookout) != null)))
            {
                if (!waitLogged)
                {
                    waitLogged = true;
                    LogReleaseWaitsForFullscreenSettle(holdLeftMs);
                }

                long waitMs = inFront ? Math.Max(1, TidyRetryDelayMilliseconds) : holdLeftMs;
                await Task.Delay((int)Math.Min(waitMs, int.MaxValue), token).ConfigureAwait(false);
                waited = true;
                if (token.IsCancellationRequested || Volatile.Read(ref _shutdown) != 0 ||
                    ApplicationLifecycle.IsClosing || ticket != Volatile.Read(ref _ticket))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }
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

    private static void LogReleaseWaitsForFullscreenSettle(long holdLeftMs)
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing) return;
        long goneForMs = Math.Max(0, FullscreenSettleMilliseconds - holdLeftMs);
        DebugHelper.WriteLine(
            $"Idle memory release waits: a fullscreen window was in front until {goneForMs / 1000.0:0} s ago; it runs once none " +
            $"has been for {FullscreenSettleMilliseconds} ms.");
    }

    // TryGetDeferredWaitReason for the idle release, also held by the settle after a fullscreen window the fullscreen record
    // saw (one that went while this release ran: the release started with it in front; or one seen during the deferral's
    // heap tidy, for the page-out after it). Reads the record after the look
    // TryGetDeferredWaitReason makes; adds no look.
    private static bool TryGetReleaseWaitReason(out string? reason, out bool byMouseHook)
    {
        if (TryGetDeferredWaitReason(out reason, out byMouseHook)) return true;
        if (!FullscreenRecordHolds(Environment.TickCount64)) return false;
        reason = FullscreenWaitReason;
        byMouseHook = false;
        return true;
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
                        QueueUnfocusedWindowCheck();
                        return;
                    }
                }

                QueueUnfocusedWindowCheck();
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
            // flush, heap tidy) touches more of them: only the capture's pages are learned (see _capturePages). Listed
            // capture pages were paged out like the rest, so this also shows which of them the capture really touched.
            // The address-space walk runs off the UI thread; it reads no UI state.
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
            CountGpuTrim();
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
                if (TryGetReleaseWaitReason(out string? lossWaitReason, out bool lossByMouseHook))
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
                CountGpuTrim();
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
            // Kept for a deferred retry: it decides on the tidy as this release did (see DeferredTidyAfterOtherWork).
            // A fullscreen window seen at the context loss above holds the tidy back with the page-out, until none has
            // been in front for FullscreenSettleMilliseconds, also when it went during the trim since.
            bool tidyAfterOtherWork = Volatile.Read(ref _otherSinceRelease) != 0;
            if (!EnableAggressiveGc && deferReason != FullscreenWaitReason && ShouldTidyHeap(tidyAfterOtherWork))
            {
                if (TryGetReleaseWaitReason(out string? waitReason, out bool byMouseHook))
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

                Interlocked.Increment(ref _idleBlockingCollectionCount);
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

            // Unlock every resident non-shareable private page (the pages captures use too) into Windows standby/compressed
            // RAM while leaving R2R shared DLL mappings, so idle PrivateWS drops to a few MB; Wake() reads the pages back
            // in bulk (a capture: only the listed capture pages), and the capture page guard keeps those in RAM.
            // A fullscreen window in front holds the page-out back like the heap tidy: the deferred retry below pages out
            // once none has been in front for FullscreenSettleMilliseconds. That holds whatever else holds the release
            // back at the same time (a mouse hook, a context loss).
            bool pageOutWaitsForFullscreen = false;
            if (OperatingSystem.IsWindows() &&
                CanReleaseOnUi(ticket, token) &&
                !AnyWindowActive() &&
                !ShareX.Tools.MouseHighlighterManager.IsManuallyActive)
            {
                if (deferTidy)
                {
                    // (The record is read after the look, which writes it.)
                    pageOutWaitsForFullscreen = deferReason == FullscreenWaitReason || IsForegroundFullscreenForTidy() ||
                        FullscreenRecordHolds(Environment.TickCount64);
                }
                else if (TryGetReleaseWaitReason(out string? pageOutWaitReason, out bool pageOutByMouseHook))
                {
                    pageOutWaitsForFullscreen = pageOutWaitReason == FullscreenWaitReason;
                    if (pageOutWaitsForFullscreen)
                    {
                        // A mouse hook installed too is recorded as with a tidy due: removing it wakes the retry.
                        deferredByMouseHook = pageOutByMouseHook;
                    }
                }
                else
                {
                    // Learn only from a period with a capture and nothing else (never from start-up). After the start-up
                    // release, the follow-up release below starts its own drift monitor and guard.
                    PageOutIdle(ticket, token, usedByCapture, snapshotMs, startWatch: !startupRelease);
                    pagedOut = true;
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
            else if ((deferTidy || pageOutWaitsForFullscreen || Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0) &&
                !token.IsCancellationRequested)
            {
                bool fullscreenWait = pageOutWaitsForFullscreen || deferReason == FullscreenWaitReason;
                NoteReleaseDeferral(ticket, tidyAfterOtherWork, fullscreenWait, pageOutWaitsForFullscreen);
                ScheduleDeferredTidyRetry(
                    ticket,
                    nextAttempt: 1,
                    Math.Max(0, TidyRetryDelayMilliseconds),
                    fullscreenWait ? FullscreenWaitReason : deferReason ?? "context loss during idle release",
                    deferredByMouseHook);
            }

            if (!startupRelease && HasVisibleNonMaintenanceWindow())
            {
                QueueUnfocusedWindowCheck();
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

    // The idle release's page-out: pages out every resident private page (learning usedByCapture as capture pages when
    // the period since the last release had a capture and nothing else), then, while still quiet, publishes what is out
    // for Wake() and (with startWatch) starts the drift check and the capture page guard. Returns false when activity came
    // in meanwhile and the pages were read back. UI thread only.
    private static bool PageOutIdle(long ticket, CancellationToken token, MemoryRange[]? usedByCapture, double snapshotMs, bool startWatch, bool allowUnfocusedImageWindows = false)
    {
        // The flags are read again here: a window opened since the snapshot sets "other" without stopping the release.
        bool capture = Interlocked.Exchange(ref _captureSinceRelease, 0) != 0;
        bool other = Interlocked.Exchange(ref _otherSinceRelease, 0) != 0;
        Interlocked.Increment(ref _idlePageOutCount);
        var pagedRanges = PagePrivateDataOut(FindResidentPrivateRuns(), capture && !other ? usedByCapture : null, snapshotMs);
        bool stillQuiet;
        lock (Sync)
        {
            stillQuiet = ticket == Volatile.Read(ref _ticket) &&
                !token.IsCancellationRequested &&
                Volatile.Read(ref _shutdown) == 0;
            if (stillQuiet)
            {
                Volatile.Write(ref _lastPagedOutTicket, ticket);
                PublishForWake();
            }
        }

        if (stillQuiet && startWatch)
        {
            int gen0AtTrim = GC.CollectionCount(0);
            StartIdleDriftMonitor(ticket, gen0AtTrim, allowUnfocusedImageWindows);
            StartCapturePageGuard(ticket);
        }
        else if (!stillQuiet && pagedRanges != null && Volatile.Read(ref _shutdown) == 0)
        {
            Prefetch(pagedRanges);
        }

        return stillQuiet;
    }

    // The deferral a release of this ticket leaves behind: the "after other work" it decided its heap tidy with, and
    // whether a fullscreen window was in front (and held its page-out back).
    private static void NoteReleaseDeferral(long ticket, bool tidyAfterOtherWork, bool fullscreenInFront, bool pageOutWaits)
    {
        lock (Sync)
        {
            if (ticket != Volatile.Read(ref _ticket)) return;
            _releaseTidyAfterOtherWork = tidyAfterOtherWork;
        }

        if (fullscreenInFront)
        {
            NoteFullscreenInFront(ticket, pageOutWaits);
        }
    }

    // The deferral of this ticket: a fullscreen window is in front now (from the release: and it held the page-out back).
    // The first one seen in a deferral is logged, whatever held the release back before it.
    private static void NoteFullscreenInFront(long ticket, bool pageOutWaits = false)
    {
        bool firstSeen;
        lock (Sync)
        {
            // Nothing is logged while ShareX closes (the retry it would announce is not scheduled then).
            if (ticket != Volatile.Read(ref _ticket) || Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing) return;
            firstSeen = !_fullscreenSeenInDeferral;
            if (firstSeen)
            {
                _fullscreenDeferredAt = Environment.TickCount64;
            }

            _fullscreenSeenInDeferral = true;
            _fullscreenGoneAt = null;
            _pageOutWaitsForFullscreen |= pageOutWaits;
            // The other waits learn of it through the fullscreen watch (this deferral writes its own line).
            NoteFullscreenWatchInFrontLocked(writeLine: false, lineWrittenElsewhere: true);
        }

        if (firstSeen)
        {
            // With no limit, a window wrongly taken for fullscreen would hold the release for good: the log names the
            // program in front (its file name only).
            DebugHelper.WriteLine(
                $"Idle memory release deferred ({FullscreenWaitReason}; in front: {ForegroundProcessNameForLog()}); looking again " +
                $"every {Math.Max(0, TidyRetryDelayMilliseconds)} ms while one is in front, released once none has been for " +
                $"{FullscreenSettleMilliseconds} ms.");
        }
    }

    // The deferral of this ticket was held back by something other than a fullscreen window (a mouse hook): no look for one
    // in front happens until the next retry, so the wait after a fullscreen window, if one is running, starts over from
    // the next look that finds none (the stretch with none in front must be seen unbroken).
    private static void RestartFullscreenSettle(long ticket)
    {
        lock (Sync)
        {
            if (ticket == Volatile.Read(ref _ticket))
            {
                _fullscreenGoneAt = null;
                if (_fullscreenWatchSeen)
                {
                    _fullscreenWatchGoneAt = null;
                }
            }
        }
    }

    // The "after other work" a deferred retry decides on the heap tidy with. A deferral that waited for a fullscreen
    // window decides as the release it continues did: that release did not page out, so its finally marked other work,
    // which alone would turn on the commit rule (a blocking full collection) the release itself did not apply after a
    // period with only captures. Other deferrals read the mark as it stands.
    private static bool DeferredTidyAfterOtherWork()
    {
        lock (Sync)
        {
            if (_fullscreenSeenInDeferral && _releaseTidyAfterOtherWork is bool fromRelease)
            {
                return fromRelease;
            }
        }

        return Volatile.Read(ref _otherSinceRelease) != 0;
    }

    // How much longer the deferral of this ticket waits after a fullscreen window, now that the retry's look found none in
    // front and no mouse hook (0: no fullscreen window held it back, or none has been in front for
    // FullscreenSettleMilliseconds). Counted from the first look that found none in front, so the wait is never shorter
    // than that, whatever the time between looks.
    // -1: the retry (retryCts) is no longer the current one: OnMouseHooksCleared, maybe on the hook thread after the look,
    // replaced it, and the deferral, the wait and a page-out held back included, is the replacement's (it looks only
    // QuietDelayMilliseconds later, time no look covered). Decided under Sync, where OnMouseHooksCleared swaps the retry; a
    // current retry is no longer marked as waiting for a mouse hook from here, so it cannot be replaced after this.
    // A deferral that saw no fullscreen window itself (it waited for a mouse hook or a context loss) takes over a settle the
    // fullscreen record holds: from then on it is a deferral after a fullscreen window everywhere (the context-loss hold, the
    // window-in-use wait, the activation check, the auto-hide check). Either way it waits at least as long as the record.
    private static long FullscreenSettleLeftMilliseconds(long ticket, CancellationTokenSource retryCts)
    {
        lock (Sync)
        {
            if (ticket != Volatile.Read(ref _ticket) || !ReferenceEquals(_tidyRetryCts, retryCts)) return -1;
            Volatile.Write(ref _tidyDeferredByMouseHook, false);
            long now = Environment.TickCount64;
            long recordLeft = FullscreenRecordHoldLeftMilliseconds(now, out _);
            if (!_fullscreenSeenInDeferral)
            {
                if (recordLeft == 0) return 0;
                _fullscreenSeenInDeferral = true;
                _fullscreenDeferredAt = now;
                _fullscreenGoneAt = FullscreenRecordGoneAt;
            }

            _fullscreenGoneAt ??= now;
            if (_fullscreenWatchSeen)
            {
                _fullscreenWatchGoneAt ??= now;
            }
            long left = Math.Max(0, FullscreenSettleMilliseconds - (now - _fullscreenGoneAt.Value));
            if (left == 0 && _fullscreenWatchSeen && !IsFullscreenWatchHeldLocked(now))
            {
                // The settle is over for the watch too: it ends here, so it does not stay "seen" for the rest of the idle
                // period (a later, unrelated context loss is not held back by it).
                EndFullscreenWatchLocked();
            }

            return Math.Max(left, recordLeft);
        }
    }

    // Why the idle release cannot run now when the ticket is still current (see CanReleaseOnUi), for the log.
    private const string BusyReasonForLog = "ShareX is busy (a capture, a task, a recording or an image window)";

    // The page-out a fullscreen window held back, run by the deferred retry once none has been in front for
    // FullscreenSettleMilliseconds, under the release's own conditions (the caller has just asked
    // TryGetDeferredWaitReason). It learns no capture pages (the release that follows the next capture does). UI thread only.
    private static void PageOutAfterFullscreen(long ticket, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Activity, a capture or a new idle period ended the wait (and logged the drop there), or ShareX is closing.
        if (token.IsCancellationRequested || ticket != Volatile.Read(ref _ticket) ||
            Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        string? skippedBecause =
            !CanReleaseOnUi(ticket, token) ? BusyReasonForLog :
            AnyWindowActive() ? "a ShareX window is active" :
            ShareX.Tools.MouseHighlighterManager.IsManuallyActive ? "the mouse highlighter is on" :
            null;
        if (skippedBecause != null)
        {
            // No longer waiting before the line is written: activity meanwhile finds no page-out waiting to log as dropped.
            bool dropped;
            lock (Sync)
            {
                dropped = ticket == Volatile.Read(ref _ticket) && _pageOutWaitsForFullscreen;
                if (dropped)
                {
                    _pageOutWaitsForFullscreen = false;
                }
            }

            if (dropped)
            {
                LogHeldPageOutDropped(skippedBecause);
            }

            return;
        }

        long heldMs;
        lock (Sync)
        {
            if (ticket != Volatile.Read(ref _ticket)) return;
            heldMs = Environment.TickCount64 - _fullscreenDeferredAt;
            // It runs now: activity from here on reads the pages back (it is not counted then), it does not drop it.
            _pageOutWaitsForFullscreen = false;
        }

        // Counted and logged only when the pages stayed out (activity meanwhile reads them back).
        if (PageOutIdle(ticket, token, usedByCapture: null, snapshotMs: 0, startWatch: true))
        {
            Interlocked.Increment(ref _fullscreenDeferredPageOutCount);
            DebugHelper.WriteLine(
                $"Idle memory paged out after a fullscreen window: held back {heldMs / 60_000.0:0.0} min, " +
                $"released once none had been in front for {FullscreenSettleMilliseconds / 1000.0:0} s.");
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

        CountGpuTrim();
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

            CountGpuTrim();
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
        // No limit while waiting for a fullscreen window to go (see DefaultMaxTidyRetryAttempts).
        bool fullscreenWait = reason == FullscreenWaitReason;
        CancellationTokenSource? cts = null;
        CancellationTokenSource? previous = null;
        bool shouldLogFirstDefer = false;
        bool shouldLogExhausted = false;
        bool pageOutDropped = false;
        bool shortenImmediately = false;
        bool releaseOwed = false;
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

            // A new deferral (from a release), not a retry rescheduling itself (one waiting for a fullscreen window keeps
            // its attempt number, so it can be 1 again).
            if (nextAttempt == 1 && activeRetryCts == null)
            {
                Interlocked.Increment(ref _tidyDeferredCount);
            }

            if (!fullscreenWait && nextAttempt > maxAttempts)
            {
                previous = ClearDeferredTidyLocked(out pageOutDropped);
                shouldLogExhausted = maxAttempts > 0;
                // A release this deferral's wait held back (see OweReleaseAfterWait) runs now that the wait gave up.
                releaseOwed = IsReleaseOwedLocked(expectedTicket) && _delayCts == null;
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

                // One line per deferral. A wait for a fullscreen window has its own line, written when one is first seen
                // (NoteFullscreenInFront).
                if (!_tidyDeferLogged)
                {
                    _tidyDeferLogged = true;
                    shouldLogFirstDefer = !fullscreenWait;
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
                $"Idle heap tidy retry limit ({maxAttempts}) reached; waiting for next idle pass" +
                (pageOutDropped ? "; the page-out a fullscreen window held back is dropped too (left to the next idle release)." : "."));
        }
        else if (pageOutDropped)
        {
            LogHeldPageOutDropped("no retries allowed");
        }

        if (cts != null)
        {
            _ = RunDeferredTidyRetryAsync(expectedTicket, nextAttempt, cts, effectiveDelayMs);
        }
        else if (releaseOwed)
        {
            // The wait gave up on a mouse hook, maybe inside the settle after a fullscreen window: the release is owed again
            // until that is over (no new idle period inside it).
            ScheduleOrOweRelease();
        }
    }

    private static void OnMouseHooksCleared()
    {
        // The release while ShareX windows stay open stopped looking because a hook stayed installed: look again, once (the
        // mark is used up here). (Its other waits look again on their own; with no window open there is nothing to look at.)
        long currentTicket = Volatile.Read(ref _ticket);
        if (Interlocked.CompareExchange(ref _unfocusedHookGaveUpTicket, -1, currentTicket) == currentTicket)
        {
            QueueUnfocusedWindowCheck();
        }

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
    // A page-out still held back for a fullscreen window is logged as dropped, with why.
    private static void ClearDeferredTidyIfActive(long ticket, CancellationTokenSource activeRetryCts, string why)
    {
        bool pageOutDropped = false;
        lock (Sync)
        {
            if (_tidyDeferredTicket == ticket && ReferenceEquals(_tidyRetryCts, activeRetryCts))
            {
                ClearDeferredTidyLocked(out pageOutDropped);
            }
        }

        if (pageOutDropped)
        {
            LogHeldPageOutDropped(why);
        }
    }

    // Clears deferred state for this ticket once tidy completed or is no longer needed, cancelling any
    // replacement retry queued for the same ticket.
    private static void ClearDeferredTidyOnComplete(long ticket, CancellationTokenSource activeRetryCts)
    {
        CancellationTokenSource? previous = null;
        bool lossLeftOver = false;
        bool releaseOwed = false;
        lock (Sync)
        {
            if (_tidyDeferredTicket == ticket)
            {
                // A context loss a deferral that saw a fullscreen window took over (see OnCompositorContextDisposed) after
                // its last look for one: a new idle release sweeps for it, as for a loss with no deferral waiting.
                lossLeftOver = _fullscreenSeenInDeferral && Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0 &&
                    _initialized && Volatile.Read(ref _shutdown) == 0 && _delayCts == null;
                previous = ClearDeferredTidyLocked();
                // A release this deferral's wait held back (an image window or the main window went, or an auto-hide
                // sweep closed windows, while it waited; see OweReleaseAfterWait): it runs now.
                releaseOwed = IsReleaseOwedLocked(ticket) && _delayCts == null;
            }
        }

        if (previous != null && !ReferenceEquals(previous, activeRetryCts))
        {
            CancelQuietly(previous);
        }

        if (lossLeftOver || releaseOwed)
        {
            // The new release queues the unfocused-window check itself when it ends. A deferral that ended before its look for
            // a fullscreen window (nothing left to do) may end with one in front or inside its settle: then the release is owed
            // until that is over (no new idle period inside it); the deferral is cleared, so the owed release has its own look.
            ScheduleOrOweRelease();
        }
        else if (HasVisibleNonMaintenanceWindow())
        {
            // The release while windows stay open takes over; what this deferral saw of a fullscreen window carries over in
            // the fullscreen watch, so that release still waits out the settle after it.
            QueueUnfocusedWindowCheck();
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
            ClearDeferredTidyIfActive(ticket, cts, "the retry failed");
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
                ClearDeferredTidyIfActive(ticket, cts, BusyReasonForLog);
                return;
            }

            Interlocked.Increment(ref _tidyRetryAttemptCount);

            bool needsLossSweep = Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0;
            bool needsPageOut = Volatile.Read(ref _pageOutWaitsForFullscreen);
            // While a page-out waits, whether a heap tidy is due cannot end the wait: that is decided once nothing holds
            // the release back any more (no garbage-collector query on the UI thread at every look meanwhile).
            bool needsHeapTidy = false;
            if (!needsPageOut)
            {
                needsHeapTidy = !EnableAggressiveGc && ShouldTidyHeap(DeferredTidyAfterOtherWork());
                if (!needsHeapTidy && !needsLossSweep)
                {
                    ClearDeferredTidyOnComplete(ticket, cts);
                    return;
                }
            }

            if (TryGetDeferredWaitReason(out string? waitReason, out bool byMouseHook))
            {
                RetryAfterWait(ticket, attempt, waitReason, byMouseHook, cts);
                return;
            }

            // Asked again before the wait after a fullscreen window counts this look (ShareX may have become busy during
            // the look above).
            if (!CanReleaseOnUi(ticket, token))
            {
                ClearDeferredTidyIfActive(ticket, cts, BusyReasonForLog);
                return;
            }

            // After a fullscreen window: wait until none has been in front for FullscreenSettleMilliseconds, looking every
            // FullscreenSettleCheckMilliseconds (one back in front sends the next look above and starts the wait over).
            long settleLeftMs = FullscreenSettleLeftMilliseconds(ticket, cts);
            if (settleLeftMs < 0)
            {
                // Replaced (see FullscreenSettleLeftMilliseconds): the replacement carries the deferral on.
                return;
            }

            if (settleLeftMs > 0)
            {
                ScheduleDeferredTidyRetry(
                    ticket,
                    attempt,
                    (int)Math.Min(settleLeftMs, Math.Max(1, FullscreenSettleCheckMilliseconds)),
                    FullscreenWaitReason,
                    deferredByMouseHook: false,
                    cts);
                return;
            }

            // The settle after a fullscreen window is over, but a ShareX window that took focus during the wait (Windows
            // activates one left open when a game closes) is in use: no blocking collection and no page-out while it is
            // (the page-out would be dropped for it). Look again after the retry delay, with no limit; the settle stays over.
            // (With no ShareX window open this never holds: the tray menu's anchor and capture overlays are not counted.)
            if (IsDeferralAfterFullscreen() && AnyWatchedWindowActive())
            {
                ScheduleDeferredTidyRetry(
                    ticket,
                    attempt,
                    Math.Max(0, TidyRetryDelayMilliseconds),
                    FullscreenWaitReason,
                    deferredByMouseHook: false,
                    cts);
                return;
            }

            if (needsPageOut)
            {
                needsHeapTidy = !EnableAggressiveGc && ShouldTidyHeap(DeferredTidyAfterOtherWork());
            }

            if (!needsHeapTidy && !needsLossSweep)
            {
                PageOutAfterFullscreen(ticket, token);
                ClearDeferredTidyOnComplete(ticket, cts);
                return;
            }

            // (No longer marked as waiting for a mouse hook: FullscreenSettleLeftMilliseconds cleared that.)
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
                    if (FullscreenRecordHolds(Environment.TickCount64))
                    {
                        // A fullscreen window was seen during the tidy: the janitor frame waits out its settle (the retry below
                        // runs it, with the sweep put back).
                        Interlocked.Increment(ref _pendingContextLossFinalizerSweeps);
                    }
                    else
                    {
                        Volatile.Write(ref _pendingImageWindowGpuTrim, 0);
                        await RenderJanitorTrimFrameAsync(ticket, token, purgeAllGpuResources: false);
                    }
                }
                if (!token.IsCancellationRequested && Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0)
                {
                    RetryAfterWork(ticket, attempt, "context loss during deferred GPU trim", byMouseHook: false, cts);
                }
                else if (needsPageOut && !token.IsCancellationRequested &&
                    TryGetReleaseWaitReason(out string? afterTidyWaitReason, out bool afterTidyByMouseHook))
                {
                    // Something came back in front (or a hook was installed) during the tidy: the page-out waits again.
                    RetryAfterWait(ticket, attempt, afterTidyWaitReason, afterTidyByMouseHook, cts);
                }
                else
                {
                    if (needsPageOut)
                    {
                        PageOutAfterFullscreen(ticket, token);
                    }

                    ClearDeferredTidyOnComplete(ticket, cts);
                }
            }
            else if (!token.IsCancellationRequested)
            {
                RetryAfterWork(ticket, attempt, "mouse hook installed", byMouseHook: true, cts);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ClearDeferredTidyIfActive(ticket, cts, "the retry failed");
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

    // Looks again once what holds this retry back (waitReason) may be gone. Waiting for a fullscreen window to go uses up
    // no attempts: it has no limit. Either way the wait after a fullscreen window starts over.
    private static void RetryAfterWait(long ticket, int attempt, string? waitReason, bool byMouseHook, CancellationTokenSource cts)
    {
        bool fullscreen = waitReason == FullscreenWaitReason;
        if (fullscreen)
        {
            NoteFullscreenInFront(ticket);
        }
        else
        {
            RestartFullscreenSettle(ticket);
        }

        ScheduleDeferredTidyRetry(
            ticket,
            fullscreen ? attempt : attempt + 1,
            Math.Max(0, TidyRetryDelayMilliseconds),
            waitReason,
            byMouseHook,
            cts);
    }

    // Looks again once this retry's own work could not finish (reason: a context loss or a mouse hook came during it).
    // Like the look before the work: a fullscreen window in front now makes it the wait for one (no limit), and either
    // way the wait after a fullscreen window starts over.
    private static void RetryAfterWork(long ticket, int attempt, string reason, bool byMouseHook, CancellationTokenSource cts) =>
        RetryAfterWait(ticket, attempt, IsForegroundFullscreenForTidy() ? FullscreenWaitReason : reason, byMouseHook, cts);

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
    // retries every TidyRetryDelayMilliseconds without running another janitor frame: at most MaxTidyRetryAttempts times
    // for a mouse hook; with no limit for a fullscreen window (a hook installed while one is in front too), and once none
    // is in front, only after none has been for FullscreenSettleMilliseconds (the page-out it held back runs then too).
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
            reason = FullscreenWaitReason;
            byMouseHook = false;
            return true;
        }

        reason = null;
        byMouseHook = false;
        return false;
    }

    // TryGetTidyWaitReason for the idle release and its deferred retry: a mouse hook installed while a fullscreen window
    // is in front gives the fullscreen reason (byMouseHook stays true, so removing the hook still wakes the retry), so the
    // wait keeps no limit and the page-out held back for the window is kept.
    private static bool TryGetDeferredWaitReason(out string? reason, out bool byMouseHook)
    {
        if (!TryGetTidyWaitReason(out reason, out byMouseHook)) return false;
        if (byMouseHook && IsForegroundFullscreenForTidy())
        {
            reason = FullscreenWaitReason;
        }

        return true;
    }

    // The file name of the program whose window is in front, for the log (never its window title or path). Where Windows
    // gives no path (a protected process), its process name, which has no extension.
    private static string ForegroundProcessNameForLog()
    {
        if (!OperatingSystem.IsWindows()) return "unknown";
        try
        {
            IntPtr handle = NativeMethods.GetForegroundWindow();
            return handle == IntPtr.Zero ? "no window" : ProcessFileNameForLog(handle);
        }
        catch
        {
            return "unknown";
        }
    }

    // The file name of the program that owns a window (never its title or path); its process name where Windows gives no
    // path.
    internal static string ProcessFileNameForLog(IntPtr handle)
    {
        if (!OperatingSystem.IsWindows() || handle == IntPtr.Zero) return "unknown";
        try
        {
            string? path = NativeMethods.GetProcessFilePathByWindowHandle(handle);
            string? name = !string.IsNullOrEmpty(path) ? System.IO.Path.GetFileName(path) : NativeMethods.GetProcessNameByWindowHandle(handle);
            return string.IsNullOrEmpty(name) ? "unknown" : name;
        }
        catch
        {
            return "unknown";
        }
    }

    /// <summary>A game or other fullscreen app is in front (the same check the idle tidy waits on).</summary>
    internal static bool IsForegroundFullscreen() => IsForegroundFullscreenForTidy();

    // Every look writes the fullscreen record (NoteFullscreenLook), the test override's answer included (tests fake games
    // through it). Invariant, keep it: no existing path gets an extra call of this method. The gates that read the record do
    // so after the look their path already makes, or without a look: several idle-suite checks hand out answers in order
    // from a counting fake, and one extra call on a path breaks them. Only the look-out adds looks.
    private static bool IsForegroundFullscreenForTidy()
    {
        bool inFront = LookForFullscreenWindowInFront();
        NoteFullscreenLook(inFront);
        return inFront;
    }

    private static bool LookForFullscreenWindowInFront()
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

        return IsForegroundWindowFullscreenForTidy(NativeMethods.GetForegroundWindow());
    }

    // The look for the window in front (foreground). A window of ShareX's own is never the fullscreen app: the look-out looks
    // during captures too, and the region capture overlay is a borderless window covering its monitor, so without this every
    // capture would count as a game. A ShareX window in front also means no game is.
    internal static bool IsForegroundWindowFullscreenForTidy(IntPtr foreground)
    {
        if (!OperatingSystem.IsWindows() || foreground == IntPtr.Zero)
        {
            return false;
        }

        if (NativeMethods.GetWindowThreadProcessId(foreground, out uint processId) != 0 && processId == (uint)Environment.ProcessId)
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

        return IsWindowHandleFullscreenForTidy(foreground);
    }

    internal static bool IsWindowHandleFullscreenForTidy(IntPtr handle)
    {
        if (!OperatingSystem.IsWindows() || handle == IntPtr.Zero ||
            NativeMethods.IsIconic(handle) || !NativeMethods.IsWindowVisible(handle) ||
            NativeMethods.IsWindowCloaked(handle))
        {
            return false;
        }

        if (IsDesktopShellWindow(handle))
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

        // (The shell check above already said no for this window's class.)
        return IsWindowFullscreenForTidy(
            isD3DFullscreen: false,
            className: null,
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

    private static bool IsDesktopShellClass(ReadOnlySpan<char> className) =>
        className.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
        className.Equals("WorkerW", StringComparison.OrdinalIgnoreCase) ||
        className.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
        className.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase);

    // The window's class is one of the desktop shell's. The class name is read into a stack buffer and compared as a span,
    // so the look allocates nothing (the look-out looks every 2 s for the life of the process; the drift check collects
    // at every 1 MB allocated). Same answers as reading it with NativeMethods.GetClassName (a 256-char buffer, no name for
    // a handle outside 1..int.MaxValue).
    private static unsafe bool IsDesktopShellWindow(IntPtr handle)
    {
        long value = handle.ToInt64();
        if (value <= 0 || value > int.MaxValue)
        {
            return false;
        }

        const int capacity = 256;
        char* buffer = stackalloc char[capacity];
        int length = GetClassNameW(handle, buffer, capacity);
        return length > 0 && IsDesktopShellClass(new ReadOnlySpan<char>(buffer, Math.Min(length, capacity)));
    }

    [DllImport("user32.dll", EntryPoint = "GetClassNameW", ExactSpelling = true)]
    private static extern unsafe int GetClassNameW(IntPtr hWnd, char* className, int maxCount);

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
        Interlocked.Increment(ref _idleBlockingCollectionCount);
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
            ScrollingCaptureWindowIntegration.IsSessionActive ||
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
                window.GetType().Name is "RegionCaptureWindow" or "RegionCaptureTransparentWindow" or "ScrollingCaptureRegionWindow")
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

        // Every GPU step is held back by the fullscreen watch: a fullscreen window in front, or the settle after one any wait
        // in this idle period saw (a look 1-44 s after a game exit must not find the coast clear just because none is in
        // front now). What is held back is owed to a later tick (_pendingImageWindowGpuTrim). The first look that finds one
        // in front names the program (once per watch).
        bool trimmedOverlay = false;
        if (RegionCaptureIntegration.HasUntrimmedParkedWindow && !IsHeldByFullscreenWatch(ticket))
        {
            Volatile.Write(ref _otherSinceRelease, 1);
            CountGpuTrim();
            await RegionCaptureIntegration.TrimParkedWindowForIdleAsync();
            trimmedOverlay = !RegionCaptureIntegration.HasUntrimmedParkedWindow;
        }
        if (!CanRunQuietGpuMaintenanceOnUi(ticket, token)) return trimmedOverlay;

        int resetHidden = 0;
        if (!IsHeldByFullscreenWatch(ticket))
        {
            resetHidden = await ResetHiddenWindowsRenderTargetsAsync(token);
            if (!CanRunQuietGpuMaintenanceOnUi(ticket, token)) return trimmedOverlay || resetHidden > 0;
        }
        else
        {
            Volatile.Write(ref _pendingImageWindowGpuTrim, 1);
        }

        bool ranFinalizerSweep = false;
        if (Volatile.Read(ref _pendingContextLossFinalizerSweeps) > 0 &&
            !TryGetTidyWaitReason(out _, out _) &&
            !IsHeldByFullscreenWatch(ticket))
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
            if (!IsHeldByFullscreenWatch(ticket))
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
        if (didWork && IsHeldByFullscreenWatch(ticket))
        {
            // A fullscreen window came in front during the steps above: the cache and DXGI trims wait for a later tick.
            Volatile.Write(ref _pendingImageWindowGpuTrim, 1);
        }
        else if (didWork)
        {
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
        Interlocked.Increment(ref _idleBlockingCollectionCount);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        if (LowLevelMouseHooks.AnyInstalled) return false;
        GC.WaitForPendingFinalizers();
        if (LowLevelMouseHooks.AnyInstalled) return false;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        NoteFullCollection(GC.CollectionCount(GC.MaxGeneration));
        return true;
    }

    // The quiet GPU recheck while an image window stays open. Its own timer, not the drift check's: a page-out while the
    // window stays open (see ExecuteUnfocusedWindowReleaseOnUiAsync) starts the drift check, which must not end the
    // recheck that still owes a GPU trim held back by a fullscreen window. A new idle period ends both.
    private static CancellationTokenSource? _quietRecheckCts;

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
            previous = _quietRecheckCts;
            _quietRecheckCts = recheckCts;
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
                await Task.Delay(Math.Max(1, ImageWindowRecheckMilliseconds), token).ConfigureAwait(false);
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
                if (ReferenceEquals(_quietRecheckCts, cts))
                {
                    _quietRecheckCts = null;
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
        CountGpuTrim();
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

    private static void StartIdleDriftMonitor(long ticket, int collectionsAtTrim, bool allowUnfocusedImageWindows = false)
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
        _ = MonitorIdleDriftAsync(ticket, collectionsAtTrim, driftCts, allowUnfocusedImageWindows);
    }

    private static async Task MonitorIdleDriftAsync(long ticket, int collectionsAtTrim, CancellationTokenSource cts, bool allowUnfocusedImageWindows)
    {
        CancellationToken token = cts.Token;
        int collections = collectionsAtTrim;
        try
        {
            // One round per page-out: read the settled level, then check against it until a check pages out again.
            while (IsDriftWatchCurrent(ticket, token))
            {
                await Task.Delay(IdleDriftBaselineDelayMilliseconds, token).ConfigureAwait(false);
                if (!IsDriftWatchCurrent(ticket, token)) return;
                long settled = ReadPrivateWorkingSet();

                bool pagedOutAgain = false;
                while (!pagedOutAgain)
                {
                    await Task.Delay(IdleDriftCheckMilliseconds, token).ConfigureAwait(false);
                    if (!IsDriftWatchCurrent(ticket, token)) return;
                    if (!HasDriftedSince(settled, collections)) continue;

                    // While something holds the page-out back (a fullscreen app in front, an active window), the pages
                    // are not read either: the next check asks again.
                    if (!await Dispatcher.UIThread.InvokeAsync(() => CanPageOutAgainOnUi(ticket, token, allowUnfocusedImageWindows))) continue;

                    // Reading every page's state takes about 20 ms: off the UI thread, so a capture hotkey that comes
                    // in meanwhile does not wait for it.
                    var scan = await Task.Run(() =>
                    {
                        CollectIdleGarbage(ticket, token);
                        return FindResidentPrivateRuns();
                    }).ConfigureAwait(false);
                    if (!IsDriftWatchCurrent(ticket, token)) return;

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!CanPageOutAgainOnUi(ticket, token, allowUnfocusedImageWindows)) return;
                        if (PageOutAgain(scan)) Interlocked.Increment(ref _driftPageOutCount);
                        collections = GC.CollectionCount(0);
                        pagedOutAgain = true;
                    });
                }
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

    // Gen-0 collections and bytes allocated when the drift check last saw a new collection (its own or the runtime's).
    private static int _idleGarbageCollections;
    private static long _idleGarbageMark;
    private static int _idleGarbageCollectionCount;

    // See DefaultIdleGarbageCollectBytes. Called by the drift check only.
    private static void CollectIdleGarbage(long ticket, CancellationToken token)
    {
        if (GC.CollectionCount(0) == _idleGarbageCollections)
        {
            if (GC.GetTotalAllocatedBytes() - _idleGarbageMark < IdleGarbageCollectBytes) return;
            // Asked again on this thread just before the pause (see TryGetTidyWaitReason for the mouse hook; a hotkey
            // may also have come in since the UI thread was asked). A collection held back here runs at a later check.
            if (LowLevelMouseHooks.AnyInstalled || !IsDriftWatchCurrent(ticket, token)) return;
            Interlocked.Increment(ref _idleBlockingCollectionCount);
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            Interlocked.Increment(ref _idleGarbageCollectionCount);
        }

        _idleGarbageCollections = GC.CollectionCount(0);
        _idleGarbageMark = GC.GetTotalAllocatedBytes();
    }

    // The idle release's own conditions for paging out, asked again for each extra page-out. UI thread only. The settle after
    // a fullscreen window the fullscreen record saw holds it too (read after the look TryGetTidyWaitReason makes): it holds
    // the gen-0 collection before the page-out as well (that runs only after this said yes); the next check asks again.
    private static bool CanPageOutAgainOnUi(long ticket, CancellationToken token, bool allowUnfocusedImageWindows = false) =>
        (allowUnfocusedImageWindows ? CanRunQuietGpuMaintenanceOnUi(ticket, token) : CanReleaseOnUi(ticket, token)) &&
        !AnyWindowActive() &&
        !ShareX.Tools.MouseHighlighterManager.IsManuallyActive &&
        !TryGetTidyWaitReason(out _, out _) &&
        FullscreenRecordHoldLeftMilliseconds(Environment.TickCount64, out _) == 0;

    private static bool IsDriftWatchCurrent(long ticket, CancellationToken token) =>
        !token.IsCancellationRequested &&
        Volatile.Read(ref _shutdown) == 0 &&
        !ApplicationLifecycle.IsClosing &&
        ticket == Volatile.Read(ref _ticket) &&
        Volatile.Read(ref _pagedOut) != null;

    // Whether pages came back into the working set since it settled after the last page-out: by its measured size where
    // Windows reports it, else by whether a garbage collection ran (one touches most of the managed heap).
    private static bool HasDriftedSince(long settledWorkingSet, int collectionsAtPageOut)
    {
        long now = settledWorkingSet > 0 ? ReadPrivateWorkingSet() : 0;
        return now > 0 ? now - settledWorkingSet >= IdleDriftBytes : GC.CollectionCount(0) != collectionsAtPageOut;
    }

    // Task Manager's "Memory" for this process; 0 where Windows cannot tell (before Windows 10 22H2).
    private static long ReadPrivateWorkingSet()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        ProcessMemoryCountersEx2 counters = new() { Size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>() };
        return GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.Size) ? (long)counters.PrivateWorkingSetSize : 0;
    }

    // Publishes, after a release, everything that is out now (this pass and earlier ones, minus what came back or was
    // freed), for Wake() and the screen-on prefetch; and the capture pages, which the next capture reads back.
    private static void PublishForWake()
    {
        PublishCapturePagesForWake();
        Volatile.Write(ref _pagedOut, _out);
    }

    private static void PublishCapturePagesForWake()
    {
        MemoryRange[] capturePages = Volatile.Read(ref _capturePages);
        Volatile.Write(ref _capturePagesForWake, capturePages.Length > 0 ? capturePages : null);
    }

    // Returns false when nothing is paged out any more (a capture or other activity took the list meanwhile).
    private static bool PageOutAgain((MemoryRange[] Resident, MemoryRange[] Committed) scan)
    {
        Dispatcher.UIThread.VerifyAccess();
        MemoryRange[]? earlier = Volatile.Read(ref _pagedOut);
        if (earlier == null) return false;
        Interlocked.Increment(ref _idlePageOutCount);
        MemoryRange[] again = PagePrivateDataOut(scan, usedByCapture: null);
        // Published even when nothing new went out: the lists may have dropped freed memory.
        if (Interlocked.CompareExchange(ref _pagedOut, _out, earlier) == earlier)
        {
            PublishCapturePagesForWake();
        }
        else if (again.Length > 0)
        {
            Prefetch(again);
        }

        return true;
    }

    // Both inputs address-ordered and non-overlapping; so is the result (ranges that overlap become one). Returns a
    // itself when b adds nothing to it, which is the usual case at a drift check.
    private static MemoryRange[] UnionRanges(MemoryRange[] a, MemoryRange[] b)
    {
        if (IsCoveredBy(b, a)) return a;
        MemoryRange[] joined = new MemoryRange[MergeRanges(a, b, null)];
        MergeRanges(a, b, joined);
        return joined;
    }

    // Walks a and b together in address order, joining ranges that overlap; writes the result to into (when given) and
    // returns its length.
    private static int MergeRanges(MemoryRange[] a, MemoryRange[] b, MemoryRange[]? into)
    {
        int i = 0, j = 0, count = 0;
        long lastStart = 0, lastEnd = 0;
        while (i < a.Length || j < b.Length)
        {
            MemoryRange range = j == b.Length || (i < a.Length && (long)a[i].VirtualAddress <= (long)b[j].VirtualAddress) ? a[i++] : b[j++];
            long start = (long)range.VirtualAddress;
            long end = start + (long)range.NumberOfBytes;
            if (count > 0 && start < lastEnd)
            {
                lastEnd = Math.Max(lastEnd, end);
            }
            else
            {
                lastStart = start;
                lastEnd = end;
                count++;
            }

            if (into != null)
            {
                into[count - 1] = new MemoryRange { VirtualAddress = (IntPtr)lastStart, NumberOfBytes = (IntPtr)(lastEnd - lastStart) };
            }
        }
        return count;
    }

    // Whether every range of inner lies inside one range of outer. Both address-ordered and non-overlapping.
    private static bool IsCoveredBy(MemoryRange[] inner, MemoryRange[] outer)
    {
        int j = 0;
        foreach (MemoryRange range in inner)
        {
            long start = (long)range.VirtualAddress;
            long end = start + (long)range.NumberOfBytes;
            while (j < outer.Length && (long)outer[j].VirtualAddress + (long)outer[j].NumberOfBytes <= start) j++;
            if (end <= start || j == outer.Length || (long)outer[j].VirtualAddress > start ||
                (long)outer[j].VirtualAddress + (long)outer[j].NumberOfBytes < end)
            {
                return false;
            }
        }
        return true;
    }

    private static void Prefetch(MemoryRange[] ranges)
    {
        if (ranges.Length == 0) return;
        ThreadPool.UnsafeQueueUserWorkItem(
            static r => PrefetchRanges(r),
            ranges,
            preferLocal: false);
    }

    private static void PrefetchRanges(MemoryRange[] ranges) => PrefetchRanges(ranges, ranges.Length);

    // Reads the first count ranges back into RAM (standby memory, not the working set); returns their size.
    private static unsafe long PrefetchRanges(MemoryRange[] ranges, int count)
    {
        fixed (MemoryRange* p = ranges)
        {
            PrefetchVirtualMemory(GetCurrentProcess(), (UIntPtr)count, p, 0);
        }

        long bytes = 0;
        for (int i = 0; i < count; i++) bytes += (long)ranges[i].NumberOfBytes;
        return bytes;
    }

    /// <summary>
    /// Pages out every resident private page (the capture pages too) and returns what it paged out.
    /// <paramref name="scan"/> is what <see cref="FindResidentPrivateRuns"/> found just before (the drift check reads it on
    /// a pool thread; a page freed or touched since is caught by the next pass). With
    /// <paramref name="usedByCapture"/> (paged-out pages a capture brought back, read at the start of the release that
    /// follows a period with a capture and nothing else), those pages are learned as capture pages first (see
    /// UpdateCapturePages). The bookkeeping, list building and log line all run before the page-out calls, so this
    /// pass's own work does not bring pages straight back into the working set after they went out. (The logger writes
    /// the queued line to its file from a pool thread a moment later; at the passes that log, that brings a few pages
    /// back.) UI thread only.
    /// </summary>
    private static MemoryRange[] PagePrivateDataOut(
        (MemoryRange[] Resident, MemoryRange[] Committed) scan, MemoryRange[]? usedByCapture, double snapshotMs = 0)
    {
        (MemoryRange[] resident, MemoryRange[] committed) = scan;
        long listedBefore = Volatile.Read(ref _capturePageBytes);
        MemoryRange[]? learned = usedByCapture != null ? IntersectRanges(usedByCapture, resident) : null;
        long leftBytes = UpdateCapturePages(learned, committed);

        // Out = out before plus everything paged out now; freed memory is dropped, so prefetches, learning and the guard
        // never look at addresses that are gone.
        _out = IntersectRanges(UnionRanges(_out, resident), committed);

        // One line when the capture-page list changes, or when a capture still brought a lot back; quiet otherwise.
        long listedNow = Volatile.Read(ref _capturePageBytes);
        long learnedBytes = learned != null ? TotalBytes(learned) : 0;
        if (Math.Abs(listedNow - Volatile.Read(ref _capturePageBytesLogged)) >= 4 * 1048576 || learnedBytes >= 4 * 1048576)
        {
            Volatile.Write(ref _capturePageBytesLogged, listedNow);
            DebugHelper.WriteLine($"Idle memory: paging out {TotalBytes(resident) / 1048576.0:0.0} MB, capture pages included; " +
                $"{listedNow / 1048576.0:0.0} MB of capture pages listed for read-back at the next capture (was " +
                $"{listedBefore / 1048576.0:0.0})" +
                (learned != null ? $"; the last capture brought back {learnedBytes / 1048576.0:0.0} MB that had been paged out " +
                    $"(reading that took {snapshotMs:0.0} ms)" : "; freed memory left the list") +
                (leftBytes > 0 ? $"; {leftBytes / 1048576.0:0.0} MB left the list (untouched for " +
                    $"{CapturePageUnusedReleaseLimit} idle releases after captures, or past the {HotSetCapBytes / 1048576} MB cap)." : "."));
        }

        foreach (MemoryRange range in resident)
        {
            VirtualUnlock(range.VirtualAddress, range.NumberOfBytes);
        }

        return resident;
    }

    /// <summary>
    /// Updates the capture-page list at an idle pass and returns how many bytes left it (other than freed memory). Freed
    /// memory always leaves. At a pass that learned (<paramref name="learned"/> not null: the pages the capture touched),
    /// those pages become the newest layer, pages no capture touched for <see cref="CapturePageUnusedReleaseLimit"/>
    /// learning passes leave, and past <see cref="HotSetCapBytes"/> the least recently touched pages leave first (lowest
    /// addresses first within a layer). UI thread only.
    /// </summary>
    private static long UpdateCapturePages(MemoryRange[]? learned, MemoryRange[] committed)
    {
        if (learned == null)
        {
            // Nothing learned and nothing listed was freed (the usual drift check): the list stays as it is.
            bool unchanged = true;
            foreach (CapturePageLayer layer in _capturePageLayers) unchanged &= IsCoveredBy(layer.Pages, committed);
            if (unchanged) return 0;
        }

        int now = learned != null ? ++_learningReleaseCount : _learningReleaseCount;
        List<CapturePageLayer> layers = new(_capturePageLayers.Length + 1);
        long left = 0;
        long total = 0;
        foreach (CapturePageLayer layer in _capturePageLayers)
        {
            MemoryRange[] pages = IntersectRanges(layer.Pages, committed);
            if (learned != null)
            {
                pages = SubtractRanges(pages, learned);
                if (pages.Length > 0 && now - layer.LastUsedAt >= CapturePageUnusedReleaseLimit)
                {
                    left += TotalBytes(pages);
                    continue;
                }
            }

            if (pages.Length == 0) continue;
            layers.Add(new CapturePageLayer { Pages = pages, LastUsedAt = layer.LastUsedAt });
            total += TotalBytes(pages);
        }

        if (learned is { Length: > 0 })
        {
            layers.Add(new CapturePageLayer { Pages = learned, LastUsedAt = now });
            total += TotalBytes(learned);
        }

        while (total > HotSetCapBytes && layers.Count > 0)
        {
            long excess = total - HotSetCapBytes;
            MemoryRange[] oldest = layers[0].Pages;
            long oldestBytes = TotalBytes(oldest);
            long leaving = Math.Min(excess, oldestBytes);
            if (leaving == oldestBytes)
            {
                layers.RemoveAt(0);
            }
            else
            {
                layers[0] = new CapturePageLayer { Pages = SubtractRanges(oldest, TakeUpToBytes(oldest, leaving)), LastUsedAt = layers[0].LastUsedAt };
            }

            left += leaving;
            total -= leaving;
        }

        MemoryRange[] all = [];
        foreach (CapturePageLayer layer in layers) all = UnionRanges(all, layer.Pages);
        _capturePageLayers = layers.ToArray();
        Volatile.Write(ref _capturePages, all);
        Volatile.Write(ref _capturePageBytes, total);
        return left;
    }

    // Every resident, non-shareable, unlocked, small private page, as address-ordered runs; and the committed readable
    // memory walked (to drop freed addresses from the paged-out list), regions that touch as one range.
    private static (MemoryRange[] Resident, MemoryRange[] Committed) FindResidentPrivateRuns()
    {
        const long pageSize = 4096;
        const ulong resident = 1;
        const ulong leaveAlone = (1UL << 15) | (1UL << 22) | (1UL << 23); // shareable, locked, large page
        const uint memCommit = 0x1000;
        const uint pageUnreadable = 0x01 | 0x100; // PAGE_NOACCESS | PAGE_GUARD
        const int keptRuns = 4096;

        // Taken for the scan and put back after it: a drift check's scan on a pool thread can overlap a release's.
        ScanBuffers buffers = Interlocked.Exchange(ref _scanBuffers, null) ?? new ScanBuffers();
        List<MemoryRange> ranges = buffers.Resident;
        List<MemoryRange> committed = buffers.Committed;
        int infoSize = Marshal.SizeOf<MemoryBasicInformation>();
        int pageInfoSize = Marshal.SizeOf<WorkingSetPage>();
        IntPtr process = GetCurrentProcess();
        WorkingSetPage[] pages = buffers.Pages;

        for (long address = 0; VirtualQuery((IntPtr)address, out MemoryBasicInformation region, (IntPtr)infoSize) != IntPtr.Zero;)
        {
            if (region.State == memCommit && (region.Protect & pageUnreadable) == 0)
            {
                long end = (long)region.BaseAddress + (long)region.RegionSize;
                long lastStart = committed.Count > 0 ? (long)committed[^1].VirtualAddress : 0;
                if (committed.Count > 0 && lastStart + (long)committed[^1].NumberOfBytes == (long)region.BaseAddress)
                {
                    committed[^1] = new MemoryRange { VirtualAddress = (IntPtr)lastStart, NumberOfBytes = (IntPtr)(end - lastStart) };
                }
                else
                {
                    committed.Add(new MemoryRange { VirtualAddress = region.BaseAddress, NumberOfBytes = region.RegionSize });
                }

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

        MemoryRange[] residentRuns = ranges.ToArray();
        MemoryRange[] committedRanges = committed.ToArray();

        // A release after a busy period finds far more runs than a drift check does: that long a list is not kept.
        ranges.Clear();
        committed.Clear();
        if (ranges.Capacity > keptRuns) ranges.Capacity = keptRuns;
        Volatile.Write(ref _scanBuffers, buffers);
        return (residentRuns, committedRanges);
    }

    private static long TotalBytes(MemoryRange[] ranges)
    {
        long total = 0;
        foreach (MemoryRange range in ranges) total += (long)range.NumberOfBytes;
        return total;
    }

    // Both inputs address-ordered and non-overlapping; so is the result. Returns a itself when b cuts nothing from it.
    private static MemoryRange[] IntersectRanges(MemoryRange[] a, MemoryRange[] b)
    {
        if (IsCoveredBy(a, b)) return a;
        MemoryRange[] result = new MemoryRange[OverlapRanges(a, b, null)];
        OverlapRanges(a, b, result);
        return result;
    }

    // Writes the parts of a that b covers to into (when given) and returns how many there are.
    private static int OverlapRanges(MemoryRange[] a, MemoryRange[] b, MemoryRange[]? into)
    {
        int count = 0;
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
                    if (into != null) into[count] = new MemoryRange { VirtualAddress = (IntPtr)overlapStart, NumberOfBytes = (IntPtr)(overlapEnd - overlapStart) };
                    count++;
                }
            }
        }
        return count;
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

    // PROCESS_MEMORY_COUNTERS_EX2.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage,
            PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCountersEx2 counters, uint size);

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

        QueueUnfocusedWindowCheck();
    }

    private static void TrackLiveWindow(Window window)
    {
        AttachWindowFocusHandlers(window);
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
        DetachWindowFocusHandlers(window);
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
        bool oweRelease = false;
        long ticket;
        lock (Sync)
        {
            // A game exit or a display mode switch disposes the context. A deferral that has seen a fullscreen window
            // sweeps for the loss itself, once none has been in front for FullscreenSettleMilliseconds; a new idle period
            // would drop it and release QuietDelayMilliseconds after the loss, with no wait after the window.
            // The same holds, in every state (ShareX windows open or not), while a fullscreen window is in front or its settle
            // runs (the fullscreen watch of this idle period, or the fullscreen record, which the look-out writes even when
            // nothing else looks): the loss starts no new idle period. A release pending (it waits out the settle first) or
            // a deferral (it takes the settle over) sweeps for it; otherwise the release is owed, and the owed release's look
            // starts it once the settle is over.
            ticket = Volatile.Read(ref _ticket);
            bool deferralHolds = Volatile.Read(ref _tidyDeferred) && _fullscreenSeenInDeferral;
            bool fullscreenHolds = IsFullscreenHoldLocked(Environment.TickCount64);
            bool canStart = _initialized && Volatile.Read(ref _shutdown) == 0 && _delayCts == null && !deferralHolds;
            shouldSchedule = canStart && !fullscreenHolds;
            if (fullscreenHolds)
            {
                _contextLossHeldForFullscreen = true;
                if (canStart)
                {
                    _releaseOwedTicket = ticket;
                    oweRelease = true;
                }
            }
        }

        if (shouldSchedule)
        {
            Schedule();
        }
        else if (oweRelease)
        {
            ArmOwedReleaseLook(ticket, Math.Max(1, FullscreenSettleCheckMilliseconds));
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
        CountGpuTrim();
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
