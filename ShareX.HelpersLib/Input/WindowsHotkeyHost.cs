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

using Avalonia.Threading;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.ExceptionServices;

namespace ShareX.HelpersLib;

/// <summary>
/// Windows global hotkeys and tray messages on Avalonia's UI thread.
/// Keyboard hotkeys use RegisterHotKey; mouse side-button hotkeys use <see cref="WindowsMouseHotkeyHook"/>, which posts
/// the same WM_HOTKEY message to this window, so both kinds take the same path from here on.
/// </summary>
public sealed class WindowsHotkeyHost : IHotkeyHost
{
    private readonly int threadId = Environment.CurrentManagedThreadId;
    private readonly Stopwatch repeatLimitTimer = Stopwatch.StartNew();
    private readonly HashSet<HotkeyInfo> registeredHotkeys = new();
    // Mouse hotkeys, with the button and modifiers they were registered with (HotkeyInfo.Hotkey can change afterwards).
    private readonly Dictionary<HotkeyInfo, MouseHotkeyBinding> mouseHotkeys = new();
    private WindowsMouseHotkeyHook mouseHook;
    private bool disableHotkeysOnFullscreen;
    private bool ignoreHotkeys;
    // When the last mouse hotkey goes, the hook itself is removed at once, but the idle thread is kept this long, so a
    // hidden press still gets its release hidden and re-registering (Hotkey settings, UpdateHotkeys) does not restart it.
    private const uint MouseHookStopDelayMs = 1500;
    private const nuint MouseHookStopTimerId = 0x4D48;
    private const int WM_TIMER = 0x0113;
    private WindowsNativeWindow window;
    private bool closing;

    public event HotkeyEventHandler HotkeyPress;
    public event EventHandler Closed;
    public event EventHandler<NativeWindowMessageEventArgs> NativeMessageReceived;

    public IntPtr Handle => GetWindow().Handle;
    public bool IsDisposed { get; private set; }
    public int HotkeyRepeatLimit { get; set; } = 1000;

    public bool DisableHotkeysOnFullscreen
    {
        get => disableHotkeysOnFullscreen;
        set
        {
            disableHotkeysOnFullscreen = value;
            // A mouse hotkey would be ignored in a fullscreen app anyway, so the hook neither arms for it nor hides the click there.
            mouseHook?.SetFullscreenRule(value);
        }
    }

    public bool IgnoreHotkeys
    {
        get => ignoreHotkeys;
        set
        {
            ignoreHotkeys = value;
            mouseHook?.SetIgnorePresses(value);
        }
    }

