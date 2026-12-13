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

using Avalonia.Threading;
using ShareX.AvaloniaUI.Integration;
using ShareX.HelpersLib;
using System;
using System.Threading;
using System.Threading.Tasks;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX.ScreenCaptureLib;

public static class ScrollingCaptureWindowIntegration
{
    private sealed class ActiveFreshSession(ScrollingCaptureService service)
    {
        public ScrollingCaptureService Service { get; } = service;
    }

    private static ScrollingCaptureWindow? _window;
    private static ActiveFreshSession? _activeSession;
    private static int _activeSessionCount;
    private static int _windowCreatedCount;

    public static bool IsSessionActive => Volatile.Read(ref _activeSessionCount) > 0;

    public static void ShutdownEscapeHooks() => ScrollingCaptureManager.ShutdownEscapeHooks();

    internal static void NoteWindowCaptureStarted() => Interlocked.Increment(ref _activeSessionCount);
    internal static void NoteWindowCaptureEnded() => Interlocked.Decrement(ref _activeSessionCount);

    // Test seams (null in production).
    internal static Func<ScrollingCaptureOptions, RegionCaptureOptions?, ScrollingCaptureService>? CreateServiceOverride { get; set; }
    internal static bool HasOpenWindow => _window != null;
    internal static bool HasActiveSession => _activeSession != null;
    internal static ScrollingCaptureWindow? ActiveWindowForTesting => _window;
    internal static int WindowCreatedCount => _windowCreatedCount;

    internal static void ResetForTesting()
    {
        _window?.Close();
        _window = null;
        _activeSession?.Service.Dispose();
        _activeSession = null;
        Volatile.Write(ref _activeSessionCount, 0);
        _windowCreatedCount = 0;
        CreateServiceOverride = null;
    }

