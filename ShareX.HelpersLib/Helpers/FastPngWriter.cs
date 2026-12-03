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

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace ShareX.HelpersLib;

// FastPngWriter: a PNG writer for opaque 8-bit screenshots that uses several cores. It writes RGB files, or RGBA
// files whose alpha is 255 everywhere (what ShareX's default bit depth setting gives for a capture).
//
// A PNG's pixel data is one zlib stream: every row gets a filter byte, then everything is deflated. The usual
// writers do that on one core. Here the picture is cut into horizontal bands; each band filters its rows and
// deflates them on its own core, ending on a byte boundary without closing the stream (a sync flush), and the
// bands are then joined into one valid zlib stream (the checksum of each band is combined). The result is an
// ordinary PNG with the same pixels; only the bytes differ from another writer's.
//
// "Adaptive" is the "all filters" choice of libpng: for each row try the five filters and keep the one whose
// output has the smallest sum of absolute values. The five filters are computed 32 bytes at a time.
internal enum FastPngFilter { None = 0, Sub = 1, Up = 2, Average = 3, Paeth = 4, Adaptive = 5 }

public static unsafe class FastPngWriter
{
    internal const int MaxSide = 1_000_000;
    internal static bool HasSourceExtent(int width, int height, int rowBytes, long byteCount) =>
        width > 0 && height > 0 && rowBytes >= checked((long)width * 4) &&
        byteCount >= checked((long)(height - 1) * rowBytes + (long)width * 4);

    private const int Slack = 64;              // room behind a row buffer so 32-byte loads may run past its end
    private const int SmallImageBytes = 384 * 1024;
    private const int MinBandBytes = 192 * 1024;
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly uint[] CrcTable = MakeCrcTable();
    private static readonly uint IdatTypeCrc = Crc(0xFFFFFFFFu, "IDAT"u8);

    // The bands' buffers come from a pool of the writer's own, which ReleaseBuffers drops. The shared pool keeps
    // what a save returned until a later full collection finds it unused for a minute, and a ShareX that has gone
    // idle runs no further collection, so up to a picture's worth per save stayed committed for good.
    private static ArrayPool<byte> pool = NewPool();

    private static ArrayPool<byte> NewPool() => ArrayPool<byte>.Create(maxArrayLength: 1 << 24, maxArraysPerBucket: 32);

    /// <summary>Lets the buffers of earlier saves go; a save still running keeps the pool it started with.</summary>
    public static void ReleaseBuffers() => Volatile.Write(ref pool, NewPool());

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
        // Small saves stay on the calling thread; large images use 2x core bands (up to 32) with work-stealing
        // so complex UI/photo bands don't stall idle cores while keeping each band well above the 32 KB zlib window.
        int maxWorkers = Environment.ProcessorCount;
        int wanted = rawSize < SmallImageBytes ? 1 : (rawSize >= 4 * 1024 * 1024 ? Math.Min(maxWorkers * 2, 32) : maxWorkers);
        int bandCount = bands > 0 ? Math.Min(bands, height) :
            checked((int)Math.Clamp(rawSize / MinBandBytes, 1, Math.Min(wanted, height)));

        // Keep each deflate result and its IDAT framing within managed array limits,
        // including incompressible data and the final stream checksum.
        int maxBandRows = (1 << 29) / (stride + 1);
        bandCount = Math.Max(bandCount, (height + maxBandRows - 1) / maxBandRows);

        // The second byte names the level as zlib does: fastest, fast, default, best.
        byte zlibFlags = level < 2 ? (byte)0x01 : level < 6 ? (byte)0x5E : level == 6 ? (byte)0x9C : (byte)0xDA;

        ArrayPool<byte> buffers = Volatile.Read(ref pool);
        Band[] results = new Band[bandCount];
        try
        {
            if (bandCount == 1)
            {
                results[0] = EncodeBand(buffers, pixels, rowBytes, width, bpp, 0, height, blueFirst, filter, level, strategy,
                    first: true, last: true, zlibFlags);
            }
            else
            {
                EncodeParallelBands(results, buffers, pixels, rowBytes, width, height, bpp, blueFirst, filter, level, strategy, zlibFlags);
            }

            // signature 8, IHDR 25, IEND 12, plus each band's IDAT (12 framing + band.Length; band 0 already embeds zlibHeader;
            // single-band also embeds the 4-byte Adler trailer, multi-band appends 4-byte combined Adler trailer to last band).
            long fileSize = 8 + 25 + 12 + (bandCount > 1 ? 4 : 0);
            foreach (Band band in results) fileSize = checked(fileSize + 12 + band.Length);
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
            BinaryPrimitives.WriteInt32BigEndian(header, width);
            BinaryPrimitives.WriteInt32BigEndian(header.Slice(4), height);
            header[8] = 8;   // bits per channel
            header[9] = alphaChannel ? (byte)6 : (byte)2; // colour type: RGBA or RGB
            header[10] = 0; // deflate compression
            header[11] = 0; // standard PNG filters
            header[12] = 0; // no interlacing
            WriteChunk(output, "IHDR"u8, header, default);

            uint adler = 1;
            Span<byte> trailer = stackalloc byte[4];
            for (int i = 0; i < bandCount; i++)
            {
                Band band = results[i];
                adler = i == 0 ? band.Adler : AdlerCombine(adler, band.Adler, band.RawLength);
                bool appendTrailer = bandCount > 1 && i == bandCount - 1;
                if (appendTrailer)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(trailer, adler);
                    uint finalCrc = Crc(band.IdatCrc, trailer) ^ 0xFFFFFFFFu;
                    WriteIdatChunkPrehashed(output, new ReadOnlySpan<byte>(band.Data, band.Offset, band.Length), trailer, finalCrc);
                }
                else
                {
                    WriteIdatChunkPrehashed(output, new ReadOnlySpan<byte>(band.Data, band.Offset, band.Length), default, band.IdatCrc ^ 0xFFFFFFFFu);
                }
            }

