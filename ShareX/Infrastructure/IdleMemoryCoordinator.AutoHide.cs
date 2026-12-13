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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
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
    private static bool _autoHideFullscreenSeen;
    private static long? _autoHideFullscreenGoneAt;
    private static int _autoHiddenWindowCount;
    private static int _autoClosedWindowCount;

    private static readonly FieldInfo? ScrollingWindowServiceField =
        typeof(ScrollingCaptureWindow).GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ScrollingWindowCaptureOpField =
        typeof(ScrollingCaptureWindow).GetField("_captureOperation", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly string[] BusyBoolPropertyNames =
        ["IsBusy", "IsEncoding", "IsWorking", "IsProcessing", "IsRunning", "IsMonitoring", "IsPlaying", "IsLoading", "IsSaving"];
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> BusyBoolPropertyCache = new();

    internal static void NotifyAutoHideSettingsChanged()
    {
        CancellationTokenSource? previous;
        lock (Sync)
        {
            previous = TakeAutoHideCtsLocked();
            _autoHideTicket = 0;
            _autoHideFullscreenSeen = false;
            _autoHideFullscreenGoneAt = null;
        }
        CancelQuietly(previous);
        QueueUnfocusedWindowCheck();
    }

    static partial void OnWindowActivityForAutoHide()
    {
        lock (Sync)
        {
            _autoHideFullscreenSeen = false;
            _autoHideFullscreenGoneAt = null;
        }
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
            _autoHideFullscreenSeen = false;
            _autoHideFullscreenGoneAt = null;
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
                _autoHideFullscreenSeen = false;
                _autoHideFullscreenGoneAt = null;
            }
            CancelQuietly(previous);
            return;
        }

        if (!HasAnyAutoHideEligibleWindowOnUi())
        {
            return;
        }

        ArmAutoHideTimer(ticket, GetAutoHideDelayMilliseconds(), resetFullscreenState: true);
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

    private static void ArmAutoHideTimer(long ticket, int delayMs, bool resetFullscreenState)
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

            if (resetFullscreenState && _autoHideCtsField != null && _autoHideTicket == ticket)
            {
                return;
            }

            if (resetFullscreenState)
            {
                _autoHideFullscreenSeen = false;
                _autoHideFullscreenGoneAt = null;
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
            lock (Sync)
            {
                if (ticket == Volatile.Read(ref _ticket))
                {
                    _autoHideFullscreenSeen = true;
                    _autoHideFullscreenGoneAt = null;
                }
            }

            ArmAutoHideTimer(ticket, Math.Max(0, TidyRetryDelayMilliseconds), resetFullscreenState: false);
            return;
        }

        long settleLeftMs = AutoHideFullscreenSettleLeftMilliseconds(ticket);
        if (settleLeftMs > 0)
        {
            ArmAutoHideTimer(
                ticket,
                (int)Math.Min(settleLeftMs, Math.Max(1, FullscreenSettleCheckMilliseconds)),
                resetFullscreenState: false);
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
                    ticket != Volatile.Read(ref _ticket) ||
                    Volatile.Read(ref _shutdown) != 0 ||
                    ApplicationLifecycle.IsClosing ||
                    AnyWindowActive() ||
                    TaskManager.IsBusy ||
                    RegionCaptureIntegration.IsCaptureInFlight ||
                    RegionCaptureIntegration.ActiveWindowCount > 0 ||
                    ScreenRecordManager.IsRecording)
                {
                    break;
                }

                IdleWindowAutoHideAction action = ClassifyWindowForAutoHide(window, desktop.Windows, showTray);
                if (action == IdleWindowAutoHideAction.HideToTray && window is MainWindow mainWindow)
                {
                    try
                    {
                        mainWindow.HideToTray();
                        if (!mainWindow.IsVisible)
                        {
                            hiddenCount++;
                            Interlocked.Increment(ref _autoHiddenWindowCount);
                        }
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
                        if (!window.IsVisible)
                        {
                            closedCount++;
                            Interlocked.Increment(ref _autoClosedWindowCount);
                        }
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

    private static long AutoHideFullscreenSettleLeftMilliseconds(long ticket)
    {
        lock (Sync)
        {
            if (ticket != Volatile.Read(ref _ticket) || !_autoHideFullscreenSeen)
            {
                return 0;
            }

            long now = Environment.TickCount64;
            _autoHideFullscreenGoneAt ??= now;
            long left = FullscreenSettleMilliseconds - (now - _autoHideFullscreenGoneAt.Value);
            return left > 0 ? left : 0;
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

        // Native Win32 modals (file/folder pickers, print dialogs, native message boxes) disable the owner HWND
        // without changing Avalonia's managed IsEnabled or OwnedWindows.
        if (OperatingSystem.IsWindows())
        {
            IntPtr hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (hwnd != IntPtr.Zero && !IsWindowEnabledNative(hwnd))
            {
                return IdleWindowAutoHideAction.Skip;
            }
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

        // Always keep pinned images, active capture/recording/persistent overlays, and modal/confirmation/prompt dialogs open.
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

        // Skip any tool window currently running a background operation (e.g. FFmpeg encoding/converting/trimming).
        if (IsWindowOrViewModelBusy(window))
        {
            return IdleWindowAutoHideAction.Skip;
        }

        return IdleWindowAutoHideAction.Close;
    }

    private static bool IsProtectedFromAutoHide(string windowTypeName) => windowTypeName is
        // Pinned images & persistent floating toolbars / drop / auto-capture windows
        "PinToScreenWindow" or
        "ActionsToolbarWindow" or
        "DragDropUploadWindow" or
        "AutoCaptureWindow" or
        // Active capture & recording overlays and screen measurement tools
        "RegionCaptureWindow" or
        "RegionCaptureTransparentWindow" or
        "ScrollingCaptureRegionWindow" or
        "ScreenRecordWindow" or
        "ScreenRecorderBarWindow" or
        "ScreenColorPickerWindow" or
        "RulerWindow" or
        "ClassicRulerWindow" or
        "NotificationWindow" or
        // Modal, confirmation, auth, downloader, upload-input, print, and interactive prompt dialogs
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
        "TextUploadWindow" or
        "URLUploadWindow" or
        "ShortenURLWindow" or
        "ClipboardUploadWindow" or
        "EmailWindow" or
        "PrintWindow" or
        "PrintPreviewWindow" or
        "ParserSelectWindow" or
        "YouTubeVideoOptionsWindow" or
        "QuickTaskMenuEditorWindow" or
        "ActionsToolbarEditorWindow" or
        "StartScreenWindow";

    private static bool IsScrollingCaptureWindowActive(ScrollingCaptureWindow window)
    {
        try
        {
            if (ScrollingWindowCaptureOpField?.GetValue(window) is true)
            {
                return true;
            }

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

    private static bool IsWindowOrViewModelBusy(Window window)
    {
        return HasActiveBusyFlag(window) || (window.DataContext != null && HasActiveBusyFlag(window.DataContext));
    }

    private static bool HasActiveBusyFlag(object target)
    {
        PropertyInfo[] props = BusyBoolPropertyCache.GetOrAdd(target.GetType(), static t =>
            BusyBoolPropertyNames
                .Select(name => t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                .Where(p => p != null && p.PropertyType == typeof(bool) && p.GetIndexParameters().Length == 0)
                .Cast<PropertyInfo>()
                .ToArray());

        for (int i = 0; i < props.Length; i++)
        {
            try
            {
                if (props[i].GetValue(target) is true)
                {
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    [DllImport("user32.dll", EntryPoint = "IsWindowEnabled")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabledNative(IntPtr hWnd);
}
