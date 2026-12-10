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

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ShareX.ScreenCaptureLib;

/// <summary>
/// Overlaps cold first-shot <c>D3D11CreateDevice</c> on a dedicated raw-COM background thread with main-thread
/// capture dispatch (<c>TaskHelpers.ExecuteJob</c> -> <c>EnsureTopologyLocked</c>). Kept in its own file so
/// standalone <c>MockDxgi.cs</c> harnesses compile <c>DxgiDesktopCapturer.cs</c> unmodified with null hooks.
/// </summary>
public static unsafe class DxgiColdPrestart
{
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;
    // Verified against Windows SDK 10.0.26100.0 (dxgicommon.h) and Vortice.DXGI.ColorSpaceType.
    private const int DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709 = 1;
    private const int DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 = 12;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;
    private const int D3D_FEATURE_LEVEL_11_1 = 0xb100;
    private const int D3D_FEATURE_LEVEL_11_0 = 0xb000;
    private const int WatchdogExpiryMs = 2000;

    // Verified against Windows SDK 10.0.26100.0 (dxgi.h, dxgi1_6.h) and Vortice type GUIDs.
    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIOutput6 = new("068346e8-aaec-4b84-add7-137f513f77a1");

    [StructLayout(LayoutKind.Sequential)]
    private struct LuidRaw
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectRaw
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiAdapterDesc1
    {
        public fixed ushort Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public LuidRaw AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiOutputDesc
    {
        public fixed ushort DeviceName[32];
        public RectRaw DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiOutputDesc1
    {
        public fixed ushort DeviceName[32];
        public RectRaw DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
        public uint BitsPerColor;
        public int ColorSpace;
        public fixed float RedPrimary[2];
        public fixed float GreenPrimary[2];
        public fixed float BluePrimary[2];
        public fixed float WhitePoint[2];
        public float MinLuminance;
        public float MaxLuminance;
        public float MaxFullFrameLuminance;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter, int driverType, IntPtr software, uint flags,
        int* pFeatureLevels, uint featureLevels, uint sdkVersion,
        out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppImmediateContext);

    // Lock order invariant: Gate -> PrestartAttempt._sync (never reversed). Never takes DxgiDesktopCapturer.SyncLock.
    private static readonly object Gate = new();
    private static PrestartAttempt? _active;

    // Lightweight diagnostic counters for verification / telemetry (read-only outside this class).
    private static int _kickCount;
    private static int _adoptedCount;
    private static int _timedOutCount;
    private const int MaxConsecutiveUnclaimed = 2;
    private static int _releasedUnclaimedCount;
    private static int _consecutiveUnclaimed;
    private static long _lastBgCreateTicks;
    private static long _lastJoinWaitTicks;

    internal static int KickCount => Volatile.Read(ref _kickCount);
    internal static int AdoptedCount => Volatile.Read(ref _adoptedCount);
    internal static int TimedOutCount => Volatile.Read(ref _timedOutCount);
    internal static int ReleasedUnclaimedCount => Volatile.Read(ref _releasedUnclaimedCount);
    internal static double LastBgCreateMs => Volatile.Read(ref _lastBgCreateTicks) * 1000.0 / Stopwatch.Frequency;
    internal static double LastJoinWaitMs => Volatile.Read(ref _lastJoinWaitTicks) * 1000.0 / Stopwatch.Frequency;

#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        DxgiDesktopCapturer.TryTakePrestartedDeviceHook = TryTakePrestartedDevice;
        DxgiDesktopCapturer.ReleaseUnclaimedPrestartHook = ReleaseUnclaimed;
        DxgiDesktopCapturer.OnWarmDeviceCreatedHook = ResetConsecutiveUnclaimed;
    }

    private static void ResetConsecutiveUnclaimed()
    {
        Volatile.Write(ref _consecutiveUnclaimed, 0);
    }

    /// <summary>
    /// Starts at most one dedicated background thread to build the primary non-HDR hardware adapter's D3D11 device
    /// ahead of <see cref="DxgiDesktopCapturer"/> entering <c>EnsureDevice</c>. Safe no-op once a warm device exists.
    /// </summary>
    public static void Kick()
    {
        if (!OperatingSystem.IsWindows() ||
            !DxgiDesktopCapturer.CanKickColdPrestart ||
            Volatile.Read(ref _consecutiveUnclaimed) >= MaxConsecutiveUnclaimed)
        {
            return;
        }

        PrestartAttempt attempt;
        lock (Gate)
        {
            if (_active != null ||
                !DxgiDesktopCapturer.CanKickColdPrestart ||
                Volatile.Read(ref _consecutiveUnclaimed) >= MaxConsecutiveUnclaimed)
            {
                return;
            }

            attempt = new PrestartAttempt();
            _active = attempt;
        }

        Interlocked.Increment(ref _kickCount);
        try
        {
            Thread worker = new(attempt.Run)
            {
                IsBackground = true,
                Name = "DxgiColdPrestart"
            };
            worker.Start();
        }
        catch
        {
            attempt.AbandonOnStartFailure();
            ClearActiveIfSame(attempt);
        }
    }

    /// <summary>
    /// Abandons and releases any unclaimed prestarted COM pointers (context before device). Called from
    /// <c>CaptureBase</c> sync/async <c>finally</c> blocks and <see cref="DxgiDesktopCapturer.Shutdown"/>.
    /// </summary>
    public static void ReleaseUnclaimed()
    {
        PrestartAttempt? attempt;
        lock (Gate)
        {
            attempt = _active;
            _active = null;
        }

        if (attempt != null)
        {
            attempt.AbandonAndRelease();
        }
    }

    private static void ClearActiveIfSame(PrestartAttempt attempt)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_active, attempt))
            {
                _active = null;
            }
        }
    }

    private static void ReleaseContextThenDevice(IntPtr contextPtr, IntPtr devicePtr)
    {
        // Always release immediate context BEFORE device (matching AdapterSession.Release order).
        if (contextPtr != IntPtr.Zero)
        {
            try { Marshal.Release(contextPtr); } catch { }
        }
        if (devicePtr != IntPtr.Zero)
        {
            try { Marshal.Release(devicePtr); } catch { }
        }
    }

    private static bool TryTakePrestartedDevice(
        IDXGIAdapter1 adapter, int timeoutMs,
        out ID3D11Device? device, out ID3D11DeviceContext? context, out bool timedOut)
    {
        device = null;
        context = null;
        timedOut = false;

        PrestartAttempt? attempt;
        lock (Gate)
        {
            attempt = _active;
        }

        if (attempt == null)
        {
            return false;
        }

        uint targetLuidLow;
        int targetLuidHigh;
        try
        {
            IntPtr adapterPtr = adapter.NativePointer;
            if (adapterPtr != IntPtr.Zero)
            {
                // IDXGIAdapter1::GetDesc1 = vtable slot 10 (verified against SDK 10.0.26100.0 dxgi.h); avoids
                // Vortice AdapterDescription1 string marshaling and cold JIT on Shot #1.
                var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, DxgiAdapterDesc1*, int>)(*(IntPtr**)adapterPtr)[10];
                DxgiAdapterDesc1 adesc = default;
                if (getDesc1(adapterPtr, &adesc) < 0)
                {
                    return false;
                }
                targetLuidLow = adesc.AdapterLuid.LowPart;
                targetLuidHigh = adesc.AdapterLuid.HighPart;
            }
            else
            {
                Luid targetLuid = adapter.Description1.Luid;
                targetLuidLow = targetLuid.LowPart;
                targetLuidHigh = targetLuid.HighPart;
            }
        }
        catch
        {
            return false;
        }

        long waitStart = Stopwatch.GetTimestamp();
        if (!attempt.TryClaim(targetLuidLow, targetLuidHigh, timeoutMs,
            out IntPtr claimedDevPtr, out IntPtr claimedCtxPtr, out timedOut, out bool clearActive))
        {
            Volatile.Write(ref _lastJoinWaitTicks, Stopwatch.GetTimestamp() - waitStart);
            if (timedOut)
            {
                Interlocked.Increment(ref _timedOutCount);
            }
            if (clearActive)
            {
                ClearActiveIfSame(attempt);
            }
            return false;
        }

        Volatile.Write(ref _lastJoinWaitTicks, Stopwatch.GetTimestamp() - waitStart);
        ClearActiveIfSame(attempt);

        ID3D11Device? wrappedDev = null;
        ID3D11DeviceContext? wrappedCtx = null;
        try
        {
            // D3D11CreateDevice returned refcount 1 for each pointer; ComObject(IntPtr) adopts without extra AddRef.
            wrappedDev = new ID3D11Device(claimedDevPtr);
            claimedDevPtr = IntPtr.Zero;
            wrappedCtx = new ID3D11DeviceContext(claimedCtxPtr);
            claimedCtxPtr = IntPtr.Zero;

            device = wrappedDev;
            context = wrappedCtx;
            Volatile.Write(ref _consecutiveUnclaimed, 0);
            Interlocked.Increment(ref _adoptedCount);
            return true;
        }
        catch
        {
            if (wrappedCtx != null)
            {
                try { wrappedCtx.Dispose(); } catch { }
            }
            else if (claimedCtxPtr != IntPtr.Zero)
            {
                try { Marshal.Release(claimedCtxPtr); } catch { }
            }

            if (wrappedDev != null)
            {
                try { wrappedDev.Dispose(); } catch { }
            }
            else if (claimedDevPtr != IntPtr.Zero)
            {
                try { Marshal.Release(claimedDevPtr); } catch { }
            }

            return false;
        }
    }

    private sealed class PrestartAttempt
    {
        private readonly object _sync = new();
        private bool _completed;
        private bool _claimedOrAbandoned;
        private bool _luidKnown;
        private IntPtr _devicePtr;
        private IntPtr _contextPtr;
        private uint _luidLow;
        private int _luidHigh;

        public void AbandonOnStartFailure()
        {
            lock (_sync)
            {
                _completed = true;
                _claimedOrAbandoned = true;
                Monitor.PulseAll(_sync);
            }
        }

        public void AbandonAndRelease()
        {
            IntPtr ctxToRelease;
            IntPtr devToRelease;
            lock (_sync)
            {
                _claimedOrAbandoned = true;
                ctxToRelease = _contextPtr;
                devToRelease = _devicePtr;
                _contextPtr = IntPtr.Zero;
                _devicePtr = IntPtr.Zero;
                Monitor.PulseAll(_sync);
            }

            if (ctxToRelease != IntPtr.Zero || devToRelease != IntPtr.Zero)
            {
                Interlocked.Increment(ref _releasedUnclaimedCount);
                Interlocked.Increment(ref _consecutiveUnclaimed);
                ReleaseContextThenDevice(ctxToRelease, devToRelease);
            }
        }

        public bool TryClaim(uint targetLuidLow, int targetLuidHigh, int timeoutMs,
            out IntPtr devicePtr, out IntPtr contextPtr, out bool timedOut, out bool clearActive)
        {
            devicePtr = IntPtr.Zero;
            contextPtr = IntPtr.Zero;
            timedOut = false;
            clearActive = false;

            long deadline = Stopwatch.GetTimestamp() + (long)Math.Max(1, timeoutMs) * Stopwatch.Frequency / 1000;
            lock (_sync)
            {
                while (!_completed && !_claimedOrAbandoned)
                {
                    if (_luidKnown && (_luidLow != targetLuidLow || _luidHigh != targetLuidHigh))
                    {
                        return false;
                    }

                    long remTicks = deadline - Stopwatch.GetTimestamp();
                    if (remTicks <= 0)
                    {
                        // Timeout: atomically mark abandoned so the worker frees (ctx, dev) on late return.
                        _claimedOrAbandoned = true;
                        Monitor.PulseAll(_sync);
                        timedOut = true;
                        clearActive = true;
                        return false;
                    }

                    int remMs = (int)Math.Max(1, (remTicks * 1000 + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
                    Monitor.Wait(_sync, remMs);
                }

                if (_claimedOrAbandoned)
                {
                    clearActive = true;
                    return false;
                }

                if (_devicePtr == IntPtr.Zero || _contextPtr == IntPtr.Zero)
                {
                    clearActive = true;
                    return false;
                }

                if (_luidLow != targetLuidLow || _luidHigh != targetLuidHigh)
                {
                    return false;
                }

                devicePtr = _devicePtr;
                contextPtr = _contextPtr;
                _devicePtr = IntPtr.Zero;
                _contextPtr = IntPtr.Zero;
                _claimedOrAbandoned = true;
                Monitor.PulseAll(_sync);
                clearActive = true;
                return true;
            }
        }

        public void Run()
        {
            IntPtr devPtr = IntPtr.Zero;
            IntPtr ctxPtr = IntPtr.Zero;
            LuidRaw luid = default;

            try
            {
                long start = Stopwatch.GetTimestamp();
                if (!DxgiDesktopCapturer.IsShutdown &&
                    TryFindFirstNonHdrHardwareAdapter(out IntPtr facPtr, out IntPtr adapPtr, out luid))
                {
                    lock (_sync)
                    {
                        _luidLow = luid.LowPart;
                        _luidHigh = luid.HighPart;
                        _luidKnown = true;
                        Monitor.PulseAll(_sync);
                    }

                    try
                    {
                        int* featureLevels = stackalloc int[2] { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
                        int hr = D3D11CreateDevice(
                            adapPtr, 0, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                            featureLevels, 2, D3D11_SDK_VERSION,
                            out IntPtr createdDev, out _, out IntPtr createdCtx);
                        if (hr >= 0 && createdDev != IntPtr.Zero && createdCtx != IntPtr.Zero)
                        {
                            devPtr = createdDev;
                            ctxPtr = createdCtx;
                        }
                        else
                        {
                            ReleaseContextThenDevice(createdCtx, createdDev);
                        }
                    }
                    finally
                    {
                        // Release adapter and factory immediately after D3D11CreateDevice returns (MF-4).
                        if (adapPtr != IntPtr.Zero) Marshal.Release(adapPtr);
                        if (facPtr != IntPtr.Zero) Marshal.Release(facPtr);
                    }
                }
                Volatile.Write(ref _lastBgCreateTicks, Stopwatch.GetTimestamp() - start);
            }
            catch
            {
                ReleaseContextThenDevice(ctxPtr, devPtr);
                devPtr = IntPtr.Zero;
                ctxPtr = IntPtr.Zero;
            }

            bool waitForConsumer = false;
            IntPtr lateCtxToRelease = IntPtr.Zero;
            IntPtr lateDevToRelease = IntPtr.Zero;

            lock (_sync)
            {
                if (_claimedOrAbandoned || DxgiDesktopCapturer.IsShutdown)
                {
                    _claimedOrAbandoned = true;
                    _completed = true;
                    lateCtxToRelease = ctxPtr;
                    lateDevToRelease = devPtr;
                    Monitor.PulseAll(_sync);
                }
                else if (devPtr != IntPtr.Zero && ctxPtr != IntPtr.Zero)
                {
                    _devicePtr = devPtr;
                    _contextPtr = ctxPtr;
                    _luidLow = luid.LowPart;
                    _luidHigh = luid.HighPart;
                    _completed = true;
                    waitForConsumer = true;
                    Monitor.PulseAll(_sync);
                }
                else
                {
                    _completed = true;
                    Monitor.PulseAll(_sync);
                }
            }

            if (lateCtxToRelease != IntPtr.Zero || lateDevToRelease != IntPtr.Zero)
            {
                Interlocked.Increment(ref _releasedUnclaimedCount);
                Interlocked.Increment(ref _consecutiveUnclaimed);
                ReleaseContextThenDevice(lateCtxToRelease, lateDevToRelease);
                ClearActiveIfSame(this);
                return;
            }

            if (!waitForConsumer)
            {
                ClearActiveIfSame(this);
                return;
            }

            // Short watchdog (~2 s) guarantees unclaimed prestarts are released even if a job never reaches CaptureBase.
            IntPtr expiredCtx = IntPtr.Zero;
            IntPtr expiredDev = IntPtr.Zero;
            long expiryDeadline = Stopwatch.GetTimestamp() + (long)WatchdogExpiryMs * Stopwatch.Frequency / 1000;
            lock (_sync)
            {
                while (!_claimedOrAbandoned)
                {
                    long remTicks = expiryDeadline - Stopwatch.GetTimestamp();
                    if (remTicks <= 0)
                    {
                        _claimedOrAbandoned = true;
                        expiredCtx = _contextPtr;
                        expiredDev = _devicePtr;
                        _contextPtr = IntPtr.Zero;
                        _devicePtr = IntPtr.Zero;
                        break;
                    }

                    int remMs = (int)Math.Max(1, (remTicks * 1000 + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
                    Monitor.Wait(_sync, remMs);
                }
            }

            if (expiredCtx != IntPtr.Zero || expiredDev != IntPtr.Zero)
            {
                ClearActiveIfSame(this);
                Interlocked.Increment(ref _releasedUnclaimedCount);
                Interlocked.Increment(ref _consecutiveUnclaimed);
                ReleaseContextThenDevice(expiredCtx, expiredDev);
            }
        }

        private static bool TryFindFirstNonHdrHardwareAdapter(out IntPtr factoryOut, out IntPtr adapterOut, out LuidRaw luidOut)
        {
            factoryOut = IntPtr.Zero;
            adapterOut = IntPtr.Zero;
            luidOut = default;

            if (CreateDXGIFactory1(in IID_IDXGIFactory1, out IntPtr fac) < 0 || fac == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                // IDXGIFactory1::EnumAdapters1 = vtable slot 12 (verified against SDK 10.0.26100.0 dxgi.h).
                var enumAdapters1 = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)fac)[12];
                for (uint ai = 0; ; ai++)
                {
                    int ahr = enumAdapters1(fac, ai, out IntPtr adap);
                    if (ahr == DXGI_ERROR_NOT_FOUND || ahr < 0 || adap == IntPtr.Zero)
                    {
                        break;
                    }

                    try
                    {
                        // IDXGIAdapter1::GetDesc1 = vtable slot 10 (verified against SDK 10.0.26100.0 dxgi.h).
                        var getDesc1 = (delegate* unmanaged[Stdcall]<IntPtr, DxgiAdapterDesc1*, int>)(*(IntPtr**)adap)[10];
                        DxgiAdapterDesc1 adesc = default;
                        if (getDesc1(adap, &adesc) < 0 || (adesc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                        {
                            continue;
                        }

                        // IDXGIAdapter::EnumOutputs = vtable slot 7 (verified against SDK 10.0.26100.0 dxgi.h).
                        var enumOutputs = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)(*(IntPtr**)adap)[7];
                        bool hasNonHdrAttachedOutput = false;
                        for (uint oi = 0; ; oi++)
                        {
                            int ohr = enumOutputs(adap, oi, out IntPtr output);
                            if (ohr == DXGI_ERROR_NOT_FOUND || ohr < 0 || output == IntPtr.Zero)
                            {
                                break;
                            }

                            try
                            {
                                // IDXGIOutput::GetDesc = vtable slot 7 (verified against SDK 10.0.26100.0 dxgi.h).
                                var getOutDesc = (delegate* unmanaged[Stdcall]<IntPtr, DxgiOutputDesc*, int>)(*(IntPtr**)output)[7];
                                DxgiOutputDesc odesc = default;
                                if (getOutDesc(output, &odesc) < 0 ||
                                    odesc.AttachedToDesktop == 0 ||
                                    odesc.DesktopCoordinates.Right <= odesc.DesktopCoordinates.Left ||
                                    odesc.DesktopCoordinates.Bottom <= odesc.DesktopCoordinates.Top)
                                {
                                    continue;
                                }

                                // Match DxgiDesktopCapturer.cs:2438-2448: treat IDXGIOutput6 QI or GetDesc1 failure as HDR.
                                bool isHdr = true;
                                if (Marshal.QueryInterface(output, in IID_IDXGIOutput6, out IntPtr out6) == 0 && out6 != IntPtr.Zero)
                                {
                                    try
                                    {
                                        // IDXGIOutput6::GetDesc1 = vtable slot 27 (verified against SDK 10.0.26100.0 dxgi1_6.h).
                                        var getOut6Desc1 = (delegate* unmanaged[Stdcall]<IntPtr, DxgiOutputDesc1*, int>)(*(IntPtr**)out6)[27];
                                        DxgiOutputDesc1 odesc1 = default;
                                        if (getOut6Desc1(out6, &odesc1) >= 0)
                                        {
                                            isHdr = odesc1.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020 ||
                                                    odesc1.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709;
                                        }
                                    }
                                    finally
                                    {
                                        Marshal.Release(out6);
                                    }
                                }

                                if (!isHdr)
                                {
                                    hasNonHdrAttachedOutput = true;
                                    break;
                                }
                            }
                            finally
                            {
                                Marshal.Release(output);
                            }
                        }

                        if (hasNonHdrAttachedOutput)
                        {
                            factoryOut = fac;
                            adapterOut = adap;
                            luidOut = adesc.AdapterLuid;
                            fac = IntPtr.Zero;
                            adap = IntPtr.Zero;
                            return true;
                        }
                    }
                    finally
                    {
                        if (adap != IntPtr.Zero) Marshal.Release(adap);
                    }
                }

                return false;
            }
            finally
            {
                if (fac != IntPtr.Zero) Marshal.Release(fac);
            }
        }
    }
}
