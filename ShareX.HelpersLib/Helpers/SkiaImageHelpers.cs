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

using ShareX.AvaloniaUI.Imaging;
using SkiaSharp;
using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace ShareX.HelpersLib;

public enum ImageFileFormat { Png, Jpeg, Gif, Bmp, Webp }

/// <summary>Image operations that own their pixels independently of the source file or stream.</summary>
public static partial class SkiaImageHelpers
{
    public const int MaxJpegDimension = SkiaEncodingGuard.MaxJpegDimension;

    public static bool CanEncodeJpeg(int width, int height) => SkiaEncodingGuard.CanEncodeJpeg(width, height);
    public static bool CanEncodeJpeg(SKBitmap bitmap) => SkiaEncodingGuard.CanEncodeJpeg(bitmap);
    public static void EnsureJpegSupported(SKBitmap bitmap) => SkiaEncodingGuard.EnsureJpegSupported(bitmap);

    public static readonly SKSamplingOptions HighQualitySampling = new(SKCubicResampler.Mitchell);

    public static SKSamplingOptions GetSampling(ImageInterpolationMode mode) => mode switch
    {
        ImageInterpolationMode.NearestNeighbor => new(SKFilterMode.Nearest),
        ImageInterpolationMode.Bilinear or ImageInterpolationMode.HighQualityBilinear => new(SKFilterMode.Linear),
        _ => HighQualitySampling
    };

