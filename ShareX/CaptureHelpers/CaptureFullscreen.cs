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
            Rectangle workingArea = CaptureHelpers.GetScreenWorkingArea();
            TaskMetadata metadata = CreateMetadata(workingArea);
            Rectangle captureBounds = CaptureHelpers.GetScreenBounds();
            var screenshot = TaskHelpers.GetScreenshot(taskSettings);

            if (TryExecuteDirectRing(screenshot, captureBounds, taskSettings, metadata,
                out bool cancelRequest, out bool dxgiAcquireFailed, out AutoIncRollback autoIncRollback))
            {
                return metadata;
            }
            if (cancelRequest)
            {
                return metadata;
            }

            bool wantsClipboard = taskSettings != null && (taskSettings.AfterCaptureJob & AfterCaptureTasks.CopyImageToClipboard) != 0;
            bool canFuseDib = wantsClipboard && (!HelpersOptions.UseAlternativeClipboardCopyImage || HelpersOptions.DefaultCopyImageFillBackground);
            FastPngWriter.ProgressiveSession progressive = null;
            try
            {
                progressive = TryCreateProgressiveSession(taskSettings, canFuseDib);
                metadata.Image = screenshot.CaptureFullscreenProgressive(progressive, allowDxgi: !dxgiAcquireFailed);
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
                if (metadata.Image == null)
                {
                    RollbackAutoIncrement(metadata, autoIncRollback);
                }
                progressive?.Dispose();
            }
        }

        internal readonly record struct AutoIncRollback(bool Incremented, int SavedValue, int AfterValue);

        internal static void RollbackAutoIncrement(TaskMetadata metadata, AutoIncRollback rollback)
        {
            if (rollback.Incremented)
            {
                ApplicationConfig appCfg = ApplicationState.SettingsOrNull;
                if (appCfg != null && appCfg.NameParserAutoIncrementNumber == rollback.AfterValue)
                {
                    appCfg.NameParserAutoIncrementNumber = rollback.SavedValue;
                }
            }
            if (metadata != null)
            {
                metadata.PreResolvedFileName = null;
                metadata.PreResolvedFilePath = null;
                metadata.HasPreResolvedFilePath = false;
            }
        }

        internal static bool TryExecuteDirectRing(ShareX.ScreenCaptureLib.Screenshot screenshot, Rectangle captureBounds,
            TaskSettings taskSettings, TaskMetadata metadata, out bool cancelRequest, out bool dxgiAcquireFailed, out AutoIncRollback autoIncRollback)
        {
            cancelRequest = false;
            dxgiAcquireFailed = false;
            autoIncRollback = default;
            if (screenshot == null || taskSettings == null || metadata == null)
            {
                return false;
            }

            if (screenshot.RemoveOutsideScreenArea)
            {
                captureBounds = Rectangle.Intersect(CaptureHelpers.GetScreenBounds(), captureBounds);
            }

            if (!FastPngWriter.CanUseDirectRingSize(captureBounds.Width, captureBounds.Height))
            {
                return false;
            }

            bool wantsClipboard = (taskSettings.AfterCaptureJob & AfterCaptureTasks.CopyImageToClipboard) != 0;
            bool canFuseDib = wantsClipboard && (!HelpersOptions.UseAlternativeClipboardCopyImage || HelpersOptions.DefaultCopyImageFillBackground);
            FastPngWriter.DirectRingSession directRing = TryCreateDirectRingSession(taskSettings, wantsClipboard, canFuseDib);
            if (directRing == null) return false;

            bool incrementedAutoInc = false;
            int savedAutoInc = 0;
            int afterAutoInc = 0;
            ApplicationConfig appCfg = ApplicationState.SettingsOrNull;
            try
            {
                // Pre-resolve non-interactive target path so DirectRingSession overlaps CreateFileW + sequential
                // band writes directly with the 3-slot DXGI staging ring, without ever clobbering an existing file on abort.
                FileExistAction existAction = taskSettings.ImageSettings.FileExistAction;
                if (appCfg != null && existAction != FileExistAction.Ask)
                {
                    savedAutoInc = appCfg.NameParserAutoIncrementNumber;
                    metadata.SetImageDimensions(captureBounds.Width, captureBounds.Height);
                    string resolvedName = TaskHelpers.GetFileName(taskSettings, "png", metadata);
                    afterAutoInc = appCfg.NameParserAutoIncrementNumber;
                    incrementedAutoInc = afterAutoInc != savedAutoInc;
                    string resolvedFolder = TaskHelpers.GetScreenshotsFolder(taskSettings, metadata);
                    string resolvedPath = TaskHelpers.HandleExistsFile(resolvedFolder, resolvedName, taskSettings);
                    metadata.PreResolvedFileName = resolvedName;
                    metadata.PreResolvedFilePath = resolvedPath;
                    metadata.HasPreResolvedFilePath = true;

                    bool safeToPreOpen = !string.IsNullOrEmpty(resolvedPath) &&
                        (existAction != FileExistAction.Overwrite || !System.IO.File.Exists(resolvedPath));
                    if (safeToPreOpen)
                    {
                        directRing.ConfigureStreamingFilePath(resolvedPath);
                    }
                }

                bool captured = screenshot.TryCaptureRectangleDirectRing(captureBounds, directRing, out cancelRequest, out dxgiAcquireFailed);
                if (cancelRequest)
                {
                    RollbackAutoIncrement(metadata, new AutoIncRollback(incrementedAutoInc, savedAutoInc, afterAutoInc));
                    return false;
                }
                if (captured && directRing.IsCompleted)
                {
                    metadata.ImageIsKnownOpaque = true;
                    metadata.SetImageDimensions(directRing.Width, directRing.Height);
                    metadata.SetDirectRingPng(directRing);
                    directRing = null;
                    return true;
                }

                // Clear pre-resolved path on fallback (keep PreResolvedFileName so %i is never incremented twice;
                // caller rolls back autoIncRollback if the fallback capture itself returns null).
                autoIncRollback = new AutoIncRollback(incrementedAutoInc, savedAutoInc, afterAutoInc);
                metadata.PreResolvedFilePath = null;
                metadata.HasPreResolvedFilePath = false;
                return false;
            }
            catch
            {
                RollbackAutoIncrement(metadata, new AutoIncRollback(incrementedAutoInc, savedAutoInc, afterAutoInc));
                throw;
            }
            finally
            {
                directRing?.Dispose();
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
            if (taskSettings.ImageSettings.ImageEffectOnlyRegionCapture)
            {
                job &= ~AfterCaptureTasks.AddImageEffects;
            }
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
            if (taskSettings.ImageSettings.ImageEffectOnlyRegionCapture)
            {
                job &= ~AfterCaptureTasks.AddImageEffects;
            }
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