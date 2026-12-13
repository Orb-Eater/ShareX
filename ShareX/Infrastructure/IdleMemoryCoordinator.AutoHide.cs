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

#nullable enable

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ShareX.HelpersLib;
using ShareX.ImageEditor.Presentation.Views;
using ShareX.PhotoEditor.UI;
using ShareX.PixelEditor.UI;
using ShareX.ScreenCaptureLib;
using ShareX.ScreenCaptureLib.Presentation.RegionCapture;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX;

internal static partial class IdleMemoryCoordinator
{
    internal enum IdleWindowAutoHideAction
    {
        Skip,
        HideToTray,
        Close
    }

    internal static bool? AutoHideIdleWindowsOverride { get; set; }
    internal static int? AutoHideIdleWindowsDelayMillisecondsOverride { get; set; }
    internal static int AutoHiddenWindowCount => Volatile.Read(ref _autoHiddenWindowCount);
    internal static int AutoClosedWindowCount => Volatile.Read(ref _autoClosedWindowCount);

    private static long _autoHideTicket;
    private static int _autoHiddenWindowCount;
    private static int _autoClosedWindowCount;
    private static readonly FieldInfo? ScrollingWindowServiceField =
        typeof(ScrollingCaptureWindow).GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static void NotifyAutoHideSettingsChanged()
    {
        CancellationTokenSource? previous;
        lock (Sync)
        {
            previous = TakeAutoHideCtsLocked();
            _autoHideTicket = 0;
        }
        CancelQuietly(previous);
        QueueUnfocusedWindowCheck();
    }

    static partial void OnWindowActivityForAutoHide()
    {
        // Window activation already cancels _autoHideCtsField via CancelUnfocusedWindowMonitors.
    }

    static partial void ResetAutoHideForTesting()
    {
        AutoHideIdleWindowsOverride = null;
        AutoHideIdleWindowsDelayMillisecondsOverride = null;
        Volatile.Write(ref _autoHiddenWindowCount, 0);
        Volatile.Write(ref _autoClosedWindowCount, 0);
        lock (Sync)
        {
            _autoHideTicket = 0;
        }
    }

    static partial void EvaluateAutoHideTimerOnUi(long ticket)
    {
        if (!IsAutoHideEnabled())
        {
            CancellationTokenSource? previous;
            lock (Sync)
            {
                previous = TakeAutoHideCtsLocked();
                _autoHideTicket = 0;
            }
            CancelQuietly(previous);
            return;
        }

        if (!HasAnyAutoHideEligibleWindowOnUi())
        {
            return;
        }

        ArmAutoHideTimer(ticket, GetAutoHideDelayMilliseconds(), forceRearm: false);
    }

    private static bool IsAutoHideEnabled()
    {
        if (AutoHideIdleWindowsOverride is { } testVal)
        {
            return testVal;
        }

        try
        {
            return ApplicationState.Settings.AutoHideIdleWindows;
        }
        catch
        {
            return false;
        }
    }

    private static int GetAutoHideDelayMilliseconds()
    {
        if (AutoHideIdleWindowsDelayMillisecondsOverride is { } testDelay)
        {
            return Math.Max(0, testDelay);
        }

        int minutes = 5;
        try
        {
            minutes = Math.Clamp(ApplicationState.Settings.AutoHideIdleWindowsMinutes, 1, 1440);
        }
        catch
        {
        }

        return minutes * 60_000;
    }

    private static bool IsShowTrayEnabled()
    {
        try
        {
            return ApplicationState.Settings.ShowTray;
        }
        catch
        {
            return false;
        }
    }

