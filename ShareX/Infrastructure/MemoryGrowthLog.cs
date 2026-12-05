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
/// not show what was running). Once a minute it reads this process's committed memory; each time it is
/// <see cref="StepBytes"/> above the last line (or above the lowest reading since then), it writes one log line from
/// the timer thread: the memory, the allocation sizes holding the most committed memory (a picture-sized block that
/// keeps coming back points at its maker), this process's graphics memory, what the screen-link keeper did (with the
/// period its counts cover), and the open ShareX windows (from the UI thread, waited for at most a second). Changes
/// nothing; quiet while memory stays normal; nothing starts or is written once <see cref="Stop"/> ran.
/// </summary>
internal static class MemoryGrowthLog
{
    private const int CheckIntervalMs = 60_000;
    private const long StepBytes = 1024L * 1024 * 1024;
    // How long a line waits for the UI thread's window list before it is written without it.
    private const int WindowListWaitMs = 1_000;
    // How long Stop waits for a check that is already running; the check sees the stop at its next step and ends.
    private const int StopWaitMs = 2_000;

    private static Timer? _timer;
    private static int _stopped;
    private static readonly CancellationTokenSource StopSource = new();
    private static int _checking;
    // The reading growth is measured from: the last line, or the lowest reading since then. Only the timer callback
    // (one at a time, _checking) and Start (before the timer runs) write them.
    private static long _baseline;
    private static DateTime _baselineTime;

    internal static void Start()
    {
        // Not after Stop: ShareX can start closing while start-up still awaits (Program.StartApplicationAsync).
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _stopped) != 0 || ApplicationLifecycle.IsClosing) return;

        SetBaseline(GetCommittedBytes());
        Timer timer = new(static _ => Check(), null, Timeout.Infinite, Timeout.Infinite);
        if (Interlocked.CompareExchange(ref _timer, timer, null) != null)
        {
            timer.Dispose();
            return;
        }

        // Stop ran between the check above and here: it found no timer, so this one goes now.
        if (Volatile.Read(ref _stopped) != 0)
        {
            Interlocked.Exchange(ref _timer, null)?.Dispose();
            return;
        }

        try
        {
            timer.Change(CheckIntervalMs, CheckIntervalMs);
        }
        catch (ObjectDisposedException)
        {
            // Stop took and freed it meanwhile.
        }
    }

    internal static void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        StopSource.Cancel();
        Timer? timer = Interlocked.Exchange(ref _timer, null);
        if (timer == null) return;

        // Waits, at most StopWaitMs, for a check already running (it ends at its next step without writing). The event is
        // not disposed after a timeout: the timer may still signal it.
        ManualResetEvent finished = new(false);
        try
        {
            if (timer.Dispose(finished) && finished.WaitOne(StopWaitMs))
            {
                finished.Dispose();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void SetBaseline(long committed)
    {
        if (committed <= 0) return;
        Volatile.Write(ref _baseline, committed);
        _baselineTime = DateTime.Now;
    }

    private static void Check()
    {
        if (Volatile.Read(ref _stopped) != 0 || Interlocked.Exchange(ref _checking, 1) != 0) return;
        try
        {
            CancellationToken stop = StopSource.Token;
            long committed = GetCommittedBytes();
            if (committed <= 0) return;

            long baseline = Volatile.Read(ref _baseline);
            if (baseline == 0 || committed < baseline)
            {
                // No reading yet, or memory went down: measure growth from here.
                SetBaseline(committed);
                return;
            }

            if (committed - baseline < StepBytes) return;

            DateTime from = _baselineTime;
            SetBaseline(committed);
            string blocks = DescribeLargestBlocks();
            stop.ThrowIfCancellationRequested();
            string gpu = DescribeGpuMemory();
            stop.ThrowIfCancellationRequested();
            string keeper = DxgiDesktopCapturer.DescribeKeeperActivity();
            string windows = ReadWindowList(stop);
            stop.ThrowIfCancellationRequested();

            DebugHelper.WriteLine($"Memory growth: {committed / 1048576:N0} MB committed, up {(committed - baseline) / 1048576:N0} MB " +
                $"from {baseline / 1048576:N0} MB at {from:HH:mm:ss} ({(DateTime.Now - from).TotalMinutes:0.0} min ago; the last line " +
                $"or the lowest reading since). Allocation sizes holding the most committed private memory (size x count): {blocks}. " +
                $"Graphics memory of ShareX: {gpu}. Screen link {keeper}. Open windows: {windows}.");
        }
        catch (OperationCanceledException)
        {
            // Stopped (ShareX is closing): no line.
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

    // The window list belongs to the UI thread. Asked for there and waited for at most WindowListWaitMs, so a hung or busy
    // UI thread (perhaps the very state the line is about) cannot hold the line back; a stop ends the wait at once.
    private static string ReadWindowList(CancellationToken stop)
    {
        try
        {
            System.Threading.Tasks.Task<string> list = Dispatcher.UIThread.InvokeAsync(DescribeWindows, DispatcherPriority.Normal).GetTask();
            return list.Wait(WindowListWaitMs, stop) ? list.Result : $"not read (the UI thread did not answer within {WindowListWaitMs} ms)";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return "not read (" + ex.GetType().Name + ")";
        }
    }

    // Runs on the UI thread, possibly after the line was written without it. Never throws.
    private static string DescribeWindows()
    {
        try
        {
            if (Volatile.Read(ref _stopped) != 0) return "not read (stopping)";
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return "unknown";
            IEnumerable<string> shown = desktop.Windows.Where(static w => w.IsVisible).Select(static w => w.GetType().Name);
            IEnumerable<string> hidden = desktop.Windows.Where(static w => !w.IsVisible).Select(static w => w.GetType().Name);
            return $"shown [{string.Join(", ", shown)}], hidden [{string.Join(", ", hidden)}]";
        }
        catch (Exception ex)
        {
            return "not read (" + ex.GetType().Name + ")";
        }
    }

    // This process's graphics memory per hardware adapter as Windows counts it against the process's budget
    // (QueryVideoMemoryInfo): "local" is the card's own memory on a separate card, and shared RAM on a built-in one.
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
                    parts.Add($"{description.Description}: {local.CurrentUsage / 1048576:N0} MB local, " +
                        $"{nonLocal.CurrentUsage / 1048576:N0} MB non-local (system memory)");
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
