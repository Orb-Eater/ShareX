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
using System.Threading;

namespace ShareX.ScreenCaptureLib.Presentation.RegionCapture;

/// <summary>
/// Monotonic timing diagnostics for region-capture phases. Inactive (no allocations) while <see cref="ActiveSink"/> is
/// null; ShareX sets a sink that logs one timing line per capture (<see cref="RegionCaptureIntegration.EnableTimingLog"/>),
/// benchmarks set their own.
/// </summary>
internal static class RegionCaptureDiagnostics
{
    private static Action<RegionCaptureSessionDiagnostics>? _activeSink;
    private static long _pendingHotkeyTimestamp;
    private static ResourceMark? _pendingHotkeyMark;

    public static Action<RegionCaptureSessionDiagnostics>? ActiveSink
    {
        get => Volatile.Read(ref _activeSink);
        set => Volatile.Write(ref _activeSink, value);
    }

    /// <summary>Sets <paramref name="sink"/> only when no sink is set, so a benchmark's or test's own sink stays.</summary>
    public static void SetSinkIfUnset(Action<RegionCaptureSessionDiagnostics> sink) =>
        Interlocked.CompareExchange(ref _activeSink, sink, null);

    /// <summary>A capture hotkey was pressed: a capture starting within 2 s counts its time from this moment.</summary>
    public static void NoteHotkey() => NoteHotkey(wantMark: true);

    public static void NoteHotkey(bool wantMark)
    {
        // Taken before the timestamp, so the counters cover all of the hotkey's time.
        Volatile.Write(ref _pendingHotkeyMark, wantMark && Volatile.Read(ref _activeSink) != null ? ResourceMark.Take() : null);
        Volatile.Write(ref _pendingHotkeyTimestamp, Stopwatch.GetTimestamp());
    }

    public static RegionCaptureSessionDiagnostics? StartIfEnabled(long requestStartTimestamp = 0)
    {
        long hotkey = Interlocked.Exchange(ref _pendingHotkeyTimestamp, 0);
        ResourceMark? hotkeyMark = Interlocked.Exchange(ref _pendingHotkeyMark, null);
        Action<RegionCaptureSessionDiagnostics>? sink = Volatile.Read(ref _activeSink);
        if (sink == null) return null;

        long start = requestStartTimestamp != 0 ? requestStartTimestamp : Stopwatch.GetTimestamp();
        if (hotkey > start || start - hotkey > 2 * Stopwatch.Frequency) hotkey = 0;
        return new RegionCaptureSessionDiagnostics(start, sink)
        {
            HotkeyTimestamp = hotkey,
            StartMark = hotkey != 0 && hotkeyMark != null ? hotkeyMark : ResourceMark.Take()
        };
    }
}

/// <summary>
/// Process page faults and CPU time, and pages the whole system read from disk, at one moment. Two marks tell whether a
/// slow capture waited on the disk (pages paged out while idle read back), worked the CPU, or waited on something else
/// (the GPU, the compositor, a lock). The disk count is system-wide: other programs' reads in the same moment count too.
/// </summary>
internal sealed class ResourceMark
{
    private const int SystemPerformanceInformation = 2;
    private const int PageReadCountOffset = 0x50;   // SYSTEM_PERFORMANCE_INFORMATION.PageReadCount
    private const int PageReadIoCountOffset = 0x54; // SYSTEM_PERFORMANCE_INFORMATION.PageReadIoCount
    private const int PerformanceInfoBytes = 1024;  // larger than the structure on every Windows 10/11 build

    public uint PageFaults { get; private init; }
    public uint SystemPagesRead { get; private init; }
    public uint SystemPageReads { get; private init; }
    public long CpuTicks { get; private init; }
    public bool HasDiskCounts { get; private init; }

    public static ResourceMark? Take()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            IntPtr process = GetCurrentProcess();
            ProcessMemoryCounters counters = new() { cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf<ProcessMemoryCounters>() };
            uint faults = GetProcessMemoryInfo(process, ref counters, counters.cb) ? counters.PageFaultCount : 0;
            long cpu = GetProcessTimes(process, out _, out _, out long kernel, out long user) ? kernel + user : 0;

            uint pagesRead = 0, pageReads = 0;
            bool disk = false;
            unsafe
            {
                byte* info = stackalloc byte[PerformanceInfoBytes];
                if (NtQuerySystemInformation(SystemPerformanceInformation, info, PerformanceInfoBytes, out _) >= 0)
                {
                    pagesRead = *(uint*)(info + PageReadCountOffset);
                    pageReads = *(uint*)(info + PageReadIoCountOffset);
                    disk = true;
                }
            }

