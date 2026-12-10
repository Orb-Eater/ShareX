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
using System.Drawing;
using System.Linq;

namespace ShareX.HelpersLib
{
    public static class CaptureHelpers
    {
        public static Rectangle GetScreenBounds()
        {
            if (OperatingSystem.IsWindows())
            {
                int w = NativeMethods.GetSystemMetrics(SystemMetric.SM_CXVIRTUALSCREEN);
                int h = NativeMethods.GetSystemMetrics(SystemMetric.SM_CYVIRTUALSCREEN);
                if (w > 0 && h > 0)
                {
                    int x = NativeMethods.GetSystemMetrics(SystemMetric.SM_XVIRTUALSCREEN);
                    int y = NativeMethods.GetSystemMetrics(SystemMetric.SM_YVIRTUALSCREEN);
                    return new Rectangle(x, y, w, h);
                }
            }

            return ShareX.AvaloniaUI.Integration.DesktopServices.Run(() =>
            {
                var all = ShareX.AvaloniaUI.Integration.DesktopServices.GetWindow().Screens.All;
                Rectangle result = Rectangle.Empty;
                for (int i = 0; i < all.Count; i++)
                {
                    var b = all[i].Bounds;
                    Rectangle r = new Rectangle(b.X, b.Y, b.Width, b.Height);
                    result = result.IsEmpty ? r : Rectangle.Union(result, r);
                }
                return result;
            });
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct WIN32_MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static unsafe extern int EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, int> lpfnEnum, IntPtr dwData);

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        private static unsafe extern int GetMonitorInfoW(IntPtr hMonitor, WIN32_MONITORINFO* lpmi);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        private const uint MONITOR_DEFAULTTOPRIMARY = 1;

        internal static volatile bool ForceWin32WorkingAreaFailureForTesting;

        private static unsafe bool TryGetWin32MonitorRect(Point point, bool workingArea, out Rectangle rect)
        {
            rect = Rectangle.Empty;
            if (!OperatingSystem.IsWindows()) return false;
            IntPtr hMon = MonitorFromPoint(new POINT(point.X, point.Y), MONITOR_DEFAULTTOPRIMARY);
            if (hMon == IntPtr.Zero) return false;
            WIN32_MONITORINFO mi = new() { cbSize = sizeof(WIN32_MONITORINFO) };
            if (GetMonitorInfoW(hMon, &mi) == 0) return false;
            RECT r = workingArea ? mi.rcWork : mi.rcMonitor;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0) return false;
            rect = new Rectangle(r.Left, r.Top, w, h);
            return true;
        }

        internal struct WorkingAreaUnionState
        {
            public int HasAny;
            public int Left, Top, Right, Bottom;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static void AccumulateWorkingAreaRect(ref WorkingAreaUnionState st, RECT w)
        {
            if (w.Right > w.Left && w.Bottom > w.Top)
            {
                if (st.HasAny == 0)
                {
                    st.Left = w.Left;
                    st.Top = w.Top;
                    st.Right = w.Right;
                    st.Bottom = w.Bottom;
                    st.HasAny = 1;
                }
                else
                {
                    if (w.Left < st.Left) st.Left = w.Left;
                    if (w.Top < st.Top) st.Top = w.Top;
                    if (w.Right > st.Right) st.Right = w.Right;
                    if (w.Bottom > st.Bottom) st.Bottom = w.Bottom;
                }
            }
        }

        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
        private static unsafe int CollectWorkingAreaMonitor(IntPtr hMon, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData)
        {
            try
            {
                if (dwData != IntPtr.Zero)
                {
                    WIN32_MONITORINFO mi = new() { cbSize = sizeof(WIN32_MONITORINFO) };
                    if (GetMonitorInfoW(hMon, &mi) != 0)
                    {
                        AccumulateWorkingAreaRect(ref *(WorkingAreaUnionState*)dwData, mi.rcWork);
                    }
                }
                return 1;
            }
            catch
            {
                return 0;
            }
        }

        internal static unsafe bool TryGetScreenWorkingAreaWin32(out Rectangle rect)
        {
            rect = Rectangle.Empty;
            if (!OperatingSystem.IsWindows() || ForceWin32WorkingAreaFailureForTesting)
            {
                return false;
            }

            WorkingAreaUnionState st = default;
            int ok = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, &CollectWorkingAreaMonitor, (IntPtr)(&st));
            if (ok != 0 && st.HasAny != 0)
            {
                rect = new Rectangle(st.Left, st.Top, st.Right - st.Left, st.Bottom - st.Top);
                return true;
            }

            return false;
        }

