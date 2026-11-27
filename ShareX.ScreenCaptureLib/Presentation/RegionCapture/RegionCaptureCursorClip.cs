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
using System.Drawing;

namespace ShareX.ScreenCaptureLib.Presentation.RegionCapture;

/// <summary>
/// Dispatcher-owned cursor clipping coordinator keyed by live HWND and session generation so a closing,
/// deactivated, or stale capture window never releases another active capture session's clip.
/// </summary>
internal static class RegionCaptureCursorClip
{
    private static IntPtr _ownerHandle;
    private static long _ownerGeneration;
    private static bool _hasOwner;

    public static bool TryAcquire(IntPtr handle, long generation, Rectangle bounds)
    {
        if (!OperatingSystem.IsWindows() || handle == IntPtr.Zero || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return false;
        }

        if (!NativeMethods.ClipCursor(new RECT(bounds)))
        {
            return false;
        }

        _ownerHandle = handle;
        _ownerGeneration = generation;
        _hasOwner = true;
        return true;
    }

    public static void Release(IntPtr handle, long generation)
    {
        if (!_hasOwner || _ownerHandle != handle || _ownerGeneration != generation)
        {
            return;
        }

        _hasOwner = false;
        _ownerHandle = IntPtr.Zero;
        _ownerGeneration = 0;

        if (OperatingSystem.IsWindows())
        {
            NativeMethods.ClipCursor(IntPtr.Zero);
        }
    }

    public static bool IsOwner(IntPtr handle, long generation) =>
        _hasOwner && _ownerHandle == handle && _ownerGeneration == generation;
}
