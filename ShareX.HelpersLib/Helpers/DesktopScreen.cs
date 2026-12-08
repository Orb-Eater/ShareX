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

using ShareX.AvaloniaUI.Integration;
using System;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace ShareX.HelpersLib;

/// <summary>A display bounds snapshot in physical pixels, with monitor names resolved lazily on demand.</summary>
public sealed class DesktopScreen
{
    private readonly Avalonia.Platform.Screen _screen;
    private string _deviceName;
    private int _deviceNameLoaded;
    private string _displayName;
    private int _displayNameLoaded;

    public Rectangle Bounds { get; }
    public Rectangle WorkingArea { get; }
    public bool Primary { get; }
    /// <summary>Windows device name, such as \\.\DISPLAY2; null on other platforms (resolved lazily on first read).</summary>
    public string DeviceName
    {
        get
        {
            if (Volatile.Read(ref _deviceNameLoaded) == 0)
            {
                _deviceName = GetDeviceName(_screen);
                Volatile.Write(ref _deviceNameLoaded, 1);
            }
            return _deviceName;
        }
    }
    /// <summary>Monitor model name; several monitors can share it (resolved lazily on first read).</summary>
    public string DisplayName
    {
        get
        {
            if (Volatile.Read(ref _displayNameLoaded) == 0)
            {
                _displayName = _screen?.DisplayName;
                Volatile.Write(ref _displayNameLoaded, 1);
            }
            return _displayName;
        }
    }

    private DesktopScreen(Avalonia.Platform.Screen screen)
    {
        _screen = screen;
        Bounds = new Rectangle(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height);
        WorkingArea = new Rectangle(screen.WorkingArea.X, screen.WorkingArea.Y, screen.WorkingArea.Width, screen.WorkingArea.Height);
        Primary = screen.IsPrimary;
    }

    public static string GetDeviceName(Avalonia.Platform.Screen screen) =>
        NativeMethods.GetMonitorDeviceName(screen.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);

    public static DesktopScreen[] AllScreens => DesktopServices.Run(() =>
        DesktopServices.GetWindow().Screens.All.Select(x => new DesktopScreen(x)).ToArray());

    public static DesktopScreen PrimaryScreen => AllScreens.FirstOrDefault(x => x.Primary) ?? AllScreens.FirstOrDefault();

    public static DesktopScreen FromPoint(Point point) => DesktopServices.Run(() =>
    {
        var screens = DesktopServices.GetWindow().Screens;
        var screen = screens.ScreenFromPoint(new Avalonia.PixelPoint(point.X, point.Y)) ?? screens.Primary;
        return screen == null ? null : new DesktopScreen(screen);
    });

    public static DesktopScreen FromRectangle(Rectangle bounds) => DesktopServices.Run(() =>
    {
        var screens = DesktopServices.GetWindow().Screens;
        var screen = screens.ScreenFromBounds(new Avalonia.PixelRect(bounds.X, bounds.Y, bounds.Width, bounds.Height)) ?? screens.Primary;
        return screen == null ? null : new DesktopScreen(screen);
    });

    public static DesktopScreen FromHandle(IntPtr handle) =>
        OperatingSystem.IsWindows() ? FromRectangle(NativeMethods.GetWindowRect(handle)) : PrimaryScreen;
}