    private static void ArmAutoHideTimer(long ticket, int delayMs, bool forceRearm)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource cts;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing ||
                ticket != Volatile.Read(ref _ticket))
            {
                return;
            }

            if (!forceRearm && _autoHideCtsField != null && _autoHideTicket == ticket)
            {
                return;
            }

            cts = new CancellationTokenSource();
            previous = _autoHideCtsField;
            _autoHideCtsField = cts;
            _autoHideTicket = ticket;
        }

        CancelQuietly(previous);
        _ = RunAutoHideIdleWindowsAsync(ticket, cts, delayMs);
    }

    private static async Task RunAutoHideIdleWindowsAsync(long ticket, CancellationTokenSource cts, int delayMs)
    {
        CancellationToken token = cts.Token;
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
            }

            if (token.IsCancellationRequested ||
                Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing ||
                ticket != Volatile.Read(ref _ticket))
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() => ExecuteAutoHideIdleWindowsOnUi(ticket, token));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Idle window auto-hide sweep failed.");
        }
        finally
        {
            lock (Sync)
            {
                if (ReferenceEquals(_autoHideCtsField, cts))
                {
                    _autoHideCtsField = null;
                    _autoHideTicket = 0;
                }
            }

            cts.Dispose();
        }
    }

    private static void ExecuteAutoHideIdleWindowsOnUi(long ticket, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();

        if (token.IsCancellationRequested ||
            Volatile.Read(ref _shutdown) != 0 ||
            ApplicationLifecycle.IsClosing ||
            ticket != Volatile.Read(ref _ticket) ||
            !IsAutoHideEnabled())
        {
            return;
        }

        if (AnyWindowActive() ||
            RegionCaptureIntegration.IsCaptureInFlight ||
            RegionCaptureIntegration.ActiveWindowCount > 0 ||
            TaskManager.IsBusy ||
            ScreenRecordManager.IsRecording)
        {
            return;
        }

        if (IsForegroundFullscreenForTidy())
        {
            ArmAutoHideTimer(ticket, Math.Max(0, TidyRetryDelayMilliseconds), forceRearm: true);
            return;
        }

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        List<Window> snapshot = desktop.Windows.ToList();
        bool showTray = IsShowTrayEnabled();
        int hiddenCount = 0;
        int closedCount = 0;

        Volatile.Write(ref _autoHideSweepInProgress, 1);
        try
        {
            foreach (Window window in snapshot)
            {
                if (token.IsCancellationRequested ||
                    Volatile.Read(ref _shutdown) != 0 ||
                    ApplicationLifecycle.IsClosing ||
                    AnyWindowActive() ||
                    TaskManager.IsBusy ||
                    RegionCaptureIntegration.IsCaptureInFlight)
                {
                    break;
                }

                IdleWindowAutoHideAction action = ClassifyWindowForAutoHide(window, snapshot, showTray);
                if (action == IdleWindowAutoHideAction.HideToTray && window is MainWindow mainWindow)
                {
                    try
                    {
                        mainWindow.HideToTray();
                        hiddenCount++;
                        Interlocked.Increment(ref _autoHiddenWindowCount);
                    }
                    catch (Exception ex)
                    {
                        DebugHelper.WriteException(ex, "Failed to auto-hide MainWindow to tray.");
                    }
                }
                else if (action == IdleWindowAutoHideAction.Close)
                {
                    try
                    {
                        window.Close();
                        closedCount++;
                        Interlocked.Increment(ref _autoClosedWindowCount);
                    }
                    catch (Exception ex)
                    {
                        DebugHelper.WriteException(ex, $"Failed to auto-close idle window {window.GetType().Name}.");
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _autoHideSweepInProgress, 0);
        }

        if (hiddenCount > 0 || closedCount > 0)
        {
            DebugHelper.WriteLine($"Idle window cleanup: hid {hiddenCount} main window(s) to tray, closed {closedCount} clean unfocused window(s).");
            Schedule();
        }
    }

    private static bool HasAnyAutoHideEligibleWindowOnUi()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        List<Window> snapshot = desktop.Windows.ToList();
        bool showTray = IsShowTrayEnabled();
        foreach (Window window in snapshot)
        {
            if (ClassifyWindowForAutoHide(window, snapshot, showTray) != IdleWindowAutoHideAction.Skip)
            {
                return true;
            }
        }

        return false;
    }

    internal static IdleWindowAutoHideAction ClassifyWindowForAutoHide(
        Window window,
        IReadOnlyList<Window> allWindows,
        bool showTray)
    {
        if (!window.IsVisible ||
            window.IsActive ||
            ReferenceEquals(window, _activeJanitorWindow) ||
            RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window))
        {
            return IdleWindowAutoHideAction.Skip;
        }

        // Skip modal dialogs, child windows owned by another window, owners of open child/modal windows, and disabled owners.
        if (window.Owner != null || window.OwnedWindows.Count > 0 || !window.IsEnabled)
        {
            return IdleWindowAutoHideAction.Skip;
        }

        for (int i = 0; i < allWindows.Count; i++)
        {
            Window other = allWindows[i];
            if (!ReferenceEquals(other, window) && other.IsVisible && ReferenceEquals(other.Owner, window))
            {
                return IdleWindowAutoHideAction.Skip;
            }
        }

        string typeName = window.GetType().Name;

        // Always keep pinned images, active capture/recording/persistent overlays, and modal/confirmation dialogs open.
        if (IsProtectedFromAutoHide(typeName))
        {
            return IdleWindowAutoHideAction.Skip;
        }

        if (window is EditorWindow editorWindow)
        {
            return editorWindow.HasUnsavedChanges ? IdleWindowAutoHideAction.Skip : IdleWindowAutoHideAction.Close;
        }

        if (window is PhotoEditorWindow photoEditorWindow)
        {
            return photoEditorWindow.HasUnsavedChanges ? IdleWindowAutoHideAction.Skip : IdleWindowAutoHideAction.Close;
        }

        if (window is PixelEditorWindow pixelEditorWindow)
        {
            return pixelEditorWindow.HasUnsavedChanges ? IdleWindowAutoHideAction.Skip : IdleWindowAutoHideAction.Close;
        }

        if (window is ScrollingCaptureWindow scrollingWindow && IsScrollingCaptureWindowActive(scrollingWindow))
        {
            return IdleWindowAutoHideAction.Skip;
        }

        if (window is MainWindow)
        {
            return showTray ? IdleWindowAutoHideAction.HideToTray : IdleWindowAutoHideAction.Skip;
        }

        return IdleWindowAutoHideAction.Close;
    }

    private static bool IsProtectedFromAutoHide(string windowTypeName) => windowTypeName is
        // Pinned images & persistent floating toolbars / drop / auto-capture windows
        "PinToScreenWindow" or
        "ActionsToolbarWindow" or
        "DragDropUploadWindow" or
        "AutoCaptureWindow" or
        // Active capture & recording overlays
        "RegionCaptureWindow" or
        "RegionCaptureTransparentWindow" or
        "ScrollingCaptureRegionWindow" or
        "ScreenRecordWindow" or
        "ScreenRecorderBarWindow" or
        "ScreenColorPickerWindow" or
        "RulerWindow" or
        "NotificationWindow" or
        // Modal, confirmation, auth, downloader, and interactive prompt dialogs
        "MessageBoxWindow" or
        "InputBoxWindow" or
        "ErrorWindow" or
        "FileExistWindow" or
        "IconPackPromptWindow" or
        "LargeFileUploadWarningWindow" or
        "MultiUploadConfirmationWindow" or
        "UpdateMessageWindow" or
        "DownloaderWindow" or
        "OAuthListenerWindow" or
        "ImageEffectsConfirmationWindow" or
        "AfterCaptureWindow" or
        "BeforeUploadWindow" or
        "QuickTaskMenuEditorWindow" or
        "ActionsToolbarEditorWindow" or
        "StartScreenWindow";

    private static bool IsScrollingCaptureWindowActive(ScrollingCaptureWindow window)
    {
        try
        {
            if (ScrollingWindowServiceField?.GetValue(window) is ScrollingCaptureService service)
            {
                return service.IsCapturing;
            }
        }
        catch
        {
        }

        return false;
    }
}