        public static Rectangle GetScreenWorkingArea()
        {
            if (TryGetScreenWorkingAreaWin32(out Rectangle rect))
            {
                return rect;
            }

            return ShareX.AvaloniaUI.Integration.DesktopServices.Run(() =>
            {
                var all = ShareX.AvaloniaUI.Integration.DesktopServices.GetWindow().Screens.All;
                Rectangle result = Rectangle.Empty;
                for (int i = 0; i < all.Count; i++)
                {
                    var w = all[i].WorkingArea;
                    Rectangle r = new Rectangle(w.X, w.Y, w.Width, w.Height);
                    result = result.IsEmpty ? r : Rectangle.Union(result, r);
                }
                return result;
            });
        }

        public static Rectangle GetScreenBounds(IntPtr handle, bool workingArea)
        {
            DesktopScreen screen = DesktopScreen.FromHandle(handle);
            return workingArea ? screen.WorkingArea : screen.Bounds;
        }

        public static Rectangle GetActiveScreenBounds()
        {
            Point pt = GetCursorPosition();
            if (TryGetWin32MonitorRect(pt, workingArea: false, out Rectangle r))
            {
                return r;
            }
            return DesktopScreen.FromPoint(pt).Bounds;
        }

        public static Rectangle GetActiveScreenWorkingArea()
        {
            Point pt = GetCursorPosition();
            if (TryGetWin32MonitorRect(pt, workingArea: true, out Rectangle r))
            {
                return r;
            }
            return DesktopScreen.FromPoint(pt).WorkingArea;
        }

        public static Rectangle GetPrimaryScreenBounds()
        {
            return DesktopScreen.PrimaryScreen.Bounds;
        }

        public static Point ScreenToClient(Point p)
        {
            Rectangle bounds = GetScreenBounds();
            int screenX = bounds.X;
            int screenY = bounds.Y;
            return new Point(p.X - screenX, p.Y - screenY);
        }

        public static Rectangle ScreenToClient(Rectangle r)
        {
            return new Rectangle(ScreenToClient(r.Location), r.Size);
        }

        public static Point ClientToScreen(Point p)
        {
            Rectangle bounds = GetScreenBounds();
            int screenX = bounds.X;
            int screenY = bounds.Y;
            return new Point(p.X + screenX, p.Y + screenY);
        }

        public static Rectangle ClientToScreen(Rectangle r)
        {
            return new Rectangle(ClientToScreen(r.Location), r.Size);
        }

        public static Point GetCursorPosition()
        {
            if (NativeMethods.GetCursorPos(out POINT point))
            {
                return (Point)point;
            }

            return Point.Empty;
        }

        public static void SetCursorPosition(int x, int y)
        {
            NativeMethods.SetCursorPos(x, y);
        }

        public static void SetCursorPosition(Point position)
        {
            SetCursorPosition(position.X, position.Y);
        }

        public static Color GetPixelColor()
        {
            return GetPixelColor(GetCursorPosition());
        }

        public static Color GetPixelColor(int x, int y)
        {
            IntPtr hdc = NativeMethods.GetDC(IntPtr.Zero);
            uint pixel = NativeMethods.GetPixel(hdc, x, y);
            NativeMethods.ReleaseDC(IntPtr.Zero, hdc);
            return Color.FromArgb((int)(pixel & 0x000000FF), (int)(pixel & 0x0000FF00) >> 8, (int)(pixel & 0x00FF0000) >> 16);
        }

        public static Color GetPixelColor(Point position)
        {
            return GetPixelColor(position.X, position.Y);
        }

        public static bool CheckPixelColor(int x, int y, Color color)
        {
            Color targetColor = GetPixelColor(x, y);

            return targetColor.R == color.R && targetColor.G == color.G && targetColor.B == color.B;
        }

        public static bool CheckPixelColor(int x, int y, Color color, byte variation)
        {
            Color targetColor = GetPixelColor(x, y);

            return targetColor.R.IsBetween((byte)(color.R - variation), (byte)(color.R + variation)) &&
                targetColor.G.IsBetween((byte)(color.G - variation), (byte)(color.G + variation)) &&
                targetColor.B.IsBetween((byte)(color.B - variation), (byte)(color.B + variation));
        }

        public static Rectangle CreateRectangle(int x, int y, int x2, int y2)
        {
            int width, height;

            if (x <= x2)
            {
                width = x2 - x + 1;
            }
            else
            {
                width = x - x2 + 1;
                x = x2;
            }

            if (y <= y2)
            {
                height = y2 - y + 1;
            }
            else
            {
                height = y - y2 + 1;
                y = y2;
            }

            return new Rectangle(x, y, width, height);
        }

        public static Rectangle CreateRectangle(Point pos, Point pos2)
        {
            return CreateRectangle(pos.X, pos.Y, pos2.X, pos2.Y);
        }

        public static RectangleF CreateRectangle(float x, float y, float x2, float y2)
        {
            float width, height;

            if (x <= x2)
            {
                width = x2 - x + 1;
            }
            else
            {
                width = x - x2 + 1;
                x = x2;
            }

            if (y <= y2)
            {
                height = y2 - y + 1;
            }
            else
            {
                height = y - y2 + 1;
                y = y2;
            }

            return new RectangleF(x, y, width, height);
        }

