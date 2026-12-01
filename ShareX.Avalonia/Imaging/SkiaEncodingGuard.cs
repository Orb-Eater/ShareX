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

using SkiaSharp;

namespace ShareX.AvaloniaUI.Imaging;

/// <summary>
/// Validates native SkiaSharp / libjpeg-turbo image dimension limits before invoking unmanaged encoders.
/// </summary>
public static class SkiaEncodingGuard
{
    // libjpeg-turbo enforces JPEG_MAX_DIMENSION = 65500; SkiaSharp's sk_jpegencoder_encode crashes with 0xC0000005 above it.
    public const int MaxJpegDimension = 65500;

    public static bool CanEncodeJpeg(int width, int height)
        => width is > 0 and <= MaxJpegDimension && height is > 0 and <= MaxJpegDimension;

    public static bool CanEncodeJpeg(SKBitmap? bitmap)
        => bitmap != null && CanEncodeJpeg(bitmap.Width, bitmap.Height);

    public static string GetJpegDimensionErrorMessage(int width, int height)
        => width <= 0 || height <= 0
            ? $"JPEG encoding requires positive image dimensions (actual: {width}x{height})."
            : $"JPEG encoding does not support images larger than {MaxJpegDimension}x{MaxJpegDimension} pixels (actual: {width}x{height}).";

    public static void EnsureJpegSupported(int width, int height)
    {
        if (!CanEncodeJpeg(width, height))
        {
            throw new InvalidOperationException(GetJpegDimensionErrorMessage(width, height));
        }
    }

    public static void EnsureJpegSupported(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        EnsureJpegSupported(bitmap.Width, bitmap.Height);
    }
}
