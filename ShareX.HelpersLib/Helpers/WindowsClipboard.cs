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
using System.ComponentModel;
using System.Threading;

namespace ShareX.HelpersLib;

// Writes image formats with the Win32 clipboard API. Avalonia synthesizes CF_DIB, CF_DIBV5 and CF_BITMAP
// from its own premultiplied, top-down 32 bpp bitmap, which Windows clipboard history and Office render
// incorrectly. Placing our own bottom-up CF_DIB lets Windows synthesize CF_BITMAP and CF_DIBV5 like
// System.Windows.Forms.Clipboard.SetImage did.
internal static class WindowsClipboard
{
    private const uint CF_DIB = 8;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const int OpenRetryCount = 10;
    private const int OpenRetryDelay = 50;

    internal readonly record struct Intent(long Version, uint Sequence);
    private static long requestVersion;

    // Both calls run on the clipboard window's dispatcher. Opening for the sample preserves the contents.
    internal static Intent Register(IntPtr window)
    {
        long version = Interlocked.Increment(ref requestVersion);
        if (window == IntPtr.Zero) throw new InvalidOperationException("Clipboard owner window is unavailable.");
        Open(window);
        try
        {
            uint sequence = NativeMethods.GetClipboardSequenceNumber();
            if (sequence == 0) throw new InvalidOperationException("Clipboard sequence is unavailable.");
            return new(version, sequence);
        }
        finally { NativeMethods.CloseClipboard(); }
    }

    // Lock-free intent capture for off-UI capture pipelines: GetClipboardSequenceNumber is process-safe without
    // OpenClipboard or a UI-thread hop, and Commit validates both Version and Sequence atomically inside OpenClipboard.
    internal static Intent RegisterFast()
    {
        long version = Interlocked.Increment(ref requestVersion);
        uint sequence = NativeMethods.GetClipboardSequenceNumber();
        if (sequence == 0) throw new InvalidOperationException("Clipboard sequence is unavailable.");
        return new(version, sequence);
    }

    internal static bool Commit(IntPtr window, Intent intent, ClipboardHelpers.PreparedClipboardImage image)
    {
        if (window == IntPtr.Zero || image.DibHandle == IntPtr.Zero || image.PngHandle == IntPtr.Zero) return false;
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
        // Another process may briefly hold the clipboard, for example a clipboard manager reading our last copy.
        for (int i = 0; ; i++)
        {
            if (NativeMethods.OpenClipboard(owner)) return;
            if (i >= OpenRetryCount) throw new Win32Exception();
            Thread.Sleep(OpenRetryDelay);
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
