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
// "Adaptive" is the "all filters" choice of libpng: Up is evaluated directly into the output row first;
// rows with average residual > upFastLimit (0.25/byte for stride < 6144, 1.5/byte for wider rows) score all remaining PNG filters (None, Sub, Average, Paeth) in a
// single fused AVX2 pass over the scanline with exact tie-breaking. At fast compression levels (zlib level 1-2,
// matching ShareX's default ImagePNGCompressionLevel = 1 mapped via ToFastPngLevel), each band compresses with
// the first-party FastDeflateEncoder (2-way L2-resident hashing, AVX2 RLE, residual-aware short matching,
// adaptive noisy-span bypass, and canonical dynamic Huffman BTYPE=10) so local saves achieve both sub-10 ms
// latency and smaller-or-equal lossless file sizes compared to zlib-ng level 2. Levels 0 and 3-9 use zlib-ng.
internal enum FastPngFilter { None = 0, Sub = 1, Up = 2, Average = 3, Paeth = 4, Adaptive = 5 }

public static unsafe class FastPngWriter
{
    internal const int MaxSide = 1_000_000;
    internal static bool HasSourceExtent(int width, int height, int rowBytes, long byteCount) =>
        width > 0 && height > 0 && rowBytes >= checked((long)width * 4) &&
        byteCount >= checked((long)(height - 1) * rowBytes + (long)width * 4);

    public static bool CanUseDirectRingSize(int width, int height) =>
        width > 0 && height > 0 && width <= 16384 && height <= MaxSide &&
        (long)height * ((long)width * 3L + 1L) >= SmallImageBytes;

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
    private static WorkerContextPool workerContexts = new();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetProcessHeap();

    [DllImport("kernel32.dll")]
    private static extern nuint HeapCompact(IntPtr hHeap, uint dwFlags);

    /// <summary>Immediately frees idle native buffers; any save still running frees its buffers as soon as it finishes.</summary>
    public static void ReleaseBuffers()
    {
        WorkerContextPool previousContexts = Interlocked.Exchange(ref workerContexts, new WorkerContextPool());
        previousContexts.RetireAndFreeIdle();
        NativeBufferPool previous = Interlocked.Exchange(ref pool, new NativeBufferPool());
        previous.RetireAndFreeIdle();
        FastDeflateEncoder.ReleaseBuffers();
        if (OperatingSystem.IsWindows())
        {
            WindowsClipboard.ReleaseCachedHandles();
            try
            {
                IntPtr heap = GetProcessHeap();
                if (heap != IntPtr.Zero) HeapCompact(heap, 0);
            }
            catch
            {
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(IntPtr hProcess, out nuint lpProcessAffinityMask, out nuint lpSystemAffinityMask);

    /// <summary>
    /// Returns the live count of logical CPUs permitted by the current process affinity mask (e.g. 16 when
    /// pinned to E-cores after startup by Process Lasso, where <see cref="Environment.ProcessorCount"/> stays 32).
    /// </summary>
    internal static int GetEffectiveProcessorCount()
    {
        int envCount = Environment.ProcessorCount;
        if (OperatingSystem.IsWindows() && GetProcessAffinityMask((IntPtr)(-1), out nuint procMask, out _))
        {
            int maskCount = BitOperations.PopCount(procMask);
            if (maskCount > 0 && maskCount < envCount)
            {
                return maskCount;
            }
        }
        return Math.Max(1, envCount);
    }

    internal sealed class WorkerContextPool
    {
        private readonly object _sync = new();
        private readonly Stack<WorkerBandContext> _idle = new(16);
        private readonly int _maxIdle = Math.Clamp(GetEffectiveProcessorCount(), 2, 32);
        private bool _retired;

        public int IdleCount
        {
            get
            {
                lock (_sync)
                {
                    return _retired ? 0 : _idle.Count;
                }
            }
        }

        public WorkerBandContext Rent(NativeBufferPool fallbackPool)
        {
            lock (_sync)
            {
                if (!_retired && _idle.Count > 0)
                {
                    return _idle.Pop();
                }
            }
            return new WorkerBandContext(fallbackPool);
        }

        public void Return(WorkerBandContext ctx)
        {
            if (ctx == null) return;
            ctx.TrimOversized();
            lock (_sync)
            {
                if (!_retired && _idle.Count < _maxIdle)
                {
                    _idle.Push(ctx);
                    return;
                }
            }
            ctx.Dispose();
        }

        public void RetireAndFreeIdle()
        {
            List<WorkerBandContext> toFree = null;
            lock (_sync)
            {
                _retired = true;
                if (_idle.Count > 0)
                {
                    toFree = new List<WorkerBandContext>(_idle.Count);
                    while (_idle.Count > 0) toFree.Add(_idle.Pop());
                }
            }
            if (toFree != null)
            {
                for (int i = 0; i < toFree.Count; i++) toFree[i].Dispose();
            }
        }
    }

    /// <summary>
    /// Enables DXGI strip readback workers to opportunistically encode completed PNG bands (and fused 24-bpp CF_DIB rows)
    /// straight out of L2/L3 cache while waiting on PCIe DMA for subsequent GPU staging strips.
    /// Workers only run inside DXGI's readback window, so once capture returns ownership is strictly single-threaded
    /// for layout checks, cursor compositing (<see cref="InvalidateRows"/>), and direct file streaming.
    /// </summary>
    public sealed class ProgressiveSession : IDisposable
    {
        private readonly FastPngFilter _filter;
        private readonly int _level;
        private readonly bool _alphaChannel;
        private readonly bool _allocDibHGlobal;
        private readonly bool _allowContinueAfterReadback;
        private readonly byte _zlibFlags;
        private readonly int _bpp;

        internal readonly object Gate = new();
        internal int ActiveWorkers;
        internal int NextScanBand = -1;
        internal int WaitingForBand;
        internal int GateWaiters;
        internal int Cancelled;
        internal Exception Failure;

        private NativeBufferPool _buffers;
        private WorkerContextPool _ctxPool;
        private object _pixelOwner;
        private byte* _pixels;
        private int _rowBytes;
        private int _width;
        private int _height;
        private bool _blueFirst;
        private int _bandCount;
        private Band[] _results;
        private int[] _bandClaimed;
        private int[] _bandReady;
        private long[] _bandRemainingPixels;
        private int[] _readyQueue;
        private int _readyWrite = -1;
        private int _readyRead;
        private int _readbackComplete;

        private IntPtr _liveDibHandle;
        private byte* _liveDibPixelsBase;
        private bool _liveDibLocked;
        private int _dibStride;
        private int _dibTotalBytes;
        private int _dibCacheEpoch;
        private const int StateActive = 0;
        private const int StateAdopted = 1;
        private const int StateDisposed = 2;
        private volatile bool _bound;
        private int _state;

        internal ProgressiveSession(FastPngFilter filter, int level, bool alphaChannel, bool allocDibHGlobal, bool allowContinueAfterReadback = false)
        {
            _filter = filter;
            _level = level;
            _alphaChannel = alphaChannel;
            _allocDibHGlobal = allocDibHGlobal;
            _allowContinueAfterReadback = allowContinueAfterReadback;
            _bpp = alphaChannel ? 4 : 3;
            _zlibFlags = level < 2 ? (byte)0x01 : level < 6 ? (byte)0x5E : level == 6 ? (byte)0x9C : (byte)0xDA;
        }

        public bool IsBound => _bound && Volatile.Read(ref _state) == StateActive;
        public bool AllowContinueAfterReadback => _allowContinueAfterReadback;

        public bool HasReadyWork
        {
            get
            {
                if (!_bound || Volatile.Read(ref Cancelled) != 0) return false;
                if (Volatile.Read(ref _readbackComplete) != 0)
                {
                    return Volatile.Read(ref NextScanBand) < _bandCount - 1;
                }
                int cur = Volatile.Read(ref _readyRead);
                return cur < _bandCount && cur <= Volatile.Read(ref _readyWrite) && Volatile.Read(ref _readyQueue[cur]) >= 0;
            }
        }

        public void BindBitmap(IntPtr pixelsPtr, int rowBytes, long byteCount, int width, int height, bool blueFirst = true, object pixelOwner = null)
        {
            if (_bound || Volatile.Read(ref _state) != StateActive) return;
            if (!CanUseFastDeflate(_level) || width is <= 0 or > MaxSide || height is <= 0 or > MaxSide) return;
            byte* pixels = (byte*)pixelsPtr;
            if (pixels == null || !HasSourceExtent(width, height, rowBytes, byteCount)) return;

            int stride = checked(width * _bpp);
            long rawSize = checked((long)(stride + 1) * height);
            int bandCount = ComputeBandCount(rawSize, stride, height, _level, requestedBands: 0);
            if (bandCount <= 1) return;

            _buffers = Volatile.Read(ref pool);
            _ctxPool = Volatile.Read(ref workerContexts);
            _pixelOwner = pixelOwner;
            _pixels = pixels;
            _rowBytes = rowBytes;
            _width = width;
            _height = height;
            _blueFirst = blueFirst;
            _bandCount = bandCount;
            _results = new Band[bandCount];
            _bandClaimed = new int[bandCount];
            _bandReady = new int[bandCount];
            _bandRemainingPixels = new long[bandCount];
            _readyQueue = new int[bandCount];
            Array.Fill(_readyQueue, -1);

            for (int b = 0; b < bandCount; b++)
            {
                int first = checked((int)((long)height * b / bandCount));
                int end = checked((int)((long)height * (b + 1) / bandCount));
                int depFirst = b == 0 ? 0 : first - 1;
                _bandRemainingPixels[b] = (long)(end - depFirst) * width;
            }

            if (_allocDibHGlobal && OperatingSystem.IsWindows())
            {
                TryAllocAndLockDibHeader(width, height, out _liveDibHandle, out _liveDibPixelsBase, out _liveDibLocked, out _dibStride, out _dibTotalBytes);
                if (_liveDibHandle != IntPtr.Zero)
                {
                    _dibCacheEpoch = WindowsClipboard.ResolveCapturedEpochForHandle(_liveDibHandle);
                }
            }

            _bound = true;
        }

        public bool OnRectCompleted(int y0, int y1, int rectWidth)
        {
            if (!_bound || rectWidth <= 0 || y1 <= y0 || Volatile.Read(ref Cancelled) != 0) return false;
            int h = _height;
            int bc = _bandCount;
            if (y0 < 0) y0 = 0;
            if (y1 > h) y1 = h;
            if (y1 <= y0) return false;

            int bStart = Math.Max(0, (int)((long)y0 * bc / h) - 1);
            int bEnd = Math.Min(bc - 1, (int)((long)y1 * bc / h) + 1);
            bool newlyReady = false;

            for (int b = bStart; b <= bEnd; b++)
            {
                int first = (int)((long)h * b / bc);
                int end = (int)((long)h * (b + 1) / bc);
                int depFirst = b == 0 ? 0 : first - 1;
                int ovTop = y0 > depFirst ? y0 : depFirst;
                int ovBot = y1 < end ? y1 : end;
                if (ovBot <= ovTop) continue;

                long rem = Interlocked.Add(ref _bandRemainingPixels[b], -(long)(ovBot - ovTop) * rectWidth);
                if (rem == 0)
                {
                    int slot = Interlocked.Increment(ref _readyWrite);
                    if ((uint)slot < (uint)bc)
                    {
                        Volatile.Write(ref _readyQueue[slot], b);
                        newlyReady = true;
                    }
                }
            }
            if (newlyReady && Volatile.Read(ref ActiveWorkers) > 0)
            {
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref GateWaiters) > 0)
                {
                    lock (Gate) Monitor.PulseAll(Gate);
                }
            }
            return newlyReady;
        }

        public void MarkReadbackComplete()
        {
            if (!_bound) return;
            Interlocked.Exchange(ref _readbackComplete, 1);
            lock (Gate) Monitor.PulseAll(Gate);
        }

        /// <summary>Registers a worker thread (must be paired with <see cref="ExitWorker"/>).</summary>
        public bool TryEnterWorker()
        {
            if (!_bound) return false;
            Interlocked.Increment(ref ActiveWorkers);
            if (Volatile.Read(ref Cancelled) != 0 || Volatile.Read(ref _state) == StateDisposed)
            {
                ExitWorker();
                return false;
            }
            return true;
        }

        public void ExitWorker()
        {
            if (Interlocked.Decrement(ref ActiveWorkers) == 0)
            {
                lock (Gate) Monitor.PulseAll(Gate);
            }
        }

        private bool EncodeClaimedBand(int b, ref object workerState)
        {
            WorkerBandContext ctx = workerState as WorkerBandContext;
            if (ctx == null)
            {
                ctx = _ctxPool.Rent(_buffers);
                workerState = ctx;
            }

            try
            {
                int first = (int)((long)_height * b / _bandCount);
                int end = (int)((long)_height * (b + 1) / _bandCount);
                _results[b] = EncodeBand(_buffers, ctx, _pixels, _rowBytes, _width, _height, _bpp, first, end,
                    _blueFirst, _filter, _level, ZLibCompressionStrategy.Default,
                    first: b == 0, last: b == _bandCount - 1, _zlibFlags, _liveDibPixelsBase, _dibStride);
                Interlocked.Exchange(ref _bandReady[b], 1);
                if (b <= Volatile.Read(ref WaitingForBand) && Volatile.Read(ref GateWaiters) > 0)
                {
                    lock (Gate) Monitor.PulseAll(Gate);
                }
                return true;
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref Failure, ex, null);
                Interlocked.Exchange(ref Cancelled, 1);
                Interlocked.Exchange(ref NextScanBand, _bandCount);
                _results[b] = default;
                Interlocked.Exchange(ref _bandReady[b], 0);
                lock (Gate) Monitor.PulseAll(Gate);
                return false;
            }
        }

        public bool TryEncodeOneReadyBand(ref object workerState)
        {
            if (!_bound || Volatile.Read(ref Cancelled) != 0) return false;
            int bc = _bandCount;
            while (true)
            {
                int cur = Volatile.Read(ref _readyRead);
                if (cur >= bc || cur > Volatile.Read(ref _readyWrite)) return false;
                int b = Volatile.Read(ref _readyQueue[cur]);
                if (b < 0) return false;
                if (Interlocked.CompareExchange(ref _readyRead, cur + 1, cur) != cur) continue;
                if (Interlocked.CompareExchange(ref _bandClaimed[b], 1, 0) != 0) continue;
                return EncodeClaimedBand(b, ref workerState);
            }
        }

        /// <summary>
        /// Continuously drains all remaining bands after DXGI copy slices finish on the same hot worker thread,
        /// eliminating the sleep/wake ThreadPool barrier between screen readback and PNG file streaming.
        /// Caller must have called <see cref="TryEnterWorker"/> beforehand and call <see cref="ExitWorker"/> in finally.
        /// </summary>
        public void DrainRemainingBandsAfterReadback(ref object workerState)
        {
            if (!_bound) return;
            int bc = _bandCount;
            while (Volatile.Read(ref Cancelled) == 0)
            {
                if (Volatile.Read(ref _readbackComplete) != 0)
                {
                    int b = Interlocked.Increment(ref NextScanBand);
                    if (b >= bc) return;
                    if (Interlocked.CompareExchange(ref _bandClaimed[b], 1, 0) != 0) continue;
                    EncodeClaimedBand(b, ref workerState);
                }
                else if (!TryEncodeOneReadyBand(ref workerState))
                {
                    // Last 1-2 GPU copy slices still finishing (~0.05 ms); spin briefly then wait for readback completion.
                    bool gotWork = false;
                    for (int spin = 0; spin < 32; spin++)
                    {
                        if (Volatile.Read(ref Cancelled) != 0 || Volatile.Read(ref _state) == StateDisposed) return;
                        if (Volatile.Read(ref _readbackComplete) != 0 || HasReadyWork)
                        {
                            gotWork = true;
                            break;
                        }
                        Thread.SpinWait(16);
                    }
                    if (!gotWork)
                    {
                        lock (Gate)
                        {
                            Interlocked.Increment(ref GateWaiters);
                            try
                            {
                                if (Volatile.Read(ref Cancelled) == 0 &&
                                    Volatile.Read(ref _readbackComplete) == 0 &&
                                    !HasReadyWork)
                                {
                                    Monitor.Wait(Gate, 2);
                                }
                            }
                            finally
                            {
                                Interlocked.Decrement(ref GateWaiters);
                            }
                        }
                    }
                }
            }
        }

        public void ReturnWorkerState(object workerState)
        {
            if (workerState is WorkerBandContext ctx)
            {
                WorkerContextPool cp = _ctxPool;
                if (cp != null) cp.Return(ctx);
                else ctx.Dispose();
            }
        }

        public void WaitAllWorkersExited()
        {
            if (Volatile.Read(ref ActiveWorkers) == 0) return;
            lock (Gate)
            {
                while (Volatile.Read(ref ActiveWorkers) != 0)
                {
                    Monitor.Wait(Gate);
                }
            }
        }

        public void CancelAndWait()
        {
            Interlocked.Exchange(ref Cancelled, 1);
            Interlocked.Exchange(ref NextScanBand, _bandCount);
            lock (Gate) Monitor.PulseAll(Gate);
            WaitAllWorkersExited();
            _pixelOwner = null;
        }

        internal void ClearAfterWorkersExited()
        {
            _pixelOwner = null;
            _results = null;
            _liveDibHandle = IntPtr.Zero;
            _liveDibPixelsBase = null;
            _liveDibLocked = false;
        }

        /// <summary>
        /// Invalidates any pre-encoded bands whose pixels or previous-row filter dependency overlap [top, bottom).
        /// Caller must invoke only after all readback/encode workers have exited (e.g., after cursor compositing).
        /// </summary>
        public void InvalidateRows(int top, int bottom)
        {
            if (!_bound || Volatile.Read(ref _state) != StateActive || bottom <= top) return;
            WaitAllWorkersExited();
            int h = _height;
            int bc = _bandCount;
            if (top < 0) top = 0;
            if (bottom > h) bottom = h;
            if (bottom <= top) return;

            int bStart = Math.Max(0, (int)((long)top * bc / h) - 1);
            int bEnd = Math.Min(bc - 1, (int)((long)bottom * bc / h) + 1);
            int minInvalidated = int.MaxValue;
            for (int b = bStart; b <= bEnd; b++)
            {
                int first = (int)((long)h * b / bc);
                int end = (int)((long)h * (b + 1) / bc);
                int depFirst = b == 0 ? 0 : first - 1;
                if (bottom <= depFirst || top >= end) continue;

                if (_results[b].Data != null)
                {
                    _buffers.Return(_results[b].Data, _results[b].DataCapacity);
                    _results[b] = default;
                }
                _bandClaimed[b] = 0;
                _bandReady[b] = 0;
                if (b < minInvalidated) minInvalidated = b;
            }
            if (minInvalidated < int.MaxValue)
            {
                int target = minInvalidated - 1;
                while (true)
                {
                    int cur = Volatile.Read(ref NextScanBand);
                    if (cur <= target) break;
                    if (Interlocked.CompareExchange(ref NextScanBand, target, cur) == cur) break;
                }
            }
        }

        internal bool TryAdopt(byte* pixels, int rowBytes, int width, int height, bool blueFirst,
            FastPngFilter filter, int level, bool alphaChannel, bool allocDibHGlobal, int bandCount,
            out NativeBufferPool buffers, out WorkerContextPool ctxPool, out Band[] results, out int[] bandClaimed, out int[] bandReady,
            out IntPtr liveDibHandle, out byte* liveDibPixelsBase, out bool liveDibLocked, out int dibStride, out int dibTotalBytes)
        {
            buffers = null; ctxPool = null; results = null; bandClaimed = null; bandReady = null;
            liveDibHandle = IntPtr.Zero; liveDibPixelsBase = null; liveDibLocked = false; dibStride = 0; dibTotalBytes = 0;

            if (!_bound || Volatile.Read(ref _state) != StateActive || Volatile.Read(ref Failure) != null || Volatile.Read(ref Cancelled) != 0)
            {
                return false;
            }
            if (_pixels != pixels || _rowBytes != rowBytes || _width != width || _height != height ||
                _blueFirst != blueFirst || _filter != filter || _level != level || _alphaChannel != alphaChannel ||
                _allocDibHGlobal != allocDibHGlobal || _bandCount != bandCount)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _state, StateAdopted, StateActive) != StateActive)
            {
                return false;
            }

            // Re-check Failure/Cancelled after claiming exclusive ownership (StateAdopted). On abort, transition to
            // StateDisposed and release resources here so a concurrent Dispose() that saw StateAdopted cannot leak them.
            if (Volatile.Read(ref Failure) != null || Volatile.Read(ref Cancelled) != 0)
            {
                Interlocked.Exchange(ref _state, StateDisposed);
                ReleaseOwnedResources();
                return false;
            }

