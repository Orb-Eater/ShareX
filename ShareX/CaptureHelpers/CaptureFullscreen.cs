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
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Threading;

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

        private static int _coldPrepUsed;
        internal static bool? OverlapColdPrepOverrideForTesting { get; set; }

        private static bool ShouldOverlapColdPrep(IntPtr fg)
        {
            bool? testOverride = OverlapColdPrepOverrideForTesting;
            if (testOverride.HasValue)
            {
                if (!testOverride.Value) return false;
            }
            else if (Volatile.Read(ref _coldPrepUsed) != 0)
            {
                return false;
            }

            if (fg != IntPtr.Zero &&
                (!NativeMethods.TryGetWindowProcessId(fg, out uint fgPid) || fgPid == (uint)Environment.ProcessId))
            {
                return false;
            }

            if (!testOverride.HasValue)
            {
                return Interlocked.Exchange(ref _coldPrepUsed, 1) == 0;
            }

            return true;
        }

        protected override TaskMetadata Execute(TaskSettings taskSettings)
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            Rectangle captureBounds = CaptureHelpers.GetScreenBounds();
            var screenshot = TaskHelpers.GetScreenshot(taskSettings);

            FastPngWriter.DirectRingSession directRing = TryPrepareDirectRing(screenshot, ref captureBounds, taskSettings, clipToScreenBounds: false);
            TaskMetadata metadata;
            bool cancelRequest = false;
            bool dxgiAcquireFailed = false;
            AutoIncRollback autoIncRollback = default;

            if (directRing != null && ShouldOverlapColdPrep(fg))
            {
                metadata = new TaskMetadata();
                if (TryExecuteDirectRingOverlapped(screenshot, fg, captureBounds, taskSettings, metadata, directRing,
                    out cancelRequest, out dxgiAcquireFailed, out autoIncRollback, out bool needsUiWorkingAreaFallback))
                {
                    return metadata;
                }
                if (cancelRequest)
                {
                    return metadata;
                }
                if (needsUiWorkingAreaFallback && fg != IntPtr.Zero)
                {
                    PopulateMetadata(metadata, fg, CaptureHelpers.GetScreenWorkingArea(), "explorer");
                }
            }
            else if (directRing != null)
            {
                try
                {
                    Rectangle workingArea = CaptureHelpers.GetScreenWorkingArea();
                    metadata = CreateMetadata(fg, workingArea, "explorer");
                }
                catch
                {
                    directRing.Dispose();
                    throw;
                }

                if (TryExecuteDirectRingPrepared(screenshot, captureBounds, taskSettings, metadata, directRing,
                    out cancelRequest, out dxgiAcquireFailed, out autoIncRollback))
                {
                    return metadata;
                }
                if (cancelRequest)
                {
                    return metadata;
                }
            }
            else
            {
                Rectangle workingArea = CaptureHelpers.GetScreenWorkingArea();
                metadata = CreateMetadata(fg, workingArea, "explorer");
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

            FastPngWriter.DirectRingSession directRing = TryPrepareDirectRing(screenshot, ref captureBounds, taskSettings, clipToScreenBounds: true);
            if (directRing == null) return false;

            return TryExecuteDirectRingPrepared(screenshot, captureBounds, taskSettings, metadata, directRing,
                out cancelRequest, out dxgiAcquireFailed, out autoIncRollback);
        }

        private static FastPngWriter.DirectRingSession TryPrepareDirectRing(
            ShareX.ScreenCaptureLib.Screenshot screenshot,
            ref Rectangle captureBounds,
            TaskSettings taskSettings,
            bool clipToScreenBounds)
        {
            if (screenshot == null || taskSettings == null)
            {
                return null;
            }

            if (clipToScreenBounds && screenshot.RemoveOutsideScreenArea)
            {
                captureBounds = Rectangle.Intersect(CaptureHelpers.GetScreenBounds(), captureBounds);
            }

            if (!FastPngWriter.CanUseDirectRingSize(captureBounds.Width, captureBounds.Height))
            {
                return null;
            }

            bool wantsClipboard = (taskSettings.AfterCaptureJob & AfterCaptureTasks.CopyImageToClipboard) != 0;
            bool canFuseDib = wantsClipboard && (!HelpersOptions.UseAlternativeClipboardCopyImage || HelpersOptions.DefaultCopyImageFillBackground);
            return TryCreateDirectRingSession(taskSettings, wantsClipboard, canFuseDib);
        }

        private static void ResolveDirectRingPath(
            FastPngWriter.DirectRingSession directRing,
            Rectangle captureBounds,
            TaskSettings taskSettings,
            TaskMetadata metadata,
            ApplicationConfig appCfg,
            out AutoIncRollback autoIncRollback)
        {
            autoIncRollback = default;

            // Pre-resolve non-interactive target path so DirectRingSession overlaps CreateFileW + sequential
            // band writes directly with the 3-slot DXGI staging ring, without ever clobbering an existing file on abort.
            FileExistAction existAction = taskSettings.ImageSettings.FileExistAction;
            if (appCfg == null || existAction == FileExistAction.Ask)
            {
                return;
            }

            int savedAutoInc = appCfg.NameParserAutoIncrementNumber;
            metadata.SetImageDimensions(captureBounds.Width, captureBounds.Height);
            string resolvedName = TaskHelpers.GetFileName(taskSettings, "png", metadata);
            int afterAutoInc = appCfg.NameParserAutoIncrementNumber;
            bool incrementedAutoInc = afterAutoInc != savedAutoInc;
            autoIncRollback = new AutoIncRollback(incrementedAutoInc, savedAutoInc, afterAutoInc);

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

        private static bool TryExecuteDirectRingPrepared(
            ShareX.ScreenCaptureLib.Screenshot screenshot,
            Rectangle captureBounds,
            TaskSettings taskSettings,
            TaskMetadata metadata,
            FastPngWriter.DirectRingSession directRing,
            out bool cancelRequest,
            out bool dxgiAcquireFailed,
            out AutoIncRollback autoIncRollback)
        {
            cancelRequest = false;
            dxgiAcquireFailed = false;
            autoIncRollback = default;
            try
            {
                ResolveDirectRingPath(directRing, captureBounds, taskSettings, metadata, ApplicationState.SettingsOrNull, out autoIncRollback);

                bool captured = screenshot.TryCaptureRectangleDirectRing(captureBounds, directRing, beforeBegin: null, out cancelRequest, out dxgiAcquireFailed);
                if (cancelRequest)
                {
                    RollbackAutoIncrement(metadata, autoIncRollback);
                    autoIncRollback = default;
                    return false;
                }
                if (captured && directRing.IsCompleted)
                {
                    metadata.S21LogEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                    metadata.ImageIsKnownOpaque = true;
                    metadata.SetImageDimensions(directRing.Width, directRing.Height);
                    metadata.SetDirectRingPng(directRing);
                    directRing = null;
                    return true;
                }

                // Clear pre-resolved path on fallback (keep PreResolvedFileName so %i is never incremented twice;
                // caller rolls back autoIncRollback if the fallback capture itself returns null).
                metadata.PreResolvedFilePath = null;
                metadata.HasPreResolvedFilePath = false;
                return false;
            }
            catch
            {
                RollbackAutoIncrement(metadata, autoIncRollback);
                autoIncRollback = default;
                throw;
            }
            finally
            {
                directRing?.Dispose();
            }
        }

        private static bool TryExecuteDirectRingOverlapped(
            ShareX.ScreenCaptureLib.Screenshot screenshot,
            IntPtr fg,
            Rectangle captureBounds,
            TaskSettings taskSettings,
            TaskMetadata metadata,
            FastPngWriter.DirectRingSession directRing,
            out bool cancelRequest,
            out bool dxgiAcquireFailed,
            out AutoIncRollback autoIncRollback,
            out bool needsUiWorkingAreaFallback)
        {
            cancelRequest = false;
            dxgiAcquireFailed = false;
            autoIncRollback = default;
            needsUiWorkingAreaFallback = false;

            ColdPrep prep = null;
            bool prepQueued = false;
            bool captured = false;
            bool rolledBack = false;
            try
            {
                prep = new ColdPrep(
                    fg,
                    captureBounds,
                    taskSettings,
                    metadata,
                    directRing,
                    ApplicationState.SettingsOrNull,
                    CultureInfo.CurrentCulture,
                    CultureInfo.CurrentUICulture);
                prepQueued = ThreadPool.UnsafeQueueUserWorkItem(prep, preferLocal: false);
                if (!prepQueued)
                {
                    prep.Join();
                }

                try
                {
                    if (prepQueued || (prep.Error == null && !prep.NeedsUiWorkingAreaFallback))
                    {
                        captured = screenshot.TryCaptureRectangleDirectRing(
                            captureBounds,
                            directRing,
                            prep.JoinForBegin,
                            out cancelRequest,
                            out dxgiAcquireFailed);
                    }
                }
                finally
                {
                    if (prepQueued)
                    {
                        prep.Join();
                    }
                }

                if (prep.Error != null)
                {
                    RollbackAutoIncrement(metadata, prep.AutoIncRollback);
                    rolledBack = true;
                    ExceptionDispatchInfo.Capture(prep.Error).Throw();
                }

                if (cancelRequest)
                {
                    RollbackAutoIncrement(metadata, prep.AutoIncRollback);
                    rolledBack = true;
                    return false;
                }

                if (prep.NeedsUiWorkingAreaFallback)
                {
                    needsUiWorkingAreaFallback = true;
                    return false;
                }

                if (captured && directRing.IsCompleted)
                {
                    metadata.S21LogEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                    metadata.ImageIsKnownOpaque = true;
                    metadata.SetImageDimensions(directRing.Width, directRing.Height);
                    metadata.SetDirectRingPng(directRing);
                    directRing = null;
                    return true;
                }

                autoIncRollback = prep.AutoIncRollback;
                metadata.PreResolvedFilePath = null;
                metadata.HasPreResolvedFilePath = false;
                return false;
            }
            catch
            {
                if (!rolledBack && prep != null)
                {
                    RollbackAutoIncrement(metadata, prep.AutoIncRollback);
                }
                throw;
            }
            finally
            {
                directRing?.Dispose();
            }
        }

        internal sealed class ColdPrep : IThreadPoolWorkItem
        {
            private readonly IntPtr _fg;
            private readonly Rectangle _captureBounds;
            private readonly TaskSettings _taskSettings;
            private readonly TaskMetadata _metadata;
            private readonly FastPngWriter.DirectRingSession _directRing;
            private readonly ApplicationConfig _appCfg;
            private readonly CultureInfo _culture;
            private readonly CultureInfo _uiCulture;
            private readonly object _gate = new();
            private int _state;
            private AutoIncRollback _autoIncRollback;

            public Exception Error { get; private set; }
            public bool NeedsUiWorkingAreaFallback { get; private set; }
            public AutoIncRollback AutoIncRollback => _autoIncRollback;

            public ColdPrep(
                IntPtr fg,
                Rectangle captureBounds,
                TaskSettings taskSettings,
                TaskMetadata metadata,
                FastPngWriter.DirectRingSession directRing,
                ApplicationConfig appCfg,
                CultureInfo culture,
                CultureInfo uiCulture)
            {
                _fg = fg;
                _captureBounds = captureBounds;
                _taskSettings = taskSettings;
                _metadata = metadata;
                _directRing = directRing;
                _appCfg = appCfg;
                _culture = culture;
                _uiCulture = uiCulture;
            }

            void IThreadPoolWorkItem.Execute()
            {
                if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
                {
                    RunCore();
                }
            }

            public void Join()
            {
                if (Volatile.Read(ref _state) == 2)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
                {
                    RunCore();
                    return;
                }

                lock (_gate)
                {
                    while (Volatile.Read(ref _state) != 2)
                    {
                        Monitor.Wait(_gate);
                    }
                }
            }

            public bool JoinForBegin()
            {
                Join();
                return Error == null && !NeedsUiWorkingAreaFallback;
            }

            private void RunCore()
            {
                CultureInfo prevCulture = CultureInfo.CurrentCulture;
                CultureInfo prevUiCulture = CultureInfo.CurrentUICulture;
                bool swapCulture = !ReferenceEquals(prevCulture, _culture) || !ReferenceEquals(prevUiCulture, _uiCulture);
                if (swapCulture)
                {
                    CultureInfo.CurrentCulture = _culture;
                    CultureInfo.CurrentUICulture = _uiCulture;
                }

                try
                {
                    if (_fg != IntPtr.Zero)
                    {
                        if (!CaptureHelpers.TryGetScreenWorkingAreaWin32(out Rectangle wa))
                        {
                            NeedsUiWorkingAreaFallback = true;
                            return;
                        }

                        PopulateMetadata(_metadata, _fg, wa, "explorer");
                    }

                    ResolveDirectRingPath(_directRing, _captureBounds, _taskSettings, _metadata, _appCfg, out _autoIncRollback);
                }
                catch (Exception ex)
                {
                    Error = ex;
                }
                finally
                {
                    if (swapCulture)
                    {
                        CultureInfo.CurrentCulture = prevCulture;
                        CultureInfo.CurrentUICulture = prevUiCulture;
                    }

                    lock (_gate)
                    {
                        Volatile.Write(ref _state, 2);
                        Monitor.PulseAll(_gate);
                    }
                }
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