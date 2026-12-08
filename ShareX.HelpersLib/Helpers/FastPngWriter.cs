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

using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace ShareX.HelpersLib;

// FastPngWriter: a PNG writer for opaque 8-bit screenshots that uses several cores. Verified-opaque captures
// (Default, Automatic, and Bit24) are written as 24-bit RGB files (omitting the constant 255 alpha channel);
// callers can also request 32-bit RGBA with alpha=255 via alphaChannel: true.
//
// A PNG's pixel data is one zlib stream: every row gets a filter byte, then everything is deflated. The usual
// writers do that on one core. Here the picture is cut into horizontal bands; each band filters its rows and
// deflates them on its own core, ending on a byte boundary without closing the stream (a sync flush), and the
// bands are then joined into one valid zlib stream (the checksum of each band is combined). The result is an
// ordinary PNG with the same pixels; only the bytes differ from another writer's.
//
// "Adaptive" is the "all filters" choice of libpng: Up is evaluated directly into the output row first; at zlib
// level >= 2 (SavePNG / uploads / editor exports), rows with average residual > 0.25/byte score all five PNG
// filters 32 bytes at a time in AVX2 registers. At zlib level <= 1 (TrySaveOpaquePngDirect local-only level-1
// fast capture), rows with average residual <= 4.0/byte keep Up and remaining rows evaluate Sub in AVX2 registers
// to pair with zlib-ng deflate_quick while keeping stream/upload PNG sizes unchanged.
internal enum FastPngFilter { None = 0, Sub = 1, Up = 2, Average = 3, Paeth = 4, Adaptive = 5 }

public static unsafe class FastPngWriter
{
    internal const int MaxSide = 1_000_000;
    internal static bool HasSourceExtent(int width, int height, int rowBytes, long byteCount) =>
        width > 0 && height > 0 && rowBytes >= checked((long)width * 4) &&
        byteCount >= checked((long)(height - 1) * rowBytes + (long)width * 4);

    private const int Slack = 64;              // room behind a row buffer so 32-byte loads may run past its end
    private const int SmallImageBytes = 384 * 1024;
    private const int MinBandBytes = 256 * 1024;
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly uint[] CrcTable = MakeCrcTable();
    private static readonly uint IdatTypeCrc = Crc(0xFFFFFFFFu, "IDAT"u8);

    internal readonly record struct DirectWriteStageProfile(
        double EncodeAndStreamMs,
        double DiskFlushCloseMs,
        double ClipboardBufferMs,
        int BandCount);

    [field: ThreadStatic]
    internal static DirectWriteStageProfile LastDirectWriteProfile { get; private set; }

    // Unmanaged native buffer pool so multi-megabyte band buffers never allocate on the managed LOH and
    // ReleaseBuffers() decommits memory straight back to the OS immediately without waiting for a full GC.
    private static NativeBufferPool pool = new();

    /// <summary>Immediately frees idle native buffers; any save still running frees its buffers as soon as it finishes.</summary>
    public static void ReleaseBuffers()
    {
        NativeBufferPool previous = Interlocked.Exchange(ref pool, new NativeBufferPool());
        previous.RetireAndFreeIdle();
        if (OperatingSystem.IsWindows())
        {
            WindowsClipboard.ReleaseCachedHandles();
        }
    }

    private sealed class NativeBufferPool
    {
        private const int MinBucketShift = 12; // 4 KB
        private const int MaxBucketShift = 26; // 64 MB
        private const int BucketCount = MaxBucketShift - MinBucketShift + 1;
        private const int MaxPerBucket = 48;
        private const long MaxPooledBytes = 128L * 1024 * 1024; // Hard 128 MB ceiling across all buckets between idle trims

        private readonly object _sync = new();
        private readonly Stack<IntPtr>[] _buckets = new Stack<IntPtr>[BucketCount];
        private long _pooledBytes;
        private bool _retired;

        public byte* Rent(int minLength, out int capacity)
        {
            if (minLength <= 0)
            {
                capacity = 0;
                return null;
            }

            int shift = Math.Max(MinBucketShift, BitOperations.Log2((uint)Math.Max(1, minLength - 1)) + 1);
            if (shift > MaxBucketShift)
            {
                capacity = minLength;
                return (byte*)NativeMemory.Alloc((nuint)minLength);
            }

            capacity = 1 << shift;
            int idx = shift - MinBucketShift;
            lock (_sync)
            {
                if (!_retired)
                {
                    Stack<IntPtr> stack = _buckets[idx];
                    if (stack != null && stack.Count > 0)
                    {
                        _pooledBytes -= capacity;
                        return (byte*)stack.Pop();
                    }
                }
            }

            return (byte*)NativeMemory.Alloc((nuint)capacity);
        }

        public void Return(byte* ptr, int capacity)
        {
            if (ptr == null) return;
            int shift = BitOperations.Log2((uint)Math.Max(1, capacity));
            if ((1 << shift) != capacity || shift < MinBucketShift || shift > MaxBucketShift)
            {
                NativeMemory.Free(ptr);
                return;
            }

            int idx = shift - MinBucketShift;
            lock (_sync)
            {
                if (!_retired && _pooledBytes + capacity <= MaxPooledBytes)
                {
                    Stack<IntPtr> stack = _buckets[idx] ??= new Stack<IntPtr>(8);
                    if (stack.Count < MaxPerBucket)
                    {
                        stack.Push((IntPtr)ptr);
                        _pooledBytes += capacity;
                        return;
                    }
                }
            }

            NativeMemory.Free(ptr);
        }

        public void RetireAndFreeIdle()
        {
            List<IntPtr> toFree = null;
            lock (_sync)
            {
                _retired = true;
                _pooledBytes = 0;
                for (int i = 0; i < BucketCount; i++)
                {
                    Stack<IntPtr> stack = _buckets[i];
                    if (stack != null && stack.Count > 0)
                    {
                        toFree ??= new List<IntPtr>(32);
                        while (stack.Count > 0)
                        {
                            toFree.Add(stack.Pop());
                        }
                    }
                    _buckets[i] = null;
                }
            }

            if (toFree != null)
            {
                for (int i = 0; i < toFree.Count; i++)
                {
                    NativeMemory.Free((void*)toFree[i]);
                }
            }
        }
    }