            return new ResourceMark
            {
                PageFaults = faults,
                SystemPagesRead = pagesRead,
                SystemPageReads = pageReads,
                CpuTicks = cpu,
                HasDiskCounts = disk
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>"; 1234 page faults, 56 pages read from disk in 7 reads (system-wide), CPU 12.3 ms", or "" without marks.</summary>
    public static string Describe(ResourceMark? start, ResourceMark? end)
    {
        if (start == null || end == null) return "";
        string disk = start.HasDiskCounts && end.HasDiskCounts
            ? $", {unchecked(end.SystemPagesRead - start.SystemPagesRead)} pages read from disk in " +
              $"{unchecked(end.SystemPageReads - start.SystemPageReads)} reads (whole PC)"
            : "";
        double cpuMs = (end.CpuTicks - start.CpuTicks) / 10_000.0;
        return $"; {unchecked(end.PageFaults - start.PageFaults)} page faults{disk}, CPU " +
            cpuMs.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " ms";
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern unsafe int NtQuerySystemInformation(int informationClass, byte* information, int length, out int returnLength);
}

internal sealed class RegionCaptureSessionDiagnostics(long requestStartTimestamp, Action<RegionCaptureSessionDiagnostics> sink)
{
    private readonly Action<RegionCaptureSessionDiagnostics> _sink = sink;
    private int _published;

    public long RequestStartTimestamp { get; } = requestStartTimestamp;
    /// <summary>When the hotkey that started this capture was handled, or 0 (not started by a hotkey).</summary>
    public long HotkeyTimestamp { get; init; }
    /// <summary>Faults, disk reads and CPU at the line's starting point, and at its first frame (or when it closed).</summary>
    public ResourceMark? StartMark { get; init; }
    public ResourceMark? EndMark { get; private set; }
    public long AcquisitionStartTimestamp { get; private set; }
    public long AcquisitionEndTimestamp { get; private set; }
    public string AcquisitionBackend { get; private set; } = "None";

    public long DispatchPostedTimestamp { get; private set; }
    public long UiThreadStartTimestamp { get; private set; }

    public long WindowCtorStartTimestamp { get; private set; }
    public long XamlLoadEndTimestamp { get; private set; }
    public long InitializeWorkspaceEndTimestamp { get; private set; }

    public long ConfigureBoundsStartTimestamp { get; private set; }
    public long DpiAnchorSetTimestamp { get; private set; }
    public long FixedScaleAppliedTimestamp { get; private set; }
    public long ConfigureBoundsEndTimestamp { get; private set; }

    public long PrepareWorkspaceStartTimestamp { get; private set; }
    public long PrepareWorkspaceEndTimestamp { get; private set; }

    public long ShowStartTimestamp { get; private set; }
    public long OpenedEventTimestamp { get; private set; }
    public long ShowReturnTimestamp { get; private set; }

    public long AngleImportStartTimestamp { get; private set; }
    public long AngleImportEndTimestamp { get; private set; }
    public bool AngleImportSucceeded { get; private set; }

    public long FirstRenderStartTimestamp { get; private set; }
    public long FirstRenderEndTimestamp { get; private set; }
    public string RenderBackend { get; private set; } = "None";

    public long CompositorRenderedTimestamp { get; private set; }
    public IntPtr WindowHandle { get; private set; }
    /// <summary>The parked overlay window was reused (no new window built).</summary>
    public bool WindowReused { get; private set; }

    public void RecordAcquisitionStart() => AcquisitionStartTimestamp = Stopwatch.GetTimestamp();
    public void RecordAcquisitionEnd(string backend)
    {
        AcquisitionEndTimestamp = Stopwatch.GetTimestamp();
        AcquisitionBackend = backend;
    }

    public void RecordDispatchPosted() => DispatchPostedTimestamp = Stopwatch.GetTimestamp();
    public void RecordUiThreadStart() => UiThreadStartTimestamp = Stopwatch.GetTimestamp();
    public void RecordWindowCtorStart() => WindowCtorStartTimestamp = Stopwatch.GetTimestamp();
    public void RecordWindowReused() => WindowReused = true;
    public void RecordXamlLoadEnd() => XamlLoadEndTimestamp = Stopwatch.GetTimestamp();
    public void RecordInitializeWorkspaceEnd() => InitializeWorkspaceEndTimestamp = Stopwatch.GetTimestamp();
    public void RecordConfigureBoundsStart() => ConfigureBoundsStartTimestamp = Stopwatch.GetTimestamp();
    public void RecordDpiAnchorSet() => DpiAnchorSetTimestamp = Stopwatch.GetTimestamp();
    public void RecordFixedScaleApplied(IntPtr handle)
    {
        FixedScaleAppliedTimestamp = Stopwatch.GetTimestamp();
        WindowHandle = handle;
    }
    public void RecordConfigureBoundsEnd() => ConfigureBoundsEndTimestamp = Stopwatch.GetTimestamp();
    public void RecordPrepareWorkspaceStart() => PrepareWorkspaceStartTimestamp = Stopwatch.GetTimestamp();
    public void RecordPrepareWorkspaceEnd() => PrepareWorkspaceEndTimestamp = Stopwatch.GetTimestamp();
    public void RecordShowStart() => ShowStartTimestamp = Stopwatch.GetTimestamp();
    public void RecordOpenedEvent() => OpenedEventTimestamp = Stopwatch.GetTimestamp();
    public void RecordShowReturn() => ShowReturnTimestamp = Stopwatch.GetTimestamp();

    public void RecordAngleImport(long startTimestamp, long endTimestamp, bool succeeded)
    {
        AngleImportStartTimestamp = startTimestamp;
        AngleImportEndTimestamp = endTimestamp;
        AngleImportSucceeded = succeeded;
    }

    public void RecordFirstRender(long startTimestamp, long endTimestamp, string renderBackend)
    {
        FirstRenderStartTimestamp = startTimestamp;
        FirstRenderEndTimestamp = endTimestamp;
        RenderBackend = renderBackend;
    }

    /// <summary>
    /// Clears per-attempt window, ANGLE, and render metrics before a geometry-mismatch retry while keeping
    /// the original request, acquisition, dispatch, and UI-thread start timestamps intact.
    /// </summary>
    public void ResetForRetry()
    {
        WindowReused = false;
        WindowCtorStartTimestamp = 0;
        XamlLoadEndTimestamp = 0;
        InitializeWorkspaceEndTimestamp = 0;
        ConfigureBoundsStartTimestamp = 0;
        DpiAnchorSetTimestamp = 0;
        FixedScaleAppliedTimestamp = 0;
        ConfigureBoundsEndTimestamp = 0;
        PrepareWorkspaceStartTimestamp = 0;
        PrepareWorkspaceEndTimestamp = 0;
        ShowStartTimestamp = 0;
        OpenedEventTimestamp = 0;
        ShowReturnTimestamp = 0;
        AngleImportStartTimestamp = 0;
        AngleImportEndTimestamp = 0;
        AngleImportSucceeded = false;
        FirstRenderStartTimestamp = 0;
        FirstRenderEndTimestamp = 0;
        RenderBackend = "None";
        CompositorRenderedTimestamp = 0;
        WindowHandle = IntPtr.Zero;
    }

    public void RecordCompositorRendered(long timestamp = 0)
    {
        CompositorRenderedTimestamp = timestamp != 0 ? timestamp : Stopwatch.GetTimestamp();
        PublishOnce();
    }

    public void PublishOnce()
    {
        if (Interlocked.Exchange(ref _published, 1) == 0)
        {
            EndMark = StartMark != null ? ResourceMark.Take() : null;
            _sink(this);
        }
    }

    public static double ToMs(long startTicks, long endTicks)
    {
        if (startTicks == 0 || endTicks == 0) return 0;
        return (endTicks - startTicks) * 1000.0 / Stopwatch.Frequency;
    }

    /// <summary>
    /// One log line: how long from the hotkey (or the request) to the overlay's first frame, and where that time went:
    /// start (hotkey handling up to the screen read), screen read (and which path), window (UI hop, prepare and show)
    /// and first frame (render after show).
    /// </summary>
    public string FormatTimingLine()
    {
        long origin = HotkeyTimestamp != 0 ? HotkeyTimestamp : RequestStartTimestamp;
        string from = HotkeyTimestamp != 0 ? "the hotkey" : "the request";
        string window = WindowReused ? "reused window" : "new window";
        // Inside "window", how long the UI thread took to pick the capture up; inside "first frame", the overlay's own
        // drawing (the rest is the compositor and the GPU).
        string uiWait = DispatchPostedTimestamp != 0 && UiThreadStartTimestamp != 0
            ? $" (UI thread free after {Ms(DispatchPostedTimestamp, UiThreadStartTimestamp)})" : "";
        string draw = FirstRenderStartTimestamp != 0 && FirstRenderEndTimestamp != 0
            ? $" (drawing {Ms(FirstRenderStartTimestamp, FirstRenderEndTimestamp)})" : "";
        string phases = $"start {Ms(origin, AcquisitionStartTimestamp)}, screen read {Ms(AcquisitionStartTimestamp, AcquisitionEndTimestamp)} " +
            $"{AcquisitionBackend}, window {Ms(AcquisitionEndTimestamp, ShowReturnTimestamp)}{uiWait}, " +
            $"first frame {Ms(ShowReturnTimestamp, CompositorRenderedTimestamp)}{draw}";
        string resources = ResourceMark.Describe(StartMark, EndMark);
        return CompositorRenderedTimestamp != 0
            ? $"Region capture timing: first frame {Ms(origin, CompositorRenderedTimestamp)} ms after {from} ({phases}), {window}{resources}."
            : $"Region capture timing: closed before its first frame ({phases}), {window}{resources}.";
    }

    private static string Ms(long startTicks, long endTicks) => startTicks == 0 || endTicks == 0
        ? "-"
        : ToMs(startTicks, endTicks).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
}
