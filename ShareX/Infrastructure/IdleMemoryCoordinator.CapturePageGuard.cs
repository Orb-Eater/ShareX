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
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ShareX;

// The capture page guard. The idle release pages out the capture pages with everything else; Windows normally keeps
// paged-out pages in RAM (the standby list), so a capture gets them back without a disk read. After a long idle with
// other programs using the memory, Windows may have written some of them to the page file and reused their RAM; then
// a capture would read them back one by one from disk (the ~1 s first capture of 2026-12-05). While pages are paged out,
// the guard checks the listed capture pages now and then and reads any that are only in the page file back into
// standby memory. That memory is not in ShareX's working set, so Task Manager's "Memory" for ShareX stays low.
internal static partial class IdleMemoryCoordinator
{
    internal const int DefaultCapturePageGuardIntervalMilliseconds = 30_000;
    // The guard reads nothing back while the PC has less RAM available than this share of the total or than
    // GuardMinAvailableBytes: reading pages back would then only push other programs' memory out.
    private const ulong GuardMinAvailablePercent = 10;
    private const ulong GuardMinAvailableBytes = 2UL * 1024 * 1024 * 1024;
    // Pages asked about per QueryWorkingSetEx call (one buffer of this many entries, and one of as many runs).
    private const int GuardPageBatch = 256;
    private const long GuardPageSize = 4096;
    private const ulong PageValidBit = 1;
    private const int PageLocationShift = 22;
    private const ulong PageLocationMask = 3;
    // MEMORY_WORKING_SET_EX_LOCATION for a page that is not valid: 1 = still in RAM (standby or modified list),
    // 2 = only in the page file.
    private const ulong PageLocationPagefile = 2;

    /// <summary>How often the guard checks the capture pages while they are paged out (tests set it lower).</summary>
    internal static int CapturePageGuardIntervalMilliseconds { get; set; } = DefaultCapturePageGuardIntervalMilliseconds;
    internal static bool IsCapturePageGuardRunning => Volatile.Read(ref _capturePageGuard) != null;
    internal static int CapturePageGuardCheckCount => Volatile.Read(ref _capturePageGuardCheckCount);
    internal static long CapturePageGuardReadBackBytes => Interlocked.Read(ref _capturePageGuardReadBackBytes);

    private static Timer? _capturePageGuard;
    private static long _capturePageGuardTicket;
    private static int _capturePageGuardBusy;
    private static int _capturePageGuardCheckCount;
    private static long _capturePageGuardReadBackBytes;
    // Made at the first check and reused, so a check allocates nothing.
    private static WorkingSetPage[]? _guardPages;
    private static MemoryRange[]? _guardRuns;

    /// <summary>
    /// Starts the guard after an idle release that paged out (<paramref name="ticket"/> is that release's). It stops at
    /// the next activity, release or shutdown (which take it under <see cref="Sync"/>), and by itself once nothing is
    /// paged out any more.
    /// </summary>
    private static void StartCapturePageGuard(long ticket)
    {
        if (!OperatingSystem.IsWindows()) return;
        int interval = Math.Max(1, CapturePageGuardIntervalMilliseconds);
        Timer? previous;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing || ticket != Volatile.Read(ref _ticket) ||
                Volatile.Read(ref _pagedOut) == null || Volatile.Read(ref _capturePages).Length == 0)
            {
                return;
            }