    /// <summary>
    /// Pre-warms multi-band Adaptive/Sub RGBA/RGB encoding, SIMD filters, Adler-32, CRC-32, and DIB conversion
    /// with a small non-solid gradient bitmap so first-capture JIT overhead is eliminated.
    /// </summary>
    public static void WarmUp()
    {
        const int w = 128, h = 16;
        using SkiaSharp.SKBitmap bmp = new(new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
        byte* ptr = (byte*)bmp.GetPixels();
        int rowBytes = bmp.RowBytes;
        for (int y = 0; y < h; y++)
        {
            byte* row = ptr + (long)y * rowBytes;
            for (int x = 0; x < w; x++)
            {
                int o = x * 4;
                row[o] = (byte)((x * 5 + y * 13) & 0xFF);
                row[o + 1] = (byte)((x * 11 + y * 7) & 0xFF);
                row[o + 2] = (byte)((x * 3 + y * 17) & 0xFF);
                row[o + 3] = 255;
            }
        }

        _ = SkiaImageHelpers.IsImageTransparent(bmp);
        using MemoryStream ms = new(8192);
        WriteOpaque(ms, ptr, (long)h * rowBytes, rowBytes, w, h, true, FastPngFilter.Adaptive, 1, bands: 2, alphaChannel: true);
        ms.SetLength(0);
        WriteOpaque(ms, ptr, (long)h * rowBytes, rowBytes, w, h, true, FastPngFilter.Sub, 1, bands: 2, alphaChannel: false);

        if (OperatingSystem.IsWindows())
        {
            IntPtr hDib = SkiaImageHelpers.TryCreateOpaqueDibHGlobal(bmp, knownOpaque: true, out _);
            if (hDib != IntPtr.Zero) WindowsClipboard.FreeHGlobal(hDib);
        }

        GC.KeepAlive(bmp);
        ReleaseBuffers();
    }

    /// <summary>
    /// Writes 4-byte pixels (blue or red first) as an RGB PNG, where the fourth byte is ignored, or with
    /// alphaChannel as an RGBA PNG, where it is written as it is: the caller makes sure the picture has no
    /// see-through pixel, since premultiplied colours would be wrong in the file.
    /// level is the zlib level 0-9 of .NET's own compressor. bands 0 = one per core, as far as the picture is big
    /// enough. Returns false, writing nothing, when the file would be larger than sizeLimit.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool WriteOpaque(Stream output, byte* pixels, long byteCount, int rowBytes, int width, int height, bool blueFirst,
        FastPngFilter filter, int level, int bands = 0, long sizeLimit = long.MaxValue, bool alphaChannel = false)
    {
        const ZLibCompressionStrategy strategy = ZLibCompressionStrategy.Default;
        if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (pixels == null || !HasSourceExtent(width, height, rowBytes, byteCount))
            throw new ArgumentException("Source pixels do not cover every row.", nameof(pixels));
        int bpp = alphaChannel ? 4 : 3; // bytes per pixel in the file
        int stride = checked(width * bpp);
        long rawSize = checked((long)(stride + 1) * height);
        // Small saves stay on the calling thread; large images use 1.25x logical-core bands (up to 40) with work-stealing
        // so fast P-cores steal past E-cores while avoiding excessive per-band deflateInit2_ native allocations.
        int maxWorkers = Environment.ProcessorCount;
        int wanted = rawSize < SmallImageBytes ? 1 : (rawSize >= 4 * 1024 * 1024 ? Math.Min(maxWorkers + (maxWorkers >> 2), 40) : maxWorkers);
        int bandCount = bands > 0 ? Math.Min(bands, height) :
            checked((int)Math.Clamp(rawSize / MinBandBytes, 1, Math.Min(wanted, height)));

        // Keep each deflate result and its IDAT framing within managed array limits,
        // including incompressible data and the final stream checksum.
        int maxBandRows = (1 << 29) / (stride + 1);
        bandCount = Math.Max(bandCount, (height + maxBandRows - 1) / maxBandRows);

        // The second byte names the level as zlib does: fastest, fast, default, best.
        byte zlibFlags = level < 2 ? (byte)0x01 : level < 6 ? (byte)0x5E : level == 6 ? (byte)0x9C : (byte)0xDA;

        NativeBufferPool buffers = Volatile.Read(ref pool);
        Band[] results = new Band[bandCount];
        try
        {
            if (bandCount == 1)
            {
                results[0] = EncodeBand(buffers, pixels, rowBytes, width, height, bpp, 0, height, blueFirst, filter, level, strategy,
                    first: true, last: true, zlibFlags, null, 0);
            }
            else
            {
                EncodeParallelBands(results, buffers, pixels, rowBytes, width, height, bpp, blueFirst, filter, level, strategy, zlibFlags, onWorkersQueued: null);
            }

            long fileSize = ComputeTotalPngFileSize(results, bandCount);
            if (fileSize > sizeLimit)
            {
                return false;
            }

            if (output is MemoryStream ms && ms.Length == 0 && fileSize <= int.MaxValue)
            {
                int needed = checked((int)fileSize);
                if (ms.Capacity < needed) ms.Capacity = needed;
            }

            output.Write(Signature);
            Span<byte> header = stackalloc byte[13];
            WriteIhdrPayload(header, width, height, alphaChannel);
            WriteChunk(output, "IHDR"u8, header, default);

            uint adler = 1;
            Span<byte> trailer = stackalloc byte[4];
            for (int i = 0; i < bandCount; i++)
            {
                Band band = results[i];
                adler = i == 0 ? band.Adler : AdlerCombine(adler, band.Adler, band.RawLength);
                bool appendTrailer = bandCount > 1 && i == bandCount - 1;
                ReadOnlySpan<byte> bandSpan = new(band.Data + band.Offset, band.Length);
                if (appendTrailer)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(trailer, adler);
                    uint finalCrc = Crc(band.IdatCrc, trailer) ^ 0xFFFFFFFFu;
                    WriteIdatChunkPrehashed(output, bandSpan, trailer, finalCrc);
                }
                else
                {
                    WriteIdatChunkPrehashed(output, bandSpan, default, band.IdatCrc ^ 0xFFFFFFFFu);
                }
            }

            WriteChunk(output, "IEND"u8, default, default);
            return true;
        }
        finally
        {
            foreach (Band band in results)
            {
                if (band.Data != null) buffers.Return(band.Data, band.DataCapacity);
            }
        }
    }

    /// <summary>
    /// Zero-LOH direct PNG writer for local screenshot saves: streams multi-band encoded PNG chunks through a pooled
    /// 512 KB native staging buffer directly into a <see cref="SafeFileHandle"/> via <see cref="RandomAccess.Write(SafeFileHandle, ReadOnlySpan{byte}, long)"/>
    /// while fusing 24-bpp bottom-up <c>CF_DIB</c> conversion into a pre-faulted <c>GMEM_MOVEABLE</c> handle, then
    /// assembles the exact-size clipboard PNG <c>GMEM_MOVEABLE</c> handle in parallel when requested.
    /// </summary>
    internal static int TestFailDirectWriteAtBand = -1;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool WriteOpaqueDirectToFile(string filePath, byte* pixels, long byteCount, int rowBytes, int width, int height,
        bool blueFirst, FastPngFilter filter, int level, bool alphaChannel, bool allocClipboardHGlobal, bool allocDibHGlobal,
        out IntPtr pngHGlobal, out int pngByteCount, out IntPtr dibHGlobal, out int dibByteCount)
    {
        pngHGlobal = IntPtr.Zero;
        pngByteCount = 0;
        dibHGlobal = IntPtr.Zero;
        dibByteCount = 0;
        if (string.IsNullOrEmpty(filePath)) return false;
        const ZLibCompressionStrategy strategy = ZLibCompressionStrategy.Default;
        if (width is <= 0 or > MaxSide || height is <= 0 or > MaxSide)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (pixels == null || !HasSourceExtent(width, height, rowBytes, byteCount))
            throw new ArgumentException("Source pixels do not cover every row.", nameof(pixels));

        int bpp = alphaChannel ? 4 : 3;
        int stride = checked(width * bpp);
        long rawSize = checked((long)(stride + 1) * height);
        int maxWorkers = Environment.ProcessorCount;
        int wanted = rawSize < SmallImageBytes ? 1 : (rawSize >= 4 * 1024 * 1024 ? Math.Min(maxWorkers + (maxWorkers >> 2), 40) : maxWorkers);
        int bandCount = checked((int)Math.Clamp(rawSize / MinBandBytes, 1, Math.Min(wanted, height)));
        int maxBandRows = (1 << 29) / (stride + 1);
        bandCount = Math.Max(bandCount, (height + maxBandRows - 1) / maxBandRows);
        byte zlibFlags = level < 2 ? (byte)0x01 : level < 6 ? (byte)0x5E : level == 6 ? (byte)0x9C : (byte)0xDA;

        const int dibHeaderSize = 40;
        int dibStride = 0;
        int dibTotalBytes = 0;
        IntPtr liveDibHandle = IntPtr.Zero;
        byte* liveDibPixelsBase = null;
        bool liveDibLocked = false;

        if (allocDibHGlobal)
        {
            long dibStrideLong = (((long)width * 3L) + 3L) / 4L * 4L;
            long dibPixelSizeLong = dibStrideLong * height;
            long dibTotalBytesLong = dibHeaderSize + dibPixelSizeLong;
            if (dibTotalBytesLong <= int.MaxValue)
            {
                dibStride = (int)dibStrideLong;
                int dibPixelSize = (int)dibPixelSizeLong;
                dibTotalBytes = (int)dibTotalBytesLong;
                liveDibHandle = WindowsClipboard.TakeOrAllocDibHGlobal(dibTotalBytes);
                if (liveDibHandle != IntPtr.Zero)
                {
                    IntPtr dibLockedPtr = NativeMethods.GlobalLock(liveDibHandle);
                    if (dibLockedPtr != IntPtr.Zero)
                    {
                        liveDibLocked = true;
                        Span<byte> dibHeader = new((void*)dibLockedPtr, dibHeaderSize);
                        dibHeader.Clear();
                        BitConverter.TryWriteBytes(dibHeader.Slice(0), dibHeaderSize);
                        BitConverter.TryWriteBytes(dibHeader.Slice(4), width);
                        BitConverter.TryWriteBytes(dibHeader.Slice(8), height);
                        BitConverter.TryWriteBytes(dibHeader.Slice(12), (ushort)1);
                        BitConverter.TryWriteBytes(dibHeader.Slice(14), (ushort)24);
                        BitConverter.TryWriteBytes(dibHeader.Slice(20), dibPixelSize);
                        BitConverter.TryWriteBytes(dibHeader.Slice(24), 3780);
                        BitConverter.TryWriteBytes(dibHeader.Slice(28), 3780);
                        liveDibPixelsBase = (byte*)dibLockedPtr + dibHeaderSize;
                    }
                    else
                    {
                        WindowsClipboard.FreeHGlobal(liveDibHandle);
                        liveDibHandle = IntPtr.Zero;
                    }
                }
            }
        }

        long tsWriteStart = System.Diagnostics.Stopwatch.GetTimestamp();
        NativeBufferPool buffers = Volatile.Read(ref pool);
        Band[] results = new Band[bandCount];
        SafeFileHandle fileHandle = null;
        bool fileCreated = false;
        bool fileCompleted = false;

        try
        {
            if (bandCount == 1)
            {
                results[0] = EncodeBand(buffers, pixels, rowBytes, width, height, bpp, 0, height, blueFirst, filter, level, strategy,
                    first: true, last: true, zlibFlags, liveDibPixelsBase, dibStride);
                if (liveDibLocked && liveDibHandle != IntPtr.Zero)
                {
                    WindowsClipboard.UnlockHGlobal(liveDibHandle);
                    liveDibLocked = false;
                }
                long tsSingleEncoded = System.Diagnostics.Stopwatch.GetTimestamp();

                long singleFileSize = ComputeTotalPngFileSize(results, 1);
                int singleTotalBytes = checked((int)singleFileSize);
                if (allocClipboardHGlobal)
                {
                    IntPtr handle = IntPtr.Zero;
                    byte* dst = null;
                    bool unlocked = false;
                    long tsClip0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    try
                    {
                        handle = WindowsClipboard.AllocLockedHGlobal(singleTotalBytes, out dst);
                        AssemblePngIntoBuffer(dst, singleTotalBytes, results, 1, width, height, alphaChannel);
                    }
                    catch
                    {
                        if (handle != IntPtr.Zero)
                        {
                            WindowsClipboard.UnlockHGlobal(handle);
                            WindowsClipboard.FreeHGlobal(handle);
                            handle = IntPtr.Zero;
                        }
                        dst = null;
                    }
                    long tsClip1 = System.Diagnostics.Stopwatch.GetTimestamp();

                    if (handle != IntPtr.Zero && dst != null)
                    {
                        try
                        {
                            FileHelpers.CreateDirectoryFromFilePath(filePath);
                            using (SafeFileHandle singleHandle = File.OpenHandle(filePath, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.SequentialScan))
                            {
                                fileCreated = true;
                                RandomAccess.Write(singleHandle, new ReadOnlySpan<byte>(dst, singleTotalBytes), fileOffset: 0);
                            }
                            fileCompleted = true;
                            long tsDisk1 = System.Diagnostics.Stopwatch.GetTimestamp();
                            WindowsClipboard.UnlockHGlobal(handle);
                            unlocked = true;
                            pngHGlobal = handle;
                            pngByteCount = singleTotalBytes;
                            if (liveDibHandle != IntPtr.Zero)
                            {
                                dibHGlobal = liveDibHandle;
                                dibByteCount = dibTotalBytes;
                                liveDibHandle = IntPtr.Zero;
                            }
                            LastDirectWriteProfile = new DirectWriteStageProfile(
                                System.Diagnostics.Stopwatch.GetElapsedTime(tsWriteStart, tsSingleEncoded).TotalMilliseconds,
                                System.Diagnostics.Stopwatch.GetElapsedTime(tsClip1, tsDisk1).TotalMilliseconds,
                                System.Diagnostics.Stopwatch.GetElapsedTime(tsClip0, tsClip1).TotalMilliseconds,
                                1);
                            return true;
                        }
                        catch
                        {
                            if (!unlocked) WindowsClipboard.UnlockHGlobal(handle);
                            WindowsClipboard.FreeHGlobal(handle);
                            throw;
                        }
                    }
                }

                // Save-only (or clipboard HGLOBAL alloc failure fallback: save the PNG cleanly with pngHGlobal == IntPtr.Zero).
                byte* poolDst = buffers.Rent(singleTotalBytes, out int dstCap);
                try
                {
                    AssemblePngIntoBuffer(poolDst, singleTotalBytes, results, 1, width, height, alphaChannel);
                    long tsDisk0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    FileHelpers.CreateDirectoryFromFilePath(filePath);
                    using (SafeFileHandle singleHandle = File.OpenHandle(filePath, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.SequentialScan))
                    {
                        fileCreated = true;
                        RandomAccess.Write(singleHandle, new ReadOnlySpan<byte>(poolDst, singleTotalBytes), fileOffset: 0);
                    }
                    fileCompleted = true;
                    long tsDisk1 = System.Diagnostics.Stopwatch.GetTimestamp();
                    pngByteCount = singleTotalBytes;
                    if (liveDibHandle != IntPtr.Zero)
                    {
                        dibHGlobal = liveDibHandle;
                        dibByteCount = dibTotalBytes;
                        liveDibHandle = IntPtr.Zero;
                    }
                    LastDirectWriteProfile = new DirectWriteStageProfile(
                        System.Diagnostics.Stopwatch.GetElapsedTime(tsWriteStart, tsSingleEncoded).TotalMilliseconds,
                        System.Diagnostics.Stopwatch.GetElapsedTime(tsDisk0, tsDisk1).TotalMilliseconds,
                        0.0,
                        1);
                    return true;
                }
                finally
                {
                    buffers.Return(poolDst, dstCap);
                }
            }

            // Multi-band streaming pipeline: spawn worker threads immediately (fusing non-temporal 24-bpp CF_DIB output),
            // stream completed bands 0..N-1 through a pooled 512 KB native staging buffer into SafeFileHandle as each band
            // finishes, finalize IEND + handle close, then assemble the exact-size clipboard PNG HGLOBAL in parallel.
            int[] bandReady = new int[bandCount];
            int next = -1;
            int activeHelpers = 0;
            int waitingForBand = 0;
            Exception failure = null;
            object gate = new();
            IntPtr dibPixelsPtrInt = (IntPtr)liveDibPixelsBase;
            int dibRowStride = dibStride;

            void BandWorker()
            {
                try
                {
                    int index;
                    while ((index = Interlocked.Increment(ref next)) < bandCount)
                    {
                        if (Volatile.Read(ref failure) != null) break;
                        try
                        {
                            int first = checked((int)((long)height * index / bandCount));
                            int end = checked((int)((long)height * (index + 1) / bandCount));
                            results[index] = EncodeBand(buffers, pixels, rowBytes, width, height, bpp, first, end, blueFirst, filter, level, strategy,
                                first: index == 0, last: index == bandCount - 1, zlibFlags, (byte*)dibPixelsPtrInt, dibRowStride);
                            Interlocked.Exchange(ref bandReady[index], 1);
                            if (index <= Volatile.Read(ref waitingForBand))
                            {
                                lock (gate) Monitor.PulseAll(gate);
                            }
                        }
                        catch (Exception e)
                        {
                            Interlocked.CompareExchange(ref failure, e, null);
                            Interlocked.Exchange(ref next, bandCount);
                            lock (gate) Monitor.PulseAll(gate);
                        }
                    }
                }
                finally
                {
                    if (Interlocked.Decrement(ref activeHelpers) == 0)
                    {
                        lock (gate) Monitor.PulseAll(gate);
                    }
                }
            }

            void WaitBandReady(int i)
            {
                Interlocked.Exchange(ref waitingForBand, i);
                if (Volatile.Read(ref bandReady[i]) != 0 || Volatile.Read(ref failure) != null) return;

                for (int spin = 0; spin < 48; spin++)
                {
                    if (Volatile.Read(ref bandReady[i]) != 0 || Volatile.Read(ref failure) != null) return;
                    Thread.SpinWait(16);
                }

                while (Volatile.Read(ref bandReady[i]) == 0 && Volatile.Read(ref failure) == null)
                {
                    if (Volatile.Read(ref activeHelpers) == 0)
                    {
                        int steal = Interlocked.Increment(ref next);
                        if (steal < bandCount)
                        {
                            int first = checked((int)((long)height * steal / bandCount));
                            int end = checked((int)((long)height * (steal + 1) / bandCount));
                            results[steal] = EncodeBand(buffers, pixels, rowBytes, width, height, bpp, first, end, blueFirst, filter, level, strategy,
                                first: steal == 0, last: steal == bandCount - 1, zlibFlags, (byte*)dibPixelsPtrInt, dibRowStride);
                            Interlocked.Exchange(ref bandReady[steal], 1);
                            continue;
                        }
                        if (Volatile.Read(ref bandReady[i]) == 0)
                        {
                            throw new InvalidOperationException("PNG worker exited before completing band " + i);
                        }
                        break;
                    }

                    lock (gate)
                    {
                        if (Volatile.Read(ref bandReady[i]) == 0 &&
                            Volatile.Read(ref failure) == null &&
                            Volatile.Read(ref activeHelpers) > 0)
                        {
                            Monitor.Wait(gate, 5);
                        }
                    }
                }
            }

            int helperTargets = Math.Min(bandCount, Math.Max(2, Environment.ProcessorCount - 1));
            Action workerDelegate = BandWorker;
            const int IoStageTarget = 524288;
            byte* ioBuf = buffers.Rent(IoStageTarget, out int ioCap);
            int ioPos = 0;
            long diskOffset = 0;

            void FlushIoStage()
            {
                if (ioPos > 0)
                {
                    RandomAccess.Write(fileHandle, new ReadOnlySpan<byte>(ioBuf, ioPos), diskOffset);
                    diskOffset += ioPos;
                    ioPos = 0;
                }
            }

            void WriteToDiskStage(ReadOnlySpan<byte> span)
            {
                if (span.IsEmpty) return;
                if (span.Length > ioCap - ioPos)
                {
                    FlushIoStage();
                    if (span.Length >= ioCap)
                    {
                        RandomAccess.Write(fileHandle, span, diskOffset);
                        diskOffset += span.Length;
                        return;
                    }
                }
                span.CopyTo(new Span<byte>(ioBuf + ioPos, span.Length));
                ioPos += span.Length;
            }

            try
            {
                for (int w = 0; w < helperTargets; w++)
                {
                    Interlocked.Increment(ref activeHelpers);
                    if (!ThreadPool.UnsafeQueueUserWorkItem(static state => state(), workerDelegate, preferLocal: false))
                    {
                        Interlocked.Decrement(ref activeHelpers);
                        break;
                    }
                }

                if (Volatile.Read(ref activeHelpers) == 0)
                {
                    Interlocked.Increment(ref activeHelpers);
                    BandWorker();
                }

                FileHelpers.CreateDirectoryFromFilePath(filePath);
                fileHandle = File.OpenHandle(filePath, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.SequentialScan);
                fileCreated = true;

                WriteToDiskStage(Signature);
                Span<byte> ihdrChunk = stackalloc byte[25];
                BinaryPrimitives.WriteInt32BigEndian(ihdrChunk.Slice(0, 4), 13);
                "IHDR"u8.CopyTo(ihdrChunk.Slice(4, 4));
                WriteIhdrPayload(ihdrChunk.Slice(8, 13), width, height, alphaChannel);
                uint ihdrCrc = Crc(Crc(0xFFFFFFFFu, "IHDR"u8), ihdrChunk.Slice(8, 13)) ^ 0xFFFFFFFFu;
                BinaryPrimitives.WriteUInt32BigEndian(ihdrChunk.Slice(21, 4), ihdrCrc);
                WriteToDiskStage(ihdrChunk);

                uint adler = 1;
                Span<byte> idatPrefix = stackalloc byte[8];
                idatPrefix[4] = (byte)'I';
                idatPrefix[5] = (byte)'D';
                idatPrefix[6] = (byte)'A';
                idatPrefix[7] = (byte)'T';
                Span<byte> trailerAndCrc = stackalloc byte[8];

                long totalFileSize = 0;
                for (int i = 0; i < bandCount; i++)
                {
                    WaitBandReady(i);
                    if (Volatile.Read(ref failure) != null) break;
                    if (i == Volatile.Read(ref TestFailDirectWriteAtBand))
                    {
                        FlushIoStage();
                        throw new IOException("Simulated mid-stream direct write error.");
                    }

                    bool appendTrailer = i == bandCount - 1;
                    if (appendTrailer)
                    {
                        totalFileSize = ComputeTotalPngFileSize(results, bandCount);
                    }

                    Band band = results[i];
                    adler = i == 0 ? band.Adler : AdlerCombine(adler, band.Adler, band.RawLength);
                    int payloadLen = checked(band.Length + (appendTrailer ? 4 : 0));
                    BinaryPrimitives.WriteInt32BigEndian(idatPrefix.Slice(0, 4), payloadLen);
                    WriteToDiskStage(idatPrefix);

                    ReadOnlySpan<byte> bandSpan = new(band.Data + band.Offset, band.Length);
                    if (!bandSpan.IsEmpty)
                    {
                        WriteToDiskStage(bandSpan);
                    }

                    if (appendTrailer)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(trailerAndCrc.Slice(0, 4), adler);
                        uint finalCrc = Crc(band.IdatCrc, trailerAndCrc.Slice(0, 4)) ^ 0xFFFFFFFFu;
                        BinaryPrimitives.WriteUInt32BigEndian(trailerAndCrc.Slice(4, 4), finalCrc);
                        WriteToDiskStage(trailerAndCrc);
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(trailerAndCrc.Slice(0, 4), band.IdatCrc ^ 0xFFFFFFFFu);
                        WriteToDiskStage(trailerAndCrc.Slice(0, 4));
                    }
                }

                if (Volatile.Read(ref failure) == null)
                {
                    long tsBeforeDiskClose = System.Diagnostics.Stopwatch.GetTimestamp();
                    ReadOnlySpan<byte> iendChunk = [0x00, 0x00, 0x00, 0x00, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
                    WriteToDiskStage(iendChunk);
                    FlushIoStage();
                    fileHandle.Dispose();
                    fileHandle = null;
                    fileCompleted = true;
                    long tsAfterDiskClose = System.Diagnostics.Stopwatch.GetTimestamp();

                    IntPtr finalizedPngHandle = IntPtr.Zero;
                    double clipMs = 0.0;
                    if (allocClipboardHGlobal)
                    {
                        long tClip0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (totalFileSize <= int.MaxValue)
                        {
                            int exactBytes = (int)totalFileSize;
                            IntPtr handle = IntPtr.Zero;
                            bool unlocked = false;
                            try
                            {
                                handle = WindowsClipboard.AllocLockedHGlobal(exactBytes, out byte* dst);
                                AssemblePngIntoBuffer(dst, exactBytes, results, bandCount, width, height, alphaChannel);
                                WindowsClipboard.UnlockHGlobal(handle);
                                unlocked = true;
                                finalizedPngHandle = handle;
                                handle = IntPtr.Zero;
                            }
                            catch
                            {
                                // Preserve the already-completed file on disk; WorkerTask falls back to clipboard prep.
                                if (handle != IntPtr.Zero)
                                {
                                    if (!unlocked) WindowsClipboard.UnlockHGlobal(handle);
                                    WindowsClipboard.FreeHGlobal(handle);
                                }
                                finalizedPngHandle = IntPtr.Zero;
                            }
                        }
                        clipMs = System.Diagnostics.Stopwatch.GetElapsedTime(tClip0, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds;
                    }

                    pngByteCount = (int)Math.Min(int.MaxValue, totalFileSize);
                    pngHGlobal = finalizedPngHandle;
                    double encodeStreamMs = System.Diagnostics.Stopwatch.GetElapsedTime(tsWriteStart, tsBeforeDiskClose).TotalMilliseconds;
                    double diskCloseMs = System.Diagnostics.Stopwatch.GetElapsedTime(tsBeforeDiskClose, tsAfterDiskClose).TotalMilliseconds;
                    LastDirectWriteProfile = new DirectWriteStageProfile(encodeStreamMs, diskCloseMs, clipMs, bandCount);
                }
            }
            finally
            {
                buffers.Return(ioBuf, ioCap);
                if (!fileCompleted)
                {
                    // Stop remaining worker threads immediately instead of encoding the rest of the image on I/O failure.
                    Interlocked.Exchange(ref next, bandCount);
                }

                lock (gate)
                {
                    while (Volatile.Read(ref activeHelpers) != 0)
                    {
                        Monitor.Wait(gate);
                    }
                }

                // Unlock CF_DIB only AFTER every worker has exited.
                if (liveDibLocked && liveDibHandle != IntPtr.Zero)
                {
                    WindowsClipboard.UnlockHGlobal(liveDibHandle);
                    liveDibLocked = false;
                }
            }

            if (failure != null) ExceptionDispatchInfo.Throw(failure);
            if (liveDibHandle != IntPtr.Zero)
            {
                dibHGlobal = liveDibHandle;
                dibByteCount = dibTotalBytes;
                liveDibHandle = IntPtr.Zero;
            }
            return true;
        }
        finally
        {
            if (liveDibLocked && liveDibHandle != IntPtr.Zero)
            {
                WindowsClipboard.UnlockHGlobal(liveDibHandle);
            }
            if (liveDibHandle != IntPtr.Zero)
            {
                WindowsClipboard.FreeHGlobal(liveDibHandle);
            }
            fileHandle?.Dispose();
            fileHandle = null;
            if (fileCreated && !fileCompleted)
            {
                try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
            }
            foreach (Band band in results)
            {
                if (band.Data != null) buffers.Return(band.Data, band.DataCapacity);
            }
        }
    }

    private static long ComputeTotalPngFileSize(Band[] results, int bandCount)
    {
        // signature 8, IHDR 25, IEND 12, plus each band's IDAT (12 framing + band.Length; multi-band appends 4-byte Adler trailer to last band).
        long fileSize = 8 + 25 + 12 + (bandCount > 1 ? 4 : 0);
        for (int i = 0; i < bandCount; i++)
        {
            fileSize = checked(fileSize + 12 + results[i].Length);
        }
        return fileSize;
    }

    private static void WriteIhdrPayload(Span<byte> header, int width, int height, bool alphaChannel)
    {
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.Slice(4), height);
        header[8] = 8;   // bits per channel
        header[9] = alphaChannel ? (byte)6 : (byte)2; // colour type: RGBA or RGB
        header[10] = 0;  // deflate compression
        header[11] = 0;  // standard PNG filters
        header[12] = 0;  // no interlacing
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AssemblePngIntoBuffer(byte* dst, int totalBytes, Band[] results, int bandCount, int width, int height, bool alphaChannel)
    {
        Span<byte> outSpan = new(dst, totalBytes);
        Signature.CopyTo(outSpan);
        int pos = 8;

        // IHDR chunk (25 bytes: 4 len + 4 "IHDR" + 13 payload + 4 CRC)
        BinaryPrimitives.WriteInt32BigEndian(outSpan.Slice(pos, 4), 13);
        "IHDR"u8.CopyTo(outSpan.Slice(pos + 4, 4));
        Span<byte> ihdrPayload = outSpan.Slice(pos + 8, 13);
        WriteIhdrPayload(ihdrPayload, width, height, alphaChannel);
        uint ihdrCrc = Crc(Crc(0xFFFFFFFFu, "IHDR"u8), ihdrPayload) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(outSpan.Slice(pos + 21, 4), ihdrCrc);
        pos += 25;

        if (bandCount >= 8 && totalBytes >= 1024 * 1024)
        {
            int[] bandOffsets = new int[bandCount];
            uint finalAdler = 1;
            for (int i = 0; i < bandCount; i++)
            {
                bandOffsets[i] = pos;
                Band band = results[i];
                finalAdler = i == 0 ? band.Adler : AdlerCombine(finalAdler, band.Adler, band.RawLength);
                int payloadLen = band.Length + (i == bandCount - 1 ? 4 : 0);
                pos += 8 + payloadLen + 4;
            }

            // Write IEND trailer before launching disjoint IDAT band-slice copies.
            BinaryPrimitives.WriteInt32BigEndian(outSpan.Slice(pos, 4), 0);
            outSpan[pos + 4] = (byte)'I';
            outSpan[pos + 5] = (byte)'E';
            outSpan[pos + 6] = (byte)'N';
            outSpan[pos + 7] = (byte)'D';
            outSpan[pos + 8] = 0xAE;
            outSpan[pos + 9] = 0x42;
            outSpan[pos + 10] = 0x60;
            outSpan[pos + 11] = 0x82;

            const int sliceCount = 4;
            IntPtr dstPtrInt = (IntPtr)dst;
            int pendingSlices = 1;
            Exception sliceError = null;
            object sliceGate = new();

            void CopyBandRange(int startBand, int endBand)
            {
                byte* basePtr = (byte*)dstPtrInt;
                Span<byte> localTrailer = stackalloc byte[4];
                for (int i = startBand; i < endBand; i++)
                {
                    Band band = results[i];
                    bool appendTrailer = i == bandCount - 1;
                    int payloadLen = band.Length + (appendTrailer ? 4 : 0);
                    int writePos = bandOffsets[i];
                    Span<byte> chunkSpan = new(basePtr + writePos, 8 + payloadLen + 4);

                    BinaryPrimitives.WriteInt32BigEndian(chunkSpan.Slice(0, 4), payloadLen);
                    chunkSpan[4] = (byte)'I';
                    chunkSpan[5] = (byte)'D';
                    chunkSpan[6] = (byte)'A';
                    chunkSpan[7] = (byte)'T';

                    if (band.Length > 0)
                    {
                        Buffer.MemoryCopy(band.Data + band.Offset, basePtr + writePos + 8, band.Length, band.Length);
                    }

                    int crcPos = 8 + band.Length;
                    uint chunkCrc;
                    if (appendTrailer)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(localTrailer, finalAdler);
                        localTrailer.CopyTo(chunkSpan.Slice(crcPos, 4));
                        crcPos += 4;
                        chunkCrc = Crc(band.IdatCrc, localTrailer) ^ 0xFFFFFFFFu;
                    }
                    else
                    {
                        chunkCrc = band.IdatCrc ^ 0xFFFFFFFFu;
                    }

                    BinaryPrimitives.WriteUInt32BigEndian(chunkSpan.Slice(crcPos, 4), chunkCrc);
                }
            }

            try
            {
                for (int s = 1; s < sliceCount; s++)
                {
                    int sb = (bandCount * s) / sliceCount;
                    int eb = (bandCount * (s + 1)) / sliceCount;
                    Interlocked.Increment(ref pendingSlices);
                    if (!ThreadPool.UnsafeQueueUserWorkItem<(int Start, int End)>(state =>
                    {
                        try
                        {
                            CopyBandRange(state.Start, state.End);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref sliceError, ex, null);
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref pendingSlices) == 0)
                            {
                                lock (sliceGate) Monitor.Pulse(sliceGate);
                            }
                        }
                    }, (sb, eb), preferLocal: false))
                    {
                        Interlocked.Decrement(ref pendingSlices);
                        try
                        {
                            CopyBandRange(sb, eb);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref sliceError, ex, null);
                        }
                    }
                }

                CopyBandRange(0, bandCount / sliceCount);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref sliceError, ex, null);
            }
            finally
            {
                if (Interlocked.Decrement(ref pendingSlices) > 0)
                {
                    lock (sliceGate)
                    {
                        while (Volatile.Read(ref pendingSlices) > 0)
                        {
                            Monitor.Wait(sliceGate);
                        }
                    }
                }
            }

            if (sliceError != null)
            {
                ExceptionDispatchInfo.Throw(sliceError);
            }
            return;
        }

        uint adler = 1;
        Span<byte> trailer = stackalloc byte[4];
        for (int i = 0; i < bandCount; i++)
        {
            Band band = results[i];
            adler = i == 0 ? band.Adler : AdlerCombine(adler, band.Adler, band.RawLength);
            bool appendTrailer = bandCount > 1 && i == bandCount - 1;
            int payloadLen = band.Length + (appendTrailer ? 4 : 0);

            BinaryPrimitives.WriteInt32BigEndian(outSpan.Slice(pos, 4), payloadLen);
            outSpan[pos + 4] = (byte)'I';
            outSpan[pos + 5] = (byte)'D';
            outSpan[pos + 6] = (byte)'A';
            outSpan[pos + 7] = (byte)'T';
            pos += 8;

            if (band.Length > 0)
            {
                Buffer.MemoryCopy(band.Data + band.Offset, dst + pos, totalBytes - pos, band.Length);
                pos += band.Length;
            }

            uint chunkCrc;
            if (appendTrailer)
            {
                BinaryPrimitives.WriteUInt32BigEndian(trailer, adler);
                trailer.CopyTo(outSpan.Slice(pos, 4));
                pos += 4;
                chunkCrc = Crc(band.IdatCrc, trailer) ^ 0xFFFFFFFFu;
            }
            else
            {
                chunkCrc = band.IdatCrc ^ 0xFFFFFFFFu;
            }

            BinaryPrimitives.WriteUInt32BigEndian(outSpan.Slice(pos, 4), chunkCrc);
            pos += 4;
        }

        // IEND chunk (12 bytes: 00 00 00 00 'I' 'E' 'N' 'D' AE 42 60 82)
        BinaryPrimitives.WriteInt32BigEndian(outSpan.Slice(pos, 4), 0);
        outSpan[pos + 4] = (byte)'I';
        outSpan[pos + 5] = (byte)'E';
        outSpan[pos + 6] = (byte)'N';
        outSpan[pos + 7] = (byte)'D';
        outSpan[pos + 8] = 0xAE;
        outSpan[pos + 9] = 0x42;
        outSpan[pos + 10] = 0x60;
        outSpan[pos + 11] = 0x82;
    }

    private static void EncodeParallelBands(Band[] results, NativeBufferPool buffers, byte* pixels, int rowBytes,
        int width, int height, int bpp, bool blueFirst, FastPngFilter filter, int level, ZLibCompressionStrategy strategy,
        byte zlibFlags, Action onWorkersQueued)
    {
        int bandCount = results.Length;
        int next = -1, pending = bandCount;
        Exception failure = null;
        object completion = new();

        void Work()
        {
            int index;
            while ((index = Interlocked.Increment(ref next)) < bandCount)
            {
                try
                {
                    int first = checked((int)((long)height * index / bandCount));
                    int end = checked((int)((long)height * (index + 1) / bandCount));
                    results[index] = EncodeBand(buffers, pixels, rowBytes, width, height, bpp, first, end, blueFirst, filter, level, strategy,
                        first: index == 0, last: index == bandCount - 1, zlibFlags, null, 0);
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref failure, e, null);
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
            for (int i = 1; i < Math.Min(bandCount, Environment.ProcessorCount); i++)
            {
                if (!ThreadPool.UnsafeQueueUserWorkItem(static state => state(), work, preferLocal: false))
                    throw new InvalidOperationException("Unable to queue PNG worker.");
            }
            onWorkersQueued?.Invoke();
        }
        finally
        {
            Work();      // takes every band no helper has, so the wait below always ends
            lock (completion)
            {
                while (Volatile.Read(ref pending) != 0) Monitor.Wait(completion);
            }
        }

        if (failure != null) ExceptionDispatchInfo.Throw(failure);
    }

    private struct Band
    {
        public byte* Data;         // deflate blocks of this band (rented directly from NativeBufferPool)
        public int DataCapacity;
        public int Offset;
        public int Length;
        public uint Adler;         // checksum of this band's filtered bytes
        public uint IdatCrc;       // running CRC32 of "IDAT" + payload (before final XOR)
        public long RawLength;     // how many filtered bytes that is
    }

    // Growable native-memory write stream so EncodeBand never allocates or pins managed LOH buffers.
    private sealed class NativeBufferStream : Stream
    {
        private readonly NativeBufferPool _pool;
        private byte* _buffer;
        private int _capacity;
        private int _length;

        public NativeBufferStream(NativeBufferPool pool, int initialCapacity)
        {
            _pool = pool;
            _buffer = pool.Rent(initialCapacity, out _capacity);
        }

        public byte* Buffer => _buffer;
        public int WrittenLength => _length;

        public void WritePrefix(byte b0, byte b1)
        {
            EnsureCapacity(2);
            _buffer[_length++] = b0;
            _buffer[_length++] = b1;
        }

        public byte* DetachBuffer(out int capacity)
        {
            byte* buf = _buffer;
            capacity = _capacity;
            _buffer = null;
            _capacity = 0;
            return buf;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            Write(buffer.AsSpan(offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty) return;
            EnsureCapacity(buffer.Length);
            buffer.CopyTo(new Span<byte>(_buffer + _length, buffer.Length));
            _length += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            EnsureCapacity(1);
            _buffer[_length++] = value;
        }

        private void EnsureCapacity(int additional)
        {
            int required = checked(_length + additional);
            if (required <= _capacity) return;
            int grown = _capacity <= (int.MaxValue / 2) ? _capacity * 2 : required;
            byte* next = _pool.Rent(Math.Max(required, grown), out int nextCap);
            if (_length > 0)
            {
                System.Buffer.MemoryCopy(_buffer, next, nextCap, _length);
            }
            byte* old = _buffer;
            int oldCap = _capacity;
            _buffer = next;
            _capacity = nextCap;
            _pool.Return(old, oldCap);
        }

        protected override void Dispose(bool disposing)
        {
            byte* buf = _buffer;
            if (buf != null)
            {
                int cap = _capacity;
                _buffer = null;
                _capacity = 0;
                _pool.Return(buf, cap);
            }
            base.Dispose(disposing);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Band EncodeBand(NativeBufferPool buffers, byte* pixels, int rowBytes, int width, int totalHeight, int bpp, int firstRow, int endRow, bool blueFirst,
        FastPngFilter filter, int level, ZLibCompressionStrategy strategy, bool first, bool last, byte zlibFlags, byte* dibPixelsBase, int dibStride)
    {
        int rowCount = checked(endRow - firstRow);
        int stride = checked(width * bpp);
        int line = checked(stride + 1);
        int rowSize = checked(bpp + stride + Slack);
        int rowsSize = checked(2 * rowSize);
        int chunkRows = Math.Min(rowCount, Math.Clamp(131072 / line, 1, 32));
        int chunkSize = checked(chunkRows * line);

        int rawLength = checked(line * rowCount);
        int compressedCapacity = Math.Max(4096, rawLength / 2);
        int tailRows = rowCount % chunkRows;
        int tailSize = checked(tailRows * line);
        long firstOffset = checked((long)firstRow * rowBytes);
        long previousOffset = firstRow == 0 ? 0 : checked(firstOffset - rowBytes);
        int dibPadBytes = dibPixelsBase != null ? (dibStride - width * 3) : 0;

        using NativeRental rowsBuffer = new(buffers, rowsSize);
        using NativeRental chunk = new(buffers, chunkSize);
        using NativeBufferStream compressed = new(buffers, compressedCapacity);
        if (first && !last)
        {
            // Embed the 2-byte zlib header directly at the front of band 0 so CRC32 is fully parallel.
            compressed.WritePrefix(0x78, zlibFlags);
        }

        uint adlerA = 1, adlerB = 0;
        int offset, length;
        uint checksum;

        byte* rows = rowsBuffer.Ptr;
        byte* chunkStart = chunk.Ptr;
        byte* current = rows + bpp, previous = rows + rowSize + bpp;
        new Span<byte>(rows, rowsSize).Clear();
        if (firstRow > 0) ToFileOrder(pixels + previousOffset, previous, width, blueFirst, bpp);

        ZLibCompressionOptions options = new() { CompressionLevel = level, CompressionStrategy = strategy };
        Stream deflate = last ? new ZLibStream(compressed, options, leaveOpen: true) :
            new DeflateStream(compressed, options, leaveOpen: true);
        try
        {
            int chunkOffset = 0;
            for (int y = firstRow; y < endRow; y++)
            {
                byte* srcRow = pixels + checked((long)y * rowBytes);
                if (dibPixelsBase != null)
                {
                    byte* dibRowDst = dibPixelsBase + (long)(totalHeight - 1 - y) * dibStride;
                    if (bpp == 3)
                    {
                        ToFileOrderAndDib24(srcRow, current, dibRowDst, width, blueFirst);
                    }
                    else
                    {
                        ToFileOrder4AndDib24(srcRow, current, dibRowDst, width, blueFirst);
                    }
                    for (int p = 0; p < dibPadBytes; p++)
                    {
                        dibRowDst[width * 3 + p] = 0;
                    }
                }
                else
                {
                    ToFileOrder(srcRow, current, width, blueFirst, bpp);
                }

                byte* target = chunkStart + chunkOffset;
                target[0] = (byte)FilterRow(current, previous, stride, bpp, filter, target + 1, level);
                chunkOffset = checked(chunkOffset + line);
                if (chunkOffset == chunkSize || y == endRow - 1)
                {
                    ReadOnlySpan<byte> filtered = new(chunkStart, chunkOffset == chunkSize ? chunkSize : tailSize);
                    if (!last) Adler(filtered, ref adlerA, ref adlerB);
                    deflate.Write(filtered);
                    chunkOffset = 0;
                }
                byte* swap = current; current = previous; previous = swap;
            }

            if (dibPixelsBase != null && Sse2.IsSupported)
            {
                Sse2.MemoryFence();
            }

            if (last)
            {
                deflate.Dispose();           // closes the zlib stream: writes final block + 4-byte Adler trailer
                int written = compressed.WrittenLength;
                if (first)
                {
                    compressed.Buffer[0] = 0x78;
                    compressed.Buffer[1] = zlibFlags;
                    offset = 0;
                    length = written;
                    checksum = BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(compressed.Buffer + checked(written - 4), 4));
                }
                else
                {
                    offset = 2;
                    length = checked(written - 6); // exclude zlib header and per-band checksum
                    checksum = BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(compressed.Buffer + checked(2 + length), 4));
                }
            }
            else
            {
                deflate.Flush();             // sync flush: all data out, on a byte boundary, stream still open
                offset = 0;
                length = compressed.WrittenLength;
                checksum = (adlerB << 16) | adlerA;
            }
        }
        finally
        {
            deflate.Dispose();               // for a band that is not the last, what this adds is not used
        }

        uint idatCrc = Crc(IdatTypeCrc, new ReadOnlySpan<byte>(compressed.Buffer + offset, length));
        byte* data = compressed.DetachBuffer(out int dataCap);
        return new Band { Data = data, DataCapacity = dataCap, Offset = offset, Length = length, Adler = checksum, IdatCrc = idatCrc, RawLength = rawLength };
    }

    private readonly ref struct NativeRental
    {
        private readonly NativeBufferPool _pool;
        public readonly byte* Ptr;
        private readonly int _capacity;

        public NativeRental(NativeBufferPool pool, int length)
        {
            _pool = pool;
            Ptr = length == 0 ? null : pool.Rent(length, out _capacity);
        }

        public void Dispose()
        {
            if (Ptr != null) _pool.Return(Ptr, _capacity);
        }
    }

    /// <summary>
    /// Fused single-load BGRA/RGBA -> RGBA (PNG row in L1) + BGR (non-temporal bottom-up 24-bpp CF_DIB row) converter.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ToFileOrder4AndDib24(byte* source, byte* pngTarget, byte* dibTarget, int width, bool blueFirst)
    {
        int red = blueFirst ? 2 : 0, blue = 2 - red;
        int x = 0;
        if (Avx2.IsSupported && width >= 32)
        {
            while (x < width && (((nuint)(dibTarget + (long)x * 3)) & 15) != 0)
            {
                byte* s = source + (long)x * 4;
                byte r = s[red], g = s[1], b = s[blue], a = s[3];
                byte* pt = pngTarget + (long)x * 4;
                pt[0] = r; pt[1] = g; pt[2] = b; pt[3] = a;
                byte* dt = dibTarget + (long)x * 3;
                dt[0] = b; dt[1] = g; dt[2] = r;
                x++;
            }

            Vector256<byte> rgbaSwap = Vector256.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector256<byte> bgrMask = blueFirst
                ? Vector256.Create(
                    (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80,
                    0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80)
                : Vector256.Create(
                    (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80,
                    2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);

            for (; x <= width - 16; x += 16)
            {
                byte* src = source + (long)x * 4;
                Vector256<byte> raw0 = Avx.LoadVector256(src);
                Vector256<byte> raw1 = Avx.LoadVector256(src + 32);

                byte* pDst = pngTarget + (long)x * 4;
                Avx.Store(pDst, blueFirst ? Avx2.Shuffle(raw0, rgbaSwap) : raw0);
                Avx.Store(pDst + 32, blueFirst ? Avx2.Shuffle(raw1, rgbaSwap) : raw1);

                Vector256<byte> d0 = Avx2.Shuffle(raw0, bgrMask);
                Vector256<byte> d1 = Avx2.Shuffle(raw1, bgrMask);
                Vector128<byte> da = d0.GetLower(), db = d0.GetUpper(), dc = d1.GetLower(), dd = d1.GetUpper();
                byte* dDst = dibTarget + (long)x * 3;
                Sse2.StoreAlignedNonTemporal(dDst, Sse2.Or(da, Sse2.ShiftLeftLogical128BitLane(db, 12)));
                Sse2.StoreAlignedNonTemporal(dDst + 16, Sse2.Or(Sse2.ShiftRightLogical128BitLane(db, 4), Sse2.ShiftLeftLogical128BitLane(dc, 8)));
                Sse2.StoreAlignedNonTemporal(dDst + 32, Sse2.Or(Sse2.ShiftRightLogical128BitLane(dc, 8), Sse2.ShiftLeftLogical128BitLane(dd, 4)));
            }
        }

        for (; x < width; x++)
        {
            byte* s = source + (long)x * 4;
            byte r = s[red], g = s[1], b = s[blue], a = s[3];
            byte* pt = pngTarget + (long)x * 4;
            pt[0] = r; pt[1] = g; pt[2] = b; pt[3] = a;
            byte* dt = dibTarget + (long)x * 3;
            dt[0] = b; dt[1] = g; dt[2] = r;
        }
    }

    /// <summary>
    /// Fused single-load BGRA/RGBA -> RGB (PNG row in L1) + BGR (bottom-up 24-bpp CF_DIB row) converter
    /// so save+clipboard never reads the 51.65 MB desktop bitmap from DDR5 a second time.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ToFileOrderAndDib24(byte* source, byte* pngTarget, byte* dibTarget, int width, bool blueFirst)
    {
        int red = blueFirst ? 2 : 0, blue = 2 - red;
        int x = 0;
        if (Avx2.IsSupported && width >= 32)
        {
            // Peel 0..15 pixels until dibTarget + 3*x is 16-byte aligned (gcd(3, 16) == 1); every subsequent +16 pixels
            // (+48 bytes) keeps dDst, dDst+16, and dDst+32 16-byte aligned for non-temporal MOVNTDQ streaming stores.
            while (x < width && (((nuint)(dibTarget + (long)x * 3)) & 15) != 0)
            {
                byte* s = source + (long)x * 4;
                long off = (long)x * 3;
                byte r = s[red], g = s[1], b = s[blue];
                byte* pt = pngTarget + off;
                pt[0] = r; pt[1] = g; pt[2] = b;
                byte* dt = dibTarget + off;
                dt[0] = b; dt[1] = g; dt[2] = r;
                x++;
            }

            Vector256<byte> rgbMask = blueFirst
                ? Vector256.Create(
                    (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80,
                    2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80)
                : Vector256.Create(
                    (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80,
                    0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);
            Vector256<byte> bgrMask = blueFirst
                ? Vector256.Create(
                    (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80,
                    0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80)
                : Vector256.Create(
                    (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80,
                    2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);

            for (; x <= width - 16; x += 16)
            {
                byte* src = source + (long)x * 4;
                long dstOff = (long)x * 3;
                Vector256<byte> raw0 = Avx.LoadVector256(src);
                Vector256<byte> raw1 = Avx.LoadVector256(src + 32);

                Vector256<byte> p0 = Avx2.Shuffle(raw0, rgbMask);
                Vector256<byte> p1 = Avx2.Shuffle(raw1, rgbMask);
                Vector128<byte> pa = p0.GetLower(), pb = p0.GetUpper(), pc = p1.GetLower(), pd = p1.GetUpper();
                byte* pDst = pngTarget + dstOff;
                Sse2.Or(pa, Sse2.ShiftLeftLogical128BitLane(pb, 12)).Store(pDst);
                Sse2.Or(Sse2.ShiftRightLogical128BitLane(pb, 4), Sse2.ShiftLeftLogical128BitLane(pc, 8)).Store(pDst + 16);
                Sse2.Or(Sse2.ShiftRightLogical128BitLane(pc, 8), Sse2.ShiftLeftLogical128BitLane(pd, 4)).Store(pDst + 32);

                Vector256<byte> d0 = Avx2.Shuffle(raw0, bgrMask);
                Vector256<byte> d1 = Avx2.Shuffle(raw1, bgrMask);
                Vector128<byte> da = d0.GetLower(), db = d0.GetUpper(), dc = d1.GetLower(), dd = d1.GetUpper();
                byte* dDst = dibTarget + dstOff;
                Sse2.StoreAlignedNonTemporal(dDst, Sse2.Or(da, Sse2.ShiftLeftLogical128BitLane(db, 12)));
                Sse2.StoreAlignedNonTemporal(dDst + 16, Sse2.Or(Sse2.ShiftRightLogical128BitLane(db, 4), Sse2.ShiftLeftLogical128BitLane(dc, 8)));
                Sse2.StoreAlignedNonTemporal(dDst + 32, Sse2.Or(Sse2.ShiftRightLogical128BitLane(dc, 8), Sse2.ShiftLeftLogical128BitLane(dd, 4)));
            }
        }

        for (; x < width; x++)
        {
            byte* s = source + (long)x * 4;
            long off = (long)x * 3;
            byte r = s[red], g = s[1], b = s[blue];
            byte* pt = pngTarget + off;
            pt[0] = r; pt[1] = g; pt[2] = b;
            byte* dt = dibTarget + off;
            dt[0] = b; dt[1] = g; dt[2] = r;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ToFileOrder(byte* source, byte* target, int width, bool blueFirst, int bpp)
    {
        int x = 0;
        if (bpp == 4)
        {
            // All four bytes are kept; only blue and red change places when blue comes first.
            if (!blueFirst)
            {
                Buffer.MemoryCopy(source, target, (long)width * 4, (long)width * 4);
                return;
            }

            if (Avx2.IsSupported)
            {
                Vector256<byte> swap256 = Vector256.Create(
                    (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                    2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                for (; x <= width - 8; x += 8)
                {
                    Avx.Store(target + (long)x * 4, Avx2.Shuffle(Avx.LoadVector256(source + (long)x * 4), swap256));
                }
            }

            if (Ssse3.IsSupported)
            {
                Vector128<byte> swap = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                for (; x <= width - 4; x += 4)
                {
                    Ssse3.Shuffle(Sse2.LoadVector128(source + (long)x * 4), swap).Store(target + (long)x * 4);
                }
            }

            for (; x < width; x++)
            {
                byte* s = source + (long)x * 4, t = target + (long)x * 4;
                t[0] = s[2]; t[1] = s[1]; t[2] = s[0]; t[3] = s[3];
            }

            return;
        }

        if (Avx2.IsSupported && width >= 10)
        {
            Vector256<byte> mask256 = blueFirst
                ? Vector256.Create(
                    (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80,
                    2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80)
                : Vector256.Create(
                    (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80,
                    0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);

            // Pack 16 pixels (64 B -> 48 B) via three non-overlapping 16-byte stores to avoid store-forwarding stalls.
            for (; x <= width - 16; x += 16)
            {
                byte* src = source + (long)x * 4;
                byte* dst = target + (long)x * 3;
                Vector256<byte> s0 = Avx2.Shuffle(Avx.LoadVector256(src), mask256);
                Vector256<byte> s1 = Avx2.Shuffle(Avx.LoadVector256(src + 32), mask256);
                Vector128<byte> a = s0.GetLower();
                Vector128<byte> b = s0.GetUpper();
                Vector128<byte> c = s1.GetLower();
                Vector128<byte> d = s1.GetUpper();
                Sse2.Or(a, Sse2.ShiftLeftLogical128BitLane(b, 12)).Store(dst);
                Sse2.Or(Sse2.ShiftRightLogical128BitLane(b, 4), Sse2.ShiftLeftLogical128BitLane(c, 8)).Store(dst + 16);
                Sse2.Or(Sse2.ShiftRightLogical128BitLane(c, 8), Sse2.ShiftLeftLogical128BitLane(d, 4)).Store(dst + 32);
            }

            for (; x <= width - 10; x += 8)
            {
                Vector256<byte> shuf = Avx2.Shuffle(Avx.LoadVector256(source + (long)x * 4), mask256);
                byte* dst = target + (long)x * 3;
                shuf.GetLower().Store(dst);
                shuf.GetUpper().Store(dst + 12);
            }
        }

        if (Ssse3.IsSupported && width >= 6)
        {
            // 4 pixels in, 12 bytes out; the 16-byte store spills 4 bytes into the next pixels, rewritten right after.
            Vector128<byte> mask = blueFirst
                ? Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80)
                : Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);
            for (; x <= width - 6; x += 4)
            {
                Ssse3.Shuffle(Sse2.LoadVector128(source + (long)x * 4), mask).Store(target + (long)x * 3);
            }
        }

        int red = blueFirst ? 2 : 0, blue = 2 - red;
        for (; x < width; x++)
        {
            byte* s = source + (long)x * 4, t = target + (long)x * 3;
            t[0] = s[red]; t[1] = s[1]; t[2] = s[blue];
        }
    }

    // Writes the filtered row directly to target and returns the filter used (zero scratch buffer, zero extra copy).
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int FilterRow(byte* current, byte* previous, int stride, int bpp, FastPngFilter filter, byte* target, int level)
    {
        if (filter != FastPngFilter.Adaptive)
        {
            Apply((int)filter, current, previous, stride, bpp, target, false, long.MaxValue);
            return (int)filter;
        }

        // Write Up (filter 2) directly into target first: on desktop UI scanlines Up wins the majority of rows, and an
        // identical scanline yields bestSum == 0 in a single pass (eliminating a separate SequenceEqual + Clear pass).
        // By induction, None (0) or Sub (1) can tie bestSum == 0 iff every byte of current is zero, in which case None (0) wins.
        int best = 2;
        long bestSum = Apply(2, current, previous, stride, bpp, target, true, long.MaxValue);
        if (bestSum == 0)
        {
            return new ReadOnlySpan<byte>(current, stride).ContainsAnyExcept((byte)0)
                ? (int)FastPngFilter.Up
                : (int)FastPngFilter.None;
        }

        if (bestSum <= (level <= 1 ? ((long)stride * 4) : (stride >> 2)))
        {
            return (int)FastPngFilter.Up;
        }

        // Score remaining filter candidates purely in registers (zero memory stores) with tight early cutoff.
        void TryCandidate(int candidate)
        {
            long sum = ScoreFilter(candidate, current, previous, stride, bpp, bestSum);
            if (sum < bestSum || (sum == bestSum && candidate < best))
            {
                bestSum = sum;
                best = candidate;
            }
        }

        TryCandidate(1);
        if (level >= 2)
        {
            TryCandidate(3);
            TryCandidate(0);
            TryCandidate(4);
        }

        if (best != 2)
        {
            Apply(best, current, previous, stride, bpp, target, false, long.MaxValue);
        }
        return best;
    }

    // Store-free signed-residual L1 norm of a PNG filter over a row, aborting early as soon as total strictly exceeds maxSum.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long ScoreFilter(int filter, byte* current, byte* previous, int stride, int bpp, long maxSum)
    {
        long total = 0;
        int i = 0;
        if (Avx2.IsSupported)
        {
            Vector256<ulong> totals = Vector256<ulong>.Zero;
            Vector256<byte> zero = Vector256<byte>.Zero;
            int nextCheck = 128; // check horizontal sum every 4 AVX2 vectors (128 bytes) to drop losing candidates fast

            switch (filter)
            {
                case 0:
                    for (; i <= stride - 32; i += 32)
                    {
                        Vector256<byte> result = Avx.LoadVector256(current + i);
                        totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), zero).AsUInt64());
                        if (i >= nextCheck)
                        {
                            nextCheck += 128;
                            long running = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                            if (running > maxSum) return long.MaxValue;
                        }
                    }
                    break;

                case 1:
                    for (; i <= stride - 32; i += 32)
                    {
                        Vector256<byte> result = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(current + i - bpp));
                        totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), zero).AsUInt64());
                        if (i >= nextCheck)
                        {
                            nextCheck += 128;
                            long running = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                            if (running > maxSum) return long.MaxValue;
                        }
                    }
                    break;

                case 3:
                {
                    Vector256<byte> mask7F = Vector256.Create((byte)0x7F);
                    for (; i <= stride - 32; i += 32)
                    {
                        Vector256<byte> x = Avx.LoadVector256(current + i);
                        Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i);
                        Vector256<byte> half = Avx2.And(Avx2.ShiftRightLogical(Avx2.Xor(a, b).AsUInt16(), 1).AsByte(), mask7F);
                        Vector256<byte> result = Avx2.Subtract(x, Avx2.Add(Avx2.And(a, b), half));
                        totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), zero).AsUInt64());
                        if (i >= nextCheck)
                        {
                            nextCheck += 128;
                            long running = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                            if (running > maxSum) return long.MaxValue;
                        }
                    }
                    break;
                }

                default:
                    for (; i <= stride - 32; i += 32)
                    {
                        Vector256<byte> x = Avx.LoadVector256(current + i);
                        Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i), c = Avx.LoadVector256(previous + i - bpp);
                        Vector256<byte> pa = Avx2.Subtract(Avx2.Max(b, c), Avx2.Min(b, c));
                        Vector256<byte> pb = Avx2.Subtract(Avx2.Max(a, c), Avx2.Min(a, c));
                        Vector256<byte> bNotBelow = Avx2.CompareEqual(Avx2.Max(b, c), b), aNotBelow = Avx2.CompareEqual(Avx2.Max(a, c), a);
                        Vector256<byte> sameSign = Avx2.CompareEqual(bNotBelow, aNotBelow);
                        Vector256<byte> pc = Avx2.BlendVariable(Avx2.Subtract(Avx2.Max(pa, pb), Avx2.Min(pa, pb)), Avx2.AddSaturate(pa, pb), sameSign);
                        Vector256<byte> useA = Avx2.And(Avx2.CompareEqual(Avx2.Min(pa, pb), pa), Avx2.CompareEqual(Avx2.Min(pa, pc), pa));
                        Vector256<byte> useB = Avx2.CompareEqual(Avx2.Min(pb, pc), pb);
                        Vector256<byte> predictor = Avx2.BlendVariable(Avx2.BlendVariable(c, b, useB), a, useA);
                        Vector256<byte> result = Avx2.Subtract(x, predictor);
                        totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), zero).AsUInt64());
                        if (i >= nextCheck)
                        {
                            nextCheck += 128;
                            long running = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                            if (running > maxSum) return long.MaxValue;
                        }
                    }
                    break;
            }

            total = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
            if (total > maxSum) return long.MaxValue;
        }

        for (; i < stride; i++)
        {
            int x = current[i], a = current[i - bpp], b = previous[i], c = previous[i - bpp], predictor;
            switch (filter)
            {
                case 0: predictor = 0; break;
                case 1: predictor = a; break;
                case 2: predictor = b; break;
                case 3: predictor = (a + b) >> 1; break;
                default:
                {
                    int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                    predictor = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
                    break;
                }
            }

            byte value = (byte)(x - predictor);
            total += value < 128 ? value : 256 - value;
            if (total > maxSum) return long.MaxValue;
        }

        return total;
    }

    // One PNG filter over a row. With sum = true it returns the sum of the output bytes read as signed, absolute
    // (libpng's measure for choosing a filter), aborting early if total strictly exceeds maxSum.
    // a = left, b = above, c = above left.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long Apply(int filter, byte* current, byte* previous, int stride, int bpp, byte* target, bool sum, long maxSum)
    {
        long total = 0;
        int i = 0;
        if (Avx2.IsSupported)
        {
            Vector256<ulong> totals = Vector256<ulong>.Zero;
            Vector256<byte> zero = Vector256<byte>.Zero;
            bool checkCutoff = sum && maxSum < long.MaxValue;
            int nextCheck = 256; // check horizontal sum every 8 AVX2 vectors (256 bytes) to skip losing rows early

            // Hoist filter dispatch outside the inner AVX2 loop so each filter runs branch-free with minimal register pressure.
            switch (filter)
            {
                case 0:
                    if (!sum)
                    {
                        Buffer.MemoryCopy(current, target, stride, stride);
                        return 0;
                    }
                    for (; i <= stride - 32; i += 32)
                    {
                        Vector256<byte> result = Avx.LoadVector256(current + i);
                        Avx.Store(target + i, result);
                        totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), zero).AsUInt64());
                        if (checkCutoff && i >= nextCheck)
                        {
                            nextCheck += 256;
                            long running = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                            if (running > maxSum) return long.MaxValue;
                        }
                    }
                    break;

                case 1:
                    if (!sum)
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> result = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(current + i - bpp));
                            Avx.Store(target + i, result);
                        }
                    }
                    else
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> result = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(current + i - bpp));
                            Avx.Store(target + i, result);
                            totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), zero).AsUInt64());
                            if (checkCutoff && i >= nextCheck)
                            {
                                nextCheck += 256;
                                long running = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                                if (running > maxSum) return long.MaxValue;
                            }
                        }
                    }
                    break;

                case 2:
                    if (!sum)
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> result = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(previous + i));
                            Avx.Store(target + i, result);
                        }
                    }
                    else
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> result = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(previous + i));
                            Avx.Store(target + i, result);
                            totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), zero).AsUInt64());
                            if (checkCutoff && i >= nextCheck)
                            {
                                nextCheck += 256;
                                long running = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                                if (running > maxSum) return long.MaxValue;
                            }
                        }
                    }
                    break;

                case 3:
                {
                    Vector256<byte> mask7F = Vector256.Create((byte)0x7F);
                    if (!sum)
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> x = Avx.LoadVector256(current + i);
                            Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i);
                            Vector256<byte> half = Avx2.And(Avx2.ShiftRightLogical(Avx2.Xor(a, b).AsUInt16(), 1).AsByte(), mask7F);
                            Avx.Store(target + i, Avx2.Subtract(x, Avx2.Add(Avx2.And(a, b), half)));
                        }
                    }
                    else
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> x = Avx.LoadVector256(current + i);
                            Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i);
                            Vector256<byte> half = Avx2.And(Avx2.ShiftRightLogical(Avx2.Xor(a, b).AsUInt16(), 1).AsByte(), mask7F);
                            Vector256<byte> result = Avx2.Subtract(x, Avx2.Add(Avx2.And(a, b), half));
                            Avx.Store(target + i, result);
                            totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), zero).AsUInt64());
                            if (checkCutoff && i >= nextCheck)
                            {
                                nextCheck += 256;
                                long running = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                                if (running > maxSum) return long.MaxValue;
                            }
                        }
                    }
                    break;
                }

                default:
                    if (!sum)
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> x = Avx.LoadVector256(current + i);
                            Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i), c = Avx.LoadVector256(previous + i - bpp);
                            Vector256<byte> pa = Avx2.Subtract(Avx2.Max(b, c), Avx2.Min(b, c));
                            Vector256<byte> pb = Avx2.Subtract(Avx2.Max(a, c), Avx2.Min(a, c));
                            Vector256<byte> bNotBelow = Avx2.CompareEqual(Avx2.Max(b, c), b), aNotBelow = Avx2.CompareEqual(Avx2.Max(a, c), a);
                            Vector256<byte> sameSign = Avx2.CompareEqual(bNotBelow, aNotBelow);
                            Vector256<byte> pc = Avx2.BlendVariable(Avx2.Subtract(Avx2.Max(pa, pb), Avx2.Min(pa, pb)), Avx2.AddSaturate(pa, pb), sameSign);
                            Vector256<byte> useA = Avx2.And(Avx2.CompareEqual(Avx2.Min(pa, pb), pa), Avx2.CompareEqual(Avx2.Min(pa, pc), pa));
                            Vector256<byte> useB = Avx2.CompareEqual(Avx2.Min(pb, pc), pb);
                            Vector256<byte> predictor = Avx2.BlendVariable(Avx2.BlendVariable(c, b, useB), a, useA);
                            Avx.Store(target + i, Avx2.Subtract(x, predictor));
                        }
                    }
                    else
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> x = Avx.LoadVector256(current + i);
                            Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i), c = Avx.LoadVector256(previous + i - bpp);
                            Vector256<byte> pa = Avx2.Subtract(Avx2.Max(b, c), Avx2.Min(b, c));
                            Vector256<byte> pb = Avx2.Subtract(Avx2.Max(a, c), Avx2.Min(a, c));
                            Vector256<byte> bNotBelow = Avx2.CompareEqual(Avx2.Max(b, c), b), aNotBelow = Avx2.CompareEqual(Avx2.Max(a, c), a);
                            Vector256<byte> sameSign = Avx2.CompareEqual(bNotBelow, aNotBelow);
                            Vector256<byte> pc = Avx2.BlendVariable(Avx2.Subtract(Avx2.Max(pa, pb), Avx2.Min(pa, pb)), Avx2.AddSaturate(pa, pb), sameSign);
                            Vector256<byte> useA = Avx2.And(Avx2.CompareEqual(Avx2.Min(pa, pb), pa), Avx2.CompareEqual(Avx2.Min(pa, pc), pa));
                            Vector256<byte> useB = Avx2.CompareEqual(Avx2.Min(pb, pc), pb);
                            Vector256<byte> predictor = Avx2.BlendVariable(Avx2.BlendVariable(c, b, useB), a, useA);
                            Vector256<byte> result = Avx2.Subtract(x, predictor);
                            Avx.Store(target + i, result);
                            totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), zero).AsUInt64());
                            if (checkCutoff && i >= nextCheck)
                            {
                                nextCheck += 256;
                                long running = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                                if (running > maxSum) return long.MaxValue;
                            }
                        }
                    }
                    break;
            }

            if (sum)
            {
                total = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
                if (checkCutoff && total > maxSum) return long.MaxValue;
            }
        }

        for (; i < stride; i++)
        {
            int x = current[i], a = current[i - bpp], b = previous[i], c = previous[i - bpp], predictor;
            switch (filter)
            {
                case 0: predictor = 0; break;
                case 1: predictor = a; break;
                case 2: predictor = b; break;
                case 3: predictor = (a + b) >> 1; break;
                default:
                {
                    int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                    predictor = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
                    break;
                }
            }

            byte value = (byte)(x - predictor);
            target[i] = value;
            if (sum)
            {
                total += value < 128 ? value : 256 - value;
                if (total > maxSum) return long.MaxValue;
            }
        }

        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Adler(ReadOnlySpan<byte> data, ref uint a, ref uint b)
    {
        const uint modulus = 65521;
        int offset = 0;
        if (Avx2.IsSupported && data.Length >= 32)
        {
            Vector256<byte> zero = Vector256<byte>.Zero;
            Vector256<sbyte> weights = Vector256.Create(
                (sbyte)32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
                16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
            Vector256<short> ones = Vector256.Create((short)1);

            fixed (byte* ptr = data)
            {
                // Cap chunks at 120 * 32 = 3840 bytes so 32-bit lane accumulators never overflow.
                while (offset <= data.Length - 32)
                {
                    int blocks = Math.Min(120, (data.Length - offset) >> 5);
                    Vector256<uint> vs1 = Vector256<uint>.Zero;
                    Vector256<uint> vps = Vector256<uint>.Zero;
                    Vector256<uint> vs2 = Vector256<uint>.Zero;

                    for (int k = 0; k < blocks; k++, offset += 32)
                    {
                        Vector256<byte> v = Avx.LoadVector256(ptr + offset);
                        vps = Avx2.Add(vps, vs1);
                        vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(v, zero).AsUInt32());
                        Vector256<short> mad16 = Avx2.MultiplyAddAdjacent(v, weights);
                        vs2 = Avx2.Add(vs2, Avx2.MultiplyAddAdjacent(mad16, ones).AsUInt32());
                    }

                    // Sum the 4 active 32-bit lanes of vs1/vps (SAD outputs into lanes 0,2,4,6) and all 8 lanes of vs2.
                    ulong s1Add = (ulong)vs1.GetElement(0) + vs1.GetElement(2) + vs1.GetElement(4) + vs1.GetElement(6);
                    ulong psSum = (ulong)vps.GetElement(0) + vps.GetElement(2) + vps.GetElement(4) + vps.GetElement(6);
                    ulong s2Add = (ulong)vs2.GetElement(0) + vs2.GetElement(1) + vs2.GetElement(2) + vs2.GetElement(3)
                                + vs2.GetElement(4) + vs2.GetElement(5) + vs2.GetElement(6) + vs2.GetElement(7);

                    ulong bLong = b + 32UL * ((ulong)blocks * a + psSum) + s2Add;
                    ulong aLong = a + s1Add;
                    a = (uint)(aLong % modulus);
                    b = (uint)(bLong % modulus);
                }
            }
        }

        while (offset < data.Length)
        {
            int end = Math.Min(data.Length, offset + 5552); // the most bytes before the sums can overflow
            for (; offset < end; offset++) { a += data[offset]; b += a; }
            a %= modulus; b %= modulus;
        }
    }

    // The checksum of two byte runs joined, from the checksum of each and the length of the second (zlib's adler32_combine).
    private static uint AdlerCombine(uint first, uint second, long secondLength)
    {
        const uint modulus = 65521;
        uint remainder = (uint)(secondLength % modulus);
        uint sum1 = first & 0xFFFF;
        uint sum2 = (uint)((ulong)remainder * sum1 % modulus);
        sum1 += (second & 0xFFFF) + modulus - 1;
        sum2 += ((first >> 16) & 0xFFFF) + ((second >> 16) & 0xFFFF) + modulus - remainder;
        if (sum1 >= modulus) sum1 -= modulus;
        if (sum1 >= modulus) sum1 -= modulus;
        if (sum2 >= modulus << 1) sum2 -= modulus << 1;
        if (sum2 >= modulus) sum2 -= modulus;
        return sum1 | (sum2 << 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WriteIdatChunkPrehashed(Stream output, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> trailer, uint crc)
    {
        Span<byte> prefix = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(prefix, checked(payload.Length + trailer.Length));
        prefix[4] = (byte)'I';
        prefix[5] = (byte)'D';
        prefix[6] = (byte)'A';
        prefix[7] = (byte)'T';
        output.Write(prefix);
        output.Write(payload);
        if (!trailer.IsEmpty) output.Write(trailer);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ReadOnlySpan<byte> third = default)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, checked(first.Length + second.Length + third.Length));
        output.Write(number);
        output.Write(type);
        uint crc = Crc(Crc(Crc(Crc(0xFFFFFFFF, type), first), second), third) ^ 0xFFFFFFFF;
        output.Write(first);
        output.Write(second);
        output.Write(third);
        BinaryPrimitives.WriteUInt32BigEndian(number, crc);
        output.Write(number);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        // Each lookup selects one byte in one of the eight 256-entry tables.
        fixed (byte* start = data)
        fixed (uint* table = CrcTable)
        {
            int i = 0;
            // Eight bytes a step, with eight tables.
            for (; i <= data.Length - 8; i += 8)
            {
                uint low = Unsafe.ReadUnaligned<uint>(start + i);
                uint high = Unsafe.ReadUnaligned<uint>(start + i + 4);
                if (!BitConverter.IsLittleEndian)
                {
                    low = BinaryPrimitives.ReverseEndianness(low);
                    high = BinaryPrimitives.ReverseEndianness(high);
                }
                low ^= crc;
                crc = table[(7 * 256) + (low & 0xFF)] ^ table[(6 * 256) + ((low >> 8) & 0xFF)] ^ table[(5 * 256) + ((low >> 16) & 0xFF)] ^ table[(4 * 256) + (low >> 24)] ^
                    table[(3 * 256) + (high & 0xFF)] ^ table[(2 * 256) + ((high >> 8) & 0xFF)] ^ table[256 + ((high >> 16) & 0xFF)] ^ table[high >> 24];
            }

            for (; i < data.Length; i++) crc = table[(crc ^ start[i]) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }

    private static uint[] MakeCrcTable()
    {
        uint[] table = new uint[8 * 256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        for (int n = 0; n < 256; n++)
        {
            for (int t = 1; t < 8; t++) table[(t * 256) + n] = table[((t - 1) * 256) + n] >> 8 ^ table[table[((t - 1) * 256) + n] & 0xFF];
        }

        return table;
    }
}
