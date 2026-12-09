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
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace ShareX.HelpersLib;

/// <summary>
/// First-party RFC 1951 raw DEFLATE band encoder tailored for filtered PNG scanlines at ShareX's default
/// fast compression levels (zlib levels 1-2). Uses L2-resident 2-way 13-bit 4-byte hashing (64 KB), lazy-growing
/// sequence buffers (128 KB initial), isolated AVX2 byte-repeat RLE / all-zero / histogram leaf helpers (so the
/// main encoder methods stay free of AVX2 types and precompile cleanly into ReadyToRun native code even when
/// building with portable `-p:ShareXR2RInstructionSet=base`), adaptive noisy-span bypass (pure dynamic Huffman
/// on photographic/dithered patches), canonical length-limited dynamic Huffman coding (BTYPE=10), automatic
/// 65,535-byte Stored block fallback (BTYPE=00), and a branchless 64-bit unaligned bit-writer.
/// </summary>
internal static unsafe class FastDeflateEncoder
{
    private const int HashBits = 13;
    private const int HashSize = 1 << HashBits; // 8,192 * 8 B = 64 KB (fits inside shared E-core L2)
    private const int Hash3Bits = 13;
    private const int Hash3Size = 1 << Hash3Bits; // 32 KB, lazily allocated only in tightMode (< 4 MB crops)
    private const int InitialSeqCapacity = 16384; // 128 KB initial commit; grows on demand for unusually match-dense bands
    private const int MaxWindow = 32768;
    private const int MaxMatch = 258;
    internal const int DefaultBlockSize = 262140; // exact 4 * 65535 so every <= 256 KB band encodes as 1 dynamic block
    internal const int MaxSupportedBandLength = 16 * 1024 * 1024;

    internal const int Hash2ByteLength = HashSize * 8;               // 65,536 B (64 KB)
    internal const int InitialSeqByteLength = InitialSeqCapacity * 8; // 131,072 B (128 KB)

    [StructLayout(LayoutKind.Sequential)]
    internal struct Seq
    {
        public ushort LitLen;
        public ushort MatchLen; // 0 for literal-only chunk
        public ushort Dist;     // 1..32768 when MatchLen > 0
        public ushort Pad;      // cached (lenSym | (distSym << 8)) when MatchLen > 0
    }

    // Packed entry per slot: [sig:7 (bits 25..31) | gen:6 (bits 19..24) | guard:1 (bit 18, always 0) | relP:18 (bits 0..17)]
    [StructLayout(LayoutKind.Sequential)]
    internal struct Bucket2
    {
        public uint A;
        public uint B;
    }

    internal sealed class WorkerScratch : IDisposable
    {
        internal Bucket2* Hash2;
        internal int* Hash3;
        internal Seq* Seqs;
        internal int SeqCapacity;
        internal int BaseOffset;
        internal uint Gen; // 0 initially (matches zeroed Hash2); FindSequences advances 1..63
        private readonly Seq* _slabSeqs;
        private readonly bool _slabBacked;
        private int _disposed;

        internal WorkerScratch()
        {
            Hash2 = (Bucket2*)NativeMemory.AlignedAlloc((nuint)Hash2ByteLength, 64);
            try
            {
                Seqs = (Seq*)NativeMemory.AlignedAlloc((nuint)InitialSeqByteLength, 64);
                SeqCapacity = InitialSeqCapacity;
            }
            catch
            {
                FreeNative();
                throw;
            }

            NativeMemory.Clear(Hash2, (nuint)Hash2ByteLength);
            BaseOffset = MaxWindow + 16;
            Gen = 0;
        }

        // Slab-backed constructor: hash2Zeroed (64 KB, 64B-aligned, OS-zeroed) and seqsSlab (64B-aligned)
        // are owned by the enclosing WorkerBandContext slab and must never be freed individually here.
        internal WorkerScratch(byte* hash2Zeroed, byte* seqsSlab, int seqCapacity)
        {
            Hash2 = (Bucket2*)hash2Zeroed;
            Seqs = (Seq*)seqsSlab;
            _slabSeqs = (Seq*)seqsSlab;
            SeqCapacity = seqCapacity;
            _slabBacked = true;
            BaseOffset = MaxWindow + 16;
            Gen = 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal Seq* GrowSeqs(int minRequired)
        {
            int newCap = Math.Max(minRequired, SeqCapacity << 1);
            Seq* next = (Seq*)NativeMemory.AlignedAlloc((nuint)(newCap * sizeof(Seq)), 64);
            Buffer.MemoryCopy(Seqs, next, (long)newCap * sizeof(Seq), (long)SeqCapacity * sizeof(Seq));
            if (!_slabBacked || Seqs != _slabSeqs)
            {
                NativeMemory.AlignedFree(Seqs);
            }
            Seqs = next;
            SeqCapacity = newCap;
            return next;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal int* EnsureHash3()
        {
            if (Hash3 == null)
            {
                int* p = (int*)NativeMemory.AlignedAlloc((nuint)(Hash3Size * sizeof(int)), 64);
                NativeMemory.Clear(p, (nuint)(Hash3Size * sizeof(int)));
                Hash3 = p;
            }
            return Hash3;
        }

        private void FreeNative()
        {
            if (!_slabBacked && Hash2 != null) { NativeMemory.AlignedFree(Hash2); }
            Hash2 = null;
            if (Hash3 != null) { NativeMemory.AlignedFree(Hash3); Hash3 = null; }
            if (Seqs != null && (!_slabBacked || Seqs != _slabSeqs)) { NativeMemory.AlignedFree(Seqs); }
            Seqs = null;
            SeqCapacity = 0;
        }

        ~WorkerScratch()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                FreeNative();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                FreeNative();
                GC.SuppressFinalize(this);
            }
        }
    }

    private sealed class ScratchPool
    {
        private readonly object _sync = new();
        private readonly Stack<WorkerScratch> _idle = new(16);
        private readonly int _maxIdle = Math.Clamp(FastPngWriter.GetEffectiveProcessorCount(), 2, 32);
        private bool _retired;

        public WorkerScratch Rent()
        {
            lock (_sync)
            {
                if (!_retired && _idle.Count > 0)
                {
                    return _idle.Pop();
                }
            }
            return new WorkerScratch();
        }

        public void Return(WorkerScratch scratch)
        {
            if (scratch == null) return;
            lock (_sync)
            {
                if (!_retired && _idle.Count < _maxIdle)
                {
                    _idle.Push(scratch);
                    return;
                }
            }
            scratch.Dispose();
        }

        public void RetireAndFreeIdle()
        {
            List<WorkerScratch> toFree = null;
            lock (_sync)
            {
                _retired = true;
                if (_idle.Count > 0)
                {
                    toFree = new List<WorkerScratch>(_idle.Count);
                    while (_idle.Count > 0) toFree.Add(_idle.Pop());
                }
            }
            if (toFree != null)
            {
                for (int i = 0; i < toFree.Count; i++) toFree[i].Dispose();
            }
        }
    }

    private static ScratchPool _pool = new();

    internal static WorkerScratch RentScratch(out object poolToken)
    {
        ScratchPool current = Volatile.Read(ref _pool);
        poolToken = current;
        return current.Rent();
    }

    internal static void ReturnScratch(object poolToken, WorkerScratch scratch)
    {
        if (scratch == null) return;
        if (poolToken is ScratchPool owner)
        {
            owner.Return(scratch);
        }
        else
        {
            scratch.Dispose();
        }
    }

    internal static void ReleaseBuffers()
    {
        ScratchPool previous = Interlocked.Exchange(ref _pool, new ScratchPool());
        previous.RetireAndFreeIdle();
    }

    private static readonly ushort[] LenBase =
    [
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31,
        35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258
    ];

    private static readonly byte[] LenExtra =
    [
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2,
        3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0
    ];

    private static readonly ushort[] DistBase =
    [
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193,
        257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577
    ];

    private static readonly byte[] DistExtra =
    [
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6,
        7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13
    ];

    private static readonly byte[] PrecodeOrder =
    [
        16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15
    ];

