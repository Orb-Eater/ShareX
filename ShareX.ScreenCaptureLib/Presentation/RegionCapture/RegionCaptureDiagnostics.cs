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

    public static Action<RegionCaptureSessionDiagnostics>? ActiveSink
    {
        get => Volatile.Read(ref _activeSink);
        set => Volatile.Write(ref _activeSink, value);
    }

    /// <summary>Sets <paramref name="sink"/> only when no sink is set, so a benchmark's or test's own sink stays.</summary>
    public static void SetSinkIfUnset(Action<RegionCaptureSessionDiagnostics> sink) =>
        Interlocked.CompareExchange(ref _activeSink, sink, null);

    /// <summary>A capture hotkey was pressed: a capture starting within 2 s counts its time from this moment.</summary>
    public static void NoteHotkey() => Volatile.Write(ref _pendingHotkeyTimestamp, Stopwatch.GetTimestamp());

    public static RegionCaptureSessionDiagnostics? StartIfEnabled(long requestStartTimestamp = 0)
    {
        long hotkey = Interlocked.Exchange(ref _pendingHotkeyTimestamp, 0);
        Action<RegionCaptureSessionDiagnostics>? sink = Volatile.Read(ref _activeSink);
        if (sink == null) return null;

        long start = requestStartTimestamp != 0 ? requestStartTimestamp : Stopwatch.GetTimestamp();
        if (hotkey > start || start - hotkey > 2 * Stopwatch.Frequency) hotkey = 0;
        return new RegionCaptureSessionDiagnostics(start, sink) { HotkeyTimestamp = hotkey };
    }
}

internal sealed class RegionCaptureSessionDiagnostics(long requestStartTimestamp, Action<RegionCaptureSessionDiagnostics> sink)
{
    private readonly Action<RegionCaptureSessionDiagnostics> _sink = sink;
    private int _published;

    public long RequestStartTimestamp { get; } = requestStartTimestamp;
    /// <summary>When the hotkey that started this capture was handled, or 0 (not started by a hotkey).</summary>
    public long HotkeyTimestamp { get; init; }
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
        string phases = $"start {Ms(origin, AcquisitionStartTimestamp)}, screen read {Ms(AcquisitionStartTimestamp, AcquisitionEndTimestamp)} " +
            $"{AcquisitionBackend}, window {Ms(AcquisitionEndTimestamp, ShowReturnTimestamp)}, " +
            $"first frame {Ms(ShowReturnTimestamp, CompositorRenderedTimestamp)}";
        return CompositorRenderedTimestamp != 0
            ? $"Region capture timing: first frame {Ms(origin, CompositorRenderedTimestamp)} ms after {from} ({phases}), {window}."
            : $"Region capture timing: closed before its first frame ({phases}), {window}.";
    }

    private static string Ms(long startTicks, long endTicks) => startTicks == 0 || endTicks == 0
        ? "-"
        : ToMs(startTicks, endTicks).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
}
