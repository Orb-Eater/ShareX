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

#nullable enable

using Avalonia.Controls;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace ShareX.AvaloniaUI.Integration;

/// <summary>
/// Opt-in zero-interference isolation guard for automated WinSta0\Default simulation and benchmark runs
/// (scoped to ShareXSimBench and guarded ShareX windows: RegionCaptureWindow, EditorWindow,
/// ScrollingCaptureWindow, ScrollingCaptureRegionWindow, DesktopServices._serviceWindow, and IdleMemoryCoordinator
/// janitor windows). Strictly inactive unless SHAREX_SIM_HARNESS=1 is set at process launch (zero overhead in
/// normal runs). Virtualizes WinSta0-global state (ClipCursor, SetCursorPos, SendInput, OS Clipboard, focus grabs,
/// LL hooks) and enforces fail-closed DWMWA_CLOAK + WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW.
/// </summary>
public static class SimHarnessGuard
{
    public static readonly bool IsActive =
        string.Equals(Environment.GetEnvironmentVariable("SHAREX_SIM_HARNESS"), "1", StringComparison.Ordinal);

    private const int GwlExStyle = -20;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExAppWindow = 0x00040000;
    private const uint WsExNoActivate = 0x08000000;
    private const uint WmShowWindow = 0x0018;
    private const uint WmMouseActivate = 0x0021;
    private const uint WmWindowPosChanging = 0x0046;
    private const uint WmNcHitTest = 0x0084;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const int MouseActivateNoActivate = 3;
    private const int DwmwaCloak = 13;
    private const int DwmwaCloaked = 14;
    private static readonly IntPtr HitTestTransparent = new(-1);
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNoTopmost = new(-2);

    private static readonly ConditionalWeakTable<Window, object> GuardedWindows = new();
    private static readonly object ClipboardLock = new();

    private static int _clipCursorBlockedCount;
    private static int _setCursorPosBlockedCount;
    private static int _sendInputBlockedCount;
    private static int _focusCallBlockedCount;
    private static int _escapeHookBlockedCount;
    private static int _nativeClipboardBlockedCount;
    private static int _clipboardVirtualWriteCount;
    private static int _clipboardVirtualReadCount;
    private static int _clipboardVirtualClearCount;
    private static int _clipboardVirtualSequence = 1;
    private static int _cloakedWindowGuardAppliedCount;
    private static int _cloakedWindowVerifiedCount;
    private static int _cloakVerificationFailedCount;

    private static string? _virtualClipboardText;
    private static byte[]? _virtualClipboardPng;
    private static IntPtr _virtualClipboardPngHGlobal;
    private static int _virtualClipboardPngHGlobalLength;
    private static string[]? _virtualClipboardFiles;
    private static string _lastVirtualClipboardFormats = "";
    private static long _lastVirtualClipboardBytes;

    public static int ClipCursorBlockedCount => Volatile.Read(ref _clipCursorBlockedCount);
    public static int SetCursorPosBlockedCount => Volatile.Read(ref _setCursorPosBlockedCount);
    public static int SendInputBlockedCount => Volatile.Read(ref _sendInputBlockedCount);
    public static int FocusCallBlockedCount => Volatile.Read(ref _focusCallBlockedCount);
    public static int EscapeHookBlockedCount => Volatile.Read(ref _escapeHookBlockedCount);
    public static int NativeClipboardBlockedCount => Volatile.Read(ref _nativeClipboardBlockedCount);
    public static int ClipboardVirtualWriteCount => Volatile.Read(ref _clipboardVirtualWriteCount);
    public static int ClipboardVirtualReadCount => Volatile.Read(ref _clipboardVirtualReadCount);
    public static int ClipboardVirtualClearCount => Volatile.Read(ref _clipboardVirtualClearCount);
    public static uint ClipboardVirtualSequence => unchecked((uint)Volatile.Read(ref _clipboardVirtualSequence));
    public static int CloakedWindowGuardAppliedCount => Volatile.Read(ref _cloakedWindowGuardAppliedCount);
    public static int CloakedWindowVerifiedCount => Volatile.Read(ref _cloakedWindowVerifiedCount);
    public static int CloakVerificationFailedCount => Volatile.Read(ref _cloakVerificationFailedCount);

    public static string LastVirtualClipboardFormats
    {
        get { lock (ClipboardLock) { return _lastVirtualClipboardFormats; } }
    }

    public static long LastVirtualClipboardBytes
    {
        get { lock (ClipboardLock) { return _lastVirtualClipboardBytes; } }
    }

    public static void ResetTelemetry()
    {
        Interlocked.Exchange(ref _clipCursorBlockedCount, 0);
        Interlocked.Exchange(ref _setCursorPosBlockedCount, 0);
        Interlocked.Exchange(ref _sendInputBlockedCount, 0);
        Interlocked.Exchange(ref _focusCallBlockedCount, 0);
        Interlocked.Exchange(ref _escapeHookBlockedCount, 0);
        Interlocked.Exchange(ref _nativeClipboardBlockedCount, 0);
        Interlocked.Exchange(ref _clipboardVirtualWriteCount, 0);
        Interlocked.Exchange(ref _clipboardVirtualReadCount, 0);
        Interlocked.Exchange(ref _clipboardVirtualClearCount, 0);
        Interlocked.Exchange(ref _cloakedWindowGuardAppliedCount, 0);
        Interlocked.Exchange(ref _cloakedWindowVerifiedCount, 0);
        Interlocked.Exchange(ref _cloakVerificationFailedCount, 0);
        lock (ClipboardLock)
        {
            FreeVirtualPngHGlobalLocked();
            _virtualClipboardText = null;
            _virtualClipboardPng = null;
            _virtualClipboardFiles = null;
            _lastVirtualClipboardFormats = "";
            _lastVirtualClipboardBytes = 0;
        }
    }

    private static void FreeVirtualPngHGlobalLocked()
    {
        if (_virtualClipboardPngHGlobal != IntPtr.Zero)
        {
            GlobalFree(_virtualClipboardPngHGlobal);
            _virtualClipboardPngHGlobal = IntPtr.Zero;
            _virtualClipboardPngHGlobalLength = 0;
        }
    }

    public static void RecordClipCursorBlocked() => Interlocked.Increment(ref _clipCursorBlockedCount);
    public static void RecordSetCursorPosBlocked() => Interlocked.Increment(ref _setCursorPosBlockedCount);
    public static void RecordSendInputBlocked() => Interlocked.Increment(ref _sendInputBlockedCount);
    public static void RecordFocusCallBlocked() => Interlocked.Increment(ref _focusCallBlockedCount);
    public static void RecordEscapeHookBlocked() => Interlocked.Increment(ref _escapeHookBlockedCount);
    public static void RecordNativeClipboardBlocked() => Interlocked.Increment(ref _nativeClipboardBlockedCount);

    public static void VirtualClipboardClear()
    {
        lock (ClipboardLock)
        {
            FreeVirtualPngHGlobalLocked();
            _virtualClipboardText = null;
            _virtualClipboardPng = null;
            _virtualClipboardFiles = null;
            _lastVirtualClipboardFormats = "";
            _lastVirtualClipboardBytes = 0;
            Interlocked.Increment(ref _clipboardVirtualClearCount);
            Interlocked.Increment(ref _clipboardVirtualSequence);
        }
    }

