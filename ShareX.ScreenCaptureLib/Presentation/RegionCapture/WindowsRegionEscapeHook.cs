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

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using ShareX.HelpersLib;

namespace ShareX.ScreenCaptureLib.Presentation.RegionCapture;

/// <summary>
/// Capture-scoped low-level Windows keyboard hook that intercepts <c>VK_ESCAPE</c> whenever a region capture
/// overlay is armed without Win32 foreground focus (for example, blocked by <c>ForegroundLockTimeout</c> or a
/// non-elevated always-on-top window, or an elevated window when ShareX itself runs elevated), while passing Escape
/// through to owned dialogs, focused text boxes, and OS key combinations. Windows UIPI prevents a non-elevated
/// hook from receiving keystrokes while an elevated window holds foreground focus. Installed only while capture is active.
/// </summary>
internal sealed unsafe class WindowsRegionEscapeHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const uint VK_ESCAPE = 0x1B;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const uint LLKHF_ALTDOWN = 0x20;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_APP = 0x8000;
    private const uint WM_APP_WAIT_RELEASE_AND_QUIT = WM_APP + 1;
    private const uint PM_NOREMOVE = 0x0000;
    private const uint GA_ROOTOWNER = 3;
    private const uint ReleasePollIntervalMs = 40;
    private const int MaxReleaseWaitMs = 900;
    private const uint MaxAutoRepeatGapMs = 1500;

    [ThreadStatic]
    private static WindowsRegionEscapeHook? current;

    private readonly Action _onEscapePressed;
    private readonly Thread thread;
    private readonly ManualResetEventSlim queueReady = new();

    private nint hook;
    private uint threadNativeId;
    private int abandoned;
    private int disposed;
    private int queueReadyDisposed;
    private nint activeWindowHwnd;
    private int armed;
    private int escapeKeyUpPending;
    private bool escapeKeyDownActive;
    private uint lastEscapeDownEventTime;
    private bool suppressNextEscapeKeyUp;
    private bool waitingForRelease;
    private long releaseWaitDeadlineTick;
    private nuint releaseWaitTimerId;

    private WindowsRegionEscapeHook(Action onEscapePressed)
    {
        _onEscapePressed = onEscapePressed ?? throw new ArgumentNullException(nameof(onEscapePressed));
        thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "ShareX region capture escape hook"
        };
    }

    /// <summary>Starts the capture-scoped Escape hook thread without blocking capture window creation.</summary>
    public static WindowsRegionEscapeHook Start(Action onEscapePressed, nint initialHwnd, bool initialArmed)
    {
        WindowsRegionEscapeHook instance = new(onEscapePressed);
        Volatile.Write(ref instance.activeWindowHwnd, initialHwnd);
        Volatile.Write(ref instance.armed, initialArmed ? 1 : 0);
        instance.thread.Start();
        return instance;
    }

    /// <summary>Updates the capture HWND and whether the capture can currently act on OS Escape.</summary>
    public void UpdateState(nint hwnd, bool isArmed)
    {
        Volatile.Write(ref activeWindowHwnd, hwnd);
        Volatile.Write(ref armed, isArmed ? 1 : 0);
    }

    /// <summary>
    /// Disarms capture interception immediately; if a hook-intercepted <c>Esc</c> press is still awaiting its
    /// paired key-up after an Escape-triggered close, keeps only the key-up suppression briefly on the hook thread
    /// so <c>WM_KEYUP</c> does not leak to whatever window receives focus underneath.
    /// </summary>
    public void BeginLingerStop(bool triggeredByEscape)
    {
        Volatile.Write(ref armed, 0);

        if (!triggeredByEscape || Volatile.Read(ref escapeKeyUpPending) == 0)
        {
            Dispose();
            return;
        }

        if (Interlocked.Exchange(ref disposed, 1) != 0 || !thread.IsAlive)
        {
            return;
        }

        try
        {
            queueReady.Wait(TimeSpan.FromMilliseconds(250));
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        uint tid = Volatile.Read(ref threadNativeId);
        if (tid == 0 || !PostThreadMessage(tid, WM_APP_WAIT_RELEASE_AND_QUIT, 0, 0))
        {
            Interlocked.Exchange(ref abandoned, 1);
            if (tid != 0)
            {
                PostThreadMessage(tid, WM_QUIT, 0, 0);
            }
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref disposed, 1);
        Interlocked.Exchange(ref armed, 0);
        Interlocked.Exchange(ref abandoned, 1);

        bool joined = true;
        if (thread.IsAlive)
        {
            if (Volatile.Read(ref threadNativeId) == 0)
            {
                try
                {
                    queueReady.Wait(TimeSpan.FromMilliseconds(250));
                }
                catch (ObjectDisposedException)
                {
                }
            }

            uint tid = Volatile.Read(ref threadNativeId);
            if (tid != 0)
            {
                PostThreadMessage(tid, WM_QUIT, 0, 0);
            }

            joined = thread.Join(TimeSpan.FromSeconds(2));
            if (!joined)
            {
                DebugHelper.WriteLine("Region capture Escape hook thread did not stop in time.");
            }
        }

        if (joined && Interlocked.Exchange(ref queueReadyDisposed, 1) == 0)
        {
            queueReady.Dispose();
        }
    }

    internal static bool IsCaptureOrOwnedWindowForeground(nint foreground, nint targetHwnd)
    {
        if (targetHwnd == 0 || foreground == 0)
        {
            return false;
        }

        return foreground == targetHwnd || GetAncestor(foreground, GA_ROOTOWNER) == targetHwnd;
    }

    private void Run()
    {
        current = this;
        uint tid = GetCurrentThreadId();
        Volatile.Write(ref threadNativeId, tid);

        try
        {
            // Force OS message queue creation before signalling readiness so teardown never loses WM_QUIT.
            MSG msg;
            PeekMessage(&msg, 0, 0, 0, PM_NOREMOVE);
            queueReady.Set();

            if (Interlocked.CompareExchange(ref abandoned, 0, 0) != 0)
            {
                return;
            }

            nint installed = SetWindowsHookEx(
                WH_KEYBOARD_LL,
                (nint)(delegate* unmanaged[Stdcall]<int, nint, nint, nint>)&HookProc,
                GetModuleHandle(null),
                0);
            Volatile.Write(ref hook, installed);

            if (installed == 0)
            {
                DebugHelper.WriteLine("Region capture Escape hook failed to install (error " + Marshal.GetLastPInvokeError() + ").");
                return;
            }

            if (Interlocked.CompareExchange(ref abandoned, 0, 0) != 0)
            {
                return;
            }

            while (GetMessage(&msg, 0, 0, 0) > 0)
            {
                if (msg.message == WM_APP_WAIT_RELEASE_AND_QUIT)
                {
                    if (Volatile.Read(ref escapeKeyUpPending) == 0 || !suppressNextEscapeKeyUp)
                    {
                        break;
                    }

                    waitingForRelease = true;
                    releaseWaitDeadlineTick = Environment.TickCount64 + MaxReleaseWaitMs;
                    releaseWaitTimerId = SetTimer(0, 0, ReleasePollIntervalMs, 0);
                    continue;
                }

                if (msg.message == WM_TIMER && waitingForRelease)
                {
                    if (Volatile.Read(ref escapeKeyUpPending) == 0 ||
                        !suppressNextEscapeKeyUp ||
                        Environment.TickCount64 >= releaseWaitDeadlineTick)
                    {
                        break;
                    }

                    continue;
                }

                TranslateMessage(&msg);
                DispatchMessage(&msg);
            }
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Region capture Escape hook thread failed.");
        }
        finally
        {
            if (releaseWaitTimerId != 0)
            {
                KillTimer(0, releaseWaitTimerId);
                releaseWaitTimerId = 0;
            }
            RemoveHook();
            current = null;
            try
            {
                queueReady.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void RemoveHook()
    {
        nint activeHook = Interlocked.Exchange(ref hook, 0);
        if (activeHook != 0)
        {
            UnhookWindowsHookEx(activeHook);
        }
    }

    private static bool IsOsKeyCombination(uint hookFlags)
    {
        bool altDown = (hookFlags & LLKHF_ALTDOWN) != 0 || (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
        bool winDown = (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
        bool ctrlAndShiftDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 && (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
        return altDown || winDown || ctrlAndShiftDown;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint HookProc(int nCode, nint wParam, nint lParam)
    {
        try
        {
            if (nCode >= 0 && lParam != 0)
            {
                WindowsRegionEscapeHook? self = current;
                if (self != null && Interlocked.CompareExchange(ref self.abandoned, 0, 0) == 0)
                {
                    uint message = (uint)wParam;
                    bool isKeyDown = message is WM_KEYDOWN or WM_SYSKEYDOWN;
                    bool isKeyUp = message is WM_KEYUP or WM_SYSKEYUP;

                    if (isKeyDown || isKeyUp)
                    {
                        KBDLLHOOKSTRUCT* kbd = (KBDLLHOOKSTRUCT*)lParam;
                        if (kbd->vkCode == VK_ESCAPE)
                        {
                            if (isKeyUp)
                            {
                                self.escapeKeyDownActive = false;
                                Volatile.Write(ref self.escapeKeyUpPending, 0);
                                if (self.suppressNextEscapeKeyUp)
                                {
                                    self.suppressNextEscapeKeyUp = false;
                                    if (self.waitingForRelease)
                                    {
                                        self.waitingForRelease = false;
                                        uint tid = Volatile.Read(ref self.threadNativeId);
                                        if (tid != 0)
                                        {
                                            PostThreadMessage(tid, WM_QUIT, 0, 0);
                                        }
                                    }
                                    return 1;
                                }
                            }
                            else
                            {
                                if (self.escapeKeyDownActive)
                                {
                                    if (unchecked(kbd->time - self.lastEscapeDownEventTime) <= MaxAutoRepeatGapMs)
                                    {
                                        // Swallow held-Escape auto-repeats until physical key release.
                                        self.lastEscapeDownEventTime = kbd->time;
                                        return 1;
                                    }

                                    // Key-up was missed (e.g., UAC/desktop switch); reset for this fresh press.
                                    self.escapeKeyDownActive = false;
                                    self.suppressNextEscapeKeyUp = false;
                                    Volatile.Write(ref self.escapeKeyUpPending, 0);
                                }

                                if (Volatile.Read(ref self.armed) != 0 &&
                                    !IsOsKeyCombination(kbd->flags) &&
                                    !IsCaptureOrOwnedWindowForeground(GetForegroundWindow(), Volatile.Read(ref self.activeWindowHwnd)))
                                {
                                    self.escapeKeyDownActive = true;
                                    self.lastEscapeDownEventTime = kbd->time;
                                    self.suppressNextEscapeKeyUp = true;
                                    Volatile.Write(ref self.escapeKeyUpPending, 1);
                                    self._onEscapePressed();
                                    return 1;
                                }
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Never let an exception escape an [UnmanagedCallersOnly] hook callback.
        }

        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, nint lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessage(MSG* lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(MSG* lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(MSG* lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessage(MSG* lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint hWnd, nuint nIDEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(nint hWnd, nuint uIDEvent);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? lpModuleName);
}
