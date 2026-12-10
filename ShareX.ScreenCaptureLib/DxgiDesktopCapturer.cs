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

using ShareX.HelpersLib;
using SkiaSharp;
using System;
using Microsoft.Win32;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ShareX.ScreenCaptureLib;

/// <summary>Reads a frozen Windows desktop into a request-owned bitmap or dual-texture GPU snapshot.</summary>
public static unsafe partial class DxgiDesktopCapturer
{
    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    // Set by the first capture DXGI served: from then on the screen links may stay open across idle (TrimIdle with
    // keepLink, RefreshLink). Before it nothing is kept, so start-up memory stays as it was.
    private static bool _linkWanted;
    public static bool IsLinkWanted => Volatile.Read(ref _linkWanted);

    /// <summary>
    /// Captures no longer come through DXGI (HDR colour correction sends them to GDI): the next idle release closes the
    /// kept links, and none are kept again until DXGI serves a capture.
    /// </summary>
    public static void ForgetLink() => Volatile.Write(ref _linkWanted, false);
    // After Windows refused a new link (lock screen, screens off), RefreshLink waits this long before trying again.
    private const int LinkRetryMilliseconds = 5000;
    // Right after the user comes back (screen on, unlock) a refused link is tried again every second for a while: the
    // screens are still waking then, and the next hotkey is seconds away.
    private const int LinkRetryAfterReturnMilliseconds = 1000;
    private const int FastRetryWindowMilliseconds = 15_000;
    private static long _linkRetryAfter;
    private static long _fastRetryUntil;
    // Counts the idle releases and ReleaseLink calls, so a keeper tick whose device was made outside the lock does not
    // open links that one of them closed meanwhile. Under SyncLock.
    private static int _linkCloseCount;
    // How many adapters the keeper is making a device for outside SyncLock right now (AdapterSession.DeviceBeingMade).
    // While it is above 0, no capture, keeper tick or start-up warm-up calls into any graphics card: not the one being
    // built (its driver is inside D3D11CreateDevice), not another one (the layout check would ask every card for its
    // screens), and not a fresh read of the screens (the same card under a new adapter object). Captures go to GDI
    // instead; another keeper tick and the warm-ups do nothing, so only one build runs at a time. Shutdown, TrimIdle,
    // ReleaseLink and reads from an already-taken snapshot still use devices that exist. Under SyncLock.
    private static int _devicesBeingMade;

    /// <summary>
    /// The user is back (a screen turned on, the session was unlocked): a link Windows refused while they were away is
    /// tried again at the keeper's next tick instead of after its usual wait, so it is ready before the next hotkey.
    /// </summary>
    public static void NoteUserReturn()
    {
        long now = Stopwatch.GetTimestamp();
        Volatile.Write(ref _fastRetryUntil, now + FastRetryWindowMilliseconds * Stopwatch.Frequency / 1000);
        Volatile.Write(ref _linkRetryAfter, 0);
    }
    // How long a cold output's capture waits for its first picture. On screens that are on, a new link gets one within
    // about 1-3 ms (measured on 540 Hz and 240 Hz screens); a screen that is off or asleep gives none, then GDI is used.
    private const int ColdFrameWaitMs = 36;
    private const int PostToastProtectedDrainMs = 25;
    private const int MaxPostToastProtectedDrains = 8;
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const int ProducerEventTimeoutMs = 250;
    private static long _lastExcludedWindowClosedTimestamp;

    /// <summary>
    /// Non-blocking drain of any already-queued frame on warm duplication links immediately before closing ShareX's own
    /// <c>WDA_EXCLUDEFROMCAPTURE</c> toast and calling <c>DwmFlush()</c>, so a pre-close
    /// <c>ProtectedContentMaskedOut</c> frame cannot OR-accumulate onto the clean post-close frame on a static display.
    /// Uses <see cref="Monitor.TryEnter(object)"/> so it never blocks the UI thread if the keeper already holds the lock.
    /// </summary>
    public static void DrainPendingFramesBeforeFlush()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!Monitor.TryEnter(SyncLock)) return;

        try
        {
            if (_shutdown || _devicesBeingMade > 0 || _outputs.Count == 0) return;

            ResetCursorExtentLocked();
            bool anyDrained = false;
            foreach (OutputSlot slot in _outputs)
            {
                IDXGIOutputDuplication? duplication = slot.Duplication;
                if (duplication == null) continue;

                try
                {
                    var result = duplication.AcquireNextFrame(0, out OutduplFrameInfo info, out IDXGIResource resource);
                    if (result.Code == DXGI_ERROR_WAIT_TIMEOUT) continue;

                    if (result.Code == DXGI_ERROR_ACCESS_LOST)
                    {
                        slot.ReleaseTransient();
                        anyDrained = true;
                        continue;
                    }

                    result.CheckError();
                    try
                    {
                        using (resource)
                        {
                            if (info.LastMouseUpdateTime != 0)
                            {
                                slot.HasPointerState = true;
                                slot.SeparatePointerVisible = info.PointerPosition.Visible;
                            }

                            if (info.ProtectedContentMaskedOut)
                            {
                                slot.HasInitialFrame = false;
                                anyDrained = true;
                            }
                            else if (info.LastPresentTime != 0)
                            {
                                bool cursorMayBeDrawnIn = TryQueryCursorMayBeOnOutput(slot.Bounds) &&
                                    (!slot.HasPointerState || !slot.SeparatePointerVisible);
                                if (!cursorMayBeDrawnIn)
                                {
                                    slot.HasInitialFrame = CopyDesktopResourceToCacheLocked(slot, resource);
                                }
                                else
                                {
                                    slot.HasInitialFrame = false;
                                }
                                anyDrained = true;
                            }
                        }
                    }
                    finally
                    {
                        duplication.ReleaseFrame().CheckError();
                    }
                }
                catch
                {
                    try { slot.ReleaseTransient(); } catch { }
                    anyDrained = true;
                }
            }

            if (anyDrained)
            {
                FlushAdaptersLocked();
            }
        }
        finally
        {
            Monitor.Exit(SyncLock);
        }
    }

    /// <summary>
    /// Records that ShareX just closed one of its own <c>WDA_EXCLUDEFROMCAPTURE</c> windows (such as
    /// <c>NotificationWindow</c>) immediately before a capture, so warm DXGI links can drain any stale pre-close
    /// <c>ProtectedContentMaskedOut</c> frame and wait briefly for a post-close present on slower-refresh displays.
    /// </summary>
    public static void NotifyExcludedWindowClosed()
    {
        Volatile.Write(ref _lastExcludedWindowClosedTimestamp, Stopwatch.GetTimestamp());
    }

    internal static bool ShouldDrainProtectedFrameAfterToastClose(
        long lastClosedTimestamp, long nowTimestamp, long frequency, int drainWindowMs = PostToastProtectedDrainMs)
    {
        if (lastClosedTimestamp == 0 || frequency <= 0 || drainWindowMs <= 0)
        {
            return false;
        }

        long elapsedTicks = nowTimestamp - lastClosedTimestamp;
        return elapsedTicks >= 0 && (double)elapsedTicks * 1000.0 / frequency < drainWindowMs;
    }

    internal static readonly object SyncLock = new();
    private static IDXGIFactory1? _factory;
    private static readonly List<AdapterSession> _adapters = [];
    private static readonly List<OutputSlot> _outputs = [];
    private static bool _topologyInitialized;
    private static bool _shutdown;
    private static bool _hasWarmDevice;
    private static int _acquireTypesTouched;
    private const int PrestartJoinTimeoutMs = 500;

    /// <summary>
    /// Lock-free gate for <see cref="DxgiColdPrestart.Kick"/>: true only before any warm device exists, while
    /// shutdown has not started, and while no keeper device build is in flight.
    /// </summary>
    public static bool CanKickColdPrestart =>
        !Volatile.Read(ref _hasWarmDevice) &&
        !Volatile.Read(ref _shutdown) &&
        Volatile.Read(ref _devicesBeingMade) == 0;

    internal static bool IsShutdown => Volatile.Read(ref _shutdown);

    // Diagnostic counters for verifying independent readback and snapshot lifetime in tests.
    private static int _liveSnapshotCount;
    private static long _readbackTextureReadCount;
    private static long _producerEventCompletionCount;
    internal static int LiveSnapshotCount => Volatile.Read(ref _liveSnapshotCount);
    internal static long ReadbackTextureReadCount => Volatile.Read(ref _readbackTextureReadCount);
    internal static long ProducerEventCompletionCount => Volatile.Read(ref _producerEventCompletionCount);

    // Optional test seam for synthetic producer-delay / timeout tests without affecting production hot paths.
    internal static Action? OnBeforeProducerEventWait { get; set; }
    internal static int ProducerEventTimeoutOverrideMs { get; set; }
    internal static Func<bool?>? ProducerEventPollOverride { get; set; }
    internal static Func<(bool IsVisible, Point Position)?>? CursorInfoOverride { get; set; }

    // Optional null-default native fast-interop hooks wired by DxgiFastInterop.cs (excluded from MockDxgi.cs harnesses).
    internal static Func<IDXGIOutput, IDXGIOutput1>? FastQueryOutput1Hook { get; set; }
    internal static Func<IDXGIOutput, IDXGIOutput6>? FastQueryOutput6Hook { get; set; }
    internal static Func<IDXGIResource, ID3D11Texture2D>? FastQueryTexture2DHook { get; set; }

    // Optional null-default cold-prestart hooks wired by DxgiColdPrestart.cs (excluded from MockDxgi.cs harnesses).
    internal delegate bool TryTakePrestartedDeviceDelegate(
        IDXGIAdapter1 adapter, int timeoutMs,
        out ID3D11Device? device, out ID3D11DeviceContext? context, out bool timedOut);
    internal static TryTakePrestartedDeviceDelegate? TryTakePrestartedDeviceHook { get; set; }
    internal static Action? ReleaseUnclaimedPrestartHook { get; set; }
    internal static Action? OnWarmDeviceCreatedHook { get; set; }

    /// <summary>
    /// Why the last TryCaptureGpuSnapshot / TryCaptureToBitmap gave nothing (empty when it did not refuse), for the
    /// capture log. Written under SyncLock, read by the caller right after the call on the same thread.
    /// </summary>
    internal static string LastRefusal { get; private set; } = "";

    /// <summary>
    /// What the last capture's screen read spent time on besides the copy itself (waiting for the keeper, reading the
    /// screens again, making devices or links, waiting for a first picture), for the capture log; empty when nothing.
    /// Written under SyncLock, read by the caller right after the call on the same thread.
    /// </summary>
    private static LinkWork? _lastReadWork;
    internal static LinkWork? LastReadWork => Volatile.Read(ref _lastReadWork);
    internal static string LastReadDetail => Volatile.Read(ref _lastReadWork)?.Describe() ?? "";

    // Collects the slow steps of one capture or keeper tick; set only while that holds SyncLock.
    private static LinkWork? _work;

    internal sealed class LinkWork(double lockWaitMs)
    {
        private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
        private string? _described;

        public double LockWaitMs = lockWaitMs, ScreensMs, DevicesMs, UnusedDevicesMs, LinksMs, FirstPictureMs;
        // Devices: made and put to use. UnusedDevices: made by the keeper but freed at hand-over (ShareX is closing).
        public int Devices, UnusedDevices, Links, LostLinks;
        public bool ScreensRead;

        public bool RebuiltAnything => ScreensRead || Devices > 0 || UnusedDevices > 0 || Links > 0;
        public bool HasDetail => LockWaitMs >= 1 || RebuiltAnything || FirstPictureMs >= 1;

        public string Describe()
        {
            if (!HasDetail) return "";
            string? cached = Volatile.Read(ref _described);
            if (cached != null) return cached;

            List<string> parts = [];
            if (LockWaitMs >= 1) parts.Add(string.Create(_culture, $"waited {LockWaitMs:0.0} ms for the screen link (keeper or another capture)"));
            if (ScreensRead) parts.Add(string.Create(_culture, $"screens read again {ScreensMs:0.0} ms"));
            if (Devices > 0) parts.Add(string.Create(_culture, $"{Devices} graphics device{(Devices == 1 ? "" : "s")} made {DevicesMs:0.0} ms"));
            if (UnusedDevices > 0)
            {
                parts.Add(string.Create(_culture, $"{UnusedDevices} graphics device{(UnusedDevices == 1 ? "" : "s")} made but freed unused {UnusedDevicesMs:0.0} ms"));
            }
            if (Links > 0)
            {
                parts.Add(string.Create(_culture, $"{Links} screen link{(Links == 1 ? "" : "s")} made {LinksMs:0.0} ms{(LostLinks > 0 ? $" ({LostLinks} lost)" : "")}"));
            }
            if (FirstPictureMs >= 1) parts.Add(string.Create(_culture, $"waited {FirstPictureMs:0.0} ms for a first picture"));
            string result = string.Join(", ", parts);
            Volatile.Write(ref _described, result);
            return result;
        }
    }

    private static double MsSince(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

    // Makes the adapter's device if it has none, counting the time for the capture log. Caller holds SyncLock.
    private static bool EnsureDeviceLocked(AdapterSession adapter)
    {
        if (adapter.Device != null && adapter.Context != null) return true;
        long start = Stopwatch.GetTimestamp();
        bool made = adapter.EnsureDevice();
        if (made && _work is { } work)
        {
            work.Devices++;
            work.DevicesMs += MsSince(start);
        }
        return made;
    }

    private const uint CURSOR_SHOWING = 0x00000001;
    // Used when the cursor's own size is unknown (no handle, or the test seam): the largest cursor Windows draws.
    private const int CursorSafetyMargin = 256;
    // Around the cursor's real image: room for the pointer shadow, and for Windows drawing the cursor up to twice its
    // bitmap size on a higher-DPI screen.
    private const int CursorImageMargin = 16;
    private const int CursorImageScale = 2;
    // Last cursor handle's image extent relative to its hotspot (Empty when unknown). Read and written under SyncLock;
    // reset at the start of every capture, since a cursor scheme change keeps the system cursor handles.
    private static IntPtr _cursorExtentHandle;
    private static Rectangle _cursorExtent;
    // Whether cursor bitmap extent trust has been evaluated in this capture (lazy two-answer agreement).
    private static bool _cursorExtentTrustEvaluated;
    // Whether the bitmap size, doubled, covers how big Windows draws the cursor in this capture (see EnsureCursorExtentTrustedLocked).
    private static bool _cursorImageExtentTrusted;

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForSystem();

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

#if !SHAREX_REAL_DXGI
    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumCallback callback, IntPtr data);

    private delegate bool MonitorEnumCallback(IntPtr monitor, IntPtr dc, IntPtr bounds, IntPtr data);
#endif

    /// <summary>
    /// Start of a capture: forget the cached cursor extent and defer cursor-size/DPI trust evaluation until
    /// <see cref="TryQueryCursorMayBeOnOutput"/> observes a disagreement between the raw bitmap extent and the
    /// 256 px safety square. Caller holds <see cref="SyncLock"/>.
    /// </summary>
    private static int _cachedDpiGeneration = -1;
    private static bool _cachedDpiWithinScale;

    private static void ResetCursorExtentLocked()
    {
        _cursorExtentHandle = IntPtr.Zero;
        _cursorExtent = Rectangle.Empty;
        _cursorExtentTrustEvaluated = false;
        _cursorImageExtentTrusted = false;
    }

    /// <summary>
    /// Decides whether the cursor's bitmap size can be trusted for this capture.
    /// GetIconInfo reports the normal bitmap (32 px at the system DPI) even when the accessibility pointer size draws it
    /// up to 8 times bigger, and a screen above twice the system DPI draws it scaled up too. In either case the rule
    /// keeps the 256 px square. Caller holds <see cref="SyncLock"/>.
    /// </summary>
    private static bool EnsureCursorExtentTrustedLocked()
    {
        if (_cursorExtentTrustEvaluated) return _cursorImageExtentTrusted;
        _cursorExtentTrustEvaluated = true;
        _cursorImageExtentTrusted = false;
        if (CursorInfoOverride != null)
        {
            return false;
        }

        try
        {
#if SHAREX_REAL_DXGI
            if (!CursorData.TryGetCursorSizeMultiplierStrict(out float mult) || mult > 1f)
            {
                return false;
            }
#else
            if (CursorData.GetCursorSizeMultiplier() > 1f)
            {
                return false;
            }
#endif

            bool canCacheDpi = Volatile.Read(ref _systemEventsState) == 2;
            int gen = Volatile.Read(ref _generation);
            if (canCacheDpi && _cachedDpiGeneration == gen)
            {
                _cursorImageExtentTrusted = _cachedDpiWithinScale;
                return _cursorImageExtentTrusted;
            }

            uint systemDpi = GetDpiForSystem();
            uint maxDpi = 0;
            bool allRead = true;

#if SHAREX_REAL_DXGI
            GdiMonitorInventory.MonitorEntry* stackBuf = stackalloc GdiMonitorInventory.MonitorEntry[GdiMonitorInventory.StackMonitorCapacity];
            if (GdiMonitorInventory.TryRead(stackBuf, GdiMonitorInventory.StackMonitorCapacity, out int count, out bool overflowed))
            {
                allRead = ReadMaxMonitorDpiPtr(stackBuf, count, out maxDpi);
            }
            else if (overflowed)
            {
                GdiMonitorInventory.MonitorEntry[] heapBuf = new GdiMonitorInventory.MonitorEntry[GdiMonitorInventory.FallbackMonitorCapacity];
                fixed (GdiMonitorInventory.MonitorEntry* ptr = heapBuf)
                {
                    allRead = GdiMonitorInventory.TryRead(ptr, heapBuf.Length, out count, out _) &&
                        ReadMaxMonitorDpiPtr(ptr, count, out maxDpi);
                }
            }
            else
            {
                allRead = false;
            }
#else
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                if (GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                {
                    maxDpi = Math.Max(maxDpi, dpiX);
                }
                else
                {
                    allRead = false;
                }

                return true;
            }, IntPtr.Zero);
#endif

            bool trusted = allRead && systemDpi > 0 && maxDpi > 0 && maxDpi <= systemDpi * CursorImageScale;
            if (canCacheDpi && allRead && systemDpi > 0 && maxDpi > 0)
            {
                _cachedDpiWithinScale = trusted;
                _cachedDpiGeneration = gen;
            }
            _cursorImageExtentTrusted = trusted;
            return trusted;
        }
        catch
        {
            _cursorImageExtentTrusted = false;
            return false;
        }

