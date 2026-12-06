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

using ShareX.HelpersLib;
using ShareX.Localization;
using System;
using System.IO;
using MessageBox = ShareX.AvaloniaUI.MessageBox;
using MessageBoxButtons = ShareX.AvaloniaUI.MessageBoxButtons;
using MessageBoxIcon = ShareX.AvaloniaUI.MessageBoxIcon;

namespace ShareX
{
    public class ImageData : IDisposable
    {
        public MemoryStream ImageStream { get; set; }
        public EImageFormat ImageFormat { get; set; }
        internal string FileExtensionOverride { get; set; }

        internal bool HasLosslessPreview { get; set; }

        internal string GetFileExtension() =>
            !string.IsNullOrEmpty(FileExtensionOverride) ? FileExtensionOverride : ImageFormat.GetFileExtension();

        public bool Write(string filePath) => Write(filePath, false, out _);

        internal bool Write(string filePath, bool capturePreview, out ReadOnlyMemory<byte> preview)
        {
            preview = default;
            try
            {
                if (ImageStream != null && !string.IsNullOrEmpty(filePath))
                {
                    if (capturePreview && HasLosslessPreview)
                    {
                        if (ImageStream.GetType() == typeof(MemoryStream) && ImageStream.TryGetBuffer(out ArraySegment<byte> segment))
                        {
                            if (!ImageStream.WriteToFile(filePath)) return false;
                            preview = new ReadOnlyMemory<byte>(segment.Array, segment.Offset, segment.Count);
                            return true;
                        }

                        byte[] snapshot = ImageStream.ToArray();
                        using MemoryStream saved = new(snapshot, 0, snapshot.Length, false, true);
                        saved.Position = ImageStream.Position;
                        try
                        {
                            if (!saved.WriteToFile(filePath)) return false;
                            preview = snapshot;
                            return true;
                        }
                        finally { ImageStream.Position = saved.Position; }
                    }
                    return ImageStream.WriteToFile(filePath);
                }
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e);

                string message = $"{Strings.ImageData_Write_Error_Message}\r\n\"{filePath}\"";

                if (FileHelpers.IsAccessBlocked(e))
                {
                    message += "\r\n\r\n" + Strings.YourAntiVirusSoftwareOrTheControlledFolderAccessFeatureInWindowsCouldBeBlockingShareX;
                }

                MessageBox.Show(message, "ShareX - " + Strings.Error, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }

            return false;
        }

        public void Dispose()
        {
            ImageStream?.Dispose();
        }
    }
}
