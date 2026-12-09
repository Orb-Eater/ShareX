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
using ShareX.HistoryLib;
using ShareX.Localization;
using ShareX.UploadersLib;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX
{
    public static class TaskManager
    {
        public static event Action<WorkerTask> TaskAdded;
        public static event Action<WorkerTask> TaskRemoved;
        public static event Action<WorkerTask> TaskChanged;
        public static event Action<WorkerTask, Bitmap> TaskImageReady;
        public static event Action TaskCollectionChanged;

        internal static bool HasImagePreviewListeners => TaskImageReady != null;
        internal static bool HasTaskChangedListeners => TaskChanged != null;
        internal static WorkerTask.TaskImageEventHandler DefaultImageReadyHandler { get; } = Task_ImageReady;

        public static List<WorkerTask> Tasks { get; } = new List<WorkerTask>();
        public static RecentTaskManager RecentManager { get; } = new RecentTaskManager();
        public static bool IsBusy
        {
            get
            {
                for (int i = 0; i < Tasks.Count; i++)
                {
                    if (Tasks[i].IsBusy) return true;
                }
                return false;
            }
        }

        // Thread-safe snapshot updated on UI-thread task transitions so off-UI coordinators never enumerate Tasks.
        private static volatile bool _isBusySnapshot;
        internal static bool IsBusySnapshot => _isBusySnapshot;

        private static void UpdateBusySnapshot() => _isBusySnapshot = IsBusy;

        private static int lastIconStatus = -1;
        private static bool lastTasksWorking;
        private static int lastProgressPercent = -1;
        private static readonly object lastCapturedImageLock = new object();
        private static string lastCapturedImageFilePath;
        private static long lastCapturedImageTimestamp;

        public static void RecordLastCapturedImage(string filePath)
        {
            RecordLastCapturedImage(filePath, System.Diagnostics.Stopwatch.GetTimestamp());
        }

        internal static void RecordLastCapturedImage(string filePath, long timestampTicks)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return;
            }

            lock (lastCapturedImageLock)
            {
                lastCapturedImageFilePath = filePath;
                lastCapturedImageTimestamp = timestampTicks;
            }
        }

        public static void ClearLastCapturedImage()
        {
            lock (lastCapturedImageLock)
            {
                lastCapturedImageFilePath = null;
                lastCapturedImageTimestamp = 0;
            }
        }

        public static bool TryGetLastCapturedImage(int maxAgeSeconds, out string filePath, out double ageSeconds)
        {
            return TryGetLastCapturedImage(maxAgeSeconds, System.Diagnostics.Stopwatch.GetTimestamp(), System.Diagnostics.Stopwatch.Frequency, out filePath, out ageSeconds);
        }

        internal static bool TryGetLastCapturedImage(int maxAgeSeconds, long nowTicks, long stopwatchFrequency, out string filePath, out double ageSeconds)
        {
            long recordedTicks;

            lock (lastCapturedImageLock)
            {
                filePath = lastCapturedImageFilePath;
                recordedTicks = lastCapturedImageTimestamp;
            }

            if (string.IsNullOrEmpty(filePath) || recordedTicks == 0)
            {
                filePath = null;
                ageSeconds = 0;
                return false;
            }

            long elapsedTicks = Math.Max(0, nowTicks - recordedTicks);
            ageSeconds = stopwatchFrequency > 0 ? (double)elapsedTicks / stopwatchFrequency : 0;

            if (maxAgeSeconds > 0 && ageSeconds > maxAgeSeconds)
            {
                return false;
            }

            return true;
        }

        public static void Start(WorkerTask task)
        {
            if (task != null)
            {
                Tasks.Add(task);
                UpdateBusySnapshot();
                if (task.Status != TaskStatus.History)
                {
                    // A screenshot's own task (save, copy, upload) is part of the capture; file, text and URL jobs are not.
                    if (task.Info.Job == TaskJob.Job && task.Info.DataType == EDataType.Image)
                    {
                        IdleMemoryCoordinator.NotifyCaptureActivity();
                    }
                    else
                    {
                        IdleMemoryCoordinator.NotifyOtherActivity();
                    }
                }

                if (task.Status != TaskStatus.History)
                {
                    task.StatusChanged += Task_StatusChanged;
                    task.ImageReady += DefaultImageReadyHandler;
                    task.UploadStarted += Task_UploadStarted;
                    task.UploadProgressChanged += Task_UploadProgressChanged;
                    task.UploadCompleted += Task_UploadCompleted;
                    task.TaskCompleted += Task_TaskCompleted;
                    task.UploadersConfigWindowRequested += Task_UploadersConfigWindowRequested;
                }

                if (task.Info?.Metadata != null) task.Info.Metadata.BeforeTaskAddedTimestamp = Stopwatch.GetTimestamp();
                TaskAdded?.Invoke(task);
                if (task.Info?.Metadata != null) task.Info.Metadata.AfterTaskAddedTimestamp = Stopwatch.GetTimestamp();
                TaskCollectionChanged?.Invoke();

                if (task.Status != TaskStatus.History)
                {
                    StartTasks();
                }
            }
        }

        public static void Remove(WorkerTask task)
        {
            if (task != null)
            {
                task.Stop();
                Tasks.Remove(task);
                UpdateBusySnapshot();
                if (!IsBusy)
                {
                    IdleMemoryCoordinator.Schedule();
                }

                TaskRemoved?.Invoke(task);
                TaskCollectionChanged?.Invoke();

                task.Dispose();
            }
        }

        private static void StartTasks()
        {
            int count = Tasks.Count;
            if (count == 0) return;

            int uploadLimit = ApplicationState.Settings.UploadLimit;
            int workingTasksCount = 0;
            int inQueueCount = 0;
            WorkerTask firstQueued = null;

            for (int i = 0; i < count; i++)
            {
                WorkerTask t = Tasks[i];
                if (t.IsWorking) workingTasksCount++;
                if (t.Status == TaskStatus.InQueue)
                {
                    if (inQueueCount == 0) firstQueued = t;
                    inQueueCount++;
                }
            }

            if (inQueueCount == 0) return;

            int len = uploadLimit == 0
                ? inQueueCount
                : (uploadLimit - workingTasksCount).Clamp(0, inQueueCount);

            if (len <= 0) return;
            if (len == 1)
            {
                firstQueued.Start();
                return;
            }

            WorkerTask[] inQueueTasks = new WorkerTask[len];
            int idx = 0;
            for (int i = 0; i < count && idx < len; i++)
            {
                WorkerTask t = Tasks[i];
                if (t.Status == TaskStatus.InQueue)
                {
                    inQueueTasks[idx++] = t;
                }
            }

            for (int i = 0; i < idx; i++)
            {
                inQueueTasks[i].Start();
            }
        }

        public static void StopAllTasks()
        {
            foreach (WorkerTask task in Tasks)
            {
                if (task != null) task.Stop();
            }
        }

        private static void Task_StatusChanged(WorkerTask task)
        {
            DebugHelper.WriteLine("Task status: " + task.Status);

            UpdateBusySnapshot();
            UpdateProgressUI();
            TaskChanged?.Invoke(task);
        }

        private static void Task_ImageReady(WorkerTask task, Bitmap image)
        {
            TaskChanged?.Invoke(task);
            TaskImageReady?.Invoke(task, image);
        }

        private static void Task_UploadStarted(WorkerTask task)
        {
            TaskInfo info = task.Info;

            string status = string.Format("Upload started. File name: {0}", info.FileName);
            if (!string.IsNullOrEmpty(info.FilePath)) status += ", File path: " + info.FilePath;
            DebugHelper.WriteLine(status);

            TaskChanged?.Invoke(task);
        }

        private static void Task_UploadProgressChanged(WorkerTask task)
        {
            if (task.Status == TaskStatus.Working)
            {
                UpdateProgressUI();
                TaskChanged?.Invoke(task);
            }
        }

        private static void Task_UploadCompleted(WorkerTask task)
        {
            TaskInfo info = task.Info;

            if (info != null && info.Result != null && !info.Result.IsError)
            {
                string url = info.Result.ToString();

                if (!string.IsNullOrEmpty(url))
                {
                    string text = string.Format(Strings.TaskManager_UploadCompletedURL, url);

                    if (info.UploadDuration != null)
                    {
                        text += $", Duration: {info.UploadDuration.ElapsedMilliseconds} ms";
                    }

                    DebugHelper.WriteLine(text);
                }
            }

            TaskChanged?.Invoke(task);
        }

        private static void Task_TaskCompleted(WorkerTask task)
        {
            try
            {
                if (task != null)
                {
                    task.KeepImage = false;

                    if (task.RequestSettingUpdate)
                    {
                        MainWindowIntegration.RefreshMenus();
                    }

                    TaskInfo info = task.Info;

                    if (info != null && info.Result != null)
                    {
                        string result = info.ToString();

                        if (!string.IsNullOrEmpty(result))
                        {
                            if (ApplicationState.Settings.HistorySaveTasks && (!ApplicationState.Settings.HistoryCheckURL ||
                                !string.IsNullOrEmpty(info.Result.URL) || !string.IsNullOrEmpty(info.Result.ShortenedURL)))
                            {
                                HistoryItem historyItem = info.GetHistoryItem();
                                AppendHistoryItemAsync(historyItem, info.HistoryOCRTask);
                            }

                            RecentManager.Add(task);
                        }

                        if (task.Status == TaskStatus.Stopped)
                        {
                            DebugHelper.WriteLine($"Task stopped. File name: {info.FileName}");
                        }
                        else if (task.Status == TaskStatus.Failed)
                        {
                            string errors = info.Result.Errors.ToString();

                            DebugHelper.WriteLine($"Task failed. File name: {info.FileName}, Errors:\r\n{errors}");

                            TaskHelpers.PlayNotificationSoundAsync(NotificationSound.Error, info.TaskSettings);

                            if (info.Result.Errors.Count > 0)
                            {
                                UploaderErrorInfo error = info.Result.Errors.Errors[0];

                                string title = error.Title;

                                if (string.IsNullOrEmpty(title))
                                {
                                    title = Strings.TaskManager_task_UploadCompleted_Error;
                                }

                                if (info.TaskSettings.GeneralSettings.ShowToastNotificationAfterTaskCompleted && !string.IsNullOrEmpty(error.Text) &&
                                    (!info.TaskSettings.GeneralSettings.DisableNotificationsOnFullscreen || !CaptureHelpers.IsActiveWindowFullscreen()))
                                {
                                    TaskHelpers.ShowNotificationTip(error.Text, "ShareX - " + title, 5000);
                                }
                            }
                        }
                        else
                        {
                            DebugHelper.WriteLine($"Task completed. File name: {info.FileName}, Duration: {(long)info.TaskDuration.TotalMilliseconds} ms");

                            if (!task.StopRequested && info.Job == TaskJob.Job && info.DataType == EDataType.Image &&
                                !string.IsNullOrEmpty(info.FilePath) && (FileHelpers.IsImageFile(info.FilePath) || TaskHelpers.IsTiffFile(info.FilePath)) &&
                                (info.Metadata?.IsCurrentTiffCapture == null || info.Metadata.IsCurrentTiffCapture()))
                            {
                                RecordLastCapturedImage(info.FilePath);
                            }

                            bool hasResult = !string.IsNullOrEmpty(result);

                            // An image that was neither saved nor uploaded, such as one only copied to the clipboard,
                            // has no URL or file path but still gets a toast showing the image.
                            if (!task.StopRequested && info.Job != TaskJob.ShareURL && (hasResult || task.Image != null))
                            {
                                if (hasResult)
                                {
                                    TaskHelpers.PlayNotificationSoundAsync(NotificationSound.TaskCompleted, info.TaskSettings);

                                    if (!string.IsNullOrEmpty(info.TaskSettings.AdvancedSettings.BalloonTipContentFormat))
                                    {
                                        result = new UploadInfoParser().Parse(info, info.TaskSettings.AdvancedSettings.BalloonTipContentFormat);
                                    }
                                }

                                if (info.TaskSettings.GeneralSettings.ShowToastNotificationAfterTaskCompleted &&
                                    (!string.IsNullOrEmpty(result) || task.Image != null) &&
                                    (!info.TaskSettings.GeneralSettings.DisableNotificationsOnFullscreen || !CaptureHelpers.IsActiveWindowFullscreen()))
                                {
                                    task.KeepImage = true;

                                    NotificationWindowConfig toastConfig = new NotificationWindowConfig()
                                    {
                                        Duration = (int)(info.TaskSettings.GeneralSettings.ToastWindowDuration * 1000),
                                        FadeDuration = (int)(info.TaskSettings.GeneralSettings.ToastWindowFadeDuration * 1000),
                                        Placement = info.TaskSettings.GeneralSettings.ToastWindowPlacement,
                                        Monitor = info.TaskSettings.GeneralSettings.ToastWindowMonitor,
                                        MonitorDeviceName = info.TaskSettings.GeneralSettings.ToastWindowMonitorDeviceName,
                                        Size = info.TaskSettings.GeneralSettings.ToastWindowSize,
                                        ExcludeFromCapture = info.TaskSettings.GeneralSettings.ToastWindowAutoHide,
                                        LeftClickAction = info.TaskSettings.GeneralSettings.ToastWindowLeftClickAction,
                                        RightClickAction = info.TaskSettings.GeneralSettings.ToastWindowRightClickAction,
                                        MiddleClickAction = info.TaskSettings.GeneralSettings.ToastWindowMiddleClickAction,
                                        ActionButtonSize = info.TaskSettings.GeneralSettings.ToastWindowButtonSize,
                                        ActionButtons = NotificationActionButton.CloneButtons(info.TaskSettings.GeneralSettings.ToastWindowButtons),
                                        FilePath = info.FilePath,
                                        Image = task.Image,
                                        Title = "ShareX - " + Strings.TaskManager_task_UploadCompleted_ShareX___Task_completed,
                                        Text = result,
                                        URL = info.Result.ToString()
                                    };

                                    NotificationWindow.Show(toastConfig);

                                    if (info.TaskSettings.AfterUploadJob.HasFlag(AfterUploadTasks.ShowAfterUploadWindow) && info.IsUploadJob)
                                    {
                                        AfterUploadWindowIntegration.Show(info);
                                    }
                                }
                            }
                        }

                    }
                }
            }
            finally
            {
                UpdateBusySnapshot();
                TaskChanged?.Invoke(task);

                if (!IsBusy)
                {
                    IdleMemoryCoordinator.Schedule();
                }

                if (!IsBusy && StartupOptions.AutoClose)
                {
                    ApplicationLifecycle.Exit();
                }
                else
                {
                    StartTasks();
                    UpdateProgressUI();

                    if (ApplicationState.Settings.SaveSettingsAfterTaskCompleted && !IsBusy)
                    {
                        SettingManager.SaveAllSettingsAsync();
                    }
                }
            }
        }

        private static void Task_UploadersConfigWindowRequested(IUploaderService uploaderService)
        {
            TaskHelpers.OpenUploadersConfigWindow(uploaderService);
        }

        public static void UpdateProgressUI()
        {
            bool isTasksWorking = false;
            double progressSum = 0;
            int progressCount = 0;

            for (int i = 0; i < Tasks.Count; i++)
            {
                WorkerTask task = Tasks[i];
                if (task != null && task.Status == TaskStatus.Working && task.Info != null)
                {
                    isTasksWorking = true;
                    if (task.Info.Progress != null)
                    {
                        progressSum += task.Info.Progress.Percentage;
                        progressCount++;
                    }
                }
            }

            if (isTasksWorking)
            {
                double averageProgress = progressCount > 0 ? progressSum / progressCount : 0;
                int progressInt = (int)averageProgress;
                string title = string.Format("{0} - {1:0.0}%", ApplicationInfo.Title, averageProgress);
                MainWindowIntegration.SetTitle(title);
                if (!lastTasksWorking || lastProgressPercent != progressInt)
                {
                    UpdateTrayIcon(progressInt);
                    TaskbarManager.SetProgressValue(progressInt);
                    lastProgressPercent = progressInt;
                }
                lastTasksWorking = true;
            }
            else if (lastTasksWorking)
            {
                lastTasksWorking = false;
                lastProgressPercent = -1;
                MainWindowIntegration.SetTitle(ApplicationInfo.Title);
                UpdateTrayIcon();
                TaskbarManager.SetProgressState(TaskbarProgressBarStatus.NoProgress);
            }
        }

        public static void UpdateTrayIcon(int progress = -1)
        {
            if (ApplicationState.Settings.TrayIconProgressEnabled && ApplicationState.Settings.ShowTray && lastIconStatus != progress)
            {
                byte[] icon;

                if (progress >= 0)
                {
                    try
                    {
                        icon = Helpers.GetProgressIconBytes(progress, Color.FromArgb(16, 116, 193));
                    }
                    catch (Exception e)
                    {
                        DebugHelper.WriteException(e);
                        progress = -1;
                        if (lastIconStatus == progress) return;
                        icon = ShareXResources.IconBytes;
                    }
                }
                else
                {
                    icon = ShareXResources.IconBytes;
                }

                MainWindowIntegration.SetTrayIcon(icon);

                lastIconStatus = progress;
            }
        }

        public static void AddTestTasks(int count)
        {
            for (int i = 0; i < count; i++)
            {
                WorkerTask task = WorkerTask.CreateHistoryTask(new RecentTask()
                {
                    FilePath = @"..\..\..\ShareX.HelpersLib\Resources\ShareX_Logo.png"
                });

                Start(task);
            }
        }

        public static async Task TestTrayIcon()
        {
            for (int i = 0; i <= 100; i++)
            {
                UpdateTrayIcon(i);

                await Task.Delay(50);
            }
        }

        private static void AppendHistoryItemAsync(HistoryItem historyItem, Task<string> ocrTask = null)
        {
            Task.Run(async () =>
            {
                if (ocrTask != null)
                {
                    try
                    {
                        string text = await ocrTask;

                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            historyItem.Tags ??= new Dictionary<string, string>();
                            historyItem.Tags["OCR"] = text;
                        }
                    }
                    catch (Exception e)
                    {
                        // The item is still added without its text, e.g. when the OCR models are missing.
                        DebugHelper.WriteException(e, "OCR for history failed.");
                    }
                }

                try
                {
                    SettingManager.WaitHistoryReady();
                    ApplicationState.HistoryManager.AppendHistoryItem(historyItem);
                }
                catch (Exception e)
                {
                    DebugHelper.WriteException(e);
                    e.ShowError();
                }
            });
        }

        public static void AddRecentTasksToMainWindow()
        {
            if (Tasks.Count == 0)
            {
                foreach (RecentTask recentTask in RecentManager.Tasks)
                {
                    WorkerTask task = WorkerTask.CreateHistoryTask(recentTask);
                    Start(task);
                }
            }
        }
    }
}
