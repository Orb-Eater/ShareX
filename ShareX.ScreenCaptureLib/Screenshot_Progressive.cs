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
using System.Drawing;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX.ScreenCaptureLib
{
    public partial class Screenshot
    {
        public Bitmap? CaptureFullscreenProgressive(FastPngWriter.ProgressiveSession? progressivePng, bool allowDxgi = true)
        {
            Rectangle bounds = CaptureHelpers.GetScreenBounds();
            IProgressivePngSink? sink = progressivePng != null ? new ProgressivePngSinkAdapter(progressivePng) : null;
            Func<Bitmap, Point, Rectangle>? cursorDrawer = sink != null
                ? static (bmp, origin) => new CursorData().DrawCursorWithBounds(bmp, origin)
                : null;

            return CaptureRectangleNative(NativeMethods.GetDesktopWindow(), bounds, CaptureCursor, allowDxgi, sink, cursorDrawer);
        }

        internal static long LastS21LogStartTimestamp { get; private set; }
        internal static long LastS21LogEndTimestamp { get; private set; }

        public bool TryCaptureFullscreenDirectRing(FastPngWriter.DirectRingSession directRing, out bool cancelRequest) =>
            TryCaptureRectangleDirectRing(CaptureHelpers.GetScreenBounds(), directRing, out cancelRequest, out _);

        public bool TryCaptureRectangleDirectRing(Rectangle bounds, FastPngWriter.DirectRingSession directRing, out bool cancelRequest) =>
            TryCaptureRectangleDirectRing(bounds, directRing, out cancelRequest, out _);

        public unsafe bool TryCaptureRectangleDirectRing(Rectangle bounds, FastPngWriter.DirectRingSession directRing, out bool cancelRequest, out bool dxgiAcquireFailed) =>
            TryCaptureRectangleDirectRing(bounds, directRing, beforeBegin: null, out cancelRequest, out dxgiAcquireFailed);

        internal unsafe bool TryCaptureRectangleDirectRing(Rectangle bounds, FastPngWriter.DirectRingSession directRing, Func<bool>? beforeBegin, out bool cancelRequest, out bool dxgiAcquireFailed)
        {
            cancelRequest = false;
            dxgiAcquireFailed = false;
            if (!OperatingSystem.IsWindows() || HDRScreenshotColorCorrection || directRing == null)
            {
                return false;
            }

            if (RemoveOutsideScreenArea)
            {
                bounds = Rectangle.Intersect(CaptureHelpers.GetScreenBounds(), bounds);
            }

            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return false;
            }

            directRing.PrimeCold(bounds.Width, bounds.Height);

            Bitmap? cursorBmp = null;
            Presentation.RegionCapture.RegionCaptureIntegration.DirectRingCursorPrefetch? cursorPrefetch = null;
            DirectRingPngSinkAdapter adapter = new(directRing, beforeBegin);
            long dxgiStart = System.Diagnostics.Stopwatch.GetTimestamp();
            bool captured = false;
            try
            {
                long captureId = CaptureCursor ? Presentation.RegionCapture.RegionCaptureIntegration.NextDirectRingCaptureId() : 0;
                Action? onTopologyReady = CaptureCursor
                    ? () => cursorPrefetch = Presentation.RegionCapture.RegionCaptureIntegration.BeginDirectRingCursorPrefetch()
                    : null;

                Func<Rectangle, Func<Rectangle, uint[], bool>, bool>? prepareCursor = CaptureCursor
                    ? (captureBounds, readPatch) =>
                    {
                        try
                        {
                            if (!Presentation.RegionCapture.RegionCaptureIntegration.TryCaptureCursorForDirectRing(
                                captureBounds, readPatch, out Bitmap? bmp, out var cachedCursor, out Point pos, cursorPrefetch, captureId))
                            {
                                return false;
                            }

                            if (cachedCursor != null)
                            {
                                directRing.ClearCursorOverlay();
                                cursorBmp?.Dispose();
                                cursorBmp = null;
                                directRing.SetCursorOverlay(
                                    cachedCursor.PixelsPtr,
                                    cachedCursor.RowBytes, cachedCursor.Width, cachedCursor.Height,
                                    pos.X, pos.Y, cachedCursor);
                                return true;
                            }

                            if (bmp == null) return true;
                            directRing.ClearCursorOverlay();
                            cursorBmp?.Dispose();
                            cursorBmp = bmp;
                            directRing.SetCursorOverlay(bmp.GetPixels(), bmp.RowBytes, bmp.Width, bmp.Height, pos.X, pos.Y, bmp);
                            return true;
                        }
                        catch (Exception ex)
                        {
                            DebugHelper.WriteException(ex, "Direct ring cursor preparation failed.");
                            return false;
                        }
                    }
                    : null;

                captured = DxgiDesktopCapturer.TryCaptureToDirectRingPng(bounds, out cancelRequest, out dxgiAcquireFailed, adapter, prepareCursor, onTopologyReady);
                LastS21LogStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                if (captured)
                {
                    DxgiDesktopCapturer.LinkWork? readWork = DxgiDesktopCapturer.LastReadWork;
                    double readMs = System.Diagnostics.Stopwatch.GetElapsedTime(dxgiStart).TotalMilliseconds;
                    if (readMs >= 20 || readWork?.HasDetail == true)
                    {
                        System.Globalization.CultureInfo uiCulture = System.Globalization.CultureInfo.CurrentCulture;
                        DebugHelper.WriteLineDeferred(() =>
                        {
                            string dxgiDetail = readWork?.Describe() ?? "";
                            return string.Create(uiCulture, $"Screen capture read: DXGI direct ring, {readMs:0.0} ms{(string.IsNullOrEmpty(dxgiDetail) ? "" : " (" + dxgiDetail + ")")}.");
                        });
                    }
                    LastS21LogEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                else if (cancelRequest && CaptureCursor)
                {
                    Presentation.RegionCapture.RegionCaptureIntegration.FlushDeferredCursorWarmupOnCancel();
                }
                return captured;
            }
            finally
            {
                directRing.ReleaseColdPrime();
                directRing.ClearCursorOverlay();
                cursorBmp?.Dispose();
                cursorPrefetch?.Abandon();
                if (!captured && OperatingSystem.IsWindows())
                {
                    DxgiDesktopCapturer.EnsureSystemEventsHookedAsync();
                    CursorData.FlushDeferredUserPreferenceHook();
                }
            }
        }

        private sealed class DirectRingPngSinkAdapter(FastPngWriter.DirectRingSession session, Func<bool>? beforeBegin = null) : IDirectRingPngSink
        {
            private sealed class CachedMonitorsPair(Rectangle[] source, FastPngWriter.PixelRect[] monitors)
            {
                public readonly Rectangle[] Source = source;
                public readonly FastPngWriter.PixelRect[] Monitors = monitors;
            }

            private CachedMonitorsPair? _cachedPair;

            private FastPngWriter.PixelRect[] GetMonitors(Rectangle[] sortedLocalMonitors)
            {
                CachedMonitorsPair? pair = System.Threading.Volatile.Read(ref _cachedPair);
                if (pair == null || !ReferenceEquals(pair.Source, sortedLocalMonitors))
                {
                    FastPngWriter.PixelRect[] converted = new FastPngWriter.PixelRect[sortedLocalMonitors.Length];
                    for (int i = 0; i < sortedLocalMonitors.Length; i++)
                    {
                        Rectangle r = sortedLocalMonitors[i];
                        converted[i] = new FastPngWriter.PixelRect(r.X, r.Y, r.Width, r.Height);
                    }
                    pair = new CachedMonitorsPair(sortedLocalMonitors, converted);
                    System.Threading.Volatile.Write(ref _cachedPair, pair);
                }
                return pair.Monitors;
            }

            public int EffectiveProcessorCount => session.EffectiveProcessorCount;
            public bool ColdPrimed => session.ColdPrimed;
            public int ColdHelperCap => session.ColdHelperCap;

            public bool TryComputeLayoutOnly(int width, int height, Rectangle[] sortedLocalMonitors, out int[] bandRowStarts, out int[] groupBandStarts, out int slotHeight) =>
                session.TryComputeLayoutOnly(width, height, GetMonitors(sortedLocalMonitors), out bandRowStarts, out groupBandStarts, out slotHeight);

            public bool TryBeginWithLayout(int width, int height, Rectangle[] sortedLocalMonitors, out int[] bandRowStarts, out int[] groupBandStarts, out int slotHeight)
            {
                if (beforeBegin != null && !beforeBegin())
                {
                    bandRowStarts = null!;
                    groupBandStarts = null!;
                    slotHeight = 0;
                    return false;
                }

                return session.TryBeginWithLayout(width, height, GetMonitors(sortedLocalMonitors), out bandRowStarts, out groupBandStarts, out slotHeight);
            }

            public void PrewarmWorkerState(ref object? workerState, int workerIndex, int workerCount, Rectangle[] sortedLocalMonitors, ref int mappedGroupCount)
            {
                FastPngWriter.PixelRect[] monitors = GetMonitors(sortedLocalMonitors);
                object state = workerState!;
                try
                {
                    session.PrewarmWorkerState(ref state, workerIndex, workerCount, monitors, ref mappedGroupCount);
                }
                finally
                {
                    workerState = state;
                }
            }

            public void WaitForColdDibGroup0PreFault() => session.WaitForColdDibGroup0PreFault();

            public void WaitForColdDibPreFault() => session.WaitForColdDibPreFault();

            public void EncodeBandFromRingSlot(int bandIndex, IntPtr slotPtr, int slotRowPitch, int slotCopyFirstY, int slotCopyRowCount,
                Rectangle[] sortedLocalMonitors, ref object? workerState)
            {
                FastPngWriter.PixelRect[] monitors = GetMonitors(sortedLocalMonitors);
                object state = workerState!;
                try
                {
                    session.EncodeBandFromRingSlot(bandIndex, slotPtr, slotRowPitch, slotCopyFirstY, slotCopyRowCount, monitors, ref state);
                }
                finally
                {
                    workerState = state;
                }
            }

            public void ReturnWorkerState(object workerState) => session.ReturnWorkerState(workerState);
            public void RecordFailure(Exception ex) => session.RecordFailure(ex);
            public void MarkCompleted() => session.MarkCompleted();
            public void Cancel() => session.Cancel();
            public void Dispose() => session.Dispose();
        }

        private sealed class ProgressivePngSinkAdapter(FastPngWriter.ProgressiveSession session) : IProgressivePngSink
        {
            public bool IsBound => session.IsBound;
            public bool AllowContinueAfterReadback => session.AllowContinueAfterReadback;
            public bool HasReadyWork => session.HasReadyWork;

            public void BindBitmap(IntPtr pixelsPtr, int rowBytes, long byteCount, int width, int height, bool blueFirst, object? pixelOwner) =>
                session.BindBitmap(pixelsPtr, rowBytes, byteCount, width, height, blueFirst, pixelOwner);

            public bool OnRectCompleted(int y0, int y1, int rectWidth) =>
                session.OnRectCompleted(y0, y1, rectWidth);

            public void MarkReadbackComplete() => session.MarkReadbackComplete();
            public bool TryEnterWorker() => session.TryEnterWorker();
            public void ExitWorker() => session.ExitWorker();

            public bool TryEncodeOneReadyBand(ref object? workerState)
            {
                object state = workerState!;
                try
                {
                    return session.TryEncodeOneReadyBand(ref state);
                }
                finally
                {
                    workerState = state;
                }
            }

            public void DrainRemainingBandsAfterReadback(ref object? workerState)
            {
                object state = workerState!;
                try
                {
                    session.DrainRemainingBandsAfterReadback(ref state);
                }
                finally
                {
                    workerState = state;
                }
            }

            public void ReturnWorkerState(object workerState) => session.ReturnWorkerState(workerState);
            public void WaitAllWorkersExited() => session.WaitAllWorkersExited();
            public void CancelAndWait() => session.CancelAndWait();
            public void InvalidateRows(int top, int bottom) => session.InvalidateRows(top, bottom);
            public void Dispose() => session.Dispose();
        }
    }
}