    public static bool VirtualClipboardSetText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        lock (ClipboardLock)
        {
            FreeVirtualPngHGlobalLocked();
            _virtualClipboardText = text;
            _virtualClipboardPng = null;
            _virtualClipboardFiles = null;
            _lastVirtualClipboardFormats = "Text";
            _lastVirtualClipboardBytes = text.Length * 2L;
            Interlocked.Increment(ref _clipboardVirtualWriteCount);
            Interlocked.Increment(ref _clipboardVirtualSequence);
        }
        return true;
    }

    public static string? VirtualClipboardGetText()
    {
        Interlocked.Increment(ref _clipboardVirtualReadCount);
        lock (ClipboardLock) { return _virtualClipboardText; }
    }

    public static bool VirtualClipboardSetImage(byte[]? pngBytes, string formats, long totalBytes)
    {
        if ((pngBytes == null || pngBytes.Length == 0) && totalBytes <= 0) return false;
        lock (ClipboardLock)
        {
            FreeVirtualPngHGlobalLocked();
            _virtualClipboardText = null;
            _virtualClipboardPng = pngBytes != null ? (byte[])pngBytes.Clone() : null;
            _virtualClipboardFiles = null;
            _lastVirtualClipboardFormats = formats ?? "";
            _lastVirtualClipboardBytes = totalBytes;
            Interlocked.Increment(ref _clipboardVirtualWriteCount);
            Interlocked.Increment(ref _clipboardVirtualSequence);
        }
        return true;
    }

    public static bool TryCommitVirtualClipboardImage(uint expectedSequence, byte[]? pngBytes, string formats, long totalBytes)
    {
        lock (ClipboardLock)
        {
            if (unchecked((uint)Volatile.Read(ref _clipboardVirtualSequence)) != expectedSequence)
            {
                return false;
            }
            FreeVirtualPngHGlobalLocked();
            _virtualClipboardText = null;
            _virtualClipboardPng = pngBytes != null ? (byte[])pngBytes.Clone() : null;
            _virtualClipboardFiles = null;
            _lastVirtualClipboardFormats = formats ?? "";
            _lastVirtualClipboardBytes = totalBytes;
            Interlocked.Increment(ref _clipboardVirtualWriteCount);
            Interlocked.Increment(ref _clipboardVirtualSequence);
            return true;
        }
    }

    public static bool TryCommitVirtualClipboardImageHGlobal(uint expectedSequence, ref IntPtr pngHGlobal, int pngByteLength, string formats, long totalBytes)
    {
        if (pngHGlobal == IntPtr.Zero || pngByteLength <= 0) return false;
        IntPtr oldPngToFree = IntPtr.Zero;
        lock (ClipboardLock)
        {
            if (unchecked((uint)Volatile.Read(ref _clipboardVirtualSequence)) != expectedSequence)
            {
                return false;
            }
            oldPngToFree = _virtualClipboardPngHGlobal;
            _virtualClipboardPngHGlobal = pngHGlobal;
            _virtualClipboardPngHGlobalLength = pngByteLength;
            pngHGlobal = IntPtr.Zero;
            _virtualClipboardText = null;
            _virtualClipboardPng = null;
            _virtualClipboardFiles = null;
            _lastVirtualClipboardFormats = formats ?? "";
            _lastVirtualClipboardBytes = totalBytes;
            Interlocked.Increment(ref _clipboardVirtualWriteCount);
            Interlocked.Increment(ref _clipboardVirtualSequence);
        }
        if (oldPngToFree != IntPtr.Zero)
        {
            GlobalFree(oldPngToFree);
        }
        return true;
    }

    public static byte[]? VirtualClipboardGetImage()
    {
        Interlocked.Increment(ref _clipboardVirtualReadCount);
        lock (ClipboardLock)
        {
            if (_virtualClipboardPng != null)
            {
                return (byte[])_virtualClipboardPng.Clone();
            }
            if (_virtualClipboardPngHGlobal != IntPtr.Zero && _virtualClipboardPngHGlobalLength > 0)
            {
                IntPtr ptr = GlobalLock(_virtualClipboardPngHGlobal);
                if (ptr != IntPtr.Zero)
                {
                    try
                    {
                        byte[] copy = new byte[_virtualClipboardPngHGlobalLength];
                        Marshal.Copy(ptr, copy, 0, _virtualClipboardPngHGlobalLength);
                        return copy;
                    }
                    finally
                    {
                        GlobalUnlock(_virtualClipboardPngHGlobal);
                    }
                }
            }
            return null;
        }
    }

    public static bool VirtualClipboardSetFiles(string[]? paths, long totalBytes)
    {
        if (paths == null || paths.Length == 0) return false;
        lock (ClipboardLock)
        {
            FreeVirtualPngHGlobalLocked();
            _virtualClipboardText = null;
            _virtualClipboardPng = null;
            _virtualClipboardFiles = (string[])paths.Clone();
            _lastVirtualClipboardFormats = "CF_HDROP";
            _lastVirtualClipboardBytes = totalBytes;
            Interlocked.Increment(ref _clipboardVirtualWriteCount);
            Interlocked.Increment(ref _clipboardVirtualSequence);
        }
        return true;
    }

    public static string[]? VirtualClipboardGetFiles()
    {
        Interlocked.Increment(ref _clipboardVirtualReadCount);
        lock (ClipboardLock) { return _virtualClipboardFiles != null ? (string[])_virtualClipboardFiles.Clone() : null; }
    }

    public static bool VirtualClipboardHasText()
    {
        lock (ClipboardLock) { return !string.IsNullOrEmpty(_virtualClipboardText); }
    }

    public static bool VirtualClipboardHasImage()
    {
        lock (ClipboardLock)
        {
            return _virtualClipboardPng is { Length: > 0 } ||
                   (_virtualClipboardPngHGlobal != IntPtr.Zero && _virtualClipboardPngHGlobalLength > 0) ||
                   _lastVirtualClipboardFormats.Contains("DIB", StringComparison.Ordinal);
        }
    }

    public static bool VirtualClipboardHasFiles()
    {
        lock (ClipboardLock) { return _virtualClipboardFiles is { Length: > 0 }; }
    }

    /// <summary>
    /// Enforces DWMWA_CLOAK + WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW and click/activation blocking
    /// on an Avalonia window before it is ever shown on WinSta0\Default. Returns true when either no HWND exists yet
    /// (guarded via WndProc/styles callbacks) or the existing HWND was cloaked and verified.
    /// </summary>
    public static bool ApplyCloakedWindowGuards(Window window)
    {
        if (!IsActive || !OperatingSystem.IsWindows() || window == null)
        {
            return true;
        }

        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Topmost = false;

        if (!GuardedWindows.TryGetValue(window, out _))
        {
            GuardedWindows.Add(window, new object());
            Interlocked.Increment(ref _cloakedWindowGuardAppliedCount);

            Win32Properties.AddWindowStylesCallback(window, OnWindowStyles);
            Win32Properties.AddWndProcHookCallback(window, OnWndProc);
            window.Opened += OnGuardedWindowOpened;
        }

        IntPtr handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        return handle == IntPtr.Zero || EnsureHandleCloaked(handle);
    }

    public static bool EnsureWindowCloakedAndVerified(Window window)
    {
        if (!IsActive || !OperatingSystem.IsWindows() || window == null)
        {
            return true;
        }

        IntPtr handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            Interlocked.Increment(ref _cloakVerificationFailedCount);
            return false;
        }

        bool ok = EnsureHandleCloaked(handle);
        if (ok)
        {
            Interlocked.Increment(ref _cloakedWindowVerifiedCount);
        }
        else
        {
            Interlocked.Increment(ref _cloakVerificationFailedCount);
        }
        return ok;
    }

    public static bool EnsureHandleCloaked(IntPtr handle)
    {
        if (!IsActive || !OperatingSystem.IsWindows() || handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            ApplyExStyleFlags(handle);
            int cloak = 1;
            if (DwmSetWindowAttribute(handle, DwmwaCloak, ref cloak, sizeof(int)) != 0)
            {
                return false;
            }
            return DwmGetWindowAttribute(handle, DwmwaCloaked, out int cloakedState, sizeof(int)) == 0 && cloakedState != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void OnGuardedWindowOpened(object? sender, EventArgs e)
    {
        if (sender is Window w && !EnsureWindowCloakedAndVerified(w))
        {
            try { w.Hide(); } catch { }
        }
    }

    private static (uint style, uint exStyle) OnWindowStyles(uint style, uint exStyle)
    {
        uint guarded = (exStyle | WsExNoActivate | WsExTransparent | WsExToolWindow) & ~WsExAppWindow;
        return (style, guarded);
    }

    private static unsafe IntPtr OnWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmNcHitTest)
        {
            handled = true;
            return HitTestTransparent;
        }

        if (msg == WmMouseActivate)
        {
            handled = true;
            return new IntPtr(MouseActivateNoActivate);
        }

        if (msg == WmShowWindow && wParam != IntPtr.Zero)
        {
            if (!EnsureHandleCloaked(hWnd))
            {
                Interlocked.Increment(ref _cloakVerificationFailedCount);
            }
        }
        else if (msg == WmWindowPosChanging && lParam != IntPtr.Zero)
        {
            WINDOWPOS* wp = (WINDOWPOS*)lParam;
            wp->flags |= SwpNoActivate;
            if ((wp->flags & SwpShowWindow) != 0)
            {
                if (!EnsureHandleCloaked(hWnd))
                {
                    // Fail closed: suppress showing an uncloaked window on WinSta0\Default.
                    wp->flags &= ~SwpShowWindow;
                    Interlocked.Increment(ref _cloakVerificationFailedCount);
                }
            }
            if ((wp->flags & SwpNoZOrder) == 0 && wp->hwndInsertAfter == HwndTopmost)
            {
                wp->hwndInsertAfter = HwndNoTopmost;
            }
        }

        return IntPtr.Zero;
    }

    private static void ApplyExStyleFlags(IntPtr handle)
    {
        long current = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        long desired = (current | WsExNoActivate | WsExTransparent | WsExToolWindow) & ~(long)WsExAppWindow;
        if (desired != current)
        {
            SetWindowLongPtr(handle, GwlExStyle, new IntPtr(desired));
            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);
}
