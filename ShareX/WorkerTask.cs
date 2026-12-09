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

using ShareX.AvaloniaUI.Imaging;
using ShareX.HelpersLib;
using ShareX.Localization;
using ShareX.UploadersLib;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Bitmap = SkiaSharp.SKBitmap;
using Image = SkiaSharp.SKBitmap;
using MessageBox = ShareX.AvaloniaUI.MessageBox;
using MessageBoxButtons = ShareX.AvaloniaUI.MessageBoxButtons;
using MessageBoxIcon = ShareX.AvaloniaUI.MessageBoxIcon;

namespace ShareX
{
    public class WorkerTask : IDisposable
    {
        public delegate void TaskEventHandler(WorkerTask task);
        public delegate void TaskImageEventHandler(WorkerTask task, Bitmap image);
        public delegate void UploaderServiceEventHandler(IUploaderService uploaderService);

        public event TaskEventHandler StatusChanged, UploadStarted, UploadProgressChanged, UploadCompleted, TaskCompleted;
        public event TaskImageEventHandler ImageReady;
        public event UploaderServiceEventHandler UploadersConfigWindowRequested;

        public TaskInfo Info { get; private set; }
        public TaskStatus Status { get; private set; }
        public bool IsBusy => Status == TaskStatus.InQueue || IsWorking;
        public bool IsWorking => Status == TaskStatus.Preparing || Status == TaskStatus.Working || Status == TaskStatus.Stopping;
        public bool StopRequested { get; private set; }
        public bool RequestSettingUpdate { get; private set; }
        public bool EarlyURLCopied { get; private set; }
        public Stream Data { get; private set; }
        public Bitmap Image { get; private set; }
        internal ReadOnlyMemory<byte> SavedPreview { get; private set; }
        public bool KeepImage { get; set; }
        public string Text { get; private set; }

        private ThreadWorker threadWorker;
        private GenericUploader uploader;
        private TaskReferenceHelper taskReferenceHelper;

        // Set when the after-capture editor or beautifier failed to open. The capture is still saved and copied,
        // but it is not uploaded (the user may have meant to edit it first) and the task ends as failed.
        private bool imageEditorOpenFailed;
        private bool directLosslessFileSaved;
        private bool lastClipboardCopied;

        #region Constructors

        private WorkerTask(TaskSettings taskSettings, TaskMetadata metadata = null)
        {
            Status = TaskStatus.InQueue;
            Info = new TaskInfo(taskSettings, metadata);
        }

        public static WorkerTask CreateHistoryTask(RecentTask recentTask)
        {
            WorkerTask task = new WorkerTask(null);
            task.Status = TaskStatus.History;
            task.Info.FilePath = recentTask.FilePath;
            task.Info.FileName = recentTask.FileName;
            task.Info.Result.URL = recentTask.URL;
            task.Info.Result.ThumbnailURL = recentTask.ThumbnailURL;
            task.Info.Result.DeletionURL = recentTask.DeletionURL;
            task.Info.Result.ShortenedURL = recentTask.ShortenedURL;
            task.Info.TaskEndTime = recentTask.Time;

            return task;
        }

        public static WorkerTask CreateDataUploaderTask(EDataType dataType, Stream stream, string fileName, TaskSettings taskSettings)
        {
            WorkerTask task = new WorkerTask(taskSettings);
            task.Info.Job = TaskJob.DataUpload;
            task.Info.DataType = dataType;
            task.Info.FileName = fileName;
            task.Data = stream;
            return task;
        }

        public static WorkerTask CreateFileUploaderTask(string filePath, TaskSettings taskSettings)
        {
            WorkerTask task = new WorkerTask(taskSettings);
            task.Info.FilePath = filePath;
            task.Info.DataType = TaskHelpers.FindDataType(task.Info.FilePath, taskSettings);

            if (task.Info.TaskSettings.UploadSettings.FileUploadUseNamePattern)
            {
                string ext = FileHelpers.GetFileNameExtension(task.Info.FilePath);
                task.Info.FileName = TaskHelpers.GetFileName(task.Info.TaskSettings, ext);
            }

            if (task.Info.TaskSettings.AdvancedSettings.ProcessImagesDuringFileUpload && task.Info.DataType == EDataType.Image)
            {
                task.Info.Job = TaskJob.Job;
                task.Image = SkiaImageHelpers.LoadImage(task.Info.FilePath);
            }
            else
            {
                task.Info.Job = TaskJob.FileUpload;

                if (!task.LoadFileStream())
                {
                    return null;
                }
            }

            return task;
        }

        public static WorkerTask CreateImageUploaderTask(TaskMetadata metadata, TaskSettings taskSettings, string customFileName = null)
        {
            WorkerTask task = new WorkerTask(taskSettings, metadata);
            task.Info.Job = TaskJob.Job;
            task.Info.DataType = EDataType.Image;

            if (!string.IsNullOrEmpty(customFileName))
            {
                task.Info.FileName = FileHelpers.AppendExtension(customFileName, "bmp");
            }
            else if (!string.IsNullOrEmpty(metadata?.PreResolvedFileName))
            {
                task.Info.FileName = metadata.PreResolvedFileName;
            }
            else
            {
                task.Info.FileName = TaskHelpers.GetFileName(taskSettings, "bmp", metadata);
            }

            task.Image = metadata.Image;
            if (metadata != null) metadata.TaskCreatedTimestamp = Stopwatch.GetTimestamp();
            return task;
        }

        public static WorkerTask CreateTextUploaderTask(string text, TaskSettings taskSettings)
        {
            WorkerTask task = new WorkerTask(taskSettings);
            task.Info.Job = TaskJob.TextUpload;
            task.Info.DataType = EDataType.Text;
            task.Info.FileName = TaskHelpers.GetFileName(taskSettings, taskSettings.AdvancedSettings.TextFileExtension);
            task.Text = text;
            return task;
        }

        public static WorkerTask CreateURLShortenerTask(string url, TaskSettings taskSettings)
        {
            WorkerTask task = new WorkerTask(taskSettings);
            task.Info.Job = TaskJob.ShortenURL;
            task.Info.DataType = EDataType.URL;
            task.Info.FileName = string.Format(Strings.UploadTask_CreateURLShortenerTask_Shorten_URL___0__, taskSettings.URLShortenerDestination.GetLocalizedDescription());
            task.Info.Result.URL = url;
            return task;
        }

        public static WorkerTask CreateShareURLTask(string url, TaskSettings taskSettings)
        {
            WorkerTask task = new WorkerTask(taskSettings);
            task.Info.Job = TaskJob.ShareURL;
            task.Info.DataType = EDataType.URL;
            task.Info.FileName = string.Format(Strings.UploadTask_CreateShareURLTask_Share_URL___0__, taskSettings.URLSharingServiceDestination.GetLocalizedDescription());
            task.Info.Result.URL = url;
            return task;
        }

        public static WorkerTask CreateFileJobTask(string filePath, TaskMetadata metadata, TaskSettings taskSettings, string customFileName = null)
        {
            WorkerTask task = new WorkerTask(taskSettings);
            task.Info.FilePath = filePath;
            task.Info.DataType = TaskHelpers.FindDataType(task.Info.FilePath, taskSettings);

            if (!string.IsNullOrEmpty(customFileName))
            {
                string ext = FileHelpers.GetFileNameExtension(task.Info.FilePath);
                task.Info.FileName = FileHelpers.AppendExtension(customFileName, ext);
            }
            else if (task.Info.TaskSettings.UploadSettings.FileUploadUseNamePattern)
            {
                string ext = FileHelpers.GetFileNameExtension(task.Info.FilePath);
                task.Info.FileName = TaskHelpers.GetFileName(task.Info.TaskSettings, ext);
            }

            task.Info.Metadata = metadata;
            task.Info.Job = TaskJob.Job;

            if (task.Info.IsUploadJob && !task.LoadFileStream())
            {
                return null;
            }

            return task;
        }

        public static WorkerTask CreateDownloadTask(string url, bool upload, TaskSettings taskSettings)
        {
            WorkerTask task = new WorkerTask(taskSettings);
            task.Info.Job = upload ? TaskJob.DownloadUpload : TaskJob.Download;

            string fileName = URLHelpers.URLDecode(url, 10);
            fileName = URLHelpers.GetFileName(fileName);
            fileName = FileHelpers.SanitizeFileName(fileName);

            if (task.Info.TaskSettings.UploadSettings.FileUploadUseNamePattern)
            {
                string ext = FileHelpers.GetFileNameExtension(fileName);
                fileName = TaskHelpers.GetFileName(task.Info.TaskSettings, ext);
            }

            if (string.IsNullOrEmpty(fileName))
            {
                return null;
            }

            task.Info.FileName = fileName;
            task.Info.DataType = TaskHelpers.FindDataType(task.Info.FileName, taskSettings);
            task.Info.Result.URL = url;
            return task;
        }

        #endregion Constructors

        public void Start()
        {
            if (Status == TaskStatus.InQueue && !StopRequested)
            {
                if (Info?.Metadata != null) Info.Metadata.StartEntryTimestamp = Stopwatch.GetTimestamp();
                Info.TaskStartTime = DateTime.Now;
                Status = TaskStatus.Preparing;
                Info.SetDeferredStatus(Info.Job == TaskJob.Job || Info.Job == TaskJob.TextUpload);

                threadWorker = new ThreadWorker();
                threadWorker.DoWork += ThreadDoWork;
                threadWorker.Completed += ThreadCompleted;

                if (OperatingSystem.IsWindows() &&
                    Info.TaskSettings != null &&
                    ((Info.Job == TaskJob.Job &&
                      ((Info.TaskSettings.AfterCaptureJob & (AfterCaptureTasks.CopyImageToClipboard | AfterCaptureTasks.CopyFileToClipboard)) != 0 ||
                       Info.Metadata?.ForceTiffAndCopyFile == true)) ||
                     (Info.Job == TaskJob.FileUpload &&
                      Info.TaskSettings.AdvancedSettings?.UseAfterCaptureTasksDuringFileUpload == true &&
                      (Info.TaskSettings.AfterCaptureJob & AfterCaptureTasks.CopyFileToClipboard) != 0)))
                {
                    WindowsClipboardOwner.TryEnsureOnCurrentUiThread();
                }

                if (CanRunOnThreadPool())
                {
                    threadWorker.StartOnThreadPool();
                }
                else
                {
                    threadWorker.Start(ApartmentState.STA);
                }

                if (Info?.Metadata != null) Info.Metadata.WorkerQueuedTimestamp = Stopwatch.GetTimestamp();

                // Notify listeners after launching the worker so UI status updates do not delay capture startup.
                OnStatusChanged();
            }
        }