    public static Task StartStopAsync(
        ScrollingCaptureOptions options,
        Action<Bitmap>? uploadRequested = null,
        Action? playNotificationSound = null,
        RegionCaptureOptions? regionCaptureOptions = null,
        Action<Bitmap, Func<bool>, Action<ScrollingCaptureTiffSaveResult>?>? uploadWithSavedPathRequested = null,
        Func<Bitmap, Func<bool>, Task<ScrollingCaptureTiffSaveResult>>? saveTallTiffRequested = null,
        Action? onHeadlessSessionEnded = null)
    {
        AvaloniaBootstrapper.EnsureInitialized();
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (_window != null)
                {
                    if (_window.IsBusy || ReferenceEquals(_window.Options, options))
                    {
                        await _window.StartStopAsync();
                    }
                    else
                    {
                        ScrollingCaptureWindow previous = _window;
                        _window = null;
                        previous.Close();
                        await RunFreshCaptureSessionAsync(
                            options,
                            uploadRequested,
                            playNotificationSound,
                            regionCaptureOptions,
                            uploadWithSavedPathRequested,
                            saveTallTiffRequested,
                            onHeadlessSessionEnded);
                    }
                }
                else if (_activeSession != null)
                {
                    if (_activeSession.Service.IsCapturing)
                    {
                        DebugHelper.WriteLine("ScrollingCapture: Stopping capture via hotkey.");
                        _activeSession.Service.StopCapture();
                    }
                }
                else
                {
                    await RunFreshCaptureSessionAsync(
                        options,
                        uploadRequested,
                        playNotificationSound,
                        regionCaptureOptions,
                        uploadWithSavedPathRequested,
                        saveTallTiffRequested,
                        onHeadlessSessionEnded);
                }

                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });

        return completion.Task;
    }

    public static Task ShowOptionsAsync(
        ScrollingCaptureOptions options,
        Action<Bitmap>? uploadRequested = null,
        Action? playNotificationSound = null,
        RegionCaptureOptions? regionCaptureOptions = null,
        Action<Bitmap, Func<bool>, Action<ScrollingCaptureTiffSaveResult>?>? uploadWithSavedPathRequested = null,
        Func<Bitmap, Func<bool>, Task<ScrollingCaptureTiffSaveResult>>? saveTallTiffRequested = null,
        Action? onOptionsSaved = null)
    {
        AvaloniaBootstrapper.EnsureInitialized();
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_activeSession != null || _window?.IsBusy == true)
                {
                    completion.TrySetResult();
                    return;
                }

                if (_window != null && !ReferenceEquals(_window.Options, options))
                {
                    ScrollingCaptureWindow previous = _window;
                    _window = null;
                    previous.Close();
                }

                if (_window != null)
                {
                    _window.OptionsSavedCallback = onOptionsSaved;
                    _window.OpenOptionsOverlay();
                    if (_window.WindowState == Avalonia.Controls.WindowState.Minimized)
                    {
                        _window.WindowState = Avalonia.Controls.WindowState.Normal;
                    }
                    if (!_window.IsVisible)
                    {
                        _window.Show();
                    }
                    _window.Activate();
                }
                else
                {
                    ScrollingCaptureService service = CreateService(options, regionCaptureOptions);
                    ScrollingCaptureWindow window = CreateAndTrackWindow(
                        service,
                        uploadRequested,
                        playNotificationSound,
                        uploadWithSavedPathRequested,
                        saveTallTiffRequested,
                        openOptionsOnShow: true);
                    window.OptionsSavedCallback = onOptionsSaved;
                    window.Show();
                    window.Activate();
                }

                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });

        return completion.Task;
    }

    private static ScrollingCaptureService CreateService(ScrollingCaptureOptions options, RegionCaptureOptions? regionCaptureOptions)
    {
        return CreateServiceOverride != null
            ? CreateServiceOverride(options, regionCaptureOptions)
            : new ScrollingCaptureService(options, regionCaptureOptions);
    }

    private static ScrollingCaptureWindow CreateAndTrackWindow(
        ScrollingCaptureService service,
        Action<Bitmap>? uploadRequested,
        Action? playNotificationSound,
        Action<Bitmap, Func<bool>, Action<ScrollingCaptureTiffSaveResult>?>? uploadWithSavedPathRequested,
        Func<Bitmap, Func<bool>, Task<ScrollingCaptureTiffSaveResult>>? saveTallTiffRequested,
        bool openOptionsOnShow)
    {
        _windowCreatedCount++;
        ScrollingCaptureWindow window = new(
            service,
            uploadRequested,
            playNotificationSound,
            uploadWithSavedPathRequested,
            saveTallTiffRequested,
            autoStartCapture: false,
            openOptionsOnShow: openOptionsOnShow);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
            {
                _window = null;
            }
        };
        _window = window;
        return window;
    }

    private static async Task RunFreshCaptureSessionAsync(
        ScrollingCaptureOptions options,
        Action<Bitmap>? uploadRequested,
        Action? playNotificationSound,
        RegionCaptureOptions? regionCaptureOptions,
        Action<Bitmap, Func<bool>, Action<ScrollingCaptureTiffSaveResult>?>? uploadWithSavedPathRequested,
        Func<Bitmap, Func<bool>, Task<ScrollingCaptureTiffSaveResult>>? saveTallTiffRequested,
        Action? onHeadlessSessionEnded)
    {
        ScrollingCaptureService service = CreateService(options, regionCaptureOptions);
        ActiveFreshSession session = new(service);
        _activeSession = session;
        Interlocked.Increment(ref _activeSessionCount);
        bool activeSessionEnded = false;
        bool serviceTransferredToWindow = false;

        void EndActiveSession()
        {
            if (activeSessionEnded)
            {
                return;
            }
            activeSessionEnded = true;
            if (ReferenceEquals(_activeSession, session))
            {
                _activeSession = null;
            }
            Interlocked.Decrement(ref _activeSessionCount);
        }

        try
        {
            bool selected = false;
            Exception? error = null;
            ScrollingCaptureStatus status = ScrollingCaptureStatus.Failed;

            try
            {
                selected = await service.SelectWindowAsync();
                if (!selected)
                {
                    return;
                }

                status = await service.StartCaptureAsync();
            }
            catch (Exception ex)
            {
                error = ex;
                DebugHelper.WriteException(ex);
            }

            if (error == null && status == ScrollingCaptureStatus.Canceled)
            {
                return;
            }

            if (error == null)
            {
                playNotificationSound?.Invoke();
            }

            bool skipPreview = error == null
                && status != ScrollingCaptureStatus.Failed
                && service.Result != null
                && options.SkipPreviewWindow;

            if (skipPreview)
            {
                DispatchHeadlessAfterCapture(service.Result!, uploadRequested, uploadWithSavedPathRequested);
                return;
            }

            ScrollingCaptureWindow window = CreateAndTrackWindow(
                service,
                uploadRequested,
                playNotificationSound,
                uploadWithSavedPathRequested,
                saveTallTiffRequested,
                openOptionsOnShow: false);
            serviceTransferredToWindow = true;
            // Clear the active fresh session before showing the window or any modal error dialog.
            EndActiveSession();

            window.ShowCompletedCapture(status, error?.Message, runPostCaptureActions: error == null);
            window.Show();
            window.Activate();

            if (error != null)
            {
                error.ShowError();
            }
        }
        finally
        {
            EndActiveSession();

            if (!serviceTransferredToWindow)
            {
                service.Dispose();
                onHeadlessSessionEnded?.Invoke();
            }
        }
    }

    private static void DispatchHeadlessAfterCapture(
        Bitmap result,
        Action<Bitmap>? uploadRequested,
        Action<Bitmap, Func<bool>, Action<ScrollingCaptureTiffSaveResult>?>? uploadWithSavedPathRequested)
    {
        long generation = ScrollingCaptureWindow.NextCaptureGeneration();
        Bitmap copy = (Bitmap)result.Copy();
        try
        {
            if (uploadWithSavedPathRequested != null)
            {
                uploadWithSavedPathRequested.Invoke(copy, () => ScrollingCaptureWindow.CurrentGlobalCaptureGeneration == generation, null);
            }
            else if (uploadRequested != null)
            {
                uploadRequested.Invoke(copy);
            }
            else
            {
                copy.Dispose();
            }
        }
        catch (Exception ex)
        {
            copy.Dispose();
            DebugHelper.WriteException(ex, "ScrollingCapture: Failed to run after-capture tasks.");
        }
    }
}
