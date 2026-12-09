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

using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ShareX.HelpersLib;

/// <summary>
/// Process-wide lightweight Win32 HWND_MESSAGE owner for OpenClipboard/EmptyClipboard/SetClipboardData.
/// Owned exclusively by Avalonia's UI thread (which runs the process Win32 message loop), uses native
/// user32!DefWindowProcW (zero managed reverse-P/Invoke, zero GC-pause or CLR-shutdown hazards), and is
/// invisible/unenumerable by OS design (EnumDesktopWindows/EnumWindows skip HWND_MESSAGE; zero DWM surface).
/// </summary>
internal static unsafe class WindowsClipboardOwner
{
    private const string ClassName = "ShareX.ClipboardOwner";
    private const nint HwndMessage = -3;

    // Cross-thread published handle and shutdown flag (lock-free read/invalidate from worker threads).
    private static nint _hwnd;
    private static bool _exiting;

    // UI-thread-only authoritative state (all mutations occur exclusively on Dispatcher.UIThread).
    private static nint _uiOwnedHwnd;
    private static nint _defWndProc;
    private static bool _classRegistered;
    private static IClassicDesktopStyleApplicationLifetime? _exitHookedLifetime;

    internal static bool IsExiting => Volatile.Read(ref _exiting);

    /// <summary>Lock-free fast path for any thread.</summary>
    internal static IntPtr TryGetHandle() =>
        Volatile.Read(ref _exiting) ? IntPtr.Zero : Volatile.Read(ref _hwnd);

    /// <summary>Clears the published handle after Win32 ERROR_INVALID_WINDOW_HANDLE (1400).</summary>
    internal static void InvalidateHandle(IntPtr staleHandle)
    {
        if (staleHandle != IntPtr.Zero)
        {
            Interlocked.CompareExchange(ref _hwnd, 0, staleHandle);
        }
    }

    /// <summary>
    /// Safe no-op outside Windows, when Avalonia is uninitialized (e.g. headless console unit tests),
    /// during shutdown, or off the UI thread; otherwise lazily creates the HWND_MESSAGE owner on the UI thread.
    /// </summary>
    internal static void TryEnsureOnCurrentUiThread()
    {
        if (OperatingSystem.IsWindows() &&
            Application.Current != null &&
            !Volatile.Read(ref _exiting) &&
            Dispatcher.UIThread.CheckAccess())
        {
            EnsureOnCurrentUiThread();
        }
    }

    /// <summary>
    /// Ensures the persistent HWND_MESSAGE owner exists and is still a live Win32 window on the calling
    /// Avalonia UI thread. Returns IntPtr.Zero if non-Windows, Avalonia is uninitialized, or shutdown has begun.
    /// </summary>
    internal static IntPtr EnsureOnCurrentUiThread()
    {
        if (!OperatingSystem.IsWindows() || Application.Current == null) return IntPtr.Zero;
        Dispatcher.UIThread.VerifyAccess();

        IClassicDesktopStyleApplicationLifetime? lifetime =
            Application.Current.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        if (lifetime != null && !ReferenceEquals(_exitHookedLifetime, lifetime))
        {
            if (_exitHookedLifetime != null)
            {
                _exitHookedLifetime.Exit -= OnLifetimeExit;
            }
            Volatile.Write(ref _exiting, false);
            _exitHookedLifetime = lifetime;
            lifetime.Exit += OnLifetimeExit;
        }

        if (Volatile.Read(ref _exiting)) return IntPtr.Zero;

        // Always validate the authoritative UI-owned HWND via user-mode IsWindow so externally destroyed
        // handles self-heal without wedging UI callers, and false worker invalidations republish without leaking.
        if (_uiOwnedHwnd != 0)
        {
            if (IsWindow(_uiOwnedHwnd) != 0)
            {
                if (Volatile.Read(ref _hwnd) != _uiOwnedHwnd)
                {
                    Volatile.Write(ref _hwnd, _uiOwnedHwnd);
                }
                return _uiOwnedHwnd;
            }
            Interlocked.CompareExchange(ref _hwnd, 0, _uiOwnedHwnd);
            _uiOwnedHwnd = 0;
        }

        nint created = CreateMessageWindowOnUiThread();
        if (created != 0)
        {
            _uiOwnedHwnd = created;
            Volatile.Write(ref _hwnd, created);
        }
        return created;
    }

