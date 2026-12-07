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

    internal static bool Commit(IntPtr window, Intent intent, ClipboardHelpers.PreparedClipboardImage image)
    {
        if (image.DibHandle == IntPtr.Zero || image.PngHandle == IntPtr.Zero) return false;
        if (ShareX.AvaloniaUI.Integration.SimHarnessGuard.IsActive)
        {
            if (Volatile.Read(ref requestVersion) != intent.Version ||
                ShareX.AvaloniaUI.Integration.SimHarnessGuard.ClipboardVirtualSequence != intent.Sequence)
            {
                return false;
            }
            long totalBytes = (long)NativeMethods.GlobalSize(image.DibHandle) + (long)NativeMethods.GlobalSize(image.PngHandle) +
                (image.HtmlHandle != IntPtr.Zero ? (long)NativeMethods.GlobalSize(image.HtmlHandle) : 0L);
            byte[] pngCopy = image.Png.Array != null && image.Png.Count > 0 ? image.Png.ToArray() : null;
            ShareX.AvaloniaUI.Integration.SimHarnessGuard.VirtualClipboardSetImage(pngCopy, image.Formats ?? "DIB+PNG", totalBytes);
            // Caller's using(PreparedClipboardImage) frees the HGLOBALs cleanly since OS did not take ownership.
            return true;
        }
        if (window == IntPtr.Zero) return false;
        uint png = RegisterFormat(ClipboardHelpers.FORMAT_PNG);
        uint html = image.HtmlHandle == IntPtr.Zero ? 0 : RegisterFormat(ClipboardDataFormats.Html);
        Open(window);
        try
        {
            // Check only request version and OS clipboard sequence number: when a prior clipboard owner window
            // closes, Windows resets GetClipboardOwner() to NULL without modifying clipboard contents or sequence.
            if (Volatile.Read(ref requestVersion) != intent.Version || NativeMethods.GetClipboardSequenceNumber() != intent.Sequence) return false;
            if (!NativeMethods.EmptyClipboard()) throw new Win32Exception();
            SetHandle(CF_DIB, ref image.DibHandle);
            SetHandle(png, ref image.PngHandle);
            if (html != 0) SetHandle(html, ref image.HtmlHandle);
            return true;
        }
        finally { NativeMethods.CloseClipboard(); }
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
            double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (elapsedMs >= OpenRetryTimeoutMs) throw new Win32Exception();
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