    public WindowsHotkeyHost()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Global hotkeys require a backend for this platform.");
    }

    private WindowsNativeWindow GetWindow()
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (window == null)
        {
            // Keep a hidden top-level window so Explorer restart and Windows session
            // broadcasts reach the host. Message-only windows miss those broadcasts.
            window = new WindowsNativeWindow("ShareX - Hotkey host", Rectangle.Empty,
                WindowStyles.WS_EX_TOOLWINDOW | WindowStyles.WS_EX_NOACTIVATE);
            window.MessageReceived += OnNativeMessage;
        }
        return window;
    }

    public void Initialize() => _ = Handle;

    public void RegisterHotkey(HotkeyInfo hotkeyInfo)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(IsDisposed || closing, this);
        if (hotkeyInfo == null || hotkeyInfo.Status == HotkeyStatus.Registered) return;
        if (!hotkeyInfo.IsValidHotkey)
        {
            hotkeyInfo.Status = HotkeyStatus.NotConfigured;
            return;
        }
        IntPtr handle = Handle;
        if (hotkeyInfo.ID == 0)
        {
            hotkeyInfo.ID = NativeMethods.GlobalAddAtom(Helpers.GetUniqueID());
            if (hotkeyInfo.ID == 0)
            {
                DebugHelper.WriteLine("Unable to generate unique hotkey ID: " + hotkeyInfo);
                hotkeyInfo.Status = HotkeyStatus.Failed;
                return;
            }
        }
        if (MouseHotkeyMatcher.IsMouseButton(hotkeyInfo.KeyCode))
        {
            if (!RegisterMouseHotkey(hotkeyInfo))
            {
                NativeMethods.GlobalDeleteAtom(hotkeyInfo.ID);
                hotkeyInfo.ID = 0;
                hotkeyInfo.Status = HotkeyStatus.Failed;
                return;
            }
        }
        else if (!NativeMethods.RegisterHotKey(handle, hotkeyInfo.ID, (uint)hotkeyInfo.ModifiersEnum, (uint)hotkeyInfo.KeyCode))
        {
            NativeMethods.GlobalDeleteAtom(hotkeyInfo.ID);
            DebugHelper.WriteLine("Unable to register hotkey: " + hotkeyInfo);
            hotkeyInfo.ID = 0;
            hotkeyInfo.Status = HotkeyStatus.Failed;
            return;
        }
        registeredHotkeys.Add(hotkeyInfo);
        hotkeyInfo.Status = HotkeyStatus.Registered;
    }

    public bool UnregisterHotkey(HotkeyInfo hotkeyInfo)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (hotkeyInfo == null) return false;
        if (mouseHotkeys.Remove(hotkeyInfo))
        {
            UpdateMouseHook();
            NativeMethods.GlobalDeleteAtom(hotkeyInfo.ID);
            registeredHotkeys.Remove(hotkeyInfo);
            hotkeyInfo.ID = 0;
            hotkeyInfo.Status = HotkeyStatus.NotConfigured;
            return true;
        }
        if (hotkeyInfo.ID > 0 && NativeMethods.UnregisterHotKey(Handle, hotkeyInfo.ID))
        {
            NativeMethods.GlobalDeleteAtom(hotkeyInfo.ID);
            registeredHotkeys.Remove(hotkeyInfo);
            hotkeyInfo.ID = 0;
            hotkeyInfo.Status = HotkeyStatus.NotConfigured;
            return true;
        }
        hotkeyInfo.Status = HotkeyStatus.Failed;
        return false;
    }

    private bool RegisterMouseHotkey(HotkeyInfo hotkeyInfo)
    {
        MouseHotkeyBinding binding = new(hotkeyInfo.ID, hotkeyInfo.KeyCode, hotkeyInfo.ModifiersEnum);
        // RegisterHotKey refuses a combination that is already taken; do the same so a duplicate shows as failed.
        if (mouseHotkeys.Values.Any(x => x.Button == binding.Button && x.Modifiers == binding.Modifiers))
        {
            DebugHelper.WriteLine("Mouse hotkey already in use: " + hotkeyInfo);
            return false;
        }
        mouseHotkeys[hotkeyInfo] = binding;
        if (!UpdateMouseHook())
        {
            mouseHotkeys.Remove(hotkeyInfo);
            UpdateMouseHook();
            return false;
        }
        return true;
    }

    /// <summary>Hands the current mouse hotkeys to the hook thread; stops the thread (no hook, no Raw Input) when there are none.</summary>
    private bool UpdateMouseHook()
    {
        if (mouseHotkeys.Count == 0)
        {
            if (mouseHook != null)
            {
                mouseHook.SetBindings(MouseHotkeyMatcher.Empty);
                SetTimer(Handle, MouseHookStopTimerId, MouseHookStopDelayMs, 0);
            }
            return true;
        }
        if (mouseHook == null)
        {
            mouseHook = WindowsMouseHotkeyHook.Start(Handle, disableHotkeysOnFullscreen, ignoreHotkeys);
            if (mouseHook == null) return false;
        }
        mouseHook.SetBindings(new MouseHotkeyMatcher(mouseHotkeys.Values));
        return true;
    }

    private void StopMouseHook()
    {
        WindowsMouseHotkeyHook hook = mouseHook;
        mouseHook = null;
        if (window != null) KillTimer(window.Handle, MouseHookStopTimerId);
        hook?.Dispose();
    }

    private void OnNativeMessage(object sender, NativeWindowMessageEventArgs message)
    {
        try
        {
            if (message.Message == (int)WindowsMessages.HOTKEY)
            {
                message.Handled = true;
                if (CheckRepeatLimitTime())
                {
                    uint data = unchecked((uint)message.LParam.ToInt64());
                    HotkeyPress?.Invoke((ushort)message.WParam.ToInt64(), (InputKey)(data >> 16), (Modifiers)(data & 0xffff));
                }
            }
            else if (message.Message == WM_TIMER && message.WParam == (nint)MouseHookStopTimerId)
            {
                message.Handled = true;
                KillTimer(window.Handle, MouseHookStopTimerId);
                if (mouseHotkeys.Count == 0) StopMouseHook();
            }
            else if (message.Message == (int)WindowsMessages.CLOSE)
            {
                message.Handled = true;
                Close();
            }
            else NativeMessageReceived?.Invoke(this, message);
        }
        catch (Exception exception)
        {
            // Never let a managed exception unwind through a native window procedure.
            // Avalonia's dispatcher routes it through the application's error handler.
            message.Handled = true;
            Dispatcher.UIThread.Post(ExceptionDispatchInfo.Capture(exception).Throw);
        }
    }

    private bool CheckRepeatLimitTime()
    {
        if (HotkeyRepeatLimit > 0)
        {
            if (repeatLimitTimer.ElapsedMilliseconds < HotkeyRepeatLimit) return false;
            repeatLimitTimer.Restart();
        }
        return true;
    }

    public void Close()
    {
        VerifyAccess();
        if (IsDisposed || closing) return;
        closing = true;
        try
        {
            // Subscribers remove tray icons and unregister hotkeys while the HWND is valid.
            Closed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            StopMouseHook();
            foreach (HotkeyInfo hotkey in registeredHotkeys.ToArray())
            {
                if (!mouseHotkeys.ContainsKey(hotkey)) NativeMethods.UnregisterHotKey(window.Handle, hotkey.ID);
                NativeMethods.GlobalDeleteAtom(hotkey.ID);
                hotkey.ID = 0;
                hotkey.Status = HotkeyStatus.NotConfigured;
            }
            registeredHotkeys.Clear();
            mouseHotkeys.Clear();
            if (window != null)
            {
                window.MessageReceived -= OnNativeMessage;
                window.Dispose();
                window = null;
            }
            IsDisposed = true;
            closing = false;
        }
    }

    public void Dispose() => Close();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nuint SetTimer(nint hwnd, nuint id, uint elapse, nint timerProc);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int KillTimer(nint hwnd, nuint id);

    private void VerifyAccess()
    {
        if (Environment.CurrentManagedThreadId != threadId)
            throw new InvalidOperationException("The hotkey host must be accessed on the thread that created it.");
    }
}
