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

namespace ShareX.ScreenCaptureLib
{
    public readonly record struct ScrollingCaptureTiffSaveResult(string FilePath, bool CopiedToClipboard);

    public class ScrollingCaptureOptions
    {
        public int StartDelay { get; set; } = 300;
        public bool AutoScrollTop { get; set; } = false;
        public int ScrollDelay { get; set; } = 300;
        public ScrollMethod ScrollMethod { get; set; } = ScrollMethod.MouseWheel;
        public ScrollingWheelInputMode WheelInputMode { get; set; } = ScrollingWheelInputMode.BlinkWarp;
        public int ScrollAmount { get; set; } = 2;
        public bool AutoIgnoreBottomEdge { get; set; } = true;
        public bool AutoUpload { get; set; } = false;
        public bool SkipPreviewWindow { get; set; } = false;
        public bool ShowRegion { get; set; } = true;
        public bool AutoSaveTallAsTiff { get; set; } = false;
        public int TallTiffMinHeight { get; set; } = 3500;
        public decimal TallTiffMinAspectRatio { get; set; } = 3.5m;

        public bool ShouldAutoSaveAsTiff(int width, int height)
        {
            if (!AutoSaveTallAsTiff || width <= 0 || height <= 0)
            {
                return false;
            }

            bool exceedsHeight = TallTiffMinHeight > 0 && height > TallTiffMinHeight;
            bool exceedsAspectRatio = TallTiffMinAspectRatio > 0m && (decimal)height / width > TallTiffMinAspectRatio;
            return exceedsHeight || exceedsAspectRatio;
        }
    }
}