        private bool CanRunOnThreadPool()
        {
            if (Info.Job != TaskJob.Job || Info.DataType != EDataType.Image || Info.TaskSettings == null)
            {
                return false;
            }

            // Pure image encode + disk write + off-UI clipboard prep + upload never requires an STA COM apartment.
            const AfterCaptureTasks staRequired =
                AfterCaptureTasks.AddImageEffects |
                AfterCaptureTasks.AnnotateImage |
                AfterCaptureTasks.OpenInPhotoEditor |
                AfterCaptureTasks.PinToScreen |
                AfterCaptureTasks.SendImageToPrinter |
                AfterCaptureTasks.SaveImageToFileWithDialog |
                AfterCaptureTasks.DoOCR |
                AfterCaptureTasks.ShowBeforeUploadWindow |
                AfterCaptureTasks.PerformActions |
                AfterCaptureTasks.ShowInExplorer;

            return (Info.TaskSettings.AfterCaptureJob & staRequired) == 0 &&
                   (!Info.IsUploadJob || Info.TaskSettings.AfterUploadJob == AfterUploadTasks.None);
        }

        public void Stop()
        {
            StopRequested = true;

            switch (Status)
            {
                case TaskStatus.InQueue:
                    Info?.Metadata?.NotifyFileSaved(null, false);
                    OnTaskCompleted();
                    break;
                case TaskStatus.Preparing:
                case TaskStatus.Working:
                    if (uploader != null) uploader.StopUpload();
                    Status = TaskStatus.Stopping;
                    Info.Status = Strings.UploadTask_Stop_Stopping;
                    OnStatusChanged();
                    break;
            }
        }

        public void ShowErrorWindow()
        {
            if (Info != null && Info.Result != null && Info.Result.IsError)
            {
                string errors = Info.Result.ErrorsToString();

                if (!string.IsNullOrEmpty(errors))
                {
                    ErrorWindowIntegration.Show(Strings.UploadInfoManager_ShowErrors_Upload_errors, errors,
                        AppPaths.LogsFilePath, Links.GitHubIssues, false);
                }
            }
        }

        // Sync-thread invariant: CommitPreparedImageCore(..., deferPrewarm: true) writes [ThreadStatic] deferredPrewarmDibBytes
        // and relies on FlushDeferredPrewarmDib() running on this same thread; switch to out int if ThreadDoWork ever becomes async across threads.
        private void ThreadDoWork()
        {
            bool previewHandedOff = false;

            try
            {
                if (Info?.Metadata != null) Info.Metadata.WorkerEntryTimestamp = Stopwatch.GetTimestamp();
                StopRequested = !DoThreadJob();

                // For pure local jobs (not uploading, not deleting the file), disk write, file close,
                // clipboard commit, and DoFileJobs/DoOCR have all finished synchronously inside DoThreadJob().
                // Signal completion before preview UI dispatch, background DIB prewarm, and 51 MB bitmap teardown;
                // NotifyFileSaved is idempotent.
                if (!StopRequested && !imageEditorOpenFailed && !Info.IsUploadJob &&
                    !string.IsNullOrEmpty(Info.FilePath) &&
                    (Info.TaskSettings.AfterCaptureJob & AfterCaptureTasks.DeleteFile) == 0)
                {
                    if (Info?.Metadata != null) Info.Metadata.BeforeNotifyTimestamp = Stopwatch.GetTimestamp();
                    Info?.Metadata?.NotifyFileSaved(Info.FilePath, lastClipboardCopied);
                }

                if (OperatingSystem.IsWindows())
                {
                    WindowsClipboard.FlushDeferredPrewarmDib();
                }

                previewHandedOff = OnImageReady();

                if (!StopRequested)
                {
                    if (Info.IsUploadJob && imageEditorOpenFailed)
                    {
                        DebugHelper.WriteLine("Upload skipped: the image editor failed to open.");
                        Info.Result.IsURLExpected = false;
                    }
                    else if (Info.IsUploadJob && TaskHelpers.IsUploadAllowed())
                    {
                        DoUploadJob();
                    }
                    else
                    {
                        Info.Result.IsURLExpected = false;
                    }
                }
            }
            finally
            {
                if (!previewHandedOff)
                {
                    SavedPreview = default;
                }

                KeepImage = Image != null && Info.TaskSettings.GeneralSettings.ShowToastNotificationAfterTaskCompleted;

                Dispose();

                if (EarlyURLCopied && (StopRequested || Info.Result == null || string.IsNullOrEmpty(Info.Result.URL)) && ClipboardHelpers.ContainsText())
                {
                    ClipboardHelpers.Clear();
                }

                if ((Info.Job == TaskJob.Job || (Info.Job == TaskJob.FileUpload && Info.TaskSettings.AdvancedSettings.UseAfterCaptureTasksDuringFileUpload))
                    && Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.DeleteFile) && !imageEditorOpenFailed
                    && Info.Metadata?.ForceTiffAndCopyFile != true
                    && !string.IsNullOrEmpty(Info.FilePath) && File.Exists(Info.FilePath))
                {
                    File.Delete(Info.FilePath);
                }

                string notifyFilePath = (!StopRequested && !imageEditorOpenFailed &&
                    !string.IsNullOrEmpty(Info.FilePath) &&
                    !Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.DeleteFile))
                    ? Info.FilePath
                    : null;
                Info?.Metadata?.NotifyFileSaved(notifyFilePath, lastClipboardCopied);
                if (OperatingSystem.IsWindows())
                {
                    WindowsClipboard.FlushDeferredPrewarmDib();
                }
                ShareX.ScreenCaptureLib.Presentation.RegionCapture.RegionCaptureIntegration.NotifyPostCaptureSettled();
            }

