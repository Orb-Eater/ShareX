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

using SkiaSharp;
using System;
using System.ComponentModel;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace ShareX.HelpersLib;

/// <summary>Windows capture and shell handles enter the image pipeline as Skia bitmaps.</summary>
public static class WindowsImageInterop
{
    [DllImport("gdi32.dll", EntryPoint = "GetObjectW", SetLastError = true)]
    private static extern int GetBitmapObject(IntPtr handle, int size, out NativeBitmap bitmap);
    [DllImport("gdi32.dll", EntryPoint = "GetObjectW", SetLastError = false, ExactSpelling = true)]
    internal static extern unsafe int GetBitmapObjectRaw(IntPtr hObject, int cbBuffer, NativeBitmap* lpvObject);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, IntPtr pixels,
        ref BITMAPINFOHEADER header, uint usage);
    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
    [DllImport("gdi32.dll", EntryPoint = "GdiFlush", SetLastError = false, ExactSpelling = true)]
    internal static extern int GdiFlushRaw();
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeBitmap
    {
        public int Type, Width, Height, WidthBytes;
        public ushort Planes, BitsPixel;
        public IntPtr Bits;
    }

    internal static unsafe bool TryGetBitmapSize(IntPtr bitmap, out Size size)
    {
        NativeBitmap info = default;
        if (bitmap == IntPtr.Zero || GetBitmapObjectRaw(bitmap, sizeof(NativeBitmap), &info) == 0 ||
            info.Width <= 0 || info.Height == 0)
        {
            size = Size.Empty;
            return false;
        }
        size = new Size(info.Width, Math.Abs(info.Height));
        return true;
    }

    public static Size GetBitmapSize(IntPtr bitmap)
    {
        if (!TryGetBitmapSize(bitmap, out Size size))
        {
            throw new Win32Exception("GetObjectW failed for bitmap.");
        }
        return size;
    }

    public static SKBitmap FromHBitmap(IntPtr handle, bool preserveAlpha = false)
    {
        Size size = GetBitmapSize(handle);
        SKBitmap result = new(new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        IntPtr dc = NativeMethods.GetDC(IntPtr.Zero);
        try
        {
            BITMAPINFOHEADER header = new(size.Width, -size.Height, 32) { biSize = 40, biSizeImage = checked((uint)size.Width * (uint)size.Height * 4) };
            if (GetDIBits(dc, handle, 0, (uint)size.Height, result.GetPixels(), ref header, 0) != size.Height)
                throw new Win32Exception();
            if (!preserveAlpha) SetOpaque(result);
            return result;
        }
        catch { result.Dispose(); throw; }
        finally { NativeMethods.ReleaseDC(IntPtr.Zero, dc); }
    }

    public static SKBitmap Capture(Rectangle rectangle, Action<IntPtr> drawCursor = null, IntPtr window = default)
    {
        if (rectangle.Width <= 0 || rectangle.Height <= 0) return null;
        if (window == IntPtr.Zero) window = NativeMethods.GetDesktopWindow();
        IntPtr source = NativeMethods.GetWindowDC(window);
        if (source == IntPtr.Zero) throw new Win32Exception();
        try { return CaptureFromDC(source, rectangle, drawCursor); }
        finally { NativeMethods.ReleaseDC(window, source); }
    }

    // Keep the handles together if GDI refuses to destroy a capture DC during cleanup.
    private sealed class PendingCaptureCleanup(IntPtr dc, IntPtr selectedBitmap)
    {
        private const int MaxFinalizerRetries = 8;
        private int _retries;

        ~PendingCaptureCleanup()
        {
            if (dc != IntPtr.Zero && NativeMethods.DeleteDC(dc)) dc = IntPtr.Zero;
            if (dc == IntPtr.Zero && selectedBitmap != IntPtr.Zero && NativeMethods.DeleteObject(selectedBitmap))
                selectedBitmap = IntPtr.Zero;
            if ((dc != IntPtr.Zero || selectedBitmap != IntPtr.Zero) &&
                !Environment.HasShutdownStarted && ++_retries < MaxFinalizerRetries)
                GC.ReRegisterForFinalize(this);
        }
    }

    private static SKBitmap CaptureFromDC(IntPtr source, Rectangle rectangle, Action<IntPtr> drawCursor)
    {
        int rowBytes = checked(rectangle.Width * 4);
        BITMAPINFOHEADER header = new(rectangle.Width, -rectangle.Height, 32)
        {
            biSize = 40,
            biSizeImage = checked((uint)rowBytes * (uint)rectangle.Height)
        };
        IntPtr bitmap = IntPtr.Zero;
        bool bitmapDetached = true;
        // InstallPixels can invoke the release callback synchronously on failure.
        void ReleaseBitmap()
        {
            IntPtr owned = Interlocked.Exchange(ref bitmap, IntPtr.Zero);
            if (owned != IntPtr.Zero) NativeMethods.DeleteObject(owned);
        }

        try
        {
            IntPtr pixels;
            IntPtr dc = NativeMethods.CreateCompatibleDC(source);
            if (dc == IntPtr.Zero) throw new Win32Exception();
            IntPtr previous = IntPtr.Zero;
            try
            {
                bitmap = NativeMethods.CreateDIBSection(dc, ref header, 0, out pixels, IntPtr.Zero, 0);
                if (bitmap == IntPtr.Zero || pixels == IntPtr.Zero) throw new Win32Exception();
                previous = NativeMethods.SelectObject(dc, bitmap);
                if (previous == IntPtr.Zero || previous == new IntPtr(-1)) throw new Win32Exception();
                bitmapDetached = false;
                if (!NativeMethods.BitBlt(dc, 0, 0, rectangle.Width, rectangle.Height, source,
                    rectangle.X, rectangle.Y, NativeRasterOperation.SourceCopy | NativeRasterOperation.CaptureBlt))
                    throw new Win32Exception();
                drawCursor?.Invoke(dc);
                // GdiFlush always flushes the thread batch; a false return reflects an earlier batched error
                // (for example an ignored cursor draw failure), not a flush failure.
                GdiFlush();
                if (NativeMethods.SelectObject(dc, previous) != bitmap) throw new Win32Exception();
                bitmapDetached = true;
            }
            finally
            {
                if (!bitmapDetached) bitmapDetached = NativeMethods.SelectObject(dc, previous) == bitmap;
                if (!NativeMethods.DeleteDC(dc))
                {
                    _ = new PendingCaptureCleanup(dc, bitmapDetached ? IntPtr.Zero : bitmap);
                    throw new InvalidOperationException("Unable to release the capture device context.");
                }
                bitmapDetached = true;
            }

            SKBitmap result = new();
            try
            {
                SKImageInfo info = new(rectangle.Width, rectangle.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                if (!result.InstallPixels(info, pixels, rowBytes, (_, _) => ReleaseBitmap()))
                    throw new InvalidOperationException("Unable to access Windows image pixels.");
                SetOpaque(result);
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        catch
        {
            if (bitmapDetached) ReleaseBitmap();
            throw;
        }
    }

    private static unsafe SKBitmap DrawNative(Size size, SKColor? background, Action<IntPtr> draw, Action<SKCanvas> drawBackground = null)
    {
        IntPtr dc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new Win32Exception();
        IntPtr handle = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            BITMAPINFOHEADER header = default;
            header.biSize = 40;
            header.biWidth = size.Width;
            header.biHeight = -size.Height;
            header.biPlanes = 1;
            header.biBitCount = 32;
            header.biSizeImage = checked((uint)size.Width * (uint)size.Height * 4);
            IntPtr pixels = IntPtr.Zero;
            handle = NativeMethods.CreateDIBSectionRaw(dc, &header, 0, &pixels, IntPtr.Zero, 0);
            if (handle == IntPtr.Zero || pixels == IntPtr.Zero) throw new Win32Exception("CreateDIBSection failed.");
            previous = NativeMethods.SelectObject(dc, handle);
            using SKBitmap surface = new();
            if (!surface.InstallPixels(new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul), pixels, size.Width * 4))
                throw new InvalidOperationException("Unable to access Windows image pixels.");
            if (background is SKColor color) surface.Erase(color);
            if (drawBackground != null)
            {
                using SKCanvas canvas = new(surface);
                drawBackground(canvas);
                canvas.Flush();
            }
            draw(dc);
            GdiFlushRaw();
            // GDI mask operations can clear alpha. Restore it before Skia copies
            // the pixels, otherwise transparent RGB values are discarded.
            SetOpaque(surface);
            return CopyPixels(surface);
        }
        finally
        {
            if (previous != IntPtr.Zero) NativeMethods.SelectObject(dc, previous);
            if (handle != IntPtr.Zero) NativeMethods.DeleteObjectRaw(handle);
            NativeMethods.DeleteDCRaw(dc);
        }
    }

    public static SKBitmap FromIcon(IntPtr icon, Size size = default, SKBitmap background = null, Point position = default)
    {
        return TryConvertIconCore(icon, size, background, position, abortOnXorWithoutBackground: false, out SKBitmap bmp) ? bmp : null;
    }

    /// <summary>
    /// Converts a non-XOR alpha/color cursor icon directly in one GDI pass without reading screen background pixels.
    /// Returns false (with <paramref name="result"/> null) if the icon contains any destination-dependent XOR pixel.
    /// </summary>
    public static bool TryFromIconWithoutBackground(IntPtr icon, Size size, out SKBitmap result)
    {
        return TryConvertIconCore(icon, size, background: null, position: default, abortOnXorWithoutBackground: true, out result);
    }

    private static unsafe bool TryConvertIconCore(IntPtr icon, Size size, SKBitmap background, Point position,
        bool abortOnXorWithoutBackground, out SKBitmap result)
    {
        result = null;
        if (icon == IntPtr.Zero) return false;
        NativeIconInfo info = default;
        if (size.IsEmpty && NativeMethods.GetIconInfoRaw(icon, &info) != 0)
        {
            try
            {
                IntPtr hbm = info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask;
                if (hbm != IntPtr.Zero && TryGetBitmapSize(hbm, out Size maskSize))
                {
                    size = new Size(maskSize.Width, info.hbmColor != IntPtr.Zero ? maskSize.Height : maskSize.Height / 2);
                }
            }
            finally
            {
                if (info.hbmColor != IntPtr.Zero) NativeMethods.DeleteObjectRaw(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero) NativeMethods.DeleteObjectRaw(info.hbmMask);
            }
        }
        if (size.IsEmpty || size.Width <= 0 || size.Height <= 0) return false;

        int w = size.Width;
        int h = size.Height;
        int pixelCount = checked(w * h);
        int stackedHeight = checked(h * 2);

        // Render both black-background (top half) and white-background (bottom half) in a single GDI DIBSection + single GdiFlush().
        IntPtr dc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) throw new Win32Exception();
        IntPtr dibHandle = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            BITMAPINFOHEADER header = default;
            header.biSize = 40;
            header.biWidth = w;
            header.biHeight = -stackedHeight;
            header.biPlanes = 1;
            header.biBitCount = 32;
            header.biSizeImage = checked((uint)w * (uint)stackedHeight * 4);
            IntPtr stackedPixels = IntPtr.Zero;
            dibHandle = NativeMethods.CreateDIBSectionRaw(dc, &header, 0, &stackedPixels, IntPtr.Zero, 0);
            if (dibHandle == IntPtr.Zero || stackedPixels == IntPtr.Zero) throw new Win32Exception("CreateDIBSection failed.");
            previous = NativeMethods.SelectObject(dc, dibHandle);

            uint* darkPtr = (uint*)stackedPixels;
            uint* lightPtr = darkPtr + pixelCount;
            new Span<uint>(darkPtr, pixelCount).Fill(0xFF000000u);
            new Span<uint>(lightPtr, pixelCount).Fill(0xFFFFFFFFu);

            NativeMethods.DrawIconExRaw(dc, 0, 0, icon, w, h, 0, IntPtr.Zero, NativeConstants.DI_NORMAL);
            NativeMethods.DrawIconExRaw(dc, 0, h, icon, w, h, 0, IntPtr.Zero, NativeConstants.DI_NORMAL);
            GdiFlushRaw();

            bool hasXor = false;
            for (int i = 0; i < pixelCount; i++)
            {
                uint d = darkPtr[i];
                uint l = lightPtr[i];
                if ((l & 0xFF) < (d & 0xFF) || ((l >> 8) & 0xFF) < ((d >> 8) & 0xFF) || ((l >> 16) & 0xFF) < ((d >> 16) & 0xFF))
                {
                    hasXor = true;
                    break;
                }
            }

            if (hasXor && abortOnXorWithoutBackground)
            {
                return false;
            }

            using SKBitmap composited = (hasXor && background != null)
                ? DrawNative(size, SKColors.Black,
                    compDc => NativeMethods.DrawIconExRaw(compDc, 0, 0, icon, w, h, 0, IntPtr.Zero, NativeConstants.DI_NORMAL),
                    canvas => DrawBackgroundArea(canvas, background, new SKRectI(position.X, position.Y, position.X + w, position.Y + h)))
                : null;
            uint* compPtr = composited != null ? (uint*)composited.GetPixels() : null;

            SKBitmap outBmp = new(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            try
            {
                uint* outPtr = (uint*)outBmp.GetPixels();
                for (int i = 0; i < pixelCount; i++)
                {
                    uint d = darkPtr[i];
                    uint l = lightPtr[i];
                    int db = (int)(d & 0xFF), dg = (int)((d >> 8) & 0xFF), dr = (int)((d >> 16) & 0xFF);
                    int lb = (int)(l & 0xFF), lg = (int)((l >> 8) & 0xFF), lr = (int)((l >> 16) & 0xFF);

                    if (lr < dr || lg < dg || lb < db)
                    {
                        uint compPx = compPtr != null ? (compPtr[i] | 0xFF000000u) : 0xFF000000u;
                        outPtr[i] = compPx;
                        continue;
                    }

                    int maxDiff = Math.Max(lr - dr, Math.Max(lg - dg, lb - db));
                    int alpha = 255 - Math.Clamp(maxDiff, 0, 255);
                    if (alpha == 0)
                    {
                        outPtr[i] = 0;
                        continue;
                    }

                    // outBmp is SKAlphaType.Premul: premultiplied channel in Skia Bgra8888 is simply min(dChannel, alpha)!
                    // Wait: CreateBitmap + SkiaPixelBuffer previously stored unpremultiplied ColorBgra and converted on Dispose!
                    // Match exact Skia premul rounding of SkiaPixelBuffer: unpremul = min(255, d * 255 / alpha), then premul = (unpremul * alpha + 127) / 255.
                    int ub = Math.Min(255, db * 255 / alpha);
                    int ug = Math.Min(255, dg * 255 / alpha);
                    int ur = Math.Min(255, dr * 255 / alpha);
                    uint pb = (uint)((ub * alpha + 127) / 255);
                    uint pg = (uint)((ug * alpha + 127) / 255);
                    uint pr = (uint)((ur * alpha + 127) / 255);
                    outPtr[i] = ((uint)alpha << 24) | (pr << 16) | (pg << 8) | pb;
                }

                GC.KeepAlive(composited);
                outBmp.NotifyPixelsChanged();
                result = outBmp;
                return true;
            }
            catch
            {
                outBmp.Dispose();
                throw;
            }
        }
        finally
        {
            if (previous != IntPtr.Zero) NativeMethods.SelectObject(dc, previous);
            if (dibHandle != IntPtr.Zero) NativeMethods.DeleteObjectRaw(dibHandle);
            NativeMethods.DeleteDCRaw(dc);
        }
    }

    // Drawing a whole mutable bitmap makes Skia copy all of its pixels first, so share only the area under the cursor.
    private static void DrawBackgroundArea(SKCanvas canvas, SKBitmap background, SKRectI area)
    {
        SKRectI visible = SKRectI.Intersect(area, new SKRectI(0, 0, background.Width, background.Height));
        if (visible.IsEmpty) return;
        using SKBitmap subset = new();
        if (!background.ExtractSubset(subset, visible))
        {
            canvas.DrawBitmap(background, -area.Left, -area.Top);
            return;
        }
        canvas.DrawBitmap(subset, visible.Left - area.Left, visible.Top - area.Top);
    }

    public static System.Drawing.Icon ToIcon(this SKBitmap bitmap)
    {
        using System.IO.MemoryStream stream = new(bitmap.GetIconBytes(), false);
        using System.Drawing.Icon icon = new(stream);
        return (System.Drawing.Icon)icon.Clone();
    }

    // Width, Height, RowBytes and GetPixels are native calls, so read them once instead of per pixel.
    private static unsafe void SetOpaque(SKBitmap bitmap)
    {
        int width = bitmap.Width, height = bitmap.Height, rowBytes = bitmap.RowBytes;
        byte* pixels = (byte*)bitmap.GetPixels();
        Vector<uint> alpha = new(0xFF000000);
        for (int y = 0; y < height; y++)
        {
            Span<uint> row = new(pixels + (nint)y * rowBytes, width);
            Span<Vector<uint>> vectors = MemoryMarshal.Cast<uint, Vector<uint>>(row);
            for (int i = 0; i < vectors.Length; i++) vectors[i] |= alpha;
            for (int x = vectors.Length * Vector<uint>.Count; x < width; x++) row[x] |= 0xFF000000;
        }
        bitmap.NotifyPixelsChanged();
    }

    // SKBitmap.Copy draws through a shader, which is several times slower than copying the rows for a same-format clone.
    private static unsafe SKBitmap CopyPixels(SKBitmap source)
    {
        SKBitmap result = new(source.Info);
        try
        {
            int height = source.Height, sourceRowBytes = source.RowBytes, resultRowBytes = result.RowBytes;
            int rowLength = source.Width * source.BytesPerPixel;
            byte* from = (byte*)source.GetPixels(), to = (byte*)result.GetPixels();
            if (sourceRowBytes == resultRowBytes)
            {
                Buffer.MemoryCopy(from, to, (long)resultRowBytes * height, (long)sourceRowBytes * height);
            }
            else
            {
                for (int y = 0; y < height; y++)
                    Buffer.MemoryCopy(from + (nint)y * sourceRowBytes, to + (nint)y * resultRowBytes, resultRowBytes, rowLength);
            }
            result.NotifyPixelsChanged();
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
