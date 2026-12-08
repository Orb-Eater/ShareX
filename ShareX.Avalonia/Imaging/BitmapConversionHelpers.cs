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

using Avalonia;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace ShareX.AvaloniaUI.Imaging
{
    /// <summary>
    /// Helper class for converting between Avalonia Bitmap and SKBitmap
    /// </summary>
    /// <summary>
    /// Helper class for converting between Avalonia Bitmap and SKBitmap
    /// </summary>
    public static class BitmapConversionHelpers
    {
        /// <summary>Creates a preview that fits the requested pixel size without enlarging the source.</summary>
        /// <param name="smooth">Shrink with mipmaps: no jagged stripes when a large capture becomes a small thumbnail,
        /// but about 4 ms more for a 6200x1920 capture. For thumbnails made off the UI thread; the toast keeps the fast
        /// filter.</param>
        public static Bitmap CreatePreview(SKBitmap source, PixelSize maximumSize, bool smooth = false)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (maximumSize.Width <= 0 || maximumSize.Height <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumSize));

            double scale = Math.Min(1, Math.Min((double)maximumSize.Width / source.Width,
                (double)maximumSize.Height / source.Height));
            int width = Math.Max(1, (int)Math.Round(source.Width * scale));
            int height = Math.Max(1, (int)Math.Round(source.Height * scale));
            if (width == source.Width && height == source.Height)
                return ToAvaloniBitmap(source);

            // Resize the pixels before transferring them to Avalonia. Encoding a full-size
            // PNG for a small preview makes large captures slow and blocks notification UI.
            // Only ever shrinks. A cubic filter reads only 4x4 source pixels per output pixel, so a 4K capture shrunk 19x
            // turns to jagged stripes; linear with mipmaps (as Avalonia shrinks) averages them all.
            using SKBitmap resized = source.Resize(
                new SKImageInfo(width, height, SKColorType.Bgra8888,
                    source.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul),
                smooth ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear) : new SKSamplingOptions(SKCubicResampler.Mitchell)) ??
                throw new InvalidOperationException("Unable to resize the image preview.");
            if (smooth)
            {
                // Skia keeps the mipmaps it built (about 15 MB for a 6200x1920 capture) in its cache until something
                // pushes them out; nothing reuses them, so let them go now. Entries in use elsewhere stay.
                SKGraphics.PurgeResourceCache();
            }
            return ToAvaloniBitmap(resized);
        }

        /// <summary>
        /// Convert Avalonia Bitmap to SKBitmap.
        /// Warning: This is expensive if the input is not a WriteableBitmap.
        /// </summary>
        public static SKBitmap ToSKBitmap(Bitmap avaloniaBitmap)
        {
            if (avaloniaBitmap == null)
                throw new ArgumentNullException(nameof(avaloniaBitmap));

            // Optimized path for WriteableBitmap
            if (avaloniaBitmap is WriteableBitmap writeableBitmap)
            {
                using (var locked = writeableBitmap.Lock())
                {
                    var pixelSize = writeableBitmap.PixelSize;
                    var info = new SKImageInfo(
                        pixelSize.Width,
                        pixelSize.Height,
                        SKColorType.Bgra8888, // Avalonia usually uses BGRA
                        SKAlphaType.Premul);

                    var skBitmap = new SKBitmap(info);
                    unsafe
                    {
                        var srcPtr = locked.Address;
                        var dstPtr = skBitmap.GetPixels();

                        // Copy row by row to handle stride differences if any
                        var height = info.Height;
                        var srcStride = locked.RowBytes;
                        var dstStride = skBitmap.RowBytes;
                        var bytesPerRow = Math.Min(srcStride, dstStride); // Safe copy width

                        if (srcStride == dstStride)
                        {
                            // Full block copy if strides match (most common)
                            long totalBytes = (long)height * srcStride;
                            Buffer.MemoryCopy((void*)srcPtr, (void*)dstPtr, totalBytes, totalBytes);
                        }
                        else
                        {
                            for (int y = 0; y < height; y++)
                            {
                                var srcRow = (byte*)srcPtr + (y * srcStride);
                                var dstRow = (byte*)dstPtr + (y * dstStride);
                                Buffer.MemoryCopy(srcRow, dstRow, bytesPerRow, bytesPerRow);
                            }
                        }
                    }
                    return skBitmap;
                }
            }
            else
            {
                // Fast path for any Avalonia Bitmap: direct pixel copy via CopyPixels (no PNG encode/decode)
                var pixelSize = avaloniaBitmap.PixelSize;
                var info = new SKImageInfo(pixelSize.Width, pixelSize.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                var skBitmap = new SKBitmap(info);
                var pixels = skBitmap.GetPixels(out IntPtr length);
                avaloniaBitmap.CopyPixels(new PixelRect(0, 0, pixelSize.Width, pixelSize.Height), pixels, (int)length, info.RowBytes);
                return skBitmap;
            }
        }

        /// <summary>
        /// Convert SKBitmap to Avalonia Bitmap using WriteableBitmap for high performance.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static unsafe Bitmap ToAvaloniBitmap(SKBitmap skBitmap)
        {
            ArgumentNullException.ThrowIfNull(skBitmap);
            int width = skBitmap.Width;
            int height = skBitmap.Height;
            var bitmap = new WriteableBitmap(
                new PixelSize(width, height), new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
            try
            {
                using var locked = bitmap.Lock();
                IntPtr srcBasePtr = skBitmap.GetPixels();
                if (srcBasePtr != IntPtr.Zero &&
                    skBitmap.ColorType == SKColorType.Bgra8888 &&
                    (skBitmap.AlphaType == SKAlphaType.Opaque || skBitmap.AlphaType == SKAlphaType.Premul))
                {
                    try
                    {
                        int srcStride = skBitmap.RowBytes;
                        int dstStride = locked.RowBytes;
                        int rowBytes = checked(width * 4);
                        byte* srcBase = (byte*)srcBasePtr;
                        byte* dstBase = (byte*)locked.Address;

                        if (skBitmap.AlphaType == SKAlphaType.Premul)
                        {
                            if (srcStride == dstStride && srcStride == rowBytes)
                            {
                                long total = (long)rowBytes * height;
                                Buffer.MemoryCopy(srcBase, dstBase, total, total);
                            }
                            else
                            {
                                for (int y = 0; y < height; y++)
                                {
                                    Buffer.MemoryCopy(srcBase + (long)y * srcStride, dstBase + (long)y * dstStride, dstStride, rowBytes);
                                }
                            }
                            return bitmap;
                        }

                        // Single-pass Bgra8888 Opaque -> Premul copy forcing alpha=255 via AVX2/SSE2.
                        System.Runtime.Intrinsics.Vector256<uint> alpha256 = System.Runtime.Intrinsics.Vector256.Create(0xFF000000u);
                        System.Runtime.Intrinsics.Vector128<uint> alpha128 = System.Runtime.Intrinsics.Vector128.Create(0xFF000000u);
                        for (int y = 0; y < height; y++)
                        {
                            uint* sRow = (uint*)(srcBase + (long)y * srcStride);
                            uint* dRow = (uint*)(dstBase + (long)y * dstStride);
                            int x = 0;
                            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
                            {
                                for (; x <= width - 8; x += 8)
                                {
                                    var v = System.Runtime.Intrinsics.X86.Avx.LoadVector256(sRow + x);
                                    System.Runtime.Intrinsics.X86.Avx.Store(dRow + x, System.Runtime.Intrinsics.X86.Avx2.Or(v, alpha256));
                                }
                            }
                            if (System.Runtime.Intrinsics.X86.Sse2.IsSupported)
                            {
                                for (; x <= width - 4; x += 4)
                                {
                                    var v = System.Runtime.Intrinsics.X86.Sse2.LoadVector128(sRow + x);
                                    System.Runtime.Intrinsics.X86.Sse2.Store(dRow + x, System.Runtime.Intrinsics.X86.Sse2.Or(v, alpha128));
                                }
                            }
                            for (; x < width; x++)
                            {
                                dRow[x] = sRow[x] | 0xFF000000u;
                            }
                        }
                        return bitmap;
                    }
                    finally
                    {
                        GC.KeepAlive(skBitmap);
                    }
                }

                using SKPixmap pixels = skBitmap.PeekPixels();
                var info = new SKImageInfo(width, height, SKColorType.Bgra8888,
                    skBitmap.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
                if (pixels == null || !pixels.ReadPixels(info, locked.Address, locked.RowBytes))
                    throw new InvalidOperationException("Unable to convert the image pixels.");
                if (skBitmap.AlphaType == SKAlphaType.Opaque)
                {
                    // Opaque Skia buffers may leave alpha bytes undefined.
                    for (int y = 0; y < info.Height; y++)
                    {
                        uint* row = (uint*)((byte*)locked.Address + (long)y * locked.RowBytes);
                        for (int x = 0; x < info.Width; x++) row[x] |= 0xFF000000u;
                    }
                }
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
    }
}