            if (!StopRequested && Info.Result != null && Info.Result.IsURLExpected && !Info.Result.IsError)
            {
                if (string.IsNullOrEmpty(Info.Result.URL))
                {
                    AddErrorMessage(Strings.UploadTask_ThreadDoWork_URL_is_empty_);
                }
                else
                {
                    DoAfterUploadJobs();
                }
            }
        }

        private void EnsureTaskReferenceHelper()
        {
            if (taskReferenceHelper != null) return;
            taskReferenceHelper = new TaskReferenceHelper()
            {
                DataType = Info.DataType,
                OverrideFTP = Info.TaskSettings.OverrideFTP,
                FTPIndex = Info.TaskSettings.FTPIndex,
                OverrideCustomUploader = Info.TaskSettings.OverrideCustomUploader,
                CustomUploaderIndex = Info.TaskSettings.CustomUploaderIndex,
                TextFormat = Info.TaskSettings.AdvancedSettings.TextFormat
            };
        }

        private void DoUploadJob()
        {
            if (ApplicationState.Settings.ShowLargeFileSizeWarning > 0)
            {
                long dataSize = ApplicationState.Settings.BinaryUnits ? ApplicationState.Settings.ShowLargeFileSizeWarning * 1024 * 1024 : ApplicationState.Settings.ShowLargeFileSizeWarning * 1000 * 1000;
                if (Data != null && Data.Length > dataSize)
                {
                    LargeFileUploadWarningResult result = LargeFileUploadWarningWindowIntegration.Show();
                    if (result.DontShowAgain) ApplicationState.Settings.ShowLargeFileSizeWarning = 0;
                    if (!result.ShouldContinue) Stop();
                }
            }

            if (!StopRequested)
            {
                SettingManager.WaitUploadersConfig();

                Status = TaskStatus.Working;
                Info.Status = Strings.UploadTask_DoUploadJob_Uploading;

                TaskbarManager.SetProgressState(TaskbarProgressBarStatus.Normal);

                bool cancelUpload = false;

                if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.ShowBeforeUploadWindow))
                {
                    cancelUpload = !BeforeUploadWindowIntegration.Show(Info);
                }

                if (!cancelUpload)
                {
                    OnUploadStarted();

                    bool isError = DoUpload(Data, Info.FileName);

                    if (isError && ApplicationState.Settings.MaxUploadFailRetry > 0)
                    {
                        for (int retry = 1; !StopRequested && isError && retry <= ApplicationState.Settings.MaxUploadFailRetry; retry++)
                        {
                            DebugHelper.WriteLine("Upload failed. Retrying upload.");
                            isError = DoUpload(Data, Info.FileName, retry);
                        }
                    }

                    if (!isError)
                    {
                        OnUploadCompleted();
                    }
                }
                else
                {
                    Info.Result.IsURLExpected = false;
                }
            }
        }

        private bool DoUpload(Stream data, string fileName, int retry = 0)
        {
            bool isError = false;

            if (retry > 0)
            {
                Thread.Sleep(1000);
            }

            try
            {
                EnsureTaskReferenceHelper();
                if (!CheckUploadFilters(data, fileName))
                {
                    switch (Info.UploadDestination)
                    {
                        case EDataType.Image:
                            Info.Result = UploadImage(data, fileName);
                            break;
                        case EDataType.Text:
                            Info.Result = UploadText(data, fileName);
                            break;
                        case EDataType.File:
                            Info.Result = UploadFile(data, fileName);
                            break;
                    }
                }

                StopRequested |= taskReferenceHelper.StopRequested;
            }
            catch (Exception e)
            {
                if (!StopRequested)
                {
                    DebugHelper.WriteException(e);
                    isError = true;
                    AddErrorMessage(e.ToString());
                }
            }
            finally
            {
                if (Info.Result == null)
                {
                    Info.Result = new UploadResult();
                }

                if (uploader != null)
                {
                    AddErrorMessage(uploader.Errors);
                }

                isError |= Info.Result.IsError;
            }

            return isError;
        }

        private void AddErrorMessage(UploaderErrorManager errors)
        {
            if (Info.Result == null)
            {
                Info.Result = new UploadResult();
            }

            Info.Result.Errors.Add(errors);
        }

        private void AddErrorMessage(string error)
        {
            if (Info.Result == null)
            {
                Info.Result = new UploadResult();
            }

            Info.Result.Errors.Add(error);
        }

        private void OnImageEditorOpenFailed(Exception e)
        {
            imageEditorOpenFailed = true;
            TaskHelpers.ReportImageEditorOpenError(e);
            AddErrorMessage(Strings.TaskHelpers_ImageEditorOpenFailed + " " + e.Message);
        }

        private bool DoThreadJob()
        {
            if (Info.IsUploadJob && Info.TaskSettings.AdvancedSettings.AutoClearClipboard)
            {
                ClipboardHelpers.Clear();
            }

            if (Info.Job == TaskJob.Download || Info.Job == TaskJob.DownloadUpload)
            {
                bool downloadResult = DownloadFromURL(Info.Job == TaskJob.DownloadUpload);

                if (!downloadResult)
                {
                    return false;
                }
                else if (Info.Job == TaskJob.Download)
                {
                    return true;
                }
            }

            if (Info.Job == TaskJob.Job)
            {
                if (!DoAfterCaptureJobs())
                {
                    return false;
                }

                StartHistoryOCR();

                if (!DoFileJobs())
                {
                    return false;
                }
            }
            else if (Info.Job == TaskJob.TextUpload && !string.IsNullOrEmpty(Text))
            {
                DoTextJobs();
            }
            else if (Info.Job == TaskJob.FileUpload && Info.TaskSettings.AdvancedSettings.UseAfterCaptureTasksDuringFileUpload)
            {
                if (!DoFileJobs())
                {
                    return false;
                }
            }

            if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.DoOCR))
            {
                DoOCR();
            }

            if (Info.IsUploadJob && Data != null && Data.CanSeek)
            {
                Data.Position = 0;
            }

            return true;
        }

        private bool DoAfterCaptureJobs()
        {
            using FastPngWriter.DirectRingSession directRing = Info.Metadata?.TakeDirectRingPng();
            if (directRing != null && directRing.IsCompleted && Image == null)
            {
                return CompleteDirectRingAfterCaptureJobs(directRing);
            }

            if (Image == null)
            {
                return true;
            }

            const AfterCaptureTasks editBeforeSaveMask =
                AfterCaptureTasks.BeautifyImage |
                AfterCaptureTasks.AddImageEffects |
                AfterCaptureTasks.AnnotateImage |
                AfterCaptureTasks.OpenInPhotoEditor;
            if ((Info.TaskSettings.AfterCaptureJob & editBeforeSaveMask) != 0)
            {
                Info.Metadata?.DisposeProgressivePng();
            }

            if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.BeautifyImage))
            {
                if (Info.Metadata != null) Info.Metadata.ImageIsKnownOpaque = false;
                try
                {
                    Image = TaskHelpers.BeautifyImage(Image, Info.TaskSettings);

                    if (Image == null)
                    {
                        return false;
                    }
                }
                catch (Exception e)
                {
                    OnImageEditorOpenFailed(e);
                }
            }

            if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.AddImageEffects))
            {
                if (Info.Metadata != null) Info.Metadata.ImageIsKnownOpaque = false;
                Image = TaskHelpers.ApplyImageEffects(Image, Info.TaskSettings.ImageSettingsReference);

                if (Image == null)
                {
                    DebugHelper.WriteLine("Error: Applying image effects resulted empty image.");
                    return false;
                }
            }

            if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.AnnotateImage))
            {
                if (Info.Metadata != null) Info.Metadata.ImageIsKnownOpaque = false;
                try
                {
                    Bitmap annotatedImage = TaskHelpers.AnnotateImage(Image, null, Info.TaskSettings, true);

                    if (annotatedImage == null)
                    {
                        Image.Dispose();
                        Image = null;
                        return false;
                    }

                    if (!ReferenceEquals(annotatedImage, Image))
                    {
                        Image.Dispose();
                    }

                    Image = annotatedImage;
                }
                catch (Exception e)
                {
                    OnImageEditorOpenFailed(e);
                }
            }

            if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.OpenInPhotoEditor))
            {
                if (Info.Metadata != null) Info.Metadata.ImageIsKnownOpaque = false;
                Bitmap editedImage = TaskHelpers.OpenPhotoEditorTask(Image, Info.TaskSettings);

                if (editedImage != null)
                {
                    Image.Dispose();
                    Image = editedImage;
                }
            }

            AfterCaptureTasks afterJob = Info.TaskSettings.AfterCaptureJob;
            bool forceTiff = Info.Metadata?.ForceTiffAndCopyFile == true;
            bool wantsClipboard = !forceTiff && (afterJob & AfterCaptureTasks.CopyImageToClipboard) != 0;
            bool wantsSaveToFile = (afterJob & (AfterCaptureTasks.SaveImageToFile | AfterCaptureTasks.AnalyzeImage)) != 0 ||
                (forceTiff && (afterJob & AfterCaptureTasks.SaveImageToFileWithDialog) == 0);
            const AfterCaptureTasks imagePrepMask =
                AfterCaptureTasks.SaveImageToFile |
                AfterCaptureTasks.SaveImageToFileWithDialog |
                AfterCaptureTasks.DoOCR |
                AfterCaptureTasks.UploadImageToHost |
                AfterCaptureTasks.AnalyzeImage;
            bool wantsImagePrep = forceTiff || (afterJob & imagePrepMask) != 0;
            const AfterCaptureTasks noOverlapClipboardMask =
                AfterCaptureTasks.PinToScreen |
                AfterCaptureTasks.SendImageToPrinter |
                AfterCaptureTasks.SaveImageToFileWithDialog;
            bool overlapClipboardWithSave = OperatingSystem.IsWindows() && wantsClipboard && wantsImagePrep &&
                (afterJob & noOverlapClipboardMask) == 0;

            ArraySegment<byte> clipboardPng = default;
            WindowsClipboard.Intent? overlappedClipboardIntent = null;
            if (overlapClipboardWithSave)
            {
                try
                {
                    overlappedClipboardIntent = ClipboardHelpers.RegisterFastIntent();
                }
                catch
                {
                    overlapClipboardWithSave = false;
                }
            }

            if (wantsClipboard && !overlapClipboardWithSave)
            {
                if (ClipboardHelpers.CopyImage(Image, Info.FileName, out clipboardPng))
                {
                    lastClipboardCopied = true;
                    DebugHelper.WriteLine("Image copied to clipboard.");
                }
            }

            if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.PinToScreen))
            {
                Image imageCopy = Image?.Copy();
                TaskHelpers.PinToScreen(imageCopy, Info.TaskSettings);
            }

            if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.SendImageToPrinter))
            {
                TaskHelpers.PrintImage(Image);
            }

            Info.Metadata.Image = Image;

            if (wantsImagePrep)
            {
                // Zero-LOH direct file + overlapped CF_DIB fast path for local opaque PNG saves.
                EImageFormat rawFormat = Info.TaskSettings.ImageSettings.ImageFormat;
                EImageFormat targetFormat = (uint)rawFormat <= (uint)EImageFormat.BMP
                    ? rawFormat
                    : EImageFormat.PNG;
                bool knownOpaqueImage = Info.Metadata?.ImageIsKnownOpaque == true ||
                    Image.AlphaType == SkiaSharp.SKAlphaType.Opaque;
                const AfterCaptureTasks directPngDisallowedMask =
                    AfterCaptureTasks.SaveImageToFileWithDialog |
                    AfterCaptureTasks.DoOCR |
                    AfterCaptureTasks.PerformActions;
                bool canTryDirectLocalPng =
                    wantsSaveToFile && !forceTiff && !Info.IsUploadJob &&
                    targetFormat == EImageFormat.PNG &&
                    !Info.TaskSettings.ImageSettings.ImageAutoUseJPEG &&
                    ApplicationState.SettingsOrNull?.PNGStripColorSpaceInformation != true &&
                    (afterJob & directPngDisallowedMask) == 0 &&
                    (knownOpaqueImage ||
                     Info.TaskSettings.ImageSettings.ImagePNGBitDepth == PNGBitDepth.Bit24);

                SkiaSharp.SKPngEncoderOptions directPngOptions = default;
                if (canTryDirectLocalPng)
                {
                    directPngOptions = TaskHelpers.GetPNGEncoderOptions(Info.TaskSettings.ImageSettings);
                    canTryDirectLocalPng = SkiaImageHelpers.CanSaveOpaquePngDirect(
                        Image,
                        Info.TaskSettings.ImageSettings.ImagePNGBitDepth,
                        directPngOptions,
                        knownOpaqueImage);
                    if (canTryDirectLocalPng)
                    {
                        // CanSaveOpaquePngDirect verified zero translucent pixels; avoid redundant re-scans downstream.
                        knownOpaqueImage = true;
                    }
                }

                if (!canTryDirectLocalPng)
                {
                    Info.Metadata?.DisposeProgressivePng();
                }

                if (canTryDirectLocalPng)
                {
                    string prevFileName = Info.FileName;
                    Info.FileName = Path.ChangeExtension(Info.FileName, "png");
                    string screenshotsFolder = TaskHelpers.GetScreenshotsFolder(Info.TaskSettings, Info.Metadata);
                    string directFilePath = TaskHelpers.HandleExistsFile(screenshotsFolder, Info.FileName, Info.TaskSettings);

                    if (string.IsNullOrEmpty(directFilePath))
                    {
                        Info.Metadata?.DisposeProgressivePng();
                        // FileExistAction.Cancel: keep .png filename (matching ImageData fallback path), commit clipboard if requested, and still create thumbnail if configured.
                        if (overlapClipboardWithSave && overlappedClipboardIntent.HasValue)
                        {
                            try
                            {
                                using ClipboardHelpers.PreparedClipboardImage preparedCancel =
                                    ClipboardHelpers.PrepareImageHandlesWithSharedPng(Image, default, Info.FileName,
                                        knownOpaqueImage);
                                if (ClipboardHelpers.CommitPreparedImage(overlappedClipboardIntent.Value, preparedCancel))
                                {
                                    lastClipboardCopied = true;
                                    DebugHelper.WriteLine("Image copied to clipboard.");
                                }
                            }
                            catch (Exception clipEx)
                            {
                                DebugHelper.WriteException(clipEx, "Overlapped clipboard copy failed.");
                            }
                        }

                        if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.SaveThumbnailImageToFile))
                        {
                            Info.ThumbnailFilePath = TaskHelpers.CreateThumbnail(Image, screenshotsFolder, Info.FileName, Info.TaskSettings);
                            if (!string.IsNullOrEmpty(Info.ThumbnailFilePath))
                            {
                                DebugHelper.WriteLine("Thumbnail saved to file: " + Info.ThumbnailFilePath);
                            }
                        }
                        return true;
                    }

                    bool wantOverlappedClip = overlapClipboardWithSave && overlappedClipboardIntent.HasValue;
                    bool canFuseDib = wantOverlappedClip &&
                        (!HelpersOptions.UseAlternativeClipboardCopyImage || HelpersOptions.DefaultCopyImageFillBackground);
                    Task<(ClipboardHelpers.PreparedClipboardImage Image, int DibBytes)> dibOnlyTask = null;
                    if (wantOverlappedClip && !canFuseDib)
                    {
                        Bitmap clipImg = Image;
                        string clipName = Info.FileName;
                        bool knownOpaque = knownOpaqueImage;
                        dibOnlyTask = System.Threading.Tasks.Task.Run(() =>
                            ClipboardHelpers.PrepareDibAndHtmlHandlesOnly(clipImg, clipName, knownOpaque));
                    }

                    IntPtr pngHGlobal = IntPtr.Zero;
                    IntPtr dibHGlobal = IntPtr.Zero;
                    int pngByteCount = 0;
                    int fusedDibByteCount = 0;
                    bool directSaved = false;
                    bool directHandled = false;
                    using FastPngWriter.ProgressiveSession progressiveSession = Info.Metadata?.TakeProgressivePng();
                    try
                    {
                        directSaved = SkiaImageHelpers.TrySaveOpaquePngDirectProgressive(
                            Image,
                            directFilePath,
                            Info.TaskSettings.ImageSettings.ImagePNGBitDepth,
                            directPngOptions,
                            allocClipboardHGlobal: wantOverlappedClip,
                            allocDibHGlobal: canFuseDib,
                            out pngHGlobal,
                            out pngByteCount,
                            out dibHGlobal,
                            out fusedDibByteCount,
                            knownOpaque: knownOpaqueImage,
                            progressiveSession: progressiveSession);

                        if (directSaved)
                        {
                            Info.FilePath = directFilePath;
                            directLosslessFileSaved = true;
                            directHandled = true;
                            if (Info.Metadata != null)
                            {
                                var prof = FastPngWriter.LastDirectWriteProfile;
                                Info.Metadata.PngEncodeAndDibMs = prof.EncodeAndStreamMs;
                                Info.Metadata.DiskFlushCloseMs = prof.DiskFlushCloseMs;
                                Info.Metadata.ClipboardBufferMs = prof.ClipboardBufferMs;
                            }
                            DebugHelper.WriteLine("Image saved to file: " + Info.FilePath);
                        }
                    }
                    catch (Exception ex)
                    {
                        if (pngHGlobal != IntPtr.Zero)
                        {
                            WindowsClipboard.FreeHGlobal(pngHGlobal);
                            pngHGlobal = IntPtr.Zero;
                        }
                        if (dibHGlobal != IntPtr.Zero)
                        {
                            WindowsClipboard.FreeHGlobal(dibHGlobal);
                            dibHGlobal = IntPtr.Zero;
                        }
                        if (dibOnlyTask != null)
                        {
                            try { dibOnlyTask.GetAwaiter().GetResult().Image.Dispose(); } catch { }
                            dibOnlyTask = null;
                        }

                        DebugHelper.WriteException(ex);
                        string message = $"{ShareX.Localization.Strings.ImageData_Write_Error_Message}\r\n\"{directFilePath}\"";
                        if (FileHelpers.IsAccessBlocked(ex))
                        {
                            message += "\r\n\r\n" + ShareX.Localization.Strings.YourAntiVirusSoftwareOrTheControlledFolderAccessFeatureInWindowsCouldBeBlockingShareX;
                        }
                        ShareX.AvaloniaUI.MessageBox.Show(message, "ShareX - " + ShareX.Localization.Strings.Error,
                            ShareX.AvaloniaUI.MessageBoxButtons.OK, ShareX.AvaloniaUI.MessageBoxIcon.Error);

                        if (wantOverlappedClip && Image != null)
                        {
                            try
                            {
                                using ClipboardHelpers.PreparedClipboardImage fallbackClip =
                                    ClipboardHelpers.PrepareImageHandlesWithSharedPng(Image, default, Info.FileName,
                                        knownOpaqueImage);
                                if (ClipboardHelpers.CommitPreparedImage(overlappedClipboardIntent.Value, fallbackClip))
                                {
                                    lastClipboardCopied = true;
                                    DebugHelper.WriteLine("Image copied to clipboard.");
                                }
                            }
                            catch (Exception clipEx)
                            {
                                DebugHelper.WriteException(clipEx, "Overlapped clipboard copy failed.");
                            }
                        }
                        directHandled = true; // handled cleanly just like ImageData.Write returning false
                    }

                    // Separate clipboard commit try/catch so a clipboard failure after a successful disk write
                    // never pops up a misleading "Unable to write image to file" dialog or silently drops clipboard fallback.
                    try
                    {
                        if (directSaved && wantOverlappedClip)
                        {
                            long tsClipCommit0 = System.Diagnostics.Stopwatch.GetTimestamp();
                            try
                            {
                                if (canFuseDib && dibHGlobal != IntPtr.Zero && pngHGlobal != IntPtr.Zero)
                                {
                                    IntPtr takeDib = dibHGlobal;
                                    IntPtr takePng = pngHGlobal;
                                    dibHGlobal = IntPtr.Zero;
                                    pngHGlobal = IntPtr.Zero;
                                    using ClipboardHelpers.PreparedClipboardImage prepared =
                                        ClipboardHelpers.CreateFromDirectDibAndPngHGlobals(
                                            Image.Width, Image.Height, Info.FileName,
                                            takeDib, fusedDibByteCount, takePng, pngByteCount);
                                    if (ClipboardHelpers.CommitPreparedImage(overlappedClipboardIntent.Value, prepared))
                                    {
                                        lastClipboardCopied = true;
                                        DebugHelper.WriteLine("Image copied to clipboard.");
                                    }
                                }
                                else if (dibOnlyTask != null)
                                {
                                    var (prepared, dibBytes) = dibOnlyTask.GetAwaiter().GetResult();
                                    dibOnlyTask = null;
                                    using (prepared)
                                    {
                                        if (pngHGlobal != IntPtr.Zero)
                                        {
                                            ClipboardHelpers.AttachDirectPngHGlobal(prepared, pngHGlobal, pngByteCount, dibBytes);
                                            pngHGlobal = IntPtr.Zero;
                                            if (ClipboardHelpers.CommitPreparedImage(overlappedClipboardIntent.Value, prepared))
                                            {
                                                lastClipboardCopied = true;
                                                DebugHelper.WriteLine("Image copied to clipboard.");
                                            }
                                        }
                                        else
                                        {
                                            using ClipboardHelpers.PreparedClipboardImage fallbackClip =
                                                ClipboardHelpers.PrepareImageHandlesWithSharedPng(Image, default, Info.FileName, knownOpaqueImage);
                                            if (ClipboardHelpers.CommitPreparedImage(overlappedClipboardIntent.Value, fallbackClip))
                                            {
                                                lastClipboardCopied = true;
                                                DebugHelper.WriteLine("Image copied to clipboard.");
                                            }
                                        }
                                    }
                                }
                                else if (pngHGlobal != IntPtr.Zero)
                                {
                                    // Fused DIB allocation/lock returned IntPtr.Zero while PNG HGLOBAL succeeded: build DIB and attach pngHGlobal.
                                    var (preparedFallback, dibBytesFallback) =
                                        ClipboardHelpers.PrepareDibAndHtmlHandlesOnly(Image, Info.FileName, knownOpaqueImage);
                                    using (preparedFallback)
                                    {
                                        ClipboardHelpers.AttachDirectPngHGlobal(preparedFallback, pngHGlobal, pngByteCount, dibBytesFallback);
                                        pngHGlobal = IntPtr.Zero;
                                        if (ClipboardHelpers.CommitPreparedImage(overlappedClipboardIntent.Value, preparedFallback))
                                        {
                                            lastClipboardCopied = true;
                                            DebugHelper.WriteLine("Image copied to clipboard.");
                                        }
                                    }
                                }
                                else
                                {
                                    using ClipboardHelpers.PreparedClipboardImage fallbackClip =
                                        ClipboardHelpers.PrepareImageHandlesWithSharedPng(Image, default, Info.FileName, knownOpaqueImage);
                                    if (ClipboardHelpers.CommitPreparedImage(overlappedClipboardIntent.Value, fallbackClip))
                                    {
                                        lastClipboardCopied = true;
                                        DebugHelper.WriteLine("Image copied to clipboard.");
                                    }
                                }
                            }
                            catch (Exception clipEx)
                            {
                                DebugHelper.WriteException(clipEx, "Overlapped clipboard copy failed.");
                            }
                            finally
                            {
                                if (Info.Metadata != null)
                                {
                                    Info.Metadata.ClipboardCommitMs = System.Diagnostics.Stopwatch
                                        .GetElapsedTime(tsClipCommit0, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds;
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (pngHGlobal != IntPtr.Zero) WindowsClipboard.FreeHGlobal(pngHGlobal);
                        if (dibHGlobal != IntPtr.Zero) WindowsClipboard.FreeHGlobal(dibHGlobal);
                        if (dibOnlyTask != null)
                        {
                            try { dibOnlyTask.GetAwaiter().GetResult().Image.Dispose(); } catch { }
                        }
                    }

                    if (directHandled)
                    {
                        if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.SaveThumbnailImageToFile))
                        {
                            string thumbName = !string.IsNullOrEmpty(Info.FilePath) ? Path.GetFileName(Info.FilePath) : Info.FileName;
                            string thumbFolder = !string.IsNullOrEmpty(Info.FilePath) ? Path.GetDirectoryName(Info.FilePath) : screenshotsFolder;
                            Info.ThumbnailFilePath = TaskHelpers.CreateThumbnail(Image, thumbFolder, thumbName, Info.TaskSettings);
                            if (!string.IsNullOrEmpty(Info.ThumbnailFilePath))
                            {
                                DebugHelper.WriteLine("Thumbnail saved to file: " + Info.ThumbnailFilePath);
                            }
                        }
                        return true;
                    }

                    Info.FileName = prevFileName;
                }

                ImageData imageData = null;
                try
                {
                    imageData = forceTiff
                        ? TaskHelpers.PrepareTiffImage(Image)
                        : TaskHelpers.PrepareImage(Image, Info.TaskSettings, clipboardPng);
                }
                catch (Exception ex)
                {
                    if (forceTiff)
                    {
                        DebugHelper.WriteException(ex, "TIFF encoding failed.");
                        AddErrorMessage(ex.Message);
                        ex.ShowError();
                        return false;
                    }

                    if (overlapClipboardWithSave && Image != null)
                    {
                        if (ClipboardHelpers.CopyImage(Image, Info.FileName))
                            DebugHelper.WriteLine("Image copied to clipboard.");
                    }
                    throw;
                }

                bool capturePreview = ImageReady != null && !Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.PerformActions);
                Data = imageData.ImageStream;
                Info.FileName = Path.ChangeExtension(Info.FileName, imageData.GetFileExtension());

                Task<ClipboardHelpers.PreparedClipboardImage> clipPrepTask = null;
                if (overlapClipboardWithSave && overlappedClipboardIntent.HasValue)
                {
                    ReadOnlyMemory<byte> sharedPng = default;
                    if (string.IsNullOrEmpty(imageData.FileExtensionOverride) &&
                        imageData.ImageFormat == EImageFormat.PNG &&
                        imageData.ImageStream is MemoryStream pngMs &&
                        pngMs.Length > 0 &&
                        pngMs.TryGetBuffer(out ArraySegment<byte> pngSeg))
                    {
                        sharedPng = pngSeg;
                    }

                    bool knownOpaque = Image.AlphaType == SkiaSharp.SKAlphaType.Opaque;
                    Bitmap clipImage = Image;
                    string clipFileName = Info.FileName;
                    clipPrepTask = System.Threading.Tasks.Task.Run(() =>
                        ClipboardHelpers.PrepareImageHandlesWithSharedPng(clipImage, sharedPng, clipFileName, knownOpaque));
                }

                try
                {
                    if (wantsSaveToFile)
                    {
                        string screenshotsFolder = TaskHelpers.GetScreenshotsFolder(Info.TaskSettings, Info.Metadata);
                        string filePath = TaskHelpers.HandleExistsFile(screenshotsFolder, Info.FileName, Info.TaskSettings);

                        if (!string.IsNullOrEmpty(filePath) && imageData.Write(filePath, capturePreview, out var snapshot))
                        {
                            Info.FilePath = filePath;
                            SavedPreview = snapshot;
                            DebugHelper.WriteLine("Image saved to file: " + Info.FilePath);
                        }
                    }

                    if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.SaveImageToFileWithDialog))
                    {
                        string initialDirectory = Directory.Exists(HelpersOptions.LastSaveDirectory)
                            ? HelpersOptions.LastSaveDirectory : TaskHelpers.GetScreenshotsFolder(Info.TaskSettings, Info.Metadata);
                        bool imageSaved;
                        do
                        {
                            bool isTiffStream = string.Equals(imageData.FileExtensionOverride, "tif", StringComparison.OrdinalIgnoreCase);
                            string filter = (isTiffStream ? "TIFF (*.tif)|*.tif|" : "") +
                                SkiaImageHelpers.SaveImageFilter + "|" + Strings.WorkerTask_AllFilesFilter + "|*.*";
                            int filterIndex = isTiffStream ? 1 : SkiaImageHelpers.GetSaveImageFilterIndex(imageData.ImageFormat);

                            // List every image format, with the one from the task settings selected.
                            string selectedPath = FileDialogHelpers.SaveFile(
                                Strings.UploadTask_DoAfterCaptureJobs_Choose_a_folder_to_save + " " + Path.GetFileName(Info.FileName),
                                filter,
                                Info.FileName, initialDirectory, Path.GetExtension(Info.FileName).TrimStart('.'),
                                filterIndex);
                            if (string.IsNullOrEmpty(selectedPath)) break;

                            string selectedExt = Path.GetExtension(selectedPath);
                            bool selectedIsTiff = selectedExt.Equals(".tif", StringComparison.OrdinalIgnoreCase) ||
                                selectedExt.Equals(".tiff", StringComparison.OrdinalIgnoreCase);

                            // If another format was picked, encode the image in that format. Later steps, such as
                            // uploading, then use the same data as the saved file.
                            if (!selectedIsTiff && SkiaImageHelpers.TryGetImageFormat(selectedPath, out EImageFormat selectedFormat) &&
                                (isTiffStream || selectedFormat != imageData.ImageFormat))
                            {
                                if (selectedFormat == EImageFormat.JPEG && !SkiaImageHelpers.CanEncodeJpeg(Image))
                                {
                                    InvalidOperationException ex = new(SkiaEncodingGuard.GetJpegDimensionErrorMessage(Image.Width, Image.Height));
                                    DebugHelper.WriteException(ex);
                                    ex.ShowError();
                                    imageSaved = false;
                                    continue;
                                }

                                imageData.HasLosslessPreview = false;
                                imageData.FileExtensionOverride = null;
                                imageData.ImageStream.Dispose();
                                imageData.ImageStream = TaskHelpers.SaveImageAsStream(Image, selectedFormat, Info.TaskSettings);
                                imageData.ImageFormat = selectedFormat;
                                Data = imageData.ImageStream;
                            }
                            else if (selectedIsTiff && !isTiffStream)
                            {
                                ImageData tiffData;
                                try
                                {
                                    tiffData = TaskHelpers.PrepareTiffImage(Image);
                                }
                                catch (Exception ex)
                                {
                                    DebugHelper.WriteException(ex, "TIFF encoding failed.");
                                    ex.ShowError();
                                    imageSaved = false;
                                    continue;
                                }

                                imageData.HasLosslessPreview = false;
                                imageData.ImageStream.Dispose();
                                imageData.ImageStream = tiffData.ImageStream;
                                imageData.FileExtensionOverride = tiffData.FileExtensionOverride;
                                Data = imageData.ImageStream;
                            }

                            imageSaved = imageData.Write(selectedPath, capturePreview, out var snapshot);
                            if (imageSaved)
                            {
                                Info.FilePath = selectedPath;
                                HelpersOptions.LastSaveDirectory = Path.GetDirectoryName(Info.FilePath);
                                SavedPreview = snapshot;
                                DebugHelper.WriteLine("Image saved to file with dialog: " + Info.FilePath);
                            }
                        } while (!imageSaved);
                    }
                }
                finally
                {
                    if (clipPrepTask != null)
                    {
                        try
                        {
                            using ClipboardHelpers.PreparedClipboardImage prepared = clipPrepTask.GetAwaiter().GetResult();
                            if (ClipboardHelpers.CommitPreparedImage(overlappedClipboardIntent.Value, prepared))
                            {
                                lastClipboardCopied = true;
                                DebugHelper.WriteLine("Image copied to clipboard.");
                            }
                        }
                        catch (Exception ex)
                        {
                            DebugHelper.WriteException(ex, "Overlapped clipboard copy failed.");
                        }
                    }
                }

                if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.SaveThumbnailImageToFile))
                {
                    string thumbnailFileName, thumbnailFolder;

                    if (!string.IsNullOrEmpty(Info.FilePath))
                    {
                        thumbnailFileName = Path.GetFileName(Info.FilePath);
                        thumbnailFolder = Path.GetDirectoryName(Info.FilePath);
                    }
                    else
                    {
                        thumbnailFileName = Info.FileName;
                        thumbnailFolder = TaskHelpers.GetScreenshotsFolder(Info.TaskSettings, Info.Metadata);
                    }

                    Info.ThumbnailFilePath = TaskHelpers.CreateThumbnail(Image, thumbnailFolder, thumbnailFileName, Info.TaskSettings);

                    if (!string.IsNullOrEmpty(Info.ThumbnailFilePath))
                    {
                        DebugHelper.WriteLine("Thumbnail saved to file: " + Info.ThumbnailFilePath);
                    }
                }
            }

            return true;
        }

        private bool DoFileJobs()
        {
            const AfterCaptureTasks fileJobMask =
                AfterCaptureTasks.PerformActions |
                AfterCaptureTasks.CopyFileToClipboard |
                AfterCaptureTasks.CopyFilePathToClipboard |
                AfterCaptureTasks.CopyFolderPathToClipboard |
                AfterCaptureTasks.ShowInExplorer |
                AfterCaptureTasks.AnalyzeImage |
                AfterCaptureTasks.ScanQRCode;

            bool hasAnyFileJob = Info.Metadata?.ForceTiffAndCopyFile == true ||
                (Info.TaskSettings.AfterCaptureJob & fileJobMask) != 0;

            if (hasAnyFileJob && !string.IsNullOrEmpty(Info.FilePath) && File.Exists(Info.FilePath))
            {
                if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.PerformActions) && Info.TaskSettings.ExternalPrograms != null)
                {
                    IEnumerable<ExternalProgram> actions = Info.TaskSettings.ExternalPrograms.Where(x => x.IsActive);

                    if (actions.Count() > 0)
                    {
                        bool isFileModified = false;
                        string fileName = Info.FileName;

                        foreach (ExternalProgram fileAction in actions)
                        {
                            string modifiedPath = fileAction.Run(Info.FilePath);

                            string resultPath = string.IsNullOrEmpty(modifiedPath) ? Info.FilePath : modifiedPath;

                            if (!File.Exists(resultPath))
                            {
                                DebugHelper.WriteLine($"Action result file does not exist: \"{resultPath}\"");
                                return false;
                            }

                            if (!string.IsNullOrEmpty(modifiedPath))
                            {
                                isFileModified = true;
                                Info.FilePath = modifiedPath;

                                if (Data != null)
                                {
                                    Data.Dispose();
                                }

                                fileAction.DeletePendingInputFile();
                            }
                        }

                        if (isFileModified)
                        {
                            string extension = FileHelpers.GetFileNameExtension(Info.FilePath);
                            Info.FileName = FileHelpers.ChangeFileNameExtension(fileName, extension);

                            if (!LoadFileStream())
                            {
                                return false;
                            }
                        }
                    }
                }

                if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.CopyFileToClipboard) ||
                    Info.Metadata?.ForceTiffAndCopyFile == true)
                {
                    bool isCurrent = Info.Metadata?.IsCurrentTiffCapture == null || Info.Metadata.IsCurrentTiffCapture();
                    bool copied = isCurrent && ClipboardHelpers.CopyFile(Info.FilePath);
                    Info.Metadata?.NotifyFileSaved(Info.FilePath, copied);
                }
                else if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.CopyFilePathToClipboard))
                {
                    ClipboardHelpers.CopyText(Info.FilePath);
                }
                else if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.CopyFolderPathToClipboard))
                {
                    ClipboardHelpers.CopyText(Path.GetDirectoryName(Info.FilePath));
                }

                if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.ShowInExplorer))
                {
                    FileHelpers.OpenFolderWithFile(Info.FilePath);
                }

                if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.AnalyzeImage) && Info.DataType == EDataType.Image)
                {
                    TaskHelpers.AnalyzeImage(Info.FilePath, Info.TaskSettings);
                }

                if (Info.TaskSettings.AfterCaptureJob.HasFlag(AfterCaptureTasks.ScanQRCode) && Info.DataType == EDataType.Image)
                {
                    TaskHelpers.OpenQRCodeScanFromImageFile(Info.FilePath);
                }
            }

            return true;
        }

        private void DoTextJobs()
        {
            if (Info.TaskSettings.AdvancedSettings.TextTaskSaveAsFile)
            {
                string screenshotsFolder = TaskHelpers.GetScreenshotsFolder(Info.TaskSettings);
                string filePath = TaskHelpers.HandleExistsFile(screenshotsFolder, Info.FileName, Info.TaskSettings);

                if (!string.IsNullOrEmpty(filePath))
                {
                    Info.FilePath = filePath;
                    FileHelpers.CreateDirectoryFromFilePath(Info.FilePath);
                    File.WriteAllText(Info.FilePath, Text, Encoding.UTF8);
                    DebugHelper.WriteLine("Text saved to file: " + Info.FilePath);
                }
            }

            byte[] byteArray = Encoding.UTF8.GetBytes(Text);
            Data = new MemoryStream(byteArray);
        }

        private void DoAfterUploadJobs()
        {
            try
            {
                if (Info.TaskSettings.UploadSettings.URLRegexReplace)
                {
                    Info.Result.URL = Regex.Replace(Info.Result.URL, Info.TaskSettings.UploadSettings.URLRegexReplacePattern,
                        Info.TaskSettings.UploadSettings.URLRegexReplaceReplacement);
                }

                if (Info.TaskSettings.AdvancedSettings.ResultForceHTTPS)
                {
                    Info.Result.ForceHTTPS();
                }

                if (Info.Job != TaskJob.ShareURL && (Info.TaskSettings.AfterUploadJob.HasFlag(AfterUploadTasks.UseURLShortener) || Info.Job == TaskJob.ShortenURL ||
                    (Info.TaskSettings.AdvancedSettings.AutoShortenURLLength > 0 && Info.Result.URL.Length > Info.TaskSettings.AdvancedSettings.AutoShortenURLLength)))
                {
                    UploadResult result = ShortenURL(Info.Result.URL);

                    if (result != null)
                    {
                        Info.Result.ShortenedURL = result.ShortenedURL;
                        Info.Result.Errors.Add(result.Errors);
                    }
                }

                if (Info.Job != TaskJob.ShortenURL && (Info.TaskSettings.AfterUploadJob.HasFlag(AfterUploadTasks.ShareURL) || Info.Job == TaskJob.ShareURL))
                {
                    UploadResult result = ShareURL(Info.Result.ToString());

                    if (result != null)
                    {
                        Info.Result.Errors.Add(result.Errors);
                    }

                    if (Info.Job == TaskJob.ShareURL)
                    {
                        Info.Result.IsURLExpected = false;
                    }
                }

                if (Info.TaskSettings.AfterUploadJob.HasFlag(AfterUploadTasks.CopyURLToClipboard))
                {
                    string txt;

                    if (!string.IsNullOrEmpty(Info.TaskSettings.AdvancedSettings.ClipboardContentFormat))
                    {
                        txt = new UploadInfoParser().Parse(Info, Info.TaskSettings.AdvancedSettings.ClipboardContentFormat);
                    }
                    else
                    {
                        txt = Info.Result.ToString();
                    }

                    if (!string.IsNullOrEmpty(txt))
                    {
                        ClipboardHelpers.CopyText(txt);
                    }
                }

                if (Info.TaskSettings.AfterUploadJob.HasFlag(AfterUploadTasks.OpenURL))
                {
                    string result;

                    if (!string.IsNullOrEmpty(Info.TaskSettings.AdvancedSettings.OpenURLFormat))
                    {
                        result = new UploadInfoParser().Parse(Info, Info.TaskSettings.AdvancedSettings.OpenURLFormat);
                    }
                    else
                    {
                        result = Info.Result.ToString();
                    }

                    URLHelpers.OpenURL(result);
                }

                if (Info.TaskSettings.AfterUploadJob.HasFlag(AfterUploadTasks.ShowQRCode))
                {
                    threadWorker.InvokeAsync(() => TaskHelpers.OpenQRCode(Info.Result.ToString()));
                }
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e);
                AddErrorMessage(e.ToString());
            }
        }

        public UploadResult UploadData(IGenericUploaderService service, Stream stream, string fileName)
        {
            if (!service.CheckConfig(ApplicationState.UploadersConfig))
            {
                return GetInvalidConfigResult(service);
            }

            EnsureTaskReferenceHelper();
            uploader = service.CreateUploader(ApplicationState.UploadersConfig, taskReferenceHelper);

            if (uploader != null)
            {
                uploader.Errors.DefaultTitle = string.Format(Strings.WorkerTask_ErrorTitle, service.ServiceName);
                uploader.BufferSize = (int)Math.Pow(2, ApplicationState.Settings.BufferSizePower) * 1024;
                uploader.ProgressChanged += uploader_ProgressChanged;

                if (Info.TaskSettings.AfterUploadJob.HasFlag(AfterUploadTasks.CopyURLToClipboard) && Info.TaskSettings.AdvancedSettings.EarlyCopyURL)
                {
                    uploader.EarlyURLCopyRequested += url =>
                    {
                        threadWorker.Invoke(() =>
                        {
                            ClipboardHelpers.CopyText(url);
                            EarlyURLCopied = true;
                        });
                    };
                }

                fileName = URLHelpers.RemoveBidiControlCharacters(fileName);

                if (Info.TaskSettings.UploadSettings.FileUploadReplaceProblematicCharacters)
                {
                    fileName = URLHelpers.ReplaceReservedCharacters(fileName, "_");
                }

                Info.UploadDuration = Stopwatch.StartNew();

                UploadResult result = uploader.UploadAsync(stream, fileName).GetAwaiter().GetResult();

                Info.UploadDuration.Stop();

                return result;
            }

            return null;
        }

        private bool CheckUploadFilters(Stream stream, string fileName)
        {
            if (Info.TaskSettings.UploadSettings.UploaderFilters != null && !string.IsNullOrEmpty(fileName) && stream != null)
            {
                UploaderFilter filter = Info.TaskSettings.UploadSettings.UploaderFilters.FirstOrDefault(x => x.IsValidFilter(fileName));

                if (filter != null)
                {
                    IGenericUploaderService service = filter.GetUploaderService();

                    if (service != null)
                    {
                        Info.Result = UploadData(service, stream, fileName);

                        return true;
                    }
                }
            }

            return false;
        }

        public UploadResult UploadImage(Stream stream, string fileName)
        {
            ImageUploaderService service = UploaderFactory.ImageUploaderServices[Info.TaskSettings.ImageDestination];

            return UploadData(service, stream, fileName);
        }

        public UploadResult UploadText(Stream stream, string fileName)
        {
            TextUploaderService service = UploaderFactory.TextUploaderServices[Info.TaskSettings.TextDestination];

            return UploadData(service, stream, fileName);
        }

        public UploadResult UploadFile(Stream stream, string fileName)
        {
            FileUploaderService service = UploaderFactory.FileUploaderServices[Info.TaskSettings.GetFileDestinationByDataType(Info.DataType)];

            return UploadData(service, stream, fileName);
        }

        public UploadResult ShortenURL(string url)
        {
            URLShortenerService service = UploaderFactory.URLShortenerServices[Info.TaskSettings.URLShortenerDestination];

            if (!service.CheckConfig(ApplicationState.UploadersConfig))
            {
                return GetInvalidConfigResult(service);
            }

            EnsureTaskReferenceHelper();
            URLShortener urlShortener = service.CreateShortener(ApplicationState.UploadersConfig, taskReferenceHelper);

            if (urlShortener != null)
            {
                return urlShortener.ShortenURLAsync(url).GetAwaiter().GetResult();
            }

            return null;
        }

        public UploadResult ShareURL(string url)
        {
            if (!string.IsNullOrEmpty(url))
            {
                URLSharingService service = UploaderFactory.URLSharingServices[Info.TaskSettings.URLSharingServiceDestination];

                if (!service.CheckConfig(ApplicationState.UploadersConfig))
                {
                    return GetInvalidConfigResult(service);
                }

                EnsureTaskReferenceHelper();
                URLSharer urlSharer = service.CreateSharer(ApplicationState.UploadersConfig, taskReferenceHelper);

                if (urlSharer != null)
                {
                    return urlSharer.ShareURLAsync(url).GetAwaiter().GetResult();
                }
            }

            return null;
        }

        private UploadResult GetInvalidConfigResult(IUploaderService uploaderService)
        {
            UploadResult ur = new UploadResult();

            string message = string.Format(Strings.WorkerTask_GetInvalidConfigResult__0__configuration_is_invalid_or_missing__Please_check__Destination_settings__window_to_configure_it_,
                uploaderService.ServiceName);
            DebugHelper.WriteLine(message);
            ur.Errors.Add(message);

            OnUploadersConfigWindowRequested(uploaderService);

            return ur;
        }

        private bool DownloadFromURL(bool upload)
        {
            string url = Info.Result.URL.Trim();
            Info.Result.URL = "";

            if (!Info.TaskSettings.UploadSettings.FileUploadUseNamePattern)
            {
                try
                {
                    string fileName = WebHelpers.GetFileNameFromWebServerAsync(url).GetAwaiter().GetResult();

                    if (!string.IsNullOrEmpty(fileName))
                    {
                        Info.FileName = FileHelpers.SanitizeFileName(fileName);
                    }
                }
                catch (Exception e)
                {
                    DebugHelper.WriteException(e);
                }
            }

            string screenshotsFolder = TaskHelpers.GetScreenshotsFolder(Info.TaskSettings);
            Info.FilePath = TaskHelpers.HandleExistsFile(screenshotsFolder, Info.FileName, Info.TaskSettings);

            if (!string.IsNullOrEmpty(Info.FilePath))
            {
                Info.Status = Strings.UploadTask_DownloadAndUpload_Downloading;
                OnStatusChanged();

                try
                {
                    WebHelpers.DownloadFileAsync(url, Info.FilePath).GetAwaiter().GetResult();

                    if (upload)
                    {
                        LoadFileStream();
                    }

                    return true;
                }
                catch (Exception e)
                {
                    DebugHelper.WriteException(e);
                    MessageBox.Show(string.Format(Strings.UploadManager_DownloadAndUploadFile_Download_failed, e), "ShareX", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }

            return false;
        }

        private void DoOCR()
        {
            if (Image != null && Info.DataType == EDataType.Image)
            {
                TaskHelpers.OCRImage(Image, Info.TaskSettings).GetAwaiter().GetResult();
            }
        }

        // Runs beside saving and uploading on a copy of the final image, since the task disposes its image when it finishes.
        private void StartHistoryOCR()
        {
            if (Image != null && Info.DataType == EDataType.Image && ApplicationState.Settings.HistorySaveTasks &&
                ApplicationState.Settings.HistorySaveOCRText)
            {
                Info.HistoryOCRTask = TaskHelpers.RecognizeTextForHistoryAsync(Image.Copy());
            }
        }

        private bool LoadFileStream()
        {
            try
            {
                Data = new FileStream(Info.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception e)
            {
                e.ShowError();
                return false;
            }

            return true;
        }

        private void ThreadCompleted()
        {
            OnTaskCompleted();
        }

        private void uploader_ProgressChanged(ProgressManager progress)
        {
            if (progress != null)
            {
                Info.Progress = progress;

                OnUploadProgressChanged();
            }
        }

        private void OnStatusChanged()
        {
            if (StatusChanged != null)
            {
                threadWorker.InvokeAsync(() => StatusChanged(this));
            }
        }

        private bool OnImageReady()
        {
            var handler = ImageReady;
            if (handler != null)
            {
                Bitmap image = null;
                bool defaultHandlerWithoutPreviewListeners =
                    ReferenceEquals(handler, TaskManager.DefaultImageReadyHandler) && !TaskManager.HasImagePreviewListeners;
                bool hasReusableDiskFile = directLosslessFileSaved &&
                    !string.IsNullOrEmpty(Info.FilePath) &&
                    (Info.TaskSettings.AfterCaptureJob & (AfterCaptureTasks.DeleteFile | AfterCaptureTasks.PerformActions)) == 0;

                // Skip copying the full-resolution bitmap when an exact lossless preview or lossless saved file exists,
                // or when MainWindow is not listening to TaskManager.TaskImageReady.
                if (SavedPreview.IsEmpty && !hasReusableDiskFile && !defaultHandlerWithoutPreviewListeners && Image != null)
                {
                    image = (Bitmap)Image.Copy();
                }

                if (defaultHandlerWithoutPreviewListeners && !TaskManager.HasTaskChangedListeners && image == null && SavedPreview.IsEmpty)
                {
                    return false;
                }

                threadWorker.InvokeAsync(() =>
                {
                    using (image)
                    {
                        try { handler(this, image); }
                        finally { SavedPreview = default; }
                    }
                });
                return true;
            }

            SavedPreview = default;
            return false;
        }

        private void OnUploadStarted()
        {
            if (UploadStarted != null)
            {
                threadWorker.InvokeAsync(() => UploadStarted(this));
            }
        }

        private void OnUploadCompleted()
        {
            if (UploadCompleted != null)
            {
                threadWorker.InvokeAsync(() => UploadCompleted(this));
            }
        }

        private void OnUploadProgressChanged()
        {
            if (UploadProgressChanged != null)
            {
                threadWorker.InvokeAsync(() => UploadProgressChanged(this));
            }
        }

        private void OnTaskCompleted()
        {
            Info.TaskEndTime = DateTime.Now;

            if (StopRequested)
            {
                Status = TaskStatus.Stopped;
                Info.Status = Strings.UploadTask_OnUploadCompleted_Stopped;
            }
            else if (Info.Result.IsError)
            {
                Status = TaskStatus.Failed;
                Info.Status = Strings.TaskManager_task_UploadCompleted_Error;
            }
            else
            {
                Status = TaskStatus.Completed;
                Info.Status = Strings.UploadTask_OnUploadCompleted_Done;
            }

            SavedPreview = default;
            TaskCompleted?.Invoke(this);

            Dispose();
        }

        private bool CompleteDirectRingAfterCaptureJobs(FastPngWriter.DirectRingSession directRing)
        {
            AfterCaptureTasks afterJob = Info.TaskSettings.AfterCaptureJob;
            bool forceTiff = Info.Metadata?.ForceTiffAndCopyFile == true;
            bool wantsClipboard = !forceTiff && (afterJob & AfterCaptureTasks.CopyImageToClipboard) != 0;

            bool hasOverlappedClipboardIntent = false;
            WindowsClipboard.Intent overlappedClipboardIntent = default;
            if (OperatingSystem.IsWindows() && wantsClipboard)
            {
                try
                {
                    overlappedClipboardIntent = ClipboardHelpers.RegisterFastIntent();
                    hasOverlappedClipboardIntent = true;
                }
                catch
                {
                    hasOverlappedClipboardIntent = false;
                    overlappedClipboardIntent = default;
                }
            }

            if (Info.FileName == null || !Info.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                Info.FileName = Path.ChangeExtension(Info.FileName, "png");
            }
            string directFilePath;
            if (Info.Metadata is { HasPreResolvedFilePath: true })
            {
                directFilePath = Info.Metadata.PreResolvedFilePath;
            }
            else
            {
                string screenshotsFolder = TaskHelpers.GetScreenshotsFolder(Info.TaskSettings, Info.Metadata);
                directFilePath = TaskHelpers.HandleExistsFile(screenshotsFolder, Info.FileName, Info.TaskSettings);
            }

            void CommitClipboardHandles(WindowsClipboard.Intent intent, ref IntPtr dibH, int dibBytes, ref IntPtr pngH, int pngBytes)
            {
                long tsClipCommit0 = System.Diagnostics.Stopwatch.GetTimestamp();
                bool copiedNow = false;
                try
                {
                    // Pass the DIB cache epoch captured on the allocating UI thread directly so PreparedClipboardImage
                    // skips two redundant dibCacheLock acquisitions and preserves idle-trim invalidation on failure.
                    using ClipboardHelpers.PreparedClipboardImage prepared =
                        ClipboardHelpers.CreateFromDirectDibAndPngHGlobalsWithEpoch(
                            directRing.Width, directRing.Height, Info.FileName,
                            ref dibH, dibBytes, ref pngH, pngBytes, directRing.DibCacheEpoch);
                    if (ClipboardHelpers.CommitPreparedImageCore(intent, prepared, deferPrewarm: true))
                    {
                        lastClipboardCopied = true;
                        copiedNow = true;
                    }
                }
                catch (Exception clipEx)
                {
                    DebugHelper.WriteException(clipEx, "Overlapped clipboard copy failed.");
                }
                finally
                {
                    if (Info.Metadata != null)
                    {
                        Info.Metadata.ClipboardCommitMs = System.Diagnostics.Stopwatch
                            .GetElapsedTime(tsClipCommit0, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds;
                    }
                    if (copiedNow)
                    {
                        DebugHelper.WriteLine("Image copied to clipboard.");
                    }
                }
            }

            void TryDecodeClipboardPreviewForToast(IntPtr pngH, int pngLen)
            {
                if (Image != null || pngH == IntPtr.Zero || pngLen <= 0 ||
                    Info?.TaskSettings?.GeneralSettings?.ShowToastNotificationAfterTaskCompleted != true)
                {
                    return;
                }
                IntPtr ptr = NativeMethods.GlobalLock(pngH);
                if (ptr == IntPtr.Zero) return;
                try
                {
                    using SkiaSharp.SKData data = SkiaSharp.SKData.CreateCopy(ptr, (ulong)pngLen);
                    Image = SkiaSharp.SKBitmap.Decode(data);
                }
                catch
                {
                }
                finally
                {
                    NativeMethods.GlobalUnlock(pngH);
                }
            }

            void CommitSaveSkipClipboard()
            {
                if (hasOverlappedClipboardIntent &&
                    directRing.TryBuildClipboardHandlesOnSaveSkip(out IntPtr skipPng, out int skipPngBytes, out IntPtr skipDib, out int skipDibBytes))
                {
                    try
                    {
                        TryDecodeClipboardPreviewForToast(skipPng, skipPngBytes);
                        CommitClipboardHandles(overlappedClipboardIntent, ref skipDib, skipDibBytes, ref skipPng, skipPngBytes);
                    }
                    finally
                    {
                        if (skipPng != IntPtr.Zero) WindowsClipboard.FreeHGlobal(skipPng);
                        if (skipDib != IntPtr.Zero) WindowsClipboard.ReturnUnusedOrFreeDibHGlobal(skipDib, skipDibBytes, directRing.DibCacheEpoch);
                    }
                }
            }

            if (string.IsNullOrEmpty(directFilePath))
            {
                CommitSaveSkipClipboard();
                return true;
            }

            bool wantOverlappedClip = hasOverlappedClipboardIntent;
            IntPtr pngHGlobal = IntPtr.Zero;
            IntPtr dibHGlobal = IntPtr.Zero;
            int pngByteCount = 0;
            int dibByteCount = 0;
            bool directSaved = false;
            try
            {
                directSaved = directRing.WriteToFileAndTakeClipboard(
                    directFilePath,
                    allocClipboardHGlobal: wantOverlappedClip,
                    out pngHGlobal,
                    out pngByteCount,
                    out dibHGlobal,
                    out dibByteCount);

                if (directSaved)
                {
                    Info.FilePath = directFilePath;
                    directLosslessFileSaved = true;
                    if (Info.Metadata != null)
                    {
                        var prof = directRing.LastWriteProfile;
                        Info.Metadata.PngEncodeAndDibMs = prof.EncodeAndStreamMs;
                        Info.Metadata.DiskFlushCloseMs = prof.DiskFlushCloseMs;
                        Info.Metadata.ClipboardBufferMs = prof.ClipboardBufferMs;
                        Info.Metadata.DirectWriteBandCount = prof.BandCount;
                        Info.Metadata.LastDirectWriteProfile = prof;
                    }
                    DebugHelper.WriteLine("Image saved to file: " + Info.FilePath);
                }
                else
                {
                    DebugHelper.WriteLine("Direct ring image save returned false without writing: " + directFilePath);
                }
            }
            catch (Exception ex)
            {
                if (pngHGlobal != IntPtr.Zero)
                {
                    WindowsClipboard.FreeHGlobal(pngHGlobal);
                    pngHGlobal = IntPtr.Zero;
                }
                if (dibHGlobal != IntPtr.Zero)
                {
                    WindowsClipboard.ReturnUnusedOrFreeDibHGlobal(dibHGlobal, dibByteCount, directRing.DibCacheEpoch);
                    dibHGlobal = IntPtr.Zero;
                }

                DebugHelper.WriteException(ex);

                // Commit fallback clipboard handles before showing the blocking error dialog so the user's clipboard
                // is populated immediately even while the error dialog is open.
                CommitSaveSkipClipboard();

                string message = $"{ShareX.Localization.Strings.ImageData_Write_Error_Message}\r\n\"{directFilePath}\"";
                if (FileHelpers.IsAccessBlocked(ex))
                {
                    message += "\r\n\r\n" + ShareX.Localization.Strings.YourAntiVirusSoftwareOrTheControlledFolderAccessFeatureInWindowsCouldBeBlockingShareX;
                }
                ShareX.AvaloniaUI.MessageBox.Show(message, "ShareX - " + ShareX.Localization.Strings.Error,
                    ShareX.AvaloniaUI.MessageBoxButtons.OK, ShareX.AvaloniaUI.MessageBoxIcon.Error);
                return true;
            }

            try
            {
                if (wantOverlappedClip)
                {
                    if (directSaved)
                    {
                        if (dibHGlobal != IntPtr.Zero && pngHGlobal != IntPtr.Zero)
                        {
                            CommitClipboardHandles(overlappedClipboardIntent, ref dibHGlobal, dibByteCount, ref pngHGlobal, pngByteCount);
                        }
                        else if (!string.IsNullOrEmpty(Info.FilePath))
                        {
                            DebugHelper.WriteLine("Overlapped clipboard PNG/DIB handle unavailable after direct ring save; falling back to saved file.");
                            try
                            {
                                byte[] savedBytes = File.ReadAllBytes(Info.FilePath);
                                if (dibHGlobal != IntPtr.Zero && savedBytes.Length > 0)
                                {
                                    // Reuse the already-built CF_DIB handle without decoding the saved PNG.
                                    IntPtr filePngH = WindowsClipboard.AllocHGlobal(savedBytes);
                                    try
                                    {
                                        if (filePngH != IntPtr.Zero)
                                        {
                                            CommitClipboardHandles(overlappedClipboardIntent, ref dibHGlobal, dibByteCount, ref filePngH, savedBytes.Length);
                                        }
                                    }
                                    finally
                                    {
                                        if (filePngH != IntPtr.Zero) WindowsClipboard.FreeHGlobal(filePngH);
                                    }
                                }
                                else
                                {
                                    long tsFallbackClip0 = System.Diagnostics.Stopwatch.GetTimestamp();
                                    bool fallbackCopied = false;
                                    try
                                    {
                                        using SkiaSharp.SKBitmap decoded = SkiaSharp.SKBitmap.Decode(savedBytes);
                                        if (decoded != null)
                                        {
                                            using ClipboardHelpers.PreparedClipboardImage prepared = ClipboardHelpers.PrepareImageHandlesWithSharedPng(
                                                decoded, savedBytes, Path.GetFileName(Info.FilePath), knownOpaque: true);
                                            fallbackCopied = ClipboardHelpers.CommitPreparedImageCore(overlappedClipboardIntent, prepared, deferPrewarm: true);
                                            if (fallbackCopied)
                                            {
                                                lastClipboardCopied = true;
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        if (Info.Metadata != null)
                                        {
                                            Info.Metadata.ClipboardCommitMs = System.Diagnostics.Stopwatch
                                                .GetElapsedTime(tsFallbackClip0, System.Diagnostics.Stopwatch.GetTimestamp()).TotalMilliseconds;
                                        }
                                        if (fallbackCopied)
                                        {
                                            DebugHelper.WriteLine("Image copied to clipboard.");
                                        }
                                    }
                                }
                            }
                            catch (Exception fbEx)
                            {
                                DebugHelper.WriteException(fbEx, "Direct ring saved-file clipboard fallback failed.");
                            }
                        }
                    }
                    else
                    {
                        CommitSaveSkipClipboard();
                    }
                }
            }
            finally
            {
                if (pngHGlobal != IntPtr.Zero) WindowsClipboard.FreeHGlobal(pngHGlobal);
                if (dibHGlobal != IntPtr.Zero) WindowsClipboard.ReturnUnusedOrFreeDibHGlobal(dibHGlobal, dibByteCount, directRing.DibCacheEpoch);
            }

            return true;
        }

        private void OnUploadersConfigWindowRequested(IUploaderService uploaderService)
        {
            if (UploadersConfigWindowRequested != null)
            {
                threadWorker.InvokeAsync(() => UploadersConfigWindowRequested(uploaderService));
            }
        }

        public void Dispose()
        {
            Info?.Metadata?.DisposeDirectRingPng();
            Info?.Metadata?.DisposeProgressivePng();

            if (Data != null)
            {
                Data.Dispose();
                Data = null;
            }

            if (!KeepImage && Image != null)
            {
                Image.Dispose();
                Image = null;
            }
        }
    }
}
