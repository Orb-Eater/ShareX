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

using Avalonia.Styling;
using Avalonia.Threading;
using ShareX.AvaloniaUI.Integration;
using ShareX.AvaloniaUI.Theming;
using ShareX.HelpersLib;
using ShareX.ImageEditor.Integration;
using SkiaSharp;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX.ScreenCaptureLib.Presentation.RegionCapture;

/// <summary>UI-thread boundary for the Avalonia region capture experience.</summary>
public static class RegionCaptureIntegration
{
    private static readonly object ActiveLock = new();
    private static readonly object EscapeHookLock = new();
    private static readonly HashSet<RegionCaptureWindow> ActiveWindows = [];
    private static readonly HashSet<RegionCaptureWindow> ClosingWindows = [];
    private static WindowsRegionEscapeHook? _escapeHook;
    private static WindowsRegionEscapeHook? _lingeringEscapeHook;
    private static nint _escapeWindowHandle;
    private static bool _escapeHookArmed;
    private static int _shutdown;
    private static int _userCaptureActivityCount;
    private static int _geometryRetryCount;
    private static int _inFlightCaptureCount;
    private static int _reusedWindowCount;

    // Reusable parked overlay window (UI-thread owned, never in ActiveWindows while parked).
    private static RegionCaptureWindow? _parkedWindow;
    private static RegionCaptureWindow? _inFlightMaintenanceWindow;
    private static Rectangle _parkedBounds;
    private static uint _parkedAnchorDpi;
    private static bool _parkedHasAnchorDpi;
    private static string? _parkedScreenSetup;
    private static CultureInfo? _parkedCulture;
    private static ThemeVariant? _parkedTheme;

    // UI-thread cached display/DPI anchor fingerprint keyed on (DxgiDesktopCapturer.DisplayGeneration, _displayOrDpiInvalidationEpoch, ScreenBounds).
    private static int _cachedSetupGeneration = -1;
    private static int _cachedSetupDpiEpoch = -1;
    private static int _displayOrDpiInvalidationEpoch;
    private static Rectangle _cachedSetupBounds;
    private static DpiAnchorInfo _cachedAnchorInfo;
    private static string? _cachedScreenSetup;

    internal sealed class CachedDirectRingCursor(byte[] pixels, IntPtr pixelsPtr, int rowBytes, int width, int height)
    {
        public readonly byte[] Pixels = pixels;
        public readonly IntPtr PixelsPtr = pixelsPtr;
        public readonly int RowBytes = rowBytes;
        public readonly int Width = width;
        public readonly int Height = height;
    }

    private static unsafe CachedDirectRingCursor? ExtractDirectRingCursorBytes(SKBitmap bmp)
    {
        if (bmp == null || bmp.ColorType != SKColorType.Bgra8888 || bmp.AlphaType != SKAlphaType.Premul)
        {
            return null;
        }
        IntPtr src = bmp.GetPixels();
        int w = bmp.Width;
        int h = bmp.Height;
        int rowBytes = bmp.RowBytes;
        if (src == IntPtr.Zero || w <= 0 || h <= 0 || rowBytes < w * 4) return null;
        int totalBytes = checked(rowBytes * h);
        byte[] copy = GC.AllocateArray<byte>(totalBytes, pinned: true);
        IntPtr pixelsPtr;
        fixed (byte* dst = copy)
        {
            Buffer.MemoryCopy((void*)src, dst, totalBytes, totalBytes);
            pixelsPtr = (IntPtr)dst;
        }
        return new CachedDirectRingCursor(copy, pixelsPtr, rowBytes, w, h);
    }

    internal sealed class DirectRingCursorPrefetch
    {
        public readonly IntPtr Handle;
        public float SizeMultiplier;
        public Point Hotspot;
        public Size EffectiveSize;
        public SKBitmap? Bitmap;
        public bool IsXor;
        public bool Failed;

        private readonly object _gate = new();
        private int _started;
        private int _done;
        private int _abandoned;

        internal DirectRingCursorPrefetch(IntPtr handle)
        {
            Handle = handle;
        }

        internal void RunWorker()
        {
            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            {
                return;
            }

            RunWorkerCore();
        }

        private void RunWorkerCore()
        {
            SKBitmap? produced = null;
            float mult = 1f;
            Point hotspot = Point.Empty;
            Size effSize = Size.Empty;
            bool isXor = false;
            bool failed = false;

            try
            {
                if (Volatile.Read(ref _shutdown) != 0 || Volatile.Read(ref _abandoned) != 0)
                {
                    failed = true;
                }
                else
                {
                    mult = CursorData.GetCursorSizeMultiplier();
                    if (!CursorData.TryReadCursorMetrics(Handle, mult, out hotspot, out _, out effSize) ||
                        effSize.Width <= 0 || effSize.Height <= 0)
                    {
                        failed = true;
                    }
                    else if (Volatile.Read(ref _shutdown) != 0 || Volatile.Read(ref _abandoned) != 0)
                    {
                        failed = true;
                    }
                    else
                    {
                        bool converted = WindowsImageInterop.TryFromIconWithoutBackground(Handle, effSize, out SKBitmap? bmp);
                        if (converted)
                        {
                            if (bmp != null &&
                                bmp.ColorType == SKColorType.Bgra8888 &&
                                bmp.AlphaType == SKAlphaType.Premul &&
                                bmp.GetPixels() != IntPtr.Zero)
                            {
                                produced = bmp;
                            }
                            else
                            {
                                bmp?.Dispose();
                                failed = true;
                            }
                        }
                        else
                        {
                            bmp?.Dispose();
                            isXor = true;
                        }
                    }
                }
            }
            catch
            {
                produced?.Dispose();
                produced = null;
                failed = true;
            }
            finally
            {
                SKBitmap? discardAfterLock = null;
                lock (_gate)
                {
                    SizeMultiplier = mult;
                    Hotspot = hotspot;
                    EffectiveSize = effSize;
                    IsXor = isXor;
                    Failed = failed;

                    if (produced != null)
                    {
                        if (_abandoned == 0)
                        {
                            Bitmap = produced;
                        }
                        else
                        {
                            discardAfterLock = produced;
                        }
                    }

                    Volatile.Write(ref _done, 1);
                    Monitor.PulseAll(_gate);
                }

                discardAfterLock?.Dispose();
            }
        }

        internal bool TryClaim(
            IntPtr expectedHandle,
            float expectedSizeMultiplier,
            out SKBitmap? bitmap,
            out Point hotspot,
            out Size effectiveSize,
            out bool knownXor)
        {
            bitmap = null;
            hotspot = Point.Empty;
            effectiveSize = Size.Empty;
            knownXor = false;

            if (Handle != expectedHandle)
            {
                Interlocked.Increment(ref _cursorPrefetchHandleChanged);
                return false;
            }

            if (Volatile.Read(ref _done) == 0)
            {
                if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
                {
                    RunWorkerCore();
                }
                else
                {
                    Interlocked.Increment(ref _cursorPrefetchJoinWaits);
                    const int MaxWaitMs = 15;
                    long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + MaxWaitMs * System.Diagnostics.Stopwatch.Frequency / 1000;
                    bool timedOut = false;
                    lock (_gate)
                    {
                        while (Volatile.Read(ref _done) == 0)
                        {
                            long remTicks = deadline - System.Diagnostics.Stopwatch.GetTimestamp();
                            if (remTicks <= 0)
                            {
                                timedOut = true;
                                break;
                            }
                            int remMs = (int)Math.Max(1, (remTicks * 1000 + System.Diagnostics.Stopwatch.Frequency - 1) / System.Diagnostics.Stopwatch.Frequency);
                            Monitor.Wait(_gate, remMs);
                        }
                    }

                    if (timedOut)
                    {
                        Abandon();
                        Interlocked.Increment(ref _cursorPrefetchFailed);
                        return false;
                    }
                }
            }

            if (SizeMultiplier != expectedSizeMultiplier)
            {
                Interlocked.Increment(ref _cursorPrefetchSizeMultChanged);
                return false;
            }

            if (Failed)
            {
                Interlocked.Increment(ref _cursorPrefetchFailed);
                return false;
            }

            if (IsXor)
            {
                Interlocked.Increment(ref _cursorPrefetchXor);
                hotspot = Hotspot;
                effectiveSize = EffectiveSize;
                knownXor = true;
                return false;
            }

            lock (_gate)
            {
                if (Bitmap == null)
                {
                    return false;
                }

                bitmap = Bitmap;
                Bitmap = null;
                hotspot = Hotspot;
                effectiveSize = EffectiveSize;
            }

            Interlocked.Increment(ref _cursorPrefetchHits);
            return true;
        }

        internal void Abandon()
        {
            SKBitmap? toDispose;
            lock (_gate)
            {
                Volatile.Write(ref _abandoned, 1);
                toDispose = Bitmap;
                Bitmap = null;
            }

            toDispose?.Dispose();
        }
    }

    private static int _cursorPrefetchStarted;
    private static int _cursorPrefetchHits;
    private static int _cursorPrefetchHandleChanged;
    private static int _cursorPrefetchSizeMultChanged;
    private static int _cursorPrefetchXor;
    private static int _cursorPrefetchJoinWaits;
    private static int _cursorPrefetchFailed;
    private static int _cursorPrefetchCacheWarmSkips;

    private static long _directRingCaptureSeq;
    private static long _pendingStockCursorWarmupCaptureId;

    internal static long NextDirectRingCaptureId() => Interlocked.Increment(ref _directRingCaptureSeq);