    public static SKBitmap CreateBitmap(int width, int height)
    {
        SKBitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.Transparent);
        return bitmap;
    }

    public static SKColor ToSKColor(this Color color) => new(color.R, color.G, color.B, color.A);

    public static Size GetSize(this SKBitmap bitmap) => new(bitmap.Width, bitmap.Height);

    public static Color ToDrawingColor(this SKColor color) => Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue);

    public static unsafe SKBitmap CropBitmap(SKBitmap source, Rectangle rectangle)
    {
        if (source == null || rectangle.Width <= 0 || rectangle.Height <= 0 ||
            !new Rectangle(0, 0, source.Width, source.Height).Contains(rectangle)) return null;

        if (source.ColorSpace == null &&
            TryGetDirectPixels(source, out byte* srcBase, out int srcStride, out _))
        {
            SKBitmap fast = new(new SKImageInfo(rectangle.Width, rectangle.Height, source.ColorType, source.AlphaType));
            try
            {
                IntPtr dstAddr = fast.GetPixels();
                if (dstAddr != IntPtr.Zero)
                {
                    byte* dstBase = (byte*)dstAddr;
                    int dstStride = fast.RowBytes;
                    long copyRowBytes = (long)rectangle.Width * 4;
                    long srcXOffset = (long)rectangle.X * 4;
                    for (int y = 0; y < rectangle.Height; y++)
                    {
                        byte* sRow = srcBase + ((long)(rectangle.Y + y) * srcStride) + srcXOffset;
                        byte* dRow = dstBase + ((long)y * dstStride);
                        Buffer.MemoryCopy(sRow, dRow, dstStride, copyRowBytes);
                    }
                    fast.NotifyPixelsChanged();
                    return fast;
                }
                fast.Dispose();
            }
            catch
            {
                fast.Dispose();
                throw;
            }
            finally
            {
                GC.KeepAlive(source);
            }
        }

        SKBitmap result = CreateBitmap(rectangle.Width, rectangle.Height);
        using SKCanvas canvas = new(result);
        canvas.DrawBitmap(source, -rectangle.X, -rectangle.Y);
        return result;
    }

    public static SKBitmap ResizeImage(SKBitmap source, int width, int height,
        ImageSamplingMode interpolationMode = ImageSamplingMode.HighQualityBicubic)
    {
        if (width < 1 || height < 1 || source.Width == width && source.Height == height) return source;
        SKBitmap result = CreateBitmap(width, height);
        using (source)
        using (SKCanvas canvas = new(result))
        using (SKImage image = SKImage.FromBitmap(source))
        {
            SKSamplingOptions sampling = interpolationMode switch
            {
                ImageSamplingMode.NearestNeighbor => new(SKFilterMode.Nearest),
                ImageSamplingMode.Bilinear or ImageSamplingMode.HighQualityBilinear => new(SKFilterMode.Linear),
                _ => HighQualitySampling
            };
            canvas.DrawImage(image, new SKRect(0, 0, width, height), sampling);
        }
        return result;
    }

    public static SKBitmap ResizeImage(SKBitmap source, Size size,
        ImageSamplingMode interpolationMode = ImageSamplingMode.HighQualityBicubic)
        => ResizeImage(source, size.Width, size.Height, interpolationMode);

    public static SKBitmap ResizeImage(SKBitmap source, int width, int height, bool allowEnlarge,
        bool centerImage = true) => ResizeImage(source, width, height, allowEnlarge, centerImage, Color.Transparent);

    public static SKBitmap ResizeImage(SKBitmap source, Size size, bool allowEnlarge, bool centerImage = true)
        => ResizeImage(source, size.Width, size.Height, allowEnlarge, centerImage);

    public static SKBitmap ResizeImage(SKBitmap source, int width, int height, bool allowEnlarge,
        bool centerImage, Color backColor)
    {
        double scale = Math.Min(width / (double)source.Width, height / (double)source.Height);
        if (!allowEnlarge) scale = Math.Min(1, scale);
        int resizedWidth = Math.Max(1, (int)(source.Width * scale));
        int resizedHeight = Math.Max(1, (int)(source.Height * scale));
        int x = centerImage ? (width - resizedWidth) / 2 : 0;
        int y = centerImage ? (height - resizedHeight) / 2 : 0;
        SKBitmap result = CreateBitmap(width, height);
        using SKCanvas canvas = new(result);
        canvas.Clear(backColor.ToSKColor());
        canvas.DrawImage(source, x, y, resizedWidth, resizedHeight);
        return result;
    }

    public static SKBitmap ScaleImageFast(SKBitmap source, double scale) => ScaleImageFast(source, scale, scale);
    public static SKBitmap ScaleImageFast(SKBitmap source, double scaleX, double scaleY)
        => Resize(source, Math.Max(1, (int)Math.Round(source.Width * scaleX)), Math.Max(1, (int)Math.Round(source.Height * scaleY)));

    public static SKBitmap AddReflection(SKBitmap source, int percentage, int maxAlpha, int minAlpha)
    {
        int height = Math.Max(1, (int)(source.Height * Math.Clamp(percentage, 1, 100) / 100f));
        SKBitmap result = CreateBitmap(source.Width, height);
        using (SKCanvas canvas = new(result))
        {
            canvas.Translate(0, source.Height);
            canvas.Scale(1, -1);
            canvas.DrawBitmap(source, 0, 0);
        }
        using SkiaPixelBuffer pixels = new(result, true);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < result.Width; x++)
            {
                ColorBgra color = pixels.GetPixel(x, y);
                int alpha = (int)(maxAlpha - (maxAlpha - minAlpha) * y / (float)Math.Max(1, height - 1));
                color.Alpha = (byte)Math.Min(color.Alpha, Math.Clamp(alpha, 0, 255));
                pixels.SetPixel(x, y, color);
            }
        return result;
    }

    public static bool CompareImages(SKBitmap first, SKBitmap second)
    {
        if (first == null || second == null) return false;
        using SkiaPixelBuffer firstPixels = new(first);
        using SkiaPixelBuffer secondPixels = new(second);
        return SkiaPixelBuffer.Compare(firstPixels, secondPixels);
    }

    public static unsafe bool IsImageTransparent(SKBitmap bitmap)
    {
        if (TryGetDirectPixels(bitmap, out byte* direct, out int rowBytes, out _))
        {
            // A bitmap marked opaque has no see-through pixel, whatever its fourth bytes hold: a 32-bit image read
            // from the clipboard can carry zeros there. (The copy below keeps those bytes and so answered "yes".)
            if (bitmap.AlphaType == SKAlphaType.Opaque) return false;
            int width = bitmap.Width, height = bitmap.Height;
            long totalPixels = (long)width * height;
            if (totalPixels < 500_000 || height < 32 || Environment.ProcessorCount <= 1)
            {
                bool transparent = false;
                for (int y = 0; y < height && !transparent; y++)
                {
                    transparent = HasTransparentPixel((uint*)(direct + checked((long)y * rowBytes)), width);
                }
                GC.KeepAlive(bitmap); // the rows were read through a bare pointer
                return transparent;
            }

            int bands = Math.Min(Math.Min(Environment.ProcessorCount, 8), Math.Max(1, height / 32));
            int next = -1, pending = bands, found = 0;
            IntPtr basePtr = (IntPtr)direct;
            object completion = new();

            void ScanWork()
            {
                int band;
                while ((band = Interlocked.Increment(ref next)) < bands)
                {
                    if (Volatile.Read(ref found) == 0)
                    {
                        int y0 = (int)((long)height * band / bands);
                        int y1 = (int)((long)height * (band + 1) / bands);
                        byte* ptr = (byte*)basePtr;
                        for (int y = y0; y < y1; y++)
                        {
                            if ((y & 15) == 0 && Volatile.Read(ref found) != 0) break;
                            if (HasTransparentPixel((uint*)(ptr + (long)y * rowBytes), width))
                            {
                                Volatile.Write(ref found, 1);
                                break;
                            }
                        }
                    }

                    if (Interlocked.Decrement(ref pending) == 0)
                    {
                        lock (completion) Monitor.Pulse(completion);
                    }
                }
            }

            Action scanWork = ScanWork;
            try
            {
                for (int i = 1; i < bands; i++)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(static state => state(), scanWork, preferLocal: false);
                }
            }
            finally
            {
                ScanWork();
                lock (completion)
                {
                    while (Volatile.Read(ref pending) != 0) Monitor.Wait(completion);
                }
            }

            GC.KeepAlive(bitmap); // the rows were read through a bare pointer
            return Volatile.Read(ref found) != 0;
        }

        using SkiaPixelBuffer pixels = new(bitmap, true, PixelAccess.ReadOnly);
        return pixels.IsTransparent();
    }

    // True when the bitmap's own memory holds 8-bit BGRA or RGBA pixels (alpha in the fourth byte), so it can be
    // read where it is. SkiaPixelBuffer makes a converted copy of the whole image instead, which costs about as
    // much as encoding it.
    private static unsafe bool TryGetDirectPixels(SKBitmap bitmap, out byte* pixels, out int rowBytes, out long byteCount)
    {
        byteCount = 0;
        pixels = null;
        rowBytes = 0;
        if (bitmap.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888) || bitmap.Width <= 0 || bitmap.Height <= 0)
            return false;
        // Skia computes length from the geometry and stride. The owner of externally installed
        // pixels must provide at least that much storage and keep it alive throughout the read.
        IntPtr address = bitmap.GetPixels(out IntPtr length);
        byteCount = length.ToInt64();
        if (address == IntPtr.Zero || !FastPngWriter.HasSourceExtent(bitmap.Width, bitmap.Height, bitmap.RowBytes, byteCount)) return false;
        pixels = (byte*)address;
        rowBytes = bitmap.RowBytes;
        return true;
    }

    private static unsafe bool HasTransparentPixel(uint* row, int width)
    {
        const uint alphaMask = 0xFF000000;
        int index = 0;
        if (Avx2.IsSupported)
        {
            Vector256<uint> mask = Vector256.Create(alphaMask);
            for (; index <= width - 32; index += 32)
            {
                Vector256<uint> v0 = Avx.LoadVector256(row + index);
                Vector256<uint> v1 = Avx.LoadVector256(row + index + 8);
                Vector256<uint> v2 = Avx.LoadVector256(row + index + 16);
                Vector256<uint> v3 = Avx.LoadVector256(row + index + 24);
                Vector256<uint> combined = Avx2.And(Avx2.And(v0, v1), Avx2.And(v2, v3));
                if (!Avx.TestC(combined, mask)) return true;
            }
            for (; index <= width - 8; index += 8)
            {
                if (!Avx.TestC(Avx.LoadVector256(row + index), mask)) return true;
            }
        }
        else if (Avx.IsSupported)
        {
            Vector256<uint> mask = Vector256.Create(alphaMask);
            for (; index <= width - Vector256<uint>.Count; index += Vector256<uint>.Count)
            {
                if (!Avx.TestC(Avx.LoadVector256(row + index), mask)) return true;
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<uint> mask = Vector128.Create(alphaMask);
            for (; index <= width - Vector128<uint>.Count; index += Vector128<uint>.Count)
            {
                if ((Vector128.Load(row + index) & mask) != mask) return true;
            }
        }

        for (; index < width; index++)
        {
            if ((row[index] & alphaMask) != alphaMask) return true;
        }
        return false;
    }

    /// <summary>
    /// The image as a 24 bpp bottom-up BMP without its 14-byte file header (a CF_DIB block), byte for byte what
    /// SaveBMP writes after that header for an image with no see-through pixel. Null when the pixels cannot be read
    /// in place, or when a pixel is see-through (a bitmap marked opaque counts as having none).
    /// </summary>
    public static unsafe byte[] TryCreateOpaqueDib(SKBitmap bitmap)
    {
        if (bitmap == null || !TryGetDirectPixels(bitmap, out byte* direct, out int rowBytes, out _) || IsImageTransparent(bitmap))
            return null;

        const int headerSize = 40;
        int width = bitmap.Width, height = bitmap.Height;
        int stride = checked((checked(width * 3) + 3) / 4 * 4);
        int pixelSize = checked(stride * height);
        byte[] dib = new byte[checked(headerSize + pixelSize)];
        fixed (byte* output = dib)
        {
            WriteOpaqueDibPixels(direct, rowBytes, width, height, bitmap.ColorType == SKColorType.Bgra8888,
                output, headerSize, stride, pixelSize);
        }

        GC.KeepAlive(bitmap); // the rows were read through a bare pointer
        return dib;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal static unsafe IntPtr TryCreateOpaqueDibHGlobal(SKBitmap bitmap, bool knownOpaque, out int byteCount, int maxWorkersCap = 8)
    {
        byteCount = 0;
        if (bitmap == null || !TryGetDirectPixels(bitmap, out byte* direct, out int rowBytes, out _) ||
            (!knownOpaque && IsImageTransparent(bitmap)))
        {
            return IntPtr.Zero;
        }

        const int headerSize = 40;
        int width = bitmap.Width, height = bitmap.Height;
        int stride = checked((checked(width * 3) + 3) / 4 * 4);
        int pixelSize = checked(stride * height);
        int totalSize = checked(headerSize + pixelSize);

        IntPtr handle = WindowsClipboard.TakeOrAllocDibHGlobal(totalSize);
        if (handle == IntPtr.Zero) return IntPtr.Zero;

        try
        {
            IntPtr dstPtr = NativeMethods.GlobalLock(handle);
            if (dstPtr == IntPtr.Zero)
            {
                NativeMethods.GlobalFree(handle);
                return IntPtr.Zero;
            }

            try
            {
                WriteOpaqueDibPixels(direct, rowBytes, width, height, bitmap.ColorType == SKColorType.Bgra8888,
                    (byte*)dstPtr, headerSize, stride, pixelSize, maxWorkersCap);
            }
            finally
            {
                NativeMethods.GlobalUnlock(handle);
            }

            GC.KeepAlive(bitmap);
            byteCount = totalSize;
            return handle;
        }
        catch
        {
            NativeMethods.GlobalFree(handle);
            throw;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static unsafe void WriteOpaqueDibPixels(byte* direct, int rowBytes, int width, int height, bool bgra,
        byte* output, int headerSize, int stride, int pixelSize, int maxWorkersCap = 8)
    {
        Span<byte> header = new(output, headerSize);
        header.Clear();
        BitConverter.TryWriteBytes(header.Slice(0), headerSize);
        BitConverter.TryWriteBytes(header.Slice(4), width);
        BitConverter.TryWriteBytes(header.Slice(8), height);
        BitConverter.TryWriteBytes(header.Slice(12), (ushort)1);
        BitConverter.TryWriteBytes(header.Slice(14), (ushort)24);
        BitConverter.TryWriteBytes(header.Slice(20), pixelSize);
        BitConverter.TryWriteBytes(header.Slice(24), 3780);
        BitConverter.TryWriteBytes(header.Slice(28), 3780);

        int padBytes = stride - width * 3;
        int maxDibWorkers = Math.Min(Math.Max(1, maxWorkersCap), Environment.ProcessorCount);
        int bands = (long)width * height >= 200_000 ? Math.Min(maxDibWorkers, Math.Max(1, height / 64)) : 1;
        IntPtr srcBasePtr = (IntPtr)direct;
        IntPtr dstBasePtr = (IntPtr)(output + headerSize);

        void CopyBand(int yStart, int yEnd)
        {
            byte* srcBase = (byte*)srcBasePtr;
            byte* dstBase = (byte*)dstBasePtr;
            int blue = bgra ? 0 : 2, red = 2 - blue;
            bool useAvx2 = Avx2.IsSupported && width >= 16;
            int avx2Limit = width - 16;
            bool useSimd = Ssse3.IsSupported && width >= 6;
            int simdLimit = width - 6;
            Vector256<byte> mask256 = bgra
                ? Vector256.Create(
                    (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80,
                    0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80)
                : Vector256.Create(
                    (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80,
                    2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);
            Vector128<byte> mask = bgra
                ? Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80)
                : Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);

            for (int y = yStart; y < yEnd; y++)
            {
                byte* s = srcBase + (long)(height - 1 - y) * rowBytes;
                byte* t = dstBase + (long)y * stride;
                int x = 0;

                if (useAvx2)
                {
                    for (; x <= avx2Limit; x += 16, s += 64, t += 48)
                    {
                        Vector256<byte> s0 = Avx2.Shuffle(Avx.LoadVector256(s), mask256);
                        Vector256<byte> s1 = Avx2.Shuffle(Avx.LoadVector256(s + 32), mask256);
                        Vector128<byte> a = s0.GetLower();
                        Vector128<byte> b = s0.GetUpper();
                        Vector128<byte> c = s1.GetLower();
                        Vector128<byte> d = s1.GetUpper();
                        Sse2.Or(a, Sse2.ShiftLeftLogical128BitLane(b, 12)).Store(t);
                        Sse2.Or(Sse2.ShiftRightLogical128BitLane(b, 4), Sse2.ShiftLeftLogical128BitLane(c, 8)).Store(t + 16);
                        Sse2.Or(Sse2.ShiftRightLogical128BitLane(c, 8), Sse2.ShiftLeftLogical128BitLane(d, 4)).Store(t + 32);
                    }
                }

                if (useSimd)
                {
                    for (; x <= simdLimit; x += 4, s += 16, t += 12)
                    {
                        Ssse3.Shuffle(Sse2.LoadVector128(s), mask).Store(t);
                    }
                }

                for (; x < width; x++, s += 4, t += 3)
                {
                    t[0] = s[blue];
                    t[1] = s[1];
                    t[2] = s[red];
                }

                for (int p = 0; p < padBytes; p++)
                {
                    t[p] = 0;
                }
            }
        }

        if (bands <= 1)
        {
            CopyBand(0, height);
        }
        else
        {
            // Work-stealing band dispatch (matches FastPngWriter) so a busy ThreadPool can never stall DIB generation.
            int next = -1, pending = bands;
            Exception failure = null;
            object completion = new();

            void Work()
            {
                int band;
                while ((band = Interlocked.Increment(ref next)) < bands)
                {
                    try
                    {
                        int y0 = (int)((long)height * band / bands);
                        int y1 = (int)((long)height * (band + 1) / bands);
                        CopyBand(y0, y1);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref failure, ex, null);
                    }

                    if (Interlocked.Decrement(ref pending) == 0)
                    {
                        lock (completion) Monitor.Pulse(completion);
                    }
                }
            }

            Action work = Work;
            try
            {
                for (int i = 1; i < bands; i++)
                {
                    if (!ThreadPool.UnsafeQueueUserWorkItem(static state => state(), work, preferLocal: false))
                    {
                        break;
                    }
                }
            }
            finally
            {
                Work();
                lock (completion)
                {
                    while (Volatile.Read(ref pending) != 0) Monitor.Wait(completion);
                }
            }

            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    public static MemoryStream SaveJPEG(SKBitmap bitmap, int quality,
        SKJpegEncoderDownsample subsampling = SKJpegEncoderDownsample.Downsample420)
    {
        EnsureJpegSupported(bitmap);
        MemoryStream stream = new();
        try
        {
            SaveJPEG(bitmap, stream, quality, subsampling);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public static IndexedImage Quantize(SKBitmap bitmap, GIFQuality quality = GIFQuality.Adaptive)
    {
        if (quality == GIFQuality.Adaptive)
        {
            return new AdaptiveGifQuantizer().Quantize(bitmap);
        }

        SkiaQuantizer quantizer = quality switch
        {
            GIFQuality.Grayscale => new SkiaGrayscaleQuantizer(),
            GIFQuality.Bit4 => new SkiaOctreeQuantizer(15, 4),
            _ => new SkiaOctreeQuantizer(255, 4)
        };
        return quantizer.Quantize(bitmap);
    }

    public static MemoryStream SaveGIF(SKBitmap bitmap, GIFQuality quality)
    {
        MemoryStream stream = new();
        SaveGIF(bitmap, stream, quality);
        return stream;
    }

    public static void SaveGIF(SKBitmap bitmap, Stream stream, GIFQuality quality)
        => Quantize(bitmap, quality).SaveGif(stream);

    public static SKBitmap LoadImage(string filePath)
    {
        try
        {
            using FileStream stream = File.OpenRead(filePath);
            return Decode(stream, HelpersOptions.RotateImageByExifOrientationData);
        }
        catch (Exception exception)
        {
            DebugHelper.WriteException(exception);
            return null;
        }
    }

    public static SKBitmap Decode(Stream stream, bool applyOrientation = true)
    {
        if (!stream.CanSeek)
        {
            using MemoryStream copy = new();
            stream.CopyTo(copy);
            copy.Position = 0;
            return Decode(copy, applyOrientation);
        }
        long startPosition = stream.Position;
        using SKManagedStream managedStream = new(stream, false);
        using SKCodec codec = SKCodec.Create(managedStream);
        if (codec == null)
        {
            if (OperatingSystem.IsWindows())
            {
                stream.Position = startPosition;
                SKBitmap tiff = TryDecodeTiff(stream);
                if (tiff != null) return tiff;
            }
            throw new InvalidDataException("The image format is not supported.");
        }

        SKBitmap bitmap = CreateBitmap(codec.Info.Width, codec.Info.Height);
        SKCodecResult result = codec.GetPixels(bitmap.Info, bitmap.GetPixels());
        if (result is not SKCodecResult.Success and not SKCodecResult.IncompleteInput)
        {
            bitmap.Dispose();
            throw new InvalidDataException($"Image decoding failed: {result}.");
        }

        if (!applyOrientation || codec.EncodedOrigin == SKEncodedOrigin.TopLeft) return bitmap;

        // EXIF orientation applies to the decoded pixels, including mirrored orientations.
        bool swapDimensions = (int)codec.EncodedOrigin >= (int)SKEncodedOrigin.LeftTop;
        SKBitmap oriented = CreateBitmap(swapDimensions ? bitmap.Height : bitmap.Width,
            swapDimensions ? bitmap.Width : bitmap.Height);
        using (bitmap)
        using (SKCanvas canvas = new(oriented))
        {
            SKMatrix transform = codec.EncodedOrigin switch
            {
                SKEncodedOrigin.TopRight => new(-1, 0, bitmap.Width, 0, 1, 0, 0, 0, 1),
                SKEncodedOrigin.BottomRight => new(-1, 0, bitmap.Width, 0, -1, bitmap.Height, 0, 0, 1),
                SKEncodedOrigin.BottomLeft => new(1, 0, 0, 0, -1, bitmap.Height, 0, 0, 1),
                SKEncodedOrigin.LeftTop => new(0, 1, 0, 1, 0, 0, 0, 0, 1),
                SKEncodedOrigin.RightTop => new(0, -1, bitmap.Height, 1, 0, 0, 0, 0, 1),
                SKEncodedOrigin.RightBottom => new(0, -1, bitmap.Height, -1, 0, bitmap.Width, 0, 0, 1),
                SKEncodedOrigin.LeftBottom => new(0, 1, 0, -1, 0, bitmap.Width, 0, 0, 1),
                _ => SKMatrix.Identity
            };
            canvas.SetMatrix(transform);
            canvas.DrawBitmap(bitmap, 0, 0);
        }
        return oriented;
    }

    public static void DrawImage(this SKCanvas canvas, SKBitmap bitmap, SKRect source, SKRect destination,
        SKPaint paint = null)
    {
        if (source.Width == destination.Width && source.Height == destination.Height &&
            canvas.TotalMatrix.IsIdentity &&
            source.Left == MathF.Truncate(source.Left) && source.Top == MathF.Truncate(source.Top) &&
            destination.Left == MathF.Truncate(destination.Left) && destination.Top == MathF.Truncate(destination.Top))
        {
            // Mitchell sampling blends neighboring pixels even at the original size.
            canvas.DrawBitmap(bitmap, source, destination, paint);
            return;
        }

        using SKImage image = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(image, source, destination, HighQualitySampling, paint);
    }

    public static SKBitmap Resize(SKBitmap source, int width, int height)
    {
        SKBitmap output = CreateBitmap(width, height);
        using SKCanvas canvas = new(output);
        canvas.DrawImage(source, new SKRect(0, 0, source.Width, source.Height), new SKRect(0, 0, width, height));
        return output;
    }

    public static SKBitmap FillBackground(SKBitmap source, Color color)
    {
        SKBitmap output = CreateBitmap(source.Width, source.Height);
        using SKCanvas canvas = new(output);
        canvas.Clear(color.ToSKColor());
        canvas.DrawBitmap(source, 0, 0);
        return output;
    }

    public static void Save(this SKBitmap bitmap, Stream stream, SKEncodedImageFormat format, int quality = 100)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(stream);
        if (format == SKEncodedImageFormat.Gif) { SaveGIF(bitmap, stream, GIFQuality.Adaptive); return; }
        if (format == SKEncodedImageFormat.Bmp) { SaveBMP(bitmap, stream); return; }
        if (format == SKEncodedImageFormat.Jpeg) EnsureJpegSupported(bitmap);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(format, Math.Clamp(quality, 0, 100));
        if (data == null) throw new InvalidDataException($"Image encoding failed: {format}.");
        WriteOnce(stream, data);
    }

    // Skia's encoders, and SKData.SaveTo, write a few KB at a time. An unsized MemoryStream then grows by doubling, so
    // a picture of some MB leaves a chain of dead 0.25-8 MiB arrays until the next full collection. Encode into Skia's
    // own memory instead and copy the result once, into a MemoryStream sized to fit.
    private static bool EncodeOnce(Stream stream, Func<SKWStream, bool> encode)
    {
        using SKDynamicMemoryWStream native = new();
        if (!encode(native)) return false;
        using SKData data = native.DetachAsData();
        WriteOnce(stream, data);
        return true;
    }

    private static void WriteOnce(Stream stream, SKData data)
    {
        stream.Write(data.AsSpan());
    }

    public static void SaveBMP(SKBitmap bitmap, Stream stream, BMPBitDepth depth = BMPBitDepth.Bit24)
    {
        bool alpha = depth == BMPBitDepth.Bit32 || depth == BMPBitDepth.Automatic &&
            bitmap.AlphaType != SKAlphaType.Opaque && IsImageTransparent(bitmap);
        int bytesPerPixel = alpha ? 4 : 3;
        int stride = checked((checked(bitmap.Width * bytesPerPixel) + 3) / 4 * 4);
        int headerSize = alpha ? 108 : 40;
        int pixelOffset = 14 + headerSize;
        int pixelSize = checked(stride * bitmap.Height);
        using BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, true);
        writer.Write((ushort)0x4D42); writer.Write(checked(pixelOffset + pixelSize));
        writer.Write(0); writer.Write(pixelOffset); writer.Write(headerSize); writer.Write(bitmap.Width); writer.Write(bitmap.Height);
        writer.Write((ushort)1); writer.Write((ushort)(bytesPerPixel * 8)); writer.Write(alpha ? 3 : 0); writer.Write(pixelSize);
        writer.Write(3780); writer.Write(3780); writer.Write(0); writer.Write(0);
        if (alpha)
        {
            // BITMAPV4HEADER declares the alpha mask so decoders preserve transparency.
            writer.Write(0x00FF0000u); writer.Write(0x0000FF00u); writer.Write(0x000000FFu); writer.Write(0xFF000000u);
            writer.Write(0x73524742u); // LCS_sRGB
            writer.Write(new byte[48]); // Unused color endpoints and gamma values.
        }
        using SkiaPixelBuffer pixels = new(bitmap, true, PixelAccess.ReadOnly);
        byte[] row = new byte[stride];
        for (int y = bitmap.Height - 1; y >= 0; y--)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                ColorBgra color = pixels.GetPixel(x, y);
                int offset = x * bytesPerPixel;
                row[offset] = color.Blue; row[offset + 1] = color.Green; row[offset + 2] = color.Red;
                if (alpha) row[offset + 3] = color.Alpha;
            }
            writer.Write(row);
        }
    }

    private static readonly Lazy<System.Drawing.Imaging.ImageCodecInfo> TiffCodec = new(() =>
        Array.Find(System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders(),
            codec => codec.FormatID == System.Drawing.Imaging.ImageFormat.Tiff.Guid));

    public static unsafe void SaveTIFF(SKBitmap bitmap, Stream stream)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(stream);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("TIFF encoding is only supported on Windows.");
        if (bitmap.Width <= 0 || bitmap.Height <= 0) throw new ArgumentException("Bitmap dimensions must be positive.", nameof(bitmap));

        int width = bitmap.Width;
        int height = bitmap.Height;
        bool hasAlpha = bitmap.AlphaType != SKAlphaType.Opaque && IsImageTransparent(bitmap);
        System.Drawing.Imaging.PixelFormat pixelFormat = hasAlpha
            ? System.Drawing.Imaging.PixelFormat.Format32bppArgb
            : System.Drawing.Imaging.PixelFormat.Format24bppRgb;

        using System.Drawing.Bitmap gdiBitmap = new(width, height, pixelFormat);
        System.Drawing.Imaging.BitmapData locked = gdiBitmap.LockBits(
            new Rectangle(0, 0, width, height),
            System.Drawing.Imaging.ImageLockMode.WriteOnly,
            pixelFormat);
        try
        {
            using SKPixmap source = bitmap.PeekPixels();
            if (source == null || source.GetPixels() == IntPtr.Zero)
            {
                throw new InvalidOperationException("Unable to read image pixels.");
            }

            if (hasAlpha)
            {
                SKImageInfo rowInfo = new(width, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                if (locked.Stride > 0)
                {
                    SKImageInfo fullInfo = new(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                    if (!source.ReadPixels(fullInfo, locked.Scan0, locked.Stride))
                    {
                        throw new InvalidOperationException("Unable to convert image pixels for TIFF encoding.");
                    }
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        IntPtr dstRow = IntPtr.Add(locked.Scan0, checked(y * locked.Stride));
                        if (!source.ReadPixels(rowInfo, dstRow, width * 4, 0, y))
                        {
                            throw new InvalidOperationException("Unable to convert image pixels for TIFF encoding.");
                        }
                    }
                }
            }
            else if (source.ColorType == SKColorType.Bgra8888)
            {
                byte* srcBase = (byte*)source.GetPixels();
                byte* dstBase = (byte*)locked.Scan0;
                long srcStride = source.RowBytes;
                long dstStride = locked.Stride;
                for (int y = 0; y < height; y++)
                {
                    byte* src = srcBase + y * srcStride;
                    byte* dst = dstBase + y * dstStride;
                    for (int x = 0; x < width; x++)
                    {
                        dst[0] = src[0];
                        dst[1] = src[1];
                        dst[2] = src[2];
                        src += 4;
                        dst += 3;
                    }
                }
            }
            else
            {
                byte[] rowBuffer = new byte[checked(width * 4)];
                SKImageInfo rowInfo = new(width, 1, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                byte* dstBase = (byte*)locked.Scan0;
                long dstStride = locked.Stride;
                fixed (byte* rowPtr = rowBuffer)
                {
                    for (int y = 0; y < height; y++)
                    {
                        if (!source.ReadPixels(rowInfo, (IntPtr)rowPtr, rowBuffer.Length, 0, y))
                        {
                            throw new InvalidOperationException("Unable to convert image pixels for TIFF encoding.");
                        }

                        byte* src = rowPtr;
                        byte* dst = dstBase + y * dstStride;
                        for (int x = 0; x < width; x++)
                        {
                            dst[0] = src[0];
                            dst[1] = src[1];
                            dst[2] = src[2];
                            src += 4;
                            dst += 3;
                        }
                    }
                }
            }

            GC.KeepAlive(bitmap);
        }
        finally
        {
            gdiBitmap.UnlockBits(locked);
        }

        Stream target = stream.CanSeek ? stream : new MemoryStream();
        try
        {
            System.Drawing.Imaging.ImageCodecInfo codec = TiffCodec.Value;
            if (codec != null)
            {
                using System.Drawing.Imaging.EncoderParameters parameters = new(1);
                parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(
                    System.Drawing.Imaging.Encoder.Compression,
                    (long)System.Drawing.Imaging.EncoderValue.CompressionLZW);
                gdiBitmap.Save(target, codec, parameters);
            }
            else
            {
                gdiBitmap.Save(target, System.Drawing.Imaging.ImageFormat.Tiff);
            }

            if (!ReferenceEquals(target, stream))
            {
                target.Position = 0;
                target.CopyTo(stream);
            }
        }
        finally
        {
            if (!ReferenceEquals(target, stream))
            {
                target.Dispose();
            }
        }
    }

    private static unsafe SKBitmap TryDecodeTiff(Stream stream)
    {
        long startPosition = stream.Position;
        if (stream.Length - startPosition < 4) return null;

        Span<byte> header = stackalloc byte[4];
        if (stream.Read(header) != 4) return null;

        bool isTiff = (header[0] == 0x49 && header[1] == 0x49 && header[2] == 0x2A && header[3] == 0x00) ||
                      (header[0] == 0x4D && header[1] == 0x4D && header[2] == 0x00 && header[3] == 0x2A);
        if (!isTiff) return null;

        stream.Position = startPosition;
        Stream sourceStream = stream;
        MemoryStream slice = null;
        if (startPosition > 0)
        {
            slice = new MemoryStream();
            stream.CopyTo(slice);
            slice.Position = 0;
            sourceStream = slice;
        }

        try
        {
            using System.Drawing.Image gdiImage = System.Drawing.Image.FromStream(sourceStream, useEmbeddedColorManagement: false, validateImageData: false);
            using System.Drawing.Bitmap ownedBitmap = gdiImage is System.Drawing.Bitmap ? null : new System.Drawing.Bitmap(gdiImage);
            System.Drawing.Bitmap gdiBitmap = ownedBitmap ?? (System.Drawing.Bitmap)gdiImage;

            int width = gdiBitmap.Width;
            int height = gdiBitmap.Height;
            if (width <= 0 || height <= 0) return null;

            System.Drawing.Imaging.BitmapData locked = gdiBitmap.LockBits(
                new Rectangle(0, 0, width, height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            SKBitmap result = null;
            try
            {
                result = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
                IntPtr dstPixels = result.GetPixels();
                if (dstPixels == IntPtr.Zero)
                {
                    throw new OutOfMemoryException($"Unable to allocate {width}x{height} bitmap for TIFF decode.");
                }

                byte* srcBase = (byte*)locked.Scan0;
                byte* dstBase = (byte*)dstPixels;
                long srcStride = locked.Stride;
                long dstStride = result.RowBytes;
                long copyBytes = (long)width * 4;
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(srcBase + y * srcStride, dstBase + y * dstStride, dstStride, copyBytes);
                }
            }
            catch
            {
                result?.Dispose();
                throw;
            }
            finally
            {
                gdiBitmap.UnlockBits(locked);
            }

            return result;
        }
        finally
        {
            slice?.Dispose();
        }
    }

    public static void Save(this SKBitmap bitmap, string filePath, SKEncodedImageFormat format, int quality = 100)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (format == SKEncodedImageFormat.Jpeg) EnsureJpegSupported(bitmap);
        using FileStream stream = new(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
        bitmap.Save(stream, format, quality);
    }

    public static void Save(this SKBitmap bitmap, Stream stream, ImageFileFormat format, int quality = 100)
    {
        bitmap.Save(stream, format switch
        {
            ImageFileFormat.Jpeg => SKEncodedImageFormat.Jpeg,
            ImageFileFormat.Gif => SKEncodedImageFormat.Gif,
            ImageFileFormat.Bmp => SKEncodedImageFormat.Bmp,
            ImageFileFormat.Webp => SKEncodedImageFormat.Webp,
            _ => SKEncodedImageFormat.Png
        }, quality);
    }

    public static void Save(this SKBitmap bitmap, string filePath, ImageFileFormat format, int quality = 100)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (format == ImageFileFormat.Jpeg) EnsureJpegSupported(bitmap);
        using FileStream stream = new(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
        bitmap.Save(stream, format, quality);
    }

    public static ImageFileFormat GetImageFormat(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => ImageFileFormat.Jpeg,
        ".gif" => ImageFileFormat.Gif,
        ".bmp" => ImageFileFormat.Bmp,
        ".webp" => ImageFileFormat.Webp,
        _ => ImageFileFormat.Png
    };

    public static SKBitmap ByteArrayToBitmap(byte[] bytes)
    {
        using MemoryStream stream = new(bytes, false);
        return Decode(stream);
    }

    public static SKBitmap CreateThumbnail(SKBitmap source, int width, int height,
        ImageSamplingMode interpolationMode = ImageSamplingMode.HighQualityBicubic)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        float scale = Math.Max(width / (float)source.Width, height / (float)source.Height);
        float sourceWidth = width / scale, sourceHeight = height / scale;
        SKRect crop = SKRect.Create((source.Width - sourceWidth) / 2, (source.Height - sourceHeight) / 2, sourceWidth, sourceHeight);
        SKBitmap result = CreateBitmap(width, height);
        using (source)
        using (SKCanvas canvas = new(result)) canvas.DrawImage(source, crop, SKRect.Create(width, height));
        return result;
    }

    public static SKJpegEncoderOptions GetJPEGEncoderOptions(int quality, SKJpegEncoderDownsample subsampling)
        => new(Math.Clamp(quality, 0, 100), Enum.IsDefined(subsampling) ? subsampling : SKJpegEncoderDownsample.Downsample420,
            SKJpegEncoderAlphaOption.Ignore);

    public static void SaveJPEG(SKBitmap bitmap, Stream stream, int quality,
        SKJpegEncoderDownsample subsampling = SKJpegEncoderDownsample.Downsample420)
    {
        ArgumentNullException.ThrowIfNull(stream);
        EnsureJpegSupported(bitmap);
        using SKPixmap pixels = bitmap.PeekPixels();
        if (!EncodeOnce(stream, output => pixels.Encode(output, GetJPEGEncoderOptions(quality, subsampling))))
            throw new InvalidDataException("Image encoding failed: Jpeg.");
    }

    public static void SaveJPEG(SKBitmap bitmap, string path, int quality,
        SKJpegEncoderDownsample subsampling = SKJpegEncoderDownsample.Downsample420)
    {
        EnsureJpegSupported(bitmap);
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        SaveJPEG(bitmap, stream, quality, subsampling);
    }

    public static SKWebpEncoderOptions GetWebPEncoderOptions(int quality, bool lossless, int compressionEffort)
        => lossless
            ? new(SKWebpEncoderCompression.Lossless, Math.Clamp(compressionEffort, 0, 100))
            : new(SKWebpEncoderCompression.Lossy, Math.Clamp(quality, 0, 100));

    public static void SaveWebP(SKBitmap bitmap, Stream stream, SKWebpEncoderOptions options)
    {
        using SKPixmap pixels = bitmap.PeekPixels();
        if (!EncodeOnce(stream, output => pixels.Encode(output, options)))
            throw new InvalidDataException("Image encoding failed: Webp.");
    }
    public static MemoryStream SavePNG(SKBitmap bitmap, PNGBitDepth depth)
    {
        MemoryStream stream = new(); SavePNG(bitmap, stream, depth); return stream;
    }
    public static void SavePNG(SKBitmap bitmap, Stream stream, PNGBitDepth depth)
    {
        SavePNG(bitmap, stream, depth, long.MaxValue);
    }

    // The PNG filter setting as FastPngWriter knows it. A mix of filters other than "all" keeps Skia's encoder.
    private static bool TryGetFastFilter(SKPngEncoderFilterFlags flags, out FastPngFilter filter)
    {
        filter = flags switch
        {
            SKPngEncoderFilterFlags.None => FastPngFilter.None,
            SKPngEncoderFilterFlags.Sub => FastPngFilter.Sub,
            SKPngEncoderFilterFlags.Up => FastPngFilter.Up,
            SKPngEncoderFilterFlags.Avg => FastPngFilter.Average,
            SKPngEncoderFilterFlags.Paeth => FastPngFilter.Paeth,
            // With no filter flag set Skia's encoder chooses per row too.
            SKPngEncoderFilterFlags.AllFilters or SKPngEncoderFilterFlags.NoFilters => FastPngFilter.Adaptive,
            _ => (FastPngFilter)(-1)
        };
        return filter >= 0;
    }

    // zlib-ng's level 1 favors speed. Level 2 gives sizes closer to Skia's level 1.
    private static int ToFastPngLevel(int level) => level <= 0 ? 0 : Math.Min(9, level + 1);

    [field: ThreadStatic]
    internal static long PngFastDispatchCount { get; private set; }

    [field: ThreadStatic]
    internal static long PngSkiaDispatchCount { get; private set; }

    /// <summary>
    /// Pre-checks whether <see cref="TrySaveOpaquePngDirect"/> can handle <paramref name="bitmap"/> without falling back,
    /// so callers can avoid running side-effecting path resolution (<c>HandleExistsFile</c>) before checking eligibility.
    /// </summary>
    public static unsafe bool CanSaveOpaquePngDirect(SKBitmap bitmap, PNGBitDepth depth,
        SKPngEncoderOptions options, bool knownOpaque = false)
    {
        if (bitmap == null) return false;
        bool withinBounds = bitmap.Width <= FastPngWriter.MaxSide && bitmap.Height <= FastPngWriter.MaxSide;
        if (!withinBounds || depth is not (PNGBitDepth.Default or PNGBitDepth.Automatic or PNGBitDepth.Bit24) ||
            bitmap.ColorSpace != null || !TryGetFastFilter(options.FilterFlags, out _) ||
            !TryGetDirectPixels(bitmap, out _, out _, out _))
        {
            return false;
        }

        return knownOpaque || !IsImageTransparent(bitmap);
    }

    /// <summary>
    /// Zero-LOH direct file + optional clipboard HGLOBAL PNG save for local opaque 8-bit captures.
    /// Uses the same <see cref="ToFastPngLevel"/> mapping and full 5-filter Adaptive scoring as
    /// <see cref="SavePNG(SKBitmap, Stream, PNGBitDepth, long, SKPngEncoderOptions)"/> so local captures
    /// keep full lossless compression quality (zero file-size regression) at sub-10 ms speed.
    /// Returns false without touching disk if the bitmap requires Skia fallback or transparency handling.
    /// </summary>
    public static FastPngWriter.ProgressiveSession TryCreateProgressiveOpaquePngSession(
        PNGBitDepth depth, SKPngEncoderOptions options, bool allocDibHGlobal, bool allowContinueAfterReadback = false)
    {
        if (depth is not (PNGBitDepth.Default or PNGBitDepth.Automatic or PNGBitDepth.Bit24) ||
            !TryGetFastFilter(options.FilterFlags, out FastPngFilter filter))
        {
            return null;
        }

        int fastLevel = ToFastPngLevel(options.ZLibLevel);
        if (!FastPngWriter.CanUseFastDeflate(fastLevel))
        {
            return null;
        }

        return new FastPngWriter.ProgressiveSession(filter, fastLevel, alphaChannel: false,
            allocDibHGlobal: allocDibHGlobal, allowContinueAfterReadback: allowContinueAfterReadback);
    }

    public static FastPngWriter.DirectRingSession TryCreateDirectRingOpaquePngSession(
        PNGBitDepth depth, SKPngEncoderOptions options, bool allocDibHGlobal)
    {
        if (depth is not (PNGBitDepth.Default or PNGBitDepth.Automatic or PNGBitDepth.Bit24) ||
            !TryGetFastFilter(options.FilterFlags, out FastPngFilter filter))
        {
            return null;
        }

        int fastLevel = ToFastPngLevel(options.ZLibLevel);
        if (!FastPngWriter.CanUseFastDeflate(fastLevel))
        {
            return null;
        }

        return new FastPngWriter.DirectRingSession(filter, fastLevel, allocDibHGlobal);
    }

    public static unsafe bool TrySaveOpaquePngDirect(SKBitmap bitmap, string filePath, PNGBitDepth depth,
        SKPngEncoderOptions options, bool allocClipboardHGlobal, bool allocDibHGlobal,
        out IntPtr pngHGlobal, out int pngByteCount, out IntPtr dibHGlobal, out int dibByteCount,
        bool knownOpaque = false)
    {
        return TrySaveOpaquePngDirectProgressive(bitmap, filePath, depth, options, allocClipboardHGlobal, allocDibHGlobal,
            out pngHGlobal, out pngByteCount, out dibHGlobal, out dibByteCount, knownOpaque, progressiveSession: null);
    }

    public static unsafe bool TrySaveOpaquePngDirectProgressive(SKBitmap bitmap, string filePath, PNGBitDepth depth,
        SKPngEncoderOptions options, bool allocClipboardHGlobal, bool allocDibHGlobal,
        out IntPtr pngHGlobal, out int pngByteCount, out IntPtr dibHGlobal, out int dibByteCount,
        bool knownOpaque, FastPngWriter.ProgressiveSession progressiveSession)
    {
        pngHGlobal = IntPtr.Zero;
        pngByteCount = 0;
        dibHGlobal = IntPtr.Zero;
        dibByteCount = 0;
        if (bitmap == null || string.IsNullOrEmpty(filePath)) return false;
        bool withinBounds = bitmap.Width <= FastPngWriter.MaxSide && bitmap.Height <= FastPngWriter.MaxSide;
        if (!withinBounds || depth is not (PNGBitDepth.Default or PNGBitDepth.Automatic or PNGBitDepth.Bit24) ||
            bitmap.ColorSpace != null || !TryGetFastFilter(options.FilterFlags, out FastPngFilter filter) ||
            !TryGetDirectPixels(bitmap, out byte* direct, out int rowBytes, out long byteCount))
        {
            return false;
        }

        if (!knownOpaque && IsImageTransparent(bitmap))
        {
            return false;
        }

        int fastLevel = ToFastPngLevel(options.ZLibLevel);
        PngFastDispatchCount++;
        try
        {
            return FastPngWriter.WriteOpaqueDirectToFileProgressive(
                filePath, direct, byteCount, rowBytes, bitmap.Width, bitmap.Height,
                bitmap.ColorType == SKColorType.Bgra8888, filter, fastLevel,
                alphaChannel: false,
                allocClipboardHGlobal: allocClipboardHGlobal,
                allocDibHGlobal: allocDibHGlobal,
                out pngHGlobal, out pngByteCount, out dibHGlobal, out dibByteCount,
                preEncoded: progressiveSession);
        }
        finally
        {
            GC.KeepAlive(bitmap);
        }
    }

    // Returns false when the encoded PNG exceeds the limit, so callers can discard it without encoding the remaining rows.
    public static bool SavePNG(SKBitmap bitmap, Stream stream, PNGBitDepth depth, long sizeLimit)
    {
        return SavePNG(bitmap, stream, depth, sizeLimit, SKPngEncoderOptions.Default);
    }

    public static unsafe bool SavePNG(SKBitmap bitmap, Stream stream, PNGBitDepth depth, long sizeLimit, SKPngEncoderOptions options)
    {
        bool withinBounds = bitmap.Width <= FastPngWriter.MaxSide && bitmap.Height <= FastPngWriter.MaxSide;
        bool? transparent = null;
        if (withinBounds && depth is PNGBitDepth.Default or PNGBitDepth.Automatic or PNGBitDepth.Bit24 &&
            bitmap.ColorSpace == null && TryGetFastFilter(options.FilterFlags, out FastPngFilter filter) &&
            TryGetDirectPixels(bitmap, out byte* direct, out int rowBytes, out long byteCount))
        {
            transparent = IsImageTransparent(bitmap);
            if (!transparent.Value)
            {
                PngFastDispatchCount++;
                try
                {
                    return FastPngWriter.WriteOpaque(stream, direct, byteCount, rowBytes, bitmap.Width, bitmap.Height,
                        bitmap.ColorType == SKColorType.Bgra8888, filter, ToFastPngLevel(options.ZLibLevel), sizeLimit: sizeLimit,
                        alphaChannel: false);
                }
                finally
                {
                    GC.KeepAlive(bitmap);
                }
            }
        }

        PngSkiaDispatchCount++;
        // Unbounded saves encode into Skia's own memory and are copied once (see EncodeOnce). Stage bounded saves so
        // even an unseekable destination is untouched on rejection.
        bool bounded = sizeLimit != long.MaxValue;
        using MemoryStream staged = bounded ? new MemoryStream() : null;
        using SizeLimitedWStream limited = bounded ? new(staged, sizeLimit) : null;
        using SKDynamicMemoryWStream native = bounded ? null : new();
        SKWStream output = bounded ? limited : native;
        bool encoded;
        bool opaqueOutput = withinBounds && (depth == PNGBitDepth.Bit24 || depth == PNGBitDepth.Automatic &&
            (bitmap.AlphaType == SKAlphaType.Opaque || !(transparent ?? IsImageTransparent(bitmap))));
        if (opaqueOutput && (bitmap.AlphaType != SKAlphaType.Opaque ||
            bitmap.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888)))
        {
            using SKBitmap opaque = new(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using (SkiaPixelBuffer source = new(bitmap, true, PixelAccess.ReadOnly))
            using (SkiaPixelBuffer target = new(opaque, true, PixelAccess.WriteOnly))
            {
                for (int index = 0; index < source.PixelCount; index++)
                {
                    ColorBgra pixel = source.GetPixel(index); pixel.Alpha = 255; target.SetPixel(index, pixel);
                }
            }
            using SKPixmap pixels = opaque.PeekPixels();
            encoded = pixels.Encode(output, options);
        }
        else if (withinBounds && depth == PNGBitDepth.Bit32)
        {
            using SKBitmap rgba = new(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888,
                SKAlphaType.Unpremul, bitmap.ColorSpace));
            using SKPixmap source = bitmap.PeekPixels();
            if (!source.ReadPixels(rgba.Info, rgba.GetPixels(), rgba.RowBytes))
                throw new InvalidDataException("Unable to read image pixels.");
            using SKPixmap pixels = rgba.PeekPixels();
            encoded = pixels.Encode(output, options);
        }
        else
        {
            using SKPixmap pixels = bitmap.PeekPixels();
            encoded = pixels.Encode(output, options);
        }

        if (!encoded && !(limited?.SizeLimitExceeded ?? false)) throw new InvalidDataException("Image encoding failed: Png.");
        if (encoded && bounded) staged.WriteTo(stream);
        else if (encoded)
        {
            using SKData data = native.DetachAsData();
            WriteOnce(stream, data);
        }
        return encoded;
    }

    private sealed class SizeLimitedWStream : SKManagedWStream
    {
        private readonly long sizeLimit;
        private long bytesWritten;
        public bool SizeLimitExceeded { get; private set; }

        public SizeLimitedWStream(Stream stream, long sizeLimit) : base(stream, false)
        {
            this.sizeLimit = Math.Max(0, sizeLimit);
        }

        protected override bool OnWrite(IntPtr buffer, IntPtr size)
        {
            long count = size.ToInt64();
            if (SizeLimitExceeded || count > sizeLimit - bytesWritten)
            {
                SizeLimitExceeded = true;
                return false;
            }

            if (!base.OnWrite(buffer, size)) return false;
            bytesWritten += count;
            return true;
        }
    }

    public static string ImageToBase64(SKBitmap bitmap, ImageFileFormat format)
    {
        using MemoryStream stream = new(); bitmap.Save(stream, format); return Convert.ToBase64String(stream.ToArray());
    }

    public static void FlipInPlace(this SKBitmap bitmap, bool horizontal, bool vertical)
    {
        using SKBitmap result = CreateBitmap(bitmap.Width, bitmap.Height);
        using (SKCanvas canvas = new(result))
        {
            canvas.Translate(horizontal ? bitmap.Width : 0, vertical ? bitmap.Height : 0);
            canvas.Scale(horizontal ? -1 : 1, vertical ? -1 : 1);
            canvas.DrawBitmap(bitmap, 0, 0);
        }
        bitmap.Reset();
        if (!bitmap.TryAllocPixels(result.Info)) throw new InvalidOperationException("Unable to allocate transformed image pixels.");
        using SKPixmap pixels = result.PeekPixels();
        if (!pixels.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes)) throw new InvalidOperationException("Unable to copy transformed image pixels.");
    }

    public static void RotateFlipInPlace(this SKBitmap bitmap, int rotateFlip)
    {
        int rotation = rotateFlip & 3;
        bool swap = rotation % 2 == 1;
        using SKBitmap result = CreateBitmap(swap ? bitmap.Height : bitmap.Width, swap ? bitmap.Width : bitmap.Height);
        using (SKCanvas canvas = new(result))
        {
            canvas.Translate(result.Width / 2f, result.Height / 2f);
            if ((rotateFlip & 4) != 0) canvas.Scale(-1, 1);
            canvas.RotateDegrees(rotation * 90);
            canvas.Translate(-bitmap.Width / 2f, -bitmap.Height / 2f);
            canvas.DrawBitmap(bitmap, 0, 0);
        }
        bitmap.Reset();
        if (!bitmap.TryAllocPixels(result.Info)) throw new InvalidOperationException("Unable to allocate transformed image pixels.");
        using SKPixmap pixels = result.PeekPixels();
        if (!pixels.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes)) throw new InvalidOperationException("Unable to copy transformed image pixels.");
    }
}