#if SHAREX_REAL_DXGI
        static bool ReadMaxMonitorDpiPtr(GdiMonitorInventory.MonitorEntry* monitors, int count, out uint maxDpi)
        {
            maxDpi = 0;
            bool allOk = count > 0;
            for (int i = 0; i < count; i++)
            {
                if (GetDpiForMonitor(monitors[i].Handle, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                {
                    if (dpiX > maxDpi) maxDpi = dpiX;
                }
                else
                {
                    allOk = false;
                }
            }
            return allOk;
        }
#endif
    }

#if !SHAREX_REAL_DXGI
    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32CursorInfo
    {
        public int cbSize;
        public uint flags;
        public IntPtr hCursor;
        public Win32Point ptScreenPos;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref Win32CursorInfo pci);
#endif

    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, IntPtr name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completionRoutine,
        IntPtr completionArgument, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    // One high-resolution timer for the producer wait, which only ever runs under SyncLock. Zero until first needed,
    // -1 when this Windows has no high-resolution timers.
    private static IntPtr _producerPollTimer;

    /// <summary>
    /// Waits about half a millisecond. Thread.Sleep(1) waits a whole 15.6 ms timer tick in a process that did not raise
    /// the system timer resolution (this one does not), which a GPU busy with a game turned into a 15 ms capture delay;
    /// a high-resolution waitable timer keeps the wait short without changing anything system-wide. Caller holds
    /// <see cref="SyncLock"/>.
    /// </summary>
    private static void SleepBrieflyLocked()
    {
        if (_producerPollTimer == IntPtr.Zero)
        {
            IntPtr timer = CreateWaitableTimerEx(IntPtr.Zero, IntPtr.Zero, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            _producerPollTimer = timer == IntPtr.Zero ? new IntPtr(-1) : timer;
        }

        if (_producerPollTimer != new IntPtr(-1))
        {
            long dueTime = -5_000; // relative, in 100 ns units: 0.5 ms
            if (SetWaitableTimer(_producerPollTimer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                WaitForSingleObject(_producerPollTimer, 20);
                return;
            }
        }

        Thread.Sleep(1);
    }

    /// <summary>
    /// Whether the visible OS cursor's image may cover any of <paramref name="outputBounds"/>. Such an output must report
    /// a separate (not baked-in) pointer before its DXGI frame is used. The test is the cursor's own image (hotspot and
    /// bitmap size, doubled for DPI scaling, plus a margin), not a fixed 256 px square: DXGI reports the pointer as not
    /// visible on every output that does not hold it, so the square sent captures with the cursor near a screen edge to
    /// the slow GDI path for nothing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ComputeFallbackCursorHit(Point pos, Rectangle outputBounds) =>
        (long)pos.X - CursorSafetyMargin < outputBounds.Right &&
        (long)pos.X + CursorSafetyMargin > outputBounds.Left &&
        (long)pos.Y - CursorSafetyMargin < outputBounds.Bottom &&
        (long)pos.Y + CursorSafetyMargin > outputBounds.Top;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ComputeTrustedCursorHit(Point pos, Rectangle rawExtent, Rectangle outputBounds)
    {
        // Both the bitmap's own size and the doubled one, scaled around the hotspot: a hotspot outside the bitmap
        // would otherwise move one edge inward when doubled.
        long tLeft = (long)pos.X + Math.Min(rawExtent.Left, (long)rawExtent.Left * CursorImageScale) - CursorImageMargin;
        long tTop = (long)pos.Y + Math.Min(rawExtent.Top, (long)rawExtent.Top * CursorImageScale) - CursorImageMargin;
        long tRight = (long)pos.X + Math.Max(rawExtent.Right, (long)rawExtent.Right * CursorImageScale) + CursorImageMargin;
        long tBottom = (long)pos.Y + Math.Max(rawExtent.Bottom, (long)rawExtent.Bottom * CursorImageScale) + CursorImageMargin;
        return tLeft < outputBounds.Right && tRight > outputBounds.Left &&
            tTop < outputBounds.Bottom && tBottom > outputBounds.Top;
    }

    private static bool TryQueryCursorMayBeOnOutput(Rectangle outputBounds)
    {
        Func<(bool IsVisible, Point Position)?>? overrideFn = CursorInfoOverride;
        bool isVisible;
        Point pos;
        IntPtr cursorHandle = IntPtr.Zero;
        if (overrideFn != null)
        {
            (bool IsVisible, Point Position)? sample = overrideFn();
            if (sample == null) return true;
            isVisible = sample.Value.IsVisible;
            pos = sample.Value.Position;
        }
        else
        {
#if SHAREX_REAL_DXGI
            CursorInfo info = default;
            info.cbSize = sizeof(CursorInfo);
            if (NativeMethods.GetCursorInfoRaw(&info) == 0) return true;
            isVisible = (unchecked((uint)info.flags) & CURSOR_SHOWING) != 0;
            pos = new Point(info.ptScreenPos.X, info.ptScreenPos.Y);
            cursorHandle = info.hCursor;
#else
            Win32CursorInfo info = new() { cbSize = Unsafe.SizeOf<Win32CursorInfo>() };
            if (!GetCursorInfo(ref info)) return true;
            isVisible = (info.flags & CURSOR_SHOWING) != 0;
            pos = new Point(info.ptScreenPos.X, info.ptScreenPos.Y);
            cursorHandle = info.hCursor;
#endif
        }

        if (!isVisible) return false;

        // Answer 1: untrusted 256 px safety square.
        bool fallbackHit = ComputeFallbackCursorHit(pos, outputBounds);

        if (cursorHandle == IntPtr.Zero || (_cursorExtentTrustEvaluated && !_cursorImageExtentTrusted))
        {
            return fallbackHit;
        }

        // Answer 2: cursor bitmap extent (cached per handle per capture; zero Registry/shcore calls).
        Rectangle rawExtent = GetRawCursorExtentLocked(cursorHandle);
        if (rawExtent.IsEmpty)
        {
            return fallbackHit;
        }

        bool trustedHit = ComputeTrustedCursorHit(pos, rawExtent, outputBounds);

        // Two-answer agreement: if both paths agree, trust value cannot change the result -> skip Registry & shcore.dll.
        if (trustedHit == fallbackHit)
        {
            return fallbackHit;
        }

        return EnsureCursorExtentTrustedLocked() ? trustedHit : fallbackHit;
    }

    /// <summary>
    /// The cursor image's rectangle relative to its hotspot (Empty when unknown), cached per cursor handle. Caller holds
    /// <see cref="SyncLock"/>.
    /// </summary>
    private static Rectangle GetRawCursorExtentLocked(IntPtr cursorHandle)
    {
        if (cursorHandle == _cursorExtentHandle)
        {
            return _cursorExtent;
        }

        Rectangle extent = Rectangle.Empty;
#if SHAREX_REAL_DXGI
        NativeIconInfo info = default;
        if (NativeMethods.GetIconInfoRaw(cursorHandle, &info) != 0)
        {
            try
            {
                IntPtr bitmap = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
                if (bitmap != IntPtr.Zero && WindowsImageInterop.TryGetBitmapSize(bitmap, out System.Drawing.Size size))
                {
                    // A monochrome cursor stores its AND and XOR masks stacked in one bitmap of twice the height.
                    int height = info.hbmColor != IntPtr.Zero ? size.Height : size.Height / 2;
                    if (size.Width > 0 && height > 0)
                    {
                        extent = new Rectangle(-info.xHotspot, -info.yHotspot, size.Width, height);
                    }
                }
            }
            catch
            {
                extent = Rectangle.Empty;
            }
            finally
            {
                if (info.hbmColor != IntPtr.Zero) NativeMethods.DeleteObjectRaw(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero) NativeMethods.DeleteObjectRaw(info.hbmMask);
            }
        }
#else
        if (NativeMethods.GetIconInfo(cursorHandle, out IconInfo info))
        {
            try
            {
                IntPtr bitmap = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
                if (bitmap != IntPtr.Zero)
                {
                    System.Drawing.Size size = WindowsImageInterop.GetBitmapSize(bitmap);
                    // A monochrome cursor stores its AND and XOR masks stacked in one bitmap of twice the height.
                    int height = info.hbmColor != IntPtr.Zero ? size.Height : size.Height / 2;
                    if (size.Width > 0 && height > 0)
                    {
                        extent = new Rectangle(-info.xHotspot, -info.yHotspot, size.Width, height);
                    }
                }
            }
            catch
            {
                extent = Rectangle.Empty;
            }
            finally
            {
                if (info.hbmColor != IntPtr.Zero) NativeMethods.DeleteObject(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero) NativeMethods.DeleteObject(info.hbmMask);
            }
        }
#endif

        _cursorExtentHandle = cursorHandle;
        _cursorExtent = extent;
        return extent;
    }

    // Keep a bounded pool of buffers for repeated desktop/crop sizes without inflating burst commit or LOH/POH heap.
    private static readonly object PoolLock = new();
    private static readonly Dictionary<int, Stack<byte[]>> _bufferPools = [];
    private static readonly Dictionary<int, Stack<IntPtr>> _nativeBufferPools = [];
    private const int NativePoolMinBytes = 256 * 1024;
    private static long _totalPooledBytes;
    private static int _poolEpoch;
    private const int MaxBuffersPerSize = 1;
    private const int MaxPooledBuffers = 2;
    private const long MaxTotalPooledBytes = 64L * 1024 * 1024;
    private const long MaxCachedSubrectStagingPixels = 4_000_000;

    /// <summary>
    /// Creates the D3D11 devices ahead of the first capture.
    /// Does not start desktop duplication (no DWM/MPO impact while idle).
    /// </summary>
    public static void WarmUpDevice()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (SyncLock)
        {
            // The keeper is making a device: reading the screens again could make a second one on the same card.
            if (_shutdown || _devicesBeingMade > 0) return;
            try
            {
                EnsureTopologyLocked(out _);
                // Warm only distinct adapters with at least one non-HDR attached output so zero-output
                // software adapters (Microsoft Basic Render Driver / WARP) and sleeping dGPUs stay untouched.
                HashSet<AdapterSession> warmed = [];
                foreach (OutputSlot slot in _outputs)
                {
                    if (!slot.IsHdr && warmed.Add(slot.Adapter))
                    {
                        slot.Adapter.EnsureDevice();
                    }
                }
            }
            catch (Exception ex)
            {
                DisposeAllLocked();
                DebugHelper.WriteException(ex, "DXGI device warm-up failed.");
            }
        }
    }

    /// <summary>
    /// Captures <paramref name="rect"/> (virtual desktop screen coordinates) via warm DXGI Desktop Duplication.
    /// Returns null on any access loss, unsupported HDR format, desktop switch, UAC, or sandbox restriction so
    /// callers cleanly fall back to GDI BitBlt.
    /// </summary>
    internal static SKBitmap? TryCaptureToBitmap(Rectangle rect, out bool cancelRequest) =>
        TryCaptureToBitmapProgressive(rect, out cancelRequest, progressivePng: null);

    internal static SKBitmap? TryCaptureToBitmapProgressive(Rectangle rect, out bool cancelRequest, IProgressivePngSink? progressivePng)
    {
        long lockStart = Stopwatch.GetTimestamp();
        lock (SyncLock)
        {
            LinkWork work = _work = new LinkWork(MsSince(lockStart));
            try
            {
                return TryCaptureToBitmapCore(rect, out cancelRequest, progressivePng);
            }
            finally
            {
                Volatile.Write(ref _lastReadWork, work);
                _work = null;
            }
        }
    }

    internal static bool TryCaptureToDirectRingPng(Rectangle rect, out bool cancelRequest, IDirectRingPngSink sink,
        Func<Rectangle, Func<Rectangle, uint[], bool>, bool>? prepareCursor = null) =>
        TryCaptureToDirectRingPng(rect, out cancelRequest, out _, sink, prepareCursor);

    internal static bool TryCaptureToDirectRingPng(Rectangle rect, out bool cancelRequest, out bool dxgiAcquireFailed,
        IDirectRingPngSink sink, Func<Rectangle, Func<Rectangle, uint[], bool>, bool>? prepareCursor = null,
        Action? onTopologyReady = null)
    {
        long lockStart = Stopwatch.GetTimestamp();
        bool hookSystemEventsAfterLock = false;
        bool result;
        lock (SyncLock)
        {
            LinkWork work = _work = new LinkWork(MsSince(lockStart));
            try
            {
                result = TryCaptureToDirectRingPngCore(rect, out cancelRequest, out dxgiAcquireFailed, sink, prepareCursor, onTopologyReady, out hookSystemEventsAfterLock);
            }
            finally
            {
                Volatile.Write(ref _lastReadWork, work);
                _work = null;
            }
        }
        if (hookSystemEventsAfterLock)
        {
            EnsureSystemEventsHookedAsync();
        }
        return result;
    }

    private static long _rtTopo, _rtAcq, _rtBegin, _rtSlot0, _rtSlot12, _rtCursor, _rtMap0, _rtMapTotal, _rtReclaim, _rtUnmapCopy, _rtDrain, _rtFrozen, _rtEarlyUnmap, _rtFinalUnmap, _rtMarkDone;
    private static long _rtS05, _rtS06, _rtS07, _rtS08;
    private static long _rtQueueHelpers, _rtDibWaitG0, _rtDibWaitG1, _rtSlot2, _rtMapAhead;
    private static int _rtGroups, _rtBands, _rtSlotH, _rtSlot0Created;
    internal static long LastMarkCompletedEndTimestamp { get; private set; }

    internal static string GetLastRingTiming()
    {
        double f = 1000.0 / Stopwatch.Frequency;
        return $"g={_rtGroups} b={_rtBands} sh={_rtSlotH} newS0={_rtSlot0Created} | " +
               $"topo={_rtTopo * f:F2} acq={_rtAcq * f:F2} beg={_rtBegin * f:F2} s0={_rtSlot0 * f:F2} " +
               $"s12={_rtSlot12 * f:F2} cur={_rtCursor * f:F2} map0={_rtMap0 * f:F2} mapAll={_rtMapTotal * f:F2} " +
               $"recl={_rtReclaim * f:F2} ucopy={_rtUnmapCopy * f:F2} drain={_rtDrain * f:F2} frz={_rtFrozen * f:F2} | " +
               $"eunm={_rtEarlyUnmap * f:F2} funm={_rtFinalUnmap * f:F2} mk={_rtMarkDone * f:F2} | " +
               $"s05={_rtS05 * f:F2} s06={_rtS06 * f:F2} s07={_rtS07 * f:F2} s08={_rtS08 * f:F2} | " +
               $"qh={_rtQueueHelpers * f:F2} dw0={_rtDibWaitG0 * f:F2} dw1={_rtDibWaitG1 * f:F2} s2={_rtSlot2 * f:F2} ma={_rtMapAhead * f:F2}";
    }

    private static bool TryCaptureToDirectRingPngCore(Rectangle rect, out bool cancelRequest, out bool dxgiAcquireFailed,
        IDirectRingPngSink sink, Func<Rectangle, Func<Rectangle, uint[], bool>, bool>? prepareCursor, Action? onTopologyReady, out bool hookSystemEventsAfterLock)
    {
        long tEntry = Stopwatch.GetTimestamp();
        cancelRequest = false;
        dxgiAcquireFailed = false;
        hookSystemEventsAfterLock = false;
        _rtTopo = _rtAcq = _rtBegin = _rtSlot0 = _rtSlot12 = _rtCursor = _rtMap0 = _rtMapTotal = _rtReclaim = _rtUnmapCopy = _rtDrain = _rtFrozen = _rtEarlyUnmap = _rtFinalUnmap = _rtMarkDone = 0;
        _rtS05 = _rtS06 = _rtS07 = _rtS08 = 0;
        _rtQueueHelpers = _rtDibWaitG0 = _rtDibWaitG1 = _rtSlot2 = _rtMapAhead = 0;
        _rtGroups = _rtBands = _rtSlotH = _rtSlot0Created = 0;
        if (!OperatingSystem.IsWindows() || sink == null ||
            rect.Width <= 0 || rect.Height <= 0 || rect.Width > 16384 ||
            (long)rect.X + rect.Width > int.MaxValue || (long)rect.Y + rect.Height > int.MaxValue)
        {
            return false;
        }

        LastRefusal = "";
        long tS05 = Stopwatch.GetTimestamp();
        ResetCursorExtentLocked();
        _rtS05 = Stopwatch.GetTimestamp() - tS05;
        if (_shutdown || DeviceBeingMadeLocked()) return false;
        int generation = Volatile.Read(ref _generation);
        List<OutputSlot>? layoutOnFailure = null;
        bool anyTileCopied = false;
        try
        {
            bool topoOk = EnsureTopologyCoreLocked(out bool freshlyEnumerated, deferSystemEvents: true, out long s06Ticks, out long s07Ticks);
            _rtS06 = s06Ticks;
            _rtS07 = s07Ticks;
            if (!topoOk || _outputs.Count == 0)
            {
                LastRefusal = "no screens to duplicate";
                return false;
            }
            if (!freshlyEnumerated && Volatile.Read(ref _systemEventsState) == 0)
            {
                hookSystemEventsAfterLock = true;
            }

            List<OutputSlot> intersecting = FindIntersectingOutputsLocked(rect);
            if (intersecting.Count == 0) return false;
            long tS08 = Stopwatch.GetTimestamp();
            bool layoutOk = freshlyEnumerated
                ? GdiMonitorInventoryMatches(rect, intersecting)
                : LiveLayoutMatchesLocked(rect, intersecting);
            _rtS08 = Stopwatch.GetTimestamp() - tS08;
            if (!layoutOk)
            {
                LastRefusal = "screen layout changed";
                DisposeAllLocked();
                return false;
            }
            if (!AreDisjoint(rect, intersecting))
            {
                LastRefusal = "screens overlap";
                return false;
            }

            AdapterSession sharedAdapter = intersecting[0].Adapter;
            for (int i = 0; i < intersecting.Count; i++)
            {
                OutputSlot slot = intersecting[i];
                if (slot.IsHdr)
                {
                    LastRefusal = $"{slot.DeviceName} is in HDR";
                    return false;
                }
                if (!ReferenceEquals(slot.Adapter, sharedAdapter) ||
                    slot.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                {
                    return false;
                }
            }

            layoutOnFailure = intersecting;
            Rectangle[] sortedLocalMonitors = BuildSortedLocalMonitors(rect, intersecting);
            bool precreatedRingStagings = false;
            bool precreatedRingSlot0 = false;
            void PrepareDirectRingStagingsOnColdWait()
            {
                if (sortedLocalMonitors.Length > 0 &&
                    sink.TryComputeLayoutOnly(rect.Width, rect.Height, sortedLocalMonitors,
                        out int[] preBandRowStarts, out int[] preGroupBandStarts, out int preSlotHeight) &&
                    preBandRowStarts != null && preGroupBandStarts != null &&
                    preBandRowStarts.Length > 2 && preGroupBandStarts.Length > 1 &&
                    preSlotHeight > 0 && preSlotHeight <= 16384)
                {
                    int preGroups = preGroupBandStarts.Length - 1;
                    if (!sharedAdapter.HasDirectRingSlot(0, rect.Width, preSlotHeight))
                    {
                        precreatedRingSlot0 = true;
                    }
                    sharedAdapter.PrepareDirectRingSlotArray(rect.Width, preSlotHeight);
                    sharedAdapter.EnsureDirectRingSlot(0, rect.Width, preSlotHeight);
                    if (preGroups > 1)
                    {
                        sharedAdapter.EnsureDirectRingSlot(1, rect.Width, preSlotHeight);
                    }
                    precreatedRingStagings = true;
                }
            }

            long tPreAcq = Stopwatch.GetTimestamp();
            _rtTopo = tPreAcq - tEntry;
            onTopologyReady?.Invoke();
            if (!AcquireOutputsLocked(intersecting, ref anyTileCopied, PrepareDirectRingStagingsOnColdWait))
            {
                dxgiAcquireFailed = true;
                if (anyTileCopied && !FrozenLayoutMatchesLocked(rect, intersecting, generation, allowStaleFactoryGdiFallback: true))
                {
                    cancelRequest = true;
                    DisposeAllLocked();
                    return false;
                }

                foreach (OutputSlot slot in _outputs) slot.ReleaseTransient();
                if (precreatedRingStagings) sharedAdapter.ReleaseDirectRingStagings();
                return false;
            }

            _linkWanted = true;

            if (generation != Volatile.Read(ref _generation) || _factory == null || !_factory.IsCurrent || HasRemovedAdapterDeviceLocked())
            {
                LastRefusal = "screens changed during the capture";
                cancelRequest = !FrozenLayoutMatchesLocked(rect, intersecting, generation, allowStaleFactoryGdiFallback: true);
                DisposeAllLocked();
                return false;
            }

            if (sharedAdapter.Device == null || sharedAdapter.Context == null ||
                sharedAdapter.Device.DeviceRemovedReason.Failure)
            {
                DisposeAllLocked();
                return false;
            }

            long tPreBegin = Stopwatch.GetTimestamp();
            _rtAcq = tPreBegin - tPreAcq;
            if (sortedLocalMonitors.Length == 0 ||
                !sink.TryBeginWithLayout(rect.Width, rect.Height, sortedLocalMonitors, out int[] bandRowStarts, out int[] groupBandStarts, out int slotHeight))
            {
                if (precreatedRingStagings) sharedAdapter.ReleaseDirectRingStagings();
                return false;
            }
            if (bandRowStarts == null || groupBandStarts == null ||
                bandRowStarts.Length <= 2 || groupBandStarts.Length <= 1 || slotHeight <= 0 || slotHeight > 16384)
            {
                if (precreatedRingStagings) sharedAdapter.ReleaseDirectRingStagings();
                sink.Cancel();
                return false;
            }
            _rtBegin = Stopwatch.GetTimestamp() - tPreBegin;

            bool ReadPatchLocked(Rectangle patchWorld, uint[] destBgra)
            {
                if (patchWorld.Width <= 0 || patchWorld.Height <= 0 ||
                    destBgra == null || destBgra.Length < (long)patchWorld.Width * patchWorld.Height)
                {
                    return false;
                }

                int totalPx = checked(patchWorld.Width * patchWorld.Height);
                Array.Fill(destBgra, 0xFF000000u, 0, totalPx);

                if (sharedAdapter.Device == null || sharedAdapter.Context == null ||
                    sharedAdapter.Device.DeviceRemovedReason.Failure)
                {
                    return false;
                }

                ID3D11DeviceContext pCtx = sharedAdapter.Context;
                for (int i = 0; i < intersecting.Count; i++)
                {
                    OutputSlot slot = intersecting[i];
                    Rectangle inter = Rectangle.Intersect(patchWorld, slot.Bounds);
                    if (inter.Width <= 0 || inter.Height <= 0) continue;
                    if (slot.LastFrameTexture == null) return false;

                    int localX = inter.X - slot.Bounds.X;
                    int localY = inter.Y - slot.Bounds.Y;
                    Box srcBox = new(localX, localY, 0, localX + inter.Width, localY + inter.Height, 1);
                    ValidateBox(srcBox, slot.LastFrameTexture.Description);

                    bool transient = inter.Width > 512 || inter.Height > 512;
                    ID3D11Texture2D staging = transient
                        ? sharedAdapter.CreateTransientStagingTexture(inter.Width, inter.Height)
                        : sharedAdapter.EnsurePatchStagingTexture(inter.Width, inter.Height);
                    try
                    {
                        Box mappedBox = new(0, 0, 0, inter.Width, inter.Height, 1);
                        ValidateBox(mappedBox, staging.Description);
                        pCtx.CopySubresourceRegion(staging, 0, 0, 0, 0, slot.LastFrameTexture, 0, srcBox);
                        if (pCtx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mapped).Failure)
                        {
                            return false;
                        }
                        try
                        {
                            int pitch = checked((int)mapped.RowPitch);
                            if (mapped.DataPointer == IntPtr.Zero || pitch <= 0 || inter.Width * 4 > pitch ||
                                ((long)inter.Height - 1) * pitch + inter.Width * 4 > (long)staging.Description.Height * pitch)
                            {
                                return false;
                            }
                            int dstX = inter.X - patchWorld.X;
                            int dstY = inter.Y - patchWorld.Y;
                            byte* srcBase = (byte*)mapped.DataPointer;
                            for (int y = 0; y < inter.Height; y++)
                            {
                                uint* sRow = (uint*)(srcBase + (long)y * pitch);
                                int dOff = (dstY + y) * patchWorld.Width + dstX;
                                for (int x = 0; x < inter.Width; x++)
                                {
                                    destBgra[dOff + x] = sRow[x] | 0xFF000000u;
                                }
                            }
                        }
                        finally
                        {
                            pCtx.Unmap(staging, 0);
                        }
                    }
                    finally
                    {
                        if (transient) staging.Dispose();
                    }
                }
                return true;
            }

            if (!ReadbackOutputsToDirectRingLocked(rect, sharedAdapter, intersecting, sortedLocalMonitors, sink, bandRowStarts, groupBandStarts, slotHeight,
                    prepareCursor != null ? () => prepareCursor(rect, ReadPatchLocked) : null, precreatedRingSlot0))
            {
                sink.Cancel();
                return false;
            }

            long tPreFrozen = Stopwatch.GetTimestamp();
            if (!FrozenLayoutMatchesLocked(rect, intersecting, generation))
            {
                sink.Cancel();
                cancelRequest = true;
                DisposeAllLocked();
                return false;
            }
            _rtFrozen = Stopwatch.GetTimestamp() - tPreFrozen;

            long tPreMarkDone = Stopwatch.GetTimestamp();
            sink.MarkCompleted();
            long tPostMarkDone = Stopwatch.GetTimestamp();
            _rtMarkDone = tPostMarkDone - tPreMarkDone;
            LastMarkCompletedEndTimestamp = tPostMarkDone;
            return true;
        }
        catch (Exception ex)
        {
            sink.Cancel();
            if (anyTileCopied && layoutOnFailure != null && !cancelRequest)
            {
                cancelRequest = !FrozenLayoutMatchesLocked(rect, layoutOnFailure, generation, allowStaleFactoryGdiFallback: true);
            }
            LastRefusal = "error: " + ex.GetType().Name;
            DebugHelper.WriteException(ex, "DXGI direct ring capture failed.");
            DisposeAllLocked();
            return false;
        }
    }

    private static SKBitmap? TryCaptureToBitmapCore(Rectangle rect, out bool cancelRequest, IProgressivePngSink? progressivePng)
    {
        cancelRequest = false;
        if (!OperatingSystem.IsWindows() || rect.Width <= 0 || rect.Height <= 0 ||
            (long)rect.X + rect.Width > int.MaxValue || (long)rect.Y + rect.Height > int.MaxValue) return null;

        lock (SyncLock)
        {
            LastRefusal = "";
            ResetCursorExtentLocked();
            if (_shutdown || DeviceBeingMadeLocked()) return null;
            int generation = Volatile.Read(ref _generation);
            List<OutputSlot>? layoutOnFailure = null;
            bool anyTileCopied = false;
            try
            {
                if (!EnsureTopologyLocked(out bool freshlyEnumerated) || _outputs.Count == 0)
                {
                    LastRefusal = "no screens to duplicate";
                    return null;
                }

                List<OutputSlot> intersecting = FindIntersectingOutputsLocked(rect);
                if (freshlyEnumerated
                    ? !GdiMonitorInventoryMatches(rect, intersecting)
                    : !LiveLayoutMatchesLocked(rect, intersecting))
                {
                    LastRefusal = "screen layout changed";
                    DisposeAllLocked();
                    return null;
                }
                if (!AreDisjoint(rect, intersecting))
                {
                    LastRefusal = "screens overlap";
                    return null;
                }

                foreach (OutputSlot slot in intersecting)
                {
                    if (slot.IsHdr)
                    {
                        LastRefusal = $"{slot.DeviceName} is in HDR";
                        return null;
                    }
                }

                // ReleaseFrame can throw after a tile was copied but before acquisition returns.
                layoutOnFailure = intersecting;
                if (!AcquireOutputsLocked(intersecting, ref anyTileCopied))
                {
                    if (anyTileCopied && !FrozenLayoutMatchesLocked(rect, intersecting, generation, allowStaleFactoryGdiFallback: true))
                    {
                        cancelRequest = true;
                        DisposeAllLocked();
                        return null;
                    }

                    // An unsupported pointer or frame drops all pixel history but can keep the warm devices.
                    foreach (OutputSlot slot in _outputs) slot.ReleaseTransient();
                    return null;
                }

                _linkWanted = true;

                if (generation != Volatile.Read(ref _generation) || _factory == null || !_factory.IsCurrent || HasRemovedAdapterDeviceLocked())
                {
                    LastRefusal = "screens changed during the capture";
                    cancelRequest = !FrozenLayoutMatchesLocked(rect, intersecting, generation, allowStaleFactoryGdiFallback: true);
                    DisposeAllLocked();
                    return null;
                }

                SKBitmap? bitmap = ReadbackOutputsToBitmapLocked(rect, intersecting, progressivePng);
                try
                {
                    if (!FrozenLayoutMatchesLocked(rect, intersecting, generation))
                    {
                        cancelRequest = true;
                        DisposeAllLocked();
                        return null;
                    }

                    SKBitmap result = bitmap;
                    bitmap = null;
                    return result;
                }
                finally
                {
                    if (bitmap != null)
                    {
                        progressivePng?.CancelAndWait();
                        bitmap.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                if (anyTileCopied && layoutOnFailure != null && !cancelRequest)
                {
                    cancelRequest = !FrozenLayoutMatchesLocked(rect, layoutOnFailure, generation, allowStaleFactoryGdiFallback: true);
                }
                LastRefusal = "error: " + ex.GetType().Name;
                DebugHelper.WriteException(ex, "DXGI desktop capture failed.");
                DisposeAllLocked();
                return null;
            }
        }
    }

    /// <summary>
    /// Captures a frozen dual-texture GPU snapshot covering <paramref name="rect"/> without reading the full desktop to CPU.
    /// Each intersecting output produces one private immutable readback texture (never bound to ANGLE) and one distinct
    /// shared preview texture. Returns only after every contributing producer immediate context signals D3D11_QUERY_EVENT completion.
    /// </summary>
    internal static DxgiGpuDesktopSnapshot? TryCaptureGpuSnapshot(Rectangle rect, out bool cancelRequest)
    {
        long lockStart = Stopwatch.GetTimestamp();
        lock (SyncLock)
        {
            LinkWork work = _work = new LinkWork(MsSince(lockStart));
            try
            {
                return TryCaptureGpuSnapshotCore(rect, out cancelRequest);
            }
            finally
            {
                Volatile.Write(ref _lastReadWork, work);
                _work = null;
            }
        }
    }

    private static DxgiGpuDesktopSnapshot? TryCaptureGpuSnapshotCore(Rectangle rect, out bool cancelRequest)
    {
        cancelRequest = false;
        if (!OperatingSystem.IsWindows() || rect.Width <= 0 || rect.Height <= 0 ||
            (long)rect.X + rect.Width > int.MaxValue || (long)rect.Y + rect.Height > int.MaxValue) return null;

        lock (SyncLock)
        {
            LastRefusal = "";
            ResetCursorExtentLocked();
            if (_shutdown || DeviceBeingMadeLocked()) return null;
            int generation = Volatile.Read(ref _generation);
            List<OutputSlot>? layoutOnFailure = null;
            bool anyTileCopied = false;
            List<DxgiGpuOutputTile>? tiles = null;

            try
            {
                if (!EnsureTopologyLocked(out bool freshlyEnumerated) || _outputs.Count == 0)
                {
                    LastRefusal = "no screens to duplicate";
                    return null;
                }

                List<OutputSlot> intersecting = FindIntersectingOutputsLocked(rect);
                if (intersecting.Count == 0) return null;
                if (freshlyEnumerated
                    ? !GdiMonitorInventoryMatches(rect, intersecting)
                    : !LiveLayoutMatchesLocked(rect, intersecting))
                {
                    LastRefusal = "screen layout changed";
                    DisposeAllLocked();
                    return null;
                }
                if (!AreDisjoint(rect, intersecting))
                {
                    LastRefusal = "screens overlap";
                    return null;
                }

                foreach (OutputSlot slot in intersecting)
                {
                    if (slot.IsHdr)
                    {
                        LastRefusal = $"{slot.DeviceName} is in HDR";
                        return null;
                    }
                }

                layoutOnFailure = intersecting;
                if (!AcquireOutputsLocked(intersecting, ref anyTileCopied))
                {
                    if (anyTileCopied && !FrozenLayoutMatchesLocked(rect, intersecting, generation, allowStaleFactoryGdiFallback: true))
                    {
                        cancelRequest = true;
                        DisposeAllLocked();
                        return null;
                    }

                    foreach (OutputSlot slot in _outputs) slot.ReleaseTransient();
                    return null;
                }

                _linkWanted = true;
                if (generation != Volatile.Read(ref _generation) || _factory == null || !_factory.IsCurrent || HasRemovedAdapterDeviceLocked())
                {
                    LastRefusal = "screens changed during the capture";
                    cancelRequest = !FrozenLayoutMatchesLocked(rect, intersecting, generation, allowStaleFactoryGdiFallback: true);
                    DisposeAllLocked();
                    return null;
                }

                tiles = new List<DxgiGpuOutputTile>(intersecting.Count);
                HashSet<AdapterSession> producers = [];

                foreach (OutputSlot slot in intersecting)
                {
                    if (slot.LastFrameTexture == null || slot.Adapter.Device == null || slot.Adapter.Context == null)
                    {
                        throw new InvalidOperationException("Output texture unavailable for GPU snapshot.");
                    }

                    tiles.Add(CreateSnapshotTileLocked(slot.Adapter, slot.LastFrameTexture, slot.Bounds, slot.Rotation,
                        slot.TexWidth, slot.TexHeight));
                    producers.Add(slot.Adapter);
                }

                if (!SignalAndWaitProducerEventsLocked(producers))
                {
                    LastRefusal = "GPU copy did not finish in time";
                    DisposeTiles(tiles);
                    tiles = null;
                    cancelRequest = !FrozenLayoutMatchesLocked(rect, intersecting, generation, allowStaleFactoryGdiFallback: true);
                    DisposeAllLocked();
                    return null;
                }

                if (!FrozenLayoutMatchesLocked(rect, intersecting, generation))
                {
                    DisposeTiles(tiles);
                    tiles = null;
                    cancelRequest = true;
                    DisposeAllLocked();
                    return null;
                }

                List<DxgiGpuOutputTile> ownedTiles = tiles;
                tiles = null;
                return new DxgiGpuDesktopSnapshot(rect, ownedTiles);
            }
            catch (Exception ex)
            {
                DisposeTiles(tiles);
                if (anyTileCopied && layoutOnFailure != null && !cancelRequest)
                {
                    cancelRequest = !FrozenLayoutMatchesLocked(rect, layoutOnFailure, generation, allowStaleFactoryGdiFallback: true);
                }
                LastRefusal = "error: " + ex.GetType().Name;
                DebugHelper.WriteException(ex, "DXGI GPU snapshot capture failed.");
                DisposeAllLocked();
                return null;
            }
        }
    }

    /// <summary>
    /// Freezes one output: copies <paramref name="source"/> into a private readback texture and a separate shared
    /// preview texture. Both come from the adapter's pool of pairs that snapshots of the same size gave back in the
    /// last few seconds, so a back-to-back capture skips two texture allocations and a new NT handle per output; a pair
    /// is created only when none is free. The caller must signal and wait on the producer event before handing the tile
    /// to ANGLE.
    /// Caller holds <see cref="SyncLock"/>.
    /// </summary>
    internal static DxgiGpuOutputTile CreateSnapshotTileLocked(AdapterSession adapter, ID3D11Texture2D source,
        Rectangle bounds, ModeRotation rotation, int texWidth, int texHeight)
    {
        if (adapter.Device == null || adapter.Context == null)
        {
            throw new InvalidOperationException("Adapter device unavailable for GPU snapshot.");
        }

        if (!adapter.TryTakePooledTileTextures(texWidth, texHeight, out TileTextureSet? set))
        {
            ID3D11Texture2D readback = CreatePrivateReadbackTexture(adapter.Device, texWidth, texHeight);
            try
            {
                ID3D11Texture2D preview = CreateSharedPreviewTexture(adapter.Device, texWidth, texHeight,
                    out IntPtr handle, out bool isNt);
                set = new TileTextureSet(readback, preview, handle, isNt, texWidth, texHeight);
            }
            catch
            {
                readback.Dispose();
                throw;
            }
        }

        try
        {
            adapter.Context.CopyResource(set.Readback, source);
            adapter.Context.CopyResource(set.Preview, source);
            return new DxgiGpuOutputTile(adapter, set.Readback, set.Preview, set.PreviewHandle, set.IsNtHandle,
                bounds, rotation, texWidth, texHeight)
            {
                ReturnTexturesToPool = true
            };
        }
        catch
        {
            DisposeTileTextures(set);
            throw;
        }
    }

    internal static void DisposeTileTextures(TileTextureSet set)
    {
        if (set.IsNtHandle && set.PreviewHandle != IntPtr.Zero)
        {
            CloseHandle(set.PreviewHandle);
        }

        set.Preview.Dispose();
        set.Readback.Dispose();
    }

    /// <summary>
    /// One output's frozen texture pair, pooled per adapter between captures. A class, so List&lt;T&gt; uses the shared,
    /// precompiled reference-type code instead of a value-type instantiation the JIT would build on first use.
    /// </summary>
    internal sealed record TileTextureSet(ID3D11Texture2D Readback, ID3D11Texture2D Preview, IntPtr PreviewHandle,
        bool IsNtHandle, int Width, int Height);

    private static ID3D11Texture2D CreatePrivateReadbackTexture(ID3D11Device device, int width, int height)
    {
        Texture2DDescription desc = new()
        {
            Width = checked((uint)width),
            Height = checked((uint)height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };
        return device.CreateTexture2D(desc);
    }

    private static ID3D11Texture2D CreateSharedPreviewTexture(ID3D11Device device, int width, int height,
        out IntPtr sharedHandle, out bool isNtHandle)
    {
        // Prefer an unnamed, noninheritable least-access (Read) NT shared handle when supported.
        ID3D11Texture2D? ntTex = null;
        try
        {
            Texture2DDescription ntDesc = new()
            {
                Width = checked((uint)width),
                Height = checked((uint)height),
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.Shared | ResourceOptionFlags.SharedNTHandle
            };
            ntTex = device.CreateTexture2D(ntDesc);
            using IDXGIResource1 res1 = ntTex.QueryInterface<IDXGIResource1>();
            IntPtr h = res1.CreateSharedHandle(null, Vortice.DXGI.SharedResourceFlags.Read, null);
            if (h != IntPtr.Zero)
            {
                sharedHandle = h;
                isNtHandle = true;
                ID3D11Texture2D owned = ntTex;
                ntTex = null;
                return owned;
            }
        }
        catch
        {
            // Fall back to legacy shared handle below if the adapter/runtime rejects NT shared handles.
        }
        finally
        {
            ntTex?.Dispose();
        }

        Texture2DDescription legacyDesc = new()
        {
            Width = checked((uint)width),
            Height = checked((uint)height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.Shared
        };
        ID3D11Texture2D legacyTex = device.CreateTexture2D(legacyDesc);
        try
        {
            using IDXGIResource dxgiRes = legacyTex.QueryInterface<IDXGIResource>();
            IntPtr h = dxgiRes.SharedHandle;
            if (h == IntPtr.Zero)
            {
                throw new InvalidOperationException("Shared handle unavailable for DXGI preview texture.");
            }

            sharedHandle = h;
            isNtHandle = false;
            return legacyTex;
        }
        catch
        {
            legacyTex.Dispose();
            throw;
        }
    }

    private static bool SignalAndWaitProducerEventsLocked(IEnumerable<AdapterSession> producers)
    {
        List<(AdapterSession Adapter, ID3D11Query Query)> pending = [];
        foreach (AdapterSession adapter in producers)
        {
            if (adapter.Device == null || adapter.Context == null || adapter.Device.DeviceRemovedReason.Failure)
            {
                return false;
            }

            ID3D11Query query = adapter.EnsureEventQuery();
            adapter.Context.End(query);
            adapter.Context.Flush();
            pending.Add((adapter, query));
        }

        if (pending.Count == 0) return true;

        OnBeforeProducerEventWait?.Invoke();

        int timeoutMs = ProducerEventTimeoutOverrideMs > 0 ? ProducerEventTimeoutOverrideMs : ProducerEventTimeoutMs;
        long startTicks = Stopwatch.GetTimestamp();
        double ticksPerMs = Stopwatch.Frequency / 1000.0;
        long deadlineTicks = startTicks + (long)(timeoutMs * ticksPerMs);
        long spinOnlyDeadlineTicks = startTicks + (long)(0.25 * ticksPerMs);
        long yieldDeadlineTicks = Math.Min(deadlineTicks, startTicks + (long)(2.0 * ticksPerMs));

        while (pending.Count > 0)
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                (AdapterSession adapter, ID3D11Query query) = pending[i];
                if (adapter.Device == null || adapter.Context == null)
                {
                    return false;
                }

                int completed = 0;
                SharpGen.Runtime.Result hr;
                Func<bool?>? pollOverride = ProducerEventPollOverride;
                if (pollOverride != null)
                {
                    bool? overrideState = pollOverride();
                    if (overrideState == false)
                    {
                        hr = new SharpGen.Runtime.Result(1); // S_FALSE (pending)
                    }
                    else if (overrideState == null)
                    {
                        hr = new SharpGen.Runtime.Result(unchecked((int)0x887A0005)); // DXGI_ERROR_DEVICE_REMOVED
                    }
                    else
                    {
                        hr = adapter.Context.GetData(query, (IntPtr)(&completed), sizeof(int), AsyncGetDataFlags.DoNotFlush);
                    }
                }
                else
                {
                    hr = adapter.Context.GetData(query, (IntPtr)(&completed), sizeof(int), AsyncGetDataFlags.DoNotFlush);
                }
                if (hr.Failure)
                {
                    return false;
                }

                // Only S_OK (Code == 0) with BOOL TRUE marks that producer ready.
                if (hr.Code == 0 && completed != 0)
                {
                    Interlocked.Increment(ref _producerEventCompletionCount);
                    pending.RemoveAt(i);
                }
            }

            if (pending.Count == 0) return true;
            long now = Stopwatch.GetTimestamp();
            if (now >= deadlineTicks) return false;

            // GPU CopyResource finishes in 0.2-1.5 ms; spin, then yield, then poll every ~0.5 ms (a busy GPU, a game).
            if (now < spinOnlyDeadlineTicks)
            {
                Thread.SpinWait(64);
            }
            else if (now < yieldDeadlineTicks)
            {
                Thread.Yield();
            }
            else
            {
                SleepBrieflyLocked();
            }
        }

        return true;
    }

    private static void DisposeTiles(List<DxgiGpuOutputTile>? tiles)
    {
        if (tiles == null) return;
        foreach (DxgiGpuOutputTile tile in tiles)
        {
            tile.Dispose();
        }
    }

    internal static SKBitmap ReadGpuTilesSubrect(Rectangle virtualBounds, IReadOnlyList<DxgiGpuOutputTile> tiles, Rectangle localSubrect)
    {
        if (localSubrect.Width <= 0 || localSubrect.Height <= 0 ||
            localSubrect.X < 0 || localSubrect.Y < 0 ||
            (long)localSubrect.X + localSubrect.Width > virtualBounds.Width ||
            (long)localSubrect.Y + localSubrect.Height > virtualBounds.Height)
        {
            throw new ArgumentOutOfRangeException(nameof(localSubrect), "Requested sub-rectangle is outside snapshot bounds.");
        }

        Rectangle captureRect = new(
            checked(virtualBounds.X + localSubrect.X),
            checked(virtualBounds.Y + localSubrect.Y),
            localSubrect.Width,
            localSubrect.Height);

        if (!AreDisjointTiles(captureRect, tiles))
        {
            throw new InvalidOperationException("Frozen GPU snapshot tiles overlap inside the requested sub-rectangle.");
        }

        int width = captureRect.Width;
        int height = captureRect.Height;
        int stride = checked(width * 4);

        lock (SyncLock)
        {
            foreach (DxgiGpuOutputTile tile in tiles)
            {
                if (tile.IsDisposed) throw new ObjectDisposedException(nameof(DxgiGpuDesktopSnapshot));
            }

            int byteCount = checked(stride * height);
            SKBitmap bitmap = RentPooledBitmap(width, height, out IntPtr dstBaseInt);
            List<ID3D11Texture2D>? transientStagings = null;
            try
            {
                List<ReadbackJob> jobs = new(tiles.Count);
                List<Rectangle> coveredRects = new(tiles.Count);
                long coveredPixels = 0;
                ID3D11DeviceContext? lastFlushedCtx = null;
                int unFlushedOnLastCtx = 0;

                foreach (DxgiGpuOutputTile tile in tiles)
                {
                    Rectangle inter = Rectangle.Intersect(captureRect, tile.Bounds);
                    if (inter.Width <= 0 || inter.Height <= 0) continue;

                    if (tile.Adapter.Device == null || tile.Adapter.Context == null || tile.Adapter.Device.DeviceRemovedReason.Failure)
                    {
                        throw new InvalidOperationException("DXGI adapter device is unavailable for snapshot readback.");
                    }

                    int localX = inter.X - tile.Bounds.X;
                    int localY = inter.Y - tile.Bounds.Y;
                    Box srcBox = TransformDesktopRectToTextureBox(localX, localY, inter.Width, inter.Height,
                        tile.TexWidth, tile.TexHeight, tile.Rotation);

                    int boxW = srcBox.Right - srcBox.Left;
                    int boxH = srcBox.Bottom - srcBox.Top;
                    if (boxW <= 0 || boxH <= 0) continue;

                    ValidateBox(srcBox, tile.ReadbackTexture.Description);
                    ID3D11Texture2D staging;
                    if ((long)boxW * boxH <= MaxCachedSubrectStagingPixels)
                    {
                        staging = tile.Adapter.EnsureSubrectStagingTexture(jobs.Count, boxW, boxH);
                    }
                    else
                    {
                        // Avoid pinning a 30-50 MB full-desktop staging texture permanently in commit for one-off full readbacks.
                        staging = tile.Adapter.CreateTransientStagingTexture(boxW, boxH);
                        (transientStagings ??= []).Add(staging);
                    }
                    Box mappedBox = new(0, 0, 0, boxW, boxH, 1);
                    ValidateBox(mappedBox, staging.Description);

                    // Readback exclusively from the private immutable readback texture (never the ANGLE-bound preview texture).
                    ID3D11DeviceContext ctx = tile.Adapter.Context;
                    ctx.CopySubresourceRegion(staging, 0, 0, 0, 0, tile.ReadbackTexture, 0, srcBox);
                    Interlocked.Increment(ref _readbackTextureReadCount);
                    coveredPixels += (long)inter.Width * inter.Height;

                    int dstX = inter.X - captureRect.X;
                    int dstY = inter.Y - captureRect.Y;
                    coveredRects.Add(new Rectangle(dstX, dstY, inter.Width, inter.Height));
                    jobs.Add(new ReadbackJob(ctx, staging, mappedBox,
                        dstX, dstY,
                        inter.Width, inter.Height, tile.Rotation));

                    if (jobs.Count == 1)
                    {
                        ctx.Flush();
                        lastFlushedCtx = ctx;
                        unFlushedOnLastCtx = 0;
                    }
                    else if (!ReferenceEquals(ctx, lastFlushedCtx))
                    {
                        if (unFlushedOnLastCtx > 0) lastFlushedCtx?.Flush();
                        ctx.Flush();
                        lastFlushedCtx = ctx;
                        unFlushedOnLastCtx = 0;
                    }
                    else
                    {
                        unFlushedOnLastCtx++;
                    }
                }

                if (unFlushedOnLastCtx > 0) lastFlushedCtx?.Flush();

                // Tiles are already verified disjoint inside captureRect; fill only uncovered dead-corner rectangles.
                List<Rectangle>? uncoveredRects = coveredPixels < (long)width * height
                    ? ComputeUncoveredRectangles(width, height, coveredRects)
                    : null;
                ExecuteMappedReadbackJobs(jobs, uncoveredRects, dstBaseInt, stride, byteCount);

                bitmap.NotifyPixelsChanged();
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
            finally
            {
                if (transientStagings != null)
                {
                    foreach (ID3D11Texture2D tex in transientStagings)
                    {
                        tex.Dispose();
                    }
                }
            }
        }
    }

    internal static void ReadGpuTilesPixelPatch(Rectangle virtualBounds, IReadOnlyList<DxgiGpuOutputTile> tiles,
        int left, int top, int patchWidth, int patchHeight, Span<uint> destBgra)
    {
        if (patchWidth <= 0 || patchHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(patchWidth <= 0 ? nameof(patchWidth) : nameof(patchHeight),
                "Pixel patch dimensions must be positive.");
        }

        if (left < 0 || top < 0 ||
            (long)left + patchWidth > virtualBounds.Width ||
            (long)top + patchHeight > virtualBounds.Height ||
            (long)virtualBounds.X + left + patchWidth > int.MaxValue ||
            (long)virtualBounds.Y + top + patchHeight > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(left), "Requested pixel patch is outside snapshot bounds.");
        }

        if (destBgra.Length < checked((long)patchWidth * patchHeight))
        {
            throw new ArgumentException("Destination buffer is smaller than the requested pixel patch.", nameof(destBgra));
        }

        destBgra.Fill(0xFF000000u);
        Rectangle patchRect = new(checked(virtualBounds.X + left), checked(virtualBounds.Y + top), patchWidth, patchHeight);

        if (!AreDisjointTiles(patchRect, tiles))
        {
            throw new InvalidOperationException("Frozen GPU snapshot tiles overlap inside the requested pixel patch.");
        }

        int dstStride = checked(patchWidth * 4);
        int dstBytes = checked(dstStride * patchHeight);

        lock (SyncLock)
        {
            foreach (DxgiGpuOutputTile tile in tiles)
            {
                if (tile.IsDisposed) throw new ObjectDisposedException(nameof(DxgiGpuDesktopSnapshot));
            }

            foreach (DxgiGpuOutputTile tile in tiles)
            {
                Rectangle inter = Rectangle.Intersect(patchRect, tile.Bounds);
                if (inter.Width <= 0 || inter.Height <= 0) continue;

                if (tile.Adapter.Device == null || tile.Adapter.Context == null || tile.Adapter.Device.DeviceRemovedReason.Failure)
                {
                    throw new InvalidOperationException("DXGI adapter device is unavailable for pixel patch readback.");
                }

                int localX = inter.X - tile.Bounds.X;
                int localY = inter.Y - tile.Bounds.Y;
                Box srcBox = TransformDesktopRectToTextureBox(localX, localY, inter.Width, inter.Height,
                    tile.TexWidth, tile.TexHeight, tile.Rotation);
                int boxW = srcBox.Right - srcBox.Left;
                int boxH = srcBox.Bottom - srcBox.Top;
                if (boxW <= 0 || boxH <= 0) continue;

                ValidateBox(srcBox, tile.ReadbackTexture.Description);
                ID3D11Texture2D staging = tile.Adapter.EnsurePatchStagingTexture(boxW, boxH);
                Box mappedBox = new(0, 0, 0, boxW, boxH, 1);
                ValidateBox(mappedBox, staging.Description);

                ID3D11DeviceContext ctx = tile.Adapter.Context;
                ctx.CopySubresourceRegion(staging, 0, 0, 0, 0, tile.ReadbackTexture, 0, srcBox);
                Interlocked.Increment(ref _readbackTextureReadCount);

                if (ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mapped).Failure)
                {
                    throw new InvalidOperationException("Failed to map D3D11 staging texture for pixel patch readback.");
                }

                try
                {
                    fixed (uint* dstBase = destBgra)
                    {
                        ReadbackJob job = new(ctx, staging, mappedBox,
                            inter.X - patchRect.X, inter.Y - patchRect.Y,
                            inter.Width, inter.Height, tile.Rotation);
                        ValidateMapping(job, mapped, (IntPtr)dstBase, dstStride, dstBytes);
                        CopyRotatedSubrect(
                            (byte*)mapped.DataPointer, (int)mapped.RowPitch,
                            0, 0, boxW, boxH,
                            (byte*)dstBase, dstStride,
                            job.DstX, job.DstY,
                            tile.Rotation, parallel: false);
                    }
                }
                finally
                {
                    ctx.Unmap(staging, 0);
                }
            }
        }
    }

    internal static List<DxgiPreviewResource>? TryCreateReplacementPreviewResources(IReadOnlyList<DxgiGpuOutputTile> tiles)
    {
        lock (SyncLock)
        {
            List<DxgiPreviewResource> created = new(tiles.Count);
            HashSet<AdapterSession> producers = [];

            try
            {
                foreach (DxgiGpuOutputTile tile in tiles)
                {
                    if (tile.IsDisposed || tile.Adapter.Device == null || tile.Adapter.Context == null ||
                        tile.Adapter.Device.DeviceRemovedReason.Failure)
                    {
                        throw new InvalidOperationException("Snapshot tile or adapter unavailable for preview reimport.");
                    }

                    ID3D11Texture2D freshTex = CreateSharedPreviewTexture(tile.Adapter.Device, tile.TexWidth, tile.TexHeight,
                        out IntPtr freshHandle, out bool isNtHandle);
                    try
                    {
                        tile.Adapter.Context.CopyResource(freshTex, tile.ReadbackTexture);
                        producers.Add(tile.Adapter);
                        created.Add(new DxgiPreviewResource(tile.Adapter, freshTex, freshHandle, isNtHandle));
                    }
                    catch
                    {
                        if (isNtHandle && freshHandle != IntPtr.Zero) CloseHandle(freshHandle);
                        freshTex.Dispose();
                        throw;
                    }
                }

                if (!SignalAndWaitProducerEventsLocked(producers))
                {
                    foreach (DxgiPreviewResource res in created) res.Dispose();
                    return null;
                }

                return created;
            }
            catch (Exception ex)
            {
                foreach (DxgiPreviewResource res in created) res.Dispose();
                DebugHelper.WriteException(ex, "Replacement preview texture allocation failed.");
                return null;
            }
        }
    }

    internal static bool AreDisjointTiles(Rectangle rect, IReadOnlyList<DxgiGpuOutputTile> tiles)
    {
        for (int i = 0; i < tiles.Count; i++)
        {
            Rectangle part = Rectangle.Intersect(rect, tiles[i].Bounds);
            if (part.Width <= 0 || part.Height <= 0) continue;
            for (int j = 0; j < i; j++)
            {
                Rectangle overlap = Rectangle.Intersect(part, tiles[j].Bounds);
                if (overlap.Width > 0 && overlap.Height > 0) return false;
            }
        }
        return true;
    }

    internal static void CloseSharedNtHandle(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
        }
    }

    internal static void IncrementLiveSnapshotCount() => Interlocked.Increment(ref _liveSnapshotCount);
    internal static void DecrementLiveSnapshotCount() => Interlocked.Decrement(ref _liveSnapshotCount);

    /// <summary>
    /// Creates a tiny 16x16 hardware D3D11 shared-texture snapshot during startup prewarm so ANGLE's
    /// EGL/D3D11 interop and Skia texture shaders compile off-screen before the first user capture.
    /// </summary>
    internal static DxgiGpuDesktopSnapshot? TryCreateWarmupGpuSnapshot(Rectangle virtualBounds)
    {
        if (!OperatingSystem.IsWindows() || virtualBounds.Width <= 0 || virtualBounds.Height <= 0)
        {
            return null;
        }

        lock (SyncLock)
        {
            // As in WarmUpDevice: no screen read or device while the keeper is making one.
            if (_shutdown || _devicesBeingMade > 0) return null;

            try
            {
                if (!EnsureTopologyLocked(out _)) return null;

                OutputSlot? slot = _outputs.Find(o => !o.IsHdr);
                if (slot == null || !slot.Adapter.EnsureDevice()) return null;

                ID3D11Device device = slot.Adapter.Device!;
                int w = Math.Min(16, virtualBounds.Width);
                int h = Math.Min(16, virtualBounds.Height);
                ID3D11Texture2D? readback = null;
                ID3D11Texture2D? preview = null;
                IntPtr sharedHandle = IntPtr.Zero;
                bool isNt = false;
                try
                {
                    readback = CreatePrivateReadbackTexture(device, w, h);
                    preview = CreateSharedPreviewTexture(device, w, h, out sharedHandle, out isNt);
                    if (!SignalAndWaitProducerEventsLocked([slot.Adapter]))
                    {
                        if (isNt && sharedHandle != IntPtr.Zero) CloseSharedNtHandle(sharedHandle);
                        preview.Dispose();
                        readback.Dispose();
                        return null;
                    }

                    Rectangle tileBounds = new(virtualBounds.X, virtualBounds.Y, w, h);
                    DxgiGpuOutputTile tile = new(slot.Adapter, readback, preview, sharedHandle, isNt,
                        tileBounds, ModeRotation.Identity, w, h);
                    readback = null;
                    preview = null;
                    sharedHandle = IntPtr.Zero;
                    return new DxgiGpuDesktopSnapshot(virtualBounds, [tile]);
                }
                catch
                {
                    if (isNt && sharedHandle != IntPtr.Zero) CloseSharedNtHandle(sharedHandle);
                    preview?.Dispose();
                    readback?.Dispose();
                    return null;
                }
            }
            catch
            {
                return null;
            }
        }
    }

    private static int _trimIdleCount;
    internal static int TrimIdleCount => Volatile.Read(ref _trimIdleCount);
    private static int _retireTrimCount;
    internal static int RetireTrimCount => Volatile.Read(ref _retireTrimCount);

    // What the idle keeper did since _keeperCountsSince (see DescribeKeeperActivity). All written under SyncLock. The
    // per-screen counts are kept by screen name, not on the OutputSlot, so re-reading the screens does not drop them.
    private static int _keeperTicks, _keeperLinksMade, _keeperDevicesMade, _keeperDevicesUnused, _keeperLostLinks;
    // When the counts started: the clock time for the text, and a steady tick count for how long ago (a clock or
    // daylight-saving change does not bend it).
    private static DateTime _keeperCountsSince = DateTime.Now;
    private static long _keeperCountsSinceTicks = Environment.TickCount64;
    private static readonly Dictionary<string, KeeperScreenCounts> _keeperScreens = new(StringComparer.OrdinalIgnoreCase);

    private sealed class KeeperScreenCounts
    {
        // New frames the keeper took: copied into the cache, refused by the copy (unexpected format or size), or not
        // copied for protected content or a cursor that may be drawn in.
        public int Copied, Refused, Protected, Cursor;
    }

    private static KeeperScreenCounts KeeperCountsLocked(OutputSlot slot)
    {
        if (!_keeperScreens.TryGetValue(slot.DeviceName, out KeeperScreenCounts? counts))
        {
            counts = new KeeperScreenCounts();
            _keeperScreens[slot.DeviceName] = counts;
        }

        return counts;
    }

    // Adds one keeper tick's links and devices, once: RefreshLink calls it when the tick ends there, MakeDevicesOutsideLock
    // when the tick ends there (it adds to the same LinkWork). Caller holds SyncLock.
    private static void CountKeeperWorkLocked(LinkWork work)
    {
        _keeperLinksMade += work.Links;
        _keeperDevicesMade += work.Devices;
        _keeperDevicesUnused += work.UnusedDevices;
    }

    /// <summary>
    /// For the memory-growth log line: what the screen-link keeper did since the time it names (ticks that got past its
    /// guard, links and devices made, lost links, and per screen the new frames copied, refused by the copy, or not copied
    /// for protected content or the cursor), and the live GPU snapshots. Lists every screen read now, also one without
    /// new frames, and a screen that is gone once more, then drops it. Starts the counts again from now. Never waits for a
    /// capture: returns "busy" when one holds the lock, and then keeps the counts and their start time for the next call.
    /// </summary>
    public static string DescribeKeeperActivity()
    {
        if (!OperatingSystem.IsWindows()) return "";
        if (!Monitor.TryEnter(SyncLock)) return "busy (a capture or keeper tick holds the screen link; counts kept for the next line)";
        try
        {
            DateTime now = DateTime.Now;
            long nowTicks = Environment.TickCount64;
            foreach (OutputSlot slot in _outputs) KeeperCountsLocked(slot);
            List<string> parts =
            [
                $"since {_keeperCountsSince:HH:mm:ss} ({(nowTicks - _keeperCountsSinceTicks) / 60_000.0:0.0} min): " +
                    $"{_keeperTicks} keeper ticks that ran",
                IsLinkWanted ? "link wanted" : "link not wanted",
                $"{_keeperLinksMade} links made, {_keeperDevicesMade} devices made, {_keeperDevicesUnused} made but freed unused, " +
                    $"{_keeperLostLinks} links lost" + (_devicesBeingMade > 0 ? $", {_devicesBeingMade} devices being made" : "")
            ];

            List<string>? gone = null;
            foreach ((string screen, KeeperScreenCounts counts) in _keeperScreens)
            {
                OutputSlot? slot = _outputs.FirstOrDefault(s => string.Equals(s.DeviceName, screen, StringComparison.OrdinalIgnoreCase));
                parts.Add($"{screen}: {counts.Copied} frames copied, {counts.Refused} refused (format or size), " +
                    $"{counts.Protected} with protected content, {counts.Cursor} with the cursor drawn in, link " +
                    (slot == null ? "gone" : slot.Duplication != null ? "open" : "closed"));
                counts.Copied = counts.Refused = counts.Protected = counts.Cursor = 0;
                if (slot == null) (gone ??= []).Add(screen);
            }

            if (gone != null)
            {
                foreach (string screen in gone) _keeperScreens.Remove(screen);
            }

            parts.Add($"{Volatile.Read(ref _liveSnapshotCount)} live GPU snapshots");
            _keeperTicks = _keeperLinksMade = _keeperDevicesMade = _keeperDevicesUnused = _keeperLostLinks = 0;
            _keeperCountsSince = now;
            _keeperCountsSinceTicks = nowTicks;
            return string.Join("; ", parts);
        }
        finally
        {
            Monitor.Exit(SyncLock);
        }
    }

    /// <summary>
    /// Releases staging textures and pooled CPU buffers and trims idle D3D11 devices, keeping the warm devices themselves
    /// alive. The desktop duplications and their last-frame textures go too, unless <paramref name="keepLink"/>: then
    /// they stay open (after the first DXGI capture), so the next capture starts warm; ShareX closes them while a
    /// fullscreen app or game is in front (<see cref="ReleaseLink"/>), where an open duplication can cost it frame time.
    /// </summary>
    public static void TrimIdle(bool keepLink = false)
    {
        if (!OperatingSystem.IsWindows()) return;
        bool shouldHook = false;
        lock (SyncLock)
        {
            shouldHook = _topologyInitialized && !_shutdown;
            if (_shutdown || Volatile.Read(ref _liveSnapshotCount) > 0)
            {
                // Return after releasing lock; if topology was initialized and a snapshot is live, hook check still runs below.
                goto AfterLock;
            }

            _linkCloseCount++;
            ClearBufferPools();

            foreach (OutputSlot slot in _outputs)
            {
                if (keepLink && _linkWanted && slot.Duplication != null)
                {
                    // The link and its last frame stay, so the next capture starts warm; the CPU read-back textures go.
                    slot.ReleaseStaging();
                }
                else
                {
                    slot.ReleaseTransient();
                }
            }

            foreach (AdapterSession adapter in _adapters)
            {
                adapter.ReleaseTransientResourcesAndTrim();
            }

            Interlocked.Increment(ref _trimIdleCount);
        }

    AfterLock:
        if (shouldHook)
        {
            EnsureSystemEventsHookedAsync();
        }
    }

    /// <summary>
    /// Frees pooled snapshot tiles early in an idle release and flushes each capture context so <see cref="TrimIdle"/>'s
    /// later trim can retire their driver-side backing. Never blocks if a capture or keeper tick holds <see cref="SyncLock"/>.
    /// </summary>
    public static void ReleasePooledTilesForIdle()
    {
        if (!OperatingSystem.IsWindows() || !Monitor.TryEnter(SyncLock)) return;
        try
        {
            if (_shutdown || Volatile.Read(ref _liveSnapshotCount) > 0) return;
            foreach (AdapterSession adapter in _adapters)
            {
                adapter.ReleasePooledTilesAndFlush();
            }
        }
        finally
        {
            Monitor.Exit(SyncLock);
        }
    }

    internal enum RetireIdleTrimOutcome
    {
        Trimmed,
        NoAdapters,
        Shutdown,
        LockBusy,
        LiveSnapshot,
        DeviceBeingMade,
    }

    /// <summary>
    /// Runs a deferred Flush + <c>IDXGIDevice3.Trim()</c> on each capture adapter after <see cref="TrimIdle"/> so the
    /// graphics driver retires system-memory backing of recently released snapshot tiles. Never blocks if another thread
    /// holds <see cref="SyncLock"/>, and skips while a snapshot is live or a device is being built.
    /// </summary>
    public static void RetireIdleTrim()
    {
        RetireIdleTrimOutcome outcome = TryRetireIdleTrim();
        if (outcome is RetireIdleTrimOutcome.LockBusy
            or RetireIdleTrimOutcome.LiveSnapshot
            or RetireIdleTrimOutcome.DeviceBeingMade)
        {
            DebugHelper.WriteLine($"DXGI deferred idle trim skipped ({outcome}).");
        }
    }

    /// <summary>
    /// Non-blocking deferred Flush + <c>IDXGIDevice3.Trim()</c> on each capture adapter after <see cref="TrimIdle"/>.
    /// Returns <see cref="RetireIdleTrimOutcome.LockBusy"/> when <see cref="SyncLock"/> is momentarily held (such as by
    /// the 1 Hz screen-link keeper) so async callers can retry once off the blocking UI path. Increments
    /// <see cref="RetireTrimCount"/> only when at least one adapter actually executed <c>FlushAndTrim</c>.
    /// </summary>
    internal static RetireIdleTrimOutcome TryRetireIdleTrim()
    {
        if (!OperatingSystem.IsWindows()) return RetireIdleTrimOutcome.NoAdapters;
        if (Volatile.Read(ref _shutdown)) return RetireIdleTrimOutcome.Shutdown;
        if (!Monitor.TryEnter(SyncLock)) return RetireIdleTrimOutcome.LockBusy;

        try
        {
            if (_shutdown) return RetireIdleTrimOutcome.Shutdown;
            if (Volatile.Read(ref _liveSnapshotCount) > 0) return RetireIdleTrimOutcome.LiveSnapshot;
            if (_devicesBeingMade > 0) return RetireIdleTrimOutcome.DeviceBeingMade;

            bool anyTrimmed = false;
            foreach (AdapterSession adapter in _adapters)
            {
                anyTrimmed |= adapter.FlushAndTrim();
            }

            if (anyTrimmed)
            {
                Interlocked.Increment(ref _retireTrimCount);
                return RetireIdleTrimOutcome.Trimmed;
            }

            return RetireIdleTrimOutcome.NoAdapters;
        }
        finally
        {
            Monitor.Exit(SyncLock);
        }
    }

    /// <summary>
    /// Closes the screen links kept open across idle (a fullscreen app or game came to the front, where an open link
    /// can cost frame time). Skips when a capture holds the lock; the next call tries again.
    /// </summary>
    public static void ReleaseLink()
    {
        if (!OperatingSystem.IsWindows() || !Monitor.TryEnter(SyncLock)) return;
        try
        {
            if (_shutdown) return;
            _linkCloseCount++;
            bool released = false;
            foreach (OutputSlot slot in _outputs)
            {
                if (slot.Duplication != null || slot.LastFrameTexture != null)
                {
                    slot.ReleaseTransient();
                    released = true;
                }
            }

            // Direct3D frees released textures only when the device context is flushed; without this the link's memory
            // (~75 MB in ShareX and ~47 MB in dwm on two screens) stayed allocated through the whole game, until the
            // next capture.
            if (!released) return;
            if (Volatile.Read(ref _liveSnapshotCount) == 0)
            {
                foreach (AdapterSession adapter in _adapters) adapter.ReleaseTransientResourcesAndTrim();
            }
            else
            {
                FlushAdaptersLocked();
            }
        }
        finally
        {
            Monitor.Exit(SyncLock);
        }
    }

    private static void FlushAdaptersLocked()
    {
        foreach (AdapterSession adapter in _adapters)
        {
            try
            {
                adapter.Context?.Flush();
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "Flushing a capture device failed.");
            }
        }
    }

    /// <summary>
    /// Keeps the screen links usable while ShareX is idle (called about once a second): takes a new frame into each
    /// output's last-frame cache, so a capture of a screen that has not changed since still has its picture, and
    /// replaces a link Windows dropped (lock screen, UAC prompt, display change), re-reading the screen layout first if
    /// it changed. Does nothing before the first capture DXGI served, and skips when a capture holds the lock.
    /// A graphics device it needs is made outside the lock (D3D11CreateDevice once took 2.5 s here, and a capture or
    /// exit arriving then waited for all of it); every capture meanwhile goes to GDI without calling into a graphics card,
    /// and another tick does nothing (it neither reads the screens again nor makes a second device): the first tick after
    /// the build does that.
    /// </summary>
    public static void RefreshLink()
    {
        if (!OperatingSystem.IsWindows() || !Monitor.TryEnter(SyncLock)) return;
        long tickStart = Stopwatch.GetTimestamp();
        LinkWork work = _work = new LinkWork(0);
        List<AdapterSession>? devicesToMake = null;
        int closeCount = 0;
        try
        {
            if (_shutdown || !_linkWanted || _devicesBeingMade > 0) return;
            _keeperTicks++;
            ResetCursorExtentLocked();
            bool retryAllowed = Stopwatch.GetTimestamp() >= Volatile.Read(ref _linkRetryAfter);
            if (ScreensChangedSinceReadLocked())
            {
                if (!retryAllowed) return;
                if (!EnsureTopologyLocked(out _))
                {
                    DelayLinkRetry();
                    return;
                }
            }

            RefreshSlotsLocked(retryAllowed, ref devicesToMake);
            closeCount = _linkCloseCount;
        }
        catch (Exception ex)
        {
            // First, so a failure in the clean-up below cannot leave an adapter marked (every capture would go to GDI).
            ForgetDevicesToMakeLocked(ref devicesToMake);
            KeeperFailedLocked(ex);
        }
        finally
        {
            // A tick that hands devices to MakeDevicesOutsideLock goes on there (with this same LinkWork): counted there.
            if (devicesToMake == null) CountKeeperWorkLocked(work);
            _work = null;
            Monitor.Exit(SyncLock);
        }

        if (devicesToMake != null)
        {
            MakeDevicesOutsideLock(devicesToMake, work, closeCount);
        }

        // After an unlock, a screen change, a screen waking or a fullscreen app closing: one line, so a slow capture can
        // be matched to it.
        if (work.RebuiltAnything)
        {
            DebugHelper.WriteLine($"Screen link renewed while idle in {MsSince(tickStart):0.0} ms: {work.Describe()}.");
        }
    }

    // A screen change Windows announced, or a graphics adapter change that comes without one (a remote session, seen as a
    // factory that is no longer current, or a removed D3D11 device whose factory stayed current), since the screens were
    // last read. Caller holds SyncLock.
    private static bool ScreensChangedSinceReadLocked() =>
        !_topologyInitialized || Volatile.Read(ref _generation) != _topologyGeneration ||
        _factory?.IsCurrent == false || HasRemovedAdapterDeviceLocked();

    private static bool HasRemovedAdapterDeviceLocked()
    {
        for (int i = 0; i < _adapters.Count; i++)
        {
            AdapterSession session = _adapters[i];
            if (session.IsReleased) continue;
            ID3D11Device? device = session.Device;
            if (device == null) continue;
            try
            {
                if (device.DeviceRemovedReason.Failure)
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or ObjectDisposedException or NullReferenceException)
            {
                return true;
            }
        }

        return false;
    }

    // The keeper's pass over the screens: opens a missing link (when a retry is allowed) and takes each link's new frame.
    // A screen whose adapter has no device yet is skipped, and its adapter is marked, kept alive and added to
    // devicesToMake, for MakeDevicesOutsideLock. With linksOnlyFor (MakeDevicesOutsideLock's second pass), only the
    // screens of those adapters are visited (their links made and first frames taken; other screens' frames were taken
    // in the first pass), and no adapter is marked. Caller holds SyncLock.
    private static void RefreshSlotsLocked(bool retryAllowed, ref List<AdapterSession>? devicesToMake,
        List<AdapterSession>? linksOnlyFor = null)
    {
        bool gpuWorkQueued = false;
        foreach (OutputSlot slot in _outputs)
        {
            if (slot.IsHdr || (linksOnlyFor != null && !linksOnlyFor.Contains(slot.Adapter))) continue;
            if (slot.Duplication == null)
            {
                if (!retryAllowed) continue;
                AdapterSession adapter = slot.Adapter;
                if (adapter.Device == null || adapter.Context == null)
                {
                    // Made outside the lock, then this screen's link is made (MakeDevicesOutsideLock).
                    if (linksOnlyFor == null && !adapter.DeviceBeingMade)
                    {
                        adapter.MarkDeviceBeingMade();
                        adapter.Retain();
                        (devicesToMake ??= []).Add(adapter);
                    }
                    continue;
                }

                bool created;
                try
                {
                    created = TryCreateDuplicationLocked(slot);
                }
                catch (SharpGen.Runtime.SharpGenException)
                {
                    created = false;
                }

                if (!created)
                {
                    // Windows refuses links while the lock screen or a UAC prompt is up, or the screens are off.
                    slot.ReleaseDuplication();
                    DelayLinkRetry();
                    continue;
                }
            }

            gpuWorkQueued |= RefreshSlotLocked(slot);
        }

        // Run the frame copy now, while idle, rather than at the next capture; a dropped link's memory goes too.
        if (gpuWorkQueued) FlushAdaptersLocked();
    }

    // Makes the marked adapters' devices with SyncLock free, so a capture or Shutdown arriving meanwhile does not wait for
    // D3D11CreateDevice; then, under the lock again, hands each device to its adapter (or frees it, when ShareX is closing;
    // nothing reads the screens again while a build runs) and makes the links, unless something closed the links meanwhile
    // (a fullscreen app in front, an idle release) or the screens changed: the next tick does that.
    private static void MakeDevicesOutsideLock(List<AdapterSession> adapters, LinkWork work, int closeCount)
    {
        var made = new (ID3D11Device? Device, ID3D11DeviceContext? Context, double Ms)[adapters.Count];
        for (int i = 0; i < adapters.Count; i++)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                // The session was retained under the lock, so its adapter stays alive even if Shutdown frees the adapters.
                if (AdapterSession.TryCreateDevice(adapters[i].Adapter, out ID3D11Device? device, out ID3D11DeviceContext? context))
                {
                    made[i] = (device, context, MsSince(start));
                }
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "Making a capture device while idle failed.");
            }
        }

        lock (SyncLock)
        {
            _work = work;
            // First, so no adapter can stay marked (every capture would go to GDI for good) whatever fails below.
            foreach (AdapterSession adapter in adapters) adapter.ClearDeviceBeingMade();
            try
            {
                List<AdapterSession>? adopted = null;
                bool anyFailed = false;
                for (int i = 0; i < adapters.Count; i++)
                {
                    AdapterSession adapter = adapters[i];
                    (ID3D11Device? device, ID3D11DeviceContext? context, double ms) = made[i];
                    if (device == null || context == null)
                    {
                        anyFailed = true;
                    }
                    else if (!_shutdown && _adapters.Contains(adapter) && adapter.TryAdoptDevice(device, context))
                    {
                        made[i] = default; // the adapter owns it now
                        (adopted ??= []).Add(adapter);
                        work.Devices++;
                        work.DevicesMs += ms;
                    }
                }

                if (anyFailed) DelayLinkRetry();
                // The links of the adopted adapters' screens, which the first pass skipped. Not when the screens changed
                // during the build (the next tick reads them again), and no other screen's link: one that failed in the
                // first pass waits for its retry delay.
                if (adopted != null && !_shutdown && _linkWanted && _linkCloseCount == closeCount && !ScreensChangedSinceReadLocked())
                {
                    List<AdapterSession>? none = null;
                    ResetCursorExtentLocked();
                    RefreshSlotsLocked(retryAllowed: true, ref none, linksOnlyFor: adopted);
                }
            }
            catch (Exception ex)
            {
                KeeperFailedLocked(ex);
            }
            finally
            {
                // Every adapter is let go and every device no adapter took is freed, even when one of them throws.
                for (int i = 0; i < adapters.Count; i++)
                {
                    if (made[i].Device != null)
                    {
                        work.UnusedDevices++;
                        work.UnusedDevicesMs += made[i].Ms;
                    }
                    DisposeQuietly(made[i].Context);
                    DisposeQuietly(made[i].Device);
                    ReleaseQuietly(adapters[i]);
                }
                CountKeeperWorkLocked(work);
                _work = null;
            }
        }
    }

    private static void DisposeQuietly(IDisposable? item)
    {
        try
        {
            item?.Dispose();
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Freeing a capture device the keeper made failed.");
        }
    }

    private static void ReleaseQuietly(AdapterSession adapter)
    {
        try
        {
            adapter.Release();
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Letting go of a graphics adapter failed.");
        }
    }

    // Drops every screen's link and cached picture after a failed keeper tick. The retry delay comes first and each
    // screen's release is caught on its own, so a release that throws neither skips the delay nor the other screens,
    // and nothing leaves the timer callback. Caller holds SyncLock.
    private static void KeeperFailedLocked(Exception ex)
    {
        DelayLinkRetry();
        DebugHelper.WriteException(ex, "Keeping the screen link open failed.");
        foreach (OutputSlot slot in _outputs)
        {
            try
            {
                slot.ReleaseTransient();
            }
            catch (Exception releaseEx)
            {
                DebugHelper.WriteException(releaseEx, "Closing a screen link after a keeper failure failed.");
            }
        }
        FlushAdaptersLocked();
    }

    // Undoes RefreshSlotsLocked's marks when the keeper failed before making the devices. Caller holds SyncLock.
    private static void ForgetDevicesToMakeLocked(ref List<AdapterSession>? adapters)
    {
        if (adapters == null) return;
        foreach (AdapterSession adapter in adapters) adapter.ClearDeviceBeingMade();
        foreach (AdapterSession adapter in adapters) ReleaseQuietly(adapter);
        adapters = null;
    }

    private static void DelayLinkRetry()
    {
        long now = Stopwatch.GetTimestamp();
        int delayMs = now < Volatile.Read(ref _fastRetryUntil) ? LinkRetryAfterReturnMilliseconds : LinkRetryMilliseconds;
        Volatile.Write(ref _linkRetryAfter, now + delayMs * Stopwatch.Frequency / 1000);
    }

    // One non-blocking look at an output's link. A frame that changed the picture replaces the cache; one that cannot be
    // kept (protected content, a cursor that may be drawn into it) makes the cache stale, so the next capture waits for a
    // fresh frame instead of showing an old one. Returns whether it took a new frame (copied or refused) or dropped the
    // link, so the caller flushes. Caller holds SyncLock.
    private static bool RefreshSlotLocked(OutputSlot slot)
    {
        IDXGIOutputDuplication duplication = slot.Duplication!;
        var result = duplication.AcquireNextFrame(0, out OutduplFrameInfo info, out IDXGIResource resource);
        if (result.Code == DXGI_ERROR_WAIT_TIMEOUT)
        {
            return false;
        }

        if (result.Code == DXGI_ERROR_ACCESS_LOST)
        {
            // The last picture is from before the switch and will not be used: its graphics memory goes now, not after
            // the lock screen or UAC prompt is gone.
            _keeperLostLinks++;
            slot.ReleaseTransient();
            return true;
        }

        result.CheckError();
        try
        {
            using (resource)
            {
                if (info.LastMouseUpdateTime != 0)
                {
                    slot.HasPointerState = true;
                    slot.SeparatePointerVisible = info.PointerPosition.Visible;
                }

                if (info.LastPresentTime == 0)
                {
                    return false;
                }

                bool cursorMayBeDrawnIn = TryQueryCursorMayBeOnOutput(slot.Bounds) &&
                    (!slot.HasPointerState || !slot.SeparatePointerVisible);
                KeeperScreenCounts counts = KeeperCountsLocked(slot);
                bool copied = false;
                if (info.ProtectedContentMaskedOut)
                {
                    counts.Protected++;
                }
                else if (cursorMayBeDrawnIn)
                {
                    counts.Cursor++;
                }
                else
                {
                    copied = CopyDesktopResourceToCacheLocked(slot, resource);
                    if (copied) counts.Copied++;
                    else counts.Refused++;
                }

                slot.HasInitialFrame = copied;
                return true;
            }
        }
        finally
        {
            duplication.ReleaseFrame().CheckError();
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    /// <summary>Releases all DXGI/D3D11 devices and buffers on application shutdown.</summary>
    public static void Shutdown()
    {
        if (!OperatingSystem.IsWindows()) return;
        bool detachSystemEvents;
        lock (SyncLock)
        {
            Volatile.Write(ref _shutdown, true);
            _cachedDpiGeneration = -1;
            ClearBufferPools();
            if (_processExitHooked)
            {
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                _processExitHooked = false;
            }
            // State 2 -> 3: Shutdown detaches below (outside SyncLock).
            // State 1 -> 3: SubscribeSystemEventsWorker sees _shutdown / CAS!=1 under SyncLock and detaches itself.
            detachSystemEvents = Interlocked.Exchange(ref _systemEventsState, 3) == 2;
            DisposeAllLocked();
            if (_producerPollTimer != IntPtr.Zero && _producerPollTimer != new IntPtr(-1))
            {
                CloseHandle(_producerPollTimer);
            }
            _producerPollTimer = IntPtr.Zero;
        }
        if (detachSystemEvents)
        {
            DetachSystemEventsQuietly(session: true, power: true, display: true);
        }
        ReleaseUnclaimedPrestartHook?.Invoke();
    }

    private static int _generation;
    internal static int DisplayGeneration => Volatile.Read(ref _generation);
    private static int _topologyGeneration;
    private static bool _processExitHooked; // guarded by SyncLock
    // 0 = unsubscribed, 1 = async subscribing in flight, 2 = subscribed, 3 = shutdown (terminal)
    private static int _systemEventsState;
    private static long _topoBiasedMs;
    private static ulong _topoUnbiased100ns;
    private static bool _hasTopoTimeStamp;
    private const long MissedResumeThresholdMs = 1000;

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

    internal static bool HasMissedResumeDrift(
        bool hasTopoTimeStamp, long topoBiasedMs, ulong topoUnbiased100ns,
        bool querySucceeded, long nowBiasedMs, ulong nowUnbiased100ns)
    {
        if (!hasTopoTimeStamp || !querySucceeded || nowUnbiased100ns < topoUnbiased100ns)
        {
            return true;
        }

        long biasedElapsedMs = nowBiasedMs - topoBiasedMs;
        long unbiasedElapsedMs = (long)((nowUnbiased100ns - topoUnbiased100ns) / 10_000UL);
        return biasedElapsedMs - unbiasedElapsedMs >= MissedResumeThresholdMs;
    }

    public static void EnsureSystemEventsHookedAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (Volatile.Read(ref _shutdown)) return;
        if (Interlocked.CompareExchange(ref _systemEventsState, 1, 0) != 0) return;

        bool queued = false;
        try
        {
            queued = ThreadPool.UnsafeQueueUserWorkItem(
                static _ => SubscribeSystemEventsWorker(), (object?)null, preferLocal: false);
        }
        catch
        {
            queued = false;
        }

        if (!queued)
        {
            Interlocked.CompareExchange(ref _systemEventsState, 0, 1);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SubscribeSystemEventsWorker()
    {
        if (Volatile.Read(ref _shutdown))
        {
            Interlocked.CompareExchange(ref _systemEventsState, 0, 1);
            return;
        }

        bool hookedSession = false, hookedPower = false, hookedDisplay = false;
        try
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
            hookedSession = true;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            hookedPower = true;
            SystemEvents.DisplaySettingsChanged += Invalidate;
            hookedDisplay = true;
        }
        catch
        {
            DetachSystemEventsQuietly(hookedSession, hookedPower, hookedDisplay);
            Interlocked.CompareExchange(ref _systemEventsState, 0, 1);
            return;
        }

        bool mustUnsubscribe = false;
        lock (SyncLock)
        {
            if (_shutdown || Interlocked.CompareExchange(ref _systemEventsState, 2, 1) != 1)
            {
                mustUnsubscribe = true;
            }
            else
            {
                _cachedDpiGeneration = -1;
                if (_topologyInitialized)
                {
                    bool queryOk = QueryUnbiasedInterruptTime(out ulong nowUnbiased100ns);
                    bool missedResume = HasMissedResumeDrift(
                        _hasTopoTimeStamp, _topoBiasedMs, _topoUnbiased100ns,
                        queryOk, Environment.TickCount64, nowUnbiased100ns);

                    if (missedResume || _factory == null || !_factory.IsCurrent || HasRemovedAdapterDeviceLocked())
                    {
                        Interlocked.Increment(ref _generation);
                    }
                }
            }
        }

        if (mustUnsubscribe)
        {
            DetachSystemEventsQuietly(hookedSession, hookedPower, hookedDisplay);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DetachSystemEventsQuietly(bool session, bool power, bool display)
    {
        if (session) { try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { } }
        if (power) { try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { } }
        if (display) { try { SystemEvents.DisplaySettingsChanged -= Invalidate; } catch { } }
    }

    // A screen was added, removed, moved or changed mode: the screens are read again (and every device made again).
    private static void Invalidate(object? sender, EventArgs args) => Interlocked.Increment(ref _generation);

    // Only a resume from sleep can leave the devices unusable; a battery or power-source change (StatusChange) says nothing
    // about the screens, so it no longer throws the kept link and every device away.
    private static void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume) Interlocked.Increment(ref _generation);
    }

    // Locking and unlocking change neither the screens nor the devices: Windows drops the links (reported as lost and
    // replaced), so nothing else is thrown away; before, every lock and unlock made the next capture or keeper tick read
    // the screens and make every device again. Coming back retries a refused link at once (see NoteUserReturn). A remote
    // or console switch that changes the graphics adapters shows as a factory that is no longer current.
    private static void OnSessionSwitch(object? sender, SessionSwitchEventArgs args)
    {
        if (args.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon or
            SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            NoteUserReturn();
        }
    }

    private static void OnProcessExit(object? sender, EventArgs args) => Shutdown();

    // Isolated NoInlining helper so R2R fixup of EnsureTopologyLocked never eagerly loads Microsoft.Win32.SystemEvents.dll
    // when deferSystemEvents is true on cold Shot #1.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SubscribeSystemEventsSyncLocked(out long s06Ticks)
    {
        long tS06 = Stopwatch.GetTimestamp();
        try
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += Invalidate;
        }
        catch
        {
            DetachSystemEventsQuietly(session: true, power: true, display: true);
            Interlocked.CompareExchange(ref _systemEventsState, 0, 2);
            throw;
        }
        s06Ticks = Stopwatch.GetTimestamp() - tS06;
        _cachedDpiGeneration = -1;
        if (_topologyInitialized)
        {
            bool queryOk = QueryUnbiasedInterruptTime(out ulong nowUnbiased100ns);
            if (HasMissedResumeDrift(
                _hasTopoTimeStamp, _topoBiasedMs, _topoUnbiased100ns,
                queryOk, Environment.TickCount64, nowUnbiased100ns))
            {
                Interlocked.Increment(ref _generation);
            }
        }
    }

    private static bool EnsureTopologyLocked(out bool freshlyEnumerated) =>
        EnsureTopologyCoreLocked(out freshlyEnumerated, deferSystemEvents: false, out _, out _);

    private static bool EnsureTopologyCoreLocked(out bool freshlyEnumerated, bool deferSystemEvents, out long s06Ticks, out long s07Ticks)
    {
        freshlyEnumerated = false;
        s06Ticks = 0;
        s07Ticks = 0;
        if (_shutdown) return false;

        if (!_processExitHooked)
        {
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _processExitHooked = true;
        }

        if (!deferSystemEvents && Interlocked.CompareExchange(ref _systemEventsState, 2, 0) == 0)
        {
            SubscribeSystemEventsSyncLocked(out s06Ticks);
        }
        if (_topologyInitialized && Volatile.Read(ref _systemEventsState) != 2)
        {
            bool queryOk = QueryUnbiasedInterruptTime(out ulong nowUnbiased100ns);
            if (HasMissedResumeDrift(
                _hasTopoTimeStamp, _topoBiasedMs, _topoUnbiased100ns,
                queryOk, Environment.TickCount64, nowUnbiased100ns))
            {
                Interlocked.Increment(ref _generation);
            }
        }
        int generation = Volatile.Read(ref _generation);
        if (generation == _topologyGeneration && _topologyInitialized &&
            _factory != null && _factory.IsCurrent && !HasRemovedAdapterDeviceLocked())
        {
            return true;
        }

        long readStart = Stopwatch.GetTimestamp();
        DisposeAllLocked();
        freshlyEnumerated = true;
        if (_work is { } work)
        {
            work.ScreensRead = true;
        }

        _factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint ai = 0; ; ai++)
        {
            var adapterResult = _factory.EnumAdapters1(ai, out IDXGIAdapter1 adapter);
            if (adapterResult.Code == DXGI_ERROR_NOT_FOUND) break;
            adapterResult.CheckError();
            AdapterSession session = new(adapter);
            _adapters.Add(session);

            for (uint oi = 0; ; oi++)
            {
                var outputResult = adapter.EnumOutputs(oi, out IDXGIOutput output);
                if (outputResult.Code == DXGI_ERROR_NOT_FOUND) break;
                outputResult.CheckError();
                using (output)
                {
                    OutputDescription desc = output.Description;
                    if (!desc.AttachedToDesktop) continue;

                    Rectangle bounds = Rectangle.FromLTRB(
                        desc.DesktopCoordinates.Left,
                        desc.DesktopCoordinates.Top,
                        desc.DesktopCoordinates.Right,
                        desc.DesktopCoordinates.Bottom);
                    if (bounds.Width <= 0 || bounds.Height <= 0) continue;

                    bool isHdr = true;
                    try
                    {
                        using IDXGIOutput6 output6 = FastQueryOutput6Hook is { } fastOutput6
                            ? fastOutput6(output)
                            : output.QueryInterface<IDXGIOutput6>();
                        ColorSpaceType cs = output6.Description1.ColorSpace;
                        isHdr = cs == ColorSpaceType.RgbFullG2084NoneP2020 || cs == ColorSpaceType.RgbFullG10NoneP709;
                    }
                    catch (SharpGen.Runtime.SharpGenException)
                    {
                        // Unknown color space takes the stock capture path.
                    }

                    bool rotated90 = desc.Rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270;
                    int texW = rotated90 ? bounds.Height : bounds.Width;
                    int texH = rotated90 ? bounds.Width : bounds.Height;

                    OutputSlot slot = new(session, oi, desc.DeviceName, bounds, desc.Rotation, texW, texH, isHdr);
                    _outputs.Add(slot);
                }
            }
        }

        _topologyGeneration = generation;
        _topologyInitialized = true;
        if (Volatile.Read(ref _systemEventsState) != 2)
        {
            _topoBiasedMs = Environment.TickCount64;
            _hasTopoTimeStamp = QueryUnbiasedInterruptTime(out _topoUnbiased100ns);
        }
        s07Ticks = Stopwatch.GetTimestamp() - readStart;
        TouchAcquireTypesOnce();
        if (_work is { } readWork)
        {
            readWork.ScreensMs += MsSince(readStart);
        }
        return _outputs.Count > 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TouchAcquireTypesOnce()
    {
        if (Volatile.Read(ref _acquireTypesTouched) != 0) return;
        // Load Vortice.Mathematics (via OutduplFrameInfo.PointerPosition.Position + Box) and Win32CursorInfo marshaler
        // metadata once on cold topology enumeration so they overlap with DxgiColdPrestart's D3D11CreateDevice.
        OutduplFrameInfo fi = default;
        Box b = ((Box?)default(Box)).Value;
#if SHAREX_REAL_DXGI
        int marker = Unsafe.SizeOf<OutduplFrameInfo>() + Unsafe.SizeOf<Box>() +
            (fi.LastPresentTime == 0 ? 1 : 0) + (b.Left == 0 ? 1 : 0);
#else
        int marker = Unsafe.SizeOf<OutduplFrameInfo>() + Unsafe.SizeOf<Box>() + Unsafe.SizeOf<Win32CursorInfo>() +
            (fi.LastPresentTime == 0 ? 1 : 0) + (b.Left == 0 ? 1 : 0);
#endif
        Volatile.Write(ref _acquireTypesTouched, marker);
    }

    // The keeper is making a graphics device outside the lock: the capture goes to GDI (7-23 ms) without calling into
    // any card (see _devicesBeingMade), instead of waiting for the build or making a second device. The kept links stay
    // for the next capture. Caller holds SyncLock.
    private static bool DeviceBeingMadeLocked()
    {
        if (_devicesBeingMade == 0) return false;
        LastRefusal = "a graphics device is still being made while idle";
        return true;
    }

    private static List<OutputSlot> FindIntersectingOutputsLocked(Rectangle rect)
    {
        List<OutputSlot> slots = [];
        foreach (OutputSlot slot in _outputs)
        {
            Rectangle part = Rectangle.Intersect(rect, slot.Bounds);
            if (part.Width <= 0 || part.Height <= 0) continue;
            // Adapter/output enumeration order breaks ties for clones of the same GDI display source.
            if (!slot.IsHdr && slots.Exists(other => !other.IsHdr && other.Adapter == slot.Adapter &&
                other.Bounds == slot.Bounds && other.Rotation == slot.Rotation &&
                !string.IsNullOrEmpty(slot.DeviceName) && string.Equals(other.DeviceName, slot.DeviceName, StringComparison.OrdinalIgnoreCase))) continue;
            slots.Add(slot);
        }
        return slots;
    }

    private static bool LiveLayoutMatchesLocked(Rectangle rect, List<OutputSlot> contributing)
    {
        if (_factory == null || !_factory.IsCurrent || HasRemovedAdapterDeviceLocked()) return false;

        // Walk the current indices too: equal-sized outputs can move or swap before a display notification arrives.
        int index = 0;
        foreach (AdapterSession adapter in _adapters)
        {
            for (uint oi = 0; ; oi++)
            {
                var result = adapter.Adapter.EnumOutputs(oi, out IDXGIOutput output);
                if (result.Code == DXGI_ERROR_NOT_FOUND) break;
                result.CheckError();
                using (output)
                {
                    OutputDescription desc = output.Description;
                    if (!desc.AttachedToDesktop) continue;
                    if (index >= _outputs.Count) return false;
                    OutputSlot slot = _outputs[index++];
                    if (slot.Adapter != adapter || slot.OutputIndex != oi || !slot.Matches(desc)) return false;
                }
            }
        }
        if (index != _outputs.Count) return false;

        return GdiMonitorInventoryMatches(rect, contributing);
    }

    private static bool GdiMonitorInventoryMatches(Rectangle rect, List<OutputSlot> contributing)
    {
#if SHAREX_REAL_DXGI
        GdiMonitorInventory.MonitorEntry* stackBuf = stackalloc GdiMonitorInventory.MonitorEntry[GdiMonitorInventory.StackMonitorCapacity];
        if (GdiMonitorInventory.TryRead(stackBuf, GdiMonitorInventory.StackMonitorCapacity, out int count, out bool overflowed))
        {
            return GdiMonitorInventoryMatchesPtr(rect, contributing, stackBuf, count);
        }
        if (overflowed)
        {
            GdiMonitorInventory.MonitorEntry[] heapBuf = new GdiMonitorInventory.MonitorEntry[GdiMonitorInventory.FallbackMonitorCapacity];
            fixed (GdiMonitorInventory.MonitorEntry* ptr = heapBuf)
            {
                if (GdiMonitorInventory.TryRead(ptr, heapBuf.Length, out count, out _))
                {
                    return GdiMonitorInventoryMatchesPtr(rect, contributing, ptr, count);
                }
            }
        }
        return false;
#else
        var monitors = GdiMonitorInventory.Read();
        if (monitors == null) return false;
        var live = monitors.FindAll(m => m.Bounds.IntersectsWith(rect));
        bool SameMonitor(OutputSlot slot, (string DeviceName, Rectangle Bounds) monitor) =>
            slot.Bounds == monitor.Bounds && string.Equals(slot.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase);
        return live.TrueForAll(m => contributing.Exists(slot => SameMonitor(slot, m))) &&
            contributing.TrueForAll(slot => live.Exists(m => SameMonitor(slot, m)));
#endif
    }

#if SHAREX_REAL_DXGI
    private static bool GdiMonitorInventoryMatchesPtr(
        Rectangle rect, List<OutputSlot> contributing, GdiMonitorInventory.MonitorEntry* monitors, int count)
    {
        for (int i = 0; i < count; i++)
        {
            GdiMonitorInventory.MonitorEntry* m = monitors + i;
            if (!m->Bounds.IntersectsWith(rect)) continue;
            bool matched = false;
            for (int j = 0; j < contributing.Count; j++)
            {
                OutputSlot slot = contributing[j];
                if (slot.Bounds == m->Bounds && GdiMonitorInventory.DeviceNameEquals(m, slot.DeviceName))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched) return false;
        }

        for (int j = 0; j < contributing.Count; j++)
        {
            OutputSlot slot = contributing[j];
            bool matched = false;
            for (int i = 0; i < count; i++)
            {
                GdiMonitorInventory.MonitorEntry* m = monitors + i;
                if (!m->Bounds.IntersectsWith(rect)) continue;
                if (slot.Bounds == m->Bounds && GdiMonitorInventory.DeviceNameEquals(m, slot.DeviceName))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched) return false;
        }

        return true;
    }
#endif

    private static bool AreDisjoint(Rectangle rect, List<OutputSlot> slots)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            Rectangle part = Rectangle.Intersect(rect, slots[i].Bounds);
            for (int j = 0; j < i; j++)
            {
                Rectangle overlap = Rectangle.Intersect(part, slots[j].Bounds);
                if (overlap.Width > 0 && overlap.Height > 0) return false;
            }
        }
        return true;
    }

    private static bool FrozenLayoutMatchesLocked(Rectangle rect, List<OutputSlot> slots, int generation,
        bool allowStaleFactoryGdiFallback = false)
    {
        try
        {
            if (generation != Volatile.Read(ref _generation)) return false;
            if (LiveLayoutMatchesLocked(rect, slots))
            {
                return generation == Volatile.Read(ref _generation);
            }

            // A GPU TDR, silent D3D11 device removal, or fullscreen exclusive transition can invalidate the DXGI
            // factory or adapter D3D11 device without moving or unplugging monitors. On failure recovery, verify
            // unchanged monitor geometry via GDI so callers cleanly fall back to GDI instead of dropping the capture.
            if (allowStaleFactoryGdiFallback && _factory != null && (!_factory.IsCurrent || HasRemovedAdapterDeviceLocked()))
            {
                return GdiMonitorInventoryMatches(rect, slots) && generation == Volatile.Read(ref _generation);
            }

            return false;
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Unable to verify the frozen desktop layout.");
            return false;
        }
    }

    private static bool AcquireOutputsLocked(List<OutputSlot> slots, ref bool anyTileCopied, Action? onColdLinksReady = null)
    {
        // Start every cold output's duplication before waiting on any. A fresh duplication gets its first frame at that
        // screen's next present, so starting them together overlaps those waits instead of adding them up.
        bool anyColdLink = false;
        foreach (OutputSlot slot in slots)
        {
            if (slot.Duplication == null)
            {
                if (!EnsureDeviceLocked(slot.Adapter) || !TryCreateDuplicationLocked(slot))
                {
                    if (string.IsNullOrEmpty(LastRefusal))
                    {
                        LastRefusal = $"{slot.DeviceName} could not be duplicated";
                    }
                    return false;
                }
                anyColdLink = true;
            }
        }

        if (anyColdLink && onColdLinksReady != null)
        {
            // Step 7: pre-create cache textures after every cold DuplicateOutput has started its first-present clock,
            // leaving HasInitialFrame false until CopyDesktopResourceToCacheLocked populates them. Must execute strictly
            // before Step 8 because EnsureCacheTextureLocked clears adapter ring stagings when allocating LastFrameTexture.
            foreach (OutputSlot slot in slots)
            {
                if (slot.LastFrameTexture == null && slot.TexWidth > 0 && slot.TexHeight > 0)
                {
                    EnsureCacheTextureLocked(slot, slot.TexWidth, slot.TexHeight);
                }
            }

            // Step 8: side-effect-free ring[0..1] staging pre-creation during the first-present wait.
            onColdLinksReady();
        }

        foreach (OutputSlot slot in slots)
        {
            if (!AcquireSingleOutputLocked(slot, ref anyTileCopied))
            {
                return false;
            }
        }
        return true;
    }

    private static bool AcquireSingleOutputLocked(OutputSlot slot, ref bool anyTileCopied)
    {
        if (!EnsureDeviceLocked(slot.Adapter) ||
            (slot.Duplication == null && !TryCreateDuplicationLocked(slot)))
        {
            if (string.IsNullOrEmpty(LastRefusal))
            {
                LastRefusal = $"{slot.DeviceName} could not be duplicated";
            }
            return false;
        }

        IDXGIOutputDuplication duplication = slot.Duplication!;
        bool replacedLostLink = false;
        bool startedWarm = slot.HasInitialFrame;
        // A warm output never waits. A cold one gets one bounded wait, counted from its first waiting look, for the first
        // real present. Pointer-only updates do not end that wait: a new link always reports the pointer before its first
        // picture, and a moving mouse reports more, which used to send the capture to the slow GDI copy.
        long waitStart = 0;
        bool sawPostToastProtected = false;
        int postToastDrains = 0;
        int maxWaitMs = ColdFrameWaitMs;
        for (int look = 0; ; look++)
        {
            uint timeout = 0;
            if (look > 0)
            {
                if (waitStart == 0) waitStart = Stopwatch.GetTimestamp();
                maxWaitMs = sawPostToastProtected && startedWarm ? PostToastProtectedDrainMs : ColdFrameWaitMs;
                long waitedMs = (Stopwatch.GetTimestamp() - waitStart) * 1000 / Stopwatch.Frequency;
                if (waitedMs >= maxWaitMs) break;
                timeout = (uint)(maxWaitMs - waitedMs);
            }
            bool cursorBefore = TryQueryCursorMayBeOnOutput(slot.Bounds);
            long lookStart = timeout > 0 ? Stopwatch.GetTimestamp() : 0;
            var result = duplication.AcquireNextFrame(timeout, out OutduplFrameInfo info, out IDXGIResource resource);
            if (lookStart != 0 && _work is { } work)
            {
                work.FirstPictureMs += MsSince(lookStart);
            }
            if (result.Code == DXGI_ERROR_WAIT_TIMEOUT)
            {
                if (slot.HasInitialFrame)
                {
                    anyTileCopied = true;
                    return true;
                }
                continue;
            }
            if (result.Code == DXGI_ERROR_ACCESS_LOST && !replacedLostLink)
            {
                // A link kept from an earlier capture was dropped by Windows (lock screen, UAC prompt, display change):
                // its last frame may be older than the switch. Start a new link and wait for its first frame, as cold.
                if (_work is { } lostWork) lostWork.LostLinks++;
                slot.ReleaseDuplication();
                if (!TryCreateDuplicationLocked(slot))
                {
                    LastRefusal = $"{slot.DeviceName} could not be duplicated again";
                    return false;
                }
                duplication = slot.Duplication!;
                replacedLostLink = true;
                startedWarm = false;
                look = -1;
                waitStart = 0;
                sawPostToastProtected = false;
                postToastDrains = 0;
                maxWaitMs = ColdFrameWaitMs;
                continue;
            }
            result.CheckError();
            try
            {
                using (resource)
                {
                    // PointerPosition.Visible is per-output (FALSE on every monitor not holding the cursor) and
                    // LastMouseUpdateTime is 0 whenever the cursor did not move since the last AcquireNextFrame.
                    // Persist per-output pointer state before any drain/refusal branch so draining a pre-close
                    // protected frame never drops pointer updates before the next stationary post-close frame.
                    if (info.LastMouseUpdateTime != 0)
                    {
                        slot.HasPointerState = true;
                        slot.SeparatePointerVisible = info.PointerPosition.Visible;
                    }

                    if (info.ProtectedContentMaskedOut)
                    {
                        slot.HasInitialFrame = false;
                        if (postToastDrains < MaxPostToastProtectedDrains &&
                            ShouldDrainProtectedFrameAfterToastClose(
                                Volatile.Read(ref _lastExcludedWindowClosedTimestamp),
                                Stopwatch.GetTimestamp(),
                                Stopwatch.Frequency))
                        {
                            // Release this pre-close frame (in finally) and wait briefly for the output's post-close
                            // present. Real DRM/WDA_MONITOR content continues reporting ProtectedContentMaskedOut and
                            // still refuses cleanly once the bounded drain window expires.
                            postToastDrains++;
                            sawPostToastProtected = true;
                            if (waitStart == 0) waitStart = Stopwatch.GetTimestamp();
                            continue;
                        }

                        LastRefusal = $"{slot.DeviceName} shows protected content";
                        return false;
                    }

                    bool cursorMayBeOnOutput = cursorBefore || TryQueryCursorMayBeOnOutput(slot.Bounds);
                    if (cursorMayBeOnOutput &&
                        (info.LastPresentTime != 0 || info.LastMouseUpdateTime != 0) &&
                        (!slot.HasPointerState || !slot.SeparatePointerVisible))
                    {
                        slot.HasInitialFrame = false;
                        LastRefusal = $"cursor over {slot.DeviceName} not reported apart from the image";
                        return false;
                    }

                    if (info.LastPresentTime != 0)
                    {
                        anyTileCopied = true;
                        slot.HasInitialFrame = CopyDesktopResourceToCacheLocked(slot, resource);
                        if (!slot.HasInitialFrame) LastRefusal = $"{slot.DeviceName} frame has an unexpected format or size";
                        return slot.HasInitialFrame;
                    }
                    if (slot.HasInitialFrame)
                    {
                        anyTileCopied = true;
                        return true;
                    }
                }
            }
            finally
            {
                duplication.ReleaseFrame().CheckError();
            }
        }

        LastRefusal = sawPostToastProtected
            ? $"{slot.DeviceName} had no post-toast frame within {maxWaitMs} ms after protected content"
            : $"no new frame from {slot.DeviceName} within {ColdFrameWaitMs} ms";
        return false;
    }

    private static void EnsureCacheTextureLocked(OutputSlot slot, int w, int h)
    {
        uint uw = checked((uint)w);
        uint uh = checked((uint)h);
        if (slot.LastFrameTexture != null &&
            slot.LastFrameTexture.Description.Width == uw &&
            slot.LastFrameTexture.Description.Height == uh)
        {
            return;
        }

        slot.LastFrameTexture?.Dispose();
        slot.LastFrameTexture = null;
        slot.HasInitialFrame = false;
        slot.StagingTexture?.Dispose();
        slot.StagingTexture = null;
        slot.ReleaseStagingStrips();
        slot.Adapter.ReleaseDirectRingStagings();
        slot.TexWidth = w;
        slot.TexHeight = h;

        Texture2DDescription cacheDesc = new()
        {
            Width = uw,
            Height = uh,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };
        slot.LastFrameTexture = slot.Adapter.Device!.CreateTexture2D(cacheDesc);
    }

    private static bool CopyDesktopResourceToCacheLocked(OutputSlot slot, IDXGIResource resource)
    {
        using ID3D11Texture2D desktopTex = FastQueryTexture2DHook is { } fastTexture2D
            ? fastTexture2D(resource)
            : resource.QueryInterface<ID3D11Texture2D>();
        Texture2DDescription desc = desktopTex.Description;
        if (desc.Format != Format.B8G8R8A8_UNorm || desc.ArraySize != 1 || desc.MipLevels != 1 ||
            desc.SampleDescription.Count != 1 || desc.SampleDescription.Quality != 0)
        {
            return false;
        }

        // Reconcile actual texture dimensions against expected rotation so already-rotated or unexpected surfaces never OOB.
        int w = (int)desc.Width;
        int h = (int)desc.Height;
        bool rotated90 = slot.Rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270;
        if (rotated90)
        {
            if (w != slot.Bounds.Height || h != slot.Bounds.Width)
            {
                return false;
            }
        }
        else if (w != slot.Bounds.Width || h != slot.Bounds.Height)
        {
            return false;
        }

        EnsureCacheTextureLocked(slot, w, h);

        slot.Adapter.Context!.CopyResource(slot.LastFrameTexture!, desktopTex);
        return true;
    }

    private static bool TryCreateDuplicationLocked(OutputSlot slot)
    {
        long start = Stopwatch.GetTimestamp();
        slot.Adapter.Adapter.EnumOutputs(slot.OutputIndex, out IDXGIOutput output).CheckError();
        using (output)
        {
            if (!slot.Matches(output.Description)) return false;
            using IDXGIOutput1 output1 = FastQueryOutput1Hook is { } fastOutput1
                ? fastOutput1(output)
                : output.QueryInterface<IDXGIOutput1>();
            slot.Duplication = output1.DuplicateOutput(slot.Adapter.Device!);
            ModeRotation rotation = slot.Duplication.Description.Rotation;
            if (rotation != slot.Rotation) return false;
            slot.HasInitialFrame = false;
            slot.HasPointerState = false;
            slot.SeparatePointerVisible = false;
            if (_work is { } work)
            {
                work.Links++;
                work.LinksMs += MsSince(start);
            }
            return true;
        }
    }

    private static SKBitmap ReadbackOutputsToBitmapLocked(Rectangle captureRect, List<OutputSlot> slots,
        IProgressivePngSink? progressivePng = null)
    {
        int width = captureRect.Width;
        int height = captureRect.Height;
        int stride = checked(width * 4);
        int byteCount = checked(stride * height);

        SKBitmap bitmap = RentPooledBitmap(width, height, out IntPtr dstBaseInt);
        try
        {
            List<ReadbackJob> jobs = new(slots.Count * 4);
            List<Rectangle> coveredRects = new(slots.Count);
            long coveredPixels = 0;
            ID3D11DeviceContext? lastFlushedCtx = null;
            int unFlushedOnLastCtx = 0;

            void NoteQueuedCopy(ID3D11DeviceContext ctx)
            {
                if (jobs.Count == 1)
                {
                    // Kick off PCIe DMA on strip 0 immediately in hardware while remaining strips & dead-corner spans queue.
                    ctx.Flush();
                    lastFlushedCtx = ctx;
                    unFlushedOnLastCtx = 0;
                }
                else if (!ReferenceEquals(ctx, lastFlushedCtx))
                {
                    if (unFlushedOnLastCtx > 0) lastFlushedCtx?.Flush();
                    ctx.Flush();
                    lastFlushedCtx = ctx;
                    unFlushedOnLastCtx = 0;
                }
                else
                {
                    unFlushedOnLastCtx++;
                }
            }

            foreach (OutputSlot slot in slots)
            {
                Rectangle inter = Rectangle.Intersect(captureRect, slot.Bounds);
                if (inter.Width <= 0 || inter.Height <= 0) continue;

                int localX = inter.X - slot.Bounds.X;
                int localY = inter.Y - slot.Bounds.Y;
                Box srcBox = TransformDesktopRectToTextureBox(localX, localY, inter.Width, inter.Height,
                    slot.TexWidth, slot.TexHeight, slot.Rotation);
                ValidateBox(srcBox, slot.LastFrameTexture!.Description);
                coveredPixels += (long)inter.Width * inter.Height;
                coveredRects.Add(new Rectangle(inter.X - captureRect.X, inter.Y - captureRect.Y, inter.Width, inter.Height));

                ID3D11DeviceContext ctx = slot.Adapter.Context!;
                if (slot.Rotation is ModeRotation.Identity or ModeRotation.Unspecified)
                {
                    // Unrotated: one job per staging band the rectangle touches, at the same texture coordinates
                    // within the band; texture row r is desktop row r, so band rows land (partTop - srcBox.Top) lower.
                    ID3D11Texture2D[] strips = slot.EnsureStagingStrips(out int stripRows);
                    int boxW = srcBox.Right - srcBox.Left;
                    for (int k = srcBox.Top / stripRows; k <= (srcBox.Bottom - 1) / stripRows; k++)
                    {
                        int stripTop = k * stripRows;
                        int partTop = Math.Max(srcBox.Top, stripTop);
                        int partBottom = Math.Min(srcBox.Bottom, stripTop + stripRows);
                        Box inStrip = new(srcBox.Left, partTop - stripTop, 0, srcBox.Right, partBottom - stripTop, 1);
                        ValidateBox(inStrip, strips[k].Description);
                        ctx.CopySubresourceRegion(strips[k], 0, (uint)inStrip.Left, (uint)inStrip.Top, 0,
                            slot.LastFrameTexture, 0, new Box(srcBox.Left, partTop, 0, srcBox.Right, partBottom, 1));
                        jobs.Add(new ReadbackJob(ctx, strips[k], inStrip, inter.X - captureRect.X,
                            inter.Y - captureRect.Y + (partTop - srcBox.Top), boxW, partBottom - partTop, slot.Rotation));
                        NoteQueuedCopy(ctx);
                    }
                    continue;
                }

                ID3D11Texture2D staging = slot.EnsureStagingTexture();
                ValidateBox(srcBox, staging.Description);
                ctx.CopySubresourceRegion(staging, 0, (uint)srcBox.Left, (uint)srcBox.Top,
                    0, slot.LastFrameTexture, 0, srcBox);

                jobs.Add(new ReadbackJob(ctx, staging, srcBox, inter.X - captureRect.X, inter.Y - captureRect.Y,
                    inter.Width, inter.Height, slot.Rotation));
                NoteQueuedCopy(ctx);
            }

            if (unFlushedOnLastCtx > 0) lastFlushedCtx?.Flush();

            // Slots are already verified disjoint inside captureRect; fill only uncovered dead-corner rectangles inside the single worker pool.
            List<Rectangle>? uncoveredRects = coveredPixels < (long)width * height
                ? ComputeUncoveredRectangles(width, height, coveredRects)
                : null;
            if (progressivePng != null && jobs.Count > 1)
            {
                // Bind AFTER strip Flush() so GPU DMA on strip 0 is already running and any cold DIB prewarm had time to complete.
                progressivePng.BindBitmap(dstBaseInt, stride, byteCount, width, height, blueFirst: true, pixelOwner: bitmap);
            }
            ExecuteMappedReadbackJobs(jobs, uncoveredRects, dstBaseInt, stride, byteCount, progressivePng);

            bitmap.NotifyPixelsChanged();
            return bitmap;
        }
        catch
        {
            progressivePng?.CancelAndWait();
            bitmap.Dispose();
            throw;
        }
    }

    private static void ValidateBox(Box box, Texture2DDescription texture)
    {
        if (box.Left < 0 || box.Top < 0 || box.Right <= box.Left || box.Bottom <= box.Top ||
            box.Right > texture.Width || box.Bottom > texture.Height || box.Front != 0 || box.Back != 1)
            throw new InvalidOperationException("Readback outside texture bounds.");
    }

    private static Box TransformDesktopRectToTextureBox(int dx, int dy, int dw, int dh, int texW, int texH, ModeRotation rotation)
    {
        int dx1 = dx + dw;
        int dy1 = dy + dh;
        return rotation switch
        {
            ModeRotation.Rotate90 => new Box(dy, texH - dx1, 0, dy1, texH - dx, 1),
            ModeRotation.Rotate180 => new Box(texW - dx1, texH - dy1, 0, texW - dx, texH - dy, 1),
            ModeRotation.Rotate270 => new Box(texW - dy1, dx, 0, texW - dy, dx1, 1),
            _ => new Box(dx, dy, 0, dx1, dy1, 1)
        };
    }

    private readonly struct ReadbackJob(ID3D11DeviceContext context, ID3D11Texture2D staging, Box srcBox,
        int dstX, int dstY, int dstW, int dstH, ModeRotation rotation)
    {
        public readonly ID3D11DeviceContext Context = context;
        public readonly ID3D11Texture2D Staging = staging;
        public readonly Box SrcBox = srcBox;
        public readonly int DstX = dstX;
        public readonly int DstY = dstY;
        public readonly int DstW = dstW;
        public readonly int DstH = dstH;
        public readonly ModeRotation Rotation = rotation;
    }

    private static List<Rectangle> ComputeUncoveredRectangles(int width, int height, List<Rectangle> covered)
    {
        List<Rectangle> uncovered = new(4);
        if (width <= 0 || height <= 0) return uncovered;
        if (covered.Count == 0)
        {
            uncovered.Add(new Rectangle(0, 0, width, height));
            return uncovered;
        }

        List<int> xs = new(covered.Count * 2 + 2) { 0, width };
        for (int i = 0; i < covered.Count; i++)
        {
            Rectangle r = covered[i];
            int l = Math.Clamp(r.Left, 0, width);
            int rt = Math.Clamp(r.Right, 0, width);
            if (!xs.Contains(l)) xs.Add(l);
            if (!xs.Contains(rt)) xs.Add(rt);
        }
        for (int i = 1; i < xs.Count; i++)
        {
            int key = xs[i];
            int k = i - 1;
            while (k >= 0 && xs[k] > key)
            {
                xs[k + 1] = xs[k];
                k--;
            }
            xs[k + 1] = key;
        }

        List<(int Top, int Bottom)> spans = new(covered.Count);
        for (int xi = 0; xi < xs.Count - 1; xi++)
        {
            int x0 = xs[xi];
            int x1 = xs[xi + 1];
            if (x1 <= x0) continue;

            spans.Clear();
            for (int i = 0; i < covered.Count; i++)
            {
                Rectangle r = covered[i];
                if (r.Left <= x0 && r.Right >= x1)
                {
                    int top = Math.Clamp(r.Top, 0, height);
                    int bot = Math.Clamp(r.Bottom, 0, height);
                    if (bot > top) spans.Add((top, bot));
                }
            }
            for (int i = 1; i < spans.Count; i++)
            {
                var key = spans[i];
                int k = i - 1;
                while (k >= 0 && spans[k].Top > key.Top)
                {
                    spans[k + 1] = spans[k];
                    k--;
                }
                spans[k + 1] = key;
            }

            int y = 0;
            for (int si = 0; si < spans.Count; si++)
            {
                (int top, int bot) = spans[si];
                if (top > y)
                {
                    uncovered.Add(new Rectangle(x0, y, x1 - x0, top - y));
                }
                if (bot > y) y = bot;
            }
            if (height > y)
            {
                uncovered.Add(new Rectangle(x0, y, x1 - x0, height - y));
            }
        }
        return uncovered;
    }

    private static void FillRectBandOpaqueBlack(IntPtr dstBaseInt, int dstStride, int x, int width, int y0, int y1)
    {
        byte* db = (byte*)dstBaseInt;
        for (int y = y0; y < y1; y++)
        {
            uint* row = (uint*)(db + (long)y * dstStride) + x;
            new Span<uint>(row, width).Fill(0xFF000000u);
        }
    }

    // JobIndex >= 0: mapped GPU staging slice. JobIndex < 0: uncovered dead-corner fill slice (-1 - rectIndex), ready immediately!
    private readonly struct ReadbackSlice(int jobIndex, int sliceIndex, int sliceCount)
    {
        public readonly int JobIndex = jobIndex;
        public readonly int SliceIndex = sliceIndex;
        public readonly int SliceCount = sliceCount;
    }

    private readonly struct RingOutputCopy(ID3D11Texture2D texture, int srcBaseX, int srcBaseY, int localX, int localY, int width, int height)
    {
        public readonly ID3D11Texture2D Texture = texture;
        public readonly int SrcBaseX = srcBaseX;
        public readonly int SrcBaseY = srcBaseY;
        public readonly int LocalX = localX;
        public readonly int LocalY = localY;
        public readonly int Width = width;
        public readonly int Height = height;
    }

    private static int GetEffectiveProcessorCount()
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetProcessAffinityMask(IntPtr hProcess, out nuint lpProcessAffinityMask, out nuint lpSystemAffinityMask);

        int effProcs = Environment.ProcessorCount;
        if (OperatingSystem.IsWindows() && GetProcessAffinityMask((IntPtr)(-1), out nuint procMask, out _))
        {
            int maskCount = BitOperations.PopCount(procMask);
            if (maskCount > 0 && maskCount < effProcs) effProcs = maskCount;
        }
        return Math.Max(1, effProcs);
    }

    private static Rectangle[] BuildSortedLocalMonitors(Rectangle captureRect, List<OutputSlot> intersecting)
    {
        Rectangle[] sorted = new Rectangle[intersecting.Count];
        int count = 0;
        for (int i = 0; i < intersecting.Count; i++)
        {
            Rectangle inter = Rectangle.Intersect(captureRect, intersecting[i].Bounds);
            if (inter.Width <= 0 || inter.Height <= 0) continue;
            sorted[count++] = new Rectangle(inter.X - captureRect.X, inter.Y - captureRect.Y, inter.Width, inter.Height);
        }
        if (count < sorted.Length)
        {
            Array.Resize(ref sorted, count);
        }
        for (int i = 1; i < count; i++)
        {
            Rectangle key = sorted[i];
            int j = i - 1;
            while (j >= 0 && sorted[j].X > key.X)
            {
                sorted[j + 1] = sorted[j];
                j--;
            }
            sorted[j + 1] = key;
        }
        return sorted;
    }

    private static bool ReadbackOutputsToDirectRingLocked(Rectangle captureRect, AdapterSession adapter, List<OutputSlot> intersecting,
        Rectangle[] sortedLocalMonitors, IDirectRingPngSink sink, int[] bandRowStarts, int[] groupBandStarts, int slotHeight,
        Func<bool>? prepareCursorAfterPrime, bool precreatedRingSlot0 = false)
    {
        int width = captureRect.Width;
        int height = captureRect.Height;
        int bandCount = bandRowStarts.Length - 1;
        int numGroups = groupBandStarts.Length - 1;
        ID3D11DeviceContext ctx = adapter.Context!;

        int outCount = 0;
        RingOutputCopy[] copies = new RingOutputCopy[intersecting.Count];
        for (int i = 0; i < intersecting.Count; i++)
        {
            OutputSlot slot = intersecting[i];
            Rectangle inter = Rectangle.Intersect(captureRect, slot.Bounds);
            if (inter.Width <= 0 || inter.Height <= 0) continue;
            if (slot.LastFrameTexture == null)
            {
                throw new InvalidOperationException("Output texture unavailable for direct ring capture.");
            }
            int localX = inter.X - captureRect.X;
            int localY = inter.Y - captureRect.Y;
            int srcX = inter.X - slot.Bounds.X;
            int srcY = inter.Y - slot.Bounds.Y;
            ValidateBox(new Box(srcX, srcY, 0, srcX + inter.Width, srcY + inter.Height, 1), slot.LastFrameTexture.Description);
            copies[outCount] = new RingOutputCopy(slot.LastFrameTexture, srcX, srcY, localX, localY, inter.Width, inter.Height);
            outCount++;
        }
        if (outCount == 0) return false;

        int[] groupB0 = new int[numGroups];
        int[] groupB1 = new int[numGroups];
        int[] groupCopyFirst = new int[numGroups];
        int[] groupCopyCount = new int[numGroups];
        int[] groupNextBand = new int[numGroups];
        for (int g = 0; g < numGroups; g++)
        {
            int b0 = groupBandStarts[g];
            int b1 = groupBandStarts[g + 1];
            if (b0 < 0 || b1 <= b0 || b1 > bandCount) return false;
            int firstY = bandRowStarts[b0];
            int endY = bandRowStarts[b1];
            if (firstY < 0 || endY <= firstY || endY > height)
            {
                return false;
            }
            int copyFirstY = firstY == 0 ? 0 : firstY - 1;
            int copyRowCount = endY - copyFirstY;
            if (copyRowCount <= 0 || copyRowCount > slotHeight)
            {
                return false;
            }
            groupB0[g] = b0;
            groupB1[g] = b1;
            groupCopyFirst[g] = copyFirstY;
            groupCopyCount[g] = copyRowCount;
            groupNextBand[g] = b0;
        }

        ID3D11Texture2D?[] ring = new ID3D11Texture2D?[3];

        void QueueCopyGroup(int g, ID3D11Texture2D dstSlot)
        {
            int copyFirstY = groupCopyFirst[g];
            int copyEndY = copyFirstY + groupCopyCount[g];
            for (int i = 0; i < outCount; i++)
            {
                ref readonly RingOutputCopy c = ref copies[i];
                int ovY0 = Math.Max(copyFirstY, c.LocalY);
                int ovY1 = Math.Min(copyEndY, c.LocalY + c.Height);
                if (ovY1 <= ovY0) continue;
                int srcY0 = c.SrcBaseY + (ovY0 - c.LocalY);
                int srcY1 = c.SrcBaseY + (ovY1 - c.LocalY);
                Box srcBox = new(c.SrcBaseX, srcY0, 0, c.SrcBaseX + c.Width, srcY1, 1);
                ctx.CopySubresourceRegion(dstSlot, 0, (uint)c.LocalX, (uint)(ovY0 - copyFirstY), 0, c.Texture, 0, srcBox);
            }
            ctx.Flush();
        }

        int sinkProcs = sink.EffectiveProcessorCount;
        int effProcs = sinkProcs > 0 ? sinkProcs : GetEffectiveProcessorCount();
        int helperCount = Math.Max(1, Math.Min(bandCount, effProcs) - 1);
        if (sink.ColdPrimed)
        {
            int cap = sink.ColdHelperCap;
            if (cap <= 0)
            {
                int maxGroupBands = 1;
                for (int g = 0; g < numGroups; g++)
                {
                    int sz = groupB1[g] - groupB0[g];
                    if (sz > maxGroupBands) maxGroupBands = sz;
                }
                cap = maxGroupBands;
            }
            if (helperCount > cap) helperCount = cap;
        }
        IntPtr[] slotPtr = new IntPtr[3];
        int[] slotPitch = new int[3];
        int[] slotCopyFirst = new int[3];
        int[] slotCopyCount = new int[3];
        int[] slotRemaining = new int[3];
        bool[] isMapped = new bool[3];
        bool[] alreadyMapped = new bool[3];

        int activeGroupHead = 0;
        int mappedGroupCount = 0;
        int mappingFinished = 0;
        int activeWorkers = 0;
        int waitingWorkers = 0;
        int callerWaitingSlot = -1;
        bool abortedBeforeMap = false;
        Exception? failure = null;
        object workerGate = new();
        object callerGate = new();
        object? callerWorkerState = null;

        void RunBand(int g, int s, int bandIndex, ref object? workerState)
        {
            try
            {
                if (Volatile.Read(ref failure) == null)
                {
                    sink.EncodeBandFromRingSlot(bandIndex, slotPtr[s], slotPitch[s],
                        slotCopyFirst[s], slotCopyCount[s], sortedLocalMonitors, ref workerState);
                }
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
                lock (workerGate) Monitor.PulseAll(workerGate);
                lock (callerGate) Monitor.Pulse(callerGate);
                try { sink.RecordFailure(ex); } catch { }
            }
            finally
            {
                if (Interlocked.Decrement(ref slotRemaining[s]) == 0)
                {
                    if (Volatile.Read(ref activeGroupHead) == g)
                    {
                        Interlocked.CompareExchange(ref activeGroupHead, g + 1, g);
                    }
                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref callerWaitingSlot) == s)
                    {
                        lock (callerGate) Monitor.Pulse(callerGate);
                    }
                }
            }
        }

        bool TryClaimAndRunAnyMapped(ref object? workerState)
        {
            int limit = Volatile.Read(ref mappedGroupCount);
            int head = Volatile.Read(ref activeGroupHead);
            for (int g = head; g < limit; g++)
            {
                int b1 = groupB1[g];
                if (Volatile.Read(ref groupNextBand[g]) >= b1) continue;
                int b = Interlocked.Increment(ref groupNextBand[g]) - 1;
                if (b < b1)
                {
                    RunBand(g, g % 3, b, ref workerState);
                    return true;
                }
            }
            return false;
        }

        void HelperLoop()
        {
            object? workerState = null;
            try
            {
                // Overlap cold ThreadPool wake, WorkerBandContext slab allocation, and fresh CF_DIB zero-page faulting
                // with GPU DMA #0 + ring[1]/[2] CreateTexture2D + cursor capture; yields immediately once group 0 maps.
                if (Volatile.Read(ref mappedGroupCount) == 0 &&
                    Volatile.Read(ref mappingFinished) == 0 &&
                    Volatile.Read(ref failure) == null)
                {
                    try
                    {
                        sink.PrewarmWorkerState(ref workerState, 0, Math.Max(1, helperCount), sortedLocalMonitors, ref mappedGroupCount);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref failure, ex, null);
                        lock (workerGate) Monitor.PulseAll(workerGate);
                        lock (callerGate) Monitor.Pulse(callerGate);
                        try { sink.RecordFailure(ex); } catch { }
                    }
                }

                while (Volatile.Read(ref failure) == null)
                {
                    if (TryClaimAndRunAnyMapped(ref workerState))
                    {
                        continue;
                    }
                    if (Volatile.Read(ref mappingFinished) != 0)
                    {
                        if (!TryClaimAndRunAnyMapped(ref workerState)) break;
                        continue;
                    }

                    lock (workerGate)
                    {
                        Interlocked.Increment(ref waitingWorkers);
                        try
                        {
                            if (Volatile.Read(ref failure) == null && Volatile.Read(ref mappingFinished) == 0)
                            {
                                int limit = Volatile.Read(ref mappedGroupCount);
                                bool hasUnclaimed = false;
                                for (int g = Volatile.Read(ref activeGroupHead); g < limit; g++)
                                {
                                    if (Volatile.Read(ref groupNextBand[g]) < groupB1[g])
                                    {
                                        hasUnclaimed = true;
                                        break;
                                    }
                                }
                                if (!hasUnclaimed)
                                {
                                    Monitor.Wait(workerGate);
                                }
                            }
                        }
                        finally
                        {
                            Interlocked.Decrement(ref waitingWorkers);
                        }
                    }
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref activeWorkers) == 0)
                {
                    lock (callerGate) Monitor.Pulse(callerGate);
                }
                if (workerState != null)
                {
                    try { sink.ReturnWorkerState(workerState); } catch { }
                }
            }
        }

        long map0Ticks = 0, mapTotalTicks = 0, reclaimTicks = 0, unmapCopyTicks = 0, slot0Ticks = 0, slot12Ticks = 0, curTicks = 0, drainTicks = 0, earlyUnmapTicks = 0, finalUnmapTicks = 0;
        long queueHelpersTicks = 0, dibWaitG0Ticks = 0, dibWaitG1Ticks = 0, slot2Ticks = 0, mapAheadTicks = 0;
        _rtGroups = numGroups;
        _rtBands = bandCount;
        _rtSlotH = slotHeight;
        _rtSlot0Created = (precreatedRingSlot0 || !adapter.HasDirectRingSlot(0, width, slotHeight)) ? 1 : 0;

        try
        {
            // Create ring[0] first with zero CreateTexture2D lock contention (NVIDIA serializes device texture
            // creation internally), kick off DMA #0 immediately, then spawn encoder helpers right away.
            adapter.PrepareDirectRingSlotArray(width, slotHeight);

            long tS0 = Stopwatch.GetTimestamp();
            ring[0] = adapter.EnsureDirectRingSlot(0, width, slotHeight);
            QueueCopyGroup(0, ring[0]!);
            slot0Ticks = Stopwatch.GetTimestamp() - tS0;

            long tQ0 = Stopwatch.GetTimestamp();
            Action helperAction = HelperLoop;
            for (int w = 0; w < helperCount; w++)
            {
                Interlocked.Increment(ref activeWorkers);
                bool queued = false;
                try
                {
                    queued = ThreadPool.UnsafeQueueUserWorkItem(static state => state(), helperAction, preferLocal: false);
                }
                catch
                {
                    if (Interlocked.Decrement(ref activeWorkers) == 0)
                    {
                        lock (callerGate) Monitor.Pulse(callerGate);
                    }
                    throw;
                }
                if (!queued)
                {
                    if (Interlocked.Decrement(ref activeWorkers) == 0)
                    {
                        lock (callerGate) Monitor.Pulse(callerGate);
                    }
                    break;
                }
            }
            queueHelpersTicks = Stopwatch.GetTimestamp() - tQ0;

            // Create ring[1] uncontended + kick off Group 1 DMA before Map(0) so CreateTexture2D(ring[1]) runs
            // in the shadow of cold DMA #0 (~0.5-0.8 ms) and keeps the GPU 2-deep; defer cold ring[2] creation
            // to the caller thread immediately after Map(0) wakes all workers so it runs hidden behind Group 0 encode.
            long tS1 = Stopwatch.GetTimestamp();
            if (numGroups > 1)
            {
                ring[1] = adapter.EnsureDirectRingSlot(1, width, slotHeight);
                QueueCopyGroup(1, ring[1]!);
            }
            slot12Ticks = Stopwatch.GetTimestamp() - tS1;

            long tCur0 = Stopwatch.GetTimestamp();
            if (prepareCursorAfterPrime != null && !prepareCursorAfterPrime())
            {
                abortedBeforeMap = true;
                lock (workerGate)
                {
                    Volatile.Write(ref mappingFinished, 1);
                    Monitor.PulseAll(workerGate);
                }
                return false;
            }
            curTicks = Stopwatch.GetTimestamp() - tCur0;

            for (int g = 0; g < numGroups; g++)
            {
                if (Volatile.Read(ref failure) != null) break;

                int s = g % 3;
                if (alreadyMapped[s])
                {
                    alreadyMapped[s] = false;
                }
                else
                {
                    ID3D11Texture2D slotTex = ring[s]!;
                    long tM0 = Stopwatch.GetTimestamp();
                    if (ctx.Map(slotTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mj).Failure)
                    {
                        throw new InvalidOperationException("Failed to map D3D11 direct ring staging texture.");
                    }
                    long dtM = Stopwatch.GetTimestamp() - tM0;
                    if (g == 0) map0Ticks = dtM;
                    mapTotalTicks += dtM;
                    isMapped[s] = true;

                    int pitch = checked((int)mj.RowPitch);
                    int copyRows = groupCopyCount[g];
                    Texture2DDescription sDesc = slotTex.Description;
                    if (mj.DataPointer == IntPtr.Zero || pitch <= 0 || (uint)width > sDesc.Width || checked((long)width * 4) > pitch ||
                        copyRows > sDesc.Height || ((long)copyRows - 1) * pitch + (long)width * 4 > (long)sDesc.Height * pitch)
                    {
                        throw new InvalidOperationException("Invalid D3D11 direct ring staging mapping.");
                    }

                    slotPtr[s] = mj.DataPointer;
                    slotPitch[s] = pitch;
                    slotCopyFirst[s] = groupCopyFirst[g];
                    slotCopyCount[s] = copyRows;
                    Volatile.Write(ref slotRemaining[s], groupB1[g] - groupB0[g]);
                    if (g == 0)
                    {
                        // Join only Stage A (Group 0's bottom-up pages, ~0.06 ms) so encoders start immediately;
                        // Stage B (remaining pages) finishes linearly overlapped with Group 0's 15-core encode.
                        long tDw0 = Stopwatch.GetTimestamp();
                        sink.WaitForColdDibGroup0PreFault();
                        dibWaitG0Ticks = Stopwatch.GetTimestamp() - tDw0;
                    }
                    else if (g == 1)
                    {
                        long tDw1 = Stopwatch.GetTimestamp();
                        sink.WaitForColdDibPreFault();
                        dibWaitG1Ticks = Stopwatch.GetTimestamp() - tDw1;
                    }
                    Volatile.Write(ref mappedGroupCount, g + 1);

                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref waitingWorkers) > 0)
                    {
                        lock (workerGate) Monitor.PulseAll(workerGate);
                    }
                }

                // Create ring[2] on caller thread right behind Group 0 encode now that all workers are running.
                if (g == 0 && numGroups > 2)
                {
                    long tS2 = Stopwatch.GetTimestamp();
                    ring[2] = adapter.EnsureDirectRingSlot(2, width, slotHeight);
                    long dtS2 = Stopwatch.GetTimestamp() - tS2;
                    slot2Ticks = dtS2;
                    slot12Ticks += dtS2;
                }

                if (g + 2 < numGroups)
                {
                    int rs = (g + 2) % 3;
                    if (isMapped[rs])
                    {
                        long tR0 = Stopwatch.GetTimestamp();
                        long mapAheadInRecl = 0;
                        int oldG = g - 1;
                        int oldB1 = groupB1[oldG];
                        // Caller steals any unclaimed bands of the oldest mapped slot first so progress holds even with 0 helpers.
                        while (Volatile.Read(ref failure) == null && Volatile.Read(ref groupNextBand[oldG]) < oldB1)
                        {
                            int b = Interlocked.Increment(ref groupNextBand[oldG]) - 1;
                            if (b < oldB1)
                            {
                                RunBand(oldG, rs, b, ref callerWorkerState);
                            }
                            else
                            {
                                break;
                            }
                        }

                        // Opportunistic slot-3 map-ahead: while waiting on a straggler band in oldG (slot rs),
                        // non-blockingly map g+1 (slot nextS) if its DMA already finished so idle workers keep encoding.
                        int nextG = g + 1;
                        int nextS = nextG % 3;
                        if (Volatile.Read(ref slotRemaining[rs]) > 0 &&
                            Volatile.Read(ref failure) == null &&
                            nextG < numGroups &&
                            !isMapped[nextS] &&
                            ring[nextS] != null)
                        {
                            ID3D11Texture2D nextTex = ring[nextS]!;
                            long tMNext0 = Stopwatch.GetTimestamp();
                            // D3D11_MAP_FLAG_DO_NOT_WAIT = 0x00100000 (numeric cast keeps standalone MockDxgi.cs compiling).
                            bool nextMapped = ctx.Map(nextTex, 0, MapMode.Read, (Vortice.Direct3D11.MapFlags)0x00100000, out MappedSubresource mNext).Success;
                            long dtMNext = Stopwatch.GetTimestamp() - tMNext0;
                            mapAheadTicks += dtMNext;
                            mapAheadInRecl = dtMNext;
                            if (nextMapped)
                            {
                                isMapped[nextS] = true;
                                int nextPitch = checked((int)mNext.RowPitch);
                                int nextCopyRows = groupCopyCount[nextG];
                                Texture2DDescription nDesc = nextTex.Description;
                                if (mNext.DataPointer == IntPtr.Zero || nextPitch <= 0 || (uint)width > nDesc.Width || checked((long)width * 4) > nextPitch ||
                                    nextCopyRows > nDesc.Height || ((long)nextCopyRows - 1) * nextPitch + (long)width * 4 > (long)nDesc.Height * nextPitch)
                                {
                                    throw new InvalidOperationException("Invalid D3D11 direct ring staging mapping.");
                                }
                                slotPtr[nextS] = mNext.DataPointer;
                                slotPitch[nextS] = nextPitch;
                                slotCopyFirst[nextS] = groupCopyFirst[nextG];
                                slotCopyCount[nextS] = nextCopyRows;
                                Volatile.Write(ref slotRemaining[nextS], groupB1[nextG] - groupB0[nextG]);
                                alreadyMapped[nextS] = true;
                                Volatile.Write(ref mappedGroupCount, nextG + 1);
                                Interlocked.MemoryBarrier();
                                if (Volatile.Read(ref waitingWorkers) > 0)
                                {
                                    lock (workerGate) Monitor.PulseAll(workerGate);
                                }
                            }
                        }

                        if (Volatile.Read(ref slotRemaining[rs]) > 0 && Volatile.Read(ref failure) == null)
                        {
                            lock (callerGate)
                            {
                                // Full fence (LOCK XCHG) before reading slotRemaining[rs] to close x86-64 TSO Dekker reordering.
                                Interlocked.Exchange(ref callerWaitingSlot, rs);
                                try
                                {
                                    while (Volatile.Read(ref slotRemaining[rs]) > 0 && Volatile.Read(ref failure) == null)
                                    {
                                        Monitor.Wait(callerGate);
                                    }
                                }
                                finally
                                {
                                    Volatile.Write(ref callerWaitingSlot, -1);
                                }
                            }
                        }
                        long reclDelta = (Stopwatch.GetTimestamp() - tR0) - mapAheadInRecl;
                        if (reclDelta > 0) reclaimTicks += reclDelta;

                        if (Volatile.Read(ref failure) != null) break;

                        long tU0 = Stopwatch.GetTimestamp();
                        ctx.Unmap(ring[rs]!, 0);
                        isMapped[rs] = false;
                        alreadyMapped[rs] = false;
                        QueueCopyGroup(g + 2, ring[rs]!);
                        unmapCopyTicks += Stopwatch.GetTimestamp() - tU0;
                    }
                    else
                    {
                        long tU0 = Stopwatch.GetTimestamp();
                        QueueCopyGroup(g + 2, ring[rs]!);
                        unmapCopyTicks += Stopwatch.GetTimestamp() - tU0;
                    }
                }
            }

            long tD0 = Stopwatch.GetTimestamp();
            lock (workerGate)
            {
                Volatile.Write(ref mappingFinished, 1);
                Monitor.PulseAll(workerGate);
            }

            while (Volatile.Read(ref failure) == null && TryClaimAndRunAnyMapped(ref callerWorkerState))
            {
            }
            drainTicks = Stopwatch.GetTimestamp() - tD0;
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref failure, ex, null);
            lock (workerGate)
            {
                Volatile.Write(ref mappingFinished, 1);
                Monitor.PulseAll(workerGate);
            }
            try { sink.RecordFailure(ex); } catch { }
        }
        finally
        {
            long tW0 = Stopwatch.GetTimestamp();
            lock (callerGate)
            {
                while (Volatile.Read(ref activeWorkers) != 0)
                {
                    Monitor.Wait(callerGate);
                }
            }
            drainTicks += Stopwatch.GetTimestamp() - tW0;

            if (callerWorkerState != null)
            {
                try { sink.ReturnWorkerState(callerWorkerState); } catch { }
            }

            long tFu0 = Stopwatch.GetTimestamp();
            for (int s = 0; s < 3; s++)
            {
                if (isMapped[s] && ring[s] != null)
                {
                    try { ctx.Unmap(ring[s]!, 0); } catch { }
                    isMapped[s] = false;
                }
            }
            finalUnmapTicks = Stopwatch.GetTimestamp() - tFu0;

            _rtSlot0 = slot0Ticks;
            _rtSlot12 = slot12Ticks;
            _rtCursor = curTicks;
            _rtMap0 = map0Ticks;
            _rtMapTotal = mapTotalTicks;
            _rtReclaim = reclaimTicks;
            _rtUnmapCopy = unmapCopyTicks;
            _rtDrain = drainTicks;
            _rtEarlyUnmap = earlyUnmapTicks;
            _rtFinalUnmap = finalUnmapTicks;
            _rtQueueHelpers = queueHelpersTicks;
            _rtDibWaitG0 = dibWaitG0Ticks;
            _rtDibWaitG1 = dibWaitG1Ticks;
            _rtSlot2 = slot2Ticks;
            _rtMapAhead = mapAheadTicks;
        }

        if (abortedBeforeMap) return false;
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return true;
    }

    /// <summary>
    /// Maps staging textures in queue order on the single immediate-context calling thread while a single work-stealing
    /// worker pool fills uncovered dead-corner rectangles and copies already-mapped strips concurrently. Never calls
    /// Unmap until every active worker has exited.
    /// </summary>
    private static void ExecuteMappedReadbackJobs(List<ReadbackJob> jobs, List<Rectangle>? uncoveredRects, IntPtr dstBaseInt, int dstStride, int dstLength,
        IProgressivePngSink? progressivePng = null)
    {
        bool hasUncovered = uncoveredRects is { Count: > 0 };
        if (jobs.Count == 0 && !hasUncovered) return;
        if (jobs.Count == 1 && !hasUncovered)
        {
            ReadbackJob single = jobs[0];
            if (single.Context.Map(single.Staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mapped).Failure)
            {
                throw new InvalidOperationException("Failed to map D3D11 staging texture for readback.");
            }

            try
            {
                ValidateMapping(single, mapped, dstBaseInt, dstStride, dstLength);
                CopyRotatedSubrect(
                    (byte*)mapped.DataPointer, (int)mapped.RowPitch,
                    single.SrcBox.Left, single.SrcBox.Top, single.SrcBox.Right - single.SrcBox.Left, single.SrcBox.Bottom - single.SrcBox.Top,
                    (byte*)dstBaseInt, dstStride, single.DstX, single.DstY, single.Rotation, parallel: true);
            }
            finally
            {
                single.Context.Unmap(single.Staging, 0);
            }
            return;
        }

        int effProcs = GetEffectiveProcessorCount();

        int jobCount = jobs.Count;
        List<ReadbackSlice> sliceList = new(Math.Max(jobCount * 16 + 16, 128));
        // Enqueue ready-immediately dead-corner fill slices at the front so workers can fill dead corners with zero wait
        // even while strip 0..N-1 are being mapped on the immediate-context thread!
        if (hasUncovered)
        {
            for (int r = 0; r < uncoveredRects!.Count; r++)
            {
                Rectangle rect = uncoveredRects[r];
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                int bands = (long)rect.Width * rect.Height >= 200_000
                    ? Math.Min(effProcs, Math.Max(1, rect.Height / 64))
                    : 1;
                for (int b = 0; b < bands; b++)
                {
                    sliceList.Add(new ReadbackSlice(-1 - r, b, bands));
                }
            }
        }

        for (int j = 0; j < jobCount; j++)
        {
            ReadbackJob job = jobs[j];
            int srcW = job.SrcBox.Right - job.SrcBox.Left;
            int srcH = job.SrcBox.Bottom - job.SrcBox.Top;
            bool useParallel = (long)srcW * srcH >= 200_000;
            int slices = !useParallel ? 1
                : (job.Rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270)
                    ? Math.Max(1, (srcH + 31) / 32)
                    : Math.Min(effProcs, Math.Max(1, srcH / 24));
            for (int s = 0; s < slices; s++)
            {
                sliceList.Add(new ReadbackSlice(j, s, slices));
            }
        }

        ReadbackSlice[] allSlices = sliceList.ToArray();
        int totalSlices = allSlices.Length;
        if (totalSlices == 0) return;
        IntPtr[] dataPtrs = new IntPtr[jobCount];
        int[] rowPitches = new int[jobCount];
        bool[] isMapped = new bool[jobCount];

        IProgressivePngSink? activeSink = progressivePng != null && progressivePng.IsBound ? progressivePng : null;
        int callerThreadId = Environment.CurrentManagedThreadId;
        int mappedCount = 0;
        int mappingFinished = jobCount == 0 ? 1 : 0;
        int nextSlice = -1;
        int activeWorkers = 0;
        int waitingWorkers = 0;
        Exception? failure = null;
        object gate = new();

        void NotifySliceReady(int dstY0, int dstY1, int sliceWidth)
        {
            if (activeSink != null && activeSink.OnRectCompleted(dstY0, dstY1, sliceWidth) &&
                Volatile.Read(ref waitingWorkers) > 0)
            {
                lock (gate) Monitor.PulseAll(gate);
            }
        }

        void ProcessOneSlice(ReadbackSlice slice)
        {
            if (slice.JobIndex < 0)
            {
                Rectangle rect = uncoveredRects![-1 - slice.JobIndex];
                int y0 = rect.Top + (int)((long)rect.Height * slice.SliceIndex / slice.SliceCount);
                int y1 = rect.Top + (int)((long)rect.Height * (slice.SliceIndex + 1) / slice.SliceCount);
                FillRectBandOpaqueBlack(dstBaseInt, dstStride, rect.X, rect.Width, y0, y1);
                NotifySliceReady(y0, y1, rect.Width);
                return;
            }

            ReadbackJob job = jobs[slice.JobIndex];
            byte* srcPtr = (byte*)dataPtrs[slice.JobIndex];
            int pitch = rowPitches[slice.JobIndex];
            int srcX0 = job.SrcBox.Left;
            int srcY0 = job.SrcBox.Top;
            int srcW = job.SrcBox.Right - srcX0;
            int srcH = job.SrcBox.Bottom - srcY0;

            if (job.Rotation is ModeRotation.Identity or ModeRotation.Unspecified)
            {
                int y0 = (int)((long)srcH * slice.SliceIndex / slice.SliceCount);
                int y1 = (int)((long)srcH * (slice.SliceIndex + 1) / slice.SliceCount);
                CopyRotatedSubrect(srcPtr, pitch, srcX0, srcY0 + y0, srcW, y1 - y0,
                    (byte*)dstBaseInt, dstStride, job.DstX, job.DstY + y0, job.Rotation, parallel: false);
                NotifySliceReady(job.DstY + y0, job.DstY + y1, srcW);
            }
            else if (job.Rotation == ModeRotation.Rotate180)
            {
                int y0 = (int)((long)srcH * slice.SliceIndex / slice.SliceCount);
                int y1 = (int)((long)srcH * (slice.SliceIndex + 1) / slice.SliceCount);
                CopyRotatedSubrect(srcPtr, pitch, srcX0, srcY0 + y0, srcW, y1 - y0,
                    (byte*)dstBaseInt, dstStride, job.DstX, job.DstY + (srcH - y1), job.Rotation, parallel: false);
                NotifySliceReady(job.DstY + (srcH - y1), job.DstY + (srcH - y0), srcW);
            }
            else if (slice.SliceCount == 1)
            {
                CopyRotatedSubrect(srcPtr, pitch, srcX0, srcY0, srcW, srcH,
                    (byte*)dstBaseInt, dstStride, job.DstX, job.DstY, job.Rotation, parallel: false);
                NotifySliceReady(job.DstY, job.DstY + srcW, srcH);
            }
            else
            {
                int y0 = slice.SliceIndex * 32;
                int y1 = Math.Min(srcH, y0 + 32);
                int bandH = y1 - y0;
                if (bandH <= 0) return;
                int dstOffX = job.Rotation == ModeRotation.Rotate90 ? (srcH - y1) : y0;
                CopyRotatedSubrect(srcPtr, pitch, srcX0, srcY0 + y0, srcW, bandH,
                    (byte*)dstBaseInt, dstStride, job.DstX + dstOffX, job.DstY, job.Rotation, parallel: false);
                NotifySliceReady(job.DstY, job.DstY + srcW, bandH);
            }
        }

        void DrainSlices()
        {
            object? pngWorkerState = null;
            try
            {
                int idx;
                while ((idx = Interlocked.Increment(ref nextSlice)) < totalSlices)
                {
                    if (Volatile.Read(ref failure) != null) continue;
                    ReadbackSlice slice = allSlices[idx];
                    if (slice.JobIndex >= 0 && Volatile.Read(ref mappedCount) <= slice.JobIndex)
                    {
                        while (Volatile.Read(ref mappedCount) <= slice.JobIndex &&
                               Volatile.Read(ref mappingFinished) == 0 &&
                               Volatile.Read(ref failure) == null)
                        {
                            // Opportunistically encode completed PNG bands + CF_DIB rows out of L2/L3 while waiting on early GPU PCIe DMA;
                            // stop before the final strip so slow E-cores never stall Unmap/handoff while still holding activeWorkers.
                            if (activeSink != null &&
                                Volatile.Read(ref mappedCount) < jobCount - 1 &&
                                activeSink.TryEncodeOneReadyBand(ref pngWorkerState))
                            {
                                continue;
                            }

                            lock (gate)
                            {
                                Interlocked.Increment(ref waitingWorkers);
                                try
                                {
                                    if (Volatile.Read(ref mappedCount) <= slice.JobIndex &&
                                        Volatile.Read(ref mappingFinished) == 0 &&
                                        Volatile.Read(ref failure) == null &&
                                        (activeSink == null || Volatile.Read(ref mappedCount) >= jobCount - 1 || !activeSink.HasReadyWork))
                                    {
                                        Monitor.Wait(gate);
                                    }
                                }
                                finally { Interlocked.Decrement(ref waitingWorkers); }
                            }
                        }
                        if (Volatile.Read(ref mappedCount) <= slice.JobIndex || Volatile.Read(ref failure) != null)
                        {
                            continue;
                        }
                    }

                    try
                    {
                        ProcessOneSlice(slice);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref failure, ex, null);
                        lock (gate) Monitor.PulseAll(gate);
                    }
                }
            }
            finally
            {
                // Hand off hot helper threads directly into continuous PNG+DIB24 draining AFTER detaching from
                // activeWorkers so the immediate-context thread can Unmap all staging textures immediately without
                // sleeping/re-waking 31 ThreadPool threads between screen readback and file streaming.
                bool continuePng = activeSink != null &&
                    activeSink.AllowContinueAfterReadback &&
                    Environment.CurrentManagedThreadId != callerThreadId &&
                    Volatile.Read(ref failure) == null &&
                    activeSink.TryEnterWorker();
                if (Interlocked.Decrement(ref activeWorkers) == 0)
                {
                    lock (gate) Monitor.PulseAll(gate);
                }
                if (continuePng)
                {
                    try
                    {
                        activeSink!.DrainRemainingBandsAfterReadback(ref pngWorkerState);
                    }
                    finally
                    {
                        activeSink!.ExitWorker();
                        if (pngWorkerState != null) activeSink.ReturnWorkerState(pngWorkerState);
                    }
                }
                else if (pngWorkerState != null)
                {
                    activeSink?.ReturnWorkerState(pngWorkerState);
                }
            }
        }

        try
        {
            // Spawn workers BEFORE Context.Map(j0) when dead-corner fill slices exist so workers fill uncovered regions
            // completely in parallel with any PCIe Map synchronization on strip 0!
            bool spawnedEarly = false;
            int helperCount = Math.Min(totalSlices, effProcs) - 1;
            Action workerAction = DrainSlices;

            void SpawnHelpers()
            {
                if (spawnedEarly) return;
                spawnedEarly = true;
                for (int w = 0; w < helperCount; w++)
                {
                    Interlocked.Increment(ref activeWorkers);
                    if (!ThreadPool.UnsafeQueueUserWorkItem(static state => state(), workerAction, preferLocal: false))
                    {
                        Interlocked.Decrement(ref activeWorkers);
                        break;
                    }
                }
            }

            if (hasUncovered)
            {
                SpawnHelpers();
            }

            for (int j = 0; j < jobCount; j++)
            {
                ReadbackJob job = jobs[j];
                if (job.Context.Map(job.Staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mj).Failure)
                {
                    throw new InvalidOperationException("Failed to map D3D11 staging texture for readback.");
                }
                isMapped[j] = true;
                ValidateMapping(job, mj, dstBaseInt, dstStride, dstLength);
                dataPtrs[j] = mj.DataPointer;
                rowPitches[j] = (int)mj.RowPitch;
                if (j == 0 && !spawnedEarly)
                {
                    Volatile.Write(ref mappedCount, 1);
                    SpawnHelpers();
                }
                else
                {
                    Volatile.Write(ref mappedCount, j + 1);
                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref waitingWorkers) > 0)
                    {
                        lock (gate) Monitor.PulseAll(gate);
                    }
                }
            }

            if (!spawnedEarly)
            {
                SpawnHelpers();
            }

            lock (gate)
            {
                Volatile.Write(ref mappingFinished, 1);
                Monitor.PulseAll(gate);
            }

            Interlocked.Increment(ref activeWorkers);
            DrainSlices();
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref failure, ex, null);
            lock (gate)
            {
                Volatile.Write(ref mappingFinished, 1);
                Monitor.PulseAll(gate);
            }
        }
        finally
        {
            // Wait for every active readback worker to finish reading staging memory BEFORE unmapping any D3D11 staging texture.
            lock (gate)
            {
                while (Volatile.Read(ref activeWorkers) != 0)
                {
                    Monitor.Wait(gate);
                }
            }

            if (activeSink != null)
            {
                if (Volatile.Read(ref failure) == null) activeSink.MarkReadbackComplete();
                else activeSink.CancelAndWait();
            }

            for (int j = 0; j < jobCount; j++)
            {
                if (isMapped[j])
                {
                    jobs[j].Context.Unmap(jobs[j].Staging, 0);
                }
            }
        }

        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private static void ValidateMapping(ReadbackJob job, MappedSubresource mapped, IntPtr destination, int stride, int length)
    {
        Texture2DDescription desc = job.Staging.Description;
        Box box = job.SrcBox;
        ValidateBox(box, desc);
        int pitch = checked((int)mapped.RowPitch);
        bool transpose = job.Rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270;
        int sourceWidth = box.Right - box.Left, sourceHeight = box.Bottom - box.Top;
        checked
        {
            if (mapped.DataPointer == IntPtr.Zero || pitch <= 0 || box.Right * 4 > pitch ||
                ((long)box.Bottom - 1) * pitch + box.Right * 4 > (long)desc.Height * pitch ||
                job.DstW != (transpose ? sourceHeight : sourceWidth) || job.DstH != (transpose ? sourceWidth : sourceHeight) ||
                destination == IntPtr.Zero || job.DstX < 0 || job.DstY < 0 || stride <= 0 ||
                (job.DstX + job.DstW) * 4 > stride ||
                (long)(job.DstY + job.DstH - 1) * stride + (job.DstX + job.DstW) * 4 > length)
                throw new InvalidOperationException("Invalid mapped desktop or destination extent.");
        }
    }

    private static void DispatchWorkStealing(int itemCount, Action<int> body)
    {
        if (itemCount <= 1)
        {
            if (itemCount == 1) body(0);
            return;
        }

        int workers = Math.Min(itemCount, GetEffectiveProcessorCount());
        int next = -1, pending = itemCount;
        Exception? failure = null;
        object completion = new();

        void Work()
        {
            int idx;
            while ((idx = Interlocked.Increment(ref next)) < itemCount)
            {
                try
                {
                    body(idx);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ex, null);
                }

                if (Interlocked.Decrement(ref pending) == 0)
                {
                    lock (completion) Monitor.Pulse(completion);
                }
            }
        }

        Action work = Work;
        try
        {
            for (int i = 1; i < workers; i++)
            {
                ThreadPool.UnsafeQueueUserWorkItem(static state => state(), work, preferLocal: false);
            }
        }
        finally
        {
            Work();
            lock (completion)
            {
                while (Volatile.Read(ref pending) != 0) Monitor.Wait(completion);
            }
        }

        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    /// <summary>
    /// Copies a sub-rectangle from a mapped BGRA texture into the destination virtual desktop buffer, applying
    /// clockwise DXGI ModeRotation and forcing every pixel's alpha byte to 255 in a single pass.
    /// </summary>
    private static void CopyRotatedSubrect(byte* srcBase, int srcPitch, int srcX0, int srcY0, int srcW, int srcH,
        byte* dstBase, int dstStride, int dstX0, int dstY0, ModeRotation rotation, bool parallel)
    {
        if (srcW <= 0 || srcH <= 0) return;

        IntPtr srcBaseInt = (IntPtr)srcBase;
        IntPtr dstBaseInt = (IntPtr)dstBase;
        bool useParallel = parallel && (long)srcW * srcH >= 200_000;

        if (rotation is ModeRotation.Identity or ModeRotation.Unspecified)
        {
            int bands = useParallel ? Math.Min(GetEffectiveProcessorCount(), Math.Max(1, srcH / 48)) : 1;
            void CopyBand(int y0, int y1)
            {
                byte* sb = (byte*)srcBaseInt;
                byte* db = (byte*)dstBaseInt;

                if (Avx2.IsSupported)
                {
                    Vector256<uint> alpha256 = Vector256.Create(0xFF000000u);
                    for (int y = y0; y < y1; y++)
                    {
                        uint* s = (uint*)(sb + (long)(srcY0 + y) * srcPitch) + srcX0;
                        uint* d = (uint*)(db + (long)(dstY0 + y) * dstStride) + dstX0;
                        int x = 0;
                        // Peel 0..7 pixels until source is 32-byte aligned so VMOVNTDQA engages Intel's USWC streaming load buffers.
                        while (x < srcW && (((nuint)(s + x)) & 31) != 0)
                        {
                            d[x] = s[x] | 0xFF000000u;
                            x++;
                        }
                        for (; x <= srcW - 32; x += 32)
                        {
                            Vector256<uint> v0 = Avx2.LoadAlignedVector256NonTemporal((byte*)(s + x)).AsUInt32();
                            Vector256<uint> v1 = Avx2.LoadAlignedVector256NonTemporal((byte*)(s + x + 8)).AsUInt32();
                            Vector256<uint> v2 = Avx2.LoadAlignedVector256NonTemporal((byte*)(s + x + 16)).AsUInt32();
                            Vector256<uint> v3 = Avx2.LoadAlignedVector256NonTemporal((byte*)(s + x + 24)).AsUInt32();
                            Avx.Store(d + x, Avx2.Or(v0, alpha256));
                            Avx.Store(d + x + 8, Avx2.Or(v1, alpha256));
                            Avx.Store(d + x + 16, Avx2.Or(v2, alpha256));
                            Avx.Store(d + x + 24, Avx2.Or(v3, alpha256));
                        }
                        for (; x <= srcW - 8; x += 8)
                        {
                            Vector256<uint> v = Avx2.LoadAlignedVector256NonTemporal((byte*)(s + x)).AsUInt32();
                            Avx.Store(d + x, Avx2.Or(v, alpha256));
                        }
                        for (; x < srcW; x++) d[x] = s[x] | 0xFF000000u;
                    }
                    Sse2.MemoryFence();
                    return;
                }

                Vector<uint> alpha = new(0xFF000000u);
                int vecLen = Vector<uint>.Count;
                for (int y = y0; y < y1; y++)
                {
                    uint* s = (uint*)(sb + (long)(srcY0 + y) * srcPitch) + srcX0;
                    uint* d = (uint*)(db + (long)(dstY0 + y) * dstStride) + dstX0;
                    int x = 0;
                    for (; x <= srcW - vecLen; x += vecLen)
                    {
                        (new Vector<uint>(new ReadOnlySpan<uint>(s + x, vecLen)) | alpha)
                            .CopyTo(new Span<uint>(d + x, vecLen));
                    }
                    for (; x < srcW; x++) d[x] = s[x] | 0xFF000000u;
                }
            }

            if (bands <= 1) CopyBand(0, srcH);
            else DispatchWorkStealing(bands, b => CopyBand((int)((long)srcH * b / bands), (int)((long)srcH * (b + 1) / bands)));
            return;
        }

        if (rotation == ModeRotation.Rotate180)
        {
            int bands = useParallel ? Math.Min(GetEffectiveProcessorCount(), Math.Max(1, srcH / 48)) : 1;
            void CopyBand180(int y0, int y1)
            {
                byte* sb = (byte*)srcBaseInt;
                byte* db = (byte*)dstBaseInt;
                for (int y = y0; y < y1; y++)
                {
                    uint* s = (uint*)(sb + (long)(srcY0 + y) * srcPitch) + srcX0;
                    uint* d = (uint*)(db + (long)(dstY0 + (srcH - 1 - y)) * dstStride) + dstX0;
                    for (int x = 0; x < srcW; x++)
                    {
                        d[srcW - 1 - x] = s[x] | 0xFF000000u;
                    }
                }
            }

            if (bands <= 1) CopyBand180(0, srcH);
            else DispatchWorkStealing(bands, b => CopyBand180((int)((long)srcH * b / bands), (int)((long)srcH * (b + 1) / bands)));
            return;
        }

        // Rotate90 (dx = srcH - 1 - y, dy = x) or Rotate270 (dx = y, dy = srcW - 1 - x) using 32x32 cache-friendly tiles.
        bool rot90 = rotation == ModeRotation.Rotate90;
        const int Tile = 32;
        int tileRows = (srcH + Tile - 1) / Tile;

        void CopyTileRow(int tr)
        {
            byte* sb = (byte*)srcBaseInt;
            byte* db = (byte*)dstBaseInt;
            int y0 = tr * Tile;
            int y1 = Math.Min(srcH, y0 + Tile);

            for (int x0 = 0; x0 < srcW; x0 += Tile)
            {
                int x1 = Math.Min(srcW, x0 + Tile);
                for (int y = y0; y < y1; y++)
                {
                    uint* sRow = (uint*)(sb + (long)(srcY0 + y) * srcPitch) + srcX0;
                    int dx = rot90 ? (srcH - 1 - y) : y;
                    int absDstX = dstX0 + dx;

                    if (rot90)
                    {
                        for (int x = x0; x < x1; x++)
                        {
                            uint* dRow = (uint*)(db + (long)(dstY0 + x) * dstStride);
                            dRow[absDstX] = sRow[x] | 0xFF000000u;
                        }
                    }
                    else
                    {
                        for (int x = x0; x < x1; x++)
                        {
                            uint* dRow = (uint*)(db + (long)(dstY0 + (srcW - 1 - x)) * dstStride);
                            dRow[absDstX] = sRow[x] | 0xFF000000u;
                        }
                    }
                }
            }
        }

        if (!useParallel || tileRows <= 1)
        {
            for (int tr = 0; tr < tileRows; tr++) CopyTileRow(tr);
        }
        else
        {
            DispatchWorkStealing(tileRows, CopyTileRow);
        }
    }

    private static SKBitmap RentPooledBitmap(int width, int height, out IntPtr pixelPtr)
    {
        int stride = checked(width * 4);
        int byteCount = checked(stride * height);
        int epoch;
        long maxReuseBytes = byteCount + (byteCount >> 2); // best-fit reuse within 1.25x avoids churn across varying crops

        if (byteCount >= NativePoolMinBytes)
        {
            IntPtr nativePtr = IntPtr.Zero;
            int allocBytes = byteCount;
            lock (PoolLock)
            {
                epoch = _poolEpoch;
                if (_nativeBufferPools.TryGetValue(byteCount, out Stack<IntPtr>? exactNative) && exactNative.Count > 0)
                {
                    nativePtr = exactNative.Pop();
                    allocBytes = byteCount;
                    _totalPooledBytes -= byteCount;
                    if (exactNative.Count == 0) _nativeBufferPools.Remove(byteCount);
                }
                else
                {
                    int bestKey = -1;
                    foreach (KeyValuePair<int, Stack<IntPtr>> kv in _nativeBufferPools)
                    {
                        if (kv.Value.Count > 0 && kv.Key >= byteCount && kv.Key <= maxReuseBytes &&
                            (bestKey < 0 || kv.Key < bestKey))
                        {
                            bestKey = kv.Key;
                        }
                    }

                    if (bestKey >= 0)
                    {
                        Stack<IntPtr> stack = _nativeBufferPools[bestKey];
                        nativePtr = stack.Pop();
                        allocBytes = bestKey;
                        _totalPooledBytes -= bestKey;
                        if (stack.Count == 0) _nativeBufferPools.Remove(bestKey);
                    }
                }
            }

            if (nativePtr == IntPtr.Zero)
            {
                nativePtr = (IntPtr)NativeMemory.AlignedAlloc((nuint)byteCount, 64);
                allocBytes = byteCount;
            }

            pixelPtr = nativePtr;
            SKBitmap nativeBitmap = new();
            IntPtr capturedPtr = nativePtr;
            int capturedLen = allocBytes;
            int nativeReleased = 0;

            void ReleaseNativeOnce()
            {
                if (Interlocked.Exchange(ref nativeReleased, 1) == 0)
                {
                    ReturnPooledNativeBuffer(capturedPtr, capturedLen, epoch);
                }
            }

            try
            {
                if (!nativeBitmap.InstallPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul),
                    pixelPtr, stride, (_, _) => ReleaseNativeOnce()))
                {
                    throw new InvalidOperationException("Unable to install pooled native pixel buffer into SKBitmap.");
                }
                return nativeBitmap;
            }
            catch
            {
                ReleaseNativeOnce();
                nativeBitmap.Dispose();
                throw;
            }
        }

        byte[] buffer;
        lock (PoolLock)
        {
            epoch = _poolEpoch;
            if (_bufferPools.TryGetValue(byteCount, out Stack<byte[]>? exactStack) && exactStack.Count > 0)
            {
                buffer = exactStack.Pop();
                _totalPooledBytes -= buffer.Length;
                if (exactStack.Count == 0) _bufferPools.Remove(byteCount);
            }
            else
            {
                int bestKey = -1;
                foreach (KeyValuePair<int, Stack<byte[]>> kv in _bufferPools)
                {
                    if (kv.Value.Count > 0 && kv.Key >= byteCount && kv.Key <= maxReuseBytes &&
                        (bestKey < 0 || kv.Key < bestKey))
                    {
                        bestKey = kv.Key;
                    }
                }

                if (bestKey >= 0)
                {
                    Stack<byte[]> stack = _bufferPools[bestKey];
                    buffer = stack.Pop();
                    _totalPooledBytes -= buffer.Length;
                    if (stack.Count == 0) _bufferPools.Remove(bestKey);
                }
                else
                {
                    buffer = GC.AllocateUninitializedArray<byte>(byteCount, pinned: true);
                }
            }
        }

        SKBitmap bitmap = new();
        fixed (byte* data = buffer) pixelPtr = (IntPtr)data;
        byte[] capturedBuffer = buffer;
        int released = 0;

        void ReleaseOnce()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                ReturnPooledBuffer(capturedBuffer, epoch);
            }
        }

        try
        {
            if (!bitmap.InstallPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul),
                pixelPtr, stride, (_, _) => ReleaseOnce()))
            {
                throw new InvalidOperationException("Unable to install pooled pixel buffer into SKBitmap.");
            }
            return bitmap;
        }
        catch
        {
            ReleaseOnce();
            bitmap.Dispose();
            throw;
        }
    }

    private static int CountTotalPooledBuffersLocked()
    {
        int totalBuffers = 0;
        foreach (Stack<byte[]> s in _bufferPools.Values) totalBuffers += s.Count;
        foreach (Stack<IntPtr> s in _nativeBufferPools.Values) totalBuffers += s.Count;
        return totalBuffers;
    }

    private static void ReturnPooledNativeBuffer(IntPtr ptr, int allocBytes, int epoch)
    {
        if (ptr == IntPtr.Zero) return;
        bool returned = false;
        lock (PoolLock)
        {
            if (epoch == _poolEpoch &&
                allocBytes <= MaxTotalPooledBytes &&
                CountTotalPooledBuffersLocked() < MaxPooledBuffers &&
                _totalPooledBytes + allocBytes <= MaxTotalPooledBytes)
            {
                if (!_nativeBufferPools.TryGetValue(allocBytes, out Stack<IntPtr>? stack))
                {
                    stack = new Stack<IntPtr>(MaxBuffersPerSize);
                    _nativeBufferPools[allocBytes] = stack;
                }
                if (stack.Count < MaxBuffersPerSize)
                {
                    stack.Push(ptr);
                    _totalPooledBytes += allocBytes;
                    returned = true;
                }
            }
        }

        if (!returned)
        {
            NativeMemory.AlignedFree((void*)ptr);
        }
    }

    private static void ReturnPooledBuffer(byte[] buffer, int epoch)
    {
        lock (PoolLock)
        {
            if (epoch != _poolEpoch) return;
            if (buffer.Length > MaxTotalPooledBytes) return;
            if (CountTotalPooledBuffersLocked() >= MaxPooledBuffers || _totalPooledBytes + buffer.Length > MaxTotalPooledBytes)
            {
                return;
            }
            if (!_bufferPools.TryGetValue(buffer.Length, out Stack<byte[]>? stack))
            {
                stack = new Stack<byte[]>(MaxBuffersPerSize);
                _bufferPools[buffer.Length] = stack;
            }
            if (stack.Count < MaxBuffersPerSize)
            {
                stack.Push(buffer);
                _totalPooledBytes += buffer.Length;
            }
        }
    }

    private static void ClearBufferPools()
    {
        List<IntPtr>? toFree = null;
        lock (PoolLock)
        {
            _poolEpoch++;
            _bufferPools.Clear();
            foreach (Stack<IntPtr> stack in _nativeBufferPools.Values)
            {
                while (stack.Count > 0)
                {
                    (toFree ??= new List<IntPtr>(4)).Add(stack.Pop());
                }
            }
            _nativeBufferPools.Clear();
            _totalPooledBytes = 0;
        }

        if (toFree != null)
        {
            for (int i = 0; i < toFree.Count; i++)
            {
                NativeMemory.AlignedFree((void*)toFree[i]);
            }
        }
    }

    private static void DisposeAllLocked()
    {
        _cachedDpiGeneration = -1;
        foreach (OutputSlot slot in _outputs)
        {
            slot.ReleaseTransient();
        }
        _outputs.Clear();

        foreach (AdapterSession adapter in _adapters)
        {
            adapter.Release();
        }
        _adapters.Clear();

        _factory?.Dispose();
        _factory = null;
        _topologyInitialized = false;
        _hasTopoTimeStamp = false;
        Volatile.Write(ref _hasWarmDevice, false);
    }

    internal sealed class AdapterSession(IDXGIAdapter1 adapter)
    {
        // Snapshot texture pairs given back by disposed tiles. Bounded to a few outputs' worth (the pairs a capture
        // already held) and kept only briefly: long enough for a back-to-back capture to reuse them, short enough that
        // one capture does not keep an extra desktop's worth of GPU memory until the idle release.
        private const int MaxPooledTileSets = 4;
        private const int PooledTileSetHoldMilliseconds = 3000;

        private int _references = 1;
        private readonly List<(ID3D11Texture2D? Tex, int W, int H)> _subrectStagings = [];
        private readonly List<TileTextureSet> _tileTexturePool = [];
        private Timer? _tileTexturePoolExpiry;
        private bool _released;
        private ID3D11Texture2D? _patchStaging;
        private int _patchW;
        private int _patchH;
        private ID3D11Texture2D?[]? _ringStagings;
        private int _ringW;
        private int _ringH;
        private ID3D11Query? _eventQuery;

        public IDXGIAdapter1 Adapter { get; } = adapter;
        public ID3D11Device? Device { get; private set; }
        public ID3D11DeviceContext? Context { get; private set; }
        public bool IsReleased => _released;
        public void Retain() => Interlocked.Increment(ref _references);

        /// <summary>Takes a free texture pair of exactly this size. Caller holds <see cref="SyncLock"/>.</summary>
        public bool TryTakePooledTileTextures(int width, int height,
            [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TileTextureSet set)
        {
            for (int i = 0; i < _tileTexturePool.Count; i++)
            {
                if (_tileTexturePool[i].Width == width && _tileTexturePool[i].Height == height)
                {
                    set = _tileTexturePool[i];
                    _tileTexturePool.RemoveAt(i);
                    return true;
                }
            }

            set = null;
            return false;
        }

        /// <summary>
        /// Keeps a disposed tile's pair for the next capture, or frees it when the pool is full or this session is
        /// gone. ANGLE has torn down its bindings by then (the overlay retires them before the snapshot, and a snapshot
        /// whose teardown was abandoned or timed out forbids pooling, so its tiles never get here), and the next writer
        /// is this device's own context, so the reuse is ordered after every earlier read. Caller holds
        /// <see cref="SyncLock"/>.
        /// </summary>
        public void ReturnTileTextures(TileTextureSet set)
        {
            bool keep = !_released && Device != null && _tileTexturePool.Count < MaxPooledTileSets;
            if (keep)
            {
                try
                {
                    keep = !Device!.DeviceRemovedReason.Failure;
                }
                catch
                {
                    keep = false;
                }
            }

            if (keep)
            {
                _tileTexturePool.Add(set);

                // Re-armed by every return, so when it fires the pairs left have gone unused for about the hold (one returned
                // while the callback already waits for the lock is freed early; that only costs a re-allocation).
                _tileTexturePoolExpiry ??= new Timer(static state => ((AdapterSession)state!).ExpireTileTexturePool(),
                    this, Timeout.Infinite, Timeout.Infinite);
                _tileTexturePoolExpiry.Change(PooledTileSetHoldMilliseconds, Timeout.Infinite);
            }
            else
            {
                DisposeTileTextures(set);
            }
        }

        private void ExpireTileTexturePool()
        {
            lock (SyncLock)
            {
                if (_released || _tileTexturePool.Count == 0)
                {
                    return;
                }

                ClearTileTexturePool();
                // Direct3D frees released textures only at the next flush; without one they stayed allocated until the
                // next capture or idle release.
                try
                {
                    Context?.Flush();
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "Flushing a capture device failed.");
                }
            }
        }

        public void ClearTileTexturePool()
        {
            foreach (TileTextureSet set in _tileTexturePool)
            {
                DisposeTileTextures(set);
            }

            _tileTexturePool.Clear();
        }

        /// <summary>
        /// Frees any pooled snapshot tiles and flushes the context so a later trim can retire their driver backing.
        /// Caller holds <see cref="SyncLock"/>.
        /// </summary>
        public void ReleasePooledTilesAndFlush()
        {
            if (_released || _tileTexturePool.Count == 0) return;
            ClearTileTexturePool();
            try
            {
                Context?.Flush();
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "Flushing a capture device after releasing pooled tiles failed.");
            }
        }

        /// <summary>
        /// Flushes and trims the capture device without clearing context state (the keeper may own state between ticks).
        /// Caller holds <see cref="SyncLock"/>. Returns true when <c>IDXGIDevice3.Trim()</c> executed on this adapter.
        /// </summary>
        public bool FlushAndTrim()
        {
            if (_released || Device == null) return false;
            try
            {
                Context?.Flush();
                using IDXGIDevice3? dxgi3 = Device.QueryInterfaceOrNull<IDXGIDevice3>();
                if (dxgi3 == null) return false;
                dxgi3.Trim();
                return true;
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "DXGI deferred idle device trim failed.");
                return false;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _references) != 0) return;
            _released = true;
            _tileTexturePoolExpiry?.Dispose();
            _tileTexturePoolExpiry = null;
            ClearTileTexturePool();
            foreach ((ID3D11Texture2D? tex, _, _) in _subrectStagings)
            {
                tex?.Dispose();
            }
            _subrectStagings.Clear();
            _patchStaging?.Dispose();
            _patchStaging = null;
            _patchW = 0;
            _patchH = 0;
            ReleaseDirectRingStagings();
            _eventQuery?.Dispose();
            _eventQuery = null;
            ID3D11DeviceContext? context = Context;
            Context = null;
            context?.Dispose();
            ID3D11Device? device = Device;
            Device = null;
            device?.Dispose();
            Adapter.Dispose();
        }

        public void ReleaseTransientResourcesAndTrim()
        {
            ClearTileTexturePool();
            foreach ((ID3D11Texture2D? tex, _, _) in _subrectStagings)
            {
                tex?.Dispose();
            }
            _subrectStagings.Clear();
            _patchStaging?.Dispose();
            _patchStaging = null;
            _patchW = 0;
            _patchH = 0;
            ReleaseDirectRingStagings();
            _eventQuery?.Dispose();
            _eventQuery = null;

            try
            {
                Context?.ClearState();
                Context?.Flush();
                using IDXGIDevice3? dxgi3 = Device?.QueryInterfaceOrNull<IDXGIDevice3>();
                dxgi3?.Trim();
                // A second Flush + Trim immediately retires deferred staging-texture backing slabs queued by the first pass.
                Context?.Flush();
                dxgi3?.Trim();
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "DXGI idle device trim failed.");
            }
        }

        /// <summary>
        /// The keeper is making this adapter's device outside <see cref="SyncLock"/> (see <see cref="RefreshLink"/>).
        /// Meanwhile nobody else makes one, and captures go to GDI (see _devicesBeingMade). Read and written under SyncLock.
        /// </summary>
        public bool DeviceBeingMade { get; private set; }

        /// <summary>Marks the adapter for the keeper's device build. Caller holds <see cref="SyncLock"/>.</summary>
        public void MarkDeviceBeingMade()
        {
            if (DeviceBeingMade) return;
            DeviceBeingMade = true;
            Volatile.Write(ref _devicesBeingMade, _devicesBeingMade + 1);
        }

        /// <summary>Ends the mark (the build is over or was not started). Caller holds <see cref="SyncLock"/>.</summary>
        public void ClearDeviceBeingMade()
        {
            if (!DeviceBeingMade) return;
            DeviceBeingMade = false;
            Volatile.Write(ref _devicesBeingMade, _devicesBeingMade - 1);
        }

        public bool EnsureDevice()
        {
            if (Device != null && Context != null) return true;
            if (DeviceBeingMade) return false;
            if (TryTakePrestartedDeviceHook is { } tryTakePrestarted)
            {
                if (tryTakePrestarted(Adapter, PrestartJoinTimeoutMs, out ID3D11Device? preDev, out ID3D11DeviceContext? preCtx, out bool timedOut))
                {
                    if (preDev != null && preCtx != null)
                    {
                        if (TryAdoptDevice(preDev, preCtx))
                        {
                            return true;
                        }
                        preCtx.Dispose();
                        preDev.Dispose();
                        return Device != null && Context != null;
                    }
                }
                if (timedOut)
                {
                    LastRefusal = "a prestarted graphics device timed out";
                    return false;
                }
            }
            if (!TryCreateDevice(Adapter, out ID3D11Device? dev, out ID3D11DeviceContext? ctx)) return false;
            Device = dev;
            Context = ctx;
            Volatile.Write(ref _hasWarmDevice, true);
            OnWarmDeviceCreatedHook?.Invoke();
            return true;
        }

        /// <summary>Makes a device on <paramref name="adapter"/>; needs no lock (the caller keeps the adapter alive).</summary>
        public static bool TryCreateDevice(IDXGIAdapter1 adapter,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ID3D11Device? device,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ID3D11DeviceContext? context)
        {
            if (D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? dev, out ID3D11DeviceContext? ctx).Failure ||
                dev == null || ctx == null)
            {
                ctx?.Dispose();
                dev?.Dispose();
                device = null;
                context = null;
                return false;
            }

            device = dev;
            context = ctx;
            return true;
        }

        /// <summary>
        /// Takes a device the keeper made outside the lock, unless this session was let go meanwhile (shutdown) or already
        /// has one. Caller holds <see cref="SyncLock"/>; on false the caller disposes the device.
        /// </summary>
        public bool TryAdoptDevice(ID3D11Device device, ID3D11DeviceContext context)
        {
            if (_released || Device != null || Context != null) return false;
            Device = device;
            Context = context;
            Volatile.Write(ref _hasWarmDevice, true);
            OnWarmDeviceCreatedHook?.Invoke();
            return true;
        }

        public ID3D11Query EnsureEventQuery()
        {
            return _eventQuery ??= Device!.CreateQuery(new QueryDescription(QueryType.Event));
        }

        public ID3D11Texture2D CreateTransientStagingTexture(int width, int height)
        {
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height),
                    "Staging texture dimensions must be positive.");
            }

            return Device!.CreateTexture2D(new Texture2DDescription
            {
                Width = checked((uint)width),
                Height = checked((uint)height),
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            });
        }

        public bool HasSubrectStagingAtLeast(int slotIndex, int width, int height)
        {
            if ((uint)slotIndex >= (uint)_subrectStagings.Count) return false;
            (ID3D11Texture2D? existing, int existingW, int existingH) = _subrectStagings[slotIndex];
            return existing != null && existingW >= width && existingH >= height;
        }

        public ID3D11Texture2D EnsureSubrectStagingTexture(int slotIndex, int width, int height)
        {
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height),
                    "Staging texture dimensions must be positive.");
            }

            while (_subrectStagings.Count <= slotIndex)
            {
                _subrectStagings.Add((null, 0, 0));
            }

            (ID3D11Texture2D? existing, int existingW, int existingH) = _subrectStagings[slotIndex];
            if (existing != null && existingW >= width && existingH >= height)
            {
                return existing;
            }

            int newW = Math.Max(width, existingW);
            int newH = Math.Max(height, existingH);
            existing?.Dispose();
            _subrectStagings[slotIndex] = (null, 0, 0);

            ID3D11Texture2D tex = Device!.CreateTexture2D(new Texture2DDescription
            {
                Width = checked((uint)newW),
                Height = checked((uint)newH),
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            });
            _subrectStagings[slotIndex] = (tex, newW, newH);
            return tex;
        }

        public bool HasDirectRingSlot(int slotIndex, int width, int height) =>
            _ringStagings != null && (uint)slotIndex < (uint)_ringStagings.Length &&
            _ringW >= width && _ringH >= height && _ringStagings[slotIndex] != null;

        public void PrepareDirectRingSlotArray(int width, int height)
        {
            const int slotCount = 3;
            if (_ringStagings == null || _ringStagings.Length != slotCount || _ringW < width || _ringH < height)
            {
                int newW = Math.Max(width, _ringW);
                int newH = Math.Max(height, _ringH);
                ReleaseDirectRingStagings();
                _ringStagings = new ID3D11Texture2D?[slotCount];
                _ringW = newW;
                _ringH = newH;
            }
        }

        public ID3D11Texture2D CreateDirectRingTextureFreeThreaded(int width, int height)
        {
            return Device!.CreateTexture2D(new Texture2DDescription
            {
                Width = checked((uint)width),
                Height = checked((uint)height),
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            });
        }

        public ID3D11Texture2D EnsureDirectRingSlot(int slotIndex, int width, int height)
        {
            const int slotCount = 3;
            if ((uint)slotIndex >= slotCount)
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex));
            }
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height),
                    "Ring staging texture dimensions must be positive.");
            }

            PrepareDirectRingSlotArray(width, height);

            ID3D11Texture2D? existing = _ringStagings![slotIndex];
            if (existing != null)
            {
                return existing;
            }

            ID3D11Texture2D tex = CreateDirectRingTextureFreeThreaded(_ringW, _ringH);
            _ringStagings[slotIndex] = tex;
            return tex;
        }

        public void ReleaseDirectRingStagings()
        {
            ID3D11Texture2D?[]? ring = _ringStagings;
            _ringStagings = null;
            _ringW = 0;
            _ringH = 0;
            if (ring == null) return;
            for (int i = 0; i < ring.Length; i++)
            {
                ring[i]?.Dispose();
                ring[i] = null;
            }
        }

        public ID3D11Texture2D EnsurePatchStagingTexture(int width, int height)
        {
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height),
                    "Patch staging texture dimensions must be positive.");
            }

            if (_patchStaging != null && _patchW >= width && _patchH >= height)
            {
                return _patchStaging;
            }

            int newW = Math.Max(width, _patchW);
            int newH = Math.Max(height, _patchH);
            _patchStaging?.Dispose();
            _patchStaging = null;
            _patchW = 0;
            _patchH = 0;

            ID3D11Texture2D tex = Device!.CreateTexture2D(new Texture2DDescription
            {
                Width = checked((uint)newW),
                Height = checked((uint)newH),
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            });
            _patchStaging = tex;
            _patchW = newW;
            _patchH = newH;
            return tex;
        }
    }

    private sealed class OutputSlot(AdapterSession adapter, uint outputIndex, string deviceName,
        Rectangle bounds, ModeRotation rotation, int texWidth, int texHeight, bool isHdr)
    {
        public AdapterSession Adapter { get; } = adapter;
        public uint OutputIndex { get; } = outputIndex;
        public string DeviceName { get; } = deviceName;
        public Rectangle Bounds { get; } = bounds;
        public ModeRotation Rotation { get; set; } = rotation;
        public int TexWidth { get; set; } = texWidth;
        public int TexHeight { get; set; } = texHeight;
        public bool IsHdr { get; } = isHdr;

        public IDXGIOutputDuplication? Duplication { get; set; }
        public ID3D11Texture2D? LastFrameTexture { get; set; }
        public ID3D11Texture2D? StagingTexture { get; set; }
        public bool HasInitialFrame { get; set; }
        public bool HasPointerState { get; set; }
        public bool SeparatePointerVisible { get; set; }

        public bool Matches(OutputDescription desc) =>
            desc.AttachedToDesktop && desc.Rotation == Rotation &&
            string.Equals(desc.DeviceName, DeviceName, StringComparison.OrdinalIgnoreCase) &&
            desc.DesktopCoordinates.Left == Bounds.Left && desc.DesktopCoordinates.Top == Bounds.Top &&
            desc.DesktopCoordinates.Right == Bounds.Right && desc.DesktopCoordinates.Bottom == Bounds.Bottom;

        /// <summary>
        /// The unrotated output split into horizontal bands of about 360 rows, each in its own staging texture, so the
        /// CPU copies band k while the GPU still moves band k+1 over PCIe; with one staging texture Map waits for the
        /// whole transfer first. The bands depend only on the output size, so captures of any size share them, and
        /// together they are no larger than the single full-size staging texture they replace.
        /// </summary>
        public ID3D11Texture2D[]? StagingStrips { get; private set; }

        private const int TargetStripRows = 360;

        public ID3D11Texture2D[] EnsureStagingStrips(out int stripRows)
        {
            int count = (TexHeight + TargetStripRows - 1) / TargetStripRows;
            int stripHeight = (TexHeight + count - 1) / count;
            stripRows = stripHeight;
            if (StagingStrips is { } existing && existing.Length == count &&
                existing[0].Description.Width == (uint)TexWidth && existing[0].Description.Height == (uint)stripHeight)
            {
                return existing;
            }

            ReleaseStagingStrips();
            ID3D11Texture2D[] strips = new ID3D11Texture2D[count];
            int created = 0;
            try
            {
                for (; created < count; created++)
                {
                    strips[created] = Adapter.Device!.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)TexWidth,
                        Height = (uint)stripHeight,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        BindFlags = BindFlags.None,
                        CPUAccessFlags = CpuAccessFlags.Read,
                        MiscFlags = ResourceOptionFlags.None
                    });
                }
            }
            catch
            {
                for (int i = 0; i < created; i++) strips[i].Dispose();
                throw;
            }

            StagingStrips = strips;
            return strips;
        }

        public void ReleaseStagingStrips()
        {
            if (StagingStrips == null) return;
            foreach (ID3D11Texture2D strip in StagingStrips) strip.Dispose();
            StagingStrips = null;
        }

        public ID3D11Texture2D EnsureStagingTexture()
        {
            if (StagingTexture != null &&
                StagingTexture.Description.Width == (uint)TexWidth &&
                StagingTexture.Description.Height == (uint)TexHeight)
            {
                return StagingTexture;
            }

            StagingTexture?.Dispose();
            StagingTexture = null;
            StagingTexture = Adapter.Device!.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)TexWidth,
                Height = (uint)TexHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            });
            return StagingTexture;
        }

        public void ReleaseDuplication()
        {
            Duplication?.Dispose();
            Duplication = null;
            HasInitialFrame = false;
            HasPointerState = false;
            SeparatePointerVisible = false;
        }

        public void ReleaseStaging()
        {
            StagingTexture?.Dispose();
            StagingTexture = null;
            ReleaseStagingStrips();
        }

        public void ReleaseTransient()
        {
            ReleaseDuplication();
            ReleaseStaging();
            LastFrameTexture?.Dispose();
            LastFrameTexture = null;
        }
    }
}

