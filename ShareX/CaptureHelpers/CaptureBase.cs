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
using System.Threading.Tasks;

namespace ShareX
{
    public abstract class CaptureBase
    {
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        private static readonly object FlushSync = new();
        private static Task _pendingFlush;

        public bool AllowAutoHideForm { get; set; } = true;
        public bool AllowAnnotation { get; set; } = true;

        public void Capture(bool autoHideForm)
        {
            Capture(null, autoHideForm);
        }

        public void Capture(TaskSettings taskSettings = null, bool autoHideForm = false)
        {
            if (taskSettings == null) taskSettings = TaskSettings.GetDefaultTaskSettings();

            Type selfType = GetType();
            bool isSyncCaptureType =
                selfType == typeof(CaptureFullscreen) ||
                selfType == typeof(CaptureActiveMonitor) ||
                selfType == typeof(CaptureActiveWindow) ||
                selfType == typeof(CaptureCustomRegion) ||
                selfType == typeof(CaptureCustomWindow);
            if (isSyncCaptureType &&
                taskSettings.CaptureSettings.ScreenshotDelay <= 0 &&
                (!taskSettings.GeneralSettings.ToastWindowAutoHide || !NotificationToastState.HasActiveOrPending) &&
                !taskSettings.CaptureSettings.CaptureAutoHideDesktopIcons &&
                !(autoHideForm && AllowAutoHideForm))
            {
                CaptureFastSync(taskSettings);
                return;
            }

            _ = CaptureAsync(taskSettings, autoHideForm);
        }

        private void CaptureFastSync(TaskSettings taskSettings)
        {
            IdleMemoryCoordinator.NotifyCaptureActivity();
            TaskMetadata metadata = null;
            try
            {
                AllowAnnotation = true;
                long execStart = System.Diagnostics.Stopwatch.GetTimestamp();
                metadata = Execute(taskSettings);
                long execEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                if (metadata != null)
                {
                    metadata.ExecuteStartTimestamp = execStart;
                    metadata.ExecuteEndTimestamp = execEnd;
                }
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex);
            }
            finally
            {
                if (OperatingSystem.IsWindows())
                {
                    ShareX.ScreenCaptureLib.DxgiColdPrestart.ReleaseUnclaimed();
                }
                bool startedTask = AfterCapture(metadata, taskSettings);
                if (!startedTask)
                {
                    IdleMemoryCoordinator.Schedule();
                }
            }
        }

        protected abstract TaskMetadata Execute(TaskSettings taskSettings);

        protected virtual Task<TaskMetadata> ExecuteAsync(TaskSettings taskSettings)
        {
            return Task.FromResult(Execute(taskSettings));
        }