        public static RectangleF CreateRectangle(PointF pos, PointF pos2)
        {
            return CreateRectangle(pos.X, pos.Y, pos2.X, pos2.Y);
        }

        public static Point ProportionalPosition(Point pos, Point pos2)
        {
            Point newPosition = Point.Empty;
            int min;

            if (pos.X < pos2.X)
            {
                if (pos.Y < pos2.Y)
                {
                    min = Math.Min(pos2.X - pos.X, pos2.Y - pos.Y);
                    newPosition.X = pos.X + min;
                    newPosition.Y = pos.Y + min;
                }
                else
                {
                    min = Math.Min(pos2.X - pos.X, pos.Y - pos2.Y);
                    newPosition.X = pos.X + min;
                    newPosition.Y = pos.Y - min;
                }
            }
            else
            {
                if (pos.Y > pos2.Y)
                {
                    min = Math.Min(pos.X - pos2.X, pos.Y - pos2.Y);
                    newPosition.X = pos.X - min;
                    newPosition.Y = pos.Y - min;
                }
                else
                {
                    min = Math.Min(pos.X - pos2.X, pos2.Y - pos.Y);
                    newPosition.X = pos.X - min;
                    newPosition.Y = pos.Y + min;
                }
            }

            return newPosition;
        }

        public static PointF SnapPositionToDegree(PointF pos, PointF pos2, float degree, float startDegree)
        {
            float angle = MathHelpers.LookAtRadian(pos, pos2);
            float startAngle = MathHelpers.DegreeToRadian(startDegree);
            float snapAngle = MathHelpers.DegreeToRadian(degree);
            float newAngle = ((float)Math.Round((angle + startAngle) / snapAngle) * snapAngle) - startAngle;
            float distance = MathHelpers.Distance(pos, pos2);
            return pos.Add((PointF)MathHelpers.RadianToVector2(newAngle, distance));
        }

        public static PointF CalculateNewPosition(PointF posOnClick, PointF posCurrent, Size size)
        {
            if (posCurrent.X > posOnClick.X)
            {
                if (posCurrent.Y > posOnClick.Y)
                {
                    return new PointF(posOnClick.X + size.Width - 1, posOnClick.Y + size.Height - 1);
                }
                else
                {
                    return new PointF(posOnClick.X + size.Width - 1, posOnClick.Y - size.Height + 1);
                }
            }
            else
            {
                if (posCurrent.Y > posOnClick.Y)
                {
                    return new PointF(posOnClick.X - size.Width + 1, posOnClick.Y + size.Height - 1);
                }
                else
                {
                    return new PointF(posOnClick.X - size.Width + 1, posOnClick.Y - size.Height + 1);
                }
            }
        }

        public static RectangleF CalculateNewRectangle(PointF posOnClick, PointF posCurrent, Size size)
        {
            PointF newPosition = CalculateNewPosition(posOnClick, posCurrent, size);
            return CreateRectangle(posOnClick, newPosition);
        }

        public static Rectangle GetWindowRectangle(IntPtr handle)
        {
            Rectangle rect = Rectangle.Empty;

            if (NativeMethods.IsDWMEnabled() && NativeMethods.GetExtendedFrameBounds(handle, out Rectangle tempRect))
            {
                rect = tempRect;
            }

            if (rect.IsEmpty)
            {
                rect = NativeMethods.GetWindowRect(handle);
            }

            if (!Helpers.IsWindows10OrGreater() && NativeMethods.IsZoomed(handle))
            {
                rect = NativeMethods.MaximizedWindowFix(handle, rect);
            }

            return rect;
        }

        public static Rectangle GetActiveWindowRectangle()
        {
            IntPtr handle = NativeMethods.GetForegroundWindow();
            return GetWindowRectangle(handle);
        }

        public static Rectangle GetActiveWindowClientRectangle()
        {
            IntPtr handle = NativeMethods.GetForegroundWindow();
            return NativeMethods.GetClientRect(handle);
        }

        public static bool IsActiveWindowFullscreen()
        {
            IntPtr handle = NativeMethods.GetForegroundWindow();

            if (handle.ToInt32() > 0)
            {
                WindowInfo windowInfo = new WindowInfo(handle);
                string className = windowInfo.ClassName;
                string[] ignoreList = new string[] { "Progman", "WorkerW" };

                if (ignoreList.All(ignore => !className.Equals(ignore, StringComparison.OrdinalIgnoreCase)))
                {
                    Rectangle windowRectangle = windowInfo.Rectangle;
                    Rectangle monitorRectangle = DesktopScreen.FromRectangle(windowRectangle).Bounds;
                    return windowRectangle.Contains(monitorRectangle);
                }
            }

            return false;
        }

        public static Rectangle EvenRectangleSize(Rectangle rect)
        {
            rect.Width -= rect.Width & 1;
            rect.Height -= rect.Height & 1;
            return rect;
        }
    }
}
