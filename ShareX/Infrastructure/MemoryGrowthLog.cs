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
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.DXGI;

namespace ShareX;

/// <summary>
/// Diagnostics only (2026-12-05: a session grew to 157 GB of committed memory and a full graphics card, and the log did
/// not show what was running). Once a minute it reads this process's committed memory; each time it has grown by
/// <see cref="StepBytes"/> since the last line (or since the lowest point after it), it writes one log line: the
/// memory, the largest blocks of committed memory grouped by size (a picture-sized block that keeps coming back points
/// at its maker), what the screen-link keeper did since the last line, this process's graphics memory, and the open
/// ShareX windows. Changes nothing; quiet while memory stays normal.
/// </summary>
internal static class MemoryGrowthLog
{
    private const int CheckIntervalMs = 60_000;
    internal static long StepBytes { get; set; } = 1024L * 1024 * 1024;

    private static Timer? _timer;
    private static long _baseline;
    private static long _baselineTicks;
    private static int _checking;

    internal static void Start()
    {
        if (!OperatingSystem.IsWindows()) return;
        Timer timer = new(static _ => Check(), null, Timeout.Infinite, Timeout.Infinite);
        if (Interlocked.CompareExchange(ref _timer, timer, null) != null)
        {
            timer.Dispose();
            return;
        }

        timer.Change(CheckIntervalMs, CheckIntervalMs);
    }

    internal static void Stop() => Interlocked.Exchange(ref _timer, null)?.Dispose();

    private static void Check()
    {
        if (Interlocked.Exchange(ref _checking, 1) != 0) return;
        try
        {
            long committed = GetCommittedBytes();
            if (committed <= 0) return;

            long baseline = Volatile.Read(ref _baseline);
            if (baseline == 0 || committed < baseline)
            {
                // The first reading, or memory went down: measure growth from here.
                Volatile.Write(ref _baseline, committed);
                Volatile.Write(ref _baselineTicks, Environment.TickCount64);
                return;
            }

            if (committed - baseline < StepBytes) return;

            double minutes = (Environment.TickCount64 - Volatile.Read(ref _baselineTicks)) / 60000.0;
            Volatile.Write(ref _baseline, committed);
            Volatile.Write(ref _baselineTicks, Environment.TickCount64);

            string line = $"Memory growth: {committed / 1048576:N0} MB committed, up {(committed - baseline) / 1048576:N0} MB in " +
                $"{minutes:0.0} min. Largest committed blocks by size: {DescribeLargestBlocks()}. Graphics memory of ShareX: " +
                $"{DescribeGpuMemory()}. Screen link: {DxgiDesktopCapturer.DescribeKeeperActivity()}.";

            // The window list belongs to the UI thread; a busy UI thread only delays the line.
            Dispatcher.UIThread.Post(() => DebugHelper.WriteLine(line + " Open windows: " + DescribeWindows() + "."),
                DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Memory growth check failed.");
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    private static string DescribeWindows()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return "unknown";
        IEnumerable<string> shown = desktop.Windows.Where(static w => w.IsVisible).Select(static w => w.GetType().Name);
        IEnumerable<string> hidden = desktop.Windows.Where(static w => !w.IsVisible).Select(static w => w.GetType().Name);
        return $"shown [{string.Join(", ", shown)}], hidden [{string.Join(", ", hidden)}]";
    }

    // This process's graphics memory per hardware adapter as Windows counts it for the process (resident in graphics
    // memory, and in system memory). Unlike Task Manager's "Dedicated GPU memory", it does not count a shared texture
    // again each time it is opened.
    private static string DescribeGpuMemory()
    {
        try
        {
            List<string> parts = [];
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1? adapter).Success && adapter != null; i++)
            {
                using (adapter)
                {
                    AdapterDescription1 description = adapter.Description1;
                    if ((description.Flags & AdapterFlags.Software) != 0) continue;
                    using IDXGIAdapter3? adapter3 = adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
                    if (adapter3 == null) continue;
                    QueryVideoMemoryInfo local = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                    QueryVideoMemoryInfo nonLocal = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal);
                    parts.Add($"{description.Description}: {local.CurrentUsage / 1048576:N0} MB in graphics memory, " +
                        $"{nonLocal.CurrentUsage / 1048576:N0} MB in system memory");
                }
            }

            return parts.Count > 0 ? string.Join("; ", parts) : "none";
        }
        catch (Exception ex)
        {
            return "unknown (" + ex.GetType().Name + ")";
        }
    }

    // Committed private memory grouped by allocation, then by allocation size (rounded to 64 KB, as VirtualAlloc
    // reserves): the six sizes holding the most memory, as "size x count".
    private static string DescribeLargestBlocks()
    {
        Dictionary<long, long> perAllocation = [];
        int infoSize = Marshal.SizeOf<MemoryBasicInformation>();
        for (long address = 0; VirtualQuery((IntPtr)address, out MemoryBasicInformation region, (IntPtr)infoSize) != IntPtr.Zero;)
        {
            if (region.State == MemCommit && region.Type == MemPrivate)
            {
                long allocation = (long)region.AllocationBase;
                perAllocation[allocation] = perAllocation.GetValueOrDefault(allocation) + (long)region.RegionSize;
            }

            long next = (long)region.BaseAddress + (long)region.RegionSize;
            if (next <= address) break;
            address = next;
        }

        return string.Join(", ", perAllocation.Values
            .GroupBy(static size => (size + 0xFFFF) / 0x10000 * 0x10000)
            .OrderByDescending(static g => g.Key * g.Count())
            .Take(6)
            .Select(static g => $"{g.Key / 1048576.0:0.00} MB x {g.Count()}"));
    }

    private static long GetCommittedBytes()
    {
        ProcessMemoryCounters counters = new() { cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
        return GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.cb) ? (long)counters.PrivateUsage : 0;
    }

    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualQuery(IntPtr address, out MemoryBasicInformation buffer, IntPtr length);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);
}
