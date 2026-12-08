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
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ShareX.HelpersLib;

// Writes image formats with the Win32 clipboard API. Avalonia synthesizes CF_DIB, CF_DIBV5 and CF_BITMAP
// from its own premultiplied, top-down 32 bpp bitmap, which Windows clipboard history and Office render
// incorrectly. Placing our own bottom-up CF_DIB lets Windows synthesize CF_BITMAP and CF_DIBV5 like
// System.Windows.Forms.Clipboard.SetImage did.
internal static class WindowsClipboard
{
    private const uint CF_DIB = 8;
    private const uint CF_HDROP = 15;
    private const uint DROPEFFECT_COPY = 1;
    private const string PreferredDropEffectFormat = "Preferred DropEffect";
    private const uint GMEM_MOVEABLE = 0x0002;
    private const int OpenRetryTimeoutMs = 650; // what 10 x Sleep(50) really waited (15.6 ms timer ticks)
    private const int OpenFastRetryMs = 20;

    internal readonly record struct Intent(long Version, uint Sequence);
    private static long requestVersion;

    // 1-slot pre-faulted GMEM_MOVEABLE DIB buffer cache to eliminate serial Windows kernel demand-zero
    // page faults on multi-monitor clipboard writes. Released automatically on idle alongside FastPngWriter.
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    private static readonly object commitSync = new();
    private static readonly object dibCacheLock = new();
    private static IntPtr cachedDibHandle;
    private static int cachedDibByteLength;
    private static int dibCacheEpoch;
    private static int dibPrewarmInFlight;
    private static int dibPrewarmTargetBytes;
    private const int MinCachedDibBytes = 1024 * 1024;
    [ThreadStatic] private static IntPtr lastTakenDibHandle;
    [ThreadStatic] private static int lastTakenDibEpoch;

    internal static int CurrentCacheEpoch
    {
        get { lock (dibCacheLock) { return dibCacheEpoch; } }
    }

    internal static int ResolveCapturedEpochForHandle(IntPtr dibHandle)
    {
        if (dibHandle != IntPtr.Zero && dibHandle == lastTakenDibHandle)
        {
            int epoch = lastTakenDibEpoch;
            lastTakenDibHandle = IntPtr.Zero;
            lastTakenDibEpoch = 0;
            return epoch;
        }
        return CurrentCacheEpoch;
    }