            // Keep _results and _liveDibPixelsBase immutable until ClearAfterWorkersExited() runs after ActiveWorkers == 0,
            // because already-running continuous readback workers still write into _results[b] and _liveDibPixelsBase.
            buffers = _buffers;
            ctxPool = _ctxPool;
            results = _results;
            bandClaimed = _bandClaimed;
            bandReady = _bandReady;
            liveDibHandle = _liveDibHandle;
            liveDibPixelsBase = _liveDibPixelsBase;
            liveDibLocked = _liveDibLocked;
            dibStride = _dibStride;
            dibTotalBytes = _dibTotalBytes;
            return true;
        }

        private void ReleaseOwnedResources()
        {
            CancelAndWait();
            if (_liveDibLocked && _liveDibHandle != IntPtr.Zero)
            {
                WindowsClipboard.UnlockHGlobal(_liveDibHandle);
                _liveDibLocked = false;
            }
            if (_liveDibHandle != IntPtr.Zero)
            {
                WindowsClipboard.ReturnUnusedOrFreeDibHGlobal(_liveDibHandle, _dibTotalBytes, _dibCacheEpoch);
                _liveDibHandle = IntPtr.Zero;
            }
            _liveDibPixelsBase = null;
            if (_results != null && _buffers != null)
            {
                _buffers.ReturnBatch(_results);
                _results = null;
            }
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _state, StateDisposed, StateActive) != StateActive) return;
            ReleaseOwnedResources();
        }
    }

    public readonly struct PixelRect(int x, int y, int width, int height)
    {
        public readonly int X = x;
        public readonly int Y = y;
        public readonly int Width = width;
        public readonly int Height = height;
    }

    /// <summary>
    /// Zero-intermediate-bitmap progressive PNG + fused 24-bpp CF_DIB encoder fed directly from a small
    /// rotating DXGI staging ring (e.g. 3 x 171 rows = 10.5 MB instead of 37.8 MB strips + 51.65 MB SKBitmap).
    /// Applies full lossless 5-filter Adaptive PNG compression with exact uncovered-region zero-tail math
    /// and inline premultiplied cursor compositing.
    /// </summary>
    public sealed class DirectRingSession : IDisposable
    {
        private const int StateActive = 0;
        private const int StateDisposed = 1;
        private const int EarlyDibNone = 0;
        private const int EarlyDibQueued = 1;
        private const int EarlyDibAllocating = 2;
        private const int EarlyDibReady = 3;
        private const int EarlyDibConsumed = 4;
        private const int EarlyDibAbandoned = 5;

        private static int s_earlyDibRefused;

        private sealed class ColdPrimeBatch(DirectRingSession session, bool coldPool, bool coldDib)
        {
            public readonly DirectRingSession Session = session;
            public readonly object Gate = new();
            public readonly bool ColdPool = coldPool;
            public readonly bool ColdDib = coldDib;
            public int Arrived;
            public int Target;
            public bool Released;
            public int SlabsRemaining;
            public int Stop;
            public NativeBufferPool Buffers;
            public WorkerContextPool CtxPool;
        }

        private sealed class DibFaultBatch(DirectRingSession session, byte* pixels, int pixelBytes, int g0StartPage,
            int pageCount, int workerCount, bool isEarly, ColdPrimeBatch primeBatch)
        {
            public readonly DirectRingSession Session = session;
            public readonly byte* Pixels = pixels;
            public readonly int PixelBytes = pixelBytes;
            public readonly int G0StartPage = g0StartPage;
            public readonly int PageCount = pageCount;
            public readonly int WorkerCount = workerCount;
            public readonly bool IsEarly = isEarly;
            public readonly ColdPrimeBatch PrimeBatch = primeBatch;
            public int NextWorker = -1;
            public int Remaining = 1;
            public int CancelledOrFailed;
        }

        private readonly FastPngFilter _filter;
        private readonly int _level;
        private readonly bool _allocDibHGlobal;
        private readonly byte _zlibFlags;

        private NativeBufferPool _buffers;
        private WorkerContextPool _ctxPool;
        private CompactArena _compactArena;
        private Band[] _results;
        private int _width;
        private int _height;
        private int _bandCount;
        private int[] _bandRowStarts;
        private int _groupSizeBands;
        private int _slotHeight;
        private int _effectiveProcessorCount;
        private int _coldPoolPrimed;
        private int _primeStarted;
        private ColdPrimeBatch _primeBatch;

        private readonly object _earlyGate = new();
        private int _earlyDibState;
        private IntPtr _earlyDibHandle;
        private byte* _earlyDibPixelsBase;
        private bool _earlyDibLocked;
        private bool _earlyDibZeroed;
        private bool _earlyDibPreFaulted;
        private int _earlyDibStride;
        private int _earlyDibTotalBytes;
        private int _earlyDibEpoch;
        private int _earlyDibWidth;
        private int _earlyDibHeight;
        private int _earlyStageARows;
        private bool _earlyDibAllocated;
        private int _earlyDibCancel;
        private int _dibFaultCompleted;

        private IntPtr _liveDibHandle;
        private byte* _liveDibPixelsBase;
        private bool _liveDibLocked;
        private bool _dibIsKnownZeroed;
        private bool _dibNeedsPreFault;
        private int _dibStride;
        private int _dibPadBytes;
        private int _dibTotalBytes;
        private int _dibCacheEpoch;
        private readonly object _dibFaultGate = new();
        private int _dibGroup0BandEnd;
        private int _dibGroup0FaultPending;
        private int _dibFaultPending;

        private byte* _cursorPixels;
        private int _cursorRowBytes;
        private int _cursorDrawX;
        private int _cursorDrawY;
        private int _cx0;
        private int _cx1;
        private int _cy0;
        private int _cy1;
        private bool _hasCursor;
        private object _cursorOwner;

        private Exception _failure;
        private int _cancelled;
        private volatile bool _begun;
        private volatile bool _completed;
        private int _state;

        // Optional overlapped background disk streamer: opens file and writes bands 0..bc-1 to NTFS while the
        // 3-slot DXGI staging ring encodes concurrently, waiting for MarkCompleted() (after FrozenLayoutMatchesLocked)
        // before committing CloseHandle (or deleting partial file on Cancel/error for strict SF-A compliance).
        private string _streamFilePath;
        private int[] _bandReady;
        private readonly object _streamGate = new();
        private int _streamWaitingBand = -1;
        private int _streamWaiters;
        private int _streamStop; // 0 = running, 1 = abort & delete, 2 = commit
        private int _streamThreadActive;
        private bool _streamFileCompleted;
        private bool _streamFileConsumed;
        private Exception _streamFailure;
        private long _streamTotalBytes;
        private double _streamWriteMs;
        private double _streamCloseMs;
        // Exact-sized CF_PNG HGLOBAL built directly inside StreamWriterLoop on save+clipboard captures,
        // eliminating a second 4+ MB PNG assembly pass and its 8-thread contention on E-cores.
        private IntPtr _streamClipPngHandle;

        public void ConfigureStreamingFilePath(string filePath)
        {
            if (_begun || Volatile.Read(ref _state) != StateActive) return;
            _streamFilePath = string.IsNullOrEmpty(filePath) ? null : filePath;
        }

        private void SignalAndWaitStreamThread(int stopCode)
        {
            if (Volatile.Read(ref _streamThreadActive) == 0 && _bandReady == null) return;
            lock (_streamGate)
            {
                if (stopCode == 1 || _streamStop == 0)
                {
                    Volatile.Write(ref _streamStop, stopCode);
                }
                Monitor.PulseAll(_streamGate);
                while (Volatile.Read(ref _streamThreadActive) != 0)
                {
                    Monitor.Wait(_streamGate);
                }
            }
        }

        private void StreamWriterLoop()
        {
            string filePath = _streamFilePath;
            int bc = _bandCount;
            Band[] results = _results;
            int[] bandReady = _bandReady;
            int width = _width;
            int height = _height;
            NativeBufferPool buffers = _buffers;

            SafeFileHandle fileHandle = null;
            bool fileCreated = false;
            bool fileCompleted = false;
            byte* ioBuf = null;
            int ioCap = 0;
            int ioPos = 0;
            IntPtr clipPngH = IntPtr.Zero;
            byte* clipPngBase = null;
            bool clipPngLocked = false;
            int clipPngCap = 0;
            int clipPngPos = 0;
            int clipFlushedPos = 0;
            long diskOffset = 0;
            long tsStart = System.Diagnostics.Stopwatch.GetTimestamp();
            ThreadPriority origPriority = Thread.CurrentThread.Priority;
            bool bumpedPriority = false;
            const int IoStageTarget = 524288;

            void FlushIoStage()
            {
                if (clipPngH != IntPtr.Zero)
                {
                    int pending = clipPngPos - clipFlushedPos;
                    if (pending > 0)
                    {
                        RandomAccess.Write(fileHandle, new ReadOnlySpan<byte>(clipPngBase + clipFlushedPos, pending), diskOffset);
                        diskOffset += pending;
                        clipFlushedPos = clipPngPos;
                    }
                }
                else if (ioPos > 0)
                {
                    RandomAccess.Write(fileHandle, new ReadOnlySpan<byte>(ioBuf, ioPos), diskOffset);
                    diskOffset += ioPos;
                    ioPos = 0;
                }
            }

            void WriteToDiskStage(ReadOnlySpan<byte> span)
            {
                if (span.IsEmpty) return;
                if (clipPngH != IntPtr.Zero)
                {
                    if (span.Length > clipPngCap - clipPngPos)
                    {
                        FlushIoStage();
                        long needed = (long)clipPngPos + span.Length;
                        long newCapLong = Math.Max(needed + IoStageTarget, (long)clipPngCap * 2L);
                        bool grew = false;
                        if (newCapLong <= int.MaxValue)
                        {
                            if (clipPngLocked)
                            {
                                WindowsClipboard.UnlockHGlobal(clipPngH);
                                clipPngLocked = false;
                                clipPngBase = null;
                            }
                            if (WindowsClipboard.TryReAllocLockedHGlobal(ref clipPngH, (int)newCapLong, out clipPngBase))
                            {
                                clipPngLocked = true;
                                clipPngCap = (int)newCapLong;
                                grew = true;
                            }
                        }
                        if (!grew)
                        {
                            if (clipPngLocked)
                            {
                                WindowsClipboard.UnlockHGlobal(clipPngH);
                                clipPngLocked = false;
                            }
                            WindowsClipboard.FreeHGlobal(clipPngH);
                            clipPngH = IntPtr.Zero;
                            clipPngBase = null;
                            clipPngCap = 0;
                            ioBuf = buffers.Rent(IoStageTarget, out ioCap);
                        }
                    }

                    if (clipPngH != IntPtr.Zero)
                    {
                        span.CopyTo(new Span<byte>(clipPngBase + clipPngPos, span.Length));
                        clipPngPos += span.Length;
                        if (clipPngPos - clipFlushedPos >= IoStageTarget)
                        {
                            FlushIoStage();
                        }
                        return;
                    }
                }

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
                if (origPriority < ThreadPriority.AboveNormal)
                {
                    try
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
                        bumpedPriority = true;
                    }
                    catch { }
                }

                fileHandle = OpenDirectFileHandle(filePath, 0L);
                fileCreated = true;

                if (_allocDibHGlobal && OperatingSystem.IsWindows())
                {
                    int initCap = (int)Math.Clamp((long)width * height / 2L, 1024L * 1024L, 8L * 1024L * 1024L);
                    clipPngH = WindowsClipboard.TryAllocLockedHGlobal(initCap, out clipPngBase);
                    if (clipPngH != IntPtr.Zero)
                    {
                        clipPngLocked = true;
                        clipPngCap = initCap;
                    }
                }
                if (clipPngH == IntPtr.Zero)
                {
                    ioBuf = buffers.Rent(IoStageTarget, out ioCap);
                }

                WriteToDiskStage(Signature);
                Span<byte> ihdrChunk = stackalloc byte[25];
                BinaryPrimitives.WriteInt32BigEndian(ihdrChunk.Slice(0, 4), 13);
                "IHDR"u8.CopyTo(ihdrChunk.Slice(4, 4));
                WriteIhdrPayload(ihdrChunk.Slice(8, 13), width, height, alphaChannel: false);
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

                for (int i = 0; i < bc; i++)
                {
                    if (Volatile.Read(ref bandReady[i]) == 0)
                    {
                        lock (_streamGate)
                        {
                            Volatile.Write(ref _streamWaitingBand, i);
                            Interlocked.Increment(ref _streamWaiters);
                            try
                            {
                                while (Volatile.Read(ref bandReady[i]) == 0 &&
                                       Volatile.Read(ref _streamStop) != 1 &&
                                       Volatile.Read(ref _cancelled) == 0)
                                {
                                    Monitor.Wait(_streamGate);
                                }
                            }
                            finally
                            {
                                Interlocked.Decrement(ref _streamWaiters);
                                Volatile.Write(ref _streamWaitingBand, -1);
                            }
                        }
                    }

                    if (Volatile.Read(ref _streamStop) == 1 || Volatile.Read(ref _cancelled) != 0)
                    {
                        return;
                    }

                    if (i == Volatile.Read(ref TestFailDirectWriteAtBand))
                    {
                        FlushIoStage();
                        throw new IOException("Simulated mid-stream direct write error.");
                    }

                    bool appendTrailer = i == bc - 1;
                    Band band = results[i];
                    adler = i == 0 ? band.Adler : AdlerCombine(adler, band.Adler, band.RawLength);
                    int payloadLen = checked(band.Length + (appendTrailer ? 4 : 0));
                    BinaryPrimitives.WriteInt32BigEndian(idatPrefix.Slice(0, 4), payloadLen);
                    WriteToDiskStage(idatPrefix);

                    if (band.Length > 0)
                    {
                        WriteToDiskStage(new ReadOnlySpan<byte>(band.Data + band.Offset, band.Length));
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

                ReadOnlySpan<byte> iendChunk = [0x00, 0x00, 0x00, 0x00, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
                WriteToDiskStage(iendChunk);
                FlushIoStage();

                // Shrink the unified CF_PNG HGLOBAL in-place (~10 us) to exact PNG byte size before waiting for MarkCompleted().
                if (clipPngH != IntPtr.Zero)
                {
                    if (clipPngLocked)
                    {
                        WindowsClipboard.UnlockHGlobal(clipPngH);
                        clipPngLocked = false;
                        clipPngBase = null;
                    }
                    if (clipPngPos <= 0 || clipPngPos != diskOffset || !WindowsClipboard.TryShrinkUnlockedHGlobal(ref clipPngH, clipPngPos))
                    {
                        WindowsClipboard.FreeHGlobal(clipPngH);
                        clipPngH = IntPtr.Zero;
                    }
                }

                long tsBeforeClose = System.Diagnostics.Stopwatch.GetTimestamp();

                // Wait for MarkCompleted() (post-FrozenLayoutMatchesLocked) or Cancel() before finalizing.
                if (Volatile.Read(ref _streamStop) == 0 && Volatile.Read(ref _cancelled) == 0)
                {
                    lock (_streamGate)
                    {
                        while (Volatile.Read(ref _streamStop) == 0 && Volatile.Read(ref _cancelled) == 0)
                        {
                            Monitor.Wait(_streamGate);
                        }
                    }
                }

                if (Volatile.Read(ref _streamStop) != 2 || Volatile.Read(ref _cancelled) != 0)
                {
                    return;
                }

                fileHandle.Dispose();
                fileHandle = null;
                fileCompleted = true;
                long tsAfterClose = System.Diagnostics.Stopwatch.GetTimestamp();
                _streamTotalBytes = diskOffset;
                _streamWriteMs = System.Diagnostics.Stopwatch.GetElapsedTime(tsStart, tsBeforeClose).TotalMilliseconds;
                _streamCloseMs = System.Diagnostics.Stopwatch.GetElapsedTime(tsBeforeClose, tsAfterClose).TotalMilliseconds;
                if (clipPngH != IntPtr.Zero)
                {
                    _streamClipPngHandle = clipPngH;
                    clipPngH = IntPtr.Zero;
                }
                _streamFileCompleted = true;
            }
            catch (Exception ex)
            {
                // Preserve band encoding and DIB so WorkerTask can still commit clipboard fallback on disk error.
                Volatile.Write(ref _streamFailure, ex);
            }
            finally
            {
                if (bumpedPriority)
                {
                    try { Thread.CurrentThread.Priority = origPriority; } catch { }
                }
                if (clipPngH != IntPtr.Zero)
                {
                    if (clipPngLocked) WindowsClipboard.UnlockHGlobal(clipPngH);
                    WindowsClipboard.FreeHGlobal(clipPngH);
                    clipPngH = IntPtr.Zero;
                }
                if (ioBuf != null)
                {
                    buffers.Return(ioBuf, ioCap);
                }
                fileHandle?.Dispose();
                if (fileCreated && !fileCompleted)
                {
                    try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
                }
                lock (_streamGate)
                {
                    Volatile.Write(ref _streamThreadActive, 0);
                    Monitor.PulseAll(_streamGate);
                }
            }
        }

        private sealed class WorkerState(WorkerBandContext ctx)
        {
            public readonly WorkerBandContext Ctx = ctx;
            public CompactCursor ArenaCursor;
        }

        internal DirectRingSession(FastPngFilter filter, int level, bool allocDibHGlobal)
        {
            _filter = filter;
            _level = level;
            _allocDibHGlobal = allocDibHGlobal;
            _zlibFlags = level < 2 ? (byte)0x01 : level < 6 ? (byte)0x5E : level == 6 ? (byte)0x9C : (byte)0xDA;
        }

        public int Width => _width;
        public int Height => _height;
        public int BandCount => _bandCount;
        public int DibCacheEpoch => _dibCacheEpoch;
        internal const int ColdHelperCap32T = 31;
        internal int EffectiveProcessorCount => _effectiveProcessorCount;
        public bool ColdPrimed => Volatile.Read(ref _coldPoolPrimed) != 0;
        public int ColdHelperCap => ColdHelperCap32T;
        public bool IsCompleted => _completed && Volatile.Read(ref _state) == StateActive && Volatile.Read(ref _cancelled) == 0 && Volatile.Read(ref _failure) == null;
        public Exception Failure => Volatile.Read(ref _failure);
        internal DirectWriteStageProfile LastWriteProfile { get; private set; }

        // Capture-thread cold prime guard: must NOT touch any FastPngWriter static field or method so
        // FastPngWriter..cctor (CrcTable, IdatTypeCrc, System.Runtime.Intrinsics, pools) runs off-thread.
        public void PrimeCold(int width, int height)
        {
            if (width <= 0 || height <= 0 || width > 16384 || height > MaxSide ||
                Volatile.Read(ref _state) != StateActive || _begun || Volatile.Read(ref _cancelled) != 0)
            {
                return;
            }

            long dibStride = (((long)width * 3L) + 3L) / 4L * 4L;
            long dibTotal = 40L + dibStride * height;
            bool coldPool = ThreadPool.ThreadCount < Math.Min(Environment.ProcessorCount, 16);
            bool coldDib = _allocDibHGlobal && OperatingSystem.IsWindows() &&
                dibTotal >= 1024L * 1024L && dibTotal <= int.MaxValue &&
                Volatile.Read(ref s_earlyDibRefused) == 0 &&
                !WindowsClipboard.HasCachedDib((int)dibTotal);
            if (!coldPool && !coldDib) return;
            if (Interlocked.CompareExchange(ref _primeStarted, 1, 0) != 0) return;

            if (coldPool)
            {
                Volatile.Write(ref _coldPoolPrimed, 1);
            }

            if (coldDib)
            {
                lock (_earlyGate)
                {
                    if (Volatile.Read(ref _state) != StateActive || _begun || Volatile.Read(ref _cancelled) != 0)
                    {
                        Volatile.Write(ref _coldPoolPrimed, 0);
                        return;
                    }
                    _earlyDibState = EarlyDibQueued;
                    _earlyDibWidth = width;
                    _earlyDibHeight = height;
                }
            }

            ColdPrimeBatch batch = new(this, coldPool, coldDib);
            Volatile.Write(ref _primeBatch, batch);

            bool rootQueued = false;
            try
            {
                rootQueued = ThreadPool.UnsafeQueueUserWorkItem(static st => st.Session.RunColdPrimeRoot(st), batch, preferLocal: false);
            }
            catch
            {
                rootQueued = false;
            }

            if (!rootQueued)
            {
                Volatile.Write(ref _coldPoolPrimed, 0);
                Volatile.Write(ref batch.Stop, 1);
                lock (batch.Gate)
                {
                    batch.Released = true;
                    Interlocked.Exchange(ref batch.SlabsRemaining, 0);
                    Monitor.PulseAll(batch.Gate);
                }
                if (coldDib)
                {
                    lock (_earlyGate)
                    {
                        if (_earlyDibState == EarlyDibQueued)
                        {
                            _earlyDibState = EarlyDibAbandoned;
                            Monitor.PulseAll(_earlyGate);
                        }
                    }
                }
            }
        }

        public void ReleaseColdPrime()
        {
            ColdPrimeBatch batch = Volatile.Read(ref _primeBatch);
            if (batch == null) return;
            Volatile.Write(ref batch.Stop, 1);
            lock (batch.Gate)
            {
                batch.Released = true;
                Interlocked.Exchange(ref batch.SlabsRemaining, 0);
                Monitor.PulseAll(batch.Gate);
            }
        }

        private void SettleEarlyDib()
        {
            lock (_earlyGate)
            {
                if (_earlyDibState == EarlyDibQueued)
                {
                    _earlyDibState = EarlyDibAbandoned;
                    Monitor.PulseAll(_earlyGate);
                }
                while (_earlyDibState == EarlyDibAllocating)
                {
                    Monitor.Wait(_earlyGate);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool IsDibFaultCancelled(bool isEarly) =>
            Volatile.Read(ref _cancelled) != 0 || (isEarly && Volatile.Read(ref _earlyDibCancel) != 0);

        private void RunColdPrimeRoot(ColdPrimeBatch batch)
        {
            try
            {
                RuntimeHelpers.RunClassConstructor(typeof(FastPngWriter).TypeHandle);
                batch.Buffers = Volatile.Read(ref pool);
                batch.CtxPool = Volatile.Read(ref workerContexts);

                int effProcs = GetEffectiveProcessorCount();

                if (batch.ColdDib)
                {
                    bool doAlloc = false;
                    int ew = 0, eh = 0;
                    lock (_earlyGate)
                    {
                        if (_earlyDibState == EarlyDibQueued && Volatile.Read(ref _cancelled) == 0)
                        {
                            _earlyDibState = EarlyDibAllocating;
                            ew = _earlyDibWidth;
                            eh = _earlyDibHeight;
                            doAlloc = true;
                        }
                    }

                    if (doAlloc)
                    {
                        TryAllocAndLockDibHeader(ew, eh, out IntPtr dibH, out byte* dibPixels, out bool dibLocked,
                            out bool dibZeroed, out bool dibPreFaulted, out int dibStride, out int dibTotal);
                        int dibEpoch = dibH != IntPtr.Zero ? WindowsClipboard.ResolveCapturedEpochForHandle(dibH) : 0;

                        bool freeImmediately = false;
                        int stateAfterFree = EarlyDibAbandoned;
                        bool needsPreFault = false;
                        int stageARows = 0;
                        lock (_earlyGate)
                        {
                            if (dibH == IntPtr.Zero || dibPixels == null)
                            {
                                if (dibH != IntPtr.Zero)
                                {
                                    freeImmediately = true;
                                    stateAfterFree = EarlyDibNone;
                                }
                                else
                                {
                                    _earlyDibState = EarlyDibNone;
                                    Monitor.PulseAll(_earlyGate);
                                }
                            }
                            else if (Volatile.Read(ref _cancelled) != 0 || _earlyDibState == EarlyDibAbandoned)
                            {
                                _earlyDibAllocated = true;
                                freeImmediately = true;
                                stateAfterFree = EarlyDibAbandoned;
                            }
                            else
                            {
                                _earlyDibHandle = dibH;
                                _earlyDibPixelsBase = dibPixels;
                                _earlyDibLocked = dibLocked;
                                _earlyDibZeroed = dibZeroed;
                                _earlyDibPreFaulted = dibPreFaulted;
                                _earlyDibStride = dibStride;
                                _earlyDibTotalBytes = dibTotal;
                                _earlyDibEpoch = dibEpoch;
                                _earlyDibAllocated = true;
                                stageARows = Math.Min(eh, 240);
                                _earlyStageARows = stageARows;
                                needsPreFault = dibZeroed && !dibPreFaulted && dibTotal > 40;
                                Volatile.Write(ref _dibFaultCompleted, needsPreFault ? 0 : 1);
                                if (needsPreFault)
                                {
                                    Volatile.Write(ref _dibGroup0FaultPending, 1);
                                    Volatile.Write(ref _dibFaultPending, 1);
                                }
                                _earlyDibState = EarlyDibReady;
                                Monitor.PulseAll(_earlyGate);
                            }
                        }

                        if (freeImmediately)
                        {
                            try
                            {
                                if (dibLocked && dibH != IntPtr.Zero) WindowsClipboard.UnlockHGlobal(dibH);
                                if (dibH != IntPtr.Zero) WindowsClipboard.FreeHGlobal(dibH);
                            }
                            finally
                            {
                                lock (_earlyGate)
                                {
                                    _earlyDibState = stateAfterFree;
                                    Monitor.PulseAll(_earlyGate);
                                }
                            }
                        }
                        else if (needsPreFault)
                        {
                            try
                            {
                                StartColdDibPreFault(dibPixels, dibTotal - 40, dibStride, eh, stageARows, effProcs,
                                    isEarly: true, sentinelAlreadyRaised: true,
                                    primeBatch: (batch.ColdPool && effProcs > 1) ? batch : null);
                            }
                            catch
                            {
                                // Sentinel counters already released in StartColdDibPreFault finally; _dibFaultCompleted stays 0.
                            }
                        }
                    }
                }

                if (!batch.ColdPool || effProcs <= 1)
                {
                    if (effProcs <= 1) Volatile.Write(ref _coldPoolPrimed, 0);
                    return;
                }

                int coldHelpers = Math.Min(effProcs <= 16 ? 15 : ColdHelperCap32T, effProcs - 1);
                int dibWorkers = batch.ColdDib ? Math.Clamp(effProcs >> 2, 2, 4) : 0;
                // Reserve 4 logical threads during topo+acq for Main + DxgiColdPrestart + A1 ColdPrep + A4 cursor prefetch
                // so slab priming never preempts the cold D3D11/DXGI critical path on E-Core (<= 16T) or All-Core.
                int target = effProcs <= 16
                    ? Math.Min(Math.Max(effProcs >= 6 ? 1 : 0, effProcs - 4 - dibWorkers), coldHelpers)
                    : Math.Max(0, Math.Min(coldHelpers, effProcs - 4 - dibWorkers));
                if (target == 0)
                {
                    Volatile.Write(ref _coldPoolPrimed, 0);
                    return;
                }

                lock (batch.Gate)
                {
                    if (batch.Released || Volatile.Read(ref batch.Stop) != 0) return;
                    batch.Target = target;
                    int neededSlabs = Math.Max(0, coldHelpers + 1 - batch.CtxPool.IdleCount);
                    Interlocked.Exchange(ref batch.SlabsRemaining, neededSlabs);
                }

                for (int i = 1; i < target; i++)
                {
                    if (Volatile.Read(ref batch.Stop) != 0)
                    {
                        lock (batch.Gate)
                        {
                            batch.Target -= (target - i);
                            if (batch.Arrived >= batch.Target)
                            {
                                batch.Released = true;
                                Monitor.PulseAll(batch.Gate);
                            }
                        }
                        break;
                    }

                    bool queued = false;
                    try
                    {
                        queued = ThreadPool.UnsafeQueueUserWorkItem(static st => RunPrimeWorker(st), batch, preferLocal: false);
                    }
                    catch
                    {
                        queued = false;
                    }

                    if (!queued)
                    {
                        lock (batch.Gate)
                        {
                            batch.Target--;
                            if (batch.Arrived >= batch.Target)
                            {
                                batch.Released = true;
                                Monitor.PulseAll(batch.Gate);
                            }
                        }
                    }
                }

                RunPrimeWorker(batch);
            }
            catch
            {
                lock (_earlyGate)
                {
                    if (_earlyDibState is EarlyDibQueued or EarlyDibAllocating)
                    {
                        _earlyDibState = EarlyDibAbandoned;
                        Monitor.PulseAll(_earlyGate);
                    }
                }
                Volatile.Write(ref batch.Stop, 1);
                lock (batch.Gate)
                {
                    batch.Released = true;
                    Interlocked.Exchange(ref batch.SlabsRemaining, 0);
                    Monitor.PulseAll(batch.Gate);
                }
            }
        }

        private static void RunPrimeWorker(ColdPrimeBatch batch)
        {
            try
            {
                if (Volatile.Read(ref batch.Stop) == 0 && Interlocked.Decrement(ref batch.SlabsRemaining) >= 0)
                {
                    WorkerBandContext ctx = new(batch.Buffers);
                    try
                    {
                        ctx.PreFaultSlabIfCold(ref batch.Stop);
                    }
                    finally
                    {
                        batch.CtxPool.Return(ctx);
                    }
                }

                lock (batch.Gate)
                {
                    if (++batch.Arrived >= batch.Target)
                    {
                        batch.Released = true;
                        Monitor.PulseAll(batch.Gate);
                    }
                    while (!batch.Released)
                    {
                        if (!Monitor.Wait(batch.Gate, 250))
                        {
                            batch.Released = true;
                            Monitor.PulseAll(batch.Gate);
                            break;
                        }
                    }
                }

                DrainPrimeSlabs(batch);
            }
            catch
            {
                lock (batch.Gate)
                {
                    batch.Released = true;
                    Monitor.PulseAll(batch.Gate);
                }
            }
        }

        private static void DrainPrimeSlabs(ColdPrimeBatch batch)
        {
            NativeBufferPool buffers = batch.Buffers;
            WorkerContextPool ctxPool = batch.CtxPool;
            if (buffers == null || ctxPool == null) return;
            while (Volatile.Read(ref batch.Stop) == 0 && Interlocked.Decrement(ref batch.SlabsRemaining) >= 0)
            {
                WorkerBandContext ctx = new(buffers);
                try
                {
                    ctx.PreFaultSlabIfCold(ref batch.Stop);
                }
                finally
                {
                    ctxPool.Return(ctx);
                }
            }
        }

        private static void RunDibFaultWorker(DibFaultBatch b)
        {
            bool g0Signaled = false;
            bool cancelledOrFailed = false;
            try
            {
                int w = Interlocked.Increment(ref b.NextWorker);
                if (w < b.WorkerCount)
                {
                    int g0Start = b.G0StartPage;
                    int g0Pages = b.PageCount - g0Start;
                    int a0 = g0Start + (int)((long)g0Pages * w / b.WorkerCount);
                    int a1 = g0Start + (int)((long)g0Pages * (w + 1) / b.WorkerCount);
                    int b0 = (int)((long)g0Start * w / b.WorkerCount);
                    int b1 = (int)((long)g0Start * (w + 1) / b.WorkerCount);
                    byte* p = b.Pixels;

                    for (int pg = a0; pg < a1; pg++)
                    {
                        if (((pg - a0) & 31) == 0 && b.Session.IsDibFaultCancelled(b.IsEarly))
                        {
                            cancelledOrFailed = true;
                            break;
                        }
                        p[(long)pg << 12] = 0;
                    }

                    // Touch the final DIB byte strictly inside Stage A before releasing Group 0 encoders:
                    // bottom-up row y=0 (Band 0 / Group 0) sits at [pixelBytes - stride .. pixelBytes).
                    if (!cancelledOrFailed && w == b.WorkerCount - 1 && b.PixelBytes > 0)
                    {
                        if (b.Session.IsDibFaultCancelled(b.IsEarly))
                        {
                            cancelledOrFailed = true;
                        }
                        else
                        {
                            p[b.PixelBytes - 1] = 0;
                        }
                    }

                    g0Signaled = true;
                    if (Interlocked.Decrement(ref b.Session._dibGroup0FaultPending) == 0)
                    {
                        lock (b.Session._dibFaultGate) Monitor.PulseAll(b.Session._dibFaultGate);
                    }

                    if (!cancelledOrFailed)
                    {
                        for (int pg = b0; pg < b1; pg++)
                        {
                            if (((pg - b0) & 31) == 0 && b.Session.IsDibFaultCancelled(b.IsEarly))
                            {
                                cancelledOrFailed = true;
                                break;
                            }
                            p[(long)pg << 12] = 0;
                        }
                    }
                }
            }
            catch
            {
                cancelledOrFailed = true;
            }
            finally
            {
                if (cancelledOrFailed)
                {
                    Interlocked.Exchange(ref b.CancelledOrFailed, 1);
                }
                if (!g0Signaled && Interlocked.Decrement(ref b.Session._dibGroup0FaultPending) == 0)
                {
                    lock (b.Session._dibFaultGate) Monitor.PulseAll(b.Session._dibFaultGate);
                }
                if (Interlocked.Decrement(ref b.Remaining) == 0 &&
                    Volatile.Read(ref b.CancelledOrFailed) == 0 &&
                    !b.Session.IsDibFaultCancelled(b.IsEarly))
                {
                    Volatile.Write(ref b.Session._dibFaultCompleted, 1);
                }
                if (Interlocked.Decrement(ref b.Session._dibFaultPending) == 0)
                {
                    lock (b.Session._dibFaultGate) Monitor.PulseAll(b.Session._dibFaultGate);
                }
            }

            if (b.PrimeBatch != null)
            {
                try { DrainPrimeSlabs(b.PrimeBatch); } catch { }
            }
        }

        private void StartColdDibPreFault(byte* dibPixels, int pixelBytes, int dibStride, int height, int stageARows,
            int effProcs, bool isEarly, bool sentinelAlreadyRaised, ColdPrimeBatch primeBatch)
        {
            if (dibPixels == null || pixelBytes <= 0)
            {
                Volatile.Write(ref _dibFaultCompleted, 1);
                if (sentinelAlreadyRaised)
                {
                    if (Interlocked.Decrement(ref _dibGroup0FaultPending) == 0)
                    {
                        lock (_dibFaultGate) Monitor.PulseAll(_dibFaultGate);
                    }
                    if (Interlocked.Decrement(ref _dibFaultPending) == 0)
                    {
                        lock (_dibFaultGate) Monitor.PulseAll(_dibFaultGate);
                    }
                }
                return;
            }

            int pageCount = (int)(((long)pixelBytes + 4095L) >> 12);
            if (pageCount < 512)
            {
                try
                {
                    bool cancelled = false;
                    for (int pg = 0; pg < pageCount; pg++)
                    {
                        if ((pg & 31) == 0 && IsDibFaultCancelled(isEarly))
                        {
                            cancelled = true;
                            break;
                        }
                        dibPixels[(long)pg << 12] = 0;
                    }
                    if (!cancelled && !IsDibFaultCancelled(isEarly))
                    {
                        dibPixels[pixelBytes - 1] = 0;
                        Volatile.Write(ref _dibFaultCompleted, 1);
                    }
                }
                finally
                {
                    if (sentinelAlreadyRaised)
                    {
                        if (Interlocked.Decrement(ref _dibGroup0FaultPending) == 0)
                        {
                            lock (_dibFaultGate) Monitor.PulseAll(_dibFaultGate);
                        }
                        if (Interlocked.Decrement(ref _dibFaultPending) == 0)
                        {
                            lock (_dibFaultGate) Monitor.PulseAll(_dibFaultGate);
                        }
                    }
                }
                return;
            }

            int clampedStageARows = Math.Clamp(stageARows, 1, height);
            long g0MinByte = (long)(height - clampedStageARows) * dibStride;
            int g0StartPage = Math.Clamp((int)(g0MinByte >> 12), 0, pageCount);
            int workers = Math.Clamp(effProcs >> 2, 2, 4);

            if (!sentinelAlreadyRaised)
            {
                Volatile.Write(ref _dibGroup0FaultPending, 1);
                Volatile.Write(ref _dibFaultPending, 1);
            }

            DibFaultBatch batch = null;
            try
            {
                batch = new(this, dibPixels, pixelBytes, g0StartPage, pageCount, workers, isEarly, primeBatch);
                for (int w = 0; w < workers; w++)
                {
                    Interlocked.Increment(ref _dibGroup0FaultPending);
                    Interlocked.Increment(ref _dibFaultPending);
                    Interlocked.Increment(ref batch.Remaining);
                    bool queued = false;
                    try
                    {
                        queued = ThreadPool.UnsafeQueueUserWorkItem(static st => RunDibFaultWorker(st), batch, preferLocal: false);
                    }
                    catch
                    {
                        Interlocked.Exchange(ref batch.CancelledOrFailed, 1);
                        Interlocked.Decrement(ref batch.Remaining);
                        if (Interlocked.Decrement(ref _dibGroup0FaultPending) == 0)
                        {
                            lock (_dibFaultGate) Monitor.PulseAll(_dibFaultGate);
                        }
                        if (Interlocked.Decrement(ref _dibFaultPending) == 0)
                        {
                            lock (_dibFaultGate) Monitor.PulseAll(_dibFaultGate);
                        }
                        throw;
                    }
                    if (!queued)
                    {
                        RunDibFaultWorker(batch);
                    }
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref _dibGroup0FaultPending) == 0)
                {
                    lock (_dibFaultGate) Monitor.PulseAll(_dibFaultGate);
                }
                if (batch != null &&
                    Interlocked.Decrement(ref batch.Remaining) == 0 &&
                    Volatile.Read(ref batch.CancelledOrFailed) == 0 &&
                    !IsDibFaultCancelled(isEarly))
                {
                    Volatile.Write(ref _dibFaultCompleted, 1);
                }
                if (Interlocked.Decrement(ref _dibFaultPending) == 0)
                {
                    lock (_dibFaultGate) Monitor.PulseAll(_dibFaultGate);
                }
            }
        }

        public void PrewarmWorkerState(ref object workerState, int workerIndex, int workerCount, PixelRect[] sortedMonitors, ref int mappedGroupCount)
        {
            if (!_begun || Volatile.Read(ref _cancelled) != 0) return;

            WorkerState ws = workerState as WorkerState;
            if (ws == null)
            {
                ws = new WorkerState(_ctxPool.Rent(_buffers));
                workerState = ws;
                // Touch the fresh slab's Hash2/Seqs/Rows/Filtered pages (0x00 preserved) so cold demand-zero faults happen
                // while GPU DMA #0 + early 4-worker linear DIB pre-fault are in flight instead of stalling band 0.
                ws.Ctx.PreFaultSlabIfCold(ref mappedGroupCount);
            }
        }

        public void WaitForColdDibGroup0PreFault()
        {
            if (_dibGroup0BandEnd == 0)
            {
                WaitForColdDibPreFault();
                return;
            }
            if (Volatile.Read(ref _dibGroup0FaultPending) <= 0) return;
            lock (_dibFaultGate)
            {
                while (Volatile.Read(ref _dibGroup0FaultPending) > 0)
                {
                    Monitor.Wait(_dibFaultGate);
                }
            }
        }

        public void WaitForColdDibPreFault()
        {
            if (Volatile.Read(ref _dibFaultPending) <= 0) return;
            lock (_dibFaultGate)
            {
                while (Volatile.Read(ref _dibFaultPending) > 0)
                {
                    Monitor.Wait(_dibFaultGate);
                }
            }
        }

        public bool TryBegin(int width, int height, out int bandCount, out int groupSizeBands, out int slotHeight)
        {
            bandCount = 0;
            groupSizeBands = 0;
            slotHeight = 0;
            ReleaseColdPrime();
            if (_begun || Volatile.Read(ref _state) != StateActive) return false;
            if (!CanUseFastDeflate(_level) || width is <= 0 or > MaxSide or > 16384 || height is <= 0 or > MaxSide) return false;

            _effectiveProcessorCount = GetEffectiveProcessorCount();
            int stride = checked(width * 3);
            long rawSize = checked((long)(stride + 1) * height);
            int bc = ComputeBandCount(rawSize, stride, height, _level, requestedBands: 0);
            if (bc <= 1) return false;

            // Size each ring group so 2 simultaneously mapped slots feed all workers while the 3rd slot runs PCIe DMA.
            const int targetGroups = 10;
            int gSize = Math.Clamp((bc + targetGroups - 1) / targetGroups, 2, bc);
            int maxGroupRows = 0;
            for (int b0 = 0; b0 < bc; b0 += gSize)
            {
                int b1 = Math.Min(bc, b0 + gSize);
                int r0 = (int)((long)height * b0 / bc);
                int r1 = (int)((long)height * b1 / bc);
                int rows = r1 - r0;
                if (rows > maxGroupRows) maxGroupRows = rows;
            }
            int sHeight = Math.Min(height, maxGroupRows + 1); // +1 overlap row so band 0 of each group reads prevRow locally
            if (sHeight <= 0 || sHeight > 16384) return false;

            if (!BeginCore(width, height, bc, bandRowStarts: null, gSize, Math.Min(bc, gSize), sHeight)) return false;

            bandCount = bc;
            groupSizeBands = gSize;
            slotHeight = sHeight;
            return true;
        }

        public bool TryComputeLayoutOnly(int width, int height, PixelRect[] sortedMonitors,
            out int[] bandRowStarts, out int[] groupBandStarts, out int slotHeight)
        {
            bandRowStarts = null;
            groupBandStarts = null;
            slotHeight = 0;
            if (_begun || Volatile.Read(ref _state) != StateActive) return false;
            if (!CanUseFastDeflate(_level) || width is <= 0 or > MaxSide or > 16384 || height is <= 0 or > MaxSide) return false;

            int stride = checked(width * 3);
            int line = checked(stride + 1);
            long rawSize = checked((long)line * height);
            if (rawSize < SmallImageBytes) return false;

            int maxBandRows = Math.Max(1, FastDeflateEncoder.DefaultBlockSize / line);
            int effProcs = GetEffectiveProcessorCount();
            _effectiveProcessorCount = effProcs;
            int helpers = Math.Max(1, effProcs - 1);
            // Cap each heavy group at 15 bands so 16-core E-core machines (15 helpers) complete every DISPLAY2 group
            // in a single wave without a 2nd-wave straggler, while 32t machines stay fed across 2-3 mapped slots.
            int targetGroupBands = Math.Clamp(helpers, 4, 15);

            // Collect horizontal monitor seams so no band or ring group straddles a monitor height transition.
            List<int> seams = new(8) { 0, height };
            if (sortedMonitors != null)
            {
                for (int i = 0; i < sortedMonitors.Length; i++)
                {
                    int top = Math.Clamp(sortedMonitors[i].Y, 0, height);
                    int bot = Math.Clamp(sortedMonitors[i].Y + sortedMonitors[i].Height, 0, height);
                    if (!seams.Contains(top)) seams.Add(top);
                    if (!seams.Contains(bot)) seams.Add(bot);
                }
            }
            seams.Sort();

            // Merge tiny slivers (< 16 rows) into an adjacent segment so we never create degenerate 1-row groups.
            for (int i = seams.Count - 2; i >= 1; i--)
            {
                if (seams[i] - seams[i - 1] < 16 || seams[i + 1] - seams[i] < 16)
                {
                    seams.RemoveAt(i);
                }
            }

            List<int> rowStarts = new(192) { 0 };
            List<int> grpStarts = new(16) { 0 };
            int maxGroupRowsActual = 0;

            for (int si = 0; si < seams.Count - 1; si++)
            {
                int y0 = seams[si];
                int y1 = seams[si + 1];
                int segH = y1 - y0;
                if (segH <= 0) continue;

                int midY = y0 + (segH >> 1);
                int segActiveW = 0;
                if (sortedMonitors != null)
                {
                    for (int m = 0; m < sortedMonitors.Length; m++)
                    {
                        PixelRect r = sortedMonitors[m];
                        if (midY >= r.Y && midY < r.Y + r.Height)
                        {
                            segActiveW += r.Width;
                        }
                    }
                }
                if (segActiveW <= 0 || segActiveW > width) segActiveW = width;
                long effectiveLine = (long)segActiveW * 3L + 1L;

                int maxGroupRows = Math.Min(240, checked(targetGroupBands * maxBandRows));
                if (width <= 2560)
                {
                    maxGroupRows = Math.Min(maxGroupRows, Math.Max(64, (height + 7) / 8));
                }
                if (maxGroupRows <= 0) maxGroupRows = 64;

                int segGroups = Math.Max(1, (segH + maxGroupRows - 1) / maxGroupRows);
                for (int g = 0; g < segGroups; g++)
                {
                    int gy0 = y0 + (int)((long)segH * g / segGroups);
                    int gy1 = y0 + (int)((long)segH * (g + 1) / segGroups);
                    int gRows = gy1 - gy0;
                    if (gRows <= 0) continue;
                    if (gRows > maxGroupRowsActual) maxGroupRowsActual = gRows;

                    int minBands = (gRows + maxBandRows - 1) / maxBandRows;
                    int targetByActiveBytes = (int)(((long)gRows * effectiveLine + (232 * 1024 - 1)) / (232 * 1024));
                    int bandsInGroup = Math.Clamp(Math.Max(minBands, targetByActiveBytes), minBands, Math.Min(targetGroupBands, gRows));
                    if (bandsInGroup < 1) bandsInGroup = 1;

                    for (int b = 1; b <= bandsInGroup; b++)
                    {
                        int rEnd = gy0 + (int)((long)gRows * b / bandsInGroup);
                        rowStarts.Add(rEnd);
                    }
                    grpStarts.Add(rowStarts.Count - 1);
                }
            }

            int bc = rowStarts.Count - 1;
            if (bc <= 1 || grpStarts.Count <= 1 || rowStarts[bc] != height) return false;
            int sHeight = Math.Min(height, maxGroupRowsActual + 1);
            if (sHeight <= 0 || sHeight > 16384) return false;

            bandRowStarts = rowStarts.ToArray();
            groupBandStarts = grpStarts.ToArray();
            slotHeight = sHeight;
            return true;
        }

        public bool TryBeginWithLayout(int width, int height, PixelRect[] sortedMonitors,
            out int[] bandRowStarts, out int[] groupBandStarts, out int slotHeight)
        {
            ReleaseColdPrime();
            if (!TryComputeLayoutOnly(width, height, sortedMonitors, out int[] bStarts, out int[] gStarts, out int sHeight))
            {
                bandRowStarts = null;
                groupBandStarts = null;
                slotHeight = 0;
                return false;
            }

            int bc = bStarts.Length - 1;
            int maxGSize = 1;
            for (int g = 0; g < gStarts.Length - 1; g++)
            {
                int sz = gStarts[g + 1] - gStarts[g];
                if (sz > maxGSize) maxGSize = sz;
            }

            if (!BeginCore(width, height, bc, bStarts, maxGSize, gStarts[1], sHeight))
            {
                bandRowStarts = null;
                groupBandStarts = null;
                slotHeight = 0;
                return false;
            }

            bandRowStarts = bStarts;
            groupBandStarts = gStarts;
            slotHeight = sHeight;
            return true;
        }

        private bool BeginCore(int width, int height, int bc, int[] bandRowStarts, int gSize, int g0BandEnd, int sHeight)
        {
            SettleEarlyDib();

            IntPtr dibH = IntPtr.Zero;
            byte* dibPixels = null;
            bool dibLocked = false;
            bool dibZeroed = false;
            bool dibPreFaulted = false;
            int dibStride = 0;
            int dibTotal = 0;
            int dibEpoch = 0;
            bool consumedEarlyDib = false;

            if (_allocDibHGlobal && OperatingSystem.IsWindows())
            {
                IntPtr mismatchH = IntPtr.Zero;
                bool mismatchLocked = false;
                lock (_earlyGate)
                {
                    if (_earlyDibState == EarlyDibReady)
                    {
                        if (_earlyDibWidth == width && _earlyDibHeight == height)
                        {
                            dibH = _earlyDibHandle;
                            dibPixels = _earlyDibPixelsBase;
                            dibLocked = _earlyDibLocked;
                            dibZeroed = _earlyDibZeroed;
                            dibPreFaulted = _earlyDibPreFaulted;
                            dibStride = _earlyDibStride;
                            dibTotal = _earlyDibTotalBytes;
                            dibEpoch = _earlyDibEpoch;
                            _earlyDibHandle = IntPtr.Zero;
                            _earlyDibPixelsBase = null;
                            _earlyDibLocked = false;
                            _earlyDibState = EarlyDibConsumed;
                            consumedEarlyDib = true;
                        }
                        else
                        {
                            mismatchH = _earlyDibHandle;
                            mismatchLocked = _earlyDibLocked;
                            _earlyDibHandle = IntPtr.Zero;
                            _earlyDibPixelsBase = null;
                            _earlyDibLocked = false;
                            _earlyDibState = EarlyDibAbandoned;
                        }
                    }
                }

                if (mismatchH != IntPtr.Zero)
                {
                    Volatile.Write(ref _earlyDibCancel, 1);
                    WaitForColdDibPreFault();
                    if (mismatchLocked) WindowsClipboard.UnlockHGlobal(mismatchH);
                    WindowsClipboard.FreeHGlobal(mismatchH);
                    Volatile.Write(ref _earlyDibCancel, 0);
                    Volatile.Write(ref _dibFaultCompleted, 0);
                }

                if (!consumedEarlyDib)
                {
                    TryAllocAndLockDibHeader(width, height, out dibH, out dibPixels, out dibLocked, out dibZeroed, out dibPreFaulted, out dibStride, out dibTotal);
                    if (dibH == IntPtr.Zero || dibPixels == null)
                    {
                        // Refuse direct ring cleanly so caller falls back to SKBitmap path instead of failing clipboard commit.
                        if (dibLocked && dibH != IntPtr.Zero) WindowsClipboard.UnlockHGlobal(dibH);
                        if (dibH != IntPtr.Zero) WindowsClipboard.FreeHGlobal(dibH);
                        return false;
                    }
                    // Capture epoch immediately on the allocating thread (lastTakenDibEpoch is [ThreadStatic]).
                    dibEpoch = WindowsClipboard.ResolveCapturedEpochForHandle(dibH);
                }
            }

            int g0EndRow = bandRowStarts != null
                ? bandRowStarts[Math.Clamp(g0BandEnd, 1, bc)]
                : (int)((long)height * Math.Clamp(g0BandEnd, 1, bc) / bc);

            _buffers = Volatile.Read(ref pool);
            _ctxPool = Volatile.Read(ref workerContexts);
            _compactArena = new CompactArena(_buffers);
            _results = new Band[bc];
            _width = width;
            _height = height;
            _bandCount = bc;
            _bandRowStarts = bandRowStarts;
            _groupSizeBands = gSize;
            _slotHeight = sHeight;
            _liveDibHandle = dibH;
            _liveDibPixelsBase = dibPixels;
            _liveDibLocked = dibLocked;
            _dibIsKnownZeroed = dibZeroed;
            _dibNeedsPreFault = dibZeroed && !dibPreFaulted;
            _dibStride = dibStride;
            _dibPadBytes = dibStride > 0 ? (dibStride - width * 3) : 0;
            _dibTotalBytes = dibTotal;
            _dibCacheEpoch = dibEpoch;
            _dibGroup0BandEnd = (consumedEarlyDib && g0EndRow > _earlyStageARows) ? 0 : g0BandEnd;

            bool needsSyncPreFault = !consumedEarlyDib && _dibNeedsPreFault && dibPixels != null && dibTotal > 40;
            if (!consumedEarlyDib)
            {
                Volatile.Write(ref _dibFaultCompleted, needsSyncPreFault ? 0 : 1);
            }
            _begun = true;

            // Queue StreamWriterLoop BEFORE launching DIB pre-fault workers or capture helpers so it claims an idle
            // ThreadPool thread immediately, elevates to AboveNormal priority, and overlaps NTFS CreateFileW with
            // ring[0] creation and DIB page-faulting instead of starving behind 15 busy E-core encode workers.
            if (!string.IsNullOrEmpty(_streamFilePath))
            {
                _bandReady = new int[bc];
                Volatile.Write(ref _streamStop, 0);
                Volatile.Write(ref _streamThreadActive, 1);
                bool streamQueued = false;
                try
                {
                    streamQueued = ThreadPool.UnsafeQueueUserWorkItem(static s => ((DirectRingSession)s).StreamWriterLoop(), this, preferLocal: false);
                }
                catch
                {
                    streamQueued = false;
                }
                if (!streamQueued)
                {
                    Volatile.Write(ref _streamThreadActive, 0);
                    _bandReady = null;
                }
            }

            // On a fresh cold GMEM_ZEROINIT DIB not already started by PrimeCold, launch linear 2-stage pre-fault
            // using class-state DibFaultBatch (zero ValueTuple JIT).
            if (needsSyncPreFault)
            {
                int effProcs = _effectiveProcessorCount > 0 ? _effectiveProcessorCount : GetEffectiveProcessorCount();
                StartColdDibPreFault(dibPixels, dibTotal - 40, dibStride, height, g0EndRow, effProcs,
                    isEarly: false, sentinelAlreadyRaised: false, primeBatch: null);
            }

            return true;
        }

        public void SetCursorOverlay(IntPtr pixelsPtr, int rowBytes, int width, int height, int drawX, int drawY, object owner)
        {
            _hasCursor = false;
            _cursorOwner = null;
            _cursorPixels = null;
            if (!_begun || pixelsPtr == IntPtr.Zero || width <= 0 || height <= 0 || (long)rowBytes < (long)width * 4L) return;
            int cx0 = Math.Max(0, drawX);
            int cy0 = Math.Max(0, drawY);
            int cx1 = Math.Min(_width, drawX + width);
            int cy1 = Math.Min(_height, drawY + height);
            if (cx1 <= cx0 || cy1 <= cy0) return;

            _cursorPixels = (byte*)pixelsPtr;
            _cursorRowBytes = rowBytes;
            _cursorDrawX = drawX;
            _cursorDrawY = drawY;
            _cx0 = cx0;
            _cx1 = cx1;
            _cy0 = cy0;
            _cy1 = cy1;
            _cursorOwner = owner;
            _hasCursor = true;
        }

        public void ClearCursorOverlay()
        {
            _hasCursor = false;
            _cursorPixels = null;
            _cursorOwner = null;
        }

        public void RecordFailure(Exception ex)
        {
            if (ex != null) Interlocked.CompareExchange(ref _failure, ex, null);
            Interlocked.Exchange(ref _cancelled, 1);
            if (_bandReady != null)
            {
                lock (_streamGate)
                {
                    Volatile.Write(ref _streamStop, 1);
                    Monitor.PulseAll(_streamGate);
                }
            }
        }

        public void Cancel()
        {
            Interlocked.Exchange(ref _cancelled, 1);
            ReleaseColdPrime();
            SettleEarlyDib();
            _completed = false;
            WaitForColdDibPreFault();
            SignalAndWaitStreamThread(1);
            if (_streamFileCompleted && !_streamFileConsumed && !string.IsNullOrEmpty(_streamFilePath))
            {
                try { if (File.Exists(_streamFilePath)) File.Delete(_streamFilePath); } catch { }
                _streamFileCompleted = false;
            }
            IntPtr leftoverPng = Interlocked.Exchange(ref _streamClipPngHandle, IntPtr.Zero);
            if (leftoverPng != IntPtr.Zero) WindowsClipboard.FreeHGlobal(leftoverPng);
        }

        public void MarkCompleted()
        {
            WaitForColdDibPreFault();
            if (_begun && Volatile.Read(ref _cancelled) == 0 && Volatile.Read(ref _failure) == null)
            {
                _completed = true;
                Volatile.Write(ref s_earlyDibRefused, 0);
                if (_bandReady != null)
                {
                    lock (_streamGate)
                    {
                        if (_streamStop == 0) Volatile.Write(ref _streamStop, 2);
                        Monitor.PulseAll(_streamGate);
                    }
                }
            }
            else
            {
                SignalAndWaitStreamThread(1);
            }
        }

        public void ReturnWorkerState(object workerState)
        {
            if (workerState is WorkerState ws && ws.Ctx != null)
            {
                WorkerContextPool cp = _ctxPool;
                if (cp != null) cp.Return(ws.Ctx);
                else ws.Ctx.Dispose();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ZeroSmallInline(byte* ptr, int count)
        {
            if (count <= 0) return;
            if (count <= 16)
            {
                for (int i = 0; i < count; i++) ptr[i] = 0;
                return;
            }
            NativeMemory.Clear(ptr, (nuint)count);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StreamCopySpanToRow(byte* stagingRow, int spanX, int spanW, byte* dstRgb, byte* dstDib)
        {
            uint* srcSpan = (uint*)stagingRow + spanX;
            int pos = 0;

            if (Avx2.IsSupported && spanW >= 24)
            {
                Vector256<byte> rgbMask = Vector256.Create(
                    (byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80,
                    2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 0x80, 0x80, 0x80, 0x80);

                if (dstDib == null)
                {
                    // Peel 0..7 pixels ONCE to 32-byte align src for direct VMOVNTDQA -> RGB24 (zero L1 bounce buffer).
                    while (pos < spanW && (((nuint)(srcSpan + pos)) & 31u) != 0)
                    {
                        uint px = srcSpan[pos];
                        long off = (long)(spanX + pos) * 3;
                        byte* rp = dstRgb + off;
                        rp[0] = (byte)(px >> 16);
                        rp[1] = (byte)(px >> 8);
                        rp[2] = (byte)px;
                        pos++;
                    }
                    for (; pos <= spanW - 16; pos += 16)
                    {
                        byte* src = (byte*)(srcSpan + pos);
                        byte* pDst = dstRgb + (long)(spanX + pos) * 3;
                        Vector256<byte> s0 = Avx2.Shuffle(Avx2.LoadAlignedVector256NonTemporal(src), rgbMask);
                        Vector256<byte> s1 = Avx2.Shuffle(Avx2.LoadAlignedVector256NonTemporal(src + 32), rgbMask);
                        Vector128<byte> a = s0.GetLower(), b = s0.GetUpper(), c = s1.GetLower(), d = s1.GetUpper();
                        Sse2.Store(pDst, Sse2.Or(a, Sse2.ShiftLeftLogical128BitLane(b, 12)));
                        Sse2.Store(pDst + 16, Sse2.Or(Sse2.ShiftRightLogical128BitLane(b, 4), Sse2.ShiftLeftLogical128BitLane(c, 8)));
                        Sse2.Store(pDst + 32, Sse2.Or(Sse2.ShiftRightLogical128BitLane(c, 8), Sse2.ShiftLeftLogical128BitLane(d, 4)));
                    }
                }
                else
                {
                    // Peel 0..15 pixels ONCE to 16-byte align dstDib for non-temporal MOVNTDQ stores.
                    while (pos < spanW && (((nuint)(dstDib + (long)(spanX + pos) * 3)) & 15u) != 0)
                    {
                        uint px = srcSpan[pos];
                        long off = (long)(spanX + pos) * 3;
                        byte b = (byte)px, g = (byte)(px >> 8), r = (byte)(px >> 16);
                        byte* rp = dstRgb + off;
                        rp[0] = r; rp[1] = g; rp[2] = b;
                        byte* dp = dstDib + off;
                        dp[0] = b; dp[1] = g; dp[2] = r;
                        pos++;
                    }

                    Vector256<byte> bgrMask = Vector256.Create(
                        (byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80,
                        0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0x80, 0x80, 0x80, 0x80);

                    nuint srcMod = ((nuint)(srcSpan + pos)) & 31u;
                    if (srcMod == 0u)
                    {
                        // 50% of dual-monitor rows: src is 32B-aligned AND dstDib is 16B-aligned -> 100% direct VMOVNTDQA + MOVNTDQ!
                        for (; pos <= spanW - 16; pos += 16)
                        {
                            byte* src = (byte*)(srcSpan + pos);
                            long dstOff = (long)(spanX + pos) * 3;
                            Vector256<byte> raw0 = Avx2.LoadAlignedVector256NonTemporal(src);
                            Vector256<byte> raw1 = Avx2.LoadAlignedVector256NonTemporal(src + 32);

                            Vector256<byte> p0 = Avx2.Shuffle(raw0, rgbMask);
                            Vector256<byte> p1 = Avx2.Shuffle(raw1, rgbMask);
                            Vector128<byte> pa = p0.GetLower(), pb = p0.GetUpper(), pc = p1.GetLower(), pd = p1.GetUpper();
                            byte* pDst = dstRgb + dstOff;
                            Sse2.Store(pDst, Sse2.Or(pa, Sse2.ShiftLeftLogical128BitLane(pb, 12)));
                            Sse2.Store(pDst + 16, Sse2.Or(Sse2.ShiftRightLogical128BitLane(pb, 4), Sse2.ShiftLeftLogical128BitLane(pc, 8)));
                            Sse2.Store(pDst + 32, Sse2.Or(Sse2.ShiftRightLogical128BitLane(pc, 8), Sse2.ShiftLeftLogical128BitLane(pd, 4)));

                            Vector256<byte> d0 = Avx2.Shuffle(raw0, bgrMask);
                            Vector256<byte> d1 = Avx2.Shuffle(raw1, bgrMask);
                            Vector128<byte> da = d0.GetLower(), db = d0.GetUpper(), dc = d1.GetLower(), dd = d1.GetUpper();
                            byte* dDst = dstDib + dstOff;
                            Sse2.StoreAlignedNonTemporal(dDst, Sse2.Or(da, Sse2.ShiftLeftLogical128BitLane(db, 12)));
                            Sse2.StoreAlignedNonTemporal(dDst + 16, Sse2.Or(Sse2.ShiftRightLogical128BitLane(db, 4), Sse2.ShiftLeftLogical128BitLane(dc, 8)));
                            Sse2.StoreAlignedNonTemporal(dDst + 32, Sse2.Or(Sse2.ShiftRightLogical128BitLane(dc, 8), Sse2.ShiftLeftLogical128BitLane(dd, 4)));
                        }
                    }
                    else if (srcMod == 16u && Sse41.IsSupported && spanW - pos >= 20)
                    {
                        // Other 50% of dual-monitor rows: src is 16B-aligned -> initial 16B MOVNTDQA carry + 32B VMOVNTDQA loop!
                        Vector128<byte> rgbMask128 = rgbMask.GetLower();
                        Vector128<byte> bgrMask128 = bgrMask.GetLower();
                        Vector128<byte> carry = Sse41.LoadAlignedVector128NonTemporal((byte*)(srcSpan + pos));
                        Vector128<byte> pa = Ssse3.Shuffle(carry, rgbMask128);
                        Vector128<byte> da = Ssse3.Shuffle(carry, bgrMask128);
                        for (; pos <= spanW - 20; pos += 16)
                        {
                            byte* sAligned = (byte*)(srcSpan + pos) + 16;
                            long dstOff = (long)(spanX + pos) * 3;
                            Vector256<byte> v0 = Avx2.LoadAlignedVector256NonTemporal(sAligned);
                            Vector256<byte> v1 = Avx2.LoadAlignedVector256NonTemporal(sAligned + 32);

                            Vector256<byte> p0 = Avx2.Shuffle(v0, rgbMask);
                            Vector256<byte> p1 = Avx2.Shuffle(v1, rgbMask);
                            Vector128<byte> pb = p0.GetLower(), pc = p0.GetUpper(), pd = p1.GetLower();
                            byte* pDst = dstRgb + dstOff;
                            Sse2.Store(pDst, Sse2.Or(pa, Sse2.ShiftLeftLogical128BitLane(pb, 12)));
                            Sse2.Store(pDst + 16, Sse2.Or(Sse2.ShiftRightLogical128BitLane(pb, 4), Sse2.ShiftLeftLogical128BitLane(pc, 8)));
                            Sse2.Store(pDst + 32, Sse2.Or(Sse2.ShiftRightLogical128BitLane(pc, 8), Sse2.ShiftLeftLogical128BitLane(pd, 4)));
                            pa = p1.GetUpper();

                            Vector256<byte> d0 = Avx2.Shuffle(v0, bgrMask);
                            Vector256<byte> d1 = Avx2.Shuffle(v1, bgrMask);
                            Vector128<byte> db = d0.GetLower(), dc = d0.GetUpper(), dd = d1.GetLower();
                            byte* dDst = dstDib + dstOff;
                            Sse2.StoreAlignedNonTemporal(dDst, Sse2.Or(da, Sse2.ShiftLeftLogical128BitLane(db, 12)));
                            Sse2.StoreAlignedNonTemporal(dDst + 16, Sse2.Or(Sse2.ShiftRightLogical128BitLane(db, 4), Sse2.ShiftLeftLogical128BitLane(dc, 8)));
                            Sse2.StoreAlignedNonTemporal(dDst + 32, Sse2.Or(Sse2.ShiftRightLogical128BitLane(dc, 8), Sse2.ShiftLeftLogical128BitLane(dd, 4)));
                            da = d1.GetUpper();
                        }
                    }
                    else
                    {
                        // Odd monitor X fallback: unaligned load into fused RGB+DIB24.
                        ToFileOrderAndDib24((byte*)(srcSpan + pos), dstRgb + (long)(spanX + pos) * 3, dstDib + (long)(spanX + pos) * 3, spanW - pos, blueFirst: true);
                        return;
                    }
                }
            }

            // Scalar tail for remaining 0..19 pixels (or non-AVX2 CPUs).
            if (dstDib != null)
            {
                for (; pos < spanW; pos++)
                {
                    uint px = srcSpan[pos];
                    long off = (long)(spanX + pos) * 3;
                    byte b = (byte)px, g = (byte)(px >> 8), r = (byte)(px >> 16);
                    byte* rp = dstRgb + off;
                    rp[0] = r; rp[1] = g; rp[2] = b;
                    byte* dp = dstDib + off;
                    dp[0] = b; dp[1] = g; dp[2] = r;
                }
            }
            else
            {
                for (; pos < spanW; pos++)
                {
                    uint px = srcSpan[pos];
                    long off = (long)(spanX + pos) * 3;
                    byte* rp = dstRgb + off;
                    rp[0] = (byte)(px >> 16);
                    rp[1] = (byte)(px >> 8);
                    rp[2] = (byte)px;
                }
            }
        }

        private void PrepareRowFromSlot(int y, byte* slotBase, int slotRowPitch, int slotCopyFirstY,
            PixelRect[] sortedMonitors, byte* dstRgb, byte* dstDib, out int coveredEndPx)
        {
            byte* slotRow = slotBase + (long)(y - slotCopyFirstY) * slotRowPitch;
            int xCursor = 0;
            bool dibZeroed = _dibIsKnownZeroed;
            for (int m = 0; m < sortedMonitors.Length; m++)
            {
                PixelRect r = sortedMonitors[m];
                if (y < r.Y || y >= r.Y + r.Height) continue;
                if (r.X > xCursor)
                {
                    int gapBytes = (r.X - xCursor) * 3;
                    long gapOff = (long)xCursor * 3;
                    ZeroSmallInline(dstRgb + gapOff, gapBytes);
                    if (dstDib != null && !dibZeroed)
                    {
                        ZeroSmallInline(dstDib + gapOff, gapBytes);
                    }
                }
                StreamCopySpanToRow(slotRow, r.X, r.Width, dstRgb, dstDib);
                xCursor = r.X + r.Width;
            }

            int covEnd = xCursor;
            if (_hasCursor && y >= _cy0 && y < _cy1)
            {
                if (_cx1 > covEnd)
                {
                    int extBytes = (_cx1 - covEnd) * 3;
                    long extOff = (long)covEnd * 3;
                    ZeroSmallInline(dstRgb + extOff, extBytes);
                    if (dstDib != null && !dibZeroed)
                    {
                        ZeroSmallInline(dstDib + extOff, extBytes);
                    }
                    covEnd = _cx1;
                }

                uint* cRow = (uint*)(_cursorPixels + (long)(y - _cursorDrawY) * _cursorRowBytes);
                int drawX = _cursorDrawX;
                for (int x = _cx0; x < _cx1; x++)
                {
                    uint s = cRow[x - drawX];
                    uint sa = s >> 24;
                    if (sa == 0) continue;
                    byte sb = (byte)s;
                    byte sg = (byte)(s >> 8);
                    byte sr = (byte)(s >> 16);
                    long off = (long)x * 3;
                    byte* rp = dstRgb + off;
                    if (sa == 255)
                    {
                        rp[0] = sr; rp[1] = sg; rp[2] = sb;
                        if (dstDib != null)
                        {
                            byte* dp = dstDib + off;
                            dp[0] = sb; dp[1] = sg; dp[2] = sr;
                        }
                        continue;
                    }
                    uint invA256 = 256u - sa;
                    uint or_ = sr + (((uint)rp[0] * invA256) >> 8);
                    uint og = sg + (((uint)rp[1] * invA256) >> 8);
                    uint ob = sb + (((uint)rp[2] * invA256) >> 8);
                    if (or_ > 255u) or_ = 255u;
                    if (og > 255u) og = 255u;
                    if (ob > 255u) ob = 255u;
                    rp[0] = (byte)or_; rp[1] = (byte)og; rp[2] = (byte)ob;
                    if (dstDib != null)
                    {
                        byte* dp = dstDib + off;
                        dp[0] = (byte)ob; dp[1] = (byte)og; dp[2] = (byte)or_;
                    }
                }
            }

            if (dstDib != null && !dibZeroed)
            {
                int tailStart = covEnd * 3;
                if (tailStart < _dibStride)
                {
                    NativeMemory.Clear(dstDib + tailStart, (nuint)(_dibStride - tailStart));
                }
            }

            coveredEndPx = covEnd;
        }

        [SkipLocalsInit]
        public void EncodeBandFromRingSlot(int bandIndex, IntPtr slotPtr, int slotRowPitch,
            int slotCopyFirstY, int slotCopyRowCount, PixelRect[] sortedMonitors, ref object workerState)
        {
            if (!_begun || Volatile.Read(ref _cancelled) != 0) return;
            if (bandIndex < _dibGroup0BandEnd)
            {
                if (Volatile.Read(ref _dibGroup0FaultPending) > 0) WaitForColdDibGroup0PreFault();
            }
            else if (Volatile.Read(ref _dibFaultPending) > 0)
            {
                WaitForColdDibPreFault();
            }

            WorkerState ws = workerState as WorkerState;
            if (ws == null)
            {
                ws = new WorkerState(_ctxPool.Rent(_buffers));
                workerState = ws;
            }
            WorkerBandContext ctx = ws.Ctx;

            int width = _width;
            int totalHeight = _height;
            int bc = _bandCount;
            int[] rowStarts = _bandRowStarts;
            int firstRow = rowStarts != null ? rowStarts[bandIndex] : (int)((long)totalHeight * bandIndex / bc);
            int endRow = rowStarts != null ? rowStarts[bandIndex + 1] : (int)((long)totalHeight * (bandIndex + 1) / bc);
            int depFirst = firstRow == 0 ? 0 : firstRow - 1;
            if (depFirst < slotCopyFirstY || endRow > slotCopyFirstY + slotCopyRowCount)
            {
                throw new InvalidOperationException($"DirectRing band {bandIndex} [{depFirst}..{endRow}) outside mapped slot [{slotCopyFirstY}..{slotCopyFirstY + slotCopyRowCount}).");
            }

            int rowCount = endRow - firstRow;
            int stride = width * 3;
            int line = stride + 1;
            int rowSize = 3 + stride + Slack;
            int rawLength = checked(line * rowCount);
            byte* slotBase = (byte*)slotPtr;

            byte* rows = ctx.EnsureRows(2 * rowSize);
            byte* current = rows + 3;
            byte* previous = rows + rowSize + 3;
            rows[0] = 0; rows[1] = 0; rows[2] = 0;
            rows[rowSize] = 0; rows[rowSize + 1] = 0; rows[rowSize + 2] = 0;
            NativeMemory.Clear(current + stride, Slack);
            NativeMemory.Clear(previous + stride, Slack);

            int prevCoveredEnd;
            if (firstRow == 0)
            {
                prevCoveredEnd = 0;
                NativeMemory.Clear(previous, (nuint)stride);
            }
            else
            {
                PrepareRowFromSlot(firstRow - 1, slotBase, slotRowPitch, slotCopyFirstY, sortedMonitors, previous, null, out prevCoveredEnd);
            }

            byte* filteredBuf = ctx.EnsureFiltered(rawLength);
            byte* dibPixelsBase = _liveDibPixelsBase;
            int dibStride = _dibStride;
            long upFastLimit = stride >= 6144 ? stride + (stride >> 1) : (stride >> 2);
            uint adlerA = 1, adlerB = 0;
            int outOffset = 0;
            int prevFilter = 2;
            bool bandAllZeroUp = true;

            for (int y = firstRow; y < endRow; y++)
            {
                byte* dibRowDst = dibPixelsBase != null ? dibPixelsBase + (long)(totalHeight - 1 - y) * dibStride : null;
                PrepareRowFromSlot(y, slotBase, slotRowPitch, slotCopyFirstY, sortedMonitors, current, dibRowDst, out int curCoveredEnd);

                // Exact zero-tail: when both current and previous are 0 past max(curCoveredEnd, prevCoveredEnd),
                // every pixel at i >= activeBytes has x = a = b = c = 0, so all 5 PNG filters emit 0x00 with 0 score.
                int activePx = curCoveredEnd > prevCoveredEnd ? curCoveredEnd : prevCoveredEnd;
                int activeBytes = activePx == 0 ? 0 : Math.Min(stride, activePx * 3 + 3);
                int curBytes = curCoveredEnd * 3;
                int prevBytes = prevCoveredEnd * 3;
                if (curBytes < activeBytes)
                {
                    ZeroSmallInline(current + curBytes, activeBytes - curBytes);
                }
                if (prevBytes < activeBytes)
                {
                    ZeroSmallInline(previous + prevBytes, activeBytes - prevBytes);
                }

                byte* target = filteredBuf + outOffset;
                bool predictNonUp = prevFilter != 2;
                int chosenFilter = FilterRowWithAdler(current, previous, activeBytes, 3, _filter, target + 1, upFastLimit, predictNonUp,
                    ref adlerA, ref adlerB, out bool activeAllZero);
                prevFilter = chosenFilter;
                int zeroTail = stride - activeBytes;
                if (zeroTail > 0)
                {
                    NativeMemory.Clear(target + 1 + activeBytes, (nuint)zeroTail);
                    adlerB = (uint)((adlerB + (ulong)adlerA * (uint)zeroTail) % 65521ul);
                }
                target[0] = (byte)chosenFilter;
                if (!activeAllZero || chosenFilter != 2) bandAllZeroUp = false;

                outOffset += line;
                byte* swap = current; current = previous; previous = swap;
                prevCoveredEnd = curCoveredEnd;
            }

            if (dibPixelsBase != null && Sse2.IsSupported)
            {
                Sse2.StoreFence();
            }

            bool isFirst = bandIndex == 0;
            bool isLast = bandIndex == bc - 1;
            FastDeflateEncoder.WorkerScratch deflateScratch = ctx.EnsureDeflateScratch();
            bool useTightMode = (long)line * totalHeight < 4L * 1024 * 1024;
            uint checksum = (adlerB << 16) | adlerA;
            int prefixLen = isFirst ? 2 : 0;

            byte* compact = null;
            int compactCap = 0;
            int totalLen = 0;
            try
            {
                if (rawLength > 0 && rawLength <= FastDeflateEncoder.DefaultBlockSize)
                {
                    CompactCursor cursorCopy = ws.ArenaCursor;
                    int deflateLen = FastDeflateEncoder.CompressSingleBlockDirect(
                        filteredBuf, rawLength, deflateScratch, isFinal: isLast, tightMode: useTightMode,
                        allZeroUpLine: bandAllZeroUp ? line : 0, prefixBytes: prefixLen, suffixBytes: 0,
                        _compactArena, &cursorCopy, &AllocDirectBandTarget, out compact, out compactCap);
                    ws.ArenaCursor = cursorCopy;
                    totalLen = checked(prefixLen + deflateLen);
                    if (isFirst)
                    {
                        compact[0] = 0x78;
                        compact[1] = _zlibFlags;
                    }
                }
                else
                {
                    int maxOut = FastDeflateEncoder.GetMaxCompressedLength(rawLength);
                    byte* tempOut = ctx.EnsureTempOut(maxOut, out int tempCap);
                    int deflateLen = FastDeflateEncoder.CompressBand(filteredBuf, rawLength, tempOut, tempCap, deflateScratch,
                        isFinal: isLast, tightMode: useTightMode, allZeroUpLine: bandAllZeroUp ? line : 0);
                    totalLen = checked(prefixLen + deflateLen);
                    compact = _compactArena.Alloc(ref ws.ArenaCursor, Math.Max(1, totalLen), out compactCap);
                    if (isFirst)
                    {
                        compact[0] = 0x78;
                        compact[1] = _zlibFlags;
                    }
                    if (deflateLen > 0)
                    {
                        Buffer.MemoryCopy(tempOut, compact + prefixLen, deflateLen, deflateLen);
                    }
                }

                uint fastCrc = Crc(IdatTypeCrc, new ReadOnlySpan<byte>(compact, totalLen));
                _results[bandIndex] = new Band
                {
                    Data = compact,
                    DataCapacity = compactCap,
                    Offset = 0,
                    Length = totalLen,
                    Adler = checksum,
                    IdatCrc = fastCrc,
                    RawLength = rawLength
                };
                int[] ready = _bandReady;
                if (ready != null)
                {
                    Volatile.Write(ref ready[bandIndex], 1);
                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref _streamWaiters) > 0 && Volatile.Read(ref _streamWaitingBand) == bandIndex)
                    {
                        lock (_streamGate) Monitor.PulseAll(_streamGate);
                    }
                }
            }
            catch
            {
                if (compact != null && compactCap > 0) _buffers.Return(compact, compactCap);
                throw;
            }
        }

        /// <summary>
        /// Streams the already-encoded bands to <paramref name="filePath"/> while overlapping optional clipboard PNG
        /// HGLOBAL assembly across the entire disk write + close window (still synchronous before return).
        /// On failure or throw, keeps bands and DIB alive until <see cref="Dispose"/> so callers may still invoke
        /// <see cref="TryBuildClipboardHandlesOnSaveSkip"/>.
        /// </summary>
        public bool WriteToFileAndTakeClipboard(string filePath, bool allocClipboardHGlobal,
            out IntPtr pngHGlobal, out int pngByteCount, out IntPtr dibHGlobal, out int dibByteCount)
        {
            pngHGlobal = IntPtr.Zero;
            pngByteCount = 0;
            dibHGlobal = IntPtr.Zero;
            dibByteCount = 0;
            if (!IsCompleted || string.IsNullOrEmpty(filePath)) return false;

            long tsStart = System.Diagnostics.Stopwatch.GetTimestamp();
            int bc = _bandCount;
            Band[] results = _results;

            if (_bandReady != null)
            {
                if (string.Equals(_streamFilePath, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    SignalAndWaitStreamThread(2);
                    IntPtr streamedPngHandle = Interlocked.Exchange(ref _streamClipPngHandle, IntPtr.Zero);

                    Exception streamEx = Volatile.Read(ref _streamFailure);
                    if (streamEx != null)
                    {
                        if (streamedPngHandle != IntPtr.Zero) WindowsClipboard.FreeHGlobal(streamedPngHandle);
                        ExceptionDispatchInfo.Throw(streamEx);
                    }

                    if (_streamFileCompleted)
                    {
                        double streamedClipMs = 0.0;
                        if (!allocClipboardHGlobal)
                        {
                            if (streamedPngHandle != IntPtr.Zero)
                            {
                                WindowsClipboard.FreeHGlobal(streamedPngHandle);
                                streamedPngHandle = IntPtr.Zero;
                            }
                        }
                        else if (streamedPngHandle == IntPtr.Zero)
                        {
                            // Fallback only if StreamWriterLoop's HGLOBAL alloc/grow/shrink failed.
                            long tClipWait0 = System.Diagnostics.Stopwatch.GetTimestamp();
                            long totalStreamSize = ComputeTotalPngFileSize(results, bc);
                            if (totalStreamSize <= int.MaxValue)
                            {
                                int exactBytes = (int)totalStreamSize;
                                IntPtr handle = IntPtr.Zero;
                                bool unlocked = false;
                                try
                                {
                                    handle = WindowsClipboard.AllocLockedHGlobal(exactBytes, out byte* dst);
                                    AssemblePngIntoBuffer(dst, exactBytes, results, bc, _width, _height, alphaChannel: false);
                                    WindowsClipboard.UnlockHGlobal(handle);
                                    unlocked = true;
                                    streamedPngHandle = handle;
                                    handle = IntPtr.Zero;
                                }
                                catch
                                {
                                    if (handle != IntPtr.Zero)
                                    {
                                        if (!unlocked) WindowsClipboard.UnlockHGlobal(handle);
                                        WindowsClipboard.FreeHGlobal(handle);
                                    }
                                    streamedPngHandle = IntPtr.Zero;
                                }
                                streamedClipMs = System.Diagnostics.Stopwatch.GetElapsedTime(tClipWait0, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds;
                            }
                        }

                        if (_liveDibLocked && _liveDibHandle != IntPtr.Zero)
                        {
                            WindowsClipboard.UnlockHGlobal(_liveDibHandle);
                            _liveDibLocked = false;
                        }
                        if (_liveDibHandle != IntPtr.Zero)
                        {
                            dibHGlobal = _liveDibHandle;
                            dibByteCount = _dibTotalBytes;
                            _liveDibHandle = IntPtr.Zero;
                            _liveDibPixelsBase = null;
                        }
                        pngHGlobal = streamedPngHandle;
                        pngByteCount = (int)Math.Min(int.MaxValue, _streamTotalBytes);
                        double workerWaitMs = System.Diagnostics.Stopwatch.GetElapsedTime(tsStart, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds;
                        double remainingWriteMs = Math.Max(0.0, workerWaitMs - streamedClipMs);
                        _streamFileConsumed = true;
                        var profile = new DirectWriteStageProfile(remainingWriteMs, _streamCloseMs, streamedClipMs, bc);
                        LastWriteProfile = profile;
                        LastDirectWriteProfile = profile;
                        return true;
                    }

                    if (streamedPngHandle != IntPtr.Zero) WindowsClipboard.FreeHGlobal(streamedPngHandle);
                }
                else
                {
                    // Caller requested a different path than pre-opened: abort & clean up pre-opened file before sync write.
                    SignalAndWaitStreamThread(1);
                    IntPtr discardedPng = Interlocked.Exchange(ref _streamClipPngHandle, IntPtr.Zero);
                    if (discardedPng != IntPtr.Zero) WindowsClipboard.FreeHGlobal(discardedPng);
                    if (_streamFileCompleted && !string.IsNullOrEmpty(_streamFilePath))
                    {
                        try { if (File.Exists(_streamFilePath)) File.Delete(_streamFilePath); } catch { }
                        _streamFileCompleted = false;
                    }
                }
            }

            long totalFileSize = ComputeTotalPngFileSize(results, bc);

            SafeFileHandle fileHandle = null;
            bool fileCreated = false;
            bool fileCompleted = false;
            byte* ioBuf = null;
            int ioCap = 0;
            int ioPos = 0;
            long diskOffset = 0;
            IntPtr finalizedPngHandle = IntPtr.Zero;
            double clipMs = 0.0;
            ManualResetEventSlim clipDone = null;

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
                fileHandle = OpenDirectFileHandle(filePath, 0L);
                fileCreated = true;

                // All bands are already immutable: overlap clipboard PNG HGLOBAL assembly with disk stream.
                if (allocClipboardHGlobal && totalFileSize <= int.MaxValue)
                {
                    int exactBytes = (int)totalFileSize;
                    ManualResetEventSlim clipEvent = new(false);
                    int w = _width, h = _height;
                    bool queuedClip = false;
                    try
                    {
                        queuedClip = ThreadPool.UnsafeQueueUserWorkItem(_ =>
                        {
                            long tClip0 = System.Diagnostics.Stopwatch.GetTimestamp();
                            IntPtr handle = IntPtr.Zero;
                            bool unlocked = false;
                            try
                            {
                                handle = WindowsClipboard.AllocLockedHGlobal(exactBytes, out byte* dst);
                                AssemblePngIntoBuffer(dst, exactBytes, results, bc, w, h, alphaChannel: false);
                                WindowsClipboard.UnlockHGlobal(handle);
                                unlocked = true;
                                finalizedPngHandle = handle;
                                handle = IntPtr.Zero;
                            }
                            catch
                            {
                                if (handle != IntPtr.Zero)
                                {
                                    if (!unlocked) WindowsClipboard.UnlockHGlobal(handle);
                                    WindowsClipboard.FreeHGlobal(handle);
                                }
                                finalizedPngHandle = IntPtr.Zero;
                            }
                            finally
                            {
                                clipMs = System.Diagnostics.Stopwatch.GetElapsedTime(tClip0, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds;
                                clipEvent.Set();
                            }
                        }, (object)null, preferLocal: false);
                    }
                    catch
                    {
                        queuedClip = false;
                    }

                    if (queuedClip)
                    {
                        clipDone = clipEvent;
                    }
                    else
                    {
                        clipEvent.Dispose();
                    }
                }

                const int IoStageTarget = 524288;
                ioBuf = _buffers.Rent(IoStageTarget, out ioCap);

                WriteToDiskStage(Signature);
                Span<byte> ihdrChunk = stackalloc byte[25];
                BinaryPrimitives.WriteInt32BigEndian(ihdrChunk.Slice(0, 4), 13);
                "IHDR"u8.CopyTo(ihdrChunk.Slice(4, 4));
                WriteIhdrPayload(ihdrChunk.Slice(8, 13), _width, _height, alphaChannel: false);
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

                for (int i = 0; i < bc; i++)
                {
                    if (i == Volatile.Read(ref TestFailDirectWriteAtBand))
                    {
                        FlushIoStage();
                        throw new IOException("Simulated mid-stream direct write error.");
                    }

                    bool appendTrailer = i == bc - 1;
                    Band band = results[i];
                    adler = i == 0 ? band.Adler : AdlerCombine(adler, band.Adler, band.RawLength);
                    int payloadLen = checked(band.Length + (appendTrailer ? 4 : 0));
                    BinaryPrimitives.WriteInt32BigEndian(idatPrefix.Slice(0, 4), payloadLen);
                    WriteToDiskStage(idatPrefix);

                    if (band.Length > 0)
                    {
                        WriteToDiskStage(new ReadOnlySpan<byte>(band.Data + band.Offset, band.Length));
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

                long tsBeforeClose = System.Diagnostics.Stopwatch.GetTimestamp();
                ReadOnlySpan<byte> iendChunk = [0x00, 0x00, 0x00, 0x00, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
                WriteToDiskStage(iendChunk);
                FlushIoStage();
                fileHandle.Dispose();
                fileHandle = null;
                fileCompleted = true;
                long tsAfterClose = System.Diagnostics.Stopwatch.GetTimestamp();

                if (clipDone != null)
                {
                    clipDone.Wait();
                    clipDone.Dispose();
                    clipDone = null;
                }
                else if (allocClipboardHGlobal && totalFileSize <= int.MaxValue)
                {
                    long tClip0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    int exactBytes = (int)totalFileSize;
                    IntPtr handle = IntPtr.Zero;
                    bool unlocked = false;
                    try
                    {
                        handle = WindowsClipboard.AllocLockedHGlobal(exactBytes, out byte* dst);
                        AssemblePngIntoBuffer(dst, exactBytes, results, bc, _width, _height, alphaChannel: false);
                        WindowsClipboard.UnlockHGlobal(handle);
                        unlocked = true;
                        finalizedPngHandle = handle;
                        handle = IntPtr.Zero;
                    }
                    catch
                    {
                        if (handle != IntPtr.Zero)
                        {
                            if (!unlocked) WindowsClipboard.UnlockHGlobal(handle);
                            WindowsClipboard.FreeHGlobal(handle);
                        }
                        finalizedPngHandle = IntPtr.Zero;
                    }
                    clipMs = System.Diagnostics.Stopwatch.GetElapsedTime(tClip0, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds;
                }

                if (_liveDibLocked && _liveDibHandle != IntPtr.Zero)
                {
                    WindowsClipboard.UnlockHGlobal(_liveDibHandle);
                    _liveDibLocked = false;
                }
                if (_liveDibHandle != IntPtr.Zero)
                {
                    dibHGlobal = _liveDibHandle;
                    dibByteCount = _dibTotalBytes;
                    _liveDibHandle = IntPtr.Zero;
                    _liveDibPixelsBase = null;
                }

                pngHGlobal = finalizedPngHandle;
                finalizedPngHandle = IntPtr.Zero;
                pngByteCount = (int)Math.Min(int.MaxValue, totalFileSize);

                double streamMs = System.Diagnostics.Stopwatch.GetElapsedTime(tsStart, tsBeforeClose).TotalMilliseconds;
                double closeMs = System.Diagnostics.Stopwatch.GetElapsedTime(tsBeforeClose, tsAfterClose).TotalMilliseconds;
                var profile = new DirectWriteStageProfile(streamMs, closeMs, clipMs, bc);
                LastWriteProfile = profile;
                LastDirectWriteProfile = profile;
                return true;
            }
            finally
            {
                if (clipDone != null)
                {
                    clipDone.Wait();
                    clipDone.Dispose();
                }
                if (finalizedPngHandle != IntPtr.Zero)
                {
                    WindowsClipboard.FreeHGlobal(finalizedPngHandle);
                }
                if (ioBuf != null)
                {
                    _buffers.Return(ioBuf, ioCap);
                }
                fileHandle?.Dispose();
                if (fileCreated && !fileCompleted)
                {
                    try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
                }
            }
        }

        public bool TryBuildClipboardHandlesOnSaveSkip(out IntPtr pngHGlobal, out int pngByteCount, out IntPtr dibHGlobal, out int dibByteCount)
        {
            pngHGlobal = IntPtr.Zero;
            pngByteCount = 0;
            dibHGlobal = IntPtr.Zero;
            dibByteCount = 0;
            if (!IsCompleted || _liveDibHandle == IntPtr.Zero) return false;

            SignalAndWaitStreamThread(1);
            IntPtr discardedPng = Interlocked.Exchange(ref _streamClipPngHandle, IntPtr.Zero);
            if (discardedPng != IntPtr.Zero) WindowsClipboard.FreeHGlobal(discardedPng);
            if (_streamFileCompleted && !_streamFileConsumed && !string.IsNullOrEmpty(_streamFilePath))
            {
                try { if (File.Exists(_streamFilePath)) File.Delete(_streamFilePath); } catch { }
                _streamFileCompleted = false;
            }

            long totalFileSize = ComputeTotalPngFileSize(_results, _bandCount);
            if (totalFileSize <= 0 || totalFileSize > int.MaxValue) return false;

            int exactBytes = (int)totalFileSize;
            IntPtr handle = IntPtr.Zero;
            bool unlocked = false;
            try
            {
                handle = WindowsClipboard.AllocLockedHGlobal(exactBytes, out byte* dst);
                AssemblePngIntoBuffer(dst, exactBytes, _results, _bandCount, _width, _height, alphaChannel: false);
                WindowsClipboard.UnlockHGlobal(handle);
                unlocked = true;

                if (_liveDibLocked)
                {
                    WindowsClipboard.UnlockHGlobal(_liveDibHandle);
                    _liveDibLocked = false;
                }
                pngHGlobal = handle;
                pngByteCount = exactBytes;
                handle = IntPtr.Zero;
                dibHGlobal = _liveDibHandle;
                dibByteCount = _dibTotalBytes;
                _liveDibHandle = IntPtr.Zero;
                _liveDibPixelsBase = null;
                return true;
            }
            catch
            {
                if (handle != IntPtr.Zero)
                {
                    if (!unlocked) WindowsClipboard.UnlockHGlobal(handle);
                    WindowsClipboard.FreeHGlobal(handle);
                }
                return false;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _state, StateDisposed) != StateActive) return;
            Interlocked.Exchange(ref _cancelled, 1);
            ReleaseColdPrime();
            SettleEarlyDib();
            WaitForColdDibPreFault();
            SignalAndWaitStreamThread(1);
            if (_streamFileCompleted && !_streamFileConsumed && !string.IsNullOrEmpty(_streamFilePath))
            {
                try { if (File.Exists(_streamFilePath)) File.Delete(_streamFilePath); } catch { }
                _streamFileCompleted = false;
            }
            IntPtr leftoverPng = Interlocked.Exchange(ref _streamClipPngHandle, IntPtr.Zero);
            if (leftoverPng != IntPtr.Zero) WindowsClipboard.FreeHGlobal(leftoverPng);
            ClearCursorOverlay();

            IntPtr unconsumedEarlyH = IntPtr.Zero;
            bool unconsumedEarlyLocked = false;
            bool earlyAllocated;
            lock (_earlyGate)
            {
                earlyAllocated = _earlyDibAllocated;
                if (_earlyDibState == EarlyDibReady)
                {
                    unconsumedEarlyH = _earlyDibHandle;
                    unconsumedEarlyLocked = _earlyDibLocked;
                    _earlyDibHandle = IntPtr.Zero;
                    _earlyDibPixelsBase = null;
                    _earlyDibLocked = false;
                    _earlyDibState = EarlyDibAbandoned;
                    Monitor.PulseAll(_earlyGate);
                }
            }
            if (unconsumedEarlyH != IntPtr.Zero)
            {
                if (unconsumedEarlyLocked) WindowsClipboard.UnlockHGlobal(unconsumedEarlyH);
                WindowsClipboard.FreeHGlobal(unconsumedEarlyH);
            }
            if (earlyAllocated && !_begun)
            {
                Volatile.Write(ref s_earlyDibRefused, 1);
            }

            if (_liveDibLocked && _liveDibHandle != IntPtr.Zero)
            {
                WindowsClipboard.UnlockHGlobal(_liveDibHandle);
                _liveDibLocked = false;
            }
            if (_liveDibHandle != IntPtr.Zero)
            {
                if (_begun && Volatile.Read(ref _dibFaultCompleted) != 0)
                {
                    WindowsClipboard.ReturnUnusedOrFreeDibHGlobal(_liveDibHandle, _dibTotalBytes, _dibCacheEpoch);
                }
                else
                {
                    WindowsClipboard.FreeHGlobal(_liveDibHandle);
                }
                _liveDibHandle = IntPtr.Zero;
            }
            _liveDibPixelsBase = null;
            _compactArena?.Dispose();
            _compactArena = null;
            if (_results != null && _buffers != null)
            {
                _buffers.ReturnBatch(_results);
                _results = null;
            }
        }
    }

    private static void TryAllocAndLockDibHeader(int width, int height,
        out IntPtr liveDibHandle, out byte* liveDibPixelsBase, out bool liveDibLocked, out int dibStride, out int dibTotalBytes) =>
        TryAllocAndLockDibHeader(width, height, out liveDibHandle, out liveDibPixelsBase, out liveDibLocked, out _, out _, out dibStride, out dibTotalBytes);

    private static void TryAllocAndLockDibHeader(int width, int height,
        out IntPtr liveDibHandle, out byte* liveDibPixelsBase, out bool liveDibLocked, out bool dibIsKnownZeroed, out bool dibAlreadyPreFaulted, out int dibStride, out int dibTotalBytes)
    {
        const int dibHeaderSize = 40;
        liveDibHandle = IntPtr.Zero;
        liveDibPixelsBase = null;
        liveDibLocked = false;
        dibIsKnownZeroed = false;
        dibAlreadyPreFaulted = false;
        dibStride = 0;
        dibTotalBytes = 0;
        long dibStrideLong = (((long)width * 3L) + 3L) / 4L * 4L;
        long dibPixelSizeLong = dibStrideLong * height;
        long dibTotalBytesLong = dibHeaderSize + dibPixelSizeLong;
        if (dibTotalBytesLong > int.MaxValue) return;

        dibStride = (int)dibStrideLong;
        int dibPixelSize = (int)dibPixelSizeLong;
        dibTotalBytes = (int)dibTotalBytesLong;
        IntPtr handle = WindowsClipboard.TakeOrAllocDibHGlobal(dibTotalBytes, out bool knownZeroed, out bool preFaulted);
        if (handle == IntPtr.Zero) return;

        IntPtr dibLockedPtr = NativeMethods.GlobalLock(handle);
        if (dibLockedPtr != IntPtr.Zero)
        {
            liveDibHandle = handle;
            liveDibLocked = true;
            dibIsKnownZeroed = knownZeroed;
            dibAlreadyPreFaulted = preFaulted;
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
            WindowsClipboard.FreeHGlobal(handle);
        }
    }

    internal sealed class NativeBufferPool
    {
        private const int MinBucketShift = 12; // 4 KB
        private const int MaxBucketShift = 26; // 64 MB
        private const int BucketCount = MaxBucketShift - MinBucketShift + 1;
        private const int MaxPerBucket = 200;
        private const long MaxPooledBytes = 40L * 1024 * 1024; // Hard 40 MB ceiling across all buckets between idle trims

        private readonly object _sync = new();
        private readonly IntPtr[][] _buckets = new IntPtr[BucketCount][];
        private readonly int[] _bucketCounts = new int[BucketCount];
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
                    int cnt = _bucketCounts[idx];
                    if (cnt > 0)
                    {
                        cnt--;
                        _bucketCounts[idx] = cnt;
                        IntPtr[] bucket = _buckets[idx];
                        IntPtr p = bucket[cnt];
                        bucket[cnt] = IntPtr.Zero;
                        _pooledBytes -= capacity;
                        return (byte*)p;
                    }
                }
            }

            return (byte*)NativeMemory.Alloc((nuint)capacity);
        }

        public void Return(byte* ptr, int capacity)
        {
            if (ptr == null || capacity <= 0) return;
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
                    int cnt = _bucketCounts[idx];
                    if (cnt < MaxPerBucket)
                    {
                        IntPtr[] bucket = _buckets[idx] ??= new IntPtr[MaxPerBucket];
                        bucket[cnt] = (IntPtr)ptr;
                        _bucketCounts[idx] = cnt + 1;
                        _pooledBytes += capacity;
                        return;
                    }
                }
            }

            NativeMemory.Free(ptr);
        }

        public void ReturnBatch(Band[] results)
        {
            List<IntPtr> overflow = null;
            lock (_sync)
            {
                for (int i = 0; i < results.Length; i++)
                {
                    byte* ptr = results[i].Data;
                    if (ptr == null) continue;
                    int capacity = results[i].DataCapacity;
                    if (capacity <= 0) continue;
                    int shift = BitOperations.Log2((uint)Math.Max(1, capacity));
                    if (!_retired && (1 << shift) == capacity && shift >= MinBucketShift && shift <= MaxBucketShift &&
                        _pooledBytes + capacity <= MaxPooledBytes)
                    {
                        int idx = shift - MinBucketShift;
                        int cnt = _bucketCounts[idx];
                        if (cnt < MaxPerBucket)
                        {
                            IntPtr[] bucket = _buckets[idx] ??= new IntPtr[MaxPerBucket];
                            bucket[cnt] = (IntPtr)ptr;
                            _bucketCounts[idx] = cnt + 1;
                            _pooledBytes += capacity;
                            continue;
                        }
                    }
                    (overflow ??= new List<IntPtr>(8)).Add((IntPtr)ptr);
                }
            }

            if (overflow != null)
            {
                for (int i = 0; i < overflow.Count; i++)
                {
                    NativeMemory.Free((void*)overflow[i]);
                }
            }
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
                    int cnt = _bucketCounts[i];
                    if (cnt > 0)
                    {
                        IntPtr[] bucket = _buckets[i];
                        toFree ??= new List<IntPtr>(32);
                        for (int j = 0; j < cnt; j++)
                        {
                            toFree.Add(bucket[j]);
                        }
                        _bucketCounts[i] = 0;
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
        WriteOpaque(ms, ptr, (long)h * rowBytes, rowBytes, w, h, true, FastPngFilter.Adaptive, 2, bands: 2, alphaChannel: false);
        ms.SetLength(0);
        WriteOpaque(ms, ptr, (long)h * rowBytes, rowBytes, w, h, true, FastPngFilter.Adaptive, 2, bands: 2, alphaChannel: true);
        ms.SetLength(0);
        WriteOpaque(ms, ptr, (long)h * rowBytes, rowBytes, w, h, true, FastPngFilter.Sub, 2, bands: 2, alphaChannel: false);
        ms.SetLength(0);
        WriteOpaque(ms, ptr, (long)h * rowBytes, rowBytes, w, h, true, FastPngFilter.Sub, 1, bands: 1, alphaChannel: false);

        // Also warm fused RGB+DIB24 AVX2 kernel and PCLMULQDQ CRC-32 (>= 64 B path) without touching disk.
        byte* warmRgb = stackalloc byte[w * 3 + 64];
        byte* warmDib = stackalloc byte[w * 3 + 64];
        ToFileOrderAndDib24(ptr, warmRgb, warmDib, w, blueFirst: true);
        _ = Crc(IdatTypeCrc, new ReadOnlySpan<byte>(warmRgb, w * 3));

        if (OperatingSystem.IsWindows())
        {
            IntPtr hDib = SkiaImageHelpers.TryCreateOpaqueDibHGlobal(bmp, knownOpaque: true, out _);
            if (hDib != IntPtr.Zero) WindowsClipboard.FreeHGlobal(hDib);

            // Warm DirectRingSession R2R/metadata path inertly in memory (no disk touch) with >= 384 KB
            // (512x256 -> 4 bands x 2 passes = 8 band calls across mixed gradient + flat rows) so R2R metadata,
            // DirectRingSession/FastDeflateEncoder static constructors, and SIMD helper stubs warm up during
            // background startup rather than on the first cold capture.
            const int rw = 512, rh = 256;
            using SkiaSharp.SKBitmap ringBmp = new(new SkiaSharp.SKImageInfo(rw, rh, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
            byte* rPtr = (byte*)ringBmp.GetPixels();
            int rRowBytes = ringBmp.RowBytes;
            for (int y = 0; y < rh; y++)
            {
                byte* row = rPtr + (long)y * rRowBytes;
                if (y >= 160 && y < 224)
                {
                    NativeMemory.Clear(row, (nuint)rRowBytes);
                    continue;
                }
                for (int x = 0; x < rw; x++)
                {
                    int o = x * 4;
                    if ((x & 63) < 24)
                    {
                        row[o] = 42;
                        row[o + 1] = 84;
                        row[o + 2] = 126;
                        row[o + 3] = 255;
                    }
                    else
                    {
                        row[o] = (byte)((x * 3 + y * 7) & 0xFF);
                        row[o + 1] = (byte)((x * 5 + y * 11) & 0xFF);
                        row[o + 2] = (byte)((x * 13 + y * 3) & 0xFF);
                        row[o + 3] = 255;
                    }
                }
            }
            PixelRect[] mons = [new PixelRect(4, 0, rw - 4, rh)];
            for (int pass = 0; pass < 2; pass++)
            {
                using DirectRingSession ringWarm = new(FastPngFilter.Adaptive, 2, allocDibHGlobal: pass == 0);
                if (ringWarm.TryBeginWithLayout(rw, rh, mons, out int[] rBands, out _, out _))
                {
                    int rbc = rBands.Length - 1;
                    object ws = null;
                    try
                    {
                        for (int b = 0; b < rbc; b++)
                        {
                            ringWarm.EncodeBandFromRingSlot(b, (IntPtr)rPtr, rRowBytes, 0, rh, mons, ref ws);
                        }
                    }
                    finally
                    {
                        if (ws != null) ringWarm.ReturnWorkerState(ws);
                    }
                    if (pass == 0)
                    {
                        ringWarm.MarkCompleted();
                    }
                }
            }
            GC.KeepAlive(ringBmp);
        }

        GC.KeepAlive(bmp);
        ReleaseBuffers();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanUseFastDeflate(int level) => BitConverter.IsLittleEndian && level is 1 or 2;

    private static int ComputeBandCount(long rawSize, int stride, int height, int level, int requestedBands)
    {
        int maxWorkers = GetEffectiveProcessorCount();
        int bandCount;
        if (requestedBands > 0)
        {
            bandCount = Math.Min(requestedBands, height);
        }
        else if (rawSize < SmallImageBytes)
        {
            bandCount = 1;
        }
        else if (CanUseFastDeflate(level))
        {
            // FastDeflateEncoder keeps per-worker scratch L2-resident (64 KB hash, 128 KB initial seqs). Target
            // <= 240 KB bands so each band fits in a single 256 KB DEFLATE block AND inside the 256 KB
            // NativeBufferPool bucket (halving pool commit vs 512 KB). Allow up to 192 bands on 16-core E-core
            // affinity (maxWorkers * 12) so 5124x2520 stays at 164 single-block bands instead of 96 double-block
            // 512 KB bands, with zero PNG byte-size change vs 32-thread machines.
            int targetBandBytes = rawSize >= 4L * 1024 * 1024 ? 232 * 1024 : 240 * 1024;
            int maxBands = rawSize >= 16L * 1024 * 1024 ? Math.Min(maxWorkers * 12, 192)
                : rawSize >= 4L * 1024 * 1024 ? Math.Min(maxWorkers * 2, 64)
                : Math.Min(maxWorkers, 8);
            bandCount = checked((int)Math.Clamp((rawSize + targetBandBytes - 1) / targetBandBytes, 1, Math.Min(maxBands, height)));
        }
        else
        {
            int wanted = rawSize >= 4L * 1024 * 1024 ? Math.Min(maxWorkers + (maxWorkers >> 2), 40) : maxWorkers;
            bandCount = checked((int)Math.Clamp(rawSize / MinBandBytes, 1, Math.Min(wanted, height)));
        }

        // Keep each deflate result and its IDAT framing within managed array limits.
        int maxBandRows = Math.Max(1, (1 << 29) / (stride + 1));
        bandCount = Math.Max(bandCount, (height + maxBandRows - 1) / maxBandRows);
        return Math.Min(bandCount, height);
    }

    private static SafeFileHandle OpenDirectFileHandle(string filePath, long preallocationSize = 0)
    {
        try
        {
            return OpenWithOptionalPrealloc(filePath, preallocationSize);
        }
        catch (DirectoryNotFoundException)
        {
            FileHelpers.CreateDirectoryFromFilePath(filePath);
            return OpenWithOptionalPrealloc(filePath, preallocationSize);
        }
    }

    private static SafeFileHandle OpenWithOptionalPrealloc(string filePath, long preallocationSize)
    {
        try
        {
            return File.OpenHandle(filePath, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.SequentialScan, preallocationSize);
        }
        catch (NotSupportedException) when (preallocationSize > 0)
        {
            return File.OpenHandle(filePath, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.SequentialScan, 0);
        }
        catch (IOException ex) when (preallocationSize > 0 && ex is not DirectoryNotFoundException && (ex.HResult & 0xFFFF) is not (0x20 or 0x21))
        {
            return File.OpenHandle(filePath, FileMode.Create, FileAccess.Write, FileShare.Read, FileOptions.SequentialScan, 0);
        }
    }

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
        int bandCount = ComputeBandCount(rawSize, stride, height, level, bands);

        // The second byte names the level as zlib does: fastest, fast, default, best.
        byte zlibFlags = level < 2 ? (byte)0x01 : level < 6 ? (byte)0x5E : level == 6 ? (byte)0x9C : (byte)0xDA;

        NativeBufferPool buffers = Volatile.Read(ref pool);
        Band[] results = new Band[bandCount];
        try
        {
            if (bandCount == 1)
            {
                WorkerContextPool cp = Volatile.Read(ref workerContexts);
                WorkerBandContext ctx = cp.Rent(buffers);
                try
                {
                    results[0] = EncodeBand(buffers, ctx, pixels, rowBytes, width, height, bpp, 0, height, blueFirst, filter, level, strategy,
                        first: true, last: true, zlibFlags, null, 0);
                }
                finally
                {
                    cp.Return(ctx);
                }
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
            buffers.ReturnBatch(results);
        }
    }

    /// <summary>
    /// Zero-LOH direct PNG writer for local screenshot saves: streams multi-band encoded PNG chunks through a pooled
    /// 512 KB native staging buffer directly into a <see cref="SafeFileHandle"/> via <see cref="RandomAccess.Write(SafeFileHandle, ReadOnlySpan{byte}, long)"/>
    /// while fusing 24-bpp bottom-up <c>CF_DIB</c> conversion into a pre-faulted <c>GMEM_MOVEABLE</c> handle, then
    /// assembles the exact-size clipboard PNG <c>GMEM_MOVEABLE</c> handle in parallel when requested.
    /// </summary>
    internal static int TestFailDirectWriteAtBand = -1;

    internal static bool WriteOpaqueDirectToFile(string filePath, byte* pixels, long byteCount, int rowBytes, int width, int height,
        bool blueFirst, FastPngFilter filter, int level, bool alphaChannel, bool allocClipboardHGlobal, bool allocDibHGlobal,
        out IntPtr pngHGlobal, out int pngByteCount, out IntPtr dibHGlobal, out int dibByteCount)
    {
        return WriteOpaqueDirectToFileProgressive(filePath, pixels, byteCount, rowBytes, width, height,
            blueFirst, filter, level, alphaChannel, allocClipboardHGlobal, allocDibHGlobal,
            out pngHGlobal, out pngByteCount, out dibHGlobal, out dibByteCount, preEncoded: null);
    }

    internal static bool WriteOpaqueDirectToFileProgressive(string filePath, byte* pixels, long byteCount, int rowBytes, int width, int height,
        bool blueFirst, FastPngFilter filter, int level, bool alphaChannel, bool allocClipboardHGlobal, bool allocDibHGlobal,
        out IntPtr pngHGlobal, out int pngByteCount, out IntPtr dibHGlobal, out int dibByteCount,
        ProgressiveSession preEncoded)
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
        int bandCount = ComputeBandCount(rawSize, stride, height, level, requestedBands: 0);
        byte zlibFlags = level < 2 ? (byte)0x01 : level < 6 ? (byte)0x5E : level == 6 ? (byte)0x9C : (byte)0xDA;

        NativeBufferPool buffers = null;
        WorkerContextPool ctxPool = null;
        Band[] results = null;
        int[] bandClaimed = null;
        int[] adoptedReady = null;
        IntPtr liveDibHandle = IntPtr.Zero;
        byte* liveDibPixelsBase = null;
        bool liveDibLocked = false;
        int dibStride = 0;
        int dibTotalBytes = 0;

        bool adopted = preEncoded != null && bandCount > 1 && preEncoded.TryAdopt(
            pixels, rowBytes, width, height, blueFirst, filter, level, alphaChannel, allocDibHGlobal, bandCount,
            out buffers, out ctxPool, out results, out bandClaimed, out adoptedReady,
            out liveDibHandle, out liveDibPixelsBase, out liveDibLocked, out dibStride, out dibTotalBytes);

        if (!adopted)
        {
            preEncoded?.CancelAndWait();
            if (allocDibHGlobal)
            {
                TryAllocAndLockDibHeader(width, height, out liveDibHandle, out liveDibPixelsBase, out liveDibLocked, out dibStride, out dibTotalBytes);
            }
            buffers = Volatile.Read(ref pool);
            ctxPool = Volatile.Read(ref workerContexts);
            results = new Band[bandCount];
        }
        ProgressiveSession liveSession = adopted ? preEncoded : null;
        bool liveWorkersCleared = liveSession == null;

        long tsWriteStart = System.Diagnostics.Stopwatch.GetTimestamp();
        SafeFileHandle fileHandle = null;
        bool fileCreated = false;
        bool fileCompleted = false;

        try
        {
            if (bandCount == 1)
            {
                WorkerBandContext singleCtx = ctxPool.Rent(buffers);
                try
                {
                    results[0] = EncodeBand(buffers, singleCtx, pixels, rowBytes, width, height, bpp, 0, height, blueFirst, filter, level, strategy,
                        first: true, last: true, zlibFlags, liveDibPixelsBase, dibStride);
                }
                finally
                {
                    ctxPool.Return(singleCtx);
                }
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
                            using (SafeFileHandle singleHandle = OpenDirectFileHandle(filePath))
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
                    using (SafeFileHandle singleHandle = OpenDirectFileHandle(filePath))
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

            // Multi-band streaming pipeline: when a ProgressiveSession is adopted, share its Gate, ActiveWorkers,
            // NextScanBand, WaitingForBand, and Failure directly with already-running DXGI readback workers so zero
            // sleep/wake barrier occurs between GPU readback and PNG file streaming.
            int[] bandReady = adoptedReady ?? new int[bandCount];
            int remainingBands = bandCount;
            if (bandClaimed != null)
            {
                remainingBands = 0;
                for (int b = 0; b < bandCount; b++)
                {
                    if (Volatile.Read(ref bandClaimed[b]) == 0) remainingBands++;
                }
            }
            int localNext = -1;
            int localActiveHelpers = 0;
            int localWaitingForBand = 0;
            int localGateWaiters = 0;
            Exception localFailure = null;
            object gate = liveSession != null ? liveSession.Gate : new object();
            CompactArena compactArena = allocClipboardHGlobal ? new CompactArena(buffers) : null;
            IntPtr dibPixelsPtrInt = (IntPtr)liveDibPixelsBase;
            int dibRowStride = dibStride;

            int NextBandIndex() => liveSession != null ? Interlocked.Increment(ref liveSession.NextScanBand) : Interlocked.Increment(ref localNext);
            int PeekNextBandIndex() => liveSession != null ? Volatile.Read(ref liveSession.NextScanBand) : Volatile.Read(ref localNext);
            void StopAllBands()
            {
                if (liveSession != null)
                {
                    Interlocked.Exchange(ref liveSession.Cancelled, 1);
                    Interlocked.Exchange(ref liveSession.NextScanBand, bandCount);
                }
                else
                {
                    Interlocked.Exchange(ref localNext, bandCount);
                }
            }
            Exception ReadFailure() => liveSession != null ? Volatile.Read(ref liveSession.Failure) : Volatile.Read(ref localFailure);
            void RecordFailure(Exception e)
            {
                if (liveSession != null)
                {
                    Interlocked.CompareExchange(ref liveSession.Failure, e, null);
                    Interlocked.Exchange(ref liveSession.Cancelled, 1);
                    Interlocked.Exchange(ref liveSession.NextScanBand, bandCount);
                }
                else
                {
                    Interlocked.CompareExchange(ref localFailure, e, null);
                    Interlocked.Exchange(ref localNext, bandCount);
                }
            }
            int ReadActiveHelpers() => liveSession != null ? Volatile.Read(ref liveSession.ActiveWorkers) : Volatile.Read(ref localActiveHelpers);
            void SetWaitingBand(int i)
            {
                if (liveSession != null) Interlocked.Exchange(ref liveSession.WaitingForBand, i);
                else Interlocked.Exchange(ref localWaitingForBand, i);
            }
            int ReadWaitingBand() => liveSession != null ? Volatile.Read(ref liveSession.WaitingForBand) : Volatile.Read(ref localWaitingForBand);
            int ReadGateWaiters() => liveSession != null ? Volatile.Read(ref liveSession.GateWaiters) : Volatile.Read(ref localGateWaiters);
            void EnterGateWaiter()
            {
                if (liveSession != null) Interlocked.Increment(ref liveSession.GateWaiters);
                else Interlocked.Increment(ref localGateWaiters);
            }
            void ExitGateWaiter()
            {
                if (liveSession != null) Interlocked.Decrement(ref liveSession.GateWaiters);
                else Interlocked.Decrement(ref localGateWaiters);
            }

            void BandWorker()
            {
                WorkerBandContext workerCtx = null;
                CompactCursor workerCursor = default;
                try
                {
                    int index;
                    while ((index = NextBandIndex()) < bandCount)
                    {
                        if (ReadFailure() != null) break;
                        if (bandClaimed != null && Interlocked.CompareExchange(ref bandClaimed[index], 1, 0) != 0)
                        {
                            continue;
                        }
                        workerCtx ??= ctxPool.Rent(buffers);
                        try
                        {
                            int first = checked((int)((long)height * index / bandCount));
                            int end = checked((int)((long)height * (index + 1) / bandCount));
                            results[index] = EncodeBand(buffers, workerCtx, pixels, rowBytes, width, height, bpp, first, end, blueFirst, filter, level, strategy,
                                first: index == 0, last: index == bandCount - 1, zlibFlags, (byte*)dibPixelsPtrInt, dibRowStride, compactArena, &workerCursor);
                            Interlocked.Exchange(ref bandReady[index], 1);
                            if (index <= ReadWaitingBand() && ReadGateWaiters() > 0)
                            {
                                lock (gate) Monitor.PulseAll(gate);
                            }
                        }
                        catch (Exception e)
                        {
                            RecordFailure(e);
                            lock (gate) Monitor.PulseAll(gate);
                        }
                    }
                }
                finally
                {
                    // Signal exit BEFORE returning private scratch context so caller never waits on pool lock traffic
                    // once every worker has finished touching pixels, results[], and dibPixelsBase.
                    if (liveSession != null)
                    {
                        liveSession.ExitWorker();
                    }
                    else if (Interlocked.Decrement(ref localActiveHelpers) == 0)
                    {
                        lock (gate) Monitor.PulseAll(gate);
                    }
                    if (workerCtx != null)
                    {
                        ctxPool.Return(workerCtx);
                    }
                }
            }

            WorkerBandContext callerCtx = null;
            CompactCursor* callerCursor = stackalloc CompactCursor[1];
            callerCursor[0] = default;
            void WaitBandReady(int i)
            {
                SetWaitingBand(i);
                if (Volatile.Read(ref bandReady[i]) != 0 || ReadFailure() != null) return;

                // Calling thread actively steals unassigned bands while waiting for band i, keeping an extra hot P-core busy
                // and returning immediately between bands so ready sequential bands still stream to disk without stalling.
                while (Volatile.Read(ref bandReady[i]) == 0 && ReadFailure() == null)
                {
                    if (PeekNextBandIndex() < bandCount - 1)
                    {
                        int steal = NextBandIndex();
                        if (steal < bandCount)
                        {
                            if (bandClaimed != null && Interlocked.CompareExchange(ref bandClaimed[steal], 1, 0) != 0)
                            {
                                continue;
                            }
                            callerCtx ??= ctxPool.Rent(buffers);
                            int first = checked((int)((long)height * steal / bandCount));
                            int end = checked((int)((long)height * (steal + 1) / bandCount));
                            results[steal] = EncodeBand(buffers, callerCtx, pixels, rowBytes, width, height, bpp, first, end, blueFirst, filter, level, strategy,
                                first: steal == 0, last: steal == bandCount - 1, zlibFlags, (byte*)dibPixelsPtrInt, dibRowStride, compactArena, callerCursor);
                            Interlocked.Exchange(ref bandReady[steal], 1);
                            continue;
                        }
                    }

                    for (int spin = 0; spin < 48; spin++)
                    {
                        if (Volatile.Read(ref bandReady[i]) != 0 || ReadFailure() != null) return;
                        Thread.SpinWait(16);
                    }

                    if (Volatile.Read(ref bandReady[i]) != 0 || ReadFailure() != null) return;

                    if (ReadActiveHelpers() == 0)
                    {
                        int steal = NextBandIndex();
                        if (steal < bandCount)
                        {
                            if (bandClaimed != null && Interlocked.CompareExchange(ref bandClaimed[steal], 1, 0) != 0)
                            {
                                continue;
                            }
                            callerCtx ??= ctxPool.Rent(buffers);
                            int first = checked((int)((long)height * steal / bandCount));
                            int end = checked((int)((long)height * (steal + 1) / bandCount));
                            results[steal] = EncodeBand(buffers, callerCtx, pixels, rowBytes, width, height, bpp, first, end, blueFirst, filter, level, strategy,
                                first: steal == 0, last: steal == bandCount - 1, zlibFlags, (byte*)dibPixelsPtrInt, dibRowStride, compactArena, callerCursor);
                            Interlocked.Exchange(ref bandReady[steal], 1);
                            continue;
                        }
                        // Also handle a single un-claimed invalidated band (e.g., cursor invalidated band < NextScanBand).
                        if (bandClaimed != null && Interlocked.CompareExchange(ref bandClaimed[i], 1, 0) == 0)
                        {
                            callerCtx ??= ctxPool.Rent(buffers);
                            int first = checked((int)((long)height * i / bandCount));
                            int end = checked((int)((long)height * (i + 1) / bandCount));
                            results[i] = EncodeBand(buffers, callerCtx, pixels, rowBytes, width, height, bpp, first, end, blueFirst, filter, level, strategy,
                                first: i == 0, last: i == bandCount - 1, zlibFlags, (byte*)dibPixelsPtrInt, dibRowStride, compactArena, callerCursor);
                            Interlocked.Exchange(ref bandReady[i], 1);
                            return;
                        }
                        if (Volatile.Read(ref bandReady[i]) == 0)
                        {
                            throw new InvalidOperationException("PNG worker exited before completing band " + i);
                        }
                        break;
                    }

                    lock (gate)
                    {
                        EnterGateWaiter();
                        try
                        {
                            if (Volatile.Read(ref bandReady[i]) == 0 &&
                                ReadFailure() == null &&
                                ReadActiveHelpers() > 0)
                            {
                                Monitor.Wait(gate, 5);
                            }
                        }
                        finally
                        {
                            ExitGateWaiter();
                        }
                    }
                }
            }

            int effProcs = GetEffectiveProcessorCount();
            int desiredHelpers = remainingBands == 0 ? 0 : Math.Min(remainingBands, Math.Max(2, effProcs - 1));
            int alreadyRunning = liveSession != null ? Volatile.Read(ref liveSession.ActiveWorkers) : 0;
            int helperTargets = Math.Max(0, desiredHelpers - alreadyRunning);
            Action workerDelegate = BandWorker;
            const int IoStageTarget = 524288;
            byte* ioBuf = null;
            int ioCap = 0;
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
                    if (liveSession != null)
                    {
                        if (!liveSession.TryEnterWorker()) break;
                    }
                    else
                    {
                        Interlocked.Increment(ref localActiveHelpers);
                    }
                    if (!ThreadPool.UnsafeQueueUserWorkItem(static state => state(), workerDelegate, preferLocal: false))
                    {
                        if (liveSession != null) liveSession.ExitWorker();
                        else Interlocked.Decrement(ref localActiveHelpers);
                        break;
                    }
                }

                if (remainingBands > 0 && ReadActiveHelpers() == 0)
                {
                    if (liveSession != null)
                    {
                        if (liveSession.TryEnterWorker()) BandWorker();
                    }
                    else
                    {
                        Interlocked.Increment(ref localActiveHelpers);
                        BandWorker();
                    }
                }

                ioBuf = buffers.Rent(IoStageTarget, out ioCap);

                // Avoid oversized preallocation (rawSize / 4 = 9.24 MiB) which forces SetFileInformationByHandle on open
                // and NTFS excess-cluster truncation during CloseHandle for typical 1.5-6.5 MB desktop PNGs.
                fileHandle = OpenDirectFileHandle(filePath, 0L);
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
                    if (ReadFailure() != null) break;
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
                    if (!allocClipboardHGlobal && band.Data != null)
                    {
                        // Recycle already-faulted compact band buffers mid-capture on disk-only saves; keep band.Length
                        // intact for ComputeTotalPngFileSize on the final band.
                        buffers.Return(band.Data, band.DataCapacity);
                        results[i].Data = null;
                        results[i].DataCapacity = 0;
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

                if (ReadFailure() == null)
                {
                    // All bands 0..bandCount-1 are now immutable; overlap clipboard PNG HGLOBAL assembly with final
                    // IEND tail flush + SafeFileHandle.Dispose() while still finishing both synchronously before return.
                    IntPtr finalizedPngHandle = IntPtr.Zero;
                    double clipMs = 0.0;
                    ManualResetEventSlim clipDone = null;
                    if (allocClipboardHGlobal && totalFileSize <= int.MaxValue)
                    {
                        int exactBytes = (int)totalFileSize;
                        clipDone = new ManualResetEventSlim(false);
                        bool queuedClip = ThreadPool.UnsafeQueueUserWorkItem(_ =>
                        {
                            long tClip0 = System.Diagnostics.Stopwatch.GetTimestamp();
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
                                if (handle != IntPtr.Zero)
                                {
                                    if (!unlocked) WindowsClipboard.UnlockHGlobal(handle);
                                    WindowsClipboard.FreeHGlobal(handle);
                                }
                                finalizedPngHandle = IntPtr.Zero;
                            }
                            finally
                            {
                                clipMs = System.Diagnostics.Stopwatch.GetElapsedTime(tClip0, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds;
                                clipDone.Set();
                            }
                        }, (object)null, preferLocal: false);

                        if (!queuedClip)
                        {
                            clipDone.Dispose();
                            clipDone = null;
                        }
                    }

                    long tsBeforeDiskClose = System.Diagnostics.Stopwatch.GetTimestamp();
                    long tsAfterDiskClose = tsBeforeDiskClose;
                    try
                    {
                        ReadOnlySpan<byte> iendChunk = [0x00, 0x00, 0x00, 0x00, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
                        WriteToDiskStage(iendChunk);
                        FlushIoStage();
                        fileHandle.Dispose();
                        fileHandle = null;
                        fileCompleted = true;
                        tsAfterDiskClose = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                    finally
                    {
                        if (clipDone != null)
                        {
                            clipDone.Wait();
                            clipDone.Dispose();
                            if (!fileCompleted && finalizedPngHandle != IntPtr.Zero)
                            {
                                WindowsClipboard.FreeHGlobal(finalizedPngHandle);
                                finalizedPngHandle = IntPtr.Zero;
                            }
                        }
                    }

                    if (allocClipboardHGlobal && clipDone == null && totalFileSize <= int.MaxValue)
                    {
                        long tClip0 = System.Diagnostics.Stopwatch.GetTimestamp();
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
                if (callerCtx != null) ctxPool.Return(callerCtx);
                if (ioBuf != null) buffers.Return(ioBuf, ioCap);
                if (!fileCompleted)
                {
                    // Stop remaining worker threads immediately instead of encoding the rest of the image on I/O failure.
                    StopAllBands();
                }

                lock (gate)
                {
                    while (ReadActiveHelpers() != 0)
                    {
                        Monitor.Wait(gate);
                    }
                }
                liveSession?.ClearAfterWorkersExited();
                liveWorkersCleared = true;
                compactArena?.Dispose();

                // Unlock CF_DIB only AFTER every worker has exited.
                if (liveDibLocked && liveDibHandle != IntPtr.Zero)
                {
                    WindowsClipboard.UnlockHGlobal(liveDibHandle);
                    liveDibLocked = false;
                }
            }

            Exception finalFailure = ReadFailure();
            if (finalFailure != null) ExceptionDispatchInfo.Throw(finalFailure);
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
            // Ensure any already-running continuous ProgressiveSession workers exit BEFORE freeing/unlocking
            // liveDibHandle or returning results[] (e.g. if an allocation throws between TryAdopt and inner try).
            if (!liveWorkersCleared && liveSession != null)
            {
                liveSession.CancelAndWait();
                liveSession.ClearAfterWorkersExited();
                liveWorkersCleared = true;
            }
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
            buffers.ReturnBatch(results);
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
            int idatStart = pos;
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
            int totalIdatBytes = pos - idatStart;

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

            // Partition into byte-balanced chunks (2x workers, up to 16) with dynamic work-stealing so dense
            // desktop bands do not serialize one worker while another copies sparse black dead-zone bands.
            int sliceCount = Math.Min(bandCount, Math.Clamp(GetEffectiveProcessorCount() >> 1, 4, 8));
            int chunkCount = Math.Min(bandCount, sliceCount * 2);
            int[] chunkBounds = new int[chunkCount + 1];
            chunkBounds[0] = 0;
            int scanBand = 0;
            for (int c = 1; c < chunkCount; c++)
            {
                int targetPos = idatStart + (int)((long)totalIdatBytes * c / chunkCount);
                while (scanBand < bandCount && bandOffsets[scanBand] < targetPos) scanBand++;
                chunkBounds[c] = scanBand;
            }
            chunkBounds[chunkCount] = bandCount;

            IntPtr dstPtrInt = (IntPtr)dst;
            int nextChunk = -1;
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
                bool RunNextChunk()
                {
                    int c = Interlocked.Increment(ref nextChunk);
                    if (c >= chunkCount) return false;
                    int sb = chunkBounds[c];
                    int eb = chunkBounds[c + 1];
                    if (sb < eb)
                    {
                        try
                        {
                            CopyBandRange(sb, eb);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref sliceError, ex, null);
                        }
                    }
                    return true;
                }

                Action sliceWorker = () =>
                {
                    try
                    {
                        while (RunNextChunk()) { }
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref pendingSlices) == 0)
                        {
                            lock (sliceGate) Monitor.Pulse(sliceGate);
                        }
                    }
                };

                for (int s = 1; s < sliceCount; s++)
                {
                    Interlocked.Increment(ref pendingSlices);
                    bool queued = false;
                    try
                    {
                        queued = ThreadPool.UnsafeQueueUserWorkItem(static fn => fn(), sliceWorker, preferLocal: false);
                    }
                    catch
                    {
                        Interlocked.Decrement(ref pendingSlices);
                        throw;
                    }
                    if (!queued)
                    {
                        Interlocked.Decrement(ref pendingSlices);
                        break;
                    }
                }

                while (RunNextChunk()) { }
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

        WorkerContextPool cp = Volatile.Read(ref workerContexts);
        void Work()
        {
            WorkerBandContext workerCtx = cp.Rent(buffers);
            try
            {
                int index;
                while ((index = Interlocked.Increment(ref next)) < bandCount)
                {
                    try
                    {
                        int first = checked((int)((long)height * index / bandCount));
                        int end = checked((int)((long)height * (index + 1) / bandCount));
                        results[index] = EncodeBand(buffers, workerCtx, pixels, rowBytes, width, height, bpp, first, end, blueFirst, filter, level, strategy,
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
            finally
            {
                cp.Return(workerCtx);
            }
        }

        Action work = Work;
        try
        {
            for (int i = 1; i < Math.Min(bandCount, GetEffectiveProcessorCount()); i++)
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

    internal struct Band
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

    // Session-owned bump-allocator for compressed Band payloads on save+clipboard captures.
    // Replaces up to 164 per-band NativeBufferPool locks and power-of-2 bucket rounding waste with ~16 256 KB
    // chunk rents, freed strictly after all workers exit and clipboard PNG assembly finishes (zero UAF risk).
    internal struct CompactCursor
    {
        public byte* Ptr;
        public int Remaining;
    }

    private static byte* AllocDirectBandTarget(object owner, void* cursor, int totalBytes, out int ownedCapacity)
    {
        if (owner is CompactArena arena && cursor != null)
        {
            return arena.Alloc(ref *(CompactCursor*)cursor, totalBytes, out ownedCapacity);
        }
        return ((NativeBufferPool)owner).Rent(checked(totalBytes + 8), out ownedCapacity);
    }

    internal sealed class CompactArena(NativeBufferPool pool) : IDisposable
    {
        // 512 KB chunks (> 508 KB Win32 NT heap VirtualMemoryThreshold) go directly through VirtualAlloc / VirtualFree
        // via NativeBufferPool (zero NT-heap fragmentation or post-idle retained commit), while each worker claims
        // private 64 KB sub-slices with guaranteed +8 B bit-writer tail slack.
        private const int VirtualChunkBytes = 512 * 1024;
        private const int SubSliceBytes = 64 * 1024;
        private readonly object _sync = new();
        private IntPtr[] _ptrs = new IntPtr[64];
        private int[] _caps = new int[64];
        private int _count;
        private byte* _activeChunk;
        private int _activeChunkCap;
        private int _activeChunkOffset;
        private bool _refillInFlight;
        private bool _disposed;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte* Alloc(ref CompactCursor cursor, int minBytes, out int ownedCapacity)
        {
            int size = Math.Max(1, minBytes);
            if (size > (SubSliceBytes >> 1))
            {
                return pool.Rent(checked(size + 8), out ownedCapacity);
            }
            int aligned = (size + 7) & ~7;
            // Require +8 B writable tail slack strictly inside this worker's private sub-slice so unaligned
            // 64-bit DEFLATE bit-writer flushes never cross into an adjacent worker's sub-slice.
            if (cursor.Remaining < aligned + 8)
            {
                Refill(ref cursor);
            }
            byte* p = cursor.Ptr;
            cursor.Ptr += aligned;
            cursor.Remaining -= aligned;
            ownedCapacity = 0; // owned by this CompactArena, not NativeBufferPool directly
            return p;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Refill(ref CompactCursor cursor)
        {
            byte* slice = null;
            bool needAlloc = false;
            lock (_sync)
            {
                while (true)
                {
                    if (_disposed)
                    {
                        throw new ObjectDisposedException(nameof(CompactArena));
                    }
                    if (_activeChunk != null && _activeChunkOffset + SubSliceBytes <= _activeChunkCap)
                    {
                        slice = _activeChunk + _activeChunkOffset;
                        _activeChunkOffset += SubSliceBytes;
                        break;
                    }
                    if (_refillInFlight)
                    {
                        Monitor.Wait(_sync);
                        continue;
                    }
                    _refillInFlight = true;
                    needAlloc = true;
                    break;
                }
            }

            if (needAlloc)
            {
                byte* newChunk = null;
                int newCap = 0;
                bool committed = false;
                bool clearedInFlight = false;
                try
                {
                    newChunk = pool.Rent(VirtualChunkBytes, out newCap);
                    lock (_sync)
                    {
                        try
                        {
                            if (_disposed)
                            {
                                throw new ObjectDisposedException(nameof(CompactArena));
                            }
                            if (_count == _ptrs.Length)
                            {
                                int nextLen = _ptrs.Length << 1;
                                IntPtr[] nextPtrs = new IntPtr[nextLen];
                                int[] nextCaps = new int[nextLen];
                                Array.Copy(_ptrs, nextPtrs, _count);
                                Array.Copy(_caps, nextCaps, _count);
                                _ptrs = nextPtrs;
                                _caps = nextCaps;
                            }
                            _ptrs[_count] = (IntPtr)newChunk;
                            _caps[_count] = newCap;
                            _count++;
                            committed = true;
                            _activeChunk = newChunk;
                            _activeChunkCap = newCap;
                            _activeChunkOffset = SubSliceBytes;
                            slice = newChunk;
                        }
                        finally
                        {
                            _refillInFlight = false;
                            clearedInFlight = true;
                            Monitor.PulseAll(_sync);
                        }
                    }
                }
                finally
                {
                    if (!clearedInFlight)
                    {
                        lock (_sync)
                        {
                            _refillInFlight = false;
                            Monitor.PulseAll(_sync);
                        }
                    }
                    if (!committed && newChunk != null)
                    {
                        pool.Return(newChunk, newCap);
                    }
                }
            }

            cursor.Ptr = slice;
            cursor.Remaining = SubSliceBytes;
        }

        public void Dispose()
        {
            IntPtr[] ptrs;
            int[] caps;
            int count;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                count = _count;
                ptrs = _ptrs;
                caps = _caps;
                _count = 0;
                _ptrs = null;
                _caps = null;
                _activeChunk = null;
                _activeChunkCap = 0;
                _activeChunkOffset = 0;
                Monitor.PulseAll(_sync);
            }
            for (int i = 0; i < count; i++)
            {
                pool.Return((byte*)ptrs[i], caps[i]);
            }
        }
    }

    // Per-worker reusable native scratch buffers + FastDeflateEncoder state backed by a single contiguous
    // 64-byte-aligned AllocZeroed virtual slab (512 KB + 64 B > 508 KB -> direct VirtualAlloc, lazy OS demand-zero
    // pages, skips Win32 NT heap lock and redundant 64 KB Hash2 clear on band 0).
    // Single-block bands emit straight to their exact final compact buffer via CompressSingleBlockDirect,
    // so _tempOut is lazily rented only on rare multi-block bands (> 256 KB raw).
    internal sealed class WorkerBandContext : IDisposable
    {
        private const int SlabHash2Offset = 0;
        private const int SlabHash2Size = FastDeflateEncoder.Hash2ByteLength;            // 65,536 B (64 KB)
        private const int SlabSeqsOffset = SlabHash2Offset + SlabHash2Size;
        private const int SlabSeqsSize = FastDeflateEncoder.InitialSeqByteLength;        // 131,072 B (128 KB)
        private const int SlabRowsOffset = SlabSeqsOffset + SlabSeqsSize;
        private const int SlabRowsSize = 65536;                                          // 65,536 B (64 KB, covers up to 8K RGBA)
        private const int SlabFilteredOffset = SlabRowsOffset + SlabRowsSize;
        private const int SlabFilteredSize = 262144;                                     // 262,144 B (256 KB)
        private const int SlabTotalBytes = SlabFilteredOffset + SlabFilteredSize;        // 524,288 B (512 KB)

        private readonly NativeBufferPool _pool;
        private void* _slabRaw;
        private byte* _slabBase;
        private byte* _rows;
        private int _rowsCap;
        private byte* _filtered;
        private int _filteredCap;
        private byte* _tempOut;
        private int _tempOutCap;
        private FastDeflateEncoder.WorkerScratch _deflateScratch;
        private int _slabPreFaulted;
        private int _disposed;

        public void PreFaultSlabIfCold(ref int stopSignal)
        {
            if (Volatile.Read(ref _slabPreFaulted) != 0 || _slabBase == null) return;
            // If this WorkerBandContext was already used outside DirectRingSession, its slab pages are already hot
            // and Hash2 holds active generation tags; mark pre-faulted without zeroing Hash2 bytes.
            if (_deflateScratch != null && _deflateScratch.Gen != 0)
            {
                Volatile.Write(ref _slabPreFaulted, 1);
                return;
            }
            byte* p = _slabBase;
            // Touch only the hot active slices (Hash2 64K + Seqs 32K + Rows 32K + Filtered 256K = 384 KB).
            static bool TouchRange(byte* basePtr, int start, int len, ref int stop)
            {
                if (len <= 0) return true;
                int end = start + len;
                for (int off = start; off < end; off += 4096)
                {
                    if ((off & 0x7FFF) == 0 && Volatile.Read(ref stop) > 0) return false;
                    basePtr[off] = 0;
                }
                if (Volatile.Read(ref stop) > 0) return false;
                basePtr[end - 1] = 0;
                return true;
            }
            if (TouchRange(p, SlabHash2Offset, SlabHash2Size, ref stopSignal) &&
                TouchRange(p, SlabSeqsOffset, 32768, ref stopSignal) &&
                TouchRange(p, SlabRowsOffset, 32768, ref stopSignal) &&
                TouchRange(p, SlabFilteredOffset, SlabFilteredSize, ref stopSignal))
            {
                Volatile.Write(ref _slabPreFaulted, 1);
            }
        }

        public WorkerBandContext(NativeBufferPool pool)
        {
            _pool = pool;
            // NativeMemory.AllocZeroed guarantees 16-byte alignment on Windows x64; pad +64 B and align to 64 B.
            void* raw = NativeMemory.AllocZeroed((nuint)(SlabTotalBytes + 64));
            byte* aligned = (byte*)(((nuint)raw + 63u) & ~(nuint)63u);
            _slabRaw = raw;
            _slabBase = aligned;
            _rows = aligned + SlabRowsOffset;
            _rowsCap = SlabRowsSize;
            _filtered = aligned + SlabFilteredOffset;
            _filteredCap = SlabFilteredSize;
            _tempOut = null;
            _tempOutCap = 0;
            _deflateScratch = new FastDeflateEncoder.WorkerScratch(
                aligned + SlabHash2Offset,
                aligned + SlabSeqsOffset,
                SlabSeqsSize / sizeof(FastDeflateEncoder.Seq));
        }

        private bool IsSlabPointer(byte* ptr) =>
            _slabBase != null && ptr >= _slabBase && ptr < _slabBase + SlabTotalBytes;

        public byte* EnsureRows(int minLength) => EnsureBuffer(ref _rows, ref _rowsCap, minLength);
        public byte* EnsureFiltered(int minLength) => EnsureBuffer(ref _filtered, ref _filteredCap, minLength);
        public byte* EnsureTempOut(int minLength, out int capacity)
        {
            byte* p = EnsureBuffer(ref _tempOut, ref _tempOutCap, minLength);
            capacity = _tempOutCap;
            return p;
        }

        public FastDeflateEncoder.WorkerScratch EnsureDeflateScratch() => _deflateScratch;

        private byte* EnsureBuffer(ref byte* ptr, ref int cap, int minLength)
        {
            if (ptr != null && cap >= minLength) return ptr;
            byte* old = ptr;
            int oldCap = cap;
            byte* next = _pool.Rent(minLength, out int nextCap);
            ptr = next;
            cap = nextCap;
            if (old != null && !IsSlabPointer(old)) _pool.Return(old, oldCap);
            return next;
        }

        public void TrimOversized(int maxRetainedBytes = 2 * 1024 * 1024)
        {
            if (_slabBase == null) return;
            if (_rows != null && !IsSlabPointer(_rows) && _rowsCap > maxRetainedBytes)
            {
                _pool.Return(_rows, _rowsCap);
                _rows = _slabBase + SlabRowsOffset;
                _rowsCap = SlabRowsSize;
            }
            if (_filtered != null && !IsSlabPointer(_filtered) && _filteredCap > maxRetainedBytes)
            {
                _pool.Return(_filtered, _filteredCap);
                _filtered = _slabBase + SlabFilteredOffset;
                _filteredCap = SlabFilteredSize;
            }
            if (_tempOut != null)
            {
                _pool.Return(_tempOut, _tempOutCap);
                _tempOut = null;
                _tempOutCap = 0;
            }
        }

        private void DisposeCore()
        {
            if (_deflateScratch != null)
            {
                _deflateScratch.Dispose(); // frees only Hash3 / grown Seqs, never slab memory
                _deflateScratch = null;
            }
            if (_rows != null && !IsSlabPointer(_rows)) _pool.Return(_rows, _rowsCap);
            _rows = null; _rowsCap = 0;
            if (_filtered != null && !IsSlabPointer(_filtered)) _pool.Return(_filtered, _filteredCap);
            _filtered = null; _filteredCap = 0;
            if (_tempOut != null && !IsSlabPointer(_tempOut)) _pool.Return(_tempOut, _tempOutCap);
            _tempOut = null; _tempOutCap = 0;
            if (_slabRaw != null)
            {
                NativeMemory.Free(_slabRaw);
                _slabRaw = null;
                _slabBase = null;
            }
        }

        ~WorkerBandContext()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) DisposeCore();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                DisposeCore();
                GC.SuppressFinalize(this);
            }
        }
    }

    private static Band EncodeBand(NativeBufferPool buffers, WorkerBandContext ctx, byte* pixels, int rowBytes, int width, int totalHeight, int bpp, int firstRow, int endRow, bool blueFirst,
        FastPngFilter filter, int level, ZLibCompressionStrategy strategy, bool first, bool last, byte zlibFlags, byte* dibPixelsBase, int dibStride,
        CompactArena compactArena = null, CompactCursor* arenaCursor = null)
    {
        int rowCount = checked(endRow - firstRow);
        int stride = checked(width * bpp);
        int line = checked(stride + 1);
        int rowSize = checked(bpp + stride + Slack);
        int rowsSize = checked(2 * rowSize);
        int rawLength = checked(line * rowCount);
        long firstOffset = checked((long)firstRow * rowBytes);
        long previousOffset = firstRow == 0 ? 0 : checked(firstOffset - rowBytes);
        int dibPadBytes = dibPixelsBase != null ? (dibStride - width * 3) : 0;

        byte* rows = ctx.EnsureRows(rowsSize);
        byte* current = rows + bpp, previous = rows + rowSize + bpp;
        // Clear only the bpp left margins, tail SIMD slack, and the initial previous row (when firstRow == 0).
        for (int m = 0; m < bpp; m++) { rows[m] = 0; rows[rowSize + m] = 0; }
        new Span<byte>(current + stride, Slack).Clear();
        new Span<byte>(previous + stride, Slack).Clear();
        if (firstRow == 0)
        {
            new Span<byte>(previous, stride).Clear();
        }
        else
        {
            ToFileOrder(pixels + previousOffset, previous, width, blueFirst, bpp);
        }

        if (CanUseFastDeflate(level) && strategy == ZLibCompressionStrategy.Default && rawLength <= FastDeflateEncoder.MaxSupportedBandLength)
        {
            byte* filteredBuf = ctx.EnsureFiltered(rawLength);
            uint adlerA = 1, adlerB = 0;
            int outOffset = 0;
            long upFastLimit = stride >= 6144 ? stride + (stride >> 1) : (stride >> 2);
            int prevFilter = 2;
            bool bandAllZeroUp = true;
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

                byte* target = filteredBuf + outOffset;
                bool predictNonUp = prevFilter != 2;
                int chosenFilter = FilterRowWithAdler(current, previous, stride, bpp, filter, target + 1, upFastLimit, predictNonUp,
                    ref adlerA, ref adlerB, out bool allZeroPayload);
                prevFilter = chosenFilter;
                target[0] = (byte)chosenFilter;
                if (!allZeroPayload || chosenFilter != 2) bandAllZeroUp = false;
                outOffset += line;
                byte* swap = current; current = previous; previous = swap;
            }

            if (dibPixelsBase != null && Sse2.IsSupported)
            {
                Sse2.StoreFence();
            }

            FastDeflateEncoder.WorkerScratch deflateScratch = ctx.EnsureDeflateScratch();
            bool useTightMode = (long)line * totalHeight < 4L * 1024 * 1024;
            uint checksum = (adlerB << 16) | adlerA;
            int prefixLen = first ? 2 : 0;
            int suffixLen = (first && last) ? 4 : 0;

            byte* compact = null;
            int compactCap = 0;
            int totalLen = 0;
            try
            {
                if (rawLength > 0 && rawLength <= FastDeflateEncoder.DefaultBlockSize)
                {
                    object allocOwner = (compactArena != null && arenaCursor != null) ? (object)compactArena : buffers;
                    int deflateLen = FastDeflateEncoder.CompressSingleBlockDirect(
                        filteredBuf, rawLength, deflateScratch, isFinal: last, tightMode: useTightMode,
                        allZeroUpLine: bandAllZeroUp ? line : 0, prefixBytes: prefixLen, suffixBytes: suffixLen,
                        allocOwner, arenaCursor, &AllocDirectBandTarget, out compact, out compactCap);
                    totalLen = checked(prefixLen + deflateLen + suffixLen);
                    if (first)
                    {
                        compact[0] = 0x78;
                        compact[1] = zlibFlags;
                    }
                    if (suffixLen == 4)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(compact + prefixLen + deflateLen, 4), checksum);
                    }
                }
                else
                {
                    int maxOut = FastDeflateEncoder.GetMaxCompressedLength(rawLength);
                    byte* tempOut = ctx.EnsureTempOut(maxOut, out int tempCap);
                    int deflateLen = FastDeflateEncoder.CompressBand(filteredBuf, rawLength, tempOut, tempCap, deflateScratch,
                        isFinal: last, tightMode: useTightMode, allZeroUpLine: bandAllZeroUp ? line : 0);
                    totalLen = checked(prefixLen + deflateLen + suffixLen);
                    compact = (compactArena != null && arenaCursor != null)
                        ? compactArena.Alloc(ref *arenaCursor, Math.Max(1, totalLen), out compactCap)
                        : buffers.Rent(Math.Max(1, totalLen), out compactCap);
                    if (first)
                    {
                        compact[0] = 0x78;
                        compact[1] = zlibFlags;
                    }
                    if (deflateLen > 0)
                    {
                        Buffer.MemoryCopy(tempOut, compact + prefixLen, deflateLen, deflateLen);
                    }
                    if (suffixLen == 4)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(new Span<byte>(compact + prefixLen + deflateLen, 4), checksum);
                    }
                }
                uint fastCrc = Crc(IdatTypeCrc, new ReadOnlySpan<byte>(compact, totalLen));
                return new Band
                {
                    Data = compact,
                    DataCapacity = compactCap,
                    Offset = 0,
                    Length = totalLen,
                    Adler = checksum,
                    IdatCrc = fastCrc,
                    RawLength = rawLength
                };
            }
            catch
            {
                if (compact != null && compactCap > 0) buffers.Return(compact, compactCap);
                throw;
            }
        }

        int chunkRows = Math.Min(rowCount, Math.Clamp(131072 / line, 1, 32));
        int chunkSize = checked(chunkRows * line);
        int compressedCapacity = Math.Max(4096, rawLength / 2);
        int tailRows = rowCount % chunkRows;
        int tailSize = checked(tailRows * line);
        byte* chunkStart = ctx.EnsureFiltered(chunkSize);
        using NativeBufferStream compressed = new(buffers, compressedCapacity);
        if (first && !last)
        {
            // Embed the 2-byte zlib header directly at the front of band 0 so CRC32 is fully parallel.
            compressed.WritePrefix(0x78, zlibFlags);
        }

        uint zAdlerA = 1, zAdlerB = 0;
        int offset, length;
        uint zChecksum;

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
                target[0] = (byte)FilterRow(current, previous, stride, bpp, filter, target + 1, stride >> 2, out _);
                chunkOffset = checked(chunkOffset + line);
                if (chunkOffset == chunkSize || y == endRow - 1)
                {
                    ReadOnlySpan<byte> filtered = new(chunkStart, chunkOffset == chunkSize ? chunkSize : tailSize);
                    if (!last) Adler(filtered, ref zAdlerA, ref zAdlerB);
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
                    zChecksum = BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(compressed.Buffer + checked(written - 4), 4));
                }
                else
                {
                    offset = 2;
                    length = checked(written - 6); // exclude zlib header and per-band checksum
                    zChecksum = BinaryPrimitives.ReadUInt32BigEndian(new ReadOnlySpan<byte>(compressed.Buffer + checked(2 + length), 4));
                }
            }
            else
            {
                deflate.Flush();             // sync flush: all data out, on a byte boundary, stream still open
                offset = 0;
                length = compressed.WrittenLength;
                zChecksum = (zAdlerB << 16) | zAdlerA;
            }
        }
        finally
        {
            deflate.Dispose();               // for a band that is not the last, what this adds is not used
        }

        uint idatCrc = Crc(IdatTypeCrc, new ReadOnlySpan<byte>(compressed.Buffer + offset, length));
        byte* data = compressed.DetachBuffer(out int dataCap);
        return new Band { Data = data, DataCapacity = dataCap, Offset = offset, Length = length, Adler = zChecksum, IdatCrc = idatCrc, RawLength = rawLength };
    }

    /// <summary>
    /// Fused single-load BGRA/RGBA -> RGBA (PNG row in L1) + BGR (non-temporal bottom-up 24-bpp CF_DIB row) converter.
    /// </summary>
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
                Sse2.Store(pDst, Sse2.Or(pa, Sse2.ShiftLeftLogical128BitLane(pb, 12)));
                Sse2.Store(pDst + 16, Sse2.Or(Sse2.ShiftRightLogical128BitLane(pb, 4), Sse2.ShiftLeftLogical128BitLane(pc, 8)));
                Sse2.Store(pDst + 32, Sse2.Or(Sse2.ShiftRightLogical128BitLane(pc, 8), Sse2.ShiftLeftLogical128BitLane(pd, 4)));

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
                    Sse2.Store(target + (long)x * 4, Ssse3.Shuffle(Sse2.LoadVector128(source + (long)x * 4), swap));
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
                Sse2.Store(dst, Sse2.Or(a, Sse2.ShiftLeftLogical128BitLane(b, 12)));
                Sse2.Store(dst + 16, Sse2.Or(Sse2.ShiftRightLogical128BitLane(b, 4), Sse2.ShiftLeftLogical128BitLane(c, 8)));
                Sse2.Store(dst + 32, Sse2.Or(Sse2.ShiftRightLogical128BitLane(c, 8), Sse2.ShiftLeftLogical128BitLane(d, 4)));
            }

            for (; x <= width - 10; x += 8)
            {
                Vector256<byte> shuf = Avx2.Shuffle(Avx.LoadVector256(source + (long)x * 4), mask256);
                byte* dst = target + (long)x * 3;
                Sse2.Store(dst, shuf.GetLower());
                Sse2.Store(dst + 12, shuf.GetUpper());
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
                Sse2.Store(target + (long)x * 3, Ssse3.Shuffle(Sse2.LoadVector128(source + (long)x * 4), mask));
            }
        }

        int red = blueFirst ? 2 : 0, blue = 2 - red;
        for (; x < width; x++)
        {
            byte* s = source + (long)x * 4, t = target + (long)x * 3;
            t[0] = s[red]; t[1] = s[1]; t[2] = s[blue];
        }
    }

    // Writes the filtered row directly to target while simultaneously updating (adlerA, adlerB) over
    // [filterByte, target[0..stride-1]] in the same SIMD pass, eliminating separate post-filter Adler reloads.
    private static int FilterRowWithAdler(byte* current, byte* previous, int stride, int bpp, FastPngFilter filter,
        byte* target, long upFastLimit, bool predictNonUp, ref uint adlerA, ref uint adlerB, out bool allZeroPayload)
    {
        allZeroPayload = false;
        uint origA = adlerA;
        uint origB = adlerB;

        if (filter != FastPngFilter.Adaptive)
        {
            int fixedId = (int)filter;
            uint a = origA + (uint)fixedId;
            if (a >= 65521u) a -= 65521u;
            uint b = origB + a;
            if (b >= 65521u) b -= 65521u;
            if (stride == 0)
            {
                allZeroPayload = true;
            }
            else
            {
                ApplyWithAdler(fixedId, current, previous, stride, bpp, target, ref a, ref b);
            }
            adlerA = a;
            adlerB = b;
            return fixedId;
        }

        if (stride == 0)
        {
            uint a = origA + 2u;
            if (a >= 65521u) a -= 65521u;
            uint b = origB + a;
            if (b >= 65521u) b -= 65521u;
            adlerA = a;
            adlerB = b;
            allZeroPayload = true;
            return (int)FastPngFilter.Up;
        }

        if (predictNonUp && Avx2.IsSupported)
        {
            int predicted = ChooseBestAll5FilterFusedAvx2(current, previous, stride, bpp, upFastLimit, out long upSum);
            uint a = origA + (uint)predicted;
            if (a >= 65521u) a -= 65521u;
            uint b = origB + a;
            if (b >= 65521u) b -= 65521u;
            if (predicted == 2 && upSum == 0)
            {
                NativeMemory.Clear(target, (nuint)stride);
                b = (uint)((b + (ulong)a * (uint)stride) % 65521ul);
                adlerA = a;
                adlerB = b;
                allZeroPayload = true;
                return (int)FastPngFilter.Up;
            }
            ApplyWithAdler(predicted, current, previous, stride, bpp, target, ref a, ref b);
            adlerA = a;
            adlerB = b;
            return predicted;
        }

        uint upA = origA + 2u;
        if (upA >= 65521u) upA -= 65521u;
        uint upB = origB + upA;
        if (upB >= 65521u) upB -= 65521u;

        int best = 2;
        long bestSum = ApplyUpScoreAndAdler(current, previous, stride, target, ref upA, ref upB);
        if (bestSum <= upFastLimit)
        {
            adlerA = upA;
            adlerB = upB;
            allZeroPayload = bestSum == 0;
            return (int)FastPngFilter.Up;
        }

        if (Avx2.IsSupported)
        {
            best = ChooseBestOtherFilterFusedAvx2(current, previous, stride, bpp, bestSum);
        }
        else
        {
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
            TryCandidate(3);
            TryCandidate(0);
            TryCandidate(4);
        }

        if (best == 2)
        {
            adlerA = upA;
            adlerB = upB;
            return 2;
        }

        uint winA = origA + (uint)best;
        if (winA >= 65521u) winA -= 65521u;
        uint winB = origB + winA;
        if (winB >= 65521u) winB -= 65521u;
        ApplyWithAdler(best, current, previous, stride, bpp, target, ref winA, ref winB);
        adlerA = winA;
        adlerB = winB;
        return best;
    }

    // Single-pass Up filter + residual score + AVX2/AVX-VNNI Adler-32 over target[0..stride-1].
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ApplyUpScoreAndAdler(byte* current, byte* previous, int stride, byte* target, ref uint a, ref uint b)
    {
        const uint modulus = 65521;
        long total = 0;
        int i = 0;

        if (Avx2.IsSupported && stride >= 32)
        {
            Vector256<byte> zero = Vector256<byte>.Zero;
            Vector256<sbyte> weights = Vector256.Create(
                (sbyte)32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
                16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
            Vector256<short> ones = Vector256.Create((short)1);
            Vector256<ulong> totals = Vector256<ulong>.Zero;

            while (i <= stride - 32)
            {
                int blocks = Math.Min(1024, (stride - i) >> 5);
                Vector256<uint> vs1 = Vector256<uint>.Zero;
                Vector256<uint> vps = Vector256<uint>.Zero;
                Vector256<uint> vs2 = Vector256<uint>.Zero;

                if (AvxVnni.IsSupported)
                {
                    for (int k = 0; k < blocks; k++, i += 32)
                    {
                        Vector256<byte> r = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(previous + i));
                        Avx.Store(target + i, r);
                        totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(r.AsSByte()), zero).AsUInt64());
                        vps = Avx2.Add(vps, vs1);
                        vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                        vs2 = AvxVnni.MultiplyWideningAndAdd(vs2.AsInt32(), r, weights).AsUInt32();
                    }
                }
                else
                {
                    for (int k = 0; k < blocks; k++, i += 32)
                    {
                        Vector256<byte> r = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(previous + i));
                        Avx.Store(target + i, r);
                        totals = Avx2.Add(totals, Avx2.SumAbsoluteDifferences(Avx2.Abs(r.AsSByte()), zero).AsUInt64());
                        vps = Avx2.Add(vps, vs1);
                        vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                        Vector256<short> mad16 = Avx2.MultiplyAddAdjacent(r, weights);
                        vs2 = Avx2.Add(vs2, Avx2.MultiplyAddAdjacent(mad16, ones).AsUInt32());
                    }
                }

                ulong s1Add = (ulong)vs1.GetElement(0) + vs1.GetElement(2) + vs1.GetElement(4) + vs1.GetElement(6);
                ulong psSum = (ulong)vps.GetElement(0) + vps.GetElement(2) + vps.GetElement(4) + vps.GetElement(6);
                ulong s2Add = (ulong)vs2.GetElement(0) + vs2.GetElement(1) + vs2.GetElement(2) + vs2.GetElement(3)
                            + vs2.GetElement(4) + vs2.GetElement(5) + vs2.GetElement(6) + vs2.GetElement(7);

                b = (uint)((b + 32UL * ((ulong)blocks * a + psSum) + s2Add) % modulus);
                a = (uint)((a + s1Add) % modulus);
            }

            total = (long)(totals.GetElement(0) + totals.GetElement(1) + totals.GetElement(2) + totals.GetElement(3));
        }

        while (i < stride)
        {
            int end = Math.Min(stride, i + 5552);
            for (; i < end; i++)
            {
                byte value = (byte)(current[i] - previous[i]);
                target[i] = value;
                total += value < 128 ? value : 256 - value;
                a += value;
                b += a;
            }
            a %= modulus;
            b %= modulus;
        }

        return total;
    }

    // Single-pass PNG filter write + AVX2/AVX-VNNI Adler-32 over target[0..stride-1] for any filter ID 0..4.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyWithAdler(int filter, byte* current, byte* previous, int stride, int bpp, byte* target, ref uint adlerA, ref uint adlerB)
    {
        const uint modulus = 65521;
        int i = 0;

        if (Avx2.IsSupported && stride >= 32)
        {
            Vector256<byte> zero = Vector256<byte>.Zero;
            Vector256<sbyte> weights = Vector256.Create(
                (sbyte)32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17,
                16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
            Vector256<short> ones = Vector256.Create((short)1);
            bool useVnni = AvxVnni.IsSupported;

            while (i <= stride - 32)
            {
                int blocks = Math.Min(1024, (stride - i) >> 5);
                Vector256<uint> vs1 = Vector256<uint>.Zero;
                Vector256<uint> vps = Vector256<uint>.Zero;
                Vector256<uint> vs2 = Vector256<uint>.Zero;

                switch (filter)
                {
                    case 0:
                        if (useVnni)
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> r = Avx.LoadVector256(current + i);
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                vs2 = AvxVnni.MultiplyWideningAndAdd(vs2.AsInt32(), r, weights).AsUInt32();
                            }
                        }
                        else
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> r = Avx.LoadVector256(current + i);
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                Vector256<short> mad16 = Avx2.MultiplyAddAdjacent(r, weights);
                                vs2 = Avx2.Add(vs2, Avx2.MultiplyAddAdjacent(mad16, ones).AsUInt32());
                            }
                        }
                        break;

                    case 1:
                        if (useVnni)
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> r = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(current + i - bpp));
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                vs2 = AvxVnni.MultiplyWideningAndAdd(vs2.AsInt32(), r, weights).AsUInt32();
                            }
                        }
                        else
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> r = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(current + i - bpp));
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                Vector256<short> mad16 = Avx2.MultiplyAddAdjacent(r, weights);
                                vs2 = Avx2.Add(vs2, Avx2.MultiplyAddAdjacent(mad16, ones).AsUInt32());
                            }
                        }
                        break;

                    case 2:
                        if (useVnni)
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> r = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(previous + i));
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                vs2 = AvxVnni.MultiplyWideningAndAdd(vs2.AsInt32(), r, weights).AsUInt32();
                            }
                        }
                        else
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> r = Avx2.Subtract(Avx.LoadVector256(current + i), Avx.LoadVector256(previous + i));
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                Vector256<short> mad16 = Avx2.MultiplyAddAdjacent(r, weights);
                                vs2 = Avx2.Add(vs2, Avx2.MultiplyAddAdjacent(mad16, ones).AsUInt32());
                            }
                        }
                        break;

                    case 3:
                    {
                        Vector256<byte> one = Vector256.Create((byte)1);
                        if (useVnni)
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> x = Avx.LoadVector256(current + i);
                                Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i);
                                Vector256<byte> r = Avx2.Add(Avx2.Subtract(x, Avx2.Average(a, b)), Avx2.And(Avx2.Xor(a, b), one));
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                vs2 = AvxVnni.MultiplyWideningAndAdd(vs2.AsInt32(), r, weights).AsUInt32();
                            }
                        }
                        else
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> x = Avx.LoadVector256(current + i);
                                Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i);
                                Vector256<byte> r = Avx2.Add(Avx2.Subtract(x, Avx2.Average(a, b)), Avx2.And(Avx2.Xor(a, b), one));
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                Vector256<short> mad16 = Avx2.MultiplyAddAdjacent(r, weights);
                                vs2 = Avx2.Add(vs2, Avx2.MultiplyAddAdjacent(mad16, ones).AsUInt32());
                            }
                        }
                        break;
                    }

                    default:
                        if (useVnni)
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> x = Avx.LoadVector256(current + i);
                                Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i), c = Avx.LoadVector256(previous + i - bpp);
                                Vector256<byte> maxbc = Avx2.Max(b, c), minbc = Avx2.Min(b, c);
                                Vector256<byte> maxac = Avx2.Max(a, c), minac = Avx2.Min(a, c);
                                Vector256<byte> pa = Avx2.Subtract(maxbc, minbc);
                                Vector256<byte> pb = Avx2.Subtract(maxac, minac);
                                Vector256<byte> minPaPb = Avx2.Min(pa, pb);
                                Vector256<byte> sameSign = Avx2.CompareEqual(Avx2.CompareEqual(maxbc, b), Avx2.CompareEqual(maxac, a));
                                Vector256<byte> pc = Avx2.Or(Avx2.Subtract(Avx2.Max(pa, pb), minPaPb), sameSign);
                                Vector256<byte> minAll = Avx2.Min(minPaPb, pc);
                                Vector256<byte> useA = Avx2.CompareEqual(minAll, pa);
                                Vector256<byte> useB = Avx2.CompareEqual(minAll, pb);
                                Vector256<byte> predictor = Avx2.BlendVariable(Avx2.BlendVariable(c, b, useB), a, useA);
                                Vector256<byte> r = Avx2.Subtract(x, predictor);
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                vs2 = AvxVnni.MultiplyWideningAndAdd(vs2.AsInt32(), r, weights).AsUInt32();
                            }
                        }
                        else
                        {
                            for (int k = 0; k < blocks; k++, i += 32)
                            {
                                Vector256<byte> x = Avx.LoadVector256(current + i);
                                Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i), c = Avx.LoadVector256(previous + i - bpp);
                                Vector256<byte> maxbc = Avx2.Max(b, c), minbc = Avx2.Min(b, c);
                                Vector256<byte> maxac = Avx2.Max(a, c), minac = Avx2.Min(a, c);
                                Vector256<byte> pa = Avx2.Subtract(maxbc, minbc);
                                Vector256<byte> pb = Avx2.Subtract(maxac, minac);
                                Vector256<byte> minPaPb = Avx2.Min(pa, pb);
                                Vector256<byte> sameSign = Avx2.CompareEqual(Avx2.CompareEqual(maxbc, b), Avx2.CompareEqual(maxac, a));
                                Vector256<byte> pc = Avx2.Or(Avx2.Subtract(Avx2.Max(pa, pb), minPaPb), sameSign);
                                Vector256<byte> minAll = Avx2.Min(minPaPb, pc);
                                Vector256<byte> useA = Avx2.CompareEqual(minAll, pa);
                                Vector256<byte> useB = Avx2.CompareEqual(minAll, pb);
                                Vector256<byte> predictor = Avx2.BlendVariable(Avx2.BlendVariable(c, b, useB), a, useA);
                                Vector256<byte> r = Avx2.Subtract(x, predictor);
                                Avx.Store(target + i, r);
                                vps = Avx2.Add(vps, vs1);
                                vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(r, zero).AsUInt32());
                                Vector256<short> mad16 = Avx2.MultiplyAddAdjacent(r, weights);
                                vs2 = Avx2.Add(vs2, Avx2.MultiplyAddAdjacent(mad16, ones).AsUInt32());
                            }
                        }
                        break;
                }

                ulong s1Add = (ulong)vs1.GetElement(0) + vs1.GetElement(2) + vs1.GetElement(4) + vs1.GetElement(6);
                ulong psSum = (ulong)vps.GetElement(0) + vps.GetElement(2) + vps.GetElement(4) + vps.GetElement(6);
                ulong s2Add = (ulong)vs2.GetElement(0) + vs2.GetElement(1) + vs2.GetElement(2) + vs2.GetElement(3)
                            + vs2.GetElement(4) + vs2.GetElement(5) + vs2.GetElement(6) + vs2.GetElement(7);

                adlerB = (uint)((adlerB + 32UL * ((ulong)blocks * adlerA + psSum) + s2Add) % modulus);
                adlerA = (uint)((adlerA + s1Add) % modulus);
            }
        }

        while (i < stride)
        {
            int end = Math.Min(stride, i + 5552);
            for (; i < end; i++)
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
                adlerA += value;
                adlerB += adlerA;
            }
            adlerA %= modulus;
            adlerB %= modulus;
        }
    }

    // Writes the filtered row directly to target and returns the filter used (zero scratch buffer, zero extra copy).
    // When predictNonUp is true on AVX2, scores all 5 filters in one store-free pass first and writes target once,
    // preserving bit-exact filter selection (including Up <= upFastLimit priority and lowest-ID tie-breaking).
    private static int FilterRow(byte* current, byte* previous, int stride, int bpp, FastPngFilter filter, byte* target, long upFastLimit, out bool allZeroPayload) =>
        FilterRow(current, previous, stride, bpp, filter, target, upFastLimit, predictNonUp: false, out allZeroPayload, out _);

    private static int FilterRow(byte* current, byte* previous, int stride, int bpp, FastPngFilter filter, byte* target, long upFastLimit,
        bool predictNonUp, out bool allZeroPayload, out long upSum)
    {
        allZeroPayload = false;
        upSum = 0;
        if (filter != FastPngFilter.Adaptive)
        {
            Apply((int)filter, current, previous, stride, bpp, target, false, long.MaxValue);
            return (int)filter;
        }

        if (stride == 0)
        {
            allZeroPayload = true;
            return (int)FastPngFilter.Up;
        }

        if (predictNonUp && Avx2.IsSupported)
        {
            int predicted = ChooseBestAll5FilterFusedAvx2(current, previous, stride, bpp, upFastLimit, out upSum);
            if (predicted == 2 && upSum == 0)
            {
                NativeMemory.Clear(target, (nuint)stride);
                allZeroPayload = true;
                return (int)FastPngFilter.Up;
            }
            Apply(predicted, current, previous, stride, bpp, target, false, long.MaxValue);
            return predicted;
        }

        // Write Up (filter 2) directly into target first: on desktop UI scanlines Up wins the majority of rows, and an
        // identical scanline (including all-zero dead corners) yields bestSum == 0 in a single pass with consistent filter byte.
        int best = 2;
        long bestSum = Apply(2, current, previous, stride, bpp, target, true, long.MaxValue);
        upSum = bestSum;
        if (bestSum <= upFastLimit)
        {
            allZeroPayload = bestSum == 0;
            return (int)FastPngFilter.Up;
        }

        if (Avx2.IsSupported)
        {
            best = ChooseBestOtherFilterFusedAvx2(current, previous, stride, bpp, bestSum);
        }
        else
        {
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

    // Store-free 5-filter fused AVX2 scorer used on dense scanlines when the previous row strongly rejected Up.
    // Checks s2 <= upFastLimit first to stay 100% bit-exact with FilterRow's Up-first fast path.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ChooseBestAll5FilterFusedAvx2(byte* current, byte* previous, int stride, int bpp, long upFastLimit, out long upSum)
    {
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> one = Vector256.Create((byte)1);
        Vector256<ulong> t0 = Vector256<ulong>.Zero;
        Vector256<ulong> t1 = Vector256<ulong>.Zero;
        Vector256<ulong> t2 = Vector256<ulong>.Zero;
        Vector256<ulong> t3 = Vector256<ulong>.Zero;
        Vector256<ulong> t4 = Vector256<ulong>.Zero;
        int i = 0;
        for (; i <= stride - 32; i += 32)
        {
            Vector256<byte> x = Avx.LoadVector256(current + i);
            Vector256<byte> a = Avx.LoadVector256(current + i - bpp);
            Vector256<byte> b = Avx.LoadVector256(previous + i);
            Vector256<byte> c = Avx.LoadVector256(previous + i - bpp);

            t0 = Avx2.Add(t0, Avx2.SumAbsoluteDifferences(Avx2.Abs(x.AsSByte()), zero).AsUInt64());

            Vector256<byte> r1 = Avx2.Subtract(x, a);
            t1 = Avx2.Add(t1, Avx2.SumAbsoluteDifferences(Avx2.Abs(r1.AsSByte()), zero).AsUInt64());

            Vector256<byte> r2 = Avx2.Subtract(x, b);
            t2 = Avx2.Add(t2, Avx2.SumAbsoluteDifferences(Avx2.Abs(r2.AsSByte()), zero).AsUInt64());

            Vector256<byte> r3 = Avx2.Add(Avx2.Subtract(x, Avx2.Average(a, b)), Avx2.And(Avx2.Xor(a, b), one));
            t3 = Avx2.Add(t3, Avx2.SumAbsoluteDifferences(Avx2.Abs(r3.AsSByte()), zero).AsUInt64());

            Vector256<byte> maxbc = Avx2.Max(b, c);
            Vector256<byte> minbc = Avx2.Min(b, c);
            Vector256<byte> maxac = Avx2.Max(a, c);
            Vector256<byte> minac = Avx2.Min(a, c);
            Vector256<byte> pa = Avx2.Subtract(maxbc, minbc);
            Vector256<byte> pb = Avx2.Subtract(maxac, minac);
            Vector256<byte> minPaPb = Avx2.Min(pa, pb);
            Vector256<byte> sameSign = Avx2.CompareEqual(Avx2.CompareEqual(maxbc, b), Avx2.CompareEqual(maxac, a));
            Vector256<byte> pc = Avx2.Or(Avx2.Subtract(Avx2.Max(pa, pb), minPaPb), sameSign);
            Vector256<byte> minAll = Avx2.Min(minPaPb, pc);
            Vector256<byte> useA = Avx2.CompareEqual(minAll, pa);
            Vector256<byte> useB = Avx2.CompareEqual(minAll, pb);
            Vector256<byte> pred = Avx2.BlendVariable(Avx2.BlendVariable(c, b, useB), a, useA);
            Vector256<byte> r4 = Avx2.Subtract(x, pred);
            t4 = Avx2.Add(t4, Avx2.SumAbsoluteDifferences(Avx2.Abs(r4.AsSByte()), zero).AsUInt64());
        }

        long s0 = (long)(t0.GetElement(0) + t0.GetElement(1) + t0.GetElement(2) + t0.GetElement(3));
        long s1 = (long)(t1.GetElement(0) + t1.GetElement(1) + t1.GetElement(2) + t1.GetElement(3));
        long s2 = (long)(t2.GetElement(0) + t2.GetElement(1) + t2.GetElement(2) + t2.GetElement(3));
        long s3 = (long)(t3.GetElement(0) + t3.GetElement(1) + t3.GetElement(2) + t3.GetElement(3));
        long s4 = (long)(t4.GetElement(0) + t4.GetElement(1) + t4.GetElement(2) + t4.GetElement(3));

        for (; i < stride; i++)
        {
            int x = current[i], a = current[i - bpp], b = previous[i], c = previous[i - bpp];
            byte v0 = (byte)x;
            byte v1 = (byte)(x - a);
            byte v2 = (byte)(x - b);
            byte v3 = (byte)(x - ((a + b) >> 1));
            int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            byte v4 = (byte)(x - (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
            s0 += v0 < 128 ? v0 : 256 - v0;
            s1 += v1 < 128 ? v1 : 256 - v1;
            s2 += v2 < 128 ? v2 : 256 - v2;
            s3 += v3 < 128 ? v3 : 256 - v3;
            s4 += v4 < 128 ? v4 : 256 - v4;
        }

        upSum = s2;
        if (s2 <= upFastLimit) return 2;

        int best = 0;
        long bestSum = s0;
        if (s1 < bestSum) { bestSum = s1; best = 1; }
        if (s2 < bestSum) { bestSum = s2; best = 2; }
        if (s3 < bestSum) { bestSum = s3; best = 3; }
        if (s4 < bestSum) { best = 4; }
        return best;
    }

    // Scores None (0), Sub (1), Average (3), and Paeth (4) in a single fused AVX2 pass over (x, a, b, c) with zero stores
    // and exact libpng tie-breaking (lowest filter ID wins ties).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ChooseBestOtherFilterFusedAvx2(byte* current, byte* previous, int stride, int bpp, long upSum)
    {
        Vector256<byte> zero = Vector256<byte>.Zero;
        Vector256<byte> one = Vector256.Create((byte)1);
        Vector256<ulong> t0 = Vector256<ulong>.Zero;
        Vector256<ulong> t1 = Vector256<ulong>.Zero;
        Vector256<ulong> t3 = Vector256<ulong>.Zero;
        Vector256<ulong> t4 = Vector256<ulong>.Zero;
        int i = 0;
        for (; i <= stride - 32; i += 32)
        {
            Vector256<byte> x = Avx.LoadVector256(current + i);
            Vector256<byte> a = Avx.LoadVector256(current + i - bpp);
            Vector256<byte> b = Avx.LoadVector256(previous + i);
            Vector256<byte> c = Avx.LoadVector256(previous + i - bpp);

            t0 = Avx2.Add(t0, Avx2.SumAbsoluteDifferences(Avx2.Abs(x.AsSByte()), zero).AsUInt64());

            Vector256<byte> r1 = Avx2.Subtract(x, a);
            t1 = Avx2.Add(t1, Avx2.SumAbsoluteDifferences(Avx2.Abs(r1.AsSByte()), zero).AsUInt64());

            Vector256<byte> r3 = Avx2.Add(Avx2.Subtract(x, Avx2.Average(a, b)), Avx2.And(Avx2.Xor(a, b), one));
            t3 = Avx2.Add(t3, Avx2.SumAbsoluteDifferences(Avx2.Abs(r3.AsSByte()), zero).AsUInt64());

            Vector256<byte> maxbc = Avx2.Max(b, c);
            Vector256<byte> minbc = Avx2.Min(b, c);
            Vector256<byte> maxac = Avx2.Max(a, c);
            Vector256<byte> minac = Avx2.Min(a, c);
            Vector256<byte> pa = Avx2.Subtract(maxbc, minbc);
            Vector256<byte> pb = Avx2.Subtract(maxac, minac);
            Vector256<byte> minPaPb = Avx2.Min(pa, pb);
            Vector256<byte> sameSign = Avx2.CompareEqual(Avx2.CompareEqual(maxbc, b), Avx2.CompareEqual(maxac, a));
            Vector256<byte> pc = Avx2.Or(Avx2.Subtract(Avx2.Max(pa, pb), minPaPb), sameSign);
            Vector256<byte> minAll = Avx2.Min(minPaPb, pc);
            Vector256<byte> useA = Avx2.CompareEqual(minAll, pa);
            Vector256<byte> useB = Avx2.CompareEqual(minAll, pb);
            Vector256<byte> pred = Avx2.BlendVariable(Avx2.BlendVariable(c, b, useB), a, useA);
            Vector256<byte> r4 = Avx2.Subtract(x, pred);
            t4 = Avx2.Add(t4, Avx2.SumAbsoluteDifferences(Avx2.Abs(r4.AsSByte()), zero).AsUInt64());
        }

        long s0 = (long)(t0.GetElement(0) + t0.GetElement(1) + t0.GetElement(2) + t0.GetElement(3));
        long s1 = (long)(t1.GetElement(0) + t1.GetElement(1) + t1.GetElement(2) + t1.GetElement(3));
        long s3 = (long)(t3.GetElement(0) + t3.GetElement(1) + t3.GetElement(2) + t3.GetElement(3));
        long s4 = (long)(t4.GetElement(0) + t4.GetElement(1) + t4.GetElement(2) + t4.GetElement(3));

        for (; i < stride; i++)
        {
            int x = current[i], a = current[i - bpp], b = previous[i], c = previous[i - bpp];
            byte v0 = (byte)x;
            byte v1 = (byte)(x - a);
            byte v3 = (byte)(x - ((a + b) >> 1));
            int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            byte v4 = (byte)(x - (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
            s0 += v0 < 128 ? v0 : 256 - v0;
            s1 += v1 < 128 ? v1 : 256 - v1;
            s3 += v3 < 128 ? v3 : 256 - v3;
            s4 += v4 < 128 ? v4 : 256 - v4;
        }

        int best = 2;
        long bestSum = upSum;
        if (s0 < bestSum || (s0 == bestSum && 0 < best)) { bestSum = s0; best = 0; }
        if (s1 < bestSum || (s1 == bestSum && 1 < best)) { bestSum = s1; best = 1; }
        if (s3 < bestSum || (s3 == bestSum && 3 < best)) { bestSum = s3; best = 3; }
        if (s4 < bestSum || (s4 == bestSum && 4 < best)) { best = 4; }
        return best;
    }

    // Store-free signed-residual L1 norm of a PNG filter over a row, aborting early as soon as total strictly exceeds maxSum.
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
                    Vector256<byte> one = Vector256.Create((byte)1);
                    for (; i <= stride - 32; i += 32)
                    {
                        Vector256<byte> x = Avx.LoadVector256(current + i);
                        Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i);
                        Vector256<byte> result = Avx2.Add(Avx2.Subtract(x, Avx2.Average(a, b)), Avx2.And(Avx2.Xor(a, b), one));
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
                        Vector256<byte> maxbc = Avx2.Max(b, c), minbc = Avx2.Min(b, c);
                        Vector256<byte> maxac = Avx2.Max(a, c), minac = Avx2.Min(a, c);
                        Vector256<byte> pa = Avx2.Subtract(maxbc, minbc);
                        Vector256<byte> pb = Avx2.Subtract(maxac, minac);
                        Vector256<byte> minPaPb = Avx2.Min(pa, pb);
                        Vector256<byte> sameSign = Avx2.CompareEqual(Avx2.CompareEqual(maxbc, b), Avx2.CompareEqual(maxac, a));
                        Vector256<byte> pc = Avx2.Or(Avx2.Subtract(Avx2.Max(pa, pb), minPaPb), sameSign);
                        Vector256<byte> minAll = Avx2.Min(minPaPb, pc);
                        Vector256<byte> useA = Avx2.CompareEqual(minAll, pa);
                        Vector256<byte> useB = Avx2.CompareEqual(minAll, pb);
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
                    Vector256<byte> one = Vector256.Create((byte)1);
                    if (!sum)
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> x = Avx.LoadVector256(current + i);
                            Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i);
                            Avx.Store(target + i, Avx2.Add(Avx2.Subtract(x, Avx2.Average(a, b)), Avx2.And(Avx2.Xor(a, b), one)));
                        }
                    }
                    else
                    {
                        for (; i <= stride - 32; i += 32)
                        {
                            Vector256<byte> x = Avx.LoadVector256(current + i);
                            Vector256<byte> a = Avx.LoadVector256(current + i - bpp), b = Avx.LoadVector256(previous + i);
                            Vector256<byte> result = Avx2.Add(Avx2.Subtract(x, Avx2.Average(a, b)), Avx2.And(Avx2.Xor(a, b), one));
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
                            Vector256<byte> maxbc = Avx2.Max(b, c), minbc = Avx2.Min(b, c);
                            Vector256<byte> maxac = Avx2.Max(a, c), minac = Avx2.Min(a, c);
                            Vector256<byte> pa = Avx2.Subtract(maxbc, minbc);
                            Vector256<byte> pb = Avx2.Subtract(maxac, minac);
                            Vector256<byte> minPaPb = Avx2.Min(pa, pb);
                            Vector256<byte> sameSign = Avx2.CompareEqual(Avx2.CompareEqual(maxbc, b), Avx2.CompareEqual(maxac, a));
                            Vector256<byte> pc = Avx2.Or(Avx2.Subtract(Avx2.Max(pa, pb), minPaPb), sameSign);
                            Vector256<byte> minAll = Avx2.Min(minPaPb, pc);
                            Vector256<byte> useA = Avx2.CompareEqual(minAll, pa);
                            Vector256<byte> useB = Avx2.CompareEqual(minAll, pb);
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
                            Vector256<byte> maxbc = Avx2.Max(b, c), minbc = Avx2.Min(b, c);
                            Vector256<byte> maxac = Avx2.Max(a, c), minac = Avx2.Min(a, c);
                            Vector256<byte> pa = Avx2.Subtract(maxbc, minbc);
                            Vector256<byte> pb = Avx2.Subtract(maxac, minac);
                            Vector256<byte> minPaPb = Avx2.Min(pa, pb);
                            Vector256<byte> sameSign = Avx2.CompareEqual(Avx2.CompareEqual(maxbc, b), Avx2.CompareEqual(maxac, a));
                            Vector256<byte> pc = Avx2.Or(Avx2.Subtract(Avx2.Max(pa, pb), minPaPb), sameSign);
                            Vector256<byte> minAll = Avx2.Min(minPaPb, pc);
                            Vector256<byte> useA = Avx2.CompareEqual(minAll, pa);
                            Vector256<byte> useB = Avx2.CompareEqual(minAll, pb);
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
                // Cap chunks at 1024 * 32 = 32,768 bytes (vps max lane = 1,068,503,040 < 2^31; exact uint32 ceiling is 2052)
                // so 5120px RGB/RGBA and 8K RGB scanlines complete in a single modulo reduction per row.
                while (offset <= data.Length - 32)
                {
                    int blocks = Math.Min(1024, (data.Length - offset) >> 5);
                    Vector256<uint> vs1 = Vector256<uint>.Zero;
                    Vector256<uint> vps = Vector256<uint>.Zero;
                    Vector256<uint> vs2 = Vector256<uint>.Zero;

                    if (AvxVnni.IsSupported)
                    {
                        Vector256<uint> vs2a = Vector256<uint>.Zero;
                        Vector256<uint> vs2b = Vector256<uint>.Zero;
                        int k = 0;
                        for (; k <= blocks - 2; k += 2, offset += 64)
                        {
                            Vector256<byte> v0 = Avx.LoadVector256(ptr + offset);
                            Vector256<byte> v1 = Avx.LoadVector256(ptr + offset + 32);
                            vps = Avx2.Add(vps, vs1);
                            vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(v0, zero).AsUInt32());
                            vs2a = AvxVnni.MultiplyWideningAndAdd(vs2a.AsInt32(), v0, weights).AsUInt32();
                            vps = Avx2.Add(vps, vs1);
                            vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(v1, zero).AsUInt32());
                            vs2b = AvxVnni.MultiplyWideningAndAdd(vs2b.AsInt32(), v1, weights).AsUInt32();
                        }
                        for (; k < blocks; k++, offset += 32)
                        {
                            Vector256<byte> v = Avx.LoadVector256(ptr + offset);
                            vps = Avx2.Add(vps, vs1);
                            vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(v, zero).AsUInt32());
                            vs2a = AvxVnni.MultiplyWideningAndAdd(vs2a.AsInt32(), v, weights).AsUInt32();
                        }
                        vs2 = Avx2.Add(vs2a, vs2b);
                    }
                    else
                    {
                        for (int k = 0; k < blocks; k++, offset += 32)
                        {
                            Vector256<byte> v = Avx.LoadVector256(ptr + offset);
                            vps = Avx2.Add(vps, vs1);
                            vs1 = Avx2.Add(vs1, Avx2.SumAbsoluteDifferences(v, zero).AsUInt32());
                            Vector256<short> mad16 = Avx2.MultiplyAddAdjacent(v, weights);
                            vs2 = Avx2.Add(vs2, Avx2.MultiplyAddAdjacent(mad16, ones).AsUInt32());
                        }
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
        fixed (byte* start = data)
        {
            byte* p = start;
            int len = data.Length;

            // Hardware carry-less multiply CRC-32 (Intel reflected IEEE 802.3 0x1DB710641 4-way folding).
            if (BitConverter.IsLittleEndian && Pclmulqdq.IsSupported && Sse41.IsSupported && len >= 64)
            {
                Vector128<byte> x0 = Sse2.Xor(Sse2.LoadVector128(p), Vector128.CreateScalar(crc).AsByte());
                Vector128<byte> x1 = Sse2.LoadVector128(p + 16);
                Vector128<byte> x2 = Sse2.LoadVector128(p + 32);
                Vector128<byte> x3 = Sse2.LoadVector128(p + 48);
                p += 64;
                len -= 64;

                Vector128<ulong> k1k2 = Vector128.Create(0x0000000154442BD4ul, 0x00000001C6E41596ul);
                while (len >= 64)
                {
                    Vector128<ulong> t0 = Pclmulqdq.CarrylessMultiply(x0.AsUInt64(), k1k2, 0x11);
                    Vector128<ulong> t1 = Pclmulqdq.CarrylessMultiply(x1.AsUInt64(), k1k2, 0x11);
                    Vector128<ulong> t2 = Pclmulqdq.CarrylessMultiply(x2.AsUInt64(), k1k2, 0x11);
                    Vector128<ulong> t3 = Pclmulqdq.CarrylessMultiply(x3.AsUInt64(), k1k2, 0x11);
                    x0 = Sse2.Xor(Sse2.Xor(Pclmulqdq.CarrylessMultiply(x0.AsUInt64(), k1k2, 0x00).AsByte(), t0.AsByte()), Sse2.LoadVector128(p));
                    x1 = Sse2.Xor(Sse2.Xor(Pclmulqdq.CarrylessMultiply(x1.AsUInt64(), k1k2, 0x00).AsByte(), t1.AsByte()), Sse2.LoadVector128(p + 16));
                    x2 = Sse2.Xor(Sse2.Xor(Pclmulqdq.CarrylessMultiply(x2.AsUInt64(), k1k2, 0x00).AsByte(), t2.AsByte()), Sse2.LoadVector128(p + 32));
                    x3 = Sse2.Xor(Sse2.Xor(Pclmulqdq.CarrylessMultiply(x3.AsUInt64(), k1k2, 0x00).AsByte(), t3.AsByte()), Sse2.LoadVector128(p + 48));
                    p += 64;
                    len -= 64;
                }

                Vector128<ulong> k3k4 = Vector128.Create(0x00000001751997D0ul, 0x00000000CCAA009Eul);
                x1 = Sse2.Xor(x1, Sse2.Xor(Pclmulqdq.CarrylessMultiply(x0.AsUInt64(), k3k4, 0x00).AsByte(), Pclmulqdq.CarrylessMultiply(x0.AsUInt64(), k3k4, 0x11).AsByte()));
                x2 = Sse2.Xor(x2, Sse2.Xor(Pclmulqdq.CarrylessMultiply(x1.AsUInt64(), k3k4, 0x00).AsByte(), Pclmulqdq.CarrylessMultiply(x1.AsUInt64(), k3k4, 0x11).AsByte()));
                x3 = Sse2.Xor(x3, Sse2.Xor(Pclmulqdq.CarrylessMultiply(x2.AsUInt64(), k3k4, 0x00).AsByte(), Pclmulqdq.CarrylessMultiply(x2.AsUInt64(), k3k4, 0x11).AsByte()));

                while (len >= 16)
                {
                    x3 = Sse2.Xor(Sse2.LoadVector128(p),
                        Sse2.Xor(Pclmulqdq.CarrylessMultiply(x3.AsUInt64(), k3k4, 0x00).AsByte(),
                                 Pclmulqdq.CarrylessMultiply(x3.AsUInt64(), k3k4, 0x11).AsByte()));
                    p += 16;
                    len -= 16;
                }

                Vector128<ulong> x64 = Sse2.Xor(Pclmulqdq.CarrylessMultiply(x3.AsUInt64(), k3k4, 0x10), Sse2.ShiftRightLogical128BitLane(x3, 8).AsUInt64());
                Vector128<ulong> k5 = Vector128.Create(0x0000000163CD6124ul, 0x0000000000000000ul);
                Vector128<ulong> mask32 = Vector128.Create(0x00000000FFFFFFFFul, 0x0000000000000000ul);
                x64 = Sse2.Xor(Pclmulqdq.CarrylessMultiply(Sse2.And(x64, mask32), k5, 0x00), Sse2.ShiftRightLogical128BitLane(x64.AsByte(), 4).AsUInt64());
                Vector128<ulong> rPoly = Vector128.Create(0x00000001F7011641ul, 0x00000001DB710641ul);
                Vector128<ulong> t = Pclmulqdq.CarrylessMultiply(Sse2.And(x64, mask32), rPoly, 0x00);
                t = Pclmulqdq.CarrylessMultiply(Sse2.And(t, mask32), rPoly, 0x10);
                crc = Sse2.Xor(x64, t).AsUInt32().GetElement(1);
            }

            fixed (uint* table = CrcTable)
            {
                int i = 0;
                for (; i <= len - 8; i += 8)
                {
                    uint low = Unsafe.ReadUnaligned<uint>(p + i);
                    uint high = Unsafe.ReadUnaligned<uint>(p + i + 4);
                    if (!BitConverter.IsLittleEndian)
                    {
                        low = BinaryPrimitives.ReverseEndianness(low);
                        high = BinaryPrimitives.ReverseEndianness(high);
                    }
                    low ^= crc;
                    crc = table[(7 * 256) + (low & 0xFF)] ^ table[(6 * 256) + ((low >> 8) & 0xFF)] ^ table[(5 * 256) + ((low >> 16) & 0xFF)] ^ table[(4 * 256) + (low >> 24)] ^
                        table[(3 * 256) + (high & 0xFF)] ^ table[(2 * 256) + ((high >> 8) & 0xFF)] ^ table[256 + ((high >> 16) & 0xFF)] ^ table[high >> 24];
                }

                for (; i < len; i++) crc = table[(crc ^ p[i]) & 0xFF] ^ (crc >> 8);
            }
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
