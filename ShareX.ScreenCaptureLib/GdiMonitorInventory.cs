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
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;

namespace ShareX.ScreenCaptureLib;

internal static class GdiMonitorInventory
{
    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, IntPtr bounds, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr data);

    internal static List<(string DeviceName, Rectangle Bounds)>? Read()
    {
        List<(string, Rectangle)> monitors = [];
        bool complete = true;
        bool Collect(IntPtr monitor, IntPtr dc, IntPtr bounds, IntPtr data)
        {
            MONITORINFOEX info = new() { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info) || string.IsNullOrEmpty(info.szDevice))
            {
                complete = false;
                return false;
            }
            monitors.Add((info.szDevice, Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top,
                info.rcMonitor.Right, info.rcMonitor.Bottom)));
            return true;
        }

        return EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Collect, IntPtr.Zero) && complete && monitors.Count > 0 ? monitors : null;
    }
}
