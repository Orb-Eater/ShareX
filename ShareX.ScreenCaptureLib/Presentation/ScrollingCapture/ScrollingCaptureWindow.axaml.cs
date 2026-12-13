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
using Avalonia.Input;
using Avalonia.Media;
using ShareX.AvaloniaUI.Imaging;
using ShareX.AvaloniaUI.Theming;
using ShareX.HelpersLib;
using ShareX.Icons;
using ShareX.ScreenCaptureLib.Presentation.RegionCapture;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;
using DrawingBitmap = SkiaSharp.SKBitmap;

namespace ShareX.ScreenCaptureLib;

public partial class ScrollingCaptureWindow : Window
{
    private static readonly Cursor PanCursor = new(StandardCursorType.SizeAll);

    private static long _globalCaptureGeneration;

    private readonly ScrollingCaptureService _service;
    private readonly Action<DrawingBitmap>? _uploadRequested;
    private readonly Action<DrawingBitmap, Func<bool>, Action<ScrollingCaptureTiffSaveResult>?>? _uploadWithSavedPathRequested;
    private readonly Func<DrawingBitmap, Func<bool>, Task<ScrollingCaptureTiffSaveResult>>? _saveTallTiffRequested;
    private readonly Action? _playNotificationSound;
    private AvaloniaBitmap? _previewBitmap;
    private bool _captureOperation;
    private bool _closeRequested;
    private bool _isClosed;
    private long _captureGeneration = Interlocked.Increment(ref _globalCaptureGeneration);
    private string? _savedTiffPath;
    private Task<ScrollingCaptureTiffSaveResult>? _pendingTiffSaveTask;
    private long _savingTiffGeneration = -1;
    private bool _isPanning;
    private Point _panStart;
    private Vector _panStartOffset;
    private readonly bool _autoStartCapture;
    private readonly bool _openOptionsOnShow;

    internal static long NextCaptureGeneration() => Interlocked.Increment(ref _globalCaptureGeneration);
    internal static long CurrentGlobalCaptureGeneration => Volatile.Read(ref _globalCaptureGeneration);
    internal ScrollingCaptureService Service => _service;
    internal ScrollingCaptureOptions Options => _service.Options;
    internal bool IsBusy => _captureOperation || _service.IsCapturing;
    internal Action? OptionsSavedCallback { get; set; }
    internal bool IsOptionsOverlayOpen => OptionsOverlay.IsVisible;
    internal bool SkipPreviewWindowChecked
    {
        get => SkipPreviewWindowInput.IsChecked == true;
        set => SkipPreviewWindowInput.IsChecked = value;
    }

    public ScrollingCaptureWindow()
        : this(new ScrollingCaptureOptions(), null, null, null, null, null)
    {
    }

    public ScrollingCaptureWindow(
        ScrollingCaptureOptions options,
        Action<DrawingBitmap>? uploadRequested,
        Action? playNotificationSound,
        RegionCaptureOptions? regionCaptureOptions)
        : this(options, uploadRequested, playNotificationSound, regionCaptureOptions, null, null)
    {
    }

    public ScrollingCaptureWindow(
        ScrollingCaptureOptions options,
        Action<DrawingBitmap>? uploadRequested,
        Action? playNotificationSound,
        RegionCaptureOptions? regionCaptureOptions,
        Action<DrawingBitmap, Func<bool>, Action<ScrollingCaptureTiffSaveResult>?>? uploadWithSavedPathRequested,
        Func<DrawingBitmap, Func<bool>, Task<ScrollingCaptureTiffSaveResult>>? saveTallTiffRequested)
        : this(
            new ScrollingCaptureService(options, regionCaptureOptions),
            uploadRequested,
            playNotificationSound,
            uploadWithSavedPathRequested,
            saveTallTiffRequested,
            autoStartCapture: true,
            openOptionsOnShow: false)
    {
    }

    internal ScrollingCaptureWindow(
        ScrollingCaptureService service,
        Action<DrawingBitmap>? uploadRequested,
        Action? playNotificationSound,
        Action<DrawingBitmap, Func<bool>, Action<ScrollingCaptureTiffSaveResult>?>? uploadWithSavedPathRequested,
        Func<DrawingBitmap, Func<bool>, Task<ScrollingCaptureTiffSaveResult>>? saveTallTiffRequested,
        bool autoStartCapture,
        bool openOptionsOnShow = false)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _uploadRequested = uploadRequested;
        _uploadWithSavedPathRequested = uploadWithSavedPathRequested;
        _saveTallTiffRequested = saveTallTiffRequested;
        _playNotificationSound = playNotificationSound;
        _autoStartCapture = autoStartCapture;
        _openOptionsOnShow = openOptionsOnShow;