    private static readonly byte[] BitRev8 =
    [
        0x00, 0x80, 0x40, 0xC0, 0x20, 0xA0, 0x60, 0xE0, 0x10, 0x90, 0x50, 0xD0, 0x30, 0xB0, 0x70, 0xF0,
        0x08, 0x88, 0x48, 0xC8, 0x28, 0xA8, 0x68, 0xE8, 0x18, 0x98, 0x58, 0xD8, 0x38, 0xB8, 0x78, 0xF8,
        0x04, 0x84, 0x44, 0xC4, 0x24, 0xA4, 0x64, 0xE4, 0x14, 0x94, 0x54, 0xD4, 0x34, 0xB4, 0x74, 0xF4,
        0x0C, 0x8C, 0x4C, 0xCC, 0x2C, 0xAC, 0x6C, 0xEC, 0x1C, 0x9C, 0x5C, 0xDC, 0x3C, 0xBC, 0x7C, 0xFC,
        0x02, 0x82, 0x42, 0xC2, 0x22, 0xA2, 0x62, 0xE2, 0x12, 0x92, 0x52, 0xD2, 0x32, 0xB2, 0x72, 0xF2,
        0x0A, 0x8A, 0x4A, 0xCA, 0x2A, 0xAA, 0x6A, 0xEA, 0x1A, 0x9A, 0x5A, 0xDA, 0x3A, 0xBA, 0x7A, 0xFA,
        0x06, 0x86, 0x46, 0xC6, 0x26, 0xA6, 0x66, 0xE6, 0x16, 0x96, 0x56, 0xD6, 0x36, 0xB6, 0x76, 0xF6,
        0x0E, 0x8E, 0x4E, 0xCE, 0x2E, 0xAE, 0x6E, 0xEE, 0x1E, 0x9E, 0x5E, 0xDE, 0x3E, 0xBE, 0x7E, 0xFE,
        0x01, 0x81, 0x41, 0xC1, 0x21, 0xA1, 0x61, 0xE1, 0x11, 0x91, 0x51, 0xD1, 0x31, 0xB1, 0x71, 0xF1,
        0x09, 0x89, 0x49, 0xC9, 0x29, 0xA9, 0x69, 0xE9, 0x19, 0x99, 0x59, 0xD9, 0x39, 0xB9, 0x79, 0xF9,
        0x05, 0x85, 0x45, 0xC5, 0x25, 0xA5, 0x65, 0xE5, 0x15, 0x95, 0x55, 0xD5, 0x35, 0xB5, 0x75, 0xF5,
        0x0D, 0x8D, 0x4D, 0xCD, 0x2D, 0xAD, 0x6D, 0xED, 0x1D, 0x9D, 0x5D, 0xDD, 0x3D, 0xBD, 0x7D, 0xFD,
        0x03, 0x83, 0x43, 0xC3, 0x23, 0xA3, 0x63, 0xE3, 0x13, 0x93, 0x53, 0xD3, 0x33, 0xB3, 0x73, 0xF3,
        0x0B, 0x8B, 0x4B, 0xCB, 0x2B, 0xAB, 0x6B, 0xEB, 0x1B, 0x9B, 0x5B, 0xDB, 0x3B, 0xBB, 0x7B, 0xFB,
        0x07, 0x87, 0x47, 0xC7, 0x27, 0xA7, 0x67, 0xE7, 0x17, 0x97, 0x57, 0xD7, 0x37, 0xB7, 0x77, 0xF7,
        0x0F, 0x8F, 0x4F, 0xCF, 0x2F, 0xAF, 0x6F, 0xEF, 0x1F, 0x9F, 0x5F, 0xDF, 0x3F, 0xBF, 0x7F, 0xFF
    ];

    private static readonly byte[] LenSymTable = BuildLenSymTable();

    private static byte[] BuildLenSymTable()
    {
        byte[] t = new byte[256];
        for (int s = 0; s < 29; s++)
        {
            int lo = LenBase[s] - 3;
            int hi = s == 28 ? 255 : LenBase[s + 1] - 4;
            for (int k = lo; k <= hi; k++) t[k] = (byte)s;
        }
        return t;
    }

