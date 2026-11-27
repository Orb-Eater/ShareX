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
    private const int SmallImageBytes = 1536 * 1024;
    private const int MinBandBytes = 192 * 1024;
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly uint[] CrcTable = MakeCrcTable();

    // The bands' buffers come from a pool of the writer's own, which ReleaseBuffers drops. The shared pool keeps
    // what a save returned until a later full collection finds it unused for a minute, and a ShareX that has gone
    // idle runs no further collection, so up to a picture's worth per save stayed committed for good.
    private static ArrayPool<byte> pool = NewPool();

    private static ArrayPool<byte> NewPool() => ArrayPool<byte>.Create(maxArrayLength: 1 << 24, maxArraysPerBucket: 64);

    /// <summary>Lets the buffers of earlier saves go; a save still running keeps the pool it started with.</summary>
    public static void ReleaseBuffers() => Volatile.Write(ref pool, NewPool());

    /// <summary>
    /// Writes 4-byte pixels (blue or red first) as an RGB PNG, where the fourth byte is ignored, or with
    /// alphaChannel as an RGBA PNG, where it is written as it is: the caller makes sure the picture has no
    /// see-through pixel, since premultiplied colours would be wrong in the file.
    /// level is the zlib level 0-9 of .NET's own compressor. bands 0 = one per core, as far as the picture is big
    /// enough. Returns false, writing nothing, when the file would be larger than sizeLimit.
    /// </summary>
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
        // Small saves can stay on the calling thread.
        int wanted = rawSize < SmallImageBytes ? 1 : Environment.ProcessorCount;
        int bandCount = bands > 0 ? Math.Min(bands, height) :
            checked((int)Math.Clamp(rawSize / MinBandBytes, 1, Math.Min(wanted, height)));

        // Keep each deflate result and its IDAT framing within managed array limits,
        // including incompressible data and the final stream checksum.
        int maxBandRows = (1 << 29) / (stride + 1);
        bandCount = Math.Max(bandCount, (height + maxBandRows - 1) / maxBandRows);

        ArrayPool<byte> buffers = Volatile.Read(ref pool);
        Band[] results = new Band[bandCount];
        try
        {
            if (bandCount == 1)
            {
                results[0] = EncodeBand(buffers, pixels, rowBytes, width, bpp, 0, height, blueFirst, filter, level, strategy, true);
            }
            else
            {
                EncodeParallelBands(results, buffers, pixels, rowBytes, width, height, bpp, blueFirst, filter, level, strategy);
            }

            // signature 8, IHDR 25, zlib header 2 and checksum 4, IEND 12, and 12 around each band's IDAT
            long fileSize = 8 + 25 + 2 + 4 + 12;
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
            // The second byte names the level as zlib does: fastest, fast, default, best.
            Span<byte> zlibHeader = stackalloc byte[] { 0x78, level < 2 ? (byte)0x01 : level < 6 ? (byte)0x5E : level == 6 ? (byte)0x9C : (byte)0xDA };
            Span<byte> trailer = stackalloc byte[4];
            for (int i = 0; i < bandCount; i++)
            {
                Band band = results[i];
                adler = i == 0 ? band.Adler : AdlerCombine(adler, band.Adler, band.RawLength);
                bool last = i == bandCount - 1;
                if (last) BinaryPrimitives.WriteUInt32BigEndian(trailer, adler);
                WriteChunk(output, "IDAT"u8, i == 0 ? zlibHeader : default, new ReadOnlySpan<byte>(band.Data, 0, band.Length), last ? trailer : default);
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
        int width, int height, int bpp, bool blueFirst, FastPngFilter filter, int level, ZLibCompressionStrategy strategy)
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
                    results[index] = EncodeBand(buffers, pixels, rowBytes, width, bpp, first, end, blueFirst, filter, level, strategy, index == bandCount - 1);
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
        public byte[] Data;      // deflate blocks of this band (rented)
        public int Length;
        public uint Adler;       // checksum of this band's filtered bytes
        public long RawLength;   // how many filtered bytes that is
    }

    private static Band EncodeBand(ArrayPool<byte> buffers, byte* pixels, int rowBytes, int width, int bpp, int firstRow, int endRow, bool blueFirst,
        FastPngFilter filter, int level, ZLibCompressionStrategy strategy, bool last)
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
        using MemoryStream compressed = new(compressedCapacity);
        uint adlerA = 1, adlerB = 0;
        int length;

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
                    deflate.Dispose();           // closes the zlib stream: the final block
                    length = checked((int)compressed.Length - 6); // exclude zlib header and checksum
                }
                else
                {
                    deflate.Flush();             // sync flush: all data out, on a byte boundary, stream still open
                    length = checked((int)compressed.Length);
                }
            }
            finally
            {
                deflate.Dispose();               // for a band that is not the last, what this adds is not used
            }
        }

        ReadOnlySpan<byte> payload = compressed.GetBuffer().AsSpan(last ? 2 : 0, length);
        uint checksum = last ?
            BinaryPrimitives.ReadUInt32BigEndian(compressed.GetBuffer().AsSpan(checked(2 + length), 4)) :
            (adlerB << 16) | adlerA;
        byte[] data = buffers.Rent(length);
        try
        {
            payload.CopyTo(data);
            Band result = new() { Data = data, Length = length, Adler = checksum, RawLength = rawLength };
            data = null; // results owns the rent
            return result;
        }
        finally
        {
            if (data != null) buffers.Return(data);
        }
    }

    private readonly ref struct Rental(ArrayPool<byte> pool, int length)
    {
        public readonly byte[] Data = length == 0 ? null : pool.Rent(length);

        public void Dispose()
        {
            if (Data != null) pool.Return(Data);
        }
    }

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

            if (Ssse3.IsSupported)
            {
                Vector128<byte> swap = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                for (; x <= width - 4; x += 4)
                {
                    Ssse3.Shuffle(Sse2.LoadVector128(source + (x * 4)), swap).Store(target + (x * 4));
                }
            }

            for (; x < width; x++)
            {
                byte* s = source + (x * 4), t = target + (x * 4);
                t[0] = s[2]; t[1] = s[1]; t[2] = s[0]; t[3] = s[3];
            }

            return;
        }

        if (Ssse3.IsSupported && width >= 6)
        {
            // 4 pixels in, 12 bytes out; the 16-byte store spills 4 bytes into the next pixels, rewritten right after.
            Vector128<byte> mask = blueFirst
                ? Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80)
                : Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);
            for (; x <= width - 6; x += 4)
            {
                Ssse3.Shuffle(Sse2.LoadVector128(source + (x * 4)), mask).Store(target + (x * 3));
            }
        }

        int red = blueFirst ? 2 : 0, blue = 2 - red;
        for (; x < width; x++)
        {
            byte* s = source + (x * 4), t = target + (x * 3);
            t[0] = s[red]; t[1] = s[1]; t[2] = s[blue];
        }
    }

    // Writes the filtered row to target and returns the filter used.
    private static int FilterRow(byte* current, byte* previous, int stride, int bpp, FastPngFilter filter, byte* work, byte* target)
    {
        if (filter != FastPngFilter.Adaptive)
        {
            Apply((int)filter, current, previous, stride, bpp, target, false);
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

        int workSize = stride + Slack, best = 0;
        long bestSum = long.MaxValue;
        for (int candidate = 0; candidate < 5; candidate++)
        {
            long sum = Apply(candidate, current, previous, stride, bpp, work + (long)candidate * workSize, true);
            if (sum < bestSum) { bestSum = sum; best = candidate; }
        }

        Buffer.MemoryCopy(work + (long)best * workSize, target, stride, stride);
        return best;
    }

    // One PNG filter over a row. With sum = true it returns the sum of the output bytes read as signed, absolute
    // (libpng's measure for choosing a filter). a = left, b = above, c = above left.
    private static long Apply(int filter, byte* current, byte* previous, int stride, int bpp, byte* target, bool sum)
    {
        long total = 0;
        int i = 0;
        if (Avx2.IsSupported)
        {
            Vector256<ulong> totals = Vector256<ulong>.Zero;
            for (; i <= stride - 32; i += 32)
            {
                Vector256<byte> x = Avx.LoadVector256(current + i), result;
                switch (filter)
                {
                    case 0:
                        result = x;
                        break;
                    case 1:
                        result = Avx2.Subtract(x, Avx.LoadVector256(current + i - bpp));
                        break;
                    case 2:
                        result = Avx2.Subtract(x, Avx.LoadVector256(previous + i));
                        break;
                    case 3:
                    {
                        // floor((a + b) / 2) without leaving bytes
                        Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i);
                        Vector256<byte> half = Avx2.And(Avx2.ShiftRightLogical(Avx2.Xor(a, b).AsUInt16(), 1).AsByte(), Vector256.Create((byte)0x7F));
                        result = Avx2.Subtract(x, Avx2.Add(Avx2.And(a, b), half));
                        break;
                    }
                    default:
                    {
                        Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i), c = Avx.LoadVector256(previous + i - bpp);
                        // pa = |b - c|, pb = |a - c|, pc = |(b - c) + (a - c)|: the sum when both differences have the
                        // same sign (saturated: it only has to be no smaller than pa and pb), else their difference.
                        Vector256<byte> pa = Avx2.Subtract(Avx2.Max(b, c), Avx2.Min(b, c));
                        Vector256<byte> pb = Avx2.Subtract(Avx2.Max(a, c), Avx2.Min(a, c));
                        Vector256<byte> bNotBelow = Avx2.CompareEqual(Avx2.Max(b, c), b), aNotBelow = Avx2.CompareEqual(Avx2.Max(a, c), a);
                        Vector256<byte> sameSign = Avx2.CompareEqual(bNotBelow, aNotBelow);
                        Vector256<byte> pc = Avx2.BlendVariable(Avx2.Subtract(Avx2.Max(pa, pb), Avx2.Min(pa, pb)), Avx2.AddSaturate(pa, pb), sameSign);
                        Vector256<byte> useA = Avx2.And(Avx2.CompareEqual(Avx2.Min(pa, pb), pa), Avx2.CompareEqual(Avx2.Min(pa, pc), pa));
                        Vector256<byte> useB = Avx2.CompareEqual(Avx2.Min(pb, pc), pb);
                        Vector256<byte> predictor = Avx2.BlendVariable(Avx2.BlendVariable(c, b, useB), a, useA);
                        result = Avx2.Subtract(x, predictor);
                        break;
                    }
                }

                Avx.Store(target + i, result);
                if (sum)
                {
                    // |signed byte| stays a byte (128 for -128); psadbw against zero adds 8 of them at a time.
                    totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(result.AsSByte()), Vector256<byte>.Zero).AsUInt64());
                }
            }

            total = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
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
            if (sum) total += value < 128 ? value : 256 - value;
        }

        return total;
    }

    private static void Adler(ReadOnlySpan<byte> data, ref uint a, ref uint b)
    {
        const uint modulus = 65521;
        int offset = 0;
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
