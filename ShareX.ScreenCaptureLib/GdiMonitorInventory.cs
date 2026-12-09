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
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ShareX.ScreenCaptureLib;

internal static unsafe partial class GdiMonitorInventory
{
    internal const int StackMonitorCapacity = 32;
    internal const int FallbackMonitorCapacity = 128;

    // Exact 104-byte Win32 MONITORINFOEXW (4 + 16 + 16 + 4 + 64 = 104 B), 100% blittable.
    [StructLayout(LayoutKind.Sequential)]
    internal struct MonitorInfoExW
    {
        public int cbSize;
        public int MonitorLeft, MonitorTop, MonitorRight, MonitorBottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint dwFlags;
        public fixed ushort szDevice[32];
    }

    internal struct MonitorEntry // 112 bytes on x64 (32 entries = 3,584 B < 4 KB stack guard page)
    {
        public IntPtr Handle;
        public Rectangle Bounds;
        public Rectangle WorkArea;
        public int DeviceNameLength;
        public fixed ushort DeviceName[32];

        public string GetDeviceNameString()
        {
            fixed (ushort* p = DeviceName)
            {
                return new string((char*)p, 0, DeviceNameLength);
            }
        }
    }

    private struct EnumState
    {
        public MonitorEntry* Entries;
        public int Capacity;
        public int Count;
        public byte Complete;
        public byte Overflowed;
    }

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplayMonitors")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplayMonitorsNative(
        IntPtr dc, IntPtr clip,
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, int> callback,
        IntPtr data);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoNative(IntPtr monitor, MonitorInfoExW* info);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CollectCallback(IntPtr monitor, IntPtr dc, IntPtr bounds, IntPtr data)
    {
        try
        {
            if (data == IntPtr.Zero) return 0;
            EnumState* st = (EnumState*)data;
            MonitorInfoExW info = default;
            info.cbSize = sizeof(MonitorInfoExW);
            if (!GetMonitorInfoNative(monitor, &info))
            {
                st->Complete = 0;
                return 0;
            }

            int len = 0;
            while (len < 32 && info.szDevice[len] != 0) len++;
            if (len == 0)
            {
                st->Complete = 0;
                return 0;
            }

            if (st->Count >= st->Capacity)
            {
                st->Overflowed = 1;
                return 0;
            }

            MonitorEntry* dst = st->Entries + st->Count++;
            dst->Handle = monitor;
            dst->Bounds = Rectangle.FromLTRB(info.MonitorLeft, info.MonitorTop, info.MonitorRight, info.MonitorBottom);
            dst->WorkArea = Rectangle.FromLTRB(info.WorkLeft, info.WorkTop, info.WorkRight, info.WorkBottom);
            dst->DeviceNameLength = len;
            for (int i = 0; i < len; i++) dst->DeviceName[i] = info.szDevice[i];
            return 1;
        }
        catch
        {
            if (data != IntPtr.Zero) ((EnumState*)data)->Complete = 0;
            return 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool DeviceNameEquals(MonitorEntry* entry, string? other)
    {
        if (other == null || other.Length != entry->DeviceNameLength) return false;
        return new ReadOnlySpan<char>((char*)entry->DeviceName, entry->DeviceNameLength)
            .Equals(other.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryRead(MonitorEntry* buffer, int capacity, out int count, out bool overflowed)
    {
        count = 0;
        overflowed = false;
        if (buffer == null || capacity <= 0) return false;
        EnumState state = new() { Entries = buffer, Capacity = capacity, Count = 0, Complete = 1, Overflowed = 0 };
        bool ok = EnumDisplayMonitorsNative(IntPtr.Zero, IntPtr.Zero, &CollectCallback, (IntPtr)(&state));
        if (state.Overflowed != 0)
        {
            overflowed = true;
            return false;
        }
        if (ok && state.Complete != 0 && state.Count > 0)
        {
            count = state.Count;
            return true;
        }
        return false;
    }

    internal static bool TryRead(Span<MonitorEntry> buffer, out int count, out bool overflowed)
    {
        fixed (MonitorEntry* ptr = buffer)
        {
            return TryRead(ptr, buffer.Length, out count, out overflowed);
        }
    }

    internal static List<(string DeviceName, Rectangle Bounds)>? Read()
    {
        MonitorEntry* stackBuf = stackalloc MonitorEntry[StackMonitorCapacity];
        if (TryRead(stackBuf, StackMonitorCapacity, out int count, out bool overflowed))
        {
            return Materialize(stackBuf, count);
        }
        if (overflowed)
        {
            MonitorEntry[] heapBuf = new MonitorEntry[FallbackMonitorCapacity];
            fixed (MonitorEntry* ptr = heapBuf)
            {
                if (TryRead(ptr, heapBuf.Length, out count, out _))
                {
                    return Materialize(ptr, count);
                }
            }
        }
        return null;

        static List<(string DeviceName, Rectangle Bounds)> Materialize(MonitorEntry* entries, int n)
        {
            List<(string, Rectangle)> list = new(n);
            for (int i = 0; i < n; i++)
            {
                list.Add((entries[i].GetDeviceNameString(), entries[i].Bounds));
            }
            return list;
        }
    }
}