        InitializeComponent();
        if (ShareX.AvaloniaUI.Integration.SimHarnessGuard.IsActive)
        {
            ShareX.AvaloniaUI.Integration.SimHarnessGuard.ApplyCloakedWindowGuards(this);
        }
        RequestedThemeVariant = ThemeManager.GetCurrentTheme();
        ScrollMethodInput.ItemsSource = Helpers.GetLocalizedEnumDescriptions<ScrollMethod>();
        WheelInputModeInput.ItemsSource = Helpers.GetLocalizedEnumDescriptions<ScrollingWheelInputMode>();

        if (_autoStartCapture)
        {
            WindowState = Avalonia.Controls.WindowState.Minimized;
        }

        if (_openOptionsOnShow)
        {
            OpenOptionsOverlay();
        }

        KeyDown += OnWindowKeyDown;
        Opened += OnOpened;
        Activated += OnActivated;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    internal void OpenOptionsOverlay()
    {
        LoadOptions();
        OptionsOverlay.IsVisible = true;
    }

    internal void ShowCompletedCapture(ScrollingCaptureStatus status, string? errorMessage = null, bool runPostCaptureActions = true)
    {
        SetCaptureControlsEnabled(true);
        ResultSizeText.Text = string.Empty;
        ResetPreview();

        if (!string.IsNullOrEmpty(errorMessage))
        {
            SetStatus(ScrollingCaptureStatus.Failed);
            StatusText.Text = errorMessage;
        }
        else
        {
            SetStatus(status);
        }

        LoadImage(_service.Result);

        if (runPostCaptureActions)
        {
            if (_service.Options.AutoUpload)
            {
                UploadResult();
            }
            else if (_service.Result != null &&
                _service.Options.ShouldAutoSaveAsTiff(_service.Result.Width, _service.Result.Height) &&
                _saveTallTiffRequested != null)
            {
                _ = SaveAndCopyTallTiffAsync();
            }
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && OptionsOverlay.IsVisible)
        {
            OptionsOverlay.IsVisible = false;
            e.Handled = true;
        }
    }

    public async Task StartStopAsync()
    {
        if (_service.IsCapturing)
        {
            DebugHelper.WriteLine("ScrollingCapture: Stopping capture via hotkey or Capture button.");
            StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Stopping_capture;
            _service.StopCapture();
            return;
        }

        if (!_captureOperation)
        {
            await SelectWindowAsync();
        }
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        Opened -= OnOpened;
        if (_autoStartCapture)
        {
            await StartStopAsync();
        }
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        if (_service.IsCapturing)
        {
            DebugHelper.WriteLine("ScrollingCapture: Stopping capture because ScrollingCaptureWindow was activated.");
            StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Stopping_capture;
            _service.StopCapture();
        }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_service.IsCapturing)
        {
            DebugHelper.WriteLine("ScrollingCapture: Stopping capture because ScrollingCaptureWindow is closing.");
            _closeRequested = true;
            _service.StopCapture();
            e.Cancel = true;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _previewBitmap?.Dispose();
        _service.Dispose();
    }