    /// <summary>
    /// Returns the persistent HWND_MESSAGE handle from ANY thread without running clipboard commit on the UI thread.
    /// Hits a lock-free volatile read when already created; otherwise hops once to the UI thread solely for creation.
    /// </summary>
    internal static IntPtr GetOrCreateHandle()
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _exiting)) return IntPtr.Zero;

        nint existing = Volatile.Read(ref _hwnd);
        if (existing != 0) return existing;

        if (Application.Current == null) return IntPtr.Zero;

        if (Dispatcher.UIThread.CheckAccess())
        {
            return EnsureOnCurrentUiThread();
        }

        try
        {
            return Dispatcher.UIThread.Invoke(EnsureOnCurrentUiThread, DispatcherPriority.Send);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _exiting) || Application.Current == null)
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// Marks shutdown and destroys the UI-owned HWND on the UI thread.
    /// Never acquires WindowsClipboard.commitSync (prevents AB-BA deadlock with cross-thread EmptyClipboard -> WM_DESTROYCLIPBOARD).
    /// Shutdown path: ApplicationLifecycle.OnHotkeyHostClosed -> AvaloniaBootstrapper.Shutdown -> desktop.Exit -> DestroyForShutdown.
    /// </summary>
    internal static void DestroyForShutdown()
    {
        Volatile.Write(ref _exiting, true);
        Volatile.Write(ref _hwnd, 0);

        if (!OperatingSystem.IsWindows() || Application.Current == null) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            nint owned = _uiOwnedHwnd;
            _uiOwnedHwnd = 0;
            if (owned != 0)
            {
                _ = DestroyWindow(owned);
            }
        }
    }

    /// <summary>
    /// Test-only reset on the UI thread so single-process test suites can test DestroyForShutdown()
    /// without permanently leaving _exiting == true for subsequent tests.
    /// </summary>
    internal static void ResetForTesting()
    {
        Volatile.Write(ref _hwnd, 0);
        if (OperatingSystem.IsWindows() && Application.Current != null && Dispatcher.UIThread.CheckAccess())
        {
            nint owned = _uiOwnedHwnd;
            _uiOwnedHwnd = 0;
            if (owned != 0)
            {
                _ = DestroyWindow(owned);
            }
            if (_exitHookedLifetime != null)
            {
                _exitHookedLifetime.Exit -= OnLifetimeExit;
                _exitHookedLifetime = null;
            }
        }
        Volatile.Write(ref _exiting, false);
    }

    private static void OnLifetimeExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        DestroyForShutdown();
    }

    private static nint CreateMessageWindowOnUiThread()
    {
        nint hInstance = GetModuleHandleW(0);
        if (!_classRegistered)
        {
            if (_defWndProc == 0)
            {
                if (!NativeLibrary.TryLoad("user32.dll", typeof(WindowsClipboardOwner).Assembly, DllImportSearchPath.System32, out nint hUser32))
                {
                    return 0;
                }
                if (!NativeLibrary.TryGetExport(hUser32, "DefWindowProcW", out nint proc) || proc == 0)
                {
                    NativeLibrary.Free(hUser32);
                    return 0;
                }
                _defWndProc = proc;
            }

            fixed (char* name = ClassName)
            {
                WNDCLASSEXW wc = new()
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = _defWndProc,
                    hInstance = hInstance,
                    lpszClassName = (nint)name
                };
                // If RegisterClassExW returns 0 because the class already exists in this process,
                // CreateWindowExW below still succeeds and confirms registration; on any real failure it returns 0.
                if (RegisterClassExW(&wc) != 0)
                {
                    _classRegistered = true;
                }
            }
        }

        nint created;
        fixed (char* name = ClassName)
        {
            created = CreateWindowExW(0, (nint)name, 0, 0, 0, 0, 0, 0, HwndMessage, 0, hInstance, 0);
        }

        if (created != 0)
        {
            _classRegistered = true;
        }
        return created;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    // Blittable, CharSet-independent signatures (no bool, no string, no ref/out, no SetLastError, ExactSpelling = true).
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetModuleHandleW(nint moduleName);

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ushort RegisterClassExW(WNDCLASSEXW* info);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CreateWindowExW(
        uint exStyle, nint className, nint windowName, uint style,
        int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", EntryPoint = "DestroyWindow", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DestroyWindow(nint hwnd);

    [DllImport("user32.dll", EntryPoint = "IsWindow", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int IsWindow(nint hwnd);
}