/// <summary>Owns a freshly created shared preview texture populated from a snapshot's immutable readback texture on context replacement.</summary>
internal sealed class DxgiPreviewResource : IDisposable
{
    private readonly DxgiDesktopCapturer.AdapterSession _adapter;
    private ID3D11Texture2D? _texture;
    private IntPtr _sharedHandle;
    private readonly bool _isNtHandle;
    private int _disposed;

    internal DxgiPreviewResource(DxgiDesktopCapturer.AdapterSession adapter, ID3D11Texture2D texture, IntPtr sharedHandle, bool isNtHandle)
    {
        _adapter = adapter;
        _texture = texture;
        _sharedHandle = sharedHandle;
        _isNtHandle = isNtHandle;
        _adapter.Retain();
    }

    internal IntPtr SharedHandle => Volatile.Read(ref _sharedHandle);
    internal bool IsNtHandle => _isNtHandle;

    public void Dispose()
    {
        lock (DxgiDesktopCapturer.SyncLock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            IntPtr handle = Interlocked.Exchange(ref _sharedHandle, IntPtr.Zero);
            if (_isNtHandle && handle != IntPtr.Zero)
            {
                DxgiDesktopCapturer.CloseSharedNtHandle(handle);
            }
            _texture?.Dispose();
            _texture = null;
            _adapter.Release();
        }
    }
}