    private async Task SelectWindowAsync()
    {
        _captureOperation = true;
        ScrollingCaptureWindowIntegration.NoteWindowCaptureStarted();

        try
        {
            OptionsOverlay.IsVisible = false;
            WindowState = Avalonia.Controls.WindowState.Minimized;

            int canceledDuringDelay = 0;
            using (CancellationTokenSource delayCts = new())
            {
                ScrollingCaptureManager.EscapeHookHandle? delayEscapeHook = ScrollingCaptureManager.StartEscapeHookInternal(() =>
                {
                    Interlocked.Exchange(ref canceledDuringDelay, 1);
                    try { delayCts.Cancel(); } catch (ObjectDisposedException) { }
                });
                try
                {
                    await Task.Delay(250, delayCts.Token);
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    // Disarm before reading canceledDuringDelay so an Escape right at the 250 ms boundary cannot be dropped.
                    delayEscapeHook?.Disarm();
                    ScrollingCaptureManager.StopEscapeHookInternal(delayEscapeHook, triggeredByEscape: Volatile.Read(ref canceledDuringDelay) != 0);
                }
            }

            if (Volatile.Read(ref canceledDuringDelay) != 0 || _isClosed)
            {
                if (!_isClosed)
                {
                    Close();
                }
                return;
            }

            if (await _service.SelectWindowAsync())
            {
                if (_isClosed)
                {
                    return;
                }

                await CaptureSelectedWindowAsync();
            }
            else
            {
                if (!_isClosed)
                {
                    Close();
                }
            }
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex);
            if (!_isClosed)
            {
                SetStatus(ScrollingCaptureStatus.Failed);
                StatusText.Text = ex.Message;
                RestoreAndActivate();
            }
            ex.ShowError();
        }
        finally
        {
            _captureOperation = false;
            ScrollingCaptureWindowIntegration.NoteWindowCaptureEnded();
        }
    }

    private async Task CaptureSelectedWindowAsync()
    {
        SetCaptureControlsEnabled(false);
        ResultSizeText.Text = string.Empty;
        ResetPreview();
        StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Capturing;
        StatusIcon.Icon = AppIcons.Loading;
        StatusIcon.Foreground = Brushes.DodgerBlue;

        ScrollingCaptureStatus status = ScrollingCaptureStatus.Failed;
        bool hadException = false;
        try
        {
            status = await _service.StartCaptureAsync();
            if (status != ScrollingCaptureStatus.Canceled && !_isClosed)
            {
                SetStatus(status);
                _playNotificationSound?.Invoke();
            }
        }
        catch (Exception ex)
        {
            hadException = true;
            DebugHelper.WriteException(ex);
            if (!_isClosed)
            {
                SetStatus(ScrollingCaptureStatus.Failed);
                StatusText.Text = ex.Message;
            }
            ex.ShowError();
        }

        if (_isClosed)
        {
            return;
        }

        if (status == ScrollingCaptureStatus.Canceled && !hadException)
        {
            Close();
            return;
        }

        bool skipPreview = !hadException
            && status != ScrollingCaptureStatus.Failed
            && _service.Result != null
            && _service.Options.SkipPreviewWindow;

        if (skipPreview)
        {
            UploadResult();
            if (!_isClosed)
            {
                Close();
            }
            return;
        }

        SetCaptureControlsEnabled(true);
        LoadImage(_service.Result);
        RestoreAndActivate();

        if (_service.Options.AutoUpload)
        {
            UploadResult();
        }
        else if (_service.Result != null &&
            _service.Options.ShouldAutoSaveAsTiff(_service.Result.Width, _service.Result.Height) &&
            _saveTallTiffRequested != null)
        {
            _ = SaveAndCopyTallTiffAsync();
        }

        if (_closeRequested)
        {
            Close();
        }
    }

    private void SetCaptureControlsEnabled(bool enabled)
    {
        CaptureButton.IsEnabled = enabled;
        OptionsButton.IsEnabled = enabled;
        UploadButton.IsEnabled = enabled && _service.Result != null;
        CopyButton.IsEnabled = enabled && _service.Result != null;
    }

    private void SetStatus(ScrollingCaptureStatus status)
    {
        switch (status)
        {
            case ScrollingCaptureStatus.Failed:
                StatusIcon.Icon = AppIcons.CircleX;
                StatusIcon.Foreground = Brushes.IndianRed;
                StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Capture_failed;
                break;
            case ScrollingCaptureStatus.PartiallySuccessful:
                StatusIcon.Icon = AppIcons.Warning;
                StatusIcon.Foreground = Brushes.Goldenrod;
                StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Capture_partially_successful;
                break;
            case ScrollingCaptureStatus.Successful:
                StatusIcon.Icon = AppIcons.CircleCheck;
                StatusIcon.Foreground = Brushes.MediumSeaGreen;
                StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Capture_successful;
                break;
            case ScrollingCaptureStatus.Canceled:
                StatusIcon.Icon = AppIcons.CircleX;
                StatusIcon.Foreground = Brushes.Gray;
                StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Capture_cancelled;
                break;
        }
    }

    private const int MaxPreviewDimension = 16384;

    private void LoadImage(DrawingBitmap? bitmap)
    {
        if (bitmap == null)
        {
            return;
        }

        ResultSizeText.Text = $"{bitmap.Width}x{bitmap.Height}";
        UploadButton.IsEnabled = true;
        CopyButton.IsEnabled = true;

        try
        {
            // Keep full-resolution _service.Result for Upload/Save/Copy, while capping only the GPU preview texture at 16384px.
            AvaloniaBitmap preview = bitmap.Width > MaxPreviewDimension || bitmap.Height > MaxPreviewDimension
                ? BitmapConversionHelpers.CreatePreview(bitmap, new PixelSize(MaxPreviewDimension, MaxPreviewDimension), smooth: false)
                : BitmapConversionHelpers.ToAvaloniBitmap(bitmap);

            _previewBitmap?.Dispose();
            _previewBitmap = preview;
            PreviewImage.Source = preview;
            PreviewScrollViewer.Offset = default;
            EmptyState.IsVisible = false;
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "ScrollingCapture: Failed to render preview image.");
        }
    }

    private void ResetPreview()
    {
        Volatile.Write(ref _captureGeneration, Interlocked.Increment(ref _globalCaptureGeneration));
        _savedTiffPath = null;
        _pendingTiffSaveTask = null;
        PreviewImage.Source = null;
        _previewBitmap?.Dispose();
        _previewBitmap = null;
        EmptyState.IsVisible = true;
        UploadButton.IsEnabled = false;
        CopyButton.IsEnabled = false;
    }

    private void RestoreAndActivate()
    {
        WindowState = Avalonia.Controls.WindowState.Normal;

        if (!IsVisible)
        {
            Show();
        }

        Activate();
    }

    private void UploadResult()
    {
        if (_service.Result == null)
        {
            return;
        }

        DrawingBitmap copy = (DrawingBitmap)_service.Result.Copy();
        if (_uploadWithSavedPathRequested != null)
        {
            long generation = Volatile.Read(ref _captureGeneration);
            bool expectTiff = _service.Options.ShouldAutoSaveAsTiff(copy.Width, copy.Height);
            TaskCompletionSource<ScrollingCaptureTiffSaveResult>? tcs = expectTiff
                ? new TaskCompletionSource<ScrollingCaptureTiffSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously)
                : null;
            if (tcs != null)
            {
                _pendingTiffSaveTask = tcs.Task;
            }

            try
            {
                _uploadWithSavedPathRequested.Invoke(copy, () => Volatile.Read(ref _globalCaptureGeneration) == generation, saveResult =>
                {
                    string? tiffPath = !string.IsNullOrEmpty(saveResult.FilePath) &&
                        (saveResult.FilePath.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) || saveResult.FilePath.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase))
                        ? saveResult.FilePath
                        : null;
                    ScrollingCaptureTiffSaveResult normalized = new(tiffPath, tiffPath != null && saveResult.CopiedToClipboard);
                    tcs?.TrySetResult(normalized);

                    if (tiffPath != null)
                    {
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            if (!_isClosed && Volatile.Read(ref _captureGeneration) == generation)
                            {
                                _savedTiffPath = tiffPath;
                                StatusText.Text = normalized.CopiedToClipboard
                                    ? Localization.Strings.ScrollingCaptureWindow_Saved_tiff_copied_file
                                    : Localization.Strings.ScrollingCaptureWindow_Saved_tiff_copy_failed;
                            }
                        });
                    }
                });
            }
            catch (Exception ex)
            {
                copy.Dispose();
                tcs?.TrySetResult(default);
                DebugHelper.WriteException(ex, "ScrollingCapture: Failed to start upload/save task.");
            }
        }
        else if (_uploadRequested != null)
        {
            _uploadRequested.Invoke(copy);
        }
        else
        {
            copy.Dispose();
        }
    }

    private async Task CopyResultAsync()
    {
        long generation = Volatile.Read(ref _captureGeneration);
        if (_service.Result == null || _savingTiffGeneration == generation)
        {
            return;
        }

        if (_service.Options.ShouldAutoSaveAsTiff(_service.Result.Width, _service.Result.Height))
        {
            Task<ScrollingCaptureTiffSaveResult>? pendingTask = _pendingTiffSaveTask;
            if (string.IsNullOrEmpty(_savedTiffPath) && pendingTask != null)
            {
                if (pendingTask.IsCompleted)
                {
                    if (pendingTask.IsCompletedSuccessfully && !string.IsNullOrEmpty(pendingTask.Result.FilePath))
                    {
                        _savedTiffPath = pendingTask.Result.FilePath;
                    }
                }
                else
                {
                    _savingTiffGeneration = generation;
                    CopyButton.IsEnabled = false;
                    try
                    {
                        ScrollingCaptureTiffSaveResult pendingResult = await pendingTask;
                        if (_isClosed || Volatile.Read(ref _captureGeneration) != generation)
                        {
                            return;
                        }

                        if (!string.IsNullOrEmpty(pendingResult.FilePath))
                        {
                            _savedTiffPath = pendingResult.FilePath;
                        }
                    }
                    catch (Exception ex)
                    {
                        DebugHelper.WriteException(ex, "ScrollingCapture: Pending TIFF save failed.");
                    }
                    finally
                    {
                        if (_savingTiffGeneration == generation)
                        {
                            _savingTiffGeneration = -1;
                        }
                        if (!_isClosed && Volatile.Read(ref _captureGeneration) == generation)
                        {
                            CopyButton.IsEnabled = !_service.IsCapturing && _service.Result != null;
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(_savedTiffPath) && File.Exists(_savedTiffPath))
            {
                if (ClipboardHelpers.CopyFile(_savedTiffPath))
                {
                    StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Copied_tiff_file;
                }
                else
                {
                    StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Saved_tiff_copy_failed;
                }
                return;
            }

            if (_saveTallTiffRequested != null)
            {
                await SaveAndCopyTallTiffAsync();
                return;
            }
        }

        ClipboardHelpers.CopyImage(_service.Result);
    }

    private async Task SaveAndCopyTallTiffAsync()
    {
        long generation = Volatile.Read(ref _captureGeneration);
        if (_service.Result == null || _saveTallTiffRequested == null || _savingTiffGeneration == generation)
        {
            return;
        }

        _savingTiffGeneration = generation;
        CopyButton.IsEnabled = false;
        StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Saving_tiff;

        // Copy synchronously before awaiting so closing the window cannot dispose the bitmap while encoding.
        DrawingBitmap copy = (DrawingBitmap)_service.Result.Copy();
        Task<ScrollingCaptureTiffSaveResult> saveTask;
        try
        {
            // Uses the process-wide generation counter so closing this window mid-save still completes the copy,
            // while starting a new capture in this or a reopened window marks the older save stale.
            saveTask = _saveTallTiffRequested(copy, () => Volatile.Read(ref _globalCaptureGeneration) == generation);
        }
        catch (Exception ex)
        {
            copy.Dispose();
            DebugHelper.WriteException(ex, "ScrollingCapture: Failed to start TIFF auto-save.");
            if (_savingTiffGeneration == generation)
            {
                _savingTiffGeneration = -1;
            }
            if (!_isClosed && Volatile.Read(ref _captureGeneration) == generation)
            {
                StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Save_tiff_failed;
                CopyButton.IsEnabled = !_service.IsCapturing && _service.Result != null;
            }
            return;
        }

        _pendingTiffSaveTask = saveTask;

        try
        {
            ScrollingCaptureTiffSaveResult result = await saveTask;
            if (_isClosed || Volatile.Read(ref _captureGeneration) != generation)
            {
                return;
            }

            if (!string.IsNullOrEmpty(result.FilePath) && File.Exists(result.FilePath))
            {
                _savedTiffPath = result.FilePath;
                StatusText.Text = result.CopiedToClipboard
                    ? Localization.Strings.ScrollingCaptureWindow_Saved_tiff_copied_file
                    : Localization.Strings.ScrollingCaptureWindow_Saved_tiff_copy_failed;
            }
            else
            {
                StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Save_tiff_failed;
            }
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "ScrollingCapture: TIFF auto-save failed.");
            if (!_isClosed && Volatile.Read(ref _captureGeneration) == generation)
            {
                StatusText.Text = Localization.Strings.ScrollingCaptureWindow_Save_tiff_failed;
            }
        }
        finally
        {
            if (_savingTiffGeneration == generation)
            {
                _savingTiffGeneration = -1;
            }
            if (!_isClosed && Volatile.Read(ref _captureGeneration) == generation)
            {
                CopyButton.IsEnabled = !_service.IsCapturing && _service.Result != null;
            }
        }
    }

    private async void OnCaptureClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await StartStopAsync();

    private void OnUploadClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => UploadResult();

    private async void OnCopyClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await CopyResultAsync();

    private void OnHelpClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => URLHelpers.OpenURL(Links.DocsScrollingScreenshot);

    private void OnOptionsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        LoadOptions();
        OptionsOverlay.IsVisible = true;
    }

    private void OnCancelOptionsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        OptionsOverlay.IsVisible = false;
    }

    private void OnSaveOptionsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ScrollingCaptureOptions options = _service.Options;
        options.StartDelay = Value(StartDelayInput);
        options.AutoScrollTop = AutoScrollTopInput.IsChecked == true;
        options.ScrollDelay = Value(ScrollDelayInput);
        options.ScrollMethod = (ScrollMethod)Math.Max(0, ScrollMethodInput.SelectedIndex);
        options.WheelInputMode = ScrollingCaptureManager.NormalizeWheelInputMode((ScrollingWheelInputMode)WheelInputModeInput.SelectedIndex);
        options.ScrollAmount = Value(ScrollAmountInput);
        options.AutoUpload = AutoUploadInput.IsChecked == true;
        options.SkipPreviewWindow = SkipPreviewWindowInput.IsChecked == true;
        options.ShowRegion = ShowRegionInput.IsChecked == true;
        options.AutoIgnoreBottomEdge = AutoIgnoreBottomEdgeInput.IsChecked == true;
        options.AutoSaveTallAsTiff = AutoSaveTallAsTiffInput.IsChecked == true;
        options.TallTiffMinHeight = Math.Clamp(Value(TallTiffMinHeightInput), 0, 100000);
        options.TallTiffMinAspectRatio = Math.Clamp(TallTiffMinAspectRatioInput.Value ?? 0m, 0m, 100m);
        OptionsOverlay.IsVisible = false;
        OptionsSavedCallback?.Invoke();
    }

    private void LoadOptions()
    {
        ScrollingCaptureOptions options = _service.Options;
        StartDelayInput.Value = options.StartDelay;
        AutoScrollTopInput.IsChecked = options.AutoScrollTop;
        ScrollDelayInput.Value = options.ScrollDelay;
        ScrollMethodInput.SelectedIndex = (int)options.ScrollMethod;
        WheelInputModeInput.SelectedIndex = (int)ScrollingCaptureManager.NormalizeWheelInputMode(options.WheelInputMode);
        ScrollAmountInput.Value = options.ScrollAmount;
        AutoUploadInput.IsChecked = options.AutoUpload;
        SkipPreviewWindowInput.IsChecked = options.SkipPreviewWindow;
        ShowRegionInput.IsChecked = options.ShowRegion;
        AutoIgnoreBottomEdgeInput.IsChecked = options.AutoIgnoreBottomEdge;
        AutoSaveTallAsTiffInput.IsChecked = options.AutoSaveTallAsTiff;
        TallTiffMinHeightInput.Value = Math.Clamp(options.TallTiffMinHeight, 0, 100000);
        TallTiffMinAspectRatioInput.Value = Math.Clamp(options.TallTiffMinAspectRatio, 0m, 100m);
        UpdateScrollAmountVisibility();
        UpdateTallTiffThresholdsEnabled();
    }

    private void OnScrollMethodChanged(object? sender, SelectionChangedEventArgs e) => UpdateScrollAmountVisibility();

    private void OnAutoSaveTallAsTiffChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => UpdateTallTiffThresholdsEnabled();

    private void UpdateTallTiffThresholdsEnabled()
    {
        bool enabled = AutoSaveTallAsTiffInput.IsChecked == true;
        TallTiffThresholdsPanel.IsEnabled = enabled;
        TallTiffThresholdsPanel.Opacity = enabled ? 1.0 : 0.5;
    }

    private void UpdateScrollAmountVisibility()
    {
        bool isVisible = (ScrollMethod)ScrollMethodInput.SelectedIndex != ScrollMethod.PageDown;
        ScrollAmountLabel.IsVisible = isVisible;
        ScrollAmountInput.IsVisible = isVisible;
        ScrollAmountHint.IsVisible = isVisible;
    }

    private static int Value(NumericUpDown input) => (int)(input.Value ?? 0);

    private void OnPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (PreviewImage.Source == null || !e.GetCurrentPoint(PreviewImage).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _isPanning = true;
        _panStart = e.GetPosition(PreviewScrollViewer);
        _panStartOffset = PreviewScrollViewer.Offset;
        PreviewImage.Cursor = PanCursor;
        e.Pointer.Capture(PreviewImage);
        e.Handled = true;
    }

    private void OnPreviewPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPanning || e.Pointer.Captured != PreviewImage)
        {
            return;
        }

        Point position = e.GetPosition(PreviewScrollViewer);
        Vector delta = position - _panStart;
        PreviewScrollViewer.Offset = new Vector(
            _panStartOffset.X - delta.X,
            _panStartOffset.Y - delta.Y);
        e.Handled = true;
    }

    private void OnPreviewPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Captured == PreviewImage)
        {
            e.Pointer.Capture(null);
        }

        EndPanning();
    }

    private void OnPreviewPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndPanning();

    private void EndPanning()
    {
        _isPanning = false;
        PreviewImage.Cursor = null;
    }
}
