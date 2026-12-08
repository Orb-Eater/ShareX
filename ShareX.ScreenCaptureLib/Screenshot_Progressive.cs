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