    internal static unsafe DirectRingCursorPrefetch? BeginDirectRingCursorPrefetch()
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _shutdown) != 0)
        {
            return null;
        }

        if (Volatile.Read(ref _stockCursorCacheReady) != 0)
        {
            Interlocked.Increment(ref _cursorPrefetchCacheWarmSkips);
            return null;
        }

        CursorInfo ci = default;
        ci.cbSize = sizeof(CursorInfo);
        if (NativeMethods.GetCursorInfoRaw(&ci) == 0 ||
            ci.flags != NativeConstants.CURSOR_SHOWING ||
            ci.hCursor == IntPtr.Zero)
        {
            return null;
        }

        DirectRingCursorPrefetch prefetch = new(ci.hCursor);
        bool queued = false;
        try
        {
            queued = ThreadPool.UnsafeQueueUserWorkItem(static s => s.RunWorker(), prefetch, preferLocal: false);
        }
        catch
        {
            queued = false;
        }

        if (!queued)
        {
            return null;
        }

        Interlocked.Increment(ref _cursorPrefetchStarted);
        return prefetch;
    }

    // 1-slot cached non-XOR cursor template for static Windows stock system cursors (invalidated on UserPreferenceChanged,
    // DisplaySettingsChanged, PowerModeChanged, and shutdown; kept across idle trims since it is only ~4 KB). Animated
    // (.ani, Wait, AppStarting) and custom app HCURSOR handles bypass the cache so animated frames and recycled app handles
    // are never stale.
    private static readonly object CursorCacheLock = new();
    private static IntPtr _cachedCursorHandle;
    private static Size _cachedCursorSize;
    private static Point _cachedCursorHotspot;
    private static float _cachedCursorSizeMultiplier;
    private static bool _cachedCursorHasHotspot;
    private static SKBitmap? _cachedNonXorCursorTemplate;
    private static CachedDirectRingCursor? _cachedDirectRingCursor;
    private static bool _cachedCursorIsXor;
    private static IntPtr[]? _cacheableStaticStockCursors;
    private static bool _cursorPreferenceHooked;
    private static bool _cursorEventsHookAttempted;
    private static int _stockCursorCacheReady;
    private static long _cursorCacheEpoch;

    public static event Action? CaptureStarted;
    public static event Action? CaptureEnded;

    public static bool HasUserCaptureActivity => Volatile.Read(ref _userCaptureActivityCount) > 0;
    internal static int UserCaptureActivityCount => Volatile.Read(ref _userCaptureActivityCount);
    public static bool IsCaptureInFlight => Volatile.Read(ref _inFlightCaptureCount) > 0;

    /// <summary>
    /// Logs one timing line per region capture (from the hotkey to the overlay's first frame, by phase), so real use
    /// shows the costs a benchmark on a hidden desktop cannot see. Keeps a sink a benchmark or test already set.
    /// </summary>
    public static void EnableTimingLog() => RegionCaptureDiagnostics.SetSinkIfUnset(static diagnostics =>
        ThreadPool.UnsafeQueueUserWorkItem(static d => DebugHelper.WriteLine(d.FormatTimingLine()), diagnostics, preferLocal: false));

    /// <summary>A capture hotkey was pressed: the next capture's timing line counts from here.</summary>
    public static void NoteHotkey() => RegionCaptureDiagnostics.NoteHotkey(wantMark: true);

    public static void NoteHotkey(bool wantMark) => RegionCaptureDiagnostics.NoteHotkey(wantMark);
    internal static int GeometryRetryCount => Volatile.Read(ref _geometryRetryCount);
    internal static int ReusedWindowCount => Volatile.Read(ref _reusedWindowCount);
    internal static int CursorPrefetchStarted => Volatile.Read(ref _cursorPrefetchStarted);
    internal static int CursorPrefetchHits => Volatile.Read(ref _cursorPrefetchHits);
    internal static int CursorPrefetchHandleChanged => Volatile.Read(ref _cursorPrefetchHandleChanged);
    internal static int CursorPrefetchSizeMultChanged => Volatile.Read(ref _cursorPrefetchSizeMultChanged);
    internal static int CursorPrefetchXor => Volatile.Read(ref _cursorPrefetchXor);
    internal static int CursorPrefetchJoinWaits => Volatile.Read(ref _cursorPrefetchJoinWaits);
    internal static int CursorPrefetchFailed => Volatile.Read(ref _cursorPrefetchFailed);
    internal static int CursorPrefetchCacheWarmSkips => Volatile.Read(ref _cursorPrefetchCacheWarmSkips);

    public static bool IsParkedOrMaintenanceWindow(Avalonia.Controls.Window window) =>
        window is RegionCaptureWindow rcw && (rcw.IsParkedForReuse || rcw.IsInternalMaintenanceShow);

    /// <summary>
    /// Signals that post-capture WorkerTask disk/clipboard work has finished so any parked overlay window's
    /// deferred ANGLE/DXGI teardown can drain immediately on the UI background queue without contending with clipboard Commit.
    /// </summary>
    public static void NotifyPostCaptureSettled()
    {
        if (Volatile.Read(ref _shutdown) != 0) return;
        RegionCaptureWindow? parked = Volatile.Read(ref _parkedWindow);
        if (parked is { HasDeferredParkCleanup: true })
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (parked.IsParkedForReuse && parked.HasDeferredParkCleanup)
                {
                    parked.CompleteDeferredParkCleanup();
                }
            }, DispatcherPriority.Background);
        }

        if (OperatingSystem.IsWindows())
        {
            DxgiDesktopCapturer.EnsureSystemEventsHookedAsync();
        }
        CursorData.FlushDeferredUserPreferenceHook();
        if (Interlocked.Exchange(ref _pendingStockCursorWarmupCaptureId, 0) != 0)
        {
            QueueWarmUpStockCursorCache();
        }
    }

    internal static void FlushDeferredCursorWarmupOnCancel()
    {
        if (Volatile.Read(ref _shutdown) != 0) return;
        CursorData.FlushDeferredUserPreferenceHook();
        if (Interlocked.Exchange(ref _pendingStockCursorWarmupCaptureId, 0) != 0)
        {
            QueueWarmUpStockCursorCache();
        }
    }

    private static void BeginInFlightCapture()
    {
        if (Interlocked.Increment(ref _inFlightCaptureCount) == 1)
        {
            try
            {
                CaptureStarted?.Invoke();
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "CaptureStarted subscriber failed.");
            }
        }
    }

    private static void EndInFlightCapture()
    {
        if (Interlocked.Decrement(ref _inFlightCaptureCount) == 0)
        {
            try
            {
                CaptureEnded?.Invoke();
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "CaptureEnded subscriber failed.");
            }
        }
    }

    internal static void NotifyUserCaptureStarted() => Interlocked.Increment(ref _userCaptureActivityCount);

    internal static void ResetTestCounters()
    {
        Volatile.Write(ref _userCaptureActivityCount, 0);
        Volatile.Write(ref _geometryRetryCount, 0);
        Volatile.Write(ref _reusedWindowCount, 0);
        Volatile.Write(ref _cursorPrefetchStarted, 0);
        Volatile.Write(ref _cursorPrefetchHits, 0);
        Volatile.Write(ref _cursorPrefetchHandleChanged, 0);
        Volatile.Write(ref _cursorPrefetchSizeMultChanged, 0);
        Volatile.Write(ref _cursorPrefetchXor, 0);
        Volatile.Write(ref _cursorPrefetchJoinWaits, 0);
        Volatile.Write(ref _cursorPrefetchFailed, 0);
        Volatile.Write(ref _cursorPrefetchCacheWarmSkips, 0);
    }

    /// <summary>Bounds of the last captured region, or of all regions when several were captured.</summary>
    public static Rectangle LastRegionRectangle { get; private set; }

    /// <summary>Screen rectangles of the last captured regions. Holds more than one item after a multi region capture.</summary>
    public static IReadOnlyList<Rectangle> LastRegionRectangles { get; private set; } = [];

    internal static void SetLastRegion(Rectangle bounds, IReadOnlyList<Rectangle> regions)
    {
        LastRegionRectangle = bounds;
        LastRegionRectangles = regions;
    }

    public static int ActiveWindowCount
    {
        get
        {
            lock (ActiveLock)
            {
                return ActiveWindows.Count;
            }
        }
    }

    internal static bool TryRegisterWindow(RegionCaptureWindow window)
    {
        bool shouldStartEscapeHook;
        lock (ActiveLock)
        {
            if (Volatile.Read(ref _shutdown) != 0)
            {
                return false;
            }

            ClosingWindows.Remove(window);
            ActiveWindows.Add(window);
            shouldStartEscapeHook = true;
            Volatile.Write(ref _escapeHookArmed, !window.IsDisposedOrClosingForEscapeHook);
        }

        if (shouldStartEscapeHook)
        {
            EnsureEscapeHookStarted();
        }

        return true;
    }

    internal static void NotifyWindowClosing(RegionCaptureWindow window, bool triggeredByEscape)
    {
        bool allClosing;
        lock (ActiveLock)
        {
            ClosingWindows.Add(window);
            allClosing = true;
            foreach (RegionCaptureWindow candidate in ActiveWindows)
            {
                if (!ClosingWindows.Contains(candidate))
                {
                    allClosing = false;
                    break;
                }
            }
        }

        if (allClosing)
        {
            Volatile.Write(ref _escapeHookArmed, false);
            StopEscapeHook(lingerForEscapeRelease: triggeredByEscape && Volatile.Read(ref _shutdown) == 0);
        }
    }

    internal static void UnregisterWindow(RegionCaptureWindow window)
    {
        bool shouldStopEscapeHook;
        lock (ActiveLock)
        {
            ActiveWindows.Remove(window);
            ClosingWindows.Remove(window);
            shouldStopEscapeHook = ActiveWindows.Count == 0;
        }

        if (shouldStopEscapeHook)
        {
            // Keep any Escape-triggered lingering hook alive until key-up or timeout, unless shutting down.
            StopEscapeHook(lingerForEscapeRelease: false, disposeLingering: Volatile.Read(ref _shutdown) != 0);
        }
    }

    internal static void UpdateWindowEscapeState(RegionCaptureWindow window, IntPtr handle, bool isArmed)
    {
        lock (ActiveLock)
        {
            if (!ActiveWindows.Contains(window) || ClosingWindows.Contains(window))
            {
                return;
            }
        }

        Volatile.Write(ref _escapeWindowHandle, handle);
        Volatile.Write(ref _escapeHookArmed, isArmed);

        lock (EscapeHookLock)
        {
            _escapeHook?.UpdateState(handle, isArmed);
        }
    }

    private static void EnsureEscapeHookStarted()
    {
        if (SimHarnessGuard.IsActive)
        {
            SimHarnessGuard.RecordEscapeHookBlocked();
            return;
        }

        if (!OperatingSystem.IsWindows() ||
            Avalonia.Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
        {
            return;
        }

        WindowsRegionEscapeHook? existingLingering;
        lock (EscapeHookLock)
        {
            if (_escapeHook != null || Volatile.Read(ref _shutdown) != 0)
            {
                return;
            }

            existingLingering = _lingeringEscapeHook;
            _lingeringEscapeHook = null;
        }

        existingLingering?.Dispose();

        bool hasOpenWindow;
        lock (ActiveLock)
        {
            hasOpenWindow = ActiveWindows.Count > ClosingWindows.Count;
        }

        if (!hasOpenWindow || Volatile.Read(ref _shutdown) != 0)
        {
            return;
        }

        WindowsRegionEscapeHook created = WindowsRegionEscapeHook.Start(
            OnOsEscapePressed,
            Volatile.Read(ref _escapeWindowHandle),
            Volatile.Read(ref _escapeHookArmed));

        bool discard = false;
        lock (EscapeHookLock)
        {
            if (_escapeHook == null && Volatile.Read(ref _shutdown) == 0)
            {
                lock (ActiveLock)
                {
                    if (ActiveWindows.Count > ClosingWindows.Count)
                    {
                        created.UpdateState(Volatile.Read(ref _escapeWindowHandle), Volatile.Read(ref _escapeHookArmed));
                        _escapeHook = created;
                    }
                    else
                    {
                        discard = true;
                    }
                }
            }
            else
            {
                discard = true;
            }
        }

        if (discard)
        {
            created.Dispose();
        }
    }

    private static void StopEscapeHook(bool lingerForEscapeRelease, bool disposeLingering = true)
    {
        WindowsRegionEscapeHook? hookToStop;
        WindowsRegionEscapeHook? oldLingering = null;

        lock (EscapeHookLock)
        {
            hookToStop = _escapeHook;
            _escapeHook = null;

            if (lingerForEscapeRelease && hookToStop != null)
            {
                oldLingering = _lingeringEscapeHook;
                _lingeringEscapeHook = hookToStop;
            }
            else if (disposeLingering)
            {
                oldLingering = _lingeringEscapeHook;
                _lingeringEscapeHook = null;
            }
        }

        Volatile.Write(ref _escapeWindowHandle, 0);
        Volatile.Write(ref _escapeHookArmed, false);

        bool synchronous = Volatile.Read(ref _shutdown) != 0;

        if (hookToStop != null && !lingerForEscapeRelease)
        {
            hookToStop.UpdateState(0, false);
        }

        if (synchronous)
        {
            oldLingering?.Dispose();
            if (hookToStop != null)
            {
                if (lingerForEscapeRelease)
                {
                    hookToStop.BeginLingerStop(triggeredByEscape: true);
                }
                else
                {
                    hookToStop.Dispose();
                }
            }
            return;
        }

        if (oldLingering != null || hookToStop != null)
        {
            // Keep thread.Join off the UI thread so closing or parking an overlay never stalls capture completion.
            _ = Task.Run(() =>
            {
                try { oldLingering?.Dispose(); } catch { }
                if (hookToStop != null)
                {
                    try
                    {
                        if (lingerForEscapeRelease)
                        {
                            hookToStop.BeginLingerStop(triggeredByEscape: true);
                        }
                        else
                        {
                            hookToStop.Dispose();
                        }
                    }
                    catch { }
                }
            });
        }
    }

    private static void OnOsEscapePressed()
    {
        Dispatcher.UIThread.Post(CancelActiveCaptureFromOsEscapeHook, DispatcherPriority.Send);
    }

    private static void CancelActiveCaptureFromOsEscapeHook()
    {
        RegionCaptureWindow[] windows;
        lock (ActiveLock)
        {
            if (ActiveWindows.Count == 0)
            {
                return;
            }

            windows = new RegionCaptureWindow[ActiveWindows.Count];
            ActiveWindows.CopyTo(windows);
        }

        foreach (RegionCaptureWindow window in windows)
        {
            window.HandleOsEscapeCancellation();
        }
    }

    /// <summary>
    /// Stops new capture registrations and retires all active overlays before Avalonia or DXGI shuts down.
    /// </summary>
    public static void Shutdown()
    {
        RegionCaptureWindow[] windows;
        lock (ActiveLock)
        {
            Volatile.Write(ref _shutdown, 1);
            windows = new RegionCaptureWindow[ActiveWindows.Count];
            ActiveWindows.CopyTo(windows);
        }

        UnhookDisplayAndCursorEvents();
        ClearCachedCursorTemplate();
        Volatile.Write(ref _pendingStockCursorWarmupCaptureId, 0);

        if (windows.Length == 0 && _parkedWindow == null && _inFlightMaintenanceWindow == null)
        {
            StopEscapeHook(lingerForEscapeRelease: false);
            return;
        }

        void RetireAllOnUiThread()
        {
            RegionCaptureWindow? maint = _inFlightMaintenanceWindow;
            _inFlightMaintenanceWindow = null;
            if (maint != null && !maint.IsDisposed)
            {
                try
                {
                    maint.AllowReuse = false;
                    maint.ForceCloseForShutdown();
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "Region capture maintenance window shutdown failed.");
                }
            }

            RegionCaptureWindow? parked = _parkedWindow;
            _parkedWindow = null;
            if (parked != null && !parked.IsDisposed)
            {
                try
                {
                    parked.AllowReuse = false;
                    parked.ForceCloseForShutdown();
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "Region capture parked window shutdown failed.");
                }
            }

            foreach (RegionCaptureWindow window in windows)
            {
                try
                {
                    window.AllowReuse = false;
                    window.ForceCloseForShutdown();
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "Region capture shutdown retirement failed.");
                }
            }
        }

        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                RetireAllOnUiThread();
            }
            else
            {
                Dispatcher.UIThread.Invoke(RetireAllOnUiThread);
            }
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Region capture shutdown dispatch failed; forcing owner cleanup.");
            foreach (RegionCaptureWindow window in windows)
            {
                try { window.ForceRetireGpuResourcesOffThread(); } catch { }
            }
        }
        finally
        {
            ClearCachedCursorTemplate();
            StopEscapeHook(lingerForEscapeRelease: false, disposeLingering: true);
        }
    }

    internal static void ResetShutdownForTesting()
    {
        lock (ActiveLock)
        {
            Volatile.Write(ref _shutdown, 0);
        }
    }

    public static async Task<AvaloniaRegionCaptureResult?> CaptureDesktopAsync(Screenshot screenshot,
        Rectangle bounds, RegionCaptureOptions options, ImageEditorOptions editorOptions,
        bool enableAnnotations, bool allowMultipleRegions, bool showCursor)
    {
        NotifyUserCaptureStarted();

        if (Volatile.Read(ref _shutdown) != 0)
        {
            return null;
        }

        bool inFlightStarted = false;
        try
        {
            BeginInFlightCapture();
            inFlightStarted = true;
            RegionCaptureSessionDiagnostics? diagnostics = RegionCaptureDiagnostics.StartIfEnabled();
            diagnostics?.RecordAcquisitionStart();

            screenshot.CaptureCursor = false;
            // Capture the exact bounds used for all subsequent image-local coordinates.
            screenshot.RemoveOutsideScreenArea = false;

            // Overlap hidden parked-window wake/resize on the UI thread with DXGI acquisition on the worker thread.
            if (OperatingSystem.IsWindows() && _parkedWindow != null)
            {
                Dispatcher.UIThread.Post(() => PrepareParkedWindowForIncomingCapture(bounds), DispatcherPriority.Send);
            }

            // Perform DXGI/GDI acquisition and producer D3D11_QUERY_EVENT polling off the UI/render thread.
            AvaloniaRegionCaptureRequest? request = await Task.Run(() =>
                AcquireDesktopRequest(screenshot, bounds, options, editorOptions,
                    enableAnnotations, allowMultipleRegions, showCursor, diagnostics)).ConfigureAwait(false);

            if (request == null)
            {
                return null;
            }

            if (Volatile.Read(ref _shutdown) != 0)
            {
                request.DisposeOwnedResources();
                return null;
            }

            return await CaptureAsync(request).ConfigureAwait(false);
        }
        finally
        {
            if (inFlightStarted) EndInFlightCapture();
        }
    }

    private static AvaloniaRegionCaptureRequest? AcquireDesktopRequest(Screenshot screenshot,
        Rectangle bounds, RegionCaptureOptions options, ImageEditorOptions editorOptions,
        bool enableAnnotations, bool allowMultipleRegions, bool showCursor,
        RegionCaptureSessionDiagnostics? diagnostics)
    {
        if (Volatile.Read(ref _shutdown) != 0)
        {
            return null;
        }

        long acquireStart = System.Diagnostics.Stopwatch.GetTimestamp();
        DxgiGpuDesktopSnapshot? gpuSnapshot = null;
        string dxgiRefusal = "HDR color correction is on";
        string dxgiDetail = "";
        if (!screenshot.HDRScreenshotColorCorrection && OperatingSystem.IsWindows())
        {
            gpuSnapshot = DxgiDesktopCapturer.TryCaptureGpuSnapshot(bounds, out bool cancelRequest);
            dxgiRefusal = DxgiDesktopCapturer.LastRefusal;
            dxgiDetail = DxgiDesktopCapturer.LastReadDetail;
            if (cancelRequest)
            {
                return null;
            }
        }

        double dxgiMs = System.Diagnostics.Stopwatch.GetElapsedTime(acquireStart).TotalMilliseconds;
        // Where a slow screen read went (waiting for the keeper, links or devices made again, a first picture), if anywhere.
        string readDetail = string.IsNullOrEmpty(dxgiDetail) ? "" : $" ({dxgiDetail})";
        if (gpuSnapshot != null)
        {
            diagnostics?.RecordAcquisitionEnd("DXGI-GPU-DualTexture");
            DebugHelper.WriteLine($"Region capture screen read: DXGI, {dxgiMs:0.0} ms{readDetail}.");
            SKBitmap? cursor = null;
            Point position = Point.Empty;

            try
            {
                if (showCursor)
                {
                    if (!TryCaptureCursorForGpuSnapshot(gpuSnapshot, bounds, out cursor, out position))
                    {
                        // Frozen snapshot readback failed (e.g. device lost): cancel cleanly without live recapture.
                        gpuSnapshot.Dispose();
                        return null;
                    }
                }

                return new AvaloniaRegionCaptureRequest
                {
                    GpuSnapshot = gpuSnapshot,
                    Diagnostics = diagnostics,
                    ScreenshotIsOpaque = true,
                    ScreenBounds = bounds,
                    RegionCaptureOptions = options,
                    ImageEditorOptions = editorOptions,
                    EnableAnnotations = enableAnnotations,
                    AllowMultipleRegions = allowMultipleRegions,
                    CursorBitmap = cursor,
                    CursorPosition = position
                };
            }
            catch
            {
                cursor?.Dispose();
                gpuSnapshot.Dispose();
                throw;
            }
        }

        // On DXGI acquisition failure choose the stock GDI path once without a redundant second DXGI attempt.
        long gdiStart = System.Diagnostics.Stopwatch.GetTimestamp();
        SKBitmap? pixels = screenshot.CaptureRectangleNoDxgi(bounds);
        diagnostics?.RecordAcquisitionEnd(screenshot.HDRScreenshotColorCorrection ? "GDI-HDR" : "GDI-CPU");
        // One line per fallback, so real use shows how often and why the slow path runs.
        DebugHelper.WriteLine($"Region capture screen read: GDI, {System.Diagnostics.Stopwatch.GetElapsedTime(gdiStart).TotalMilliseconds:0.0} ms " +
            $"after DXGI gave nothing in {dxgiMs:0.0} ms ({(string.IsNullOrEmpty(dxgiRefusal) ? "no reason recorded" : dxgiRefusal)})" +
            $"{(string.IsNullOrEmpty(dxgiDetail) ? "" : "; " + dxgiDetail)}.");
        if (pixels == null) return null;

        SKBitmap? gdiCursor = null;
        Point gdiCursorPosition = Point.Empty;
        try
        {
            if (showCursor)
            {
                try
                {
                    CursorData data = new();
                    if (data.IsVisible)
                    {
                        gdiCursorPosition = new Point(data.DrawPosition.X - bounds.X, data.DrawPosition.Y - bounds.Y);
                        gdiCursor = data.ToBitmap(pixels, bounds.Location);
                    }
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "Cursor capture failed.");
                }
            }

            return new AvaloniaRegionCaptureRequest
            {
                Screenshot = pixels,
                Diagnostics = diagnostics,
                ScreenshotIsOpaque = true,
                ScreenBounds = bounds,
                RegionCaptureOptions = options,
                ImageEditorOptions = editorOptions,
                EnableAnnotations = enableAnnotations,
                AllowMultipleRegions = allowMultipleRegions,
                CursorBitmap = gdiCursor,
                CursorPosition = gdiCursorPosition
            };
        }
        catch
        {
            gdiCursor?.Dispose();
            pixels.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Converts the live cursor shape against the frozen snapshot's independent readback texture.
    /// Returns false only if the frozen snapshot readback itself failed (caller must cancel without live recapture);
    /// cursor-icon failures return true with <paramref name="cursor"/> set to null so capture continues without a cursor.
    /// </summary>
    private static void ClearCachedCursorTemplate()
    {
        SKBitmap? toDispose;
        lock (CursorCacheLock)
        {
            _cursorCacheEpoch++;
            toDispose = _cachedNonXorCursorTemplate;
            _cachedNonXorCursorTemplate = null;
            _cachedDirectRingCursor = null;
            _cachedCursorHandle = IntPtr.Zero;
            _cachedCursorSize = Size.Empty;
            _cachedCursorHotspot = Point.Empty;
            _cachedCursorSizeMultiplier = 0f;
            _cachedCursorHasHotspot = false;
            _cachedCursorIsXor = false;
            _cacheableStaticStockCursors = null;
            Volatile.Write(ref _stockCursorCacheReady, 0);
        }
        toDispose?.Dispose();
    }

    private static readonly (int Id, string RegValueName)[] CandidateStaticStockCursorDefs =
    [
        (32512, "Arrow"),
        (32513, "IBeam"),
        (32515, "Crosshair"),
        (32516, "UpArrow"),
        (32642, "SizeNWSE"),
        (32643, "SizeNESW"),
        (32644, "SizeWE"),
        (32645, "SizeNS"),
        (32646, "SizeAll"),
        (32648, "No"),
        (32649, "Hand"),
        (32651, "Help"),
        (32671, "Pin"),
        (32672, "Person")
    ];

    private static bool IsAnimatedCursorPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        string expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
        if (expanded.EndsWith(".ani", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            if (System.IO.File.Exists(expanded))
            {
                using var fs = new System.IO.FileStream(expanded, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
                Span<byte> magic = stackalloc byte[4];
                if (fs.Read(magic) == 4 && magic[0] == (byte)'R' && magic[1] == (byte)'I' && magic[2] == (byte)'F' && magic[3] == (byte)'F')
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore unreadable cursor path; fall back to extension check.
        }
        return false;
    }

    private static IntPtr[] BuildCacheableStaticStockCursors()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        IntPtr[] buffer = new IntPtr[CandidateStaticStockCursorDefs.Length];
        int count = 0;
        Microsoft.Win32.RegistryKey? cursorsKey = null;
        try
        {
            cursorsKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors", writable: false);
            foreach (var (id, regName) in CandidateStaticStockCursorDefs)
            {
                string? configuredPath = cursorsKey?.GetValue(regName) as string;
                if (IsAnimatedCursorPath(configuredPath)) continue;
                IntPtr stockHandle = NativeMethods.LoadCursor(IntPtr.Zero, id);
                if (stockHandle == IntPtr.Zero) continue;

                bool duplicate = false;
                for (int i = 0; i < count; i++)
                {
                    if (buffer[i] == stockHandle)
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (!duplicate)
                {
                    buffer[count++] = stockHandle;
                }
            }
        }
        catch
        {
            return [];
        }
        finally
        {
            cursorsKey?.Dispose();
        }

        if (count != buffer.Length)
        {
            Array.Resize(ref buffer, count);
        }

        return buffer;
    }

    private static void EnsureStockCursorListBuilt()
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _shutdown) != 0) return;
        long epoch;
        lock (CursorCacheLock)
        {
            if (_cacheableStaticStockCursors != null)
            {
                if (_cursorPreferenceHooked && Volatile.Read(ref _shutdown) == 0)
                {
                    Volatile.Write(ref _stockCursorCacheReady, 1);
                }
                return;
            }
            epoch = _cursorCacheEpoch;
        }
        IntPtr[] built = BuildCacheableStaticStockCursors();
        lock (CursorCacheLock)
        {
            if (Volatile.Read(ref _shutdown) != 0 || _cursorCacheEpoch != epoch) return;
            _cacheableStaticStockCursors ??= built;
            if (_cursorPreferenceHooked)
            {
                Volatile.Write(ref _stockCursorCacheReady, 1);
            }
        }
    }

    public static void WarmUpStockCursorCacheSync()
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _shutdown) != 0) return;
        CursorData.FlushDeferredUserPreferenceHook();
        if (Volatile.Read(ref _stockCursorCacheReady) != 0) return;
        try
        {
            if (!EnsureDisplayAndCursorEventsHooked()) return;
            Volatile.Write(ref _pendingStockCursorWarmupCaptureId, 0);
            EnsureStockCursorListBuilt();
            long epoch;
            // Populate the 1-slot template for the current static stock cursor off the capture critical path.
            CursorData cd = new();
            CursorData.FlushDeferredUserPreferenceHook();
            if (!cd.IsVisible || cd.Handle == IntPtr.Zero) return;
            Size effSize = ResolveCursorSize(cd);
            if (effSize.Width <= 0 || effSize.Height <= 0) return;
            bool cacheable;
            lock (CursorCacheLock)
            {
                epoch = _cursorCacheEpoch;
                cacheable = Volatile.Read(ref _shutdown) == 0 && _cursorPreferenceHooked &&
                    IsCacheableStaticStockCursorLocked(cd.Handle);
                if (cacheable && cd.Handle == _cachedCursorHandle && _cachedCursorHasHotspot &&
                    _cachedCursorSize == effSize && _cachedCursorSizeMultiplier == cd.SizeMultiplier)
                {
                    return;
                }
            }
            if (!cacheable) return;
            if (WindowsImageInterop.TryFromIconWithoutBackground(cd.Handle, effSize, out SKBitmap? bmp) && bmp != null)
            {
                if (bmp.ColorType == SKColorType.Bgra8888 && bmp.AlphaType == SKAlphaType.Premul && bmp.GetPixels() != IntPtr.Zero)
                {
                    CachedDirectRingCursor? rawBytes = ExtractDirectRingCursorBytes(bmp);
                    SKBitmap? toDispose = null;
                    lock (CursorCacheLock)
                    {
                        if (Volatile.Read(ref _shutdown) == 0 && _cursorPreferenceHooked && _cursorCacheEpoch == epoch)
                        {
                            toDispose = _cachedNonXorCursorTemplate;
                            _cachedNonXorCursorTemplate = bmp;
                            _cachedDirectRingCursor = rawBytes;
                            _cachedCursorHandle = cd.Handle;
                            _cachedCursorSize = effSize;
                            _cachedCursorHotspot = cd.Hotspot;
                            _cachedCursorSizeMultiplier = cd.SizeMultiplier;
                            _cachedCursorHasHotspot = true;
                            _cachedCursorIsXor = false;
                        }
                        else
                        {
                            toDispose = bmp;
                        }
                    }
                    toDispose?.Dispose();
                }
                else
                {
                    bmp.Dispose();
                }
            }
        }
        catch
        {
        }
    }

    private static int _stockCursorWarmupQueued;

    private static void QueueWarmUpStockCursorCache()
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _shutdown) != 0) return;
        if (Volatile.Read(ref _stockCursorCacheReady) != 0) return;
        if (Interlocked.CompareExchange(ref _stockCursorWarmupQueued, 1, 0) != 0) return;
        bool queued = false;
        try
        {
            queued = ThreadPool.UnsafeQueueUserWorkItem(static _ =>
            {
                try { WarmUpStockCursorCacheSync(); }
                finally { Volatile.Write(ref _stockCursorWarmupQueued, 0); }
            }, (object?)null, preferLocal: false);
        }
        catch
        {
            queued = false;
        }
        if (!queued)
        {
            Volatile.Write(ref _stockCursorWarmupQueued, 0);
        }
    }

    private static bool IsCacheableStaticStockCursorLocked(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        IntPtr[]? allowed = _cacheableStaticStockCursors;
        if (allowed == null) return false;
        for (int i = 0; i < allowed.Length; i++)
        {
            if (allowed[i] == handle) return true;
        }
        return false;
    }

    private static void OnCursorPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        Interlocked.Increment(ref _displayOrDpiInvalidationEpoch);
        ClearCachedCursorTemplate();
    }

    private static void OnDisplaySettingsChangedForCache(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _displayOrDpiInvalidationEpoch);
        ClearCachedCursorTemplate();
    }

    private static void OnPowerModeChangedForCache(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            Interlocked.Increment(ref _displayOrDpiInvalidationEpoch);
            ClearCachedCursorTemplate();
        }
    }

    private static bool EnsureDisplayAndCursorEventsHooked()
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _shutdown) != 0)
        {
            return false;
        }

        lock (CursorCacheLock)
        {
            if (!_cursorPreferenceHooked && !_cursorEventsHookAttempted && Volatile.Read(ref _shutdown) == 0)
            {
                _cursorEventsHookAttempted = true;
                try
                {
                    Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnCursorPreferenceChanged;
                    Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChangedForCache;
                    Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChangedForCache;
                    _cursorPreferenceHooked = true;
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "SystemEvents display/cursor subscription failed.");
                }
            }
            return _cursorPreferenceHooked;
        }
    }

    private static void UnhookDisplayAndCursorEvents()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (CursorCacheLock)
        {
            if (_cursorPreferenceHooked)
            {
                try
                {
                    Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnCursorPreferenceChanged;
                    Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChangedForCache;
                    Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChangedForCache;
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "SystemEvents display/cursor unsubscribe failed.");
                }
                _cursorPreferenceHooked = false;
                _cursorEventsHookAttempted = false;
            }
        }
    }

    internal static unsafe bool TryCaptureCursorForGpuSnapshot(
        DxgiGpuDesktopSnapshot snapshot,
        Rectangle bounds,
        out SKBitmap? cursor,
        out Point position)
    {
        cursor = null;
        position = Point.Empty;
        if (snapshot.IsDisposed) return false;

        CursorData data;
        Size cursorSize;
        try
        {
            data = new CursorData();
            if (!data.IsVisible || data.Handle == IntPtr.Zero) return true;
            position = new Point(data.DrawPosition.X - bounds.X, data.DrawPosition.Y - bounds.Y);
            cursorSize = ResolveCursorSize(data);
            if (cursorSize.Width <= 0 || cursorSize.Height <= 0) return true;
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Cursor capture metadata failed.");
            return true;
        }

        bool knownXor = false;
        bool canCacheCursor = EnsureDisplayAndCursorEventsHooked();
        if (canCacheCursor) EnsureStockCursorListBuilt();
        long capturedEpoch;
        lock (CursorCacheLock)
        {
            capturedEpoch = _cursorCacheEpoch;
            canCacheCursor = canCacheCursor && Volatile.Read(ref _shutdown) == 0 && _cursorPreferenceHooked &&
                IsCacheableStaticStockCursorLocked(data.Handle);
            if (canCacheCursor && data.Handle == _cachedCursorHandle && cursorSize == _cachedCursorSize &&
                _cachedCursorSizeMultiplier == data.SizeMultiplier)
            {
                if (!_cachedCursorIsXor && _cachedNonXorCursorTemplate != null)
                {
                    try
                    {
                        SKBitmap copy = _cachedNonXorCursorTemplate.Copy();
                        if (copy != null &&
                            copy.ColorType == SKColorType.Bgra8888 &&
                            copy.AlphaType == SKAlphaType.Premul &&
                            copy.GetPixels() != IntPtr.Zero)
                        {
                            cursor = copy;
                            return true;
                        }
                        copy?.Dispose();
                    }
                    catch
                    {
                        cursor = null;
                    }
                }
                else if (_cachedCursorIsXor)
                {
                    knownXor = true;
                }
            }
        }

        if (!knownXor)
        {
            try
            {
                if (WindowsImageInterop.TryFromIconWithoutBackground(data.Handle, cursorSize, out SKBitmap? fastCursor) && fastCursor != null)
                {
                    if (canCacheCursor)
                    {
                        SKBitmap? templateCopy = null;
                        try { templateCopy = fastCursor.Copy(); } catch { }
                        CachedDirectRingCursor? rawBytes = ExtractDirectRingCursorBytes(fastCursor);
                        SKBitmap? toDispose = null;
                        lock (CursorCacheLock)
                        {
                            if (Volatile.Read(ref _shutdown) == 0 && _cursorPreferenceHooked && _cursorCacheEpoch == capturedEpoch)
                            {
                                toDispose = _cachedNonXorCursorTemplate;
                                _cachedNonXorCursorTemplate = templateCopy;
                                _cachedDirectRingCursor = rawBytes;
                                _cachedCursorHandle = data.Handle;
                                _cachedCursorSize = cursorSize;
                                _cachedCursorHotspot = data.Hotspot;
                                _cachedCursorSizeMultiplier = data.SizeMultiplier;
                                _cachedCursorHasHotspot = true;
                                _cachedCursorIsXor = false;
                            }
                            else
                            {
                                toDispose = templateCopy;
                            }
                        }
                        toDispose?.Dispose();
                    }
                    cursor = fastCursor;
                    return true;
                }

                if (canCacheCursor)
                {
                    SKBitmap? displaced = null;
                    lock (CursorCacheLock)
                    {
                        if (Volatile.Read(ref _shutdown) == 0 && _cursorPreferenceHooked && _cursorCacheEpoch == capturedEpoch)
                        {
                            displaced = _cachedNonXorCursorTemplate;
                            _cachedNonXorCursorTemplate = null;
                            _cachedDirectRingCursor = null;
                            _cachedCursorHandle = data.Handle;
                            _cachedCursorSize = cursorSize;
                            _cachedCursorHotspot = data.Hotspot;
                            _cachedCursorSizeMultiplier = data.SizeMultiplier;
                            _cachedCursorHasHotspot = true;
                            _cachedCursorIsXor = true;
                        }
                    }
                    displaced?.Dispose();
                }
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "Fast non-XOR cursor conversion failed; falling back to snapshot patch.");
            }
        }

        using SKBitmap cursorBackground = new(new SKImageInfo(cursorSize.Width, cursorSize.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        int bgStride = cursorBackground.RowBytes;
        IntPtr bgPixels = cursorBackground.GetPixels();
        if (bgPixels == IntPtr.Zero) return true;

        // Fill out-of-bounds and gap areas with opaque black to match WindowsImageInterop.FromIcon.
        for (int y = 0; y < cursorSize.Height; y++)
        {
            new Span<uint>((byte*)bgPixels + (long)y * bgStride, cursorSize.Width).Fill(0xFF000000u);
        }

        Rectangle cursorBounds = new(position.X, position.Y, cursorSize.Width, cursorSize.Height);
        Rectangle visible = Rectangle.Intersect(cursorBounds, new Rectangle(0, 0, bounds.Width, bounds.Height));
        if (visible.Width > 0 && visible.Height > 0)
        {
            int pixelCount = checked(visible.Width * visible.Height);
            uint[] patch = ArrayPool<uint>.Shared.Rent(pixelCount);
            try
            {
                try
                {
                    snapshot.ReadPixelPatch(visible.X, visible.Y, visible.Width, visible.Height, patch.AsSpan(0, pixelCount));
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "Frozen GPU snapshot readback failed during cursor capture.");
                    return false;
                }

                int dstOffsetX = visible.X - position.X;
                int dstOffsetY = visible.Y - position.Y;
                for (int y = 0; y < visible.Height; y++)
                {
                    Span<uint> dstRow = new((byte*)bgPixels + (long)(dstOffsetY + y) * bgStride, cursorSize.Width);
                    patch.AsSpan(y * visible.Width, visible.Width).CopyTo(dstRow.Slice(dstOffsetX, visible.Width));
                }
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(patch);
            }
        }

        cursorBackground.NotifyPixelsChanged();
        GC.KeepAlive(cursorBackground);

        try
        {
            cursor = WindowsImageInterop.FromIcon(data.Handle, cursorSize, cursorBackground, Point.Empty);
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Cursor icon conversion failed.");
            cursor = null;
        }

        return true;
    }

    internal static unsafe bool TryCaptureCursorForDirectRing(
        Rectangle captureBounds,
        Func<Rectangle, uint[], bool> readPatch,
        out SKBitmap? cursor,
        out CachedDirectRingCursor? cachedCursor,
        out Point position,
        DirectRingCursorPrefetch? prefetch = null,
        long captureId = 0)
    {
        cursor = null;
        cachedCursor = null;
        position = Point.Empty;

        CursorInfo ci = default;
        ci.cbSize = sizeof(CursorInfo);
        if (NativeMethods.GetCursorInfoRaw(&ci) == 0 ||
            ci.flags != NativeConstants.CURSOR_SHOWING ||
            ci.hCursor == IntPtr.Zero)
        {
            return true;
        }

        // Fast hit against the existing 1-slot static Windows stock cursor cache (zero GetIconInfo/DrawIconEx/GDI/Skia).
        // Never run Registry / 14x File.Exists / SystemEvents hook synchronously on a cold capture critical path;
        // defer stock warmup past FileSavedCallback (with capture-ID safety net) and use overlapped prefetch when cold.
        float mult = CursorData.GetCursorSizeMultiplier();
        bool knownXor = false;
        bool cacheReady = Volatile.Read(ref _stockCursorCacheReady) != 0;
        bool canCacheCursor = false;
        long capturedEpoch = 0;
        if (cacheReady)
        {
            lock (CursorCacheLock)
            {
                capturedEpoch = _cursorCacheEpoch;
                canCacheCursor = Volatile.Read(ref _shutdown) == 0 && _cursorPreferenceHooked &&
                    _cacheableStaticStockCursors != null &&
                    IsCacheableStaticStockCursorLocked(ci.hCursor);
                if (canCacheCursor && ci.hCursor == _cachedCursorHandle && _cachedCursorHasHotspot &&
                    _cachedCursorSizeMultiplier == mult && !_cachedCursorSize.IsEmpty)
                {
                    position = new Point(
                        ci.ptScreenPos.X - _cachedCursorHotspot.X - captureBounds.X,
                        ci.ptScreenPos.Y - _cachedCursorHotspot.Y - captureBounds.Y);
                    if (position.X + _cachedCursorSize.Width <= 0 || position.Y + _cachedCursorSize.Height <= 0 ||
                        position.X >= captureBounds.Width || position.Y >= captureBounds.Height)
                    {
                        return true;
                    }

                    if (!_cachedCursorIsXor)
                    {
                        if (_cachedDirectRingCursor != null)
                        {
                            cachedCursor = _cachedDirectRingCursor;
                            return true;
                        }
                        if (_cachedNonXorCursorTemplate != null)
                        {
                            CachedDirectRingCursor? extracted = ExtractDirectRingCursorBytes(_cachedNonXorCursorTemplate);
                            if (extracted != null)
                            {
                                _cachedDirectRingCursor = extracted;
                                cachedCursor = extracted;
                                return true;
                            }
                        }
                    }
                    else
                    {
                        knownXor = true;
                    }
                }
            }
        }
        else
        {
            long effectiveCaptureId = captureId != 0 ? captureId : NextDirectRingCaptureId();
            long prev = Interlocked.CompareExchange(ref _pendingStockCursorWarmupCaptureId, effectiveCaptureId, 0);
            if (prev != 0 && prev != effectiveCaptureId)
            {
                Volatile.Write(ref _pendingStockCursorWarmupCaptureId, 0);
                QueueWarmUpStockCursorCache();
            }
        }

        const int maxCursorExtent = 512;
        Point hotspot = Point.Empty;
        Size effSize = Size.Empty;
        bool hasMetricsFromPrefetch = false;

        if (!cacheReady && prefetch != null)
        {
            if (prefetch.TryClaim(ci.hCursor, mult, out SKBitmap? prefBmp, out Point prefHotspot, out Size prefEffSize, out bool prefKnownXor))
            {
                if (prefBmp != null)
                {
                    position = new Point(
                        ci.ptScreenPos.X - prefHotspot.X - captureBounds.X,
                        ci.ptScreenPos.Y - prefHotspot.Y - captureBounds.Y);
                    int pwCheck = prefBmp.Width > 0 ? prefBmp.Width : maxCursorExtent;
                    int phCheck = prefBmp.Height > 0 ? prefBmp.Height : maxCursorExtent;
                    if (position.X + pwCheck <= 0 || position.Y + phCheck <= 0 ||
                        position.X >= captureBounds.Width || position.Y >= captureBounds.Height)
                    {
                        prefBmp.Dispose();
                        return true;
                    }

                    cursor = prefBmp;
                    return true;
                }
            }
            else if (prefKnownXor)
            {
                hotspot = prefHotspot;
                effSize = prefEffSize;
                knownXor = true;
                hasMetricsFromPrefetch = true;
            }
        }

        if (!hasMetricsFromPrefetch)
        {
            if (!CursorData.TryReadCursorMetrics(ci.hCursor, mult, out hotspot, out _, out effSize))
            {
                hotspot = Point.Empty;
                effSize = Size.Empty;
            }
        }

        position = new Point(
            ci.ptScreenPos.X - hotspot.X - captureBounds.X,
            ci.ptScreenPos.Y - hotspot.Y - captureBounds.Y);
        int estW = effSize.Width > 0 ? effSize.Width : maxCursorExtent;
        int estH = effSize.Height > 0 ? effSize.Height : maxCursorExtent;
        if (position.X + estW <= 0 || position.Y + estH <= 0 ||
            position.X >= captureBounds.Width || position.Y >= captureBounds.Height)
        {
            return true;
        }

        bool canCacheResolved = canCacheCursor;

        SKBitmap? bmp = null;
        if (!knownXor && WindowsImageInterop.TryFromIconWithoutBackground(ci.hCursor, effSize, out bmp) && bmp != null)
        {
            if (canCacheResolved && !effSize.IsEmpty)
            {
                SKBitmap? templateCopy = null;
                try { templateCopy = bmp.Copy(); } catch { }
                CachedDirectRingCursor? rawBytes = ExtractDirectRingCursorBytes(bmp);
                SKBitmap? toDispose = null;
                lock (CursorCacheLock)
                {
                    if (Volatile.Read(ref _shutdown) == 0 && _cursorPreferenceHooked && _cursorCacheEpoch == capturedEpoch)
                    {
                        toDispose = _cachedNonXorCursorTemplate;
                        _cachedNonXorCursorTemplate = templateCopy;
                        _cachedDirectRingCursor = rawBytes;
                        _cachedCursorHandle = ci.hCursor;
                        _cachedCursorSize = effSize;
                        _cachedCursorHotspot = hotspot;
                        _cachedCursorSizeMultiplier = mult;
                        _cachedCursorHasHotspot = true;
                        _cachedCursorIsXor = false;
                    }
                    else
                    {
                        toDispose = templateCopy;
                    }
                }
                toDispose?.Dispose();
            }
        }
        else
        {
            bmp?.Dispose();
            bmp = null;
            if (canCacheResolved && !effSize.IsEmpty)
            {
                SKBitmap? displaced = null;
                lock (CursorCacheLock)
                {
                    if (Volatile.Read(ref _shutdown) == 0 && _cursorPreferenceHooked && _cursorCacheEpoch == capturedEpoch)
                    {
                        displaced = _cachedNonXorCursorTemplate;
                        _cachedNonXorCursorTemplate = null;
                        _cachedDirectRingCursor = null;
                        _cachedCursorHandle = ci.hCursor;
                        _cachedCursorSize = effSize;
                        _cachedCursorHotspot = hotspot;
                        _cachedCursorSizeMultiplier = mult;
                        _cachedCursorHasHotspot = true;
                        _cachedCursorIsXor = true;
                    }
                }
                displaced?.Dispose();
            }

            if (effSize.IsEmpty)
            {
                NativeIconInfo info = default;
                if (NativeMethods.GetIconInfoRaw(ci.hCursor, &info) != 0)
                {
                    try
                    {
                        IntPtr hbm = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
                        if (hbm != IntPtr.Zero && WindowsImageInterop.TryGetBitmapSize(hbm, out Size maskSize))
                        {
                            effSize = new Size(maskSize.Width,
                                info.hbmColor != IntPtr.Zero ? maskSize.Height : maskSize.Height / 2);
                        }
                    }
                    finally
                    {
                        if (info.hbmColor != IntPtr.Zero) NativeMethods.DeleteObjectRaw(info.hbmColor);
                        if (info.hbmMask != IntPtr.Zero) NativeMethods.DeleteObjectRaw(info.hbmMask);
                    }
                }
            }

            if (effSize.Width <= 0 || effSize.Height <= 0) return true;

            int cx0 = Math.Max(0, position.X);
            int cy0 = Math.Max(0, position.Y);
            int cx1 = Math.Min(captureBounds.Width, position.X + effSize.Width);
            int cy1 = Math.Min(captureBounds.Height, position.Y + effSize.Height);
            if (cx1 <= cx0 || cy1 <= cy0) return true;

            int pw = cx1 - cx0;
            int ph = cy1 - cy0;
            uint[] patchPixels = ArrayPool<uint>.Shared.Rent(checked(pw * ph));
            try
            {
                Rectangle patchWorld = new(checked(captureBounds.X + cx0), checked(captureBounds.Y + cy0), pw, ph);
                if (!readPatch(patchWorld, patchPixels)) return false;

                using SKBitmap patchBmp = new(new SKImageInfo(pw, ph, SKColorType.Bgra8888, SKAlphaType.Opaque));
                IntPtr dstInt = patchBmp.GetPixels();
                if (dstInt == IntPtr.Zero) return false;
                byte* dstBase = (byte*)dstInt;
                int dstStride = patchBmp.RowBytes;
                fixed (uint* srcBase = patchPixels)
                {
                    long rowCopyBytes = (long)pw * 4;
                    for (int y = 0; y < ph; y++)
                    {
                        Buffer.MemoryCopy(srcBase + (long)y * pw, dstBase + (long)y * dstStride, dstStride, rowCopyBytes);
                    }
                }
                patchBmp.NotifyPixelsChanged();
                bmp = WindowsImageInterop.FromIcon(ci.hCursor, effSize, patchBmp, new Point(position.X - cx0, position.Y - cy0));
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(patchPixels);
            }
        }

        if (bmp == null) return true;
        if (bmp.ColorType != SKColorType.Bgra8888 ||
            bmp.AlphaType != SKAlphaType.Premul ||
            bmp.GetPixels() == IntPtr.Zero)
        {
            bmp.Dispose();
            return false;
        }

        cursor = bmp;
        return true;
    }

    private static unsafe Size ResolveCursorSize(CursorData data)
    {
        if (!data.EffectiveSize.IsEmpty) return data.EffectiveSize;
        if (data.Handle == IntPtr.Zero) return Size.Empty;

        lock (CursorCacheLock)
        {
            if (data.Handle == _cachedCursorHandle && !_cachedCursorSize.IsEmpty &&
                _cachedCursorSizeMultiplier == data.SizeMultiplier &&
                IsCacheableStaticStockCursorLocked(data.Handle))
            {
                return _cachedCursorSize;
            }
        }

        NativeIconInfo info = default;
        if (NativeMethods.GetIconInfoRaw(data.Handle, &info) != 0)
        {
            try
            {
                IntPtr bmp = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
                if (bmp == IntPtr.Zero || !WindowsImageInterop.TryGetBitmapSize(bmp, out Size maskSize)) return Size.Empty;
                return new Size(maskSize.Width, info.hbmColor != IntPtr.Zero ? maskSize.Height : maskSize.Height / 2);
            }
            finally
            {
                if (info.hbmColor != IntPtr.Zero) NativeMethods.DeleteObjectRaw(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero) NativeMethods.DeleteObjectRaw(info.hbmMask);
            }
        }

        return Size.Empty;
    }

    private static bool HasGeometryTestOverrides() =>
        RegionCaptureFixedScale.ResolveAnchorOverride != null || RegionCaptureFixedScale.NativeGeometryOverride != null;

    private static void PrepareParkedWindowForIncomingCapture(Rectangle bounds)
    {
        RegionCaptureWindow? parked = _parkedWindow;
        if (parked == null || parked.IsDisposed || !parked.IsParkedForReuse || !parked.WasTrimmedForIdle ||
            !parked.HasVerifiedFullDesktopSession || parked.IsInternalMaintenanceShow || parked.IsVisible ||
            ActiveWindowCount > 0 || HasGeometryTestOverrides() || _parkedBounds != bounds)
        {
            return;
        }

        parked.PreResizeFromIdleTrim(bounds);
    }

    private static void DisposeParkedWindowOnUi()
    {
        RegionCaptureWindow? parked = _parkedWindow;
        _parkedWindow = null;
        if (parked != null && !parked.IsDisposed)
        {
            parked.AllowReuse = false;
            try { parked.ForceCloseForShutdown(); } catch { }
        }
    }

    public static bool HasUntrimmedParkedWindow =>
        _parkedWindow is { IsDisposed: false, IsParkedForReuse: true, WasTrimmedForIdle: false, IsVisible: false };

    /// <summary>
    /// Shrinks the parked hidden overlay window's ANGLE swapchain down to 1x1 off-screen while idle so
    /// idle commit stays minimal while keeping XAML, EditorView, and the DPI-locked HWND warm.
    /// </summary>
    public static Task TrimParkedWindowForIdleAsync()
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _shutdown) != 0 || _parkedWindow == null)
        {
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (Volatile.Read(ref _shutdown) != 0 || ActiveWindowCount > 0 || IsCaptureInFlight)
            {
                return;
            }

            RegionCaptureWindow? parked = _parkedWindow;
            if (parked == null || parked.IsDisposed || !parked.IsParkedForReuse ||
                parked.WasTrimmedForIdle || parked.IsInternalMaintenanceShow || parked.IsVisible)
            {
                return;
            }

            // Detach while trimming so an incoming capture never rebinds a mid-trim 1x1 visible window.
            int activityBefore = Volatile.Read(ref _userCaptureActivityCount);
            _parkedWindow = null;
            _inFlightMaintenanceWindow = parked;
            try
            {
                await parked.TrimSwapchainForIdleAsync();
            }
            finally
            {
                if (ReferenceEquals(_inFlightMaintenanceWindow, parked))
                {
                    _inFlightMaintenanceWindow = null;
                }

                if (Volatile.Read(ref _shutdown) == 0 &&
                    Volatile.Read(ref _userCaptureActivityCount) == activityBefore &&
                    !parked.IsDisposed &&
                    parked.IsParkedForReuse &&
                    parked.AllowReuse &&
                    !parked.IsVisible &&
                    !parked.IsInternalMaintenanceShow &&
                    _parkedWindow == null &&
                    ActiveWindowCount == 0 &&
                    !IsCaptureInFlight)
                {
                    _parkedWindow = parked;
                }
                else if (!parked.IsDisposed)
                {
                    parked.AllowReuse = false;
                    try { parked.ForceCloseForShutdown(); } catch { }
                }
            }
        }, DispatcherPriority.Background);
    }

    private static string GetScreenSetup()
    {
        if (!OperatingSystem.IsWindows()) return string.Empty;

        StringBuilder setup = new();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, IntPtr _, IntPtr _) =>
        {
            try
            {
                MONITORINFO info = new() { cbSize = Marshal.SizeOf<MONITORINFO>() };
                GetMonitorInfo(monitor, ref info);
                if (GetDpiForMonitor(monitor, 0, out uint dpiX, out uint dpiY) != 0) dpiX = dpiY = 0;
                setup.Append(info.rcMonitor.left).Append(',').Append(info.rcMonitor.top).Append(',')
                    .Append(info.rcMonitor.right).Append(',').Append(info.rcMonitor.bottom).Append('@')
                    .Append(dpiX).Append(',').Append(dpiY).Append(';');
                return true;
            }
            catch
            {
                setup.Append("error;");
                return false;
            }
        }, IntPtr.Zero);

        return setup.ToString();
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    public static Task<AvaloniaRegionCaptureResult?> CaptureAsync(AvaloniaRegionCaptureRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Screenshot == null && request.GpuSnapshot == null)
        {
            request.DisposeOwnedResources();
            throw new ArgumentException("Either Screenshot or GpuSnapshot must be provided.", nameof(request));
        }

        if (!request.Prewarm)
        {
            NotifyUserCaptureStarted();
        }

        if (Volatile.Read(ref _shutdown) != 0)
        {
            request.DisposeOwnedResources();
            return Task.FromResult<AvaloniaRegionCaptureResult?>(null);
        }

        try
        {
            AvaloniaBootstrapper.EnsureInitialized();
        }
        catch (Exception ex)
        {
            request.DisposeOwnedResources();
            return Task.FromException<AvaloniaRegionCaptureResult?>(ex);
        }

        TaskCompletionSource<AvaloniaRegionCaptureResult?> completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();

        bool inFlightStarted = false;
        try
        {
            if (!request.Prewarm)
            {
                BeginInFlightCapture();
                inFlightStarted = true;
            }
            request.Diagnostics?.RecordDispatchPosted();

            Dispatcher.UIThread.Post(async () =>
        {
            const int MaxAttempts = 2; // Initial attempt + at most one freshly anchored retry on post-show geometry mismatch.
            RegionCaptureWindow? window = null;
            List<DxgiPreviewResource>? retryGpuReplacements = null;

            try
            {
                if (Volatile.Read(ref _shutdown) != 0)
                {
                    request.DisposeOwnedResources();
                    completion.TrySetResult(null);
                    return;
                }

                request.Diagnostics?.RecordUiThreadStart();
                ImageEditorIntegration.Initialize();

                bool allowReuseForCapture = OperatingSystem.IsWindows() && !HasGeometryTestOverrides() && ActiveWindowCount == 0;
                DpiAnchorInfo currentAnchor = default;
                string currentScreens = string.Empty;
                if (allowReuseForCapture)
                {
                    bool hooked = EnsureDisplayAndCursorEventsHooked();
                    int displayGen = DxgiDesktopCapturer.DisplayGeneration;
                    int dpiEpoch = Volatile.Read(ref _displayOrDpiInvalidationEpoch);
                    if (hooked &&
                        _cachedSetupGeneration == displayGen &&
                        _cachedSetupDpiEpoch == dpiEpoch &&
                        _cachedSetupBounds == request.ScreenBounds &&
                        _cachedScreenSetup != null)
                    {
                        currentAnchor = _cachedAnchorInfo;
                        currentScreens = _cachedScreenSetup;
                    }
                    else
                    {
                        currentAnchor = RegionCaptureFixedScale.ResolveAnchor(request.ScreenBounds);
                        currentScreens = GetScreenSetup();
                        if (hooked)
                        {
                            _cachedSetupGeneration = displayGen;
                            _cachedSetupDpiEpoch = dpiEpoch;
                            _cachedSetupBounds = request.ScreenBounds;
                            _cachedAnchorInfo = currentAnchor;
                            _cachedScreenSetup = currentScreens;
                        }
                    }
                }
                CultureInfo currentCulture = CultureInfo.CurrentUICulture;
                ThemeVariant currentTheme = ThemeManager.GetCurrentTheme();

                for (int attempt = 0; attempt < MaxAttempts; attempt++)
                {
                    if (Volatile.Read(ref _shutdown) != 0)
                    {
                        DxgiAngleSurfaceSource.DisposePreviewResources(retryGpuReplacements);
                        retryGpuReplacements = null;
                        request.DisposeOwnedResources();
                        completion.TrySetResult(null);
                        return;
                    }

                    bool canRetry = attempt == 0 && !request.Prewarm;
                    if (attempt > 0)
                    {
                        request.Diagnostics?.ResetForRetry();
                    }
                    request.Diagnostics?.RecordWindowCtorStart();

                    bool reused = false;
                    if (attempt == 0 && allowReuseForCapture && !request.Prewarm && _parkedWindow != null)
                    {
                        RegionCaptureWindow parked = _parkedWindow;
                        _parkedWindow = null;

                        bool fingerprintMatches =
                            !parked.IsDisposed &&
                            parked.HasOpenedOnce &&
                            parked.IsParkedForReuse &&
                            !parked.IsInternalMaintenanceShow &&
                            !parked.IsCloakedForRehearsal &&
                            !parked.IsVisible &&
                            parked.TryGetPlatformHandle() != null &&
                            _parkedBounds == request.ScreenBounds &&
                            _parkedHasAnchorDpi == currentAnchor.HasExpectedDpi &&
                            _parkedAnchorDpi == currentAnchor.ExpectedDpi &&
                            _parkedScreenSetup == currentScreens &&
                            Equals(_parkedCulture, currentCulture) &&
                            Equals(_parkedTheme, currentTheme);

                        if (fingerprintMatches)
                        {
                            window = parked;
                            window.AllowReuse = true;
                            request.Diagnostics?.RecordWindowReused();
                            window.RebindForReuse(request, canRetryGeometryMismatch: canRetry);
                            reused = true;
                            Interlocked.Increment(ref _reusedWindowCount);
                        }
                        else
                        {
                            parked.AllowReuse = false;
                            try { parked.ForceCloseForShutdown(); } catch { }
                        }
                    }
                    else if (attempt == 0 && !allowReuseForCapture && _parkedWindow != null)
                    {
                        DisposeParkedWindowOnUi();
                    }

                    if (!reused)
                    {
                        window = new RegionCaptureWindow(request, canRetryGeometryMismatch: canRetry, retryGpuReplacements)
                        {
                            AllowReuse = allowReuseForCapture
                        };
                        retryGpuReplacements = null;
                    }

                    if (!request.Prewarm && !TryRegisterWindow(window!))
                    {
                        window!.AllowReuse = false;
                        try { window.ForceCloseForShutdown(); } catch { }
                        completion.TrySetResult(null);
                        return;
                    }

                    AvaloniaRegionCaptureResult? result;
                    if (request.Prewarm)
                    {
                        _inFlightMaintenanceWindow = window;
                    }
                    try
                    {
                        result = await window!.CaptureAsync();
                    }
                    finally
                    {
                        if (request.Prewarm && ReferenceEquals(_inFlightMaintenanceWindow, window))
                        {
                            _inFlightMaintenanceWindow = null;
                        }
                    }
                    if (window.GeometryRetryRequested && canRetry)
                    {
                        if (Volatile.Read(ref _shutdown) != 0)
                        {
                            request.DisposeOwnedResources();
                            completion.TrySetResult(null);
                            return;
                        }

                        bool needsFreshGpuPreview = request.GpuSnapshot != null && window.RequiresReplacementGpuPreviewForRetry;
                        window = null;

                        if (needsFreshGpuPreview && request.GpuSnapshot != null)
                        {
                            // EGL 1.5 §3.6.2 leaves released pbuffer textures undefined; allocate fresh shared preview
                            // textures from immutable ReadbackTexture (waiting on producer D3D11_QUERY_EVENT) off the UI thread.
                            DxgiGpuDesktopSnapshot snapshotForRetry = request.GpuSnapshot;
                            retryGpuReplacements = await Task.Run(() =>
                            {
                                try { return snapshotForRetry.TryCreateReplacementPreviewResources(); }
                                catch { return null; }
                            });

                            if (Volatile.Read(ref _shutdown) != 0)
                            {
                                DxgiAngleSurfaceSource.DisposePreviewResources(retryGpuReplacements);
                                retryGpuReplacements = null;
                                request.DisposeOwnedResources();
                                completion.TrySetResult(null);
                                return;
                            }

                            if (retryGpuReplacements == null)
                            {
                                // Fallback to frozen CPU readback off the UI thread when replacement GPU preview allocation fails.
                                SKBitmap? cpuFallback = await Task.Run(() =>
                                {
                                    try { return snapshotForRetry.ReadbackFullBitmap(); }
                                    catch { return null; }
                                });

                                if (Volatile.Read(ref _shutdown) != 0 || cpuFallback == null)
                                {
                                    cpuFallback?.Dispose();
                                    request.DisposeOwnedResources();
                                    completion.TrySetResult(null);
                                    return;
                                }

                                snapshotForRetry.Dispose();
                                request = new AvaloniaRegionCaptureRequest
                                {
                                    Screenshot = cpuFallback,
                                    GpuSnapshot = null,
                                    Diagnostics = request.Diagnostics,
                                    ScreenshotIsOpaque = request.ScreenshotIsOpaque,
                                    ScreenBounds = request.ScreenBounds,
                                    RegionCaptureOptions = request.RegionCaptureOptions,
                                    ImageEditorOptions = request.ImageEditorOptions,
                                    EnableAnnotations = request.EnableAnnotations,
                                    AllowMultipleRegions = request.AllowMultipleRegions,
                                    CursorBitmap = request.CursorBitmap,
                                    CursorPosition = request.CursorPosition
                                };
                            }
                        }

                        Interlocked.Increment(ref _geometryRetryCount);
                        continue;
                    }

                    if (!request.Prewarm)
                    {
                        LogCaptureEnd(window.EndReason, result, start, reused);
                    }

                    if (allowReuseForCapture &&
                        Volatile.Read(ref _shutdown) == 0 &&
                        window.IsParkedForReuse &&
                        !window.IsDisposed &&
                        window.TryGetPlatformHandle() != null &&
                        _parkedWindow == null)
                    {
                        _parkedWindow = window;
                        _parkedBounds = request.ScreenBounds;
                        _parkedAnchorDpi = currentAnchor.ExpectedDpi;
                        _parkedHasAnchorDpi = currentAnchor.HasExpectedDpi;
                        _parkedScreenSetup = currentScreens;
                        _parkedCulture = currentCulture;
                        _parkedTheme = currentTheme;
                    }
                    else if (!window.IsDisposed)
                    {
                        window.AllowReuse = false;
                        try { window.ForceCloseForShutdown(); } catch { }
                    }

                    completion.TrySetResult(result);
                    return;
                }

                DxgiAngleSurfaceSource.DisposePreviewResources(retryGpuReplacements);
                request.DisposeOwnedResources();
                completion.TrySetResult(null);
            }
            catch (Exception ex)
            {
                if (!request.Prewarm)
                {
                    try { DebugHelper.WriteLine($"Region capture ended: failed after {ElapsedMilliseconds(start)} ms ({ex.GetType().Name}: {ex.Message})."); }
                    catch { } // Logging only: the failure below must still reach the caller.
                }

                DxgiAngleSurfaceSource.DisposePreviewResources(retryGpuReplacements);
                if (window == null)
                {
                    request.DisposeOwnedResources();
                }
                else
                {
                    UnregisterWindow(window);
                    window.AllowReuse = false;
                    try { window.ForceCloseForShutdown(); } catch { }
                    if (window.PreservedRequestResourcesForRetry)
                    {
                        request.DisposeOwnedResources();
                    }
                }

                completion.TrySetException(ex);
            }
            finally
            {
                if (inFlightStarted)
                {
                    EndInFlightCapture();
                }
            }
        }, DispatcherPriority.Send);
        }
        catch
        {
            if (inFlightStarted) EndInFlightCapture();
            request.DisposeOwnedResources();
            throw;
        }

        return completion.Task;
    }

    // One line per capture, so the log shows whether a capture was taken or cancelled and why. The warm-up does
    // not come here. It must never turn a good capture into a failed one, so nothing it does may throw.
    private static void LogCaptureEnd(string reason, AvaloniaRegionCaptureResult? result, long start, bool reusedWindow = false)
    {
        try
        {
            long elapsed = ElapsedMilliseconds(start);
            string reuseTag = reusedWindow ? ", reused" : "";

            if (result == null)
            {
                DebugHelper.WriteLine($"Region capture ended: {reason}, nothing captured, open {elapsed} ms{reuseTag}.");
                return;
            }

            Rectangle area = result.ScreenRectangle;
            string annotated = result.ImageModified ? ", with annotations" : "";
            DebugHelper.WriteLine($"Region capture ended: {reason}, captured {result.Image.Width}x{result.Image.Height} at {area.X},{area.Y}{annotated}, open {elapsed} ms{reuseTag}.");
        }
        catch
        {
            // Logging only.
        }
    }

    private static long ElapsedMilliseconds(long start) => (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    /// <summary>
    /// Warms the overlay once at start-up and parks the window for reuse, with zero idle ActiveWindowCount.
    /// <para>
    /// With <paramref name="rehearsal"/> (the user's own capture options) the window rehearses a whole capture at the
    /// real desktop bounds while DWM-cloaked: one full-size frame, every overlay element and its shaders, the geometry
    /// check, magnifier and window detection, then parks shrunk to 1x1. The first real capture then opens like one after
    /// an idle release (the swapchain regrows and the glyphs it draws are re-uploaded) instead of fully cold. The options
    /// are used exactly as the first real capture would use them. Without it, when the window cannot be cloaked, or when
    /// the rehearsal cannot finish, a tiny 64x64 window opens off-screen (y=-32000, non-activated) to initialize ANGLE,
    /// Skia, XAML and DPI locking only.
    /// </para>
    /// </summary>
    public static async Task WarmUpParkedAsync(CancellationToken token = default, RegionCaptureRehearsalOptions? rehearsal = null)
    {
        if (token.IsCancellationRequested || Volatile.Read(ref _shutdown) != 0 ||
            HasUserCaptureActivity || IsCaptureInFlight || ActiveWindowCount > 0)
        {
            return;
        }

        if (!OperatingSystem.IsWindows() || HasGeometryTestOverrides())
        {
            WarmUp();
            return;
        }

        Rectangle screenBounds = rehearsal?.RegionCaptureOptions.ActiveMonitorMode == true
            ? CaptureHelpers.GetActiveScreenBounds()
            : CaptureHelpers.GetScreenBounds();
        if (screenBounds.Width <= 0 || screenBounds.Height <= 0 || screenBounds.Y < -31900)
        {
            WarmUp();
            return;
        }

        DxgiGpuDesktopSnapshot? warmupGpu = DxgiDesktopCapturer.TryCreateWarmupGpuSnapshot(screenBounds);
        SKBitmap? tiny = warmupGpu == null ? new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul)) : null;
        tiny?.Erase(new SKColor(32, 32, 32, 255));

        if (rehearsal != null && warmupGpu != null)
        {
            // Rehearse the cursor capture of a real DXGI capture too (read-only: the current cursor shape and the
            // warm-up snapshot), so its first conversion is not paid inside the first capture's acquisition.
            try
            {
                if (TryCaptureCursorForGpuSnapshot(warmupGpu, screenBounds, out SKBitmap? cursor, out _))
                {
                    cursor?.Dispose();
                }
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e, "Cursor capture warm-up failed.");
            }
        }
        AvaloniaRegionCaptureRequest prewarmRequest = new()
        {
            GpuSnapshot = warmupGpu,
            Screenshot = tiny,
            ScreenshotIsOpaque = true,
            ScreenBounds = screenBounds,
            RegionCaptureOptions = rehearsal?.RegionCaptureOptions ??
                new RegionCaptureOptions { DetectWindows = false, ShowMagnifier = false, ShowInfo = false },
            ImageEditorOptions = rehearsal?.ImageEditorOptions ?? new ImageEditorOptions(),
            EnableAnnotations = rehearsal?.EnableAnnotations ?? true,
            AllowMultipleRegions = rehearsal != null,
            Prewarm = true,
            Rehearsal = rehearsal != null
        };

        try
        {
            AvaloniaRegionCaptureResult? res = await CaptureAsync(prewarmRequest);
            res?.Image.Dispose();
        }
        catch (Exception e)
        {
            if (rehearsal == null)
            {
                DebugHelper.WriteException(e, "Region capture off-screen prewarm failed; falling back to hidden warm-up.");
                WarmUp();
                return;
            }

            // A rehearsal that failed (for example while parking) still leaves the small prewarm to try below.
            DebugHelper.WriteException(e, "Region capture rehearsal failed; falling back to the off-screen prewarm.");
        }

        // A rehearsal that could not finish (geometry not confirmed, an error, a capture starting meanwhile) closes its
        // window instead of parking it. Park the small off-screen window then, so capture #1 still finds a warm one.
        if (rehearsal != null && _parkedWindow == null && !token.IsCancellationRequested &&
            Volatile.Read(ref _shutdown) == 0 && !HasUserCaptureActivity && !IsCaptureInFlight && ActiveWindowCount == 0)
        {
            await WarmUpParkedAsync(token, rehearsal: null);
        }
    }

    /// <summary>
    /// Builds, off the UI thread, the P/Invoke stubs a first capture would otherwise JIT while the user waits: focus
    /// and foreground (ShareX's and Avalonia's own), the cursor clip, the Escape keyboard hook, cursor capture and
    /// window detection. Prelinking calls none of the functions.
    /// </summary>
    public static void WarmUpCaptureInterop()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        InteropWarmup.Prelink(typeof(NativeMethods),
            "BringWindowToTopNative", "SetForegroundWindowNative", "GetForegroundWindow", "GetCursorPos",
            "ClipCursorRectNative", "ClipCursorPtrNative",
            "GetCursorInfo", "GetCursorInfoRaw", "CopyIcon", "GetIconInfo", "GetIconInfoRaw",
            "DeleteObject", "DeleteObjectRaw", "DestroyIcon", "DestroyIconRaw", "DrawIconEx", "DrawIconExRaw",
            "EnumWindows", "EnumChildWindows", "IsWindowVisible", "IsIconic", "IsZoomed",
            "DwmIsCompositionEnabled", "DwmGetWindowAttribute", "GetClassName", "GetClientRect", "ClientToScreen",
            "GetWindowRect", "GetWindowLongPtr64", "GetWindowLong32", "GetWindowText", "GetWindowTextLength");
        InteropWarmup.PrelinkAll(typeof(WindowsRegionEscapeHook));

        // Window.Activate() and Focus() go through Avalonia's internal Win32 interop; skipped quietly if it is renamed.
        InteropWarmup.Prelink(Type.GetType("Avalonia.Win32.Interop.UnmanagedMethods, Avalonia.Win32", throwOnError: false),
            "SetFocus", "SetForegroundWindow", "SetActiveWindow", "BringWindowToTop", "GetForegroundWindow");
    }

    /// <summary>
    /// Builds a region capture window once without showing it, so the first capture after startup does not pay
    /// for JIT, XAML loading, styles, templates, icons and font enumeration. Must run on the UI thread.
    /// Uses default options so the user's settings are never touched.
    /// </summary>
    public static void WarmUp()
    {
        RegionCaptureWindow? window = null;

        try
        {
            AvaloniaBootstrapper.EnsureInitialized();
            ImageEditorIntegration.Initialize();

            const int size = 64;
            SKBitmap screenshot = new SKBitmap(size, size);

            try
            {
                window = new RegionCaptureWindow(new AvaloniaRegionCaptureRequest
                {
                    Screenshot = screenshot,
                    ScreenBounds = new Rectangle(0, 0, size, size),
                    RegionCaptureOptions = new RegionCaptureOptions(),
                    ImageEditorOptions = new ImageEditorOptions()
                });
            }
            catch
            {
                screenshot.Dispose();
                throw;
            }

            window.WarmUpHidden();
        }
        catch (Exception e)
        {
            DebugHelper.WriteException(e, "Region capture warm-up failed.");
        }
        finally
        {
            try
            {
                // Closing a window that was never shown releases its native handle and runs OnClosed,
                // which disposes the workspace, the screenshot and the view model.
                window?.Close();
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e, "Region capture warm-up cleanup failed.");
            }
        }
    }

    /// <summary>
    /// Lets the user draw a rectangle over the live desktop and returns it in screen pixels, or null when cancelled.
    /// The selection window is closed when the task completes, so the caller can capture the screen right after.
    /// </summary>
    public static Task<Rectangle?> SelectTransparentRegionAsync(Rectangle screenBounds, bool lockCursorToWindow)
    {
        NotifyUserCaptureStarted();
        if (Volatile.Read(ref _shutdown) != 0)
        {
            return Task.FromResult<Rectangle?>(null);
        }

        AvaloniaBootstrapper.EnsureInitialized();

        TaskCompletionSource<Rectangle?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool inFlightStarted = false;

        try
        {
            BeginInFlightCapture();
            inFlightStarted = true;

            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    if (Volatile.Read(ref _shutdown) != 0)
                    {
                        completion.TrySetResult(null);
                        return;
                    }

                    RegionCaptureTransparentWindow window = new(screenBounds, lockCursorToWindow);
                    Rectangle? selection = await window.SelectAsync();

                    if (selection is Rectangle rectangle)
                    {
                        SetLastRegion(rectangle, [rectangle]);
                    }

                    completion.TrySetResult(selection);
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
                finally
                {
                    EndInFlightCapture();
                }
            });
        }
        catch
        {
            if (inFlightStarted) EndInFlightCapture();
            throw;
        }

        return completion.Task;
    }
}
