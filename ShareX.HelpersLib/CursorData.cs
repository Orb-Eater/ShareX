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
    public partial class CursorData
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

        internal static unsafe bool TryReadCursorMetrics(
            IntPtr handle,
            float sizeMultiplier,
            out Point hotspot,
            out Size nativeSize,
            out Size effectiveSize)
        {
            hotspot = Point.Empty;
            nativeSize = Size.Empty;
            effectiveSize = Size.Empty;

            if (handle == IntPtr.Zero)
            {
                return false;
            }

            IntPtr copiedIcon = IntPtr.Zero;
            NativeIconInfo iconInfo = default;
            bool gotInfo = false;
            try
            {
                gotInfo = NativeMethods.GetIconInfoRaw(handle, &iconInfo) != 0;
                if (!gotInfo)
                {
                    copiedIcon = NativeMethods.CopyIcon(handle);
                    if (copiedIcon != IntPtr.Zero)
                    {
                        gotInfo = NativeMethods.GetIconInfoRaw(copiedIcon, &iconInfo) != 0;
                    }
                }

                if (gotInfo)
                {
                    float clampedMult = Math.Max(1f, sizeMultiplier);
                    bool isDefaultSize = clampedMult == 1f;
                    if (isDefaultSize)
                    {
                        hotspot = new Point(iconInfo.xHotspot, iconInfo.yHotspot);
                    }
                    else
                    {
                        hotspot = new Point(
                            (int)Math.Round(iconInfo.xHotspot * clampedMult),
                            (int)Math.Round(iconInfo.yHotspot * clampedMult));
                    }

                    IntPtr sizeBmp = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
                    if (sizeBmp != IntPtr.Zero && WindowsImageInterop.TryGetBitmapSize(sizeBmp, out Size bmpSize))
                    {
                        int cursorWidth = bmpSize.Width;
                        int cursorHeight = iconInfo.hbmColor != IntPtr.Zero ? bmpSize.Height : bmpSize.Height / 2;
                        if (cursorWidth > 0 && cursorHeight > 0)
                        {
                            nativeSize = new Size(cursorWidth, cursorHeight);
                            effectiveSize = isDefaultSize
                                ? nativeSize
                                : new Size(
                                    (int)Math.Round(cursorWidth * clampedMult),
                                    (int)Math.Round(cursorHeight * clampedMult));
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
                        NativeMethods.DeleteObjectRaw(iconInfo.hbmColor);
                    }

                    if (iconInfo.hbmMask != IntPtr.Zero)
                    {
                        NativeMethods.DeleteObjectRaw(iconInfo.hbmMask);
                    }
                }

                if (copiedIcon != IntPtr.Zero)
                {
                    NativeMethods.DestroyIconRaw(copiedIcon);
                }
            }

            return gotInfo;
        }

        public void UpdateCursorData()
        {
            Handle = IntPtr.Zero;
            Position = Point.Empty;
            IsVisible = false;
            _nativeSize = Size.Empty;

            unsafe
            {
                CursorInfo cursorInfo = default;
                cursorInfo.cbSize = sizeof(CursorInfo);

                if (NativeMethods.GetCursorInfoRaw(&cursorInfo) != 0)
                {
                    Handle = cursorInfo.hCursor;
                    Position = cursorInfo.ptScreenPos;
                    Size = Size.Empty;
                    SizeMultiplier = GetCursorSizeMultiplier();
                    IsVisible = cursorInfo.flags == NativeConstants.CURSOR_SHOWING;

                    if (IsVisible && Handle != IntPtr.Zero &&
                        TryReadCursorMetrics(Handle, SizeMultiplier, out Point hotspot, out Size nativeSize, out Size effectiveSize))
                    {
                        Hotspot = hotspot;
                        _nativeSize = nativeSize;
                        if (!IsDefaultSize && !effectiveSize.IsEmpty)
                        {
                            Size = effectiveSize;
                        }
                    }
                }
            }
        }

        private static partial class NativeReg
        {
            internal static readonly IntPtr HKEY_CURRENT_USER = unchecked((IntPtr)(int)0x80000001);
            internal const uint RRF_RT_REG_DWORD = 0x00000010;
            internal const int ERROR_SUCCESS = 0;
            internal const int ERROR_FILE_NOT_FOUND = 2;
            internal const int ERROR_PATH_NOT_FOUND = 3;

            [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
            internal static partial int RegGetValueW(
                IntPtr hkey, string lpSubKey, string lpValue, uint dwFlags,
                out uint pdwType, out uint pvData, ref uint pcbData);
        }

        // Low 32 bits = BitConverter.SingleToUInt32Bits(multiplier); bit 32 = trusted (1 = valid DWORD or absent, 0 = wrong-type/error).
        private static long _cachedMultiplierPacked = PackMultiplier(1f, trusted: true);
        private static long _cachedSizeMultiplierUntilTicks;
        // 0 = unstarted, 1 = subscription queued, 2 = subscribed
        private static int _userPrefHooked;
        // Set when cursor size multiplier was read while _userPrefHooked == 0, so FlushDeferredUserPreferenceHook() only
        // hooks SystemEvents when cursor size was actually queried (never on CaptureCursor == false captures).
        private static int _userPrefHookNeeded;

        private static long PackMultiplier(float mult, bool trusted) =>
            (long)BitConverter.SingleToUInt32Bits(mult) | (trusted ? (1L << 32) : 0L);

        internal static void FlushDeferredUserPreferenceHook()
        {
            if (!OperatingSystem.IsWindows() || Volatile.Read(ref _userPrefHooked) != 0)
            {
                return;
            }

            if (Interlocked.Exchange(ref _userPrefHookNeeded, 0) != 0)
            {
                EnsureUserPreferenceHookAsync();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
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
                        Volatile.Write(ref _userPrefHookNeeded, 1);
                        Interlocked.CompareExchange(ref _userPrefHooked, 0, 1);
                        Volatile.Write(ref _userPrefHookNeeded, 1);
                    }
                }, (object)null, preferLocal: false);
            }
            catch
            {
                queued = false;
            }
            if (!queued)
            {
                Volatile.Write(ref _userPrefHookNeeded, 1);
                Interlocked.CompareExchange(ref _userPrefHooked, 0, 1);
                Volatile.Write(ref _userPrefHookNeeded, 1);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool ParseCursorSizeRegResult(int err, uint size, uint rawVal, out float sizeMultiplier)
        {
            sizeMultiplier = 1f;
            if (err == NativeReg.ERROR_SUCCESS && size == sizeof(uint))
            {
                int cursorSize = unchecked((int)rawVal);
                if (cursorSize > 1)
                {
                    sizeMultiplier = 1f + ((cursorSize - 1) * 0.5f);
                }
                return true;
            }

            if (err == NativeReg.ERROR_FILE_NOT_FOUND || err == NativeReg.ERROR_PATH_NOT_FOUND)
            {
                return true;
            }

            // Wrong type (ERROR_UNSUPPORTED_TYPE = 1630), ERROR_MORE_DATA, or access error: fail closed for trust.
            return false;
        }

        internal static bool TryReadCursorSizeMultiplierFromRegistry(
            IntPtr hkey, string subKey, string valueName, out float sizeMultiplier)
        {
            uint size = sizeof(uint);
            int err = NativeReg.RegGetValueW(
                hkey, subKey, valueName, NativeReg.RRF_RT_REG_DWORD, out _, out uint rawVal, ref size);
            return ParseCursorSizeRegResult(err, size, rawVal, out sizeMultiplier);
        }

        internal static bool TryGetCursorSizeMultiplierStrict(out float sizeMultiplier)
        {
            long now = Environment.TickCount64;
            if (now < Volatile.Read(ref _cachedSizeMultiplierUntilTicks))
            {
                long packed = Volatile.Read(ref _cachedMultiplierPacked);
                sizeMultiplier = BitConverter.UInt32BitsToSingle(unchecked((uint)packed));
                return (packed & (1L << 32)) != 0;
            }

            if (!OperatingSystem.IsWindows())
            {
                sizeMultiplier = 1f;
                return true;
            }

            bool trusted = TryReadCursorSizeMultiplierFromRegistry(
                NativeReg.HKEY_CURRENT_USER, @"SOFTWARE\Microsoft\Accessibility", "CursorSize", out float mult);

            Volatile.Write(ref _cachedMultiplierPacked, PackMultiplier(mult, trusted));
            if (Volatile.Read(ref _userPrefHooked) == 0)
            {
                Volatile.Write(ref _userPrefHookNeeded, 1);
            }
            long ttlMs = Volatile.Read(ref _userPrefHooked) == 2 ? 60000L : 2000L;
            Volatile.Write(ref _cachedSizeMultiplierUntilTicks, now + ttlMs);
            sizeMultiplier = mult;
            return trusted;
        }

        public static float GetCursorSizeMultiplier()
        {
            TryGetCursorSizeMultiplierStrict(out float mult);
            return mult;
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