/// <summary>
/// One monitor's frozen pair of D3D11 textures inside a <see cref="DxgiGpuDesktopSnapshot"/>:
/// <see cref="ReadbackTexture"/> is private, immutable, and used exclusively for CPU readback/HUD/crop;
/// <see cref="PreviewTexture"/> is a separate shared texture bound exclusively to ANGLE preview.
/// </summary>
internal sealed class DxgiGpuOutputTile : IDisposable
{
    private int _disposed;
    private IntPtr _previewHandle;

    internal DxgiDesktopCapturer.AdapterSession Adapter { get; }
    internal ID3D11Texture2D ReadbackTexture { get; }
    internal ID3D11Texture2D PreviewTexture { get; }
    internal IntPtr PreviewHandle => Volatile.Read(ref _previewHandle);
    internal bool IsNtHandle { get; }
    internal Rectangle Bounds { get; }
    internal ModeRotation Rotation { get; }
    internal int TexWidth { get; }
    internal int TexHeight { get; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Hand the texture pair back to the adapter's pool on dispose instead of freeing it.</summary>
    internal bool ReturnTexturesToPool { get; init; }
    private int _poolingForbidden;

    internal void ForbidPooling() => Volatile.Write(ref _poolingForbidden, 1);

    internal DxgiGpuOutputTile(
        DxgiDesktopCapturer.AdapterSession adapter,
        ID3D11Texture2D readbackTexture,
        ID3D11Texture2D previewTexture,
        IntPtr previewHandle,
        bool isNtHandle,
        Rectangle bounds,
        ModeRotation rotation,
        int texWidth,
        int texHeight)
    {
        Adapter = adapter;
        ReadbackTexture = readbackTexture;
        PreviewTexture = previewTexture;
        _previewHandle = previewHandle;
        IsNtHandle = isNtHandle;
        Bounds = bounds;
        Rotation = rotation;
        TexWidth = texWidth;
        TexHeight = texHeight;
        Adapter.Retain();
    }

    public void Dispose()
    {
        // Serialize native COM disposal with SyncLock so in-flight D3D11 readbacks/copies cannot race resource release.
        lock (DxgiDesktopCapturer.SyncLock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            IntPtr handle = Interlocked.Exchange(ref _previewHandle, IntPtr.Zero);
            if (ReturnTexturesToPool && Volatile.Read(ref _poolingForbidden) == 0)
            {
                // Before Adapter.Release(): a session whose last reference this was frees the pair with its pool.
                Adapter.ReturnTileTextures(new DxgiDesktopCapturer.TileTextureSet(
                    ReadbackTexture, PreviewTexture, handle, IsNtHandle, TexWidth, TexHeight));
            }
            else
            {
                if (IsNtHandle && handle != IntPtr.Zero)
                {
                    DxgiDesktopCapturer.CloseSharedNtHandle(handle);
                }
                PreviewTexture.Dispose();
                ReadbackTexture.Dispose();
            }
            Adapter.Release();
        }
    }
}

/// <summary>
/// Request-owned frozen multi-monitor GPU snapshot with independent readback and preview textures per output.
/// </summary>
public sealed class DxgiGpuDesktopSnapshot : IDisposable
{
    private readonly List<DxgiGpuOutputTile> _tiles;
    private int _refCount = 1;
    private int _ownerDisposed;