            previous = _capturePageGuard;
            _capturePageGuardTicket = ticket;
            _capturePageGuard = new Timer(static state => CapturePageGuardTick((long)state!), ticket, interval, interval);
        }

        previous?.Dispose();
    }

    // Must be called while holding Sync; the caller disposes the returned timer outside the lock.
    private static Timer? TakeCapturePageGuardLocked()
    {
        Timer? guard = _capturePageGuard;
        _capturePageGuard = null;
        return guard;
    }

    private static void StopCapturePageGuard(long ticket)
    {
        Timer? guard = null;
        lock (Sync)
        {
            if (_capturePageGuardTicket == ticket)
            {
                guard = TakeCapturePageGuardLocked();
            }
        }

        guard?.Dispose();
    }

    private static void CapturePageGuardTick(long ticket)
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing || ticket != Volatile.Read(ref _ticket) ||
            Volatile.Read(ref _pagedOut) == null)
        {
            StopCapturePageGuard(ticket);
            return;
        }

        if (Interlocked.Exchange(ref _capturePageGuardBusy, 1) != 0) return;
        try
        {
            CheckCapturePages();
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Capture page guard failed.");
        }
        finally
        {
            Volatile.Write(ref _capturePageGuardBusy, 0);
        }
    }

    /// <summary>One guard check: reads the listed capture pages that are only in the page file back into standby
    /// memory, unless the PC is short of RAM. Returns the bytes it asked Windows to read back.</summary>
    private static long CheckCapturePages()
    {
        long readBack = 0;
        MemoryStatusEx status = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref status) && GuardMayReadBack(status.AvailPhys, status.TotalPhys))
        {
            readBack = ReadBackPageFileCapturePages(Volatile.Read(ref _capturePages));
        }

        Interlocked.Increment(ref _capturePageGuardCheckCount);
        if (readBack > 0)
        {
            Interlocked.Add(ref _capturePageGuardReadBackBytes, readBack);
            DebugHelper.WriteLine($"Idle memory: the capture page guard read {readBack / 1048576.0:0.0} MB of capture pages " +
                "back from the page file into standby memory.");
        }

        return readBack;
    }

    /// <summary>Whether the guard may read pages back with this much physical RAM available (at least 10 % of the
    /// total and at least 2 GB).</summary>
    internal static bool GuardMayReadBack(ulong availableBytes, ulong totalBytes) =>
        availableBytes >= GuardMinAvailableBytes && availableBytes * 100 >= totalBytes * GuardMinAvailablePercent;

    // Asks Windows only about the pages (QueryWorkingSetEx) and reads back only through PrefetchVirtualMemory, which
    // fills standby memory and never adds a page to the working set; nothing reads or writes the listed memory itself,
    // which may have been freed since the list was made.
    private static long ReadBackPageFileCapturePages(MemoryRange[] list)
    {
        WorkingSetPage[] pages = _guardPages ??= new WorkingSetPage[GuardPageBatch];
        MemoryRange[] runs = _guardRuns ??= new MemoryRange[GuardPageBatch];
        int pageInfoSize = Marshal.SizeOf<WorkingSetPage>();
        IntPtr process = GetCurrentProcess();
        long readBack = 0;
        foreach (MemoryRange range in list)
        {
            long start = (long)range.VirtualAddress;
            long end = start + (long)range.NumberOfBytes;
            for (long batch = start; batch < end; batch += GuardPageBatch * GuardPageSize)
            {
                int count = (int)Math.Min(GuardPageBatch, (end - batch) / GuardPageSize);
                for (int i = 0; i < count; i++) pages[i] = new WorkingSetPage { VirtualAddress = (IntPtr)(batch + i * GuardPageSize) };
                if (!QueryWorkingSetEx(process, pages, count * pageInfoSize)) continue;

                int runCount = SelectPageFileRuns(pages, count, runs);
                if (runCount > 0) readBack += PrefetchRanges(runs, runCount);
            }
        }

        return readBack;
    }

    /// <summary>
    /// From QueryWorkingSetEx results for <paramref name="count"/> pages, writes the pages that are only in the page file
    /// (not in the working set and no longer in RAM) to <paramref name="runs"/> as runs of adjacent pages, in the
    /// pages' order, and returns how many runs it wrote. Pages in the working set or still in RAM are left alone. Reads
    /// only its arguments.
    /// </summary>
    private static int SelectPageFileRuns(WorkingSetPage[] pages, int count, MemoryRange[] runs)
    {
        int runCount = 0;
        for (int i = 0; i < count; i++)
        {
            if (!IsOnlyInPageFile(pages[i].Attributes)) continue;

            long page = (long)pages[i].VirtualAddress;
            if (runCount > 0 && (long)runs[runCount - 1].VirtualAddress + (long)runs[runCount - 1].NumberOfBytes == page)
            {
                runs[runCount - 1].NumberOfBytes = (IntPtr)((long)runs[runCount - 1].NumberOfBytes + GuardPageSize);
                continue;
            }

            // Defensive only, never true in the guard: its runs buffer is as long as its page buffer.
            if (runCount == runs.Length) break;
            runs[runCount++] = new MemoryRange { VirtualAddress = (IntPtr)page, NumberOfBytes = (IntPtr)GuardPageSize };
        }

        return runCount;
    }

    private static bool IsOnlyInPageFile(ulong attributes) =>
        (attributes & PageValidBit) == 0 && ((attributes >> PageLocationShift) & PageLocationMask) == PageLocationPagefile;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
