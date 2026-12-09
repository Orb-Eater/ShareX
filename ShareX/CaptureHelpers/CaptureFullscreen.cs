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
using System;
using System.Drawing;

namespace ShareX
{
    public class CaptureFullscreen : CaptureBase
    {
        private const AfterCaptureTasks DisallowedProgressiveTasks =
            AfterCaptureTasks.ShowQuickTaskMenu |
            AfterCaptureTasks.UploadImageToHost |
            AfterCaptureTasks.AnnotateImage |
            AfterCaptureTasks.BeautifyImage |
            AfterCaptureTasks.AddImageEffects |
            AfterCaptureTasks.OpenInPhotoEditor |
            AfterCaptureTasks.ShowAfterCaptureWindow |
            AfterCaptureTasks.SaveImageToFileWithDialog |
            AfterCaptureTasks.DoOCR |
            AfterCaptureTasks.PerformActions |
            AfterCaptureTasks.PinToScreen |
            AfterCaptureTasks.SendImageToPrinter;

        private const AfterCaptureTasks DisallowedDirectRingTasks =
            DisallowedProgressiveTasks |
            AfterCaptureTasks.SaveThumbnailImageToFile |
            AfterCaptureTasks.DeleteFile |
            AfterCaptureTasks.AnalyzeImage;

        protected override TaskMetadata Execute(TaskSettings taskSettings)
        {
            bool wantsClipboard = taskSettings != null && (taskSettings.AfterCaptureJob & AfterCaptureTasks.CopyImageToClipboard) != 0;
            bool canFuseDib = wantsClipboard && (!HelpersOptions.UseAlternativeClipboardCopyImage || HelpersOptions.DefaultCopyImageFillBackground);

            Rectangle rect = CaptureHelpers.GetScreenWorkingArea();
            TaskMetadata metadata = CreateMetadata(rect);
            var screenshot = TaskHelpers.GetScreenshot(taskSettings);

            FastPngWriter.DirectRingSession directRing = TryCreateDirectRingSession(taskSettings, wantsClipboard, canFuseDib);
            if (directRing != null)
            {
                try
                {
                    bool captured = screenshot.TryCaptureFullscreenDirectRing(directRing, out bool cancelRequest);
                    if (cancelRequest)
                    {
                        return metadata;
                    }
                    if (captured && directRing.IsCompleted)
                    {
                        metadata.ImageIsKnownOpaque = true;
                        metadata.SetImageDimensions(directRing.Width, directRing.Height);
                        metadata.SetDirectRingPng(directRing);
                        directRing = null;
                        return metadata;
                    }
                }
                finally
                {
                    directRing?.Dispose();
                }
            }

            FastPngWriter.ProgressiveSession progressive = TryCreateProgressiveSession(taskSettings, canFuseDib);
            try
            {
                metadata.Image = screenshot.CaptureFullscreenProgressive(progressive);
                metadata.ImageIsKnownOpaque = metadata.Image != null;
                if (metadata.Image != null && progressive != null && progressive.IsBound)
                {
                    metadata.SetProgressivePng(progressive);
                    progressive = null;
                }
                return metadata;
            }
            finally
            {
                progressive?.Dispose();
            }
        }

        private static FastPngWriter.DirectRingSession TryCreateDirectRingSession(TaskSettings taskSettings, bool wantsClipboard, bool canFuseDib)
        {
            if (!OperatingSystem.IsWindows() || taskSettings == null || taskSettings.ImageSettings == null)
            {
                return null;
            }
            if (wantsClipboard && !canFuseDib)
            {
                return null;
            }
            if (taskSettings.CaptureSettings?.HDRScreenshotColorCorrection == true)
            {
                return null;
            }
            if (ApplicationState.SettingsOrNull is { HistorySaveTasks: true, HistorySaveOCRText: true })
            {
                return null;
            }
            AfterCaptureTasks job = taskSettings.AfterCaptureJob;
            if ((job & AfterCaptureTasks.SaveImageToFile) == 0 ||
                (job & DisallowedDirectRingTasks) != 0)
            {
                return null;
            }

            EImageFormat rawFormat = taskSettings.ImageSettings.ImageFormat;
            EImageFormat targetFormat = (uint)rawFormat <= (uint)EImageFormat.BMP
                ? rawFormat
                : EImageFormat.PNG;
            if (targetFormat != EImageFormat.PNG ||
                taskSettings.ImageSettings.ImageAutoUseJPEG ||
                ApplicationState.SettingsOrNull?.PNGStripColorSpaceInformation == true)
            {
                return null;
            }

            SkiaSharp.SKPngEncoderOptions opts = TaskHelpers.GetPNGEncoderOptions(taskSettings.ImageSettings);
            return SkiaImageHelpers.TryCreateDirectRingOpaquePngSession(taskSettings.ImageSettings.ImagePNGBitDepth, opts, canFuseDib);
        }

        private static FastPngWriter.ProgressiveSession TryCreateProgressiveSession(TaskSettings taskSettings, bool allocDibHGlobal)
        {
            if (!OperatingSystem.IsWindows() || taskSettings == null || taskSettings.ImageSettings == null)
            {
                return null;
            }
            AfterCaptureTasks job = taskSettings.AfterCaptureJob;
            if ((job & AfterCaptureTasks.SaveImageToFile) == 0 ||
                (job & DisallowedProgressiveTasks) != 0)
            {
                return null;
            }

            EImageFormat rawFormat = taskSettings.ImageSettings.ImageFormat;
            EImageFormat targetFormat = (uint)rawFormat <= (uint)EImageFormat.BMP
                ? rawFormat
                : EImageFormat.PNG;
            if (targetFormat != EImageFormat.PNG ||
                taskSettings.ImageSettings.ImageAutoUseJPEG ||
                ApplicationState.SettingsOrNull?.PNGStripColorSpaceInformation == true)
            {
                return null;
            }

            SkiaSharp.SKPngEncoderOptions opts = TaskHelpers.GetPNGEncoderOptions(taskSettings.ImageSettings);
            bool allowContinue = taskSettings.CaptureSettings?.ShowCursor != true;
            return SkiaImageHelpers.TryCreateProgressiveOpaquePngSession(taskSettings.ImageSettings.ImagePNGBitDepth, opts, allocDibHGlobal, allowContinue);
        }
    }
}