    internal DxgiGpuDesktopSnapshot(Rectangle virtualBounds, List<DxgiGpuOutputTile> tiles)
    {
        if (tiles == null || tiles.Count == 0 || virtualBounds.Width <= 0 || virtualBounds.Height <= 0)
        {
            if (tiles != null)
            {
                foreach (DxgiGpuOutputTile tile in tiles) tile.Dispose();
            }
            throw new ArgumentException("GPU desktop snapshot requires positive bounds and at least one tile.");
        }

        if (!DxgiDesktopCapturer.AreDisjointTiles(virtualBounds, tiles))
        {
            foreach (DxgiGpuOutputTile tile in tiles) tile.Dispose();
            throw new InvalidOperationException("GPU desktop snapshot tiles must be disjoint.");
        }

        VirtualBounds = virtualBounds;
        _tiles = tiles;
        DxgiDesktopCapturer.IncrementLiveSnapshotCount();
    }

    public Rectangle VirtualBounds { get; }
    public int Width => VirtualBounds.Width;
    public int Height => VirtualBounds.Height;
    internal IReadOnlyList<DxgiGpuOutputTile> Tiles => _tiles;
    internal bool IsDisposed => Volatile.Read(ref _refCount) <= 0;

    /// <summary>Free this snapshot's textures on dispose instead of pooling them (ANGLE may still hold them open).</summary>
    internal void ForbidTexturePooling()
    {
        foreach (DxgiGpuOutputTile tile in _tiles)
        {
            tile.ForbidPooling();
        }
    }

    /// <summary>
    /// Retains an additional reference for an in-flight off-UI readback (such as deferred overlay Ctrl+C)
    /// so closing/parking the overlay cannot dispose readback textures mid-copy. Pair with <see cref="ReleaseLease"/>.
    /// </summary>
    internal bool TryRetainLease()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refCount);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    internal void ReleaseLease()
    {
        ReleaseRef();
    }

    /// <summary>Reads only the requested image-local sub-rectangle from the immutable readback textures.</summary>
    public SKBitmap ReadbackSubrect(Rectangle localSubrect)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return DxgiDesktopCapturer.ReadGpuTilesSubrect(VirtualBounds, _tiles, localSubrect);
    }

    /// <summary>Reads the full virtual desktop from the immutable readback textures.</summary>
    public SKBitmap ReadbackFullBitmap()
    {
        return ReadbackSubrect(new Rectangle(0, 0, Width, Height));
    }

    /// <summary>Reads a small BGRA8888 pixel patch (e.g. magnifier or cursor background) from the immutable readback textures.</summary>
    public void ReadPixelPatch(int left, int top, int patchWidth, int patchHeight, Span<uint> destBgra)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        DxgiDesktopCapturer.ReadGpuTilesPixelPatch(VirtualBounds, _tiles, left, top, patchWidth, patchHeight, destBgra);
    }

    internal List<DxgiPreviewResource>? TryCreateReplacementPreviewResources()
    {
        if (IsDisposed) return null;
        return DxgiDesktopCapturer.TryCreateReplacementPreviewResources(_tiles);
    }

    /// <summary>
    /// Asynchronously pre-allocates a reusable 1080p subrect staging texture on each contributing adapter
    /// while the user aims in the overlay, taking D3D11 CreateTexture2D off the mouse-release critical path.
    /// </summary>
    internal void PrewarmSubrectStagingAsync()
    {
        if (IsDisposed) return;
        if (Monitor.TryEnter(DxgiDesktopCapturer.SyncLock))
        {
            bool allWarm = true;
            try
            {
                for (int i = 0; i < _tiles.Count; i++)
                {
                    DxgiGpuOutputTile tile = _tiles[i];
                    if (tile.IsDisposed || tile.Adapter.IsReleased || tile.Adapter.Device == null) continue;
                    int w = Math.Min(1920, tile.TexWidth);
                    int h = Math.Min(1080, tile.TexHeight);
                    if (w > 0 && h > 0 && !tile.Adapter.HasSubrectStagingAtLeast(0, w, h))
                    {
                        allWarm = false;
                        break;
                    }
                }
            }
            finally
            {
                Monitor.Exit(DxgiDesktopCapturer.SyncLock);
            }

            if (allWarm) return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static self =>
        {
            if (self.IsDisposed) return;
            if (!Monitor.TryEnter(DxgiDesktopCapturer.SyncLock)) return;
            try
            {
                if (self.IsDisposed || DxgiDesktopCapturer.LiveSnapshotCount <= 0) return;
                for (int i = 0; i < self._tiles.Count; i++)
                {
                    DxgiGpuOutputTile tile = self._tiles[i];
                    if (tile.IsDisposed || tile.Adapter.IsReleased || tile.Adapter.Device == null) continue;
                    if (tile.Adapter.Device.DeviceRemovedReason.Failure) continue;
                    int w = Math.Min(1920, tile.TexWidth);
                    int h = Math.Min(1080, tile.TexHeight);
                    if (w > 0 && h > 0)
                    {
                        tile.Adapter.EnsureSubrectStagingTexture(0, w, h);
                    }
                }
            }
            catch
            {
                // Best-effort prewarm; ReadbackSubrect falls back to synchronous creation if needed.
            }
            finally
            {
                Monitor.Exit(DxgiDesktopCapturer.SyncLock);
            }
        }, this, preferLocal: false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ownerDisposed, 1) != 0) return;
        ReleaseRef();
    }

    private void ReleaseRef()
    {
        if (Interlocked.Decrement(ref _refCount) != 0) return;
        foreach (DxgiGpuOutputTile tile in _tiles)
        {
            tile.Dispose();
        }
        DxgiDesktopCapturer.DecrementLiveSnapshotCount();
    }
}

