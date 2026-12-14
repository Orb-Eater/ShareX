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
    private static int _autoHiddenWindowCount;
    private static int _autoClosedWindowCount;

    private static readonly FieldInfo? ScrollingWindowServiceField =
        typeof(ScrollingCaptureWindow).GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ScrollingWindowCaptureOpField =
        typeof(ScrollingCaptureWindow).GetField("_captureOperation", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ScrollingWindowTiffSaveField =
        typeof(ScrollingCaptureWindow).GetField("_savingTiffGeneration", BindingFlags.Instance | BindingFlags.NonPublic);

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
        }
        CancelQuietly(previous);
        QueueUnfocusedWindowCheck();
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

        ArmAutoHideTimer(ticket, GetAutoHideDelayMilliseconds(), keepIfArmed: true);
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

    private static void ArmAutoHideTimer(long ticket, int delayMs, bool keepIfArmed)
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

            if (keepIfArmed && _autoHideCtsField != null && _autoHideTicket == ticket)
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
            // The last FullscreenSettleMilliseconds before the sweep are watched (a look at the settle check's spacing, or the
            // retry delay while one is in front, written to the fullscreen watch), so a game that began and ended while
            // this timer slept, with no other wait looking (the window release already paged out), still holds the sweep
            // for the settle after it. The sweep itself comes after the same delay as before.
            int observeMs = Math.Min(Math.Max(0, delayMs), Math.Max(0, FullscreenSettleMilliseconds));
            if (delayMs - observeMs > 0)
            {
                await Task.Delay(delayMs - observeMs, token).ConfigureAwait(false);
            }

            long observeUntil = Environment.TickCount64 + observeMs;
            while (true)
            {
                if (token.IsCancellationRequested ||
                    Volatile.Read(ref _shutdown) != 0 ||
                    ApplicationLifecycle.IsClosing ||
                    ticket != Volatile.Read(ref _ticket))
                {
                    return;
                }

                IsHeldByFullscreenWatch(ticket, writeLine: true, out bool inFront, out _);
                long leftMs = observeUntil - Environment.TickCount64;
                if (leftMs <= 0)
                {
                    break;
                }

                int nextLookMs = inFront ? Math.Max(1, TidyRetryDelayMilliseconds) : Math.Max(1, FullscreenSettleCheckMilliseconds);
                await Task.Delay((int)Math.Min(leftMs, nextLookMs), token).ConfigureAwait(false);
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

        if (AnyWindowActive() || IsBusyForWindowWatch())
        {
            return;
        }

        // The mouse highlighter is on (the idle release holds back for it too): look again later.
        if (ShareX.Tools.MouseHighlighterManager.IsManuallyActive)
        {
            ArmAutoHideTimer(ticket, Math.Max(0, TidyRetryDelayMilliseconds), keepIfArmed: false);
            return;
        }

        // The deferred release holds its page-out (or tidy) back for a fullscreen window: closing windows and starting a
        // new release now would end that wait. Its end queues the window check again, which keeps this timer.
        bool deferredReleaseWaits;
        lock (Sync)
        {
            deferredReleaseWaits = Volatile.Read(ref _tidyDeferred) && _fullscreenSeenInDeferral;
        }

        if (deferredReleaseWaits)
        {
            ArmAutoHideTimer(ticket, Math.Max(0, TidyRetryDelayMilliseconds), keepIfArmed: false);
            return;
        }

        // Nothing is hidden or closed while a fullscreen window is in front, or until none has been for the settle time
        // (seen by this sweep, while it slept or now, or by any other wait in this idle period).
        if (IsHeldByFullscreenWatch(ticket, writeLine: true, out bool inFront, out long settleLeftMs))
        {
            ArmAutoHideTimer(ticket, NextFullscreenWatchLookMilliseconds(inFront, settleLeftMs), keepIfArmed: false);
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
        bool fullscreenCameInFront = false;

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
                    IsBusyForWindowWatch())
                {
                    break;
                }

                // A fullscreen window that came in front during the sweep: nothing more is hidden or closed.
                if (IsForegroundFullscreenForTidy())
                {
                    NoteFullscreenWatchInFront(ticket, writeLine: true);
                    fullscreenCameInFront = true;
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
            ScheduleAfterSweep(ticket);
        }
        else if (fullscreenCameInFront)
        {
            ArmAutoHideTimer(ticket, Math.Max(1, TidyRetryDelayMilliseconds), keepIfArmed: false);
        }
        else if (!IsHeldByFullscreenWatch(ticket) && !IsOtherWaitHolding(ticket))
        {
            // A context loss held for a fullscreen window (see OnCompositorContextDisposed): the settle is over, so a new
            // idle release sweeps for it. Not while another wait holds this idle period (ScheduleAfterSweep): a deferred
            // release sweeps for the loss itself, and the window release calls ScheduleForHeldContextLoss when it runs.
            ScheduleForHeldContextLoss(ticket);
        }
    }

    // A deferred release of this idle period waits (for a mouse hook, say), or the release while windows stay open waits for
    // a mouse hook to go. (A stale ticket counts as held: the sweep starts nothing for an idle period that is over.)
    private static bool IsOtherWaitHolding(long ticket)
    {
        lock (Sync)
        {
            return ticket != Volatile.Read(ref _ticket) ||
                Volatile.Read(ref _tidyDeferred) ||
                IsWindowReleaseHeldByMouseHookLocked(ticket);
        }
    }

    // The release after a sweep that hid or closed windows. It ends, replaces or shortens no wait another path holds: while a
    // deferred release of this idle period waits (for a mouse hook, say), while the release while windows stay open waits
    // for a mouse hook to go, or while a fullscreen window came in front or its settle runs (a window that came in front
    // during the sweep), the release is owed instead and starts once that wait is over (OweReleaseAfterWait).
    private static void ScheduleAfterSweep(long ticket)
    {
        bool otherWaitHolds;
        lock (Sync)
        {
            if (ticket != Volatile.Read(ref _ticket))
            {
                return;
            }

            otherWaitHolds = Volatile.Read(ref _tidyDeferred) || IsWindowReleaseHeldByMouseHookLocked(ticket);
        }

        if (otherWaitHolds || IsHeldByFullscreenWatch(ticket))
        {
            OweReleaseAfterWait(ticket);
        }
        else
        {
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
            RegionCaptureIntegration.IsParkedOrMaintenanceWindow(window) ||
            IsHelperWindow(window))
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

        // A running capture, its options open (edits there are kept only on Save), a finished capture that may not be
        // uploaded, copied or saved yet (closing the window disposes it; only with auto-upload on was it handed on when it
        // was shown), or its tall-TIFF save still running.
        if (window is ScrollingCaptureWindow scrollingWindow &&
            (IsScrollingCaptureWindowActive(scrollingWindow) ||
             scrollingWindow.IsOptionsOverlayOpen ||
             HoldsScrollingCaptureResult(scrollingWindow) ||
             IsScrollingCaptureTiffSaveRunning(scrollingWindow)))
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

        // Skip a settings or tool window holding what the user entered and closing would lose (an in-window editor open,
        // a hotkey being recorded, frames or images added, a trim selection made, edited OCR text, QR code text).
        if (HasUserInputToLose(window))
        {
            return IdleWindowAutoHideAction.Skip;
        }

        return IdleWindowAutoHideAction.Close;
    }

    private static bool HoldsScrollingCaptureResult(ScrollingCaptureWindow window)
    {
        try
        {
            return window.Service.Result != null && !window.Options.AutoUpload;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsScrollingCaptureTiffSaveRunning(ScrollingCaptureWindow window)
    {
        try
        {
            return ScrollingWindowTiffSaveField?.GetValue(window) is long generation && generation != -1;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasUserInputToLose(Window window)
    {
        try
        {
            return window switch
            {
                ApplicationSettingsWindow settings => settings.HasOpenEditor,
                TaskSettingsWindow taskSettings => taskSettings.HasOpenEditor,
                HotkeySettingsWindow hotkeys => hotkeys.HasPendingEdit,
                _ => window.DataContext switch
                {
                    ShareX.Tools.AnimatedGifMakerViewModel gifMaker => gifMaker.HasImages,
                    ShareX.Tools.AnimatedGifTrimmerViewModel gifTrimmer => gifTrimmer.CanTrim,
                    ShareX.Tools.VideoTrimmerViewModel videoTrimmer => videoTrimmer.CanTrim,
                    ShareX.Tools.OCRViewModel ocr => ocr.HasUserEdits,
                    // The image tools hold a list of images the user built.
                    ShareX.Tools.ImageCombinerViewModel combiner => combiner.HasImages,
                    ShareX.Tools.ImageConverterViewModel converter => converter.HasImages,
                    ShareX.Tools.ImageResizerViewModel resizer => resizer.HasImages,
                    ShareX.Tools.ImageThumbnailerViewModel thumbnailer => thumbnailer.HasImages,
                    ShareX.Tools.ImageWatermarkViewModel watermark => watermark.HasImages,
                    // Typed text (or text filled in for the user: kept too, the safe side).
                    ShareX.Tools.QRCodeViewModel qrCode => !string.IsNullOrEmpty(qrCode.Text),
                    // A result held only in this window: the image waiting for Save, the AI answer (a paid request), the
                    // index, and a custom uploader's test upload running or its result shown.
                    ShareX.Tools.BackgroundRemoverViewModel backgroundRemover => backgroundRemover.HasProcessedImage,
                    ShareX.Tools.AnalyzeImageViewModel analyzeImage => analyzeImage.HasResult,
                    ShareX.Tools.DirectoryIndexerViewModel indexer => indexer.HasSource,
                    CustomUploaderSettingsViewModel customUploader => customUploader.IsTesting || customUploader.LastResult != null,
                    _ => false
                }
            };
        }
        catch
        {
            // When in doubt, keep the window.
            return true;
        }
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
