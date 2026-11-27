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
using System.Runtime.InteropServices;
using System.Threading;

namespace ShareX.HelpersLib;

/// <summary>
/// Mouse side-button hotkeys on Windows. RegisterHotKey only knows keyboard keys, so these need a low-level mouse hook.
/// Because every mouse event in the whole system waits for a low-level hook, the hook is kept off whenever it cannot
/// matter:
/// - It lives on its own thread with its own message loop, never the UI thread, and the callback only compares the
///   message number for anything that is not a side button.
/// - When every mouse hotkey has a modifier, the hook is installed only while one of those modifier sets is held.
///   The held keys come from Raw Input (keyboard, RIDEV_INPUTSINK), which only reads and never delays a key.
/// - A matched press is hidden together with its release, and posted to the hotkey host's window as WM_HOTKEY, so it
///   goes through exactly the same path as a keyboard hotkey (repeat limit, disabled hotkeys, fullscreen rule).
/// - While the hook is on, a timer re-reads the modifier keys (a missed key-up cannot keep it armed) and checks that
///   Windows has not dropped the hook (LowLevelHooksTimeout); a dropped hook is installed again and logged.
/// </summary>
internal sealed unsafe class WindowsMouseHotkeyHook : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const uint WM_INPUT = 0x00FF, WM_TIMER = 0x0113, WM_HOTKEY = 0x0312, WM_APP = 0x8000;
    private const uint WM_APP_BINDINGS = WM_APP + 1, WM_APP_EVALUATE = WM_APP + 2, WM_APP_QUIT = WM_APP + 3;
    private const uint RID_INPUT = 0x10000003, RIM_TYPEKEYBOARD = 1;
    private const uint RIDEV_REMOVE = 0x00000001, RIDEV_INPUTSINK = 0x00000100;
    private const ushort HID_USAGE_PAGE_GENERIC = 0x01, HID_USAGE_GENERIC_KEYBOARD = 0x06;
    private static readonly nint HWND_MESSAGE = -3;
    private const nuint GuardTimerId = 1;
    private const uint ArmedGuardIntervalMs = 250, AlwaysOnGuardIntervalMs = 1000;
    /// <summary>Input Windows saw this long after the last event the hook saw means the hook was probably dropped.</summary>
    private const int DroppedHookSlackMs = 1000;
    private const int ReinstallMinIntervalMs = 5000;
    private const string ClassName = "ShareX.MouseHotkeyHook";

    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    private const int VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1, VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_LMENU = 0xA4, VK_RMENU = 0xA5;

    private static readonly object ClassLock = new();
    private static bool classRegistered;

    /// <summary>The hook object of the current thread; the static native callbacks find their instance here.</summary>
    [ThreadStatic] private static WindowsMouseHotkeyHook current;

    private readonly nint hotkeyWindow;
    private readonly Thread thread;
    private readonly ManualResetEventSlim ready = new();
    private MouseHotkeyMatcher pendingMatcher = MouseHotkeyMatcher.Empty;
    private volatile bool fullscreenRule;
    private bool started;

    // Hook-thread state.
    private MouseHotkeyHookCore core;
    private nint window;
    private nint hook;
    private bool rawInputActive;
    private uint guardInterval;
    private int lastReinstallTick;
    private int reinstallCount;
    private int loggedCallbackErrors;

    private WindowsMouseHotkeyHook(nint hotkeyWindow, bool fullscreenRule)
    {
        this.hotkeyWindow = hotkeyWindow;
        this.fullscreenRule = fullscreenRule;
        thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "ShareX mouse hotkeys",
            // Every mouse event in the system waits for this thread while the hook is on, so it must get the CPU at once.
            Priority = ThreadPriority.Highest
        };
    }

    /// <summary>Starts the hook thread. Returns null (and logs) if it could not be set up.</summary>
    public static WindowsMouseHotkeyHook Start(nint hotkeyWindow, bool fullscreenRule)
    {
        WindowsMouseHotkeyHook hook = new(hotkeyWindow, fullscreenRule);
        hook.thread.Start();
        if (!hook.ready.Wait(TimeSpan.FromSeconds(5)) || !hook.started)
        {
            DebugHelper.WriteLine("Mouse hotkeys: unable to start the mouse hook thread.");
            hook.Dispose();
            return null;
        }
        return hook;
    }

    /// <summary>Hands a new set of bindings to the hook thread (any thread).</summary>
    public void SetBindings(MouseHotkeyMatcher matcher)
    {
        Volatile.Write(ref pendingMatcher, matcher ?? MouseHotkeyMatcher.Empty);
        nint target = Volatile.Read(ref window);
        if (target != 0) PostMessage(target, WM_APP_BINDINGS, 0, 0);
    }

    /// <summary>Turns the "disable hotkeys on fullscreen" rule on or off for the hook (any thread).</summary>
    public void SetFullscreenRule(bool enabled)
    {
        fullscreenRule = enabled;
        nint target = Volatile.Read(ref window);
        if (target != 0) PostMessage(target, WM_APP_EVALUATE, 0, 0);
    }

    public void Dispose()
    {
        nint target = Volatile.Read(ref window);
        if (thread.IsAlive)
        {
            if (target == 0 || !PostMessage(target, WM_APP_QUIT, 0, 0))
            {
                // No window (start failed half way): the loop may still be running, so stop it by thread message.
                PostThreadMessage(threadNativeId, 0x0012 /* WM_QUIT */, 0, 0);
            }
            if (!thread.Join(TimeSpan.FromSeconds(2)))
            {
                DebugHelper.WriteLine("Mouse hotkeys: hook thread did not stop in time.");
            }
        }
    }

    private volatile uint threadNativeId;

    private void Run()
    {
        current = this;
        threadNativeId = GetCurrentThreadId();
        try
        {
            core = new MouseHotkeyHookCore(ReadModifiers, ReadModifierKeys, Fire, OnPressStateChanged, PressesIgnored);
            if (!CreateMessageWindow())
            {
                ready.Set();
                return;
            }
            rawInputActive = RegisterRawKeyboard(window);
            if (!rawInputActive)
            {
                DebugHelper.WriteLine("Mouse hotkeys: Raw Input keyboard registration failed (error " + Marshal.GetLastPInvokeError() +
                    "); the mouse hook stays on while mouse hotkeys exist.");
            }
            started = true;
            ready.Set();
            ApplyBindings();

            MSG msg;
            while (GetMessage(&msg, 0, 0, 0) > 0)
            {
                DispatchMessage(&msg);
            }
        }
        catch (Exception e)
        {
            DebugHelper.WriteException(e, "Mouse hotkeys: hook thread failed");
        }
        finally
        {
            Cleanup();
            current = null;
            ready.Set();
        }
    }

    private bool CreateMessageWindow()
    {
        nint instance = GetModuleHandle(null);
        lock (ClassLock)
        {
            if (!classRegistered)
            {
                fixed (char* name = ClassName)
                {
                    WNDCLASSEX info = new()
                    {
                        cbSize = (uint)sizeof(WNDCLASSEX),
                        lpfnWndProc = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WindowProc,
                        hInstance = instance,
                        lpszClassName = name
                    };
                    if (RegisterClassEx(&info) == 0)
                    {
                        DebugHelper.WriteLine("Mouse hotkeys: RegisterClassEx failed, error " + Marshal.GetLastPInvokeError());
                        return false;
                    }
                }
                classRegistered = true;
            }
        }
        nint created;
        fixed (char* name = ClassName)
        {
            created = CreateWindowEx(0, name, null, 0, 0, 0, 0, 0, HWND_MESSAGE, 0, instance, 0);
        }
        if (created == 0)
        {
            DebugHelper.WriteLine("Mouse hotkeys: CreateWindowEx failed, error " + Marshal.GetLastPInvokeError());
            return false;
        }
        Volatile.Write(ref window, created);
        return true;
    }

    private static bool RegisterRawKeyboard(nint target)
    {
        RAWINPUTDEVICE device = new()
        {
            usUsagePage = HID_USAGE_PAGE_GENERIC,
            usUsage = HID_USAGE_GENERIC_KEYBOARD,
            dwFlags = RIDEV_INPUTSINK,
            hwndTarget = target
        };
        return RegisterRawInputDevices(&device, 1, (uint)sizeof(RAWINPUTDEVICE));
    }

    private void Cleanup()
    {
        RemoveHook();
        if (window != 0)
        {
            KillTimer(window, GuardTimerId);
            guardInterval = 0;
            if (rawInputActive)
            {
                RAWINPUTDEVICE device = new()
                {
                    usUsagePage = HID_USAGE_PAGE_GENERIC,
                    usUsage = HID_USAGE_GENERIC_KEYBOARD,
                    dwFlags = RIDEV_REMOVE,
                    hwndTarget = 0
                };
                RegisterRawInputDevices(&device, 1, (uint)sizeof(RAWINPUTDEVICE));
                rawInputActive = false;
            }
            nint old = window;
            Volatile.Write(ref window, 0);
            DestroyWindow(old);
        }
    }

    private void ApplyBindings()
    {
        core.SetMatcher(Volatile.Read(ref pendingMatcher));
        if (rawInputActive)
        {
            // Start from the keys held right now; Raw Input only reports changes.
            core.HeldKeys.Resync(ReadModifierKeys());
        }
        Evaluate();
    }

    /// <summary>Installs or removes the hook and the guard timer to match what the bindings need right now.</summary>
    private void Evaluate()
    {
        MouseHotkeyMatcher matcher = core.Matcher;
        bool wants = rawInputActive ? core.WantsHook : !matcher.IsEmpty;
        if (wants && hook == 0) InstallHook();
        else if (!wants && hook != 0)
        {
            RemoveHook();
            core.ClearPressState();
        }

        uint interval = !wants ? 0 : matcher.NeedsHookAlways || !rawInputActive ? AlwaysOnGuardIntervalMs : ArmedGuardIntervalMs;
        if (interval != guardInterval)
        {
            if (interval == 0) KillTimer(window, GuardTimerId);
            else SetTimer(window, GuardTimerId, interval, 0);
            guardInterval = interval;
        }
    }

    private void InstallHook()
    {
        core.LastEventTick = Environment.TickCount;
        hook = SetWindowsHookEx(WH_MOUSE_LL, (nint)(delegate* unmanaged<int, nint, nint, nint>)&HookProc, GetModuleHandle(null), 0);
        if (hook == 0)
        {
            // The guard timer keeps running while the hook is wanted, so the next tick tries again.
            DebugHelper.WriteLine("Mouse hotkeys: SetWindowsHookEx failed, error " + Marshal.GetLastPInvokeError());
        }
    }

    private void RemoveHook()
    {
        if (hook != 0)
        {
            // Fails harmlessly if Windows already dropped the hook.
            UnhookWindowsHookEx(hook);
            hook = 0;
        }
    }

    private void OnGuardTimer()
    {
        int now = Environment.TickCount;
        if (rawInputActive) core.OnGuardTick(now);

        if (core.CallbackErrors != loggedCallbackErrors)
        {
            loggedCallbackErrors = core.CallbackErrors;
            DebugHelper.WriteLine("Mouse hotkeys: " + loggedCallbackErrors + " error(s) inside the mouse hook callback; those events were let through.");
        }

        if (hook != 0 && HookLooksDropped(now) && unchecked(now - lastReinstallTick) >= ReinstallMinIntervalMs)
        {
            lastReinstallTick = now;
            reinstallCount++;
            DebugHelper.WriteLine("Mouse hotkeys: the mouse hook stopped receiving input (Windows may have removed it after LowLevelHooksTimeout); installing it again (" +
                reinstallCount + ").");
            RemoveHook();
            InstallHook();
        }

        // Also retries a hook that failed to install: Evaluate installs it whenever it is wanted and missing.
        Evaluate();
    }

    /// <summary>Windows saw input clearly after the last event our hook or our raw keyboard saw.</summary>
    private bool HookLooksDropped(int now)
    {
        LASTINPUTINFO info = new() { cbSize = (uint)sizeof(LASTINPUTINFO) };
        if (!GetLastInputInfo(&info)) return false;
        int lastInput = unchecked((int)info.dwTime);
        // Ignore input that is older than the last event we saw or that is still arriving.
        return unchecked(lastInput - core.LastEventTick) > DroppedHookSlackMs && unchecked(now - lastInput) >= 0;
    }

    private void OnRawInput(nint handle)
    {
        const int Capacity = 64;
        byte* buffer = stackalloc byte[Capacity];
        uint size = Capacity;
        uint headerSize = (uint)(8 + 2 * IntPtr.Size);
        uint read = GetRawInputData(handle, RID_INPUT, buffer, &size, headerSize);
        if (read == uint.MaxValue || read < headerSize + 8 || *(uint*)buffer != RIM_TYPEKEYBOARD) return;
        byte* keyboard = buffer + headerSize;
        ushort makeCode = *(ushort*)keyboard;
        ushort flags = *(ushort*)(keyboard + 2);
        ushort vKey = *(ushort*)(keyboard + 6);
        if (core.OnRawKeyboard(vKey, makeCode, flags)) Evaluate();
    }

    private void Fire(MouseHotkeyBinding binding)
    {
        // Same message and layout RegisterHotKey produces, so the press takes the keyboard hotkey's path on the UI thread.
        nint lParam = (nint)(((uint)binding.Button << 16) | (uint)binding.Modifiers);
        PostMessage(hotkeyWindow, WM_HOTKEY, binding.Id, lParam);
    }

    private void OnPressStateChanged()
    {
        // Re-arm or remove the hook after the callback has returned, never inside it.
        if (window != 0) PostMessage(window, WM_APP_EVALUATE, 0, 0);
    }

    private bool PressesIgnored() => fullscreenRule && IsForegroundFullscreen();

    /// <summary>
    /// The same test as CaptureHelpers.IsActiveWindowFullscreen (which the UI thread applies to every hotkey press), in plain
    /// Win32 calls that are safe on this thread: the foreground window covers its whole monitor and is not the desktop.
    /// </summary>
    private static bool IsForegroundFullscreen()
    {
        nint foreground = GetForegroundWindow();
        if (foreground == 0) return false;
        char* name = stackalloc char[16];
        int length = GetClassName(foreground, name, 16);
        ReadOnlySpan<char> className = new(name, Math.Max(length, 0));
        if (className.Equals("Progman", StringComparison.OrdinalIgnoreCase) || className.Equals("WorkerW", StringComparison.OrdinalIgnoreCase)) return false;
        RECT bounds;
        if (!GetWindowRect(foreground, &bounds)) return false;
        nint monitor = MonitorFromRect(&bounds, 2 /* MONITOR_DEFAULTTONEAREST */);
        MONITORINFO info = new() { cbSize = (uint)sizeof(MONITORINFO) };
        if (monitor == 0 || !GetMonitorInfo(monitor, &info)) return false;
        return bounds.left <= info.monitor.left && bounds.top <= info.monitor.top && bounds.right >= info.monitor.right && bounds.bottom >= info.monitor.bottom;
    }

    private static Modifiers ReadModifiers()
    {
        Modifiers result = Modifiers.None;
        if (GetAsyncKeyState(VK_CONTROL) < 0) result |= Modifiers.Control;
        if (GetAsyncKeyState(VK_SHIFT) < 0) result |= Modifiers.Shift;
        if (GetAsyncKeyState(VK_MENU) < 0) result |= Modifiers.Alt;
        if (GetAsyncKeyState(VK_LWIN) < 0 || GetAsyncKeyState(VK_RWIN) < 0) result |= Modifiers.Win;
        return result;
    }

    private static int ReadModifierKeys()
    {
        int keys = 0;
        if (GetAsyncKeyState(VK_LSHIFT) < 0) keys |= ModifierKeyTracker.LShift;
        if (GetAsyncKeyState(VK_RSHIFT) < 0) keys |= ModifierKeyTracker.RShift;
        if (GetAsyncKeyState(VK_LCONTROL) < 0) keys |= ModifierKeyTracker.LCtrl;
        if (GetAsyncKeyState(VK_RCONTROL) < 0) keys |= ModifierKeyTracker.RCtrl;
        if (GetAsyncKeyState(VK_LMENU) < 0) keys |= ModifierKeyTracker.LAlt;
        if (GetAsyncKeyState(VK_RMENU) < 0) keys |= ModifierKeyTracker.RAlt;
        if (GetAsyncKeyState(VK_LWIN) < 0) keys |= ModifierKeyTracker.LWin;
        if (GetAsyncKeyState(VK_RWIN) < 0) keys |= ModifierKeyTracker.RWin;
        return keys;
    }

    [UnmanagedCallersOnly]
    private static nint HookProc(int nCode, nint wParam, nint lParam)
    {
        WindowsMouseHotkeyHook self = current;
        if (self != null && self.core.OnHookEvent(nCode, wParam, lParam)) return 1;
        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try
        {
            WindowsMouseHotkeyHook self = current;
            if (self != null && self.window == hwnd)
            {
                switch (message)
                {
                    case WM_INPUT:
                        self.OnRawInput(lParam);
                        break; // DefWindowProc must still see WM_INPUT so Windows can free the input.
                    case WM_TIMER when wParam == (nint)GuardTimerId:
                        self.OnGuardTimer();
                        return 0;
                    case WM_APP_BINDINGS:
                        self.ApplyBindings();
                        return 0;
                    case WM_APP_EVALUATE:
                        self.Evaluate();
                        return 0;
                    case WM_APP_QUIT:
                        self.Cleanup();
                        PostQuitMessage(0);
                        return 0;
                }
            }
        }
        catch (Exception e)
        {
            DebugHelper.WriteException(e, "Mouse hotkeys: window message failed");
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam, lParam;
        public uint time;
        public int ptX, ptY;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public char* lpszMenuName, lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage, usUsage;
        public uint dwFlags;
        public nint hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT monitor, work;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize, dwTime;
    }

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, nint lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll")]
    private static extern int UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern ushort RegisterClassEx(WNDCLASSEX* info);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, char* className, char* title, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")]
    private static extern int DestroyWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint DefWindowProc(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern int GetMessage(MSG* msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(MSG* msg);
    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint hwnd, nuint id, uint elapse, nint timerProc);
    [DllImport("user32.dll")]
    private static extern int KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE* devices, uint count, uint size);
    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint rawInput, uint command, void* data, uint* size, uint headerSize);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(LASTINPUTINFO* info);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hwnd, char* name, int maxCount);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, RECT* rect);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromRect(RECT* rect, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, MONITORINFO* info);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string moduleName);
}
