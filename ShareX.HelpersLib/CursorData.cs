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

using Microsoft.Win32;
using SkiaSharp;
using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace ShareX.HelpersLib
{
    public class CursorData
    {
        public IntPtr Handle { get; private set; }
        public Point Position { get; private set; }
        public Size Size { get; private set; }
        public float SizeMultiplier { get; private set; }
        public bool IsDefaultSize => SizeMultiplier == 1f;
        public Point Hotspot { get; private set; }
        public Point DrawPosition => new Point(Position.X - Hotspot.X, Position.Y - Hotspot.Y);
        public bool IsVisible { get; private set; }
        private Size _nativeSize;
        internal Size EffectiveSize => Size.IsEmpty ? _nativeSize : Size;

        public CursorData()
        {
            UpdateCursorData();
        }

        public void UpdateCursorData()
        {
            Handle = IntPtr.Zero;
            Position = Point.Empty;
            IsVisible = false;
            _nativeSize = Size.Empty;

            CursorInfo cursorInfo = new CursorInfo();
            cursorInfo.cbSize = Unsafe.SizeOf<CursorInfo>();

            if (NativeMethods.GetCursorInfo(out cursorInfo))
            {
                Handle = cursorInfo.hCursor;
                Position = cursorInfo.ptScreenPos;
                Size = Size.Empty;
                SizeMultiplier = GetCursorSizeMultiplier();
                IsVisible = cursorInfo.flags == NativeConstants.CURSOR_SHOWING;

                if (IsVisible && Handle != IntPtr.Zero)
                {
                    IntPtr copiedIcon = IntPtr.Zero;
                    IconInfo iconInfo = default;
                    bool gotInfo = false;
                    try
                    {
                        gotInfo = NativeMethods.GetIconInfo(Handle, out iconInfo);
                        if (!gotInfo)
                        {
                            copiedIcon = NativeMethods.CopyIcon(Handle);
                            if (copiedIcon != IntPtr.Zero)
                            {
                                gotInfo = NativeMethods.GetIconInfo(copiedIcon, out iconInfo);
                            }
                        }

                        if (gotInfo)
                        {
                            if (IsDefaultSize)
                            {
                                Hotspot = new Point(iconInfo.xHotspot, iconInfo.yHotspot);
                            }
                            else
                            {
                                Hotspot = new Point((int)Math.Round(iconInfo.xHotspot * SizeMultiplier), (int)Math.Round(iconInfo.yHotspot * SizeMultiplier));
                            }

                            IntPtr sizeBmp = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
                            if (sizeBmp != IntPtr.Zero)
                            {
                                Size bmpSize = WindowsImageInterop.GetBitmapSize(sizeBmp);
                                int cursorWidth = bmpSize.Width;
                                int cursorHeight = iconInfo.hbmColor != IntPtr.Zero ? bmpSize.Height : bmpSize.Height / 2;
                                if (cursorWidth > 0 && cursorHeight > 0)
                                {
                                    _nativeSize = new Size(cursorWidth, cursorHeight);
                                    if (!IsDefaultSize)
                                    {
                                        Size = new Size((int)Math.Round(cursorWidth * SizeMultiplier), (int)Math.Round(cursorHeight * SizeMultiplier));
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (gotInfo)
                        {
                            if (iconInfo.hbmColor != IntPtr.Zero)
                            {
                                NativeMethods.DeleteObject(iconInfo.hbmColor);
                            }

                            if (iconInfo.hbmMask != IntPtr.Zero)
                            {
                                NativeMethods.DeleteObject(iconInfo.hbmMask);
                            }
                        }

                        if (copiedIcon != IntPtr.Zero)
                        {
                            NativeMethods.DestroyIcon(copiedIcon);
                        }
                    }
                }
            }
        }

        private static float _cachedSizeMultiplier = 1f;
        private static long _cachedSizeMultiplierUntilTicks;
        // 0 = unstarted, 1 = subscription queued, 2 = subscribed
        private static int _userPrefHooked;

        private static void EnsureUserPreferenceHookAsync()
        {
            if (!OperatingSystem.IsWindows() || Interlocked.CompareExchange(ref _userPrefHooked, 1, 0) != 0)
            {
                return;
            }

            // Subscribe off the capture critical path so the first cold PrintScreen never stalls 2-5 ms
            // initializing Microsoft.Win32.SystemEvents' hidden broadcast window/thread.
            bool queued = false;
            try
            {
                queued = ThreadPool.UnsafeQueueUserWorkItem(static _ =>
                {
                    try
                    {
                        SystemEvents.UserPreferenceChanged += static (_, _) => Volatile.Write(ref _cachedSizeMultiplierUntilTicks, 0);
                        Volatile.Write(ref _userPrefHooked, 2);
                        Volatile.Write(ref _cachedSizeMultiplierUntilTicks, 0);
                    }
                    catch
                    {
                        Interlocked.CompareExchange(ref _userPrefHooked, 0, 1);
                    }
                }, (object)null, preferLocal: false);
            }
            catch
            {
                queued = false;
            }
            if (!queued)
            {
                Interlocked.CompareExchange(ref _userPrefHooked, 0, 1);
            }
        }

        public static float GetCursorSizeMultiplier()
        {
            long now = Environment.TickCount64;
            if (now < Volatile.Read(ref _cachedSizeMultiplierUntilTicks))
            {
                return Volatile.Read(ref _cachedSizeMultiplier);
            }

            float sizeMultiplier = 1f;

            int? cursorSize = RegistryHelpers.GetValueDWord(@"SOFTWARE\Microsoft\Accessibility", "CursorSize");

            if (cursorSize != null && cursorSize > 1)
            {
                sizeMultiplier = 1f + ((cursorSize.Value - 1) * 0.5f);
            }

            Volatile.Write(ref _cachedSizeMultiplier, sizeMultiplier);
            long ttlMs = Volatile.Read(ref _userPrefHooked) == 2 ? 60000L : 2000L;
            Volatile.Write(ref _cachedSizeMultiplierUntilTicks, now + ttlMs);
            EnsureUserPreferenceHookAsync();
            return sizeMultiplier;
        }

        public void DrawCursor(IntPtr hdcDest)
        {
            DrawCursor(hdcDest, Point.Empty);
        }

        public void DrawCursor(IntPtr hdcDest, Point offset)
        {
            if (IsVisible)
            {
                Point drawPosition = new Point(DrawPosition.X - offset.X, DrawPosition.Y - offset.Y);

                NativeMethods.DrawIconEx(hdcDest, drawPosition.X, drawPosition.Y, Handle, Size.Width, Size.Height, 0, IntPtr.Zero, NativeConstants.DI_NORMAL);
            }
        }

        public void DrawCursor(SKBitmap image) => DrawCursor(image, Point.Empty);

        public void DrawCursor(SKBitmap image, Point offset) => _ = DrawCursorWithBounds(image, offset);

        public unsafe Rectangle DrawCursorWithBounds(SKBitmap image, Point offset)
        {
            if (!IsVisible || image == null) return Rectangle.Empty;
            Point position = new(DrawPosition.X - offset.X, DrawPosition.Y - offset.Y);
            Size effectiveSize = Size.IsEmpty ? _nativeSize : Size;
            const int maxCursorExtent = 512;
            int cw = effectiveSize.Width > 0 ? effectiveSize.Width : maxCursorExtent;
            int ch = effectiveSize.Height > 0 ? effectiveSize.Height : maxCursorExtent;
            if (position.X + cw <= 0 || position.Y + ch <= 0 || position.X >= image.Width || position.Y >= image.Height)
            {
                return Rectangle.Empty;
            }

            using SKBitmap cursor = ToBitmap(image, offset);
            if (cursor == null) return Rectangle.Empty;
            if (position.X + cursor.Width <= 0 || position.Y + cursor.Height <= 0) return Rectangle.Empty;

            if (image.ColorType == SKColorType.Bgra8888 &&
                cursor.ColorType == SKColorType.Bgra8888 &&
                cursor.AlphaType == SKAlphaType.Premul &&
                (image.AlphaType == SKAlphaType.Opaque || image.AlphaType == SKAlphaType.Premul || image.AlphaType == SKAlphaType.Unpremul))
            {
                IntPtr dstPtrInt = image.GetPixels();
                IntPtr srcPtrInt = cursor.GetPixels();
                if (dstPtrInt != IntPtr.Zero && srcPtrInt != IntPtr.Zero)
                {
                    int x0 = Math.Max(0, position.X);
                    int y0 = Math.Max(0, position.Y);
                    int x1 = Math.Min(image.Width, position.X + cursor.Width);
                    int y1 = Math.Min(image.Height, position.Y + cursor.Height);
                    int srcX0 = x0 - position.X;
                    int srcY0 = y0 - position.Y;
                    int copyW = x1 - x0;
                    int copyH = y1 - y0;
                    bool canDirectBlend = true;
                    if (copyW > 0 && copyH > 0)
                    {
                        byte* dstBase = (byte*)dstPtrInt;
                        byte* srcBase = (byte*)srcPtrInt;
                        int dstStride = image.RowBytes;
                        int srcStride = cursor.RowBytes;
                        bool dstUnpremul = image.AlphaType == SKAlphaType.Unpremul;
                        if (dstUnpremul)
                        {
                            // Premul SrcOver matches Skia on Unpremul when every destination pixel under the cursor is opaque (alpha == 255).
                            for (int y = 0; y < copyH && canDirectBlend; y++)
                            {
                                uint* dRow = (uint*)(dstBase + (long)(y0 + y) * dstStride) + x0;
                                for (int x = 0; x < copyW; x++)
                                {
                                    if ((dRow[x] >> 24) != 255u) { canDirectBlend = false; break; }
                                }
                            }
                        }
                        if (canDirectBlend)
                        {
                            bool dstOpaque = image.AlphaType == SKAlphaType.Opaque || dstUnpremul;
                            for (int y = 0; y < copyH; y++)
                            {
                                uint* sRow = (uint*)(srcBase + (long)(srcY0 + y) * srcStride) + srcX0;
                                uint* dRow = (uint*)(dstBase + (long)(y0 + y) * dstStride) + x0;
                                for (int x = 0; x < copyW; x++)
                                {
                                    uint s = sRow[x];
                                    uint sa = s >> 24;
                                    if (sa == 0) continue;
                                    if (sa == 255)
                                    {
                                        dRow[x] = s;
                                        continue;
                                    }
                                    uint d = dRow[x];
                                    uint invA256 = 256u - sa;
                                    uint sb = s & 0xFFu;
                                    uint sg = (s >> 8) & 0xFFu;
                                    uint sr = (s >> 16) & 0xFFu;
                                    uint db = d & 0xFFu;
                                    uint dg = (d >> 8) & 0xFFu;
                                    uint dr = (d >> 16) & 0xFFu;
                                    uint ob = sb + ((db * invA256) >> 8);
                                    uint og = sg + ((dg * invA256) >> 8);
                                    uint or_ = sr + ((dr * invA256) >> 8);
                                    if (ob > 255u) ob = 255u;
                                    if (og > 255u) og = 255u;
                                    if (or_ > 255u) or_ = 255u;
                                    uint oa = dstOpaque ? 255u : Math.Min(255u, sa + (((d >> 24) * invA256) >> 8));
                                    dRow[x] = (oa << 24) | (or_ << 16) | (og << 8) | ob;
                                }
                            }
                            image.NotifyPixelsChanged();
                        }
                    }
                    if (canDirectBlend)
                    {
                        return new Rectangle(position.X, position.Y, cursor.Width, cursor.Height);
                    }
                }
            }

            using SKCanvas canvas = new(image);
            canvas.DrawBitmap(cursor, position.X, position.Y);
            return new Rectangle(position.X, position.Y, cursor.Width, cursor.Height);
        }

        public SKBitmap ToBitmap() => WindowsImageInterop.FromIcon(Handle, Size.IsEmpty ? _nativeSize : Size);

        public SKBitmap ToBitmap(SKBitmap background, Point offset) => WindowsImageInterop.FromIcon(Handle, Size.IsEmpty ? _nativeSize : Size, background,
            new Point(DrawPosition.X - offset.X, DrawPosition.Y - offset.Y));
    }
}
