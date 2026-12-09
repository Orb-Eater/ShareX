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
        public Bitmap? CaptureFullscreenProgressive(FastPngWriter.ProgressiveSession? progressivePng)
        {
            Rectangle bounds = CaptureHelpers.GetScreenBounds();
            IProgressivePngSink? sink = progressivePng != null ? new ProgressivePngSinkAdapter(progressivePng) : null;
            Func<Bitmap, Point, Rectangle>? cursorDrawer = sink != null
                ? static (bmp, origin) => new CursorData().DrawCursorWithBounds(bmp, origin)
                : null;

            return CaptureRectangleNative(NativeMethods.GetDesktopWindow(), bounds, CaptureCursor, allowDxgi: true, sink, cursorDrawer);
        }

        public bool TryCaptureFullscreenDirectRing(FastPngWriter.DirectRingSession directRing, out bool cancelRequest) =>
            TryCaptureRectangleDirectRing(CaptureHelpers.GetScreenBounds(), directRing, out cancelRequest);

        public unsafe bool TryCaptureRectangleDirectRing(Rectangle bounds, FastPngWriter.DirectRingSession directRing, out bool cancelRequest)
        {
            cancelRequest = false;
            if (!OperatingSystem.IsWindows() || HDRScreenshotColorCorrection || directRing == null)
            {
                return false;
            }

            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return false;
            }

            Bitmap? cursorBmp = null;
            DirectRingPngSinkAdapter adapter = new(directRing);
            long dxgiStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                Func<Rectangle, Func<Rectangle, uint[], bool>, bool>? prepareCursor = CaptureCursor
                    ? (captureBounds, readPatch) =>
                    {
                        try
                        {
                            CursorData cd = new();
                            if (!cd.IsVisible || cd.Handle == IntPtr.Zero) return true;

                            Point pos = new(cd.DrawPosition.X - captureBounds.X, cd.DrawPosition.Y - captureBounds.Y);
                            Size effSize = cd.EffectiveSize;
                            const int maxCursorExtent = 512;
                            int estW = effSize.Width > 0 ? effSize.Width : maxCursorExtent;
                            int estH = effSize.Height > 0 ? effSize.Height : maxCursorExtent;
                            if (pos.X + estW <= 0 || pos.Y + estH <= 0 ||
                                pos.X >= captureBounds.Width || pos.Y >= captureBounds.Height)
                            {
                                return true;
                            }

                            if (!WindowsImageInterop.TryFromIconWithoutBackground(cd.Handle, effSize, out Bitmap? bmp))
                            {
                                if (effSize.IsEmpty && NativeMethods.GetIconInfo(cd.Handle, out IconInfo info))
                                {
                                    try
                                    {
                                        IntPtr hbm = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
                                        if (hbm != IntPtr.Zero)
                                        {
                                            Size maskSize = WindowsImageInterop.GetBitmapSize(hbm);
                                            effSize = new Size(maskSize.Width,
                                                info.hbmColor != IntPtr.Zero ? maskSize.Height : maskSize.Height / 2);
                                        }
                                    }
                                    finally
                                    {
                                        if (info.hbmColor != IntPtr.Zero) NativeMethods.DeleteObject(info.hbmColor);
                                        if (info.hbmMask != IntPtr.Zero) NativeMethods.DeleteObject(info.hbmMask);
                                    }
                                }

                                if (effSize.Width <= 0 || effSize.Height <= 0) return true;

                                int cx0 = Math.Max(0, pos.X);
                                int cy0 = Math.Max(0, pos.Y);
                                int cx1 = Math.Min(captureBounds.Width, pos.X + effSize.Width);
                                int cy1 = Math.Min(captureBounds.Height, pos.Y + effSize.Height);
                                if (cx1 <= cx0 || cy1 <= cy0) return true;

                                int pw = cx1 - cx0;
                                int ph = cy1 - cy0;
                                uint[] patchPixels = new uint[checked(pw * ph)];
                                Rectangle patchWorld = new(checked(captureBounds.X + cx0), checked(captureBounds.Y + cy0), pw, ph);
                                if (!readPatch(patchWorld, patchPixels)) return false;

                                using Bitmap patchBmp = new(new SkiaSharp.SKImageInfo(pw, ph, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque));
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
                                bmp = WindowsImageInterop.FromIcon(cd.Handle, effSize, patchBmp, new Point(pos.X - cx0, pos.Y - cy0));
                            }

                            if (bmp == null) return true;
                            if (bmp.ColorType != SkiaSharp.SKColorType.Bgra8888 ||
                                bmp.AlphaType != SkiaSharp.SKAlphaType.Premul ||
                                bmp.GetPixels() == IntPtr.Zero)
                            {
                                bmp.Dispose();
                                return false;
                            }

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

                bool captured = DxgiDesktopCapturer.TryCaptureToDirectRingPng(bounds, out cancelRequest, adapter, prepareCursor);
                if (captured)
                {
                    string dxgiDetail = DxgiDesktopCapturer.LastReadDetail;
                    double readMs = System.Diagnostics.Stopwatch.GetElapsedTime(dxgiStart).TotalMilliseconds;
                    if (readMs >= 20 || !string.IsNullOrEmpty(dxgiDetail))
                    {
                        DebugHelper.WriteLine($"Screen capture read: DXGI direct ring, {readMs:0.0} ms" +
                            $"{(string.IsNullOrEmpty(dxgiDetail) ? "" : " (" + dxgiDetail + ")")}.");
                    }
                }
                return captured;
            }
            finally
            {
                directRing.ClearCursorOverlay();
                cursorBmp?.Dispose();
            }
        }

        private sealed class DirectRingPngSinkAdapter(FastPngWriter.DirectRingSession session) : IDirectRingPngSink
        {
            private Rectangle[]? _cachedSource;
            private FastPngWriter.PixelRect[]? _cachedMonitors;

            private FastPngWriter.PixelRect[] GetMonitors(Rectangle[] sortedLocalMonitors)
            {
                FastPngWriter.PixelRect[]? monitors = System.Threading.Volatile.Read(ref _cachedMonitors);
                if (monitors == null || !ReferenceEquals(System.Threading.Volatile.Read(ref _cachedSource), sortedLocalMonitors))
                {
                    FastPngWriter.PixelRect[] converted = new FastPngWriter.PixelRect[sortedLocalMonitors.Length];
                    for (int i = 0; i < sortedLocalMonitors.Length; i++)
                    {
                        Rectangle r = sortedLocalMonitors[i];
                        converted[i] = new FastPngWriter.PixelRect(r.X, r.Y, r.Width, r.Height);
                    }
                    System.Threading.Volatile.Write(ref _cachedSource, sortedLocalMonitors);
                    System.Threading.Volatile.Write(ref _cachedMonitors, converted);
                    monitors = converted;
                }
                return monitors;
            }

            public bool TryBegin(int width, int height, out int bandCount, out int groupSizeBands, out int slotHeight) =>
                session.TryBegin(width, height, out bandCount, out groupSizeBands, out slotHeight);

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