        private async Task CaptureAsync(TaskSettings taskSettings, bool autoHideForm)
        {
            try
            {
                if (taskSettings.CaptureSettings.ScreenshotDelay > 0)
                {
                    int delay = (int)(taskSettings.CaptureSettings.ScreenshotDelay * 1000);

                    if (taskSettings.UseDefaultCaptureSettings && ApplicationState.Settings.ScreenshotDelayJustOnce)
                    {
                        MainWindowIntegration.SetScreenshotDelay(0);
                    }

                    await Task.Delay(delay);
                }

                await CaptureInternalAsync(taskSettings, autoHideForm);
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex);
            }
            finally
            {
                if (OperatingSystem.IsWindows())
                {
                    ShareX.ScreenCaptureLib.DxgiColdPrestart.ReleaseUnclaimed();
                }
            }
        }

        private async Task CaptureInternalAsync(TaskSettings taskSettings, bool autoHideForm)
        {
            IdleMemoryCoordinator.NotifyCaptureActivity();
            bool wait = false;
            bool showDesktopIcons = false;
            bool showMainForm = false;

            bool toastClosedAndFlushed = false;
            if (taskSettings.GeneralSettings.ToastWindowAutoHide &&
                NotificationToastState.HasActiveOrPending &&
                await NotificationWindow.CloseActiveWindowForCaptureAsync() && OperatingSystem.IsWindows())
            {
                // A live toast was closed (including one excluded via WDA_EXCLUDEFROMCAPTURE, which still causes DWM
                // to flag DXGI_OUTDUPL_FRAME_INFO.ProtectedContentMaskedOut on that output until a post-close frame is
                // composed). NotificationWindow drained any pre-close warm DXGI frame before calling Close(); wait for
                // the next compositor tick (capped at 50 ms in case screens are off), one flush at a time.
                // Normal single captures never enter this branch (0 ms overhead).
                Task flush;
                lock (FlushSync)
                {
                    if (_pendingFlush == null || _pendingFlush.IsCompleted)
                    {
                        _pendingFlush = Task.Run(() => DwmFlush());
                    }

                    flush = _pendingFlush;
                }

                Task completed = await Task.WhenAny(flush, Task.Delay(50));
                toastClosedAndFlushed = completed == flush;
            }

            if (taskSettings.CaptureSettings.CaptureAutoHideDesktopIcons && !CaptureHelpers.IsActiveWindowFullscreen() && DesktopIconManager.AreDesktopIconsVisible())
            {
                DesktopIconManager.SetDesktopIconsVisibility(false);
                showDesktopIcons = true;
                wait = true;
            }

            if (autoHideForm && AllowAutoHideForm)
            {
                MainWindowIntegration.Hide();
                showMainForm = true;
                wait = true;
            }

            if (wait)
            {
                await Task.Delay(250);
            }

            if (toastClosedAndFlushed)
            {
                ShareX.ScreenCaptureLib.DxgiDesktopCapturer.NotifyExcludedWindowClosed();
            }

            TaskMetadata metadata = null;

            try
            {
                AllowAnnotation = true;
                long execStart = System.Diagnostics.Stopwatch.GetTimestamp();
                metadata = await ExecuteAsync(taskSettings);
                long execEnd = System.Diagnostics.Stopwatch.GetTimestamp();
                if (metadata != null)
                {
                    metadata.ExecuteStartTimestamp = execStart;
                    metadata.ExecuteEndTimestamp = execEnd;
                }
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex);
            }
            finally
            {
                if (OperatingSystem.IsWindows())
                {
                    ShareX.ScreenCaptureLib.DxgiColdPrestart.ReleaseUnclaimed();
                }

                if (showDesktopIcons)
                {
                    DesktopIconManager.SetDesktopIconsVisibility(true);
                }

                if (showMainForm)
                {
                    MainWindowIntegration.Activate();
                }

                bool startedTask = AfterCapture(metadata, taskSettings);
                if (!startedTask)
                {
                    IdleMemoryCoordinator.Schedule();
                }
            }
        }

        private bool AfterCapture(TaskMetadata metadata, TaskSettings taskSettings)
        {
            if (metadata != null && metadata.HasImagePayload)
            {
                if ((taskSettings.AfterCaptureJob & AfterCaptureTasks.AnnotateImage) != 0 && !AllowAnnotation)
                {
                    taskSettings.AfterCaptureJob &= ~AfterCaptureTasks.AnnotateImage;
                }

                if (taskSettings.ImageSettings.ImageEffectOnlyRegionCapture &&
                    GetType() != typeof(CaptureRegion) && GetType() != typeof(CaptureLastRegion) &&
                    GetType() != typeof(CaptureRegionTransparent))
                {
                    taskSettings.AfterCaptureJob &= ~AfterCaptureTasks.AddImageEffects;
                }

                UploadManager.RunImageTask(metadata, taskSettings);
                TaskHelpers.PlayNotificationSoundAsync(NotificationSound.Capture, taskSettings);
                return TaskManager.IsBusy;
            }

            metadata?.DisposeDirectRingPng();
            return false;
        }

        protected TaskMetadata CreateMetadata()
        {
            return CreateMetadata(NativeMethods.GetForegroundWindow(), Rectangle.Empty, null);
        }

        protected TaskMetadata CreateMetadata(IntPtr handle)
        {
            return CreateMetadata(handle, Rectangle.Empty, null);
        }

        protected TaskMetadata CreateMetadata(Rectangle insideRect)
        {
            return CreateMetadata(NativeMethods.GetForegroundWindow(), insideRect, "explorer");
        }

        protected TaskMetadata CreateMetadata(Rectangle insideRect, string ignoreProcess)
        {
            return CreateMetadata(NativeMethods.GetForegroundWindow(), insideRect, ignoreProcess);
        }

        protected TaskMetadata CreateMetadata(IntPtr handle, Rectangle insideRect, string ignoreProcess)
        {
            TaskMetadata metadata = new TaskMetadata();
            if (handle == IntPtr.Zero)
            {
                return metadata;
            }

            PopulateMetadata(metadata, handle, insideRect, ignoreProcess);
            return metadata;
        }

        protected static void PopulateMetadata(TaskMetadata metadata, IntPtr handle, Rectangle insideRect, string ignoreProcess)
        {
            if (metadata == null || handle == IntPtr.Zero)
            {
                return;
            }

            WindowInfo windowInfo = new WindowInfo(handle);

            // Check geometry containment first so multi-monitor fullscreen captures skip OpenProcess/QueryFullProcessImageName
            // whenever the foreground window does not span insideRect, and query ProcessName at most once when it does.
            if (insideRect.IsEmpty || windowInfo.Rectangle.Contains(insideRect))
            {
                string processName = windowInfo.ProcessName;
                if (ignoreProcess == null || !string.Equals(processName, ignoreProcess, StringComparison.OrdinalIgnoreCase))
                {
                    metadata.ProcessName = processName;
                    metadata.WindowTitle = windowInfo.Text;
                }
            }
        }
    }
}