    internal static void PrewarmDibForSize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        long dibStride = (((long)width * 3L) + 3L) / 4L * 4L;
        long totalBytes = 40L + dibStride * height;
        if (totalBytes >= MinCachedDibBytes && totalBytes <= int.MaxValue)
        {
            SchedulePrewarmDibHGlobal((int)totalBytes);
        }
    }

    internal static IntPtr TakeOrAllocDibHGlobal(int exactByteLength)
    {
        if (exactByteLength <= 0) return IntPtr.Zero;
        int epochSnapshot;
        if (exactByteLength >= MinCachedDibBytes)
        {
            IntPtr stale = IntPtr.Zero;
            lock (dibCacheLock)
            {
                if (cachedDibHandle == IntPtr.Zero &&
                    Volatile.Read(ref dibPrewarmInFlight) != 0 &&
                    dibPrewarmTargetBytes == exactByteLength)
                {
                    // Coalesce burst captures with an already-running prewarm instead of doubling 38 MB page faults.
                    Monitor.Wait(dibCacheLock, 15);
                }

                epochSnapshot = dibCacheEpoch;
                if (cachedDibHandle != IntPtr.Zero)
                {
                    if (cachedDibByteLength == exactByteLength)
                    {
                        IntPtr hit = cachedDibHandle;
                        cachedDibHandle = IntPtr.Zero;
                        cachedDibByteLength = 0;
                        lastTakenDibHandle = hit;
                        lastTakenDibEpoch = epochSnapshot;
                        return hit;
                    }

                    stale = cachedDibHandle;
                    cachedDibHandle = IntPtr.Zero;
                    cachedDibByteLength = 0;
                }
            }

            if (stale != IntPtr.Zero)
            {
                NativeMethods.GlobalFree(stale);
            }
        }
        else
        {
            epochSnapshot = CurrentCacheEpoch;
        }

        IntPtr allocated = NativeMethods.GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)exactByteLength);
        if (allocated != IntPtr.Zero)
        {
            lastTakenDibHandle = allocated;
            lastTakenDibEpoch = epochSnapshot;
        }
        return allocated;
    }

    internal static void ReturnUnusedOrFreeDibHGlobal(IntPtr handle, int exactByteLength, int capturedEpoch)
    {
        if (handle == IntPtr.Zero) return;
        if (exactByteLength >= MinCachedDibBytes)
        {
            IntPtr displaced = IntPtr.Zero;
            bool stored = false;
            lock (dibCacheLock)
            {
                if (capturedEpoch == dibCacheEpoch &&
                    (cachedDibHandle == IntPtr.Zero || cachedDibByteLength != exactByteLength))
                {
                    displaced = cachedDibHandle;
                    cachedDibHandle = handle;
                    cachedDibByteLength = exactByteLength;
                    stored = true;
                    Monitor.PulseAll(dibCacheLock);
                }
            }

            if (stored)
            {
                if (displaced != IntPtr.Zero) NativeMethods.GlobalFree(displaced);
                return;
            }
        }

        NativeMethods.GlobalFree(handle);
    }

    internal static unsafe void SchedulePrewarmDibHGlobal(int exactByteLength)
    {
        if (exactByteLength < MinCachedDibBytes) return;
        lock (dibCacheLock)
        {
            if (cachedDibHandle != IntPtr.Zero && cachedDibByteLength == exactByteLength)
            {
                return;
            }
        }

        if (Interlocked.CompareExchange(ref dibPrewarmInFlight, 1, 0) != 0)
        {
            return;
        }

        int epochSnapshot;
        lock (dibCacheLock)
        {
            epochSnapshot = dibCacheEpoch;
            dibPrewarmTargetBytes = exactByteLength;
        }

        bool queued = ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            (int targetBytes, int expectedEpoch) = ((int, int))state;
            IntPtr handle = IntPtr.Zero;
            try
            {
                lock (dibCacheLock)
                {
                    if (expectedEpoch != dibCacheEpoch ||
                        (cachedDibHandle != IntPtr.Zero && cachedDibByteLength == targetBytes))
                    {
                        return;
                    }
                }

                handle = NativeMethods.GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)targetBytes);
                if (handle == IntPtr.Zero) return;

                IntPtr ptr = NativeMethods.GlobalLock(handle);
                if (ptr != IntPtr.Zero)
                {
                    try
                    {
                        byte* p = (byte*)ptr;
                        if (targetBytes >= 4 * 1024 * 1024)
                        {
                            int pageCount = (int)(((long)targetBytes + 4095L) >> 12);
                            int faultWorkers = Math.Clamp(Environment.ProcessorCount >> 3, 2, 4);
                            IntPtr basePtrInt = ptr;
                            System.Threading.Tasks.Parallel.For(0, faultWorkers, w =>
                            {
                                int p0 = (int)((long)pageCount * w / faultWorkers);
                                int p1 = (int)((long)pageCount * (w + 1) / faultWorkers);
                                byte* wp = (byte*)basePtrInt;
                                for (int pg = p0; pg < p1; pg++)
                                {
                                    wp[(long)pg << 12] = 0;
                                }
                            });
                        }
                        else
                        {
                            for (int offset = 0; offset < targetBytes; offset += 4096)
                            {
                                p[offset] = 0;
                            }
                        }
                        p[targetBytes - 1] = 0;
                    }
                    finally
                    {
                        NativeMethods.GlobalUnlock(handle);
                    }
                }

                IntPtr displaced = IntPtr.Zero;
                bool installed = false;
                lock (dibCacheLock)
                {
                    if (expectedEpoch == dibCacheEpoch)
                    {
                        displaced = cachedDibHandle;
                        cachedDibHandle = handle;
                        cachedDibByteLength = targetBytes;
                        handle = IntPtr.Zero;
                        installed = true;
                    }
                }

                if (displaced != IntPtr.Zero)
                {
                    NativeMethods.GlobalFree(displaced);
                }
                if (!installed && handle != IntPtr.Zero)
                {
                    NativeMethods.GlobalFree(handle);
                    handle = IntPtr.Zero;
                }
            }
            catch
            {
                if (handle != IntPtr.Zero) NativeMethods.GlobalFree(handle);
            }
            finally
            {
                lock (dibCacheLock)
                {
                    dibPrewarmTargetBytes = 0;
                    Volatile.Write(ref dibPrewarmInFlight, 0);
                    Monitor.PulseAll(dibCacheLock);
                }
            }
        }, (exactByteLength, epochSnapshot), preferLocal: false);

        if (!queued)
        {
            lock (dibCacheLock)
            {
                dibPrewarmTargetBytes = 0;
                Volatile.Write(ref dibPrewarmInFlight, 0);
                Monitor.PulseAll(dibCacheLock);
            }
        }
    }

    public static void ReleaseCachedHandles()
    {
        IntPtr dibToFree;
        lock (dibCacheLock)
        {
            dibCacheEpoch++;
            dibToFree = cachedDibHandle;
            cachedDibHandle = IntPtr.Zero;
            cachedDibByteLength = 0;
            Monitor.PulseAll(dibCacheLock);
        }

        if (dibToFree != IntPtr.Zero)
        {
            NativeMethods.GlobalFree(dibToFree);
        }
    }

    // Both calls run on the clipboard window's dispatcher. Opening for the sample preserves the contents.
    internal static Intent Register(IntPtr window)
    {
        long version = Interlocked.Increment(ref requestVersion);
        if (ShareX.AvaloniaUI.Integration.SimHarnessGuard.IsActive)
        {
            return new(version, ShareX.AvaloniaUI.Integration.SimHarnessGuard.ClipboardVirtualSequence);
        }
        if (window == IntPtr.Zero) throw new InvalidOperationException("Clipboard owner window is unavailable.");
        Open(window);
        try
        {
            // 0 is a real value: the count of clipboard changes since sign-in starts at 0. It was taken for "no access", so
            // a copy made before anything else had been copied since a restart failed (log 2026-12-04 15:46). Without
            // clipboard access OpenClipboard fails instead.
            return new(version, NativeMethods.GetClipboardSequenceNumber());
        }
        finally { NativeMethods.CloseClipboard(); }
    }

    // Lock-free intent capture for off-UI capture pipelines: GetClipboardSequenceNumber is process-safe without
    // OpenClipboard or a UI-thread hop, and Commit validates both Version and Sequence atomically inside OpenClipboard.
    internal static Intent RegisterFast()
    {
        long version = Interlocked.Increment(ref requestVersion);
        if (ShareX.AvaloniaUI.Integration.SimHarnessGuard.IsActive)
        {
            return new(version, ShareX.AvaloniaUI.Integration.SimHarnessGuard.ClipboardVirtualSequence);
        }
        // 0 is a real value (no clipboard change since sign-in); see Register.
        return new(version, NativeMethods.GetClipboardSequenceNumber());
    }

    private const int ErrorInvalidWindowHandle = 1400;

    internal static bool Commit(IntPtr window, Intent intent, ClipboardHelpers.PreparedClipboardImage image) =>
        CommitWithHandleCheck(window, intent, image, out _);

    internal static bool CommitWithHandleCheck(IntPtr window, Intent intent, ClipboardHelpers.PreparedClipboardImage image, out bool invalidWindow)
    {
        invalidWindow = false;
        if (image.DibHandle == IntPtr.Zero || image.PngHandle == IntPtr.Zero) return false;
        int committedDibBytes = image.DibByteLength > 0
            ? image.DibByteLength
            : (int)Math.Min((ulong)int.MaxValue, (ulong)NativeMethods.GlobalSize(image.DibHandle));
        int committedPngBytes = image.PngByteLength > 0
            ? image.PngByteLength
            : (int)Math.Min((ulong)int.MaxValue, (ulong)NativeMethods.GlobalSize(image.PngHandle));

        if (ShareX.AvaloniaUI.Integration.SimHarnessGuard.IsActive)
        {
            bool virtualCommitted;
            lock (commitSync)
            {
                if (Volatile.Read(ref requestVersion) != intent.Version)
                {
                    return false;
                }
                long totalBytes = (long)committedDibBytes + (long)committedPngBytes +
                    (image.HtmlHandle != IntPtr.Zero ? (long)NativeMethods.GlobalSize(image.HtmlHandle) : 0L);

                // Mirror live Win32 SetClipboardData ownership transfer 1:1 without extra managed LOH copies:
                // transfer image.PngHandle directly, consume DibHandle + HtmlHandle, and trigger background DIB prewarm.
                virtualCommitted = ShareX.AvaloniaUI.Integration.SimHarnessGuard.TryCommitVirtualClipboardImageHGlobal(
                    intent.Sequence, ref image.PngHandle, committedPngBytes, image.Formats ?? "DIB+PNG", totalBytes);
            }
            if (virtualCommitted)
            {
                FreeHGlobal(image.DibHandle);
                image.DibHandle = IntPtr.Zero;
                if (image.HtmlHandle != IntPtr.Zero)
                {
                    FreeHGlobal(image.HtmlHandle);
                    image.HtmlHandle = IntPtr.Zero;
                }
                if (committedDibBytes >= MinCachedDibBytes)
                {
                    SchedulePrewarmDibHGlobal(committedDibBytes);
                }
            }
            return virtualCommitted;
        }
        if (window == IntPtr.Zero || !IsWindow(window))
        {
            invalidWindow = true;
            return false;
        }
        uint png = RegisterFormat(ClipboardHelpers.FORMAT_PNG);
        uint html = image.HtmlHandle == IntPtr.Zero ? 0 : RegisterFormat(ClipboardDataFormats.Html);
        bool committed = false;
        lock (commitSync)
        {
            if (!IsWindow(window))
            {
                invalidWindow = true;
                return false;
            }
            try
            {
                Open(window);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorInvalidWindowHandle)
            {
                invalidWindow = true;
                return false;
            }
            try
            {
                // Check only request version and OS clipboard sequence number: when a prior clipboard owner window
                // closes, Windows resets GetClipboardOwner() to NULL without modifying clipboard contents or sequence.
                if (Volatile.Read(ref requestVersion) != intent.Version || NativeMethods.GetClipboardSequenceNumber() != intent.Sequence) return false;
                if (!NativeMethods.EmptyClipboard()) throw new Win32Exception();
                SetHandle(CF_DIB, ref image.DibHandle);
                SetHandle(png, ref image.PngHandle);
                if (html != 0) SetHandle(html, ref image.HtmlHandle);
                committed = true;
                return true;
            }
            finally
            {
                NativeMethods.CloseClipboard();
                if (committed && committedDibBytes >= MinCachedDibBytes)
                {
                    SchedulePrewarmDibHGlobal(committedDibBytes);
                }
            }
        }
    }

    // Places existing file/folder paths on the Win32 clipboard strictly as CF_HDROP (+ Preferred DropEffect = COPY)
    // with no image/DIB formats, so Ctrl+V in web apps pastes the actual file rather than a raw bitmap.
    internal static bool SetFiles(IntPtr window, string[] paths) => SetFiles(window, paths, out _, out _);

    internal static bool SetFiles(IntPtr window, string[] paths, out int writtenCount, out string firstPath)
    {
        writtenCount = 0;
        firstPath = null;
        if (window == IntPtr.Zero || paths == null || paths.Length == 0) return false;

        List<string> fullPaths = new(paths.Length);
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string fullPath = Path.GetFullPath(path);
            if (File.Exists(fullPath) || Directory.Exists(fullPath))
            {
                fullPaths.Add(fullPath);
            }
        }

        if (fullPaths.Count == 0) return false;

        IntPtr dropHandle = CreateDropFilesHGlobal(fullPaths);
        IntPtr dropEffectHandle = IntPtr.Zero;
        try
        {
            Span<byte> dropEffect = stackalloc byte[4];
            BitConverter.TryWriteBytes(dropEffect, DROPEFFECT_COPY);
            dropEffectHandle = AllocHGlobal(dropEffect);

            if (ShareX.AvaloniaUI.Integration.SimHarnessGuard.IsActive)
            {
                Interlocked.Increment(ref requestVersion);
                long totalBytes = (long)NativeMethods.GlobalSize(dropHandle) + (long)NativeMethods.GlobalSize(dropEffectHandle);
                ShareX.AvaloniaUI.Integration.SimHarnessGuard.VirtualClipboardSetFiles(fullPaths.ToArray(), totalBytes);
                writtenCount = fullPaths.Count;
                firstPath = fullPaths[0];
                return true;
            }

            uint dropEffectFormat = RegisterFormat(PreferredDropEffectFormat);

            Open(window);
            try
            {
                // Advance requestVersion under the clipboard lock so any concurrent overlapped bitmap copy sees
                // the newer clipboard write and does not overwrite CF_HDROP.
                Interlocked.Increment(ref requestVersion);
                if (!NativeMethods.EmptyClipboard()) throw new Win32Exception();
                SetHandle(CF_HDROP, ref dropHandle);
                SetHandle(dropEffectFormat, ref dropEffectHandle);
                writtenCount = fullPaths.Count;
                firstPath = fullPaths[0];
                return true;
            }
            finally { NativeMethods.CloseClipboard(); }
        }
        finally
        {
            FreeHGlobal(dropHandle);
            FreeHGlobal(dropEffectHandle);
        }
    }

    private static IntPtr CreateDropFilesHGlobal(List<string> fullPaths)
    {
        return AllocHGlobal(CreateDropFilesBuffer(fullPaths));
    }

    internal static byte[] CreateDropFilesBuffer(IReadOnlyList<string> fullPaths)
    {
        const int dropFilesHeaderBytes = 20; // sizeof(DROPFILES): DWORD pFiles, POINT pt, BOOL fNC, BOOL fWide
        int totalBytes = dropFilesHeaderBytes + 2; // +2 for trailing UTF-16LE null terminator
        foreach (string path in fullPaths)
        {
            totalBytes = checked(totalBytes + (path.Length + 1) * 2);
        }

        byte[] buffer = new byte[totalBytes];
        BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), (uint)dropFilesHeaderBytes); // pFiles
        // pt.x (4..7), pt.y (8..11), fNC (12..15) stay 0
        BitConverter.TryWriteBytes(buffer.AsSpan(16, 4), 1); // fWide = TRUE (UTF-16LE)

        int offset = dropFilesHeaderBytes;
        foreach (string path in fullPaths)
        {
            offset += Encoding.Unicode.GetBytes(path, buffer.AsSpan(offset));
            offset += 2; // null terminator for this path (buffer is zero-initialized)
        }

        return buffer;
    }

    public static unsafe IntPtr AllocLockedHGlobal(int byteLength, out byte* lockedPointer)
    {
        lockedPointer = null;
        if (byteLength <= 0) return IntPtr.Zero;
        IntPtr handle = NativeMethods.GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)byteLength);
        if (handle == IntPtr.Zero) throw new Win32Exception();
        IntPtr pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(handle);
            throw new Win32Exception();
        }
        lockedPointer = (byte*)pointer;
        return handle;
    }

    public static void UnlockHGlobal(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    public static unsafe IntPtr AllocHGlobal(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return IntPtr.Zero;
        IntPtr handle = NativeMethods.GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (handle == IntPtr.Zero) throw new Win32Exception();
        try
        {
            IntPtr pointer = NativeMethods.GlobalLock(handle);
            if (pointer == IntPtr.Zero) throw new Win32Exception();
            try
            {
                data.CopyTo(new Span<byte>((void*)pointer, data.Length));
            }
            finally
            {
                NativeMethods.GlobalUnlock(handle);
            }
            return handle;
        }
        catch
        {
            NativeMethods.GlobalFree(handle);
            throw;
        }
    }

    public static void FreeHGlobal(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            NativeMethods.GlobalFree(handle);
        }
    }

    private static void Open(IntPtr owner)
    {
        // Another process may briefly hold the clipboard, for example a clipboard manager reading our last copy. Such a
        // hold usually ends within a millisecond or two, so retry closely for the first 20 ms: a Thread.Sleep(50) here
        // cost ~62 ms (whole 15.6 ms timer ticks) on the UI thread. After that, back off, ~650 ms in all as before.
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            if (NativeMethods.OpenClipboard(owner)) return;
            int lastErr = Marshal.GetLastWin32Error();
            if (lastErr == ErrorInvalidWindowHandle) throw new Win32Exception(lastErr);
            double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (elapsedMs >= OpenRetryTimeoutMs) throw new Win32Exception(lastErr);
            if (elapsedMs < OpenFastRetryMs)
            {
                Thread.SpinWait(200);
                Thread.Yield();
            }
            else
            {
                Thread.Sleep(10);
            }
        }
    }

    private static uint RegisterFormat(string name)
    {
        uint format = NativeMethods.RegisterClipboardFormat(name);
        if (format == 0) throw new Win32Exception();
        return format;
    }

    private static void SetHandle(uint format, ref IntPtr handle)
    {
        if (NativeMethods.SetClipboardData(format, handle) == IntPtr.Zero) throw new Win32Exception();
        // The system owns the memory once SetClipboardData succeeds.
        handle = IntPtr.Zero;
    }
}