    /// <summary>Worst-case output buffer bytes (including 8-byte unaligned bit-writer tail slack and sync-flush/header).</summary>
    internal static int GetMaxCompressedLength(int inputLength)
    {
        if (inputLength <= 0) return 128;
        int blocks = checked((int)(((long)inputLength + DefaultBlockSize - 1L) / DefaultBlockSize));
        int storedChunks = checked(blocks * 4 + 2);
        return checked(inputLength + (storedChunks * 5) + blocks + 128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash4WithSig(uint v, out uint sigMask)
    {
        uint prod = v * 0x1E35A7BDu;
        // Bucket uses bits 19..31; extract independent 7-bit signature from bits 12..18 into bits 25..31.
        sigMask = (prod << 13) & 0xFE00_0000u;
        return prod >> (32 - HashBits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash3(uint v) => ((v & 0x00FFFFFFu) * 0x1E35A7BDu) >> (32 - Hash3Bits);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetDistSym(int distMinus1)
    {
        uint d = (uint)distMinus1;
        int msb = BitOperations.Log2(d | 2u);
        return d < 2u ? (int)d : ((msb << 1) + (int)((d >> (msb - 1)) & 1u));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsTinyResidualByte(byte b, uint halfRange)
        => unchecked((byte)(b + halfRange)) <= (halfRange << 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MatchLen(byte* p, byte* q, byte* end)
    {
        byte* start = p;
        while (p + 8 <= end)
        {
            ulong diff = Unsafe.ReadUnaligned<ulong>(p) ^ Unsafe.ReadUnaligned<ulong>(q);
            if (diff != 0)
            {
                return (int)(p - start) + (BitOperations.TrailingZeroCount(diff) >> 3);
            }
            p += 8;
            q += 8;
        }
        while (p < end && *p == *q) { p++; q++; }
        return (int)(p - start);
    }

    // Isolated AVX2 leaf helpers keep the main encoder methods free of AVX2 types so crossgen2
    // precompiles them cleanly into ReadyToRun native code even on portable `base` R2R builds.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int ScanByteRunAvx2(byte* p, byte b0, int maxL, int startOffset)
    {
        int rlen = startOffset;
        Vector256<byte> vrep = Vector256.Create(b0);
        while (rlen + 32 <= maxL)
        {
            uint mask = (uint)Avx2.MoveMask(Avx2.CompareEqual(Avx.LoadVector256(p + rlen), vrep));
            if (mask != 0xFFFF_FFFFu)
            {
                return rlen + BitOperations.TrailingZeroCount(~mask);
            }
            rlen += 32;
        }
        ulong rep8 = (ulong)b0 * 0x0101_0101_0101_0101ul;
        while (rlen + 8 <= maxL && Unsafe.ReadUnaligned<ulong>(p + rlen) == rep8) rlen += 8;
        while (rlen < maxL && p[rlen] == b0) rlen++;
        return rlen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ScanByteRun(byte* p, byte b0, int maxL, uint v4)
    {
        int rlen = 4;
        ulong rep8 = ((ulong)v4 << 32) | v4;
        if (maxL >= 12)
        {
            ulong diff = Unsafe.ReadUnaligned<ulong>(p + 4) ^ rep8;
            if (diff != 0)
            {
                return 4 + (BitOperations.TrailingZeroCount(diff) >> 3);
            }
            if (Avx2.IsSupported && maxL >= 44)
            {
                return ScanByteRunAvx2(p, b0, maxL, 12);
            }
            rlen = 12;
        }
        while (rlen + 8 <= maxL && Unsafe.ReadUnaligned<ulong>(p + rlen) == rep8) rlen += 8;
        while (rlen < maxL && p[rlen] == b0) rlen++;
        return rlen;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAllZeroAvx2(byte* p, int len)
    {
        int i = 0;
        for (; i <= len - 128; i += 128)
        {
            Vector256<byte> v = Avx2.Or(
                Avx2.Or(Avx.LoadVector256(p + i), Avx.LoadVector256(p + i + 32)),
                Avx2.Or(Avx.LoadVector256(p + i + 64), Avx.LoadVector256(p + i + 96)));
            if (!Avx.TestZ(v, v)) return false;
        }
        for (; i <= len - 8; i += 8)
        {
            if (Unsafe.ReadUnaligned<ulong>(p + i) != 0) return false;
        }
        for (; i < len; i++)
        {
            if (p[i] != 0) return false;
        }
        return true;
    }

    private static bool IsAllZero(byte* p, int len)
    {
        if (len <= 0 || p[0] != 0) return false;
        if (Avx2.IsSupported && len >= 128) return IsAllZeroAvx2(p, len);
        int i = 0;
        for (; i <= len - 8; i += 8)
        {
            if (Unsafe.ReadUnaligned<ulong>(p + i) != 0) return false;
        }
        for (; i < len; i++)
        {
            if (p[i] != 0) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MergeHistogramsAvx2(uint* freq, uint* hA, uint* hB, uint* hC)
    {
        for (int i = 0; i < 256; i += 8)
        {
            Vector256<uint> sum = Avx2.Add(
                Avx2.Add(Avx.LoadVector256(freq + i), Avx.LoadVector256(hA + i)),
                Avx2.Add(Avx.LoadVector256(hB + i), Avx.LoadVector256(hC + i)));
            Avx.Store(freq + i, sum);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendLitAndMatch(WorkerScratch scratch, ref Seq* seqs, ref int seqCap, ref int seqCount, int litLen, int matchLen, int dist, ushort pad)
    {
        if ((uint)litLen <= 65535u && seqCount < seqCap)
        {
            seqs[seqCount++] = new Seq { LitLen = (ushort)litLen, MatchLen = (ushort)matchLen, Dist = (ushort)dist, Pad = pad };
            return;
        }
        int litChunks = litLen > 0 ? (litLen - 1) / 65535 : 0;
        int needed = seqCount + litChunks + 1;
        if (needed > seqCap)
        {
            seqs = scratch.GrowSeqs(needed);
            seqCap = scratch.SeqCapacity;
        }
        while (litLen > 65535)
        {
            seqs[seqCount++] = new Seq { LitLen = 65535, MatchLen = 0, Dist = 0, Pad = 0 };
            litLen -= 65535;
        }
        seqs[seqCount++] = new Seq { LitLen = (ushort)litLen, MatchLen = (ushort)matchLen, Dist = (ushort)dist, Pad = pad };
    }

    /// <summary>
    /// Compresses <paramref name="src"/>[0..<paramref name="len"/>] as a raw RFC 1951 DEFLATE segment into
    /// <paramref name="dst"/> (capacity at least <see cref="GetMaxCompressedLength"/>(<paramref name="len"/>)).
    /// When <paramref name="isFinal"/> is true, sets BFINAL=1 on the last block and pads to a byte boundary.
    /// Otherwise terminates with an empty stored sync-flush block (00 00 FF FF) so parallel bands concatenate
    /// into one valid zlib stream. When <paramref name="tightMode"/> is true (small crops), uses gentler miss
    /// skipping and tail hash insertion for slightly tighter output.
    /// </summary>
    [SkipLocalsInit]
    internal static int CompressBand(byte* src, int len, byte* dst, int dstCapacity, WorkerScratch scratch, bool isFinal, bool tightMode = false, int allZeroUpLine = 0)
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("FastDeflateEncoder requires a little-endian platform.");
        if (len < 0 || len > MaxSupportedBandLength)
            throw new ArgumentOutOfRangeException(nameof(len));
        if (dstCapacity < GetMaxCompressedLength(len))
            throw new ArgumentException("Destination buffer smaller than worst-case DEFLATE bound.", nameof(dstCapacity));

        int baseOff = 0;
        if (tightMode)
        {
            if ((long)scratch.BaseOffset + len + MaxWindow + 16 > int.MaxValue - 1024)
            {
                if (scratch.Hash3 != null)
                {
                    NativeMemory.Clear(scratch.Hash3, (nuint)(Hash3Size * sizeof(int)));
                }
                scratch.BaseOffset = MaxWindow + 16;
            }
            baseOff = scratch.BaseOffset;
            scratch.BaseOffset = baseOff + len + MaxWindow + 16;
        }

        ulong bitBuf = 0;
        int bitCnt = 0;
        byte* op = dst;

        uint* litFreq = stackalloc uint[288];
        uint* distFreq = stackalloc uint[32];
        byte* litLens = stackalloc byte[288];
        byte* distLens = stackalloc byte[32];
        uint* litPacked = stackalloc uint[288];
        uint* distPacked = stackalloc uint[32];
        byte* allLens = stackalloc byte[320];
        byte* rleSyms = stackalloc byte[320];
        byte* rleExtra = stackalloc byte[320];
        uint* preFreq = stackalloc uint[20];
        byte* preLens = stackalloc byte[20];
        ushort* preCodes = stackalloc ushort[20];
        uint* hA = stackalloc uint[256];
        uint* hB = stackalloc uint[256];
        uint* hC = stackalloc uint[256];

        Bucket2* h2 = scratch.Hash2;
        int* h3 = tightMode ? scratch.EnsureHash3() : null;

        fixed (byte* lenSymTbl = LenSymTable)
        fixed (ushort* lenBasePtr = LenBase)
        fixed (byte* lenExtraPtr = LenExtra)
        fixed (ushort* distBasePtr = DistBase)
        fixed (byte* distExtraPtr = DistExtra)
        fixed (byte* rev8 = BitRev8)
        {
            int pos = 0;
            while (pos < len)
            {
                int blkEnd = Math.Min(len, pos + DefaultBlockSize);
                int blkStart = pos;
                int rawBlkLen = blkEnd - blkStart;
                bool lastBlock = isFinal && blkEnd == len;

                new Span<uint>(litFreq, 286).Clear();
                new Span<uint>(distFreq, 30).Clear();

                int seqCount;
                if (allZeroUpLine > 1 && len <= DefaultBlockSize && (rawBlkLen % allZeroUpLine) == 0)
                {
                    seqCount = FillAllZeroUpRowsBlock(rawBlkLen, allZeroUpLine, scratch, litFreq, distFreq, lenSymTbl);
                }
                else if (IsAllZero(src + blkStart, rawBlkLen))
                {
                    seqCount = FillAllZeroBlock(rawBlkLen, scratch, litFreq, distFreq, lenSymTbl);
                }
                else
                {
                    seqCount = FindSequences(src, blkStart, blkEnd, baseOff, h2, h3, scratch, tightMode, litFreq, distFreq,
                        lenSymTbl, hA, hB, hC);
                }

                litFreq[256] = 1; // End-of-block symbol
                int numLit = 286;
                while (numLit > 257 && litFreq[numLit - 1] == 0) numLit--;
                int numDist = 30;
                while (numDist > 1 && distFreq[numDist - 1] == 0) numDist--;
                bool dummyDist = numDist == 1 && distFreq[0] == 0;
                if (dummyDist) distFreq[0] = 1;

                BuildCodeLengths(litFreq, numLit, tightMode ? 15 : 14, litLens);
                BuildCodeLengths(distFreq, numDist, 15, distLens);
                if (dummyDist) distFreq[0] = 0;

                long dynBits = 3 + 14;
                for (int i = 0; i < numLit; i++) if (litFreq[i] != 0) dynBits += (long)litFreq[i] * litLens[i];
                for (int i = 257; i < numLit; i++) if (litFreq[i] != 0) dynBits += (long)litFreq[i] * lenExtraPtr[i - 257];
                for (int i = 0; i < numDist; i++) if (distFreq[i] != 0) dynBits += (long)distFreq[i] * (distLens[i] + distExtraPtr[i]);

                int storedChunks = (rawBlkLen + 65534) / 65535;
                long storedBits = ((8 - ((bitCnt + 3) & 7)) & 7) + (storedChunks * 35L) + ((storedChunks - 1) * 5L) + ((long)rawBlkLen * 8L);

                int rleCount = EncodePrecodeRle(litLens, numLit, distLens, numDist, allLens, rleSyms, rleExtra, preFreq);
                BuildCodeLengths(preFreq, 19, 7, preLens);
                int numPre = 19;
                while (numPre > 4 && preLens[PrecodeOrder[numPre - 1]] == 0) numPre--;
                long hdrBits = numPre * 3L;
                for (int i = 0; i < 19; i++) if (preFreq[i] != 0) hdrBits += preFreq[i] * preLens[i];
                hdrBits += (preFreq[16] * 2L) + (preFreq[17] * 3L) + (preFreq[18] * 7L);

                if (dynBits + hdrBits >= storedBits)
                {
                    EmitStoredBlocks(src, blkStart, blkEnd, lastBlock, ref bitBuf, ref bitCnt, ref op);
                }
                else
                {
                    BuildCanonicalCodes16(preLens, 19, preCodes, rev8);
                    BuildCanonicalCodesPacked(litLens, numLit, litPacked, rev8, lenExtraPtr, 257);
                    BuildCanonicalCodesPacked(distLens, numDist, distPacked, rev8, distExtraPtr, 0);
                    EmitDynamicBlock(src + blkStart, scratch.Seqs, seqCount, lastBlock, numLit, numDist, numPre,
                        preLens, preCodes, rleSyms, rleExtra, rleCount, litLens, litPacked, distPacked,
                        lenBasePtr, distBasePtr,
                        ref bitBuf, ref bitCnt, ref op);
                }

                pos = blkEnd;
            }

            if (len == 0 && isFinal)
            {
                PutBits(ref bitBuf, ref bitCnt, ref op, 0b011u, 3);
                PutBits(ref bitBuf, ref bitCnt, ref op, 0u, 7);
            }

            if (!isFinal)
            {
                PutBits(ref bitBuf, ref bitCnt, ref op, 0u, 3);
                FlushToByte(ref bitBuf, ref bitCnt, ref op);
                op[0] = 0x00;
                op[1] = 0x00;
                op[2] = 0xFF;
                op[3] = 0xFF;
                op += 4;
            }
            else
            {
                FlushToByte(ref bitBuf, ref bitCnt, ref op);
            }
        }

        return (int)(op - dst);
    }

    /// <summary>
    /// Compresses a single-block band (0 &lt; <paramref name="len"/> &lt;= <see cref="DefaultBlockSize"/>) directly into
    /// an exact-sized output buffer allocated via <paramref name="allocTarget"/> (which must provide at least 8 bytes
    /// of writable tail slack beyond the requested size for unaligned 64-bit bit-writer flushes), eliminating any
    /// intermediate tempOut buffer and post-compress copy.
    /// </summary>
    [SkipLocalsInit]
    internal static int CompressSingleBlockDirect(
        byte* src, int len, WorkerScratch scratch, bool isFinal, bool tightMode, int allZeroUpLine,
        int prefixBytes, int suffixBytes, object allocOwner, void* allocCursor,
        delegate*<object, void*, int, out int, byte*> allocTarget, out byte* targetBase, out int ownedCapacity)
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("FastDeflateEncoder requires a little-endian platform.");
        if (len <= 0 || len > DefaultBlockSize)
            throw new ArgumentOutOfRangeException(nameof(len));

        int baseOff = 0;
        if (tightMode)
        {
            if ((long)scratch.BaseOffset + len + MaxWindow + 16 > int.MaxValue - 1024)
            {
                if (scratch.Hash3 != null)
                {
                    NativeMemory.Clear(scratch.Hash3, (nuint)(Hash3Size * sizeof(int)));
                }
                scratch.BaseOffset = MaxWindow + 16;
            }
            baseOff = scratch.BaseOffset;
            scratch.BaseOffset = baseOff + len + MaxWindow + 16;
        }

        uint* litFreq = stackalloc uint[288];
        uint* distFreq = stackalloc uint[32];
        byte* litLens = stackalloc byte[288];
        byte* distLens = stackalloc byte[32];
        uint* litPacked = stackalloc uint[288];
        uint* distPacked = stackalloc uint[32];
        byte* allLens = stackalloc byte[320];
        byte* rleSyms = stackalloc byte[320];
        byte* rleExtra = stackalloc byte[320];
        uint* preFreq = stackalloc uint[20];
        byte* preLens = stackalloc byte[20];
        ushort* preCodes = stackalloc ushort[20];
        uint* hA = stackalloc uint[256];
        uint* hB = stackalloc uint[256];
        uint* hC = stackalloc uint[256];

        Bucket2* h2 = scratch.Hash2;
        int* h3 = tightMode ? scratch.EnsureHash3() : null;

        fixed (byte* lenSymTbl = LenSymTable)
        fixed (ushort* lenBasePtr = LenBase)
        fixed (byte* lenExtraPtr = LenExtra)
        fixed (ushort* distBasePtr = DistBase)
        fixed (byte* distExtraPtr = DistExtra)
        fixed (byte* rev8 = BitRev8)
        {
            new Span<uint>(litFreq, 286).Clear();
            new Span<uint>(distFreq, 30).Clear();

            int seqCount;
            if (allZeroUpLine > 1 && (len % allZeroUpLine) == 0)
            {
                seqCount = FillAllZeroUpRowsBlock(len, allZeroUpLine, scratch, litFreq, distFreq, lenSymTbl);
            }
            else if (IsAllZero(src, len))
            {
                seqCount = FillAllZeroBlock(len, scratch, litFreq, distFreq, lenSymTbl);
            }
            else
            {
                seqCount = FindSequences(src, 0, len, baseOff, h2, h3, scratch, tightMode, litFreq, distFreq,
                    lenSymTbl, hA, hB, hC);
            }

            litFreq[256] = 1;
            int numLit = 286;
            while (numLit > 257 && litFreq[numLit - 1] == 0) numLit--;
            int numDist = 30;
            while (numDist > 1 && distFreq[numDist - 1] == 0) numDist--;
            bool dummyDist = numDist == 1 && distFreq[0] == 0;
            if (dummyDist) distFreq[0] = 1;

            BuildCodeLengths(litFreq, numLit, tightMode ? 15 : 14, litLens);
            BuildCodeLengths(distFreq, numDist, 15, distLens);
            if (dummyDist) distFreq[0] = 0;

            long dynBits = 3 + 14;
            for (int i = 0; i < numLit; i++) if (litFreq[i] != 0) dynBits += (long)litFreq[i] * litLens[i];
            for (int i = 257; i < numLit; i++) if (litFreq[i] != 0) dynBits += (long)litFreq[i] * lenExtraPtr[i - 257];
            for (int i = 0; i < numDist; i++) if (distFreq[i] != 0) dynBits += (long)distFreq[i] * (distLens[i] + distExtraPtr[i]);

            int storedChunks = (len + 65534) / 65535;
            long storedBits = 5L + (storedChunks * 35L) + ((storedChunks - 1) * 5L) + ((long)len * 8L);

            int rleCount = EncodePrecodeRle(litLens, numLit, distLens, numDist, allLens, rleSyms, rleExtra, preFreq);
            BuildCodeLengths(preFreq, 19, 7, preLens);
            int numPre = 19;
            while (numPre > 4 && preLens[PrecodeOrder[numPre - 1]] == 0) numPre--;
            long hdrBits = numPre * 3L;
            for (int i = 0; i < 19; i++) if (preFreq[i] != 0) hdrBits += preFreq[i] * preLens[i];
            hdrBits += (preFreq[16] * 2L) + (preFreq[17] * 3L) + (preFreq[18] * 7L);

            long totalDynBits = dynBits + hdrBits;
            bool useStored = totalDynBits >= storedBits;
            long chosenBits = useStored ? storedBits : totalDynBits;
            int exactDeflateBytes = isFinal
                ? (int)((chosenBits + 7L) >> 3)
                : ((int)((chosenBits + 3L + 7L) >> 3) + 4);

            int totalAlloc = checked(prefixBytes + exactDeflateBytes + suffixBytes);
            byte* basePtr = allocTarget(allocOwner, allocCursor, totalAlloc, out ownedCapacity);
            targetBase = basePtr;
            byte* dst = basePtr + prefixBytes;
            ulong bitBuf = 0;
            int bitCnt = 0;
            byte* op = dst;

            if (useStored)
            {
                EmitStoredBlocks(src, 0, len, isFinal, ref bitBuf, ref bitCnt, ref op);
            }
            else
            {
                BuildCanonicalCodes16(preLens, 19, preCodes, rev8);
                BuildCanonicalCodesPacked(litLens, numLit, litPacked, rev8, lenExtraPtr, 257);
                BuildCanonicalCodesPacked(distLens, numDist, distPacked, rev8, distExtraPtr, 0);
                EmitDynamicBlock(src, scratch.Seqs, seqCount, isFinal, numLit, numDist, numPre,
                    preLens, preCodes, rleSyms, rleExtra, rleCount, litLens, litPacked, distPacked,
                    lenBasePtr, distBasePtr,
                    ref bitBuf, ref bitCnt, ref op);
            }

            if (!isFinal)
            {
                PutBits(ref bitBuf, ref bitCnt, ref op, 0u, 3);
                FlushToByte(ref bitBuf, ref bitCnt, ref op);
                op[0] = 0x00;
                op[1] = 0x00;
                op[2] = 0xFF;
                op[3] = 0xFF;
                op += 4;
            }
            else
            {
                FlushToByte(ref bitBuf, ref bitCnt, ref op);
            }

            int actualBytes = (int)(op - dst);
            if (actualBytes != exactDeflateBytes)
            {
                throw new InvalidOperationException($"Direct DEFLATE size mismatch: expected {exactDeflateBytes}, wrote {actualBytes}.");
            }
            return actualBytes;
        }
    }

    private static int FillAllZeroBlock(int rawBlkLen, WorkerScratch scratch, uint* litFreq, uint* distFreq, byte* lenSymTbl)
    {
        int needed = (rawBlkLen / MaxMatch) + 2;
        Seq* seqs = needed <= scratch.SeqCapacity ? scratch.Seqs : scratch.GrowSeqs(needed);
        int seqCount = 0;
        litFreq[0] = 1;
        int rem = rawBlkLen - 1;
        int first = 1;
        while (rem >= 3)
        {
            int rl = Math.Min(MaxMatch, rem);
            byte ls = lenSymTbl[rl - 3];
            seqs[seqCount++] = new Seq { LitLen = (ushort)first, MatchLen = (ushort)rl, Dist = 1, Pad = ls };
            first = 0;
            litFreq[257 + ls]++;
            distFreq[0]++;
            rem -= rl;
        }
        if (rem > 0 || first > 0)
        {
            litFreq[0] += (uint)rem;
            seqs[seqCount++] = new Seq { LitLen = (ushort)(rem + first), MatchLen = 0, Dist = 0, Pad = 0 };
        }
        return seqCount;
    }

    // Fast exact encoder for bands where every row is filter byte 2 (Up) followed by (line - 1) zero bytes.
    // Uses row-by-row dist=1 (0 extra bits per 258-byte match, ~5.3x smaller than dist=line on wide desktops)
    // without reading filteredBuf or faulting Hash2.
    private static int FillAllZeroUpRowsBlock(int rawBlkLen, int line, WorkerScratch scratch, uint* litFreq, uint* distFreq, byte* lenSymTbl)
    {
        int rows = rawBlkLen / line;
        int stride = line - 1;
        int zRemPerRow = stride - 1;
        int q = zRemPerRow >= 3 ? zRemPerRow / MaxMatch : 0;
        int rem = zRemPerRow >= 3 ? zRemPerRow - q * MaxMatch : zRemPerRow;
        bool hasRemMatch = rem >= 3;
        byte remLs = hasRemMatch ? lenSymTbl[rem - 3] : (byte)0;
        const ushort pad258 = 28; // lenSymTbl[258 - 3] == 28, distSym(0) == 0

        int seqsPerRow = q + (hasRemMatch ? 1 : 0);
        int maxNeeded = seqsPerRow > 0 ? rows * seqsPerRow + 2 : (rawBlkLen / 65535) + 2;
        Seq* seqs = maxNeeded <= scratch.SeqCapacity ? scratch.Seqs : scratch.GrowSeqs(maxNeeded);
        int seqCap = scratch.SeqCapacity;
        int seqCount = 0;

        if (seqsPerRow == 0)
        {
            litFreq[2] += (uint)rows;
            litFreq[0] += (uint)(rows * stride);
            AppendLitAndMatch(scratch, ref seqs, ref seqCap, ref seqCount, rawBlkLen, 0, 0, 0);
            return seqCount;
        }

        litFreq[2] += (uint)rows;
        uint zeroLitsPerRow = 1u + (uint)(hasRemMatch ? 0 : rem);
        litFreq[0] += (uint)rows * zeroLitsPerRow;
        if (q > 0)
        {
            uint totalQ = (uint)rows * (uint)q;
            litFreq[285] += totalQ;
            distFreq[0] += totalQ;
        }
        if (hasRemMatch)
        {
            litFreq[257 + remLs] += (uint)rows;
            distFreq[0] += (uint)rows;
        }

        int pendingLit = 0;
        int trailingZeroLits = hasRemMatch ? 0 : rem;
        for (int r = 0; r < rows; r++)
        {
            pendingLit += 2; // filter byte 2 + first zero byte of row
            for (int k = 0; k < q; k++)
            {
                seqs[seqCount++] = new Seq { LitLen = (ushort)pendingLit, MatchLen = MaxMatch, Dist = 1, Pad = pad258 };
                pendingLit = 0;
            }
            if (hasRemMatch)
            {
                seqs[seqCount++] = new Seq { LitLen = (ushort)pendingLit, MatchLen = (ushort)rem, Dist = 1, Pad = remLs };
                pendingLit = 0;
            }
            else
            {
                pendingLit += trailingZeroLits;
            }
        }

        if (pendingLit > 0)
        {
            seqs[seqCount++] = new Seq { LitLen = (ushort)pendingLit, MatchLen = 0, Dist = 0, Pad = 0 };
        }
        return seqCount;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FindSequences(byte* src, int blkStart, int blkEnd, int baseOff, Bucket2* h2, int* h3,
        WorkerScratch scratch, bool tightMode, uint* litFreq, uint* distFreq,
        byte* lenSymTbl, uint* hA, uint* hB, uint* hC)
    {
        uint gen = scratch.Gen + 1u;
        if (gen >= 64u)
        {
            NativeMemory.Clear(h2, (nuint)Hash2ByteLength);
            gen = 1u;
        }
        scratch.Gen = gen;
        uint genPrefix = gen << 19;
        ulong* h2u = (ulong*)h2;

        int skipShift = tightMode ? 4 : 1;
        int maxStep = tightMode ? 16 : 24;
        int bailWindow = tightMode ? 2048 : 1024;
        int bailThresh = tightMode ? 140 : 96;
        int secondProbeCut = tightMode ? 32 : 8;
        bool usedMultiHist = false;
        Seq* seqs = scratch.Seqs;
        int seqCap = scratch.SeqCapacity;
        int seqCount = 0;
        int matchLimit = blkEnd - 4;
        int p = blkStart;
        int anchor = blkStart;
        int missRun = 0;
        int nextBailCheck = blkStart + bailWindow;
        int goodMatchBytes = 0;
        int consecutiveNoisy = 0;

        while (p <= matchLimit)
        {
            if (p >= nextBailCheck)
            {
                if (goodMatchBytes < bailThresh)
                {
                    if (seqCount > 0 && p <= blkStart + bailWindow + 512 && goodMatchBytes == 0)
                    {
                        seqCount = 0;
                        new Span<uint>(litFreq, 286).Clear();
                        new Span<uint>(distFreq, 30).Clear();
                        usedMultiHist = false;
                        anchor = blkStart;
                    }
                    consecutiveNoisy++;
                    int jump = 2048 << Math.Min(3, consecutiveNoisy - 1); // 2 KB -> 4 KB -> 8 KB -> 16 KB
                    if (jump > blkEnd - p) jump = blkEnd - p;
                    p += jump;
                    missRun = 0;
                    goodMatchBytes = 0;
                    nextBailCheck = p + 1024;
                    continue;
                }
                consecutiveNoisy = 0;
                goodMatchBytes = 0;
                nextBailCheck = p + 4096;
            }

            uint v4 = Unsafe.ReadUnaligned<uint>(src + p);
            byte b0 = (byte)v4;

            // Byte-repeat RLE (1-cycle ror check + inline 4..11B ulong scan; AVX2 for >= 12B runs).
            if (v4 == BitOperations.RotateRight(v4, 8))
            {
                bool cont = p > 0 && src[p - 1] == b0;
                if (cont || (p + 4 < blkEnd && src[p + 4] == b0))
                {
                    if (!cont) p++;
                    int totalRun = ScanByteRun(src + p, b0, blkEnd - p, v4);
                    int q = totalRun / MaxMatch;
                    int rem = totalRun - q * MaxMatch;
                    int emitRem = rem >= 3 ? rem : 0;
                    int matched = q * MaxMatch + emitRem;

                    int litLen = p - anchor;
                    if (litLen > 0) CountLiterals(src + anchor, litLen, litFreq, hA, hB, hC, ref usedMultiHist);

                    int litChunks = litLen > 0 ? (litLen - 1) / 65535 : 0;
                    int needed = seqCount + litChunks + q + (emitRem > 0 ? 1 : 0);
                    if (needed > seqCap)
                    {
                        seqs = scratch.GrowSeqs(needed);
                        seqCap = scratch.SeqCapacity;
                    }
                    while (litLen > 65535)
                    {
                        seqs[seqCount++] = new Seq { LitLen = 65535, MatchLen = 0, Dist = 0, Pad = 0 };
                        litLen -= 65535;
                    }
                    if (q > 0)
                    {
                        const ushort pad258 = 28;
                        seqs[seqCount++] = new Seq { LitLen = (ushort)litLen, MatchLen = MaxMatch, Dist = 1, Pad = pad258 };
                        litLen = 0;
                        for (int k = 1; k < q; k++)
                        {
                            seqs[seqCount++] = new Seq { LitLen = 0, MatchLen = MaxMatch, Dist = 1, Pad = pad258 };
                        }
                        litFreq[285] += (uint)q;
                        distFreq[0] += (uint)q;
                    }
                    if (emitRem > 0)
                    {
                        byte rls = lenSymTbl[emitRem - 3];
                        seqs[seqCount++] = new Seq { LitLen = (ushort)litLen, MatchLen = (ushort)emitRem, Dist = 1, Pad = rls };
                        litFreq[257 + rls]++;
                        distFreq[0]++;
                    }

                    // Leave trailing rem in {1, 2} unconsumed so it joins literals or the next Hash4 match.
                    p += matched;
                    anchor = p;
                    goodMatchBytes += matched;
                    missRun = 0;
                    consecutiveNoisy = 0;
                    continue;
                }
            }

            uint h = Hash4WithSig(v4, out uint sigMask);
            uint curEntry = sigMask | genPrefix | (uint)(p - blkStart);
            int bestLen = 0;
            int bestDist = 0;

            ulong bk = h2u[h];
            h2u[h] = (ulong)curEntry | (bk << 32);
            uint bkA = (uint)bk;
            uint diff1 = unchecked(curEntry - bkA - 1u);
            if (diff1 < (uint)MaxWindow)
            {
                int d1 = (int)diff1 + 1;
                byte* q1 = src + (p - d1);
                if (Unsafe.ReadUnaligned<uint>(q1) == v4)
                {
                    byte* endPtr = src + p + Math.Min(MaxMatch, blkEnd - p);
                    bestLen = 4 + MatchLen(src + p + 4, q1 + 4, endPtr);
                    bestDist = d1;
                }
            }
            if (bestLen < secondProbeCut && (tightMode || missRun < 8))
            {
                uint bkB = (uint)(bk >> 32);
                uint diff2 = unchecked(curEntry - bkB - 1u);
                if (diff2 < (uint)MaxWindow)
                {
                    int d2 = (int)diff2 + 1;
                    byte* q2 = src + (p - d2);
                    if ((bestLen == 0 || (p + bestLen < blkEnd && q2[bestLen] == src[p + bestLen])) &&
                        Unsafe.ReadUnaligned<uint>(q2) == v4)
                    {
                        byte* endPtr = src + p + Math.Min(MaxMatch, blkEnd - p);
                        int l2 = 4 + MatchLen(src + p + 4, q2 + 4, endPtr);
                        if (l2 > bestLen)
                        {
                            bestLen = l2;
                            bestDist = d2;
                        }
                    }
                }
            }

            // Residual-aware 3-byte hash only in tightMode (< 4 MB crops) while inside structured UI/text spans.
            if (h3 != null && consecutiveNoisy == 0 && missRun < 8)
            {
                int curTag = baseOff + p;
                int minTag = Math.Max(baseOff, curTag - MaxWindow);
                uint hk3 = Hash3(v4);
                int c3 = h3[hk3];
                h3[hk3] = curTag;
                if (bestLen == 0 && c3 >= minTag)
                {
                    int d3 = curTag - c3;
                    if (d3 <= 512)
                    {
                        byte b1 = (byte)(v4 >> 8);
                        byte b2 = (byte)(v4 >> 16);
                        bool profitable = d3 <= 32 ||
                            !IsTinyResidualByte(b0, 8) ||
                            !IsTinyResidualByte(b1, 8) ||
                            !IsTinyResidualByte(b2, 8);
                        if (profitable)
                        {
                            byte* q3 = src + (p - d3);
                            if (q3[0] == b0 && q3[1] == b1 && q3[2] == b2)
                            {
                                bestLen = 3;
                                bestDist = d3;
                            }
                        }
                    }
                }
            }

            if (bestLen >= 3)
            {
                while (p > anchor && p > bestDist && bestLen < MaxMatch && src[p - 1] == src[p - bestDist - 1])
                {
                    p--;
                    bestLen++;
                }

                if (bestLen == 4 && bestDist > 8192)
                {
                    byte* mp = src + p;
                    if (IsTinyResidualByte(mp[0], 10) && IsTinyResidualByte(mp[1], 10) &&
                        IsTinyResidualByte(mp[2], 10) && IsTinyResidualByte(mp[3], 10))
                    {
                        int sk = 1 + (missRun >> skipShift);
                        p += sk > maxStep ? maxStep : sk;
                        missRun++;
                        continue;
                    }
                }

                int litLen = p - anchor;
                if (litLen > 0) CountLiterals(src + anchor, litLen, litFreq, hA, hB, hC, ref usedMultiHist);
                byte ls = lenSymTbl[bestLen - 3];
                byte ds = (byte)GetDistSym(bestDist - 1);
                AppendLitAndMatch(scratch, ref seqs, ref seqCap, ref seqCount, litLen, bestLen, bestDist, (ushort)(ls | (ds << 8)));
                litFreq[257 + ls]++;
                distFreq[ds]++;

                if (bestLen >= 5 || (bestLen == 4 && bestDist <= 512))
                {
                    goodMatchBytes += bestLen;
                }

                int nextP = p + bestLen;
                if (tightMode)
                {
                    if (bestLen <= 12 && p + 1 <= matchLimit)
                    {
                        int tp1 = p + 1;
                        uint ih = Hash4WithSig(Unsafe.ReadUnaligned<uint>(src + tp1), out uint isig1);
                        h2u[ih] = (ulong)(isig1 | genPrefix | (uint)(tp1 - blkStart)) | (h2u[ih] << 32);
                    }
                    if (nextP - 2 > p + 1 && nextP - 2 <= matchLimit)
                    {
                        int tp2 = nextP - 2;
                        uint ih2 = Hash4WithSig(Unsafe.ReadUnaligned<uint>(src + tp2), out uint isig2);
                        h2u[ih2] = (ulong)(isig2 | genPrefix | (uint)(tp2 - blkStart)) | (h2u[ih2] << 32);
                    }
                }

                p = nextP;
                anchor = p;
                missRun = 0;
            }
            else
            {
                int step = 1 + (missRun >> skipShift);
                if (step > maxStep) step = maxStep;
                p += step;
                missRun++;
            }
        }

        int tailLit = blkEnd - anchor;
        if (tailLit > 0)
        {
            CountLiterals(src + anchor, tailLit, litFreq, hA, hB, hC, ref usedMultiHist);
            AppendLitAndMatch(scratch, ref seqs, ref seqCap, ref seqCount, tailLit, 0, 0, 0);
        }
        if (usedMultiHist)
        {
            if (Avx2.IsSupported)
            {
                MergeHistogramsAvx2(litFreq, hA, hB, hC);
            }
            else
            {
                for (int i = 0; i < 256; i++) litFreq[i] += hA[i] + hB[i] + hC[i];
            }
        }
        return seqCount;
    }

    private static int EncodePrecodeRle(byte* litLens, int numLit, byte* distLens, int numDist,
        byte* allLens, byte* rleSyms, byte* rleExtra, uint* preFreq)
    {
        int totalSyms = numLit + numDist;
        for (int i = 0; i < numLit; i++) allLens[i] = litLens[i];
        for (int i = 0; i < numDist; i++) allLens[numLit + i] = distLens[i];

        new Span<uint>(preFreq, 19).Clear();
        int rleCount = 0;
        for (int i = 0; i < totalSyms;)
        {
            byte cl = allLens[i];
            int run = 1;
            while (i + run < totalSyms && allLens[i + run] == cl) run++;
            i += run;
            if (cl == 0)
            {
                while (run >= 11) { int n = Math.Min(run, 138); rleSyms[rleCount] = 18; rleExtra[rleCount++] = (byte)(n - 11); preFreq[18]++; run -= n; }
                if (run >= 3) { rleSyms[rleCount] = 17; rleExtra[rleCount++] = (byte)(run - 3); preFreq[17]++; run = 0; }
                while (run-- > 0) { rleSyms[rleCount] = 0; rleExtra[rleCount++] = 0; preFreq[0]++; }
            }
            else
            {
                rleSyms[rleCount] = cl; rleExtra[rleCount++] = 0; preFreq[cl]++; run--;
                while (run >= 3) { int n = Math.Min(run, 6); rleSyms[rleCount] = 16; rleExtra[rleCount++] = (byte)(n - 3); preFreq[16]++; run -= n; }
                while (run-- > 0) { rleSyms[rleCount] = cl; rleExtra[rleCount++] = 0; preFreq[cl]++; }
            }
        }
        return rleCount;
    }

    private static void EmitStoredBlocks(byte* src, int blkStart, int blkEnd, bool lastBlock,
        ref ulong bitBuf, ref int bitCnt, ref byte* op)
    {
        int sp = blkStart;
        while (sp < blkEnd)
        {
            int clen = Math.Min(65535, blkEnd - sp);
            bool isLastChunk = lastBlock && (sp + clen == blkEnd);
            PutBits(ref bitBuf, ref bitCnt, ref op, (uint)(isLastChunk ? 1 : 0), 3);
            FlushToByte(ref bitBuf, ref bitCnt, ref op);
            ushort slen = (ushort)clen;
            Unsafe.WriteUnaligned(op, slen);
            Unsafe.WriteUnaligned(op + 2, (ushort)~slen);
            op += 4;
            Buffer.MemoryCopy(src + sp, op, clen, clen);
            op += clen;
            sp += clen;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EmitDynamicBlock(byte* lp, Seq* seqs, int seqCount, bool lastBlock,
        int numLit, int numDist, int numPre, byte* preLens, ushort* preCodes,
        byte* rleSyms, byte* rleExtra, int rleCount, byte* litLens, uint* litPacked, uint* distPacked,
        ushort* lenBasePtr, ushort* distBasePtr,
        ref ulong bitBuf, ref int bitCnt, ref byte* op)
    {
        PutBits(ref bitBuf, ref bitCnt, ref op, (uint)((lastBlock ? 1 : 0) | (2 << 1)), 3);
        PutBits(ref bitBuf, ref bitCnt, ref op, (uint)(numLit - 257), 5);
        PutBits(ref bitBuf, ref bitCnt, ref op, (uint)(numDist - 1), 5);
        PutBits(ref bitBuf, ref bitCnt, ref op, (uint)(numPre - 4), 4);
        for (int i = 0; i < numPre; i++)
        {
            PutBits(ref bitBuf, ref bitCnt, ref op, preLens[PrecodeOrder[i]], 3);
        }
        for (int i = 0; i < rleCount; i++)
        {
            byte sym = rleSyms[i];
            PutBits(ref bitBuf, ref bitCnt, ref op, preCodes[sym], preLens[sym]);
            if (sym == 16) PutBits(ref bitBuf, ref bitCnt, ref op, rleExtra[i], 2);
            else if (sym == 17) PutBits(ref bitBuf, ref bitCnt, ref op, rleExtra[i], 3);
            else if (sym == 18) PutBits(ref bitBuf, ref bitCnt, ref op, rleExtra[i], 7);
        }

        int maxLitLen = 0;
        for (int i = 0; i < 256; i++)
        {
            if (litLens[i] > maxLitLen) maxLitLen = litLens[i];
        }

        ulong buf = bitBuf;
        int cnt = bitCnt;
        byte* dst = op;

        // Establish cnt <= 7 invariant before sequence loop so every flush inside is branchless (zero cnt > 7 mispredicts).
        Unsafe.WriteUnaligned(dst, buf);
        dst += cnt >> 3;
        buf >>= (cnt & ~7);
        cnt &= 7;

        for (int s = 0; s < seqCount; s++)
        {
            Seq sq = seqs[s];
            int ll = sq.LitLen;
            int li = 0;
            if (maxLitLen <= 14 && ll >= 4)
            {
                // cnt <= 7; 7 + 4*14 = 63 <= 64 bits per unrolled pairwise quad group.
                for (; li <= ll - 4; li += 4)
                {
                    uint w = Unsafe.ReadUnaligned<uint>(lp + li);
                    uint p0 = litPacked[w & 0xFFu];
                    uint p1 = litPacked[(w >> 8) & 0xFFu];
                    uint p2 = litPacked[(w >> 16) & 0xFFu];
                    uint p3 = litPacked[w >> 24];
                    int l0 = (int)(p0 >> 16);
                    int l1 = (int)(p1 >> 16);
                    int l2 = (int)(p2 >> 16);
                    int l3 = (int)(p3 >> 16);
                    uint pair0 = (p0 & 0xFFFFu) | ((p1 & 0xFFFFu) << l0);
                    uint pair1 = (p2 & 0xFFFFu) | ((p3 & 0xFFFFu) << l2);
                    int l01 = l0 + l1;
                    ulong quad = pair0 | ((ulong)pair1 << l01);
                    buf |= quad << cnt;
                    cnt += l01 + l2 + l3;
                    Unsafe.WriteUnaligned(dst, buf);
                    dst += cnt >> 3;
                    buf >>= (cnt & ~7);
                    cnt &= 7;
                }
            }
            else if (ll >= 3)
            {
                // cnt <= 7; 7 + 3*15 = 52 <= 64 bits per unrolled group.
                for (; li <= ll - 3; li += 3)
                {
                    uint p0 = litPacked[lp[li]];
                    uint p1 = litPacked[lp[li + 1]];
                    uint p2 = litPacked[lp[li + 2]];
                    int l0 = (int)(p0 >> 16);
                    int l1 = (int)(p1 >> 16);
                    int l2 = (int)(p2 >> 16);
                    uint pair0 = (p0 & 0xFFFFu) | ((p1 & 0xFFFFu) << l0);
                    int l01 = l0 + l1;
                    buf |= (ulong)pair0 << cnt;
                    buf |= (ulong)(p2 & 0xFFFFu) << (cnt + l01);
                    cnt += l01 + l2;
                    Unsafe.WriteUnaligned(dst, buf);
                    dst += cnt >> 3;
                    buf >>= (cnt & ~7);
                    cnt &= 7;
                }
            }
            int remLit = ll - li;
            if (remLit > 0)
            {
                // cnt <= 7 and remLit is 1..3 -> 7 + 3*15 = 52 <= 64 bits; flush branchlessly to restore cnt <= 7.
                for (; li < ll; li++)
                {
                    uint pk = litPacked[lp[li]];
                    buf |= (ulong)(pk & 0xFFFFu) << cnt;
                    cnt += (int)(pk >> 16);
                }
                Unsafe.WriteUnaligned(dst, buf);
                dst += cnt >> 3;
                buf >>= (cnt & ~7);
                cnt &= 7;
            }
            lp += ll + sq.MatchLen;

            int ml = sq.MatchLen;
            if (ml > 0)
            {
                // cnt <= 7; max match is 15+5+15+13 = 48 bits -> 7+48 = 55 <= 64; flush branchlessly to restore cnt <= 7.
                int ls = sq.Pad & 0xFF;
                int ds = sq.Pad >> 8;
                uint lpk = litPacked[257 + ls];
                uint dpk = distPacked[ds];
                int lBits = (int)((lpk >> 16) & 0xFFu);
                int lenTotal = (int)(lpk >> 24);
                int dBits = (int)((dpk >> 16) & 0xFFu);
                int distTotal = (int)(dpk >> 24);
                uint lenVal = (lpk & 0xFFFFu) | ((uint)(ml - lenBasePtr[ls]) << lBits);
                uint distVal = (dpk & 0xFFFFu) | ((uint)(sq.Dist - distBasePtr[ds]) << dBits);
                ulong matchBits = lenVal | ((ulong)distVal << lenTotal);
                buf |= matchBits << cnt;
                cnt += lenTotal + distTotal;
                Unsafe.WriteUnaligned(dst, buf);
                dst += cnt >> 3;
                buf >>= (cnt & ~7);
                cnt &= 7;
            }
        }

        uint eob = litPacked[256];
        PutBits(ref buf, ref cnt, ref dst, eob & 0xFFFFu, (int)(eob >> 16));
        bitBuf = buf;
        bitCnt = cnt;
        op = dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CountLiterals(byte* p, int len, uint* freq, uint* hA, uint* hB, uint* hC, ref bool usedMultiHist)
    {
        if (len < (usedMultiHist ? 16 : 64))
        {
            for (int i = 0; i < len; i++) freq[p[i]]++;
            return;
        }
        if (!usedMultiHist)
        {
            new Span<uint>(hA, 256).Clear();
            new Span<uint>(hB, 256).Clear();
            new Span<uint>(hC, 256).Clear();
            usedMultiHist = true;
        }
        int k = 0;
        for (; k <= len - 4; k += 4)
        {
            uint v = Unsafe.ReadUnaligned<uint>(p + k);
            freq[v & 0xFFu]++;
            hA[(v >> 8) & 0xFFu]++;
            hB[(v >> 16) & 0xFFu]++;
            hC[v >> 24]++;
        }
        for (; k < len; k++) freq[p[k]]++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutBits(ref ulong buf, ref int cnt, ref byte* op, uint val, int bits)
    {
        if (cnt >= 32)
        {
            Unsafe.WriteUnaligned(op, (uint)buf);
            op += 4;
            buf >>= 32;
            cnt -= 32;
        }
        buf |= (ulong)val << cnt;
        cnt += bits;
        if (cnt >= 32)
        {
            Unsafe.WriteUnaligned(op, (uint)buf);
            op += 4;
            buf >>= 32;
            cnt -= 32;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FlushToByte(ref ulong buf, ref int cnt, ref byte* op)
    {
        while (cnt > 0)
        {
            *op++ = (byte)buf;
            buf >>= 8;
            cnt -= 8;
        }
        cnt = 0;
        buf = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReverseBits(int code, int len, byte* rev8)
        => (uint)(((rev8[code & 0xFF] << 8) | rev8[(code >> 8) & 0xFF]) >> (16 - len));

    private static void BuildCanonicalCodes16(byte* lens, int count, ushort* codes, byte* rev8)
    {
        int* bl = stackalloc int[16];
        int* nc = stackalloc int[16];
        new Span<int>(bl, 16).Clear();
        for (int i = 0; i < count; i++) bl[lens[i]]++;
        bl[0] = 0;
        int code = 0;
        for (int b = 1; b <= 15; b++)
        {
            code = (code + bl[b - 1]) << 1;
            nc[b] = code;
        }
        for (int i = 0; i < count; i++)
        {
            int l = lens[i];
            codes[i] = l != 0 ? (ushort)ReverseBits(nc[l]++, l, rev8) : (ushort)0;
        }
    }

    private static void BuildCanonicalCodesPacked(byte* lens, int count, uint* packed, byte* rev8, byte* extraBits, int extraStart)
    {
        int* bl = stackalloc int[16];
        int* nc = stackalloc int[16];
        new Span<int>(bl, 16).Clear();
        for (int i = 0; i < count; i++) bl[lens[i]]++;
        bl[0] = 0;
        int code = 0;
        for (int b = 1; b <= 15; b++)
        {
            code = (code + bl[b - 1]) << 1;
            nc[b] = code;
        }
        int plainEnd = Math.Min(count, extraStart);
        for (int i = 0; i < plainEnd; i++)
        {
            int l = lens[i];
            packed[i] = l != 0 ? (((uint)l << 16) | ReverseBits(nc[l]++, l, rev8)) : 0u;
        }
        for (int i = plainEnd; i < count; i++)
        {
            int l = lens[i];
            if (l != 0)
            {
                uint total = (uint)(l + extraBits[i - extraStart]);
                packed[i] = (total << 24) | ((uint)l << 16) | ReverseBits(nc[l]++, l, rev8);
            }
            else
            {
                packed[i] = 0u;
            }
        }
    }

    // Radix-sorted van Leeuwen 2-queue linear Huffman tree builder with exact Kraft-inequality length clamping to maxBits (7, 14, or 15).
    [SkipLocalsInit]
    internal static void BuildCodeLengths(uint* freqs, int count, int maxBits, byte* lens)
    {
        new Span<byte>(lens, count).Clear();
        uint* leaves = stackalloc uint[288];
        int n = 0;
        int singleSym = -1;
        uint maxFreq = 0;
        for (int i = 0; i < count; i++)
        {
            uint f = freqs[i];
            if (f > 0)
            {
                singleSym = i;
                if (f > maxFreq) maxFreq = f;
                leaves[n++] = (f << 9) | (uint)i;
            }
        }
        if (n == 0) return;
        if (n == 1)
        {
            lens[singleSym] = 1;
            return;
        }

        // Sort active leaves ascending by frequency (insertion sort for small dist/precode alphabets, 2-pass 9-bit radix for litLen).
        if (n <= 32 || maxFreq >= (1u << 18))
        {
            for (int i = 1; i < n; i++)
            {
                uint key = leaves[i];
                int j = i - 1;
                while (j >= 0 && leaves[j] > key)
                {
                    leaves[j + 1] = leaves[j];
                    j--;
                }
                leaves[j + 1] = key;
            }
        }
        else
        {
            uint* tmp = stackalloc uint[288];
            ushort* cnt = stackalloc ushort[512];
            new Span<ushort>(cnt, 512).Clear();
            for (int i = 0; i < n; i++) cnt[(leaves[i] >> 9) & 511u]++;
            ushort sum = 0;
            for (int b = 0; b < 512; b++) { ushort c = cnt[b]; cnt[b] = sum; sum += c; }
            for (int i = 0; i < n; i++)
            {
                uint v = leaves[i];
                tmp[cnt[(v >> 9) & 511u]++] = v;
            }
            if (maxFreq >= 512u)
            {
                new Span<ushort>(cnt, 512).Clear();
                for (int i = 0; i < n; i++) cnt[(tmp[i] >> 18) & 511u]++;
                sum = 0;
                for (int b = 0; b < 512; b++) { ushort c = cnt[b]; cnt[b] = sum; sum += c; }
                for (int i = 0; i < n; i++)
                {
                    uint v = tmp[i];
                    leaves[cnt[(v >> 18) & 511u]++] = v;
                }
            }
            else
            {
                Buffer.MemoryCopy(tmp, leaves, (long)n * sizeof(uint), (long)n * sizeof(uint));
            }
        }

        int* parent = stackalloc int[576];
        int* order = stackalloc int[576];
        uint* intFreq = stackalloc uint[288];
        int* intNode = stackalloc int[288];
        int li = 0, ii = 0, iCount = 0;
        int nextNode = count;
        int ordLen = 0;
        int merges = n - 1;
        for (int m = 0; m < merges; m++)
        {
            uint fa, fb;
            int na, nb;
            if (li < n && (ii >= iCount || (leaves[li] >> 9) <= intFreq[ii]))
            {
                uint v = leaves[li++];
                fa = v >> 9;
                na = (int)(v & 511u);
            }
            else
            {
                fa = intFreq[ii];
                na = intNode[ii++];
            }

            if (li < n && (ii >= iCount || (leaves[li] >> 9) <= intFreq[ii]))
            {
                uint v = leaves[li++];
                fb = v >> 9;
                nb = (int)(v & 511u);
            }
            else
            {
                fb = intFreq[ii];
                nb = intNode[ii++];
            }

            int pn = nextNode++;
            parent[na] = pn;
            parent[nb] = pn;
            order[ordLen++] = na;
            order[ordLen++] = nb;
            intFreq[iCount] = fa + fb;
            intNode[iCount] = pn;
            iCount++;
        }

        int root = intNode[iCount - 1];
        int* depth = stackalloc int[576];
        depth[root] = 0;
        int* blCount = stackalloc int[32];
        new Span<int>(blCount, 32).Clear();
        int overflow = 0;
        for (int i = ordLen - 1; i >= 0; i--)
        {
            int node = order[i];
            int d = depth[parent[node]] + 1;
            depth[node] = d;
            if (node < count)
            {
                if (d > maxBits)
                {
                    d = maxBits;
                    overflow++;
                }
                blCount[d]++;
            }
        }

        if (overflow > 0)
        {
            int maxUnit = 1 << maxBits;
            int kraft = 0;
            for (int b = 1; b <= maxBits; b++) kraft += blCount[b] << (maxBits - b);
            while (kraft > maxUnit)
            {
                int b = maxBits - 1;
                while (blCount[b] == 0) b--;
                blCount[b]--;
                blCount[b + 1]++;
                kraft -= 1 << (maxBits - b - 1);
            }
            while (kraft < maxUnit)
            {
                for (int b = 2; b <= maxBits; b++)
                {
                    int add = 1 << (maxBits - b);
                    if (blCount[b] > 0 && kraft + add <= maxUnit)
                    {
                        blCount[b]--;
                        blCount[b - 1]++;
                        kraft += add;
                        break;
                    }
                }
            }
            // Leaves are already sorted in ascending frequency order: assign longest lengths to lowest frequencies.
            int curBit = maxBits;
            for (int i = 0; i < n; i++)
            {
                while (blCount[curBit] == 0) curBit--;
                lens[leaves[i] & 511u] = (byte)curBit;
                blCount[curBit]--;
            }
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                int sym = (int)(leaves[i] & 511u);
                lens[sym] = (byte)depth[sym];
            }
        }
    }
}