/// <summary>
/// Decouples DXGI readback from ShareX.HelpersLib.FastPngWriter so standalone regression harnesses
/// (dxgi-regression, keeper-lock-test) compile DxgiDesktopCapturer.cs + Screenshot.cs without extra stubs.
/// </summary>
internal interface IProgressivePngSink : IDisposable
{
    bool IsBound { get; }
    bool AllowContinueAfterReadback { get; }
    bool HasReadyWork { get; }
    void BindBitmap(IntPtr pixelsPtr, int rowBytes, long byteCount, int width, int height, bool blueFirst, object? pixelOwner);
    bool OnRectCompleted(int y0, int y1, int rectWidth);
    void MarkReadbackComplete();
    bool TryEnterWorker();
    void ExitWorker();
    bool TryEncodeOneReadyBand(ref object? workerState);
    void DrainRemainingBandsAfterReadback(ref object? workerState);
    void ReturnWorkerState(object workerState);
    void WaitAllWorkersExited();
    void CancelAndWait();
    void InvalidateRows(int top, int bottom);
}

internal interface IDirectRingPngSink : IDisposable
{
    int EffectiveProcessorCount => 0;
    bool ColdPrimed => false;
    int ColdHelperCap => 0;
    bool TryComputeLayoutOnly(int width, int height, Rectangle[] sortedLocalMonitors, out int[] bandRowStarts, out int[] groupBandStarts, out int slotHeight)
    {
        bandRowStarts = [];
        groupBandStarts = [];
        slotHeight = 0;
        return false;
    }
    bool TryBeginWithLayout(int width, int height, Rectangle[] sortedLocalMonitors, out int[] bandRowStarts, out int[] groupBandStarts, out int slotHeight);
    void PrewarmWorkerState(ref object? workerState, int workerIndex, int workerCount, Rectangle[] sortedLocalMonitors, ref int mappedGroupCount);
    void WaitForColdDibGroup0PreFault();
    void WaitForColdDibPreFault();
    void EncodeBandFromRingSlot(int bandIndex, IntPtr slotPtr, int slotRowPitch, int slotCopyFirstY, int slotCopyRowCount,
        Rectangle[] sortedLocalMonitors, ref object? workerState);
    void ReturnWorkerState(object workerState);
    void RecordFailure(Exception ex);
    void MarkCompleted();
    void Cancel();
}
