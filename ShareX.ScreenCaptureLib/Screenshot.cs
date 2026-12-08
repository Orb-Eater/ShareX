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

using ShareX.HelpersLib;
using System;
using System.Drawing;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX.ScreenCaptureLib
{
    public partial class Screenshot
    {
        public bool CaptureCursor { get; set; } = false;
        public bool CaptureClientArea { get; set; } = false;
        public bool RemoveOutsideScreenArea { get; set; } = true;
        public bool CaptureShadow { get; set; } = false;
        public int ShadowOffset { get; set; } = 20;
        public bool AutoHideTaskbar { get; set; } = false;
        public bool HDRScreenshotColorCorrection { get; set; } = false;

        public Bitmap CaptureRectangle(Rectangle rect) => CaptureRectangle(rect, allowDxgi: true);

        internal Bitmap CaptureRectangleNoDxgi(Rectangle rect) => CaptureRectangle(rect, allowDxgi: false);

        private Bitmap CaptureRectangle(Rectangle rect, bool allowDxgi)
        {
            if (RemoveOutsideScreenArea)
            {
                Rectangle bounds = CaptureHelpers.GetScreenBounds();
                rect = Rectangle.Intersect(bounds, rect);
            }

            return CaptureRectangleNative(NativeMethods.GetDesktopWindow(), rect, CaptureCursor, allowDxgi);
        }

        public Bitmap CaptureFullscreen()
        {
            Rectangle bounds = CaptureHelpers.GetScreenBounds();

            return CaptureRectangleNative(NativeMethods.GetDesktopWindow(), bounds, CaptureCursor, allowDxgi: true);
        }

        public Bitmap CaptureWindow(IntPtr handle)
        {
            if (handle.ToInt32() > 0)
            {
                Rectangle rect;

                if (CaptureClientArea)
                {
                    rect = NativeMethods.GetClientRect(handle);
                }
                else
                {
                    rect = CaptureHelpers.GetWindowRectangle(handle);
                }

                bool isTaskbarHide = false;

                try
                {
                    if (AutoHideTaskbar)
                    {
                        isTaskbarHide = NativeMethods.SetTaskbarVisibilityIfIntersect(false, rect);
                    }

                    return CaptureRectangle(rect, allowDxgi: !isTaskbarHide);
                }
                finally
                {
                    if (isTaskbarHide)
                    {
                        NativeMethods.SetTaskbarVisibility(true);
                    }
                }
            }

            return null;
        }

        public Bitmap CaptureActiveWindow()
        {
            IntPtr handle = NativeMethods.GetForegroundWindow();

            return CaptureWindow(handle);
        }

        public Bitmap CaptureActiveMonitor()
        {
            Rectangle bounds = CaptureHelpers.GetActiveScreenBounds();

            return CaptureRectangle(bounds);
        }

        internal Bitmap CaptureRectangleNative(IntPtr handle, Rectangle rect, bool captureCursor, bool allowDxgi,
            IProgressivePngSink progressivePng = null, Func<Bitmap, Point, Rectangle> drawCursorWithBounds = null)
        {
            if (rect.Width <= 0 || rect.Height <= 0)
            {
                return null;
            }

            Bitmap bitmap;
            if (HDRScreenshotColorCorrection)
            {
                if (OperatingSystem.IsWindows()) DxgiDesktopCapturer.ForgetLink();
                bitmap = CaptureRectangleGDI(handle, rect, false);
                try
                {
                    HDRScreenCapture.ApplyColorCorrection(bitmap, rect);
                }
                catch (Exception e)
                {
                    DebugHelper.WriteException(e, "HDR screenshot color correction failed.");
                }
            }
            else
            {
                bool cancelRequest = false;
                long dxgiStart = System.Diagnostics.Stopwatch.GetTimestamp();
                bitmap = allowDxgi && OperatingSystem.IsWindows()
                    ? DxgiDesktopCapturer.TryCaptureToBitmapProgressive(rect, out cancelRequest, progressivePng) : null;
                if (cancelRequest)
                {
                    progressivePng?.Dispose();
                    return null;
                }
                string dxgiDetail = allowDxgi && OperatingSystem.IsWindows() ? DxgiDesktopCapturer.LastReadDetail : "";
                if (bitmap == null)
                {
                    progressivePng?.Dispose();
                    double dxgiMs = System.Diagnostics.Stopwatch.GetElapsedTime(dxgiStart).TotalMilliseconds;
                    long gdiStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    Bitmap gdiBitmap = CaptureRectangleGDI(handle, rect, captureCursor);
                    if (allowDxgi && OperatingSystem.IsWindows())
                    {
                        // One line per fallback, so real use shows how often and why the slow path runs.
                        string refusal = DxgiDesktopCapturer.LastRefusal;
                        DebugHelper.WriteLine($"Screen capture read: GDI, {System.Diagnostics.Stopwatch.GetElapsedTime(gdiStart).TotalMilliseconds:0.0} ms " +
                            $"after DXGI gave nothing in {dxgiMs:0.0} ms ({(string.IsNullOrEmpty(refusal) ? "no reason recorded" : refusal)})" +
                            $"{(string.IsNullOrEmpty(dxgiDetail) ? "" : "; " + dxgiDetail)}.");
                    }

                    return gdiBitmap;
                }

                // A DXGI read is logged only when it was slow or had to wait for or rebuild something.
                double readMs = System.Diagnostics.Stopwatch.GetElapsedTime(dxgiStart).TotalMilliseconds;
                if (readMs >= 20 || !string.IsNullOrEmpty(dxgiDetail))
                {
                    DebugHelper.WriteLine($"Screen capture read: DXGI, {readMs:0.0} ms" +
                        $"{(string.IsNullOrEmpty(dxgiDetail) ? "" : " (" + dxgiDetail + ")")}.");
                }
            }

            if (captureCursor)
            {
                try
                {
                    if (progressivePng != null && drawCursorWithBounds != null)
                    {
                        progressivePng.WaitAllWorkersExited();
                        Rectangle cursorBounds = drawCursorWithBounds(bitmap, rect.Location);
                        if (!cursorBounds.IsEmpty)
                        {
                            progressivePng.InvalidateRows(cursorBounds.Top, cursorBounds.Bottom);
                        }
                    }
                    else
                    {
                        progressivePng?.Dispose();
                        CursorData cursorData = new CursorData();
                        cursorData.DrawCursor(bitmap, rect.Location);
                    }
                }
                catch (Exception e)
                {
                    progressivePng?.Dispose();
                    DebugHelper.WriteException(e, "Cursor capture failed.");
                }
            }

            return bitmap;
        }

        private Bitmap CaptureRectangleGDI(IntPtr handle, Rectangle rect, bool captureCursor)
        {
            return WindowsImageInterop.Capture(rect, captureCursor ? dc =>
            {
                try { new CursorData().DrawCursor(dc, rect.Location); }
                catch (Exception exception) { DebugHelper.WriteException(exception, "Cursor capture failed."); }
            }
            : null, handle);
        }
    }
}
