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

using ShareX.HelpersLib;
using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace ShareX;

/// <summary>
/// Calls back when a screen turns on, which on a PC whose screens sleep when idle is the first sign the user is back,
/// seconds before the next hotkey. Uses the power-setting notification for the console display state with a callback,
/// so no window is needed. Best effort: if registering fails, nothing happens.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class UserReturnWatcher
{
    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private const uint DeviceNotifyCallback = 2;
    private const uint PowerSettingChange = 0x8013; // PBT_POWERSETTINGCHANGE
    private const int DisplayOn = 1;

    private static readonly object Sync = new();
    private static readonly NotifyCallback Callback = OnPowerSetting; // kept alive for the native callback pointer
    private static Action? _onUserReturn;
    private static IntPtr _registration;
    private static IntPtr _subscribeParameters;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint NotifyCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(in Guid settingGuid, uint flags, IntPtr recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    internal static void Start(Action onUserReturn)
    {
        lock (Sync)
        {
            if (_registration != IntPtr.Zero) return;
            _onUserReturn = onUserReturn;
            IntPtr parameters = IntPtr.Zero;
            try
            {
                parameters = Marshal.AllocHGlobal(Marshal.SizeOf<DeviceNotifySubscribeParameters>());
                Marshal.StructureToPtr(new DeviceNotifySubscribeParameters
                {
                    Callback = Marshal.GetFunctionPointerForDelegate(Callback),
                    Context = IntPtr.Zero
                }, parameters, fDeleteOld: false);

                if (PowerSettingRegisterNotification(ConsoleDisplayState, DeviceNotifyCallback, parameters, out IntPtr handle) == 0)
                {
                    _registration = handle;
                    _subscribeParameters = parameters;
                    parameters = IntPtr.Zero;
                }
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "Display state notification unavailable.");
            }
            finally
            {
                if (parameters != IntPtr.Zero) Marshal.FreeHGlobal(parameters);
            }
        }
    }

    internal static void Stop()
    {
        lock (Sync)
        {
            _onUserReturn = null;
            if (_registration != IntPtr.Zero)
            {
                try { PowerSettingUnregisterNotification(_registration); } catch { }
                _registration = IntPtr.Zero;
            }

            // Freed only after unregistering, which waits for a callback already running to return.
            if (_subscribeParameters != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_subscribeParameters);
                _subscribeParameters = IntPtr.Zero;
            }
        }
    }

    private static uint OnPowerSetting(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            // POWERBROADCAST_SETTING: GUID PowerSetting; DWORD DataLength; UCHAR Data[] (here one DWORD).
            if (type == PowerSettingChange && setting != IntPtr.Zero &&
                Marshal.PtrToStructure<Guid>(setting) == ConsoleDisplayState &&
                Marshal.ReadInt32(setting, 16) >= sizeof(int) &&
                Marshal.ReadInt32(setting, 20) == DisplayOn)
            {
                Volatile.Read(ref _onUserReturn)?.Invoke();
            }
        }
        catch
        {
            // Never let an exception cross back into the power manager's thread.
        }

        return 0;
    }
}