            WriteChunk(output, "IEND"u8, default, default);
            return true;
        }
        finally
        {
            foreach (Band band in results)
            {
                if (band.Data != null) buffers.Return(band.Data);
            }
        }
    }

    private static void EncodeParallelBands(Band[] results, ArrayPool<byte> buffers, byte* pixels, int rowBytes,
        int width, int height, int bpp, bool blueFirst, FastPngFilter filter, int level, ZLibCompressionStrategy strategy, byte zlibFlags)
    {
        int bandCount = results.Length;
        // The bands are handed out by a counter. This thread works on them too and waits only for bands a
        // helper has already taken, so a busy thread pool makes a save slower but cannot hold it up: a helper
        // that starts late finds nothing left. (Parallel.For waits for every helper it queued, and a capture
        // is saved from a thread of its own, which cannot run a queued helper itself.)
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
                    results[index] = EncodeBand(buffers, pixels, rowBytes, width, bpp, first, end, blueFirst, filter, level, strategy,
                        first: index == 0, last: index == bandCount - 1, zlibFlags);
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
        public byte[] Data;      // deflate blocks of this band (rented directly from buffers)
        public int Offset;
        public int Length;
        public uint Adler;       // checksum of this band's filtered bytes
        public uint IdatCrc;     // running CRC32 of "IDAT" + payload (before final XOR)
        public long RawLength;   // how many filtered bytes that is
    }

    // Lightweight growable pooled write stream so EncodeBand never allocates an LOH MemoryStream or copies the band output.
    private sealed class PooledBufferStream : Stream
    {
        private readonly ArrayPool<byte> _pool;
        private byte[] _buffer;
        private int _length;

        public PooledBufferStream(ArrayPool<byte> pool, int initialCapacity)
        {
            _pool = pool;
            _buffer = pool.Rent(initialCapacity);
        }

        public byte[] Buffer => _buffer;
        public int WrittenLength => _length;

        public void WritePrefix(byte b0, byte b1)
        {
            EnsureCapacity(2);
            _buffer[_length++] = b0;
            _buffer[_length++] = b1;
        }

        public byte[] DetachBuffer()
        {
            byte[] buf = _buffer;
            _buffer = null;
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
            buffer.CopyTo(_buffer.AsSpan(_length));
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
            if (required <= _buffer.Length) return;
            int newSize = Math.Max(required, _buffer.Length <= (int.MaxValue / 2) ? _buffer.Length * 2 : required);
            byte[] next = _pool.Rent(newSize);
            try
            {
                System.Buffer.BlockCopy(_buffer, 0, next, 0, _length);
            }
            catch
            {
                _pool.Return(next);
                throw;
            }
            byte[] old = _buffer;
            _buffer = next;
            _pool.Return(old);
        }

        protected override void Dispose(bool disposing)
        {
            byte[] buf = _buffer;
            if (buf != null)
            {
                _buffer = null;
                _pool.Return(buf);
            }
            base.Dispose(disposing);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Band EncodeBand(ArrayPool<byte> buffers, byte* pixels, int rowBytes, int width, int bpp, int firstRow, int endRow, bool blueFirst,
        FastPngFilter filter, int level, ZLibCompressionStrategy strategy, bool first, bool last, byte zlibFlags)
    {
        int rowCount = checked(endRow - firstRow);
        int stride = checked(width * bpp);
        int line = checked(stride + 1);
        int rowSize = checked(bpp + stride + Slack);
        int rowsSize = checked(2 * rowSize);
        int workSize = filter == FastPngFilter.Adaptive ? checked(5 * (stride + Slack)) : 0;
        int chunkRows = Math.Min(rowCount, Math.Clamp(131072 / line, 1, 32));
        int chunkSize = checked(chunkRows * line);

        // The dispatcher validated the last visible source byte. The checked row, work and
        // chunk capacities above bound every pixel and filter offset, including SIMD stores.
        int rawLength = checked(line * rowCount);
        int compressedCapacity = Math.Max(4096, rawLength / 4);
        int tailRows = rowCount % chunkRows;
        int tailSize = checked(tailRows * line);
        long firstOffset = checked((long)firstRow * rowBytes);
        long previousOffset = firstRow == 0 ? 0 : checked(firstOffset - rowBytes);

        using Rental rowsBuffer = new(buffers, rowsSize);
        using Rental workBuffer = new(buffers, workSize);
        using Rental chunk = new(buffers, chunkSize);
        using PooledBufferStream compressed = new(buffers, compressedCapacity);
        if (first && !last)
        {
            // Embed the 2-byte zlib header directly at the front of band 0 so CRC32 is fully parallel.
            compressed.WritePrefix(0x78, zlibFlags);
        }

        uint adlerA = 1, adlerB = 0;
        int offset, length;
        uint checksum;

        fixed (byte* rows = rowsBuffer.Data, work = workBuffer.Data, chunkStart = chunk.Data)
        {
            byte* current = rows + bpp, previous = rows + rowSize + bpp;
            new Span<byte>(rows, rowsSize).Clear();
            if (firstRow > 0) ToFileOrder(pixels + previousOffset, previous, width, blueFirst, bpp);

            ZLibCompressionOptions options = new() { CompressionLevel = level, CompressionStrategy = strategy };
            // For the final band the compressor can also compute its Adler checksum natively.
            Stream deflate = last ? new ZLibStream(compressed, options, leaveOpen: true) :
                new DeflateStream(compressed, options, leaveOpen: true);
            try
            {
                int chunkOffset = 0;
                for (int y = firstRow; y < endRow; y++)
                {
                    ToFileOrder(pixels + checked((long)y * rowBytes), current, width, blueFirst, bpp);
                    byte* target = chunkStart + chunkOffset;
                    target[0] = (byte)FilterRow(current, previous, stride, bpp, filter, work, target + 1);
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

                if (last)
                {
                    deflate.Dispose();           // closes the zlib stream: writes final block + 4-byte Adler trailer
                    int written = compressed.WrittenLength;
                    if (first)
                    {
                        // Single-band: overwrite ZLibStream's 2-byte header with our canonical zlib header bytes and keep full payload+trailer!
                        compressed.Buffer[0] = 0x78;
                        compressed.Buffer[1] = zlibFlags;
                        offset = 0;
                        length = written;
                        checksum = BinaryPrimitives.ReadUInt32BigEndian(compressed.Buffer.AsSpan(checked(written - 4), 4));
                    }
                    else
                    {
                        offset = 2;
                        length = checked(written - 6); // exclude zlib header and per-band checksum
                        checksum = BinaryPrimitives.ReadUInt32BigEndian(compressed.Buffer.AsSpan(checked(2 + length), 4));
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
        }

        uint idatCrc = Crc(IdatTypeCrc, compressed.Buffer.AsSpan(offset, length));
        byte[] data = compressed.DetachBuffer();
        return new Band { Data = data, Offset = offset, Length = length, Adler = checksum, IdatCrc = idatCrc, RawLength = rawLength };
    }

    private readonly ref struct Rental(ArrayPool<byte> pool, int length)
    {
        public readonly byte[] Data = length == 0 ? null : pool.Rent(length);

        public void Dispose()
        {
            if (Data != null) pool.Return(Data);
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

    // Writes the filtered row to target and returns the filter used.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int FilterRow(byte* current, byte* previous, int stride, int bpp, FastPngFilter filter, byte* work, byte* target)
    {
        if (filter != FastPngFilter.Adaptive)
        {
            Apply((int)filter, current, previous, stride, bpp, target, false, long.MaxValue);
            return (int)filter;
        }

        // Identical scanlines have an all-zero Up residual, the lowest possible score.
        // For a completely zero row, None wins the tie with Up.
        ReadOnlySpan<byte> row = new(current, stride);
        if (row.SequenceEqual(new ReadOnlySpan<byte>(previous, stride)))
        {
            new Span<byte>(target, stride).Clear();
            return row.ContainsAnyExcept((byte)0) ? (int)FastPngFilter.Up : (int)FastPngFilter.None;
        }

        // Try cheap, typically winning filters (Up=2, Sub=1) first to establish a tight early-exit bound before
        // running Average=3, None=0, and expensive Paeth=4. Preserve exact libpng tie-breaking (lowest index wins).
        int workSize = stride + Slack;
        int best = 2;
        long bestSum = Apply(2, current, previous, stride, bpp, work + 2L * workSize, true, long.MaxValue);

        void TryCandidate(int candidate)
        {
            long sum = Apply(candidate, current, previous, stride, bpp, work + (long)candidate * workSize, true, bestSum);
            if (sum < bestSum || (sum == bestSum && candidate < best))
            {
                bestSum = sum;
                best = candidate;
            }
        }

        TryCandidate(1);
        TryCandidate(3);
        TryCandidate(0);
        TryCandidate(4);

        Buffer.MemoryCopy(work + (long)best * workSize, target, stride, stride);
        return best;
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
