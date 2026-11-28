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
using Avalonia.Media;
using Avalonia.OpenGL.Egl;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using ShareX.HelpersLib;
using ShareX.ScreenCaptureLib;
using ShareX.ScreenCaptureLib.Presentation.RegionCapture;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ShareX;

/// <summary>
/// Quiet-period coordinator that releases ShareX-owned transient caches (Skia resource cache, FastPngWriter
/// private buffer pool, DXGI desktop duplications/staging textures, and ANGLE D3D11 device trim) after 8 seconds
/// of inactivity, plus one compacting full collection once enough has been allocated since the last one, without
/// process-wide working-set eviction or periodic re-eviction.
/// </summary>
internal static class IdleMemoryCoordinator
{
    private const int DefaultQuietMilliseconds = 8000;

    /// <summary>
    /// Allocated without any full collection by the runtime itself before the heap tidy runs. One region capture with
    /// copy and save allocates about 2-30 MB. While the runtime keeps collecting the old generation on its own (the
    /// usual case), the tidy never runs: a tidy then gained little and made the next captures ~10 ms slower (it left
    /// the GC with small budgets, so a full collection landed during the next burst).
    /// </summary>
    internal const long DefaultTidyAllocationThresholdBytes = 64L * 1024 * 1024;

    // Shift, Ctrl, Alt, left and right Windows key.
    private static readonly int[] ModifierVirtualKeys = [0x10, 0x11, 0x12, 0x5B, 0x5C];

    private const int JanitorOffscreenMinCoord = -32000;
    private const int JanitorOffscreenMaxCoord = 32000;

    internal const uint JanitorWindowStyleFlags = (uint)WindowStyles.WS_DISABLED;
    internal const uint JanitorWindowExStyleFlags = (uint)(
        WindowStyles.WS_EX_TOOLWINDOW |
        WindowStyles.WS_EX_NOACTIVATE |
        WindowStyles.WS_EX_TRANSPARENT);

    private static readonly object Sync = new();
    private static readonly SemaphoreSlim ReleaseGate = new(1, 1);

    private static long _ticket;
    private static int _shutdown;
    private static bool _initialized;
    private static CancellationTokenSource? _delayCts;
    private static Window? _activeJanitorWindow;

    private static int _releaseCompletedCount;
    private static int _releaseSkippedCount;
    private static int _heapTidyCount;
    // Allocation total and full-collection count when a full collection was last seen (ours or the runtime's).
    // Counting starts when ShareX first uses this class (at start-up): starting from zero made the first idle pass
    // only take the count and skip its tidy, because start-up itself runs full collections.
    private static long _allocatedAtLastFullGc = GC.GetTotalAllocatedBytes(precise: false);
    private static int _fullGcCountSeen = GC.CollectionCount(GC.MaxGeneration);

    internal static int QuietDelayMilliseconds { get; set; } = DefaultQuietMilliseconds;
    internal static long TidyAllocationThresholdBytes { get; set; } = DefaultTidyAllocationThresholdBytes;
    internal static int HeapTidyCount => Volatile.Read(ref _heapTidyCount);

    /// <summary>
    /// Disabled in the shipping scoped-cache baseline; toggled only by local M8 runtime-choice benchmarks to
    /// measure worker-thread aggressive GC independently against the scoped baseline.
    /// </summary>
    internal static bool EnableAggressiveGc { get; set; }

    internal static int ReleaseCompletedCount => Volatile.Read(ref _releaseCompletedCount);
    internal static int ReleaseSkippedCount => Volatile.Read(ref _releaseSkippedCount);

    internal static void Initialize()
    {
        Dispatcher.UIThread.VerifyAccess();
        lock (Sync)
        {
            if (_initialized) return;
            _initialized = true;
            Volatile.Write(ref _shutdown, 0);
        }

        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => OnWindowOpened(window));
        Window.WindowClosedEvent.AddClassHandler<Window>((window, _) => OnWindowClosed(window));
        RegionCaptureIntegration.CaptureStarted += NotifyActivity;
        RegionCaptureIntegration.CaptureEnded += Schedule;
    }

    internal static void NotifyActivity()
    {
        CancellationTokenSource? previous;
        lock (Sync)
        {
            Interlocked.Increment(ref _ticket);
            previous = _delayCts;
            _delayCts = null;
        }

        CancelQuietly(previous);
    }

    internal static void Schedule()
    {
        if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
        {
            return;
        }

        CancellationTokenSource cts = new();
        CancellationTokenSource? previous;
        long ticket;
        lock (Sync)
        {
            if (Volatile.Read(ref _shutdown) != 0 || ApplicationLifecycle.IsClosing)
            {
                cts.Dispose();
                return;
            }

            ticket = Interlocked.Increment(ref _ticket);
            previous = _delayCts;
            _delayCts = cts;
        }

        CancelQuietly(previous);
        _ = RunWhenQuietAsync(ticket, cts, Math.Max(0, QuietDelayMilliseconds));
    }

    internal static void Shutdown()
    {
        CancellationTokenSource? previous;
        lock (Sync)
        {
            Volatile.Write(ref _shutdown, 1);
            Interlocked.Increment(ref _ticket);
            previous = _delayCts;
            _delayCts = null;
        }

        CancelQuietly(previous);

        if (Dispatcher.UIThread.CheckAccess())
        {
            Window? janitor = _activeJanitorWindow;
            if (janitor != null)
            {
                try { janitor.Close(); } catch { }
            }
        }
    }

    internal static void ResetForTesting()
    {
        CancellationTokenSource? previous;
        lock (Sync)
        {
            Volatile.Write(ref _shutdown, 0);
            Interlocked.Increment(ref _ticket);
            previous = _delayCts;
            _delayCts = null;
        }

        CancelQuietly(previous);
        Volatile.Write(ref _releaseCompletedCount, 0);
        Volatile.Write(ref _releaseSkippedCount, 0);
        Volatile.Write(ref _heapTidyCount, 0);
        NoteFullCollection(GC.CollectionCount(GC.MaxGeneration));
        QuietDelayMilliseconds = DefaultQuietMilliseconds;
        TidyAllocationThresholdBytes = DefaultTidyAllocationThresholdBytes;
        EnableAggressiveGc = false;
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts != null)
        {
            // Cancel only; RunWhenQuietAsync disposes its own CTS in finally.
            try { cts.Cancel(); } catch (ObjectDisposedException) { } catch { }
        }
    }

    private static void OnWindowOpened(Window window)
    {
        if (ReferenceEquals(window, _activeJanitorWindow)) return;
        if (HoldsImage(window))
        {
            NotifyActivity();
        }
    }

    private static void OnWindowClosed(Window window)
    {
        if (ReferenceEquals(window, _activeJanitorWindow)) return;
        if (HoldsImage(window))
        {
            Schedule();
        }
    }

    private static async Task RunWhenQuietAsync(long ticket, CancellationTokenSource cts, int delayMs)
    {
        CancellationToken token = cts.Token;
        try
        {
            if (delayMs > 0)
            {
                try
                {
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }
            }

            if (token.IsCancellationRequested || Volatile.Read(ref _shutdown) != 0 ||
                ApplicationLifecycle.IsClosing || ticket != Volatile.Read(ref _ticket))
            {
                Interlocked.Increment(ref _releaseSkippedCount);
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() => ExecuteScopedReleaseOnUiAsync(ticket, token));
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _releaseSkippedCount);
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Idle memory cleanup failed.");
        }
        finally
        {
            lock (Sync)
            {
                if (ReferenceEquals(_delayCts, cts))
                {
                    _delayCts = null;
                }
            }

            cts.Dispose();
        }
    }

    internal static async Task ExecuteScopedReleaseOnUiAsync(long ticket, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();

        bool acquired = false;
        try
        {
            await ReleaseGate.WaitAsync(token);
            acquired = true;

            if (!CanReleaseOnUi(ticket, token))
            {
                Interlocked.Increment(ref _releaseSkippedCount);
                return;
            }

            // Flush Skia and trim ANGLE's D3D11 device via a nonactivating offscreen 1x1 janitor frame when
            // placement strictly outside all displays is verified.
            await RenderJanitorTrimFrameAsync(ticket, token);
            if (!CanReleaseOnUi(ticket, token))
            {
                Interlocked.Increment(ref _releaseSkippedCount);
                return;
            }

            // Release ShareX-owned caches: Skia scaled-preview resource cache, FastPngWriter private pool,
            // and idle DXGI desktop duplications/staging textures/driver trim (keeping warm D3D11 devices).
            SKGraphics.PurgeResourceCache();
            FastPngWriter.ReleaseBuffers();
            if (OperatingSystem.IsWindows())
            {
                DxgiDesktopCapturer.TrimIdle();
            }

            // Captures leave big finished buffers on the large-object heap (a PNG encoded into a growing stream drops
            // several 0.1-16 MB arrays), and the GC frees those only in a full collection. When the runtime stops
            // running those on its own they pile up (a copy running 17 h held 580 MB of them plus 280 MB of gaps).
            // Then one full collection here frees them, closes the gaps and gives the freed memory back to Windows.
            if (!EnableAggressiveGc && ShouldTidyHeap() && !MouseHookMayBeInstalled())
            {
                if (!CanReleaseOnUi(ticket, token))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }

                await Task.Run(TidyHeap);
            }

            if (EnableAggressiveGc)
            {
                if (!CanReleaseOnUi(ticket, token))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }

                await Task.Run(() =>
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));

                if (!CanReleaseOnUi(ticket, token))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }

                await Task.Run(GC.WaitForPendingFinalizers);

                if (!CanReleaseOnUi(ticket, token))
                {
                    Interlocked.Increment(ref _releaseSkippedCount);
                    return;
                }

                await Task.Run(() =>
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true));
            }

            Interlocked.Increment(ref _releaseCompletedCount);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _releaseSkippedCount);
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Idle memory release pass failed.");
        }
        finally
        {
            if (acquired)
            {
                ReleaseGate.Release();
            }
        }
    }

    // Finished large buffers pile up only when the runtime stops running full collections on its own (in a copy
    // whose big font cache made the GC wait for hours). So: tidy only after the threshold has been allocated with no
    // full collection since the last one seen; any full collection the runtime ran itself resets the count.
    private static bool ShouldTidyHeap()
    {
        int fullGcs = GC.CollectionCount(GC.MaxGeneration);
        if (fullGcs != Volatile.Read(ref _fullGcCountSeen))
        {
            NoteFullCollection(fullGcs);
            return false;
        }

        return GC.GetTotalAllocatedBytes(precise: false) - Volatile.Read(ref _allocatedAtLastFullGc) >= TidyAllocationThresholdBytes;
    }

    private static void NoteFullCollection(int fullGcCount)
    {
        Volatile.Write(ref _fullGcCountSeen, fullGcCount);
        Volatile.Write(ref _allocatedAtLastFullGc, GC.GetTotalAllocatedBytes(precise: false));
    }

    // A blocking collection pauses every managed thread, ShareX's low-level mouse hooks too (mouse hotkeys while a
    // modifier is held, the mouse highlighter), and while such a hook is installed Windows holds every mouse event on
    // the PC until it answers. So the tidy waits while one may be on: a modifier key held, a fullscreen app (a game) in
    // front, or the mouse highlighter running. The next idle pass tries again.
    private static bool MouseHookMayBeInstalled()
    {
        if (ShareX.Tools.MouseHighlighterManager.IsManuallyActive || ShareX.Tools.MouseHighlighterManager.IsRecordingActive)
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        foreach (int key in ModifierVirtualKeys)
        {
            if ((GetAsyncKeyState(key) & 0x8000) != 0)
            {
                return true;
            }
        }

        return CaptureHelpers.IsActiveWindowFullscreen();
    }

    private static void TidyHeap()
    {
        long before = GC.GetTotalMemory(forceFullCollection: false);
        // Aggressive compacts every generation, the large-object heap included, and decommits the freed room. A forced
        // compacting collection freed the heap but kept the room committed (probe: heap 1042 -> 363 MB, committed
        // stayed at 1010 MB), so the process's memory did not go down.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        NoteFullCollection(GC.CollectionCount(GC.MaxGeneration));
        Interlocked.Increment(ref _heapTidyCount);

        GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        double pauseMs = info.PauseDurations.Length > 0 ? info.PauseDurations[0].TotalMilliseconds : -1;
        DebugHelper.WriteLine($"Idle heap tidy: pause {pauseMs:F1} ms, heap {before / 1048576.0:F1} -> " +
            $"{GC.GetTotalMemory(forceFullCollection: false) / 1048576.0:F1} MB, GC committed {info.TotalCommittedBytes / 1048576.0:F1} MB.");
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    internal static bool CanReleaseOnUi(long ticket, CancellationToken token)
    {
        Dispatcher.UIThread.VerifyAccess();

        if (token.IsCancellationRequested ||
            Volatile.Read(ref _shutdown) != 0 ||
            ApplicationLifecycle.IsClosing ||
            ticket != Volatile.Read(ref _ticket) ||
            RegionCaptureIntegration.IsCaptureInFlight ||
            RegionCaptureIntegration.ActiveWindowCount > 0 ||
            TaskManager.IsBusy ||
            ScreenRecordManager.IsRecording)
        {
            return false;
        }

        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        foreach (Window window in desktop.Windows)
        {
            if (ReferenceEquals(window, _activeJanitorWindow)) continue;
            if (window.IsVisible && HoldsImage(window))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool HoldsImage(Window window) => window.GetType().Name is
        "RegionCaptureWindow" or
        "ScrollingCaptureWindow" or
        "ScrollingCaptureRegionWindow" or
        "EditorWindow" or
        "PhotoEditorWindow" or
        "PixelEditorWindow" or
        "ImageViewerWindow" or
        "ImageEffectsWindow" or
        "ImageEffectsConfirmationWindow" or
        "ImageHistoryWindow" or
        "NotificationWindow" or
        "AfterCaptureWindow" or
        "BeforeUploadWindow" or
        "PinToScreenWindow";

    internal static bool TrySelectOffscreenPosition(
        IReadOnlyList<PixelRect>? screenBounds,
        double maxScaling,
        out PixelPoint position)
    {
        position = default;
        if (screenBounds == null || screenBounds.Count == 0)
        {
            return false;
        }

        double clampedScale = double.IsFinite(maxScaling) && maxScaling > 1.0 ? maxScaling : 1.0;
        int boxSize = Math.Max(16, (int)Math.Ceiling(clampedScale * 4.0));

        int minLeft = int.MaxValue;
        int minTop = int.MaxValue;
        int maxRight = int.MinValue;
        int maxBottom = int.MinValue;
        for (int i = 0; i < screenBounds.Count; i++)
        {
            PixelRect rect = screenBounds[i];
            if (rect.X < minLeft) minLeft = rect.X;
            if (rect.Y < minTop) minTop = rect.Y;
            if (rect.Right > maxRight) maxRight = rect.Right;
            if (rect.Bottom > maxBottom) maxBottom = rect.Bottom;
        }

        int maxAllowed = JanitorOffscreenMaxCoord - boxSize;
        ReadOnlySpan<PixelPoint> candidates =
        [
            new(JanitorOffscreenMinCoord, JanitorOffscreenMinCoord),
            new(maxAllowed, JanitorOffscreenMinCoord),
            new(JanitorOffscreenMinCoord, maxAllowed),
            new(maxAllowed, maxAllowed),
            new(Math.Clamp(maxRight + 64, JanitorOffscreenMinCoord, maxAllowed), Math.Clamp(minTop, JanitorOffscreenMinCoord, maxAllowed)),
            new(Math.Clamp(minLeft - boxSize - 64, JanitorOffscreenMinCoord, maxAllowed), Math.Clamp(minTop, JanitorOffscreenMinCoord, maxAllowed)),
            new(Math.Clamp(minLeft, JanitorOffscreenMinCoord, maxAllowed), Math.Clamp(maxBottom + 64, JanitorOffscreenMinCoord, maxAllowed))
        ];

        for (int i = 0; i < candidates.Length; i++)
        {
            PixelPoint candidate = candidates[i];
            if (IsOffscreenBoxSafe(screenBounds, candidate.X, candidate.Y, boxSize))
            {
                position = candidate;
                return true;
            }
        }

        return false;
    }

    private static bool TrySelectOffscreenPosition(Window window, out PixelPoint position)
    {
        position = default;
        IReadOnlyList<Screen>? screens = window.Screens?.All;
        if (screens == null || screens.Count == 0)
        {
            return false;
        }

        PixelRect[] bounds = new PixelRect[screens.Count];
        double maxScaling = 1.0;
        for (int i = 0; i < screens.Count; i++)
        {
            bounds[i] = screens[i].Bounds;
            if (screens[i].Scaling > maxScaling)
            {
                maxScaling = screens[i].Scaling;
            }
        }

        return TrySelectOffscreenPosition(bounds, maxScaling, out position);
    }

    private static bool IsOffscreenBoxSafe(IReadOnlyList<PixelRect> screenBounds, int x, int y, int boxSize)
    {
        // Keep y >= -32000 and within signed 16-bit Win32 coordinates, and verify the scaled physical box
        // does not intersect any display monitor (including negative-origin, tall, and rotated layouts).
        if (y < JanitorOffscreenMinCoord || x < JanitorOffscreenMinCoord ||
            x > JanitorOffscreenMaxCoord - boxSize || y > JanitorOffscreenMaxCoord - boxSize)
        {
            return false;
        }

        PixelRect candidate = new(x, y, boxSize, boxSize);
        for (int i = 0; i < screenBounds.Count; i++)
        {
            if (screenBounds[i].Intersects(candidate))
            {
                return false;
            }
        }

        return true;
    }

    internal static Window CreateJanitorWindow(PixelPoint position)
    {
        Window window = new()
        {
            Width = 1,
            Height = 1,
            MinWidth = 1,
            MinHeight = 1,
            Position = position,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowDecorations = WindowDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            IsHitTestVisible = false,
            CanResize = false,
            Topmost = false,
            Background = Brushes.Transparent,
            Content = new AngleTrimControl { Width = 1, Height = 1 }
        };

        ApplyJanitorWindowStyles(window);
        return window;
    }

    private static void ApplyJanitorWindowStyles(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;

        // ShowInTaskbar=false alone leaves the HWND in Alt+Tab and IsHitTestVisible=false is Avalonia-only;
        // apply Win32 WS_DISABLED and WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT before Show().
        Win32Properties.AddWindowStylesCallback(window, (style, exStyle) =>
            (style | JanitorWindowStyleFlags, exStyle | JanitorWindowExStyleFlags));

        IntPtr handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            WindowInfo info = new(handle);
            info.Style |= WindowStyles.WS_DISABLED;
            info.ExStyle |= WindowStyles.WS_EX_TOOLWINDOW | WindowStyles.WS_EX_NOACTIVATE | WindowStyles.WS_EX_TRANSPARENT;
        }
    }

    private static async Task RenderJanitorTrimFrameAsync(long ticket, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return;

        Window window = CreateJanitorWindow(new PixelPoint(JanitorOffscreenMinCoord, JanitorOffscreenMinCoord));

        if (!TrySelectOffscreenPosition(window, out PixelPoint safePosition))
        {
            window.Close();
            return;
        }

        window.Position = safePosition;
        _activeJanitorWindow = window;
        try
        {
            window.Show();
            Compositor? compositor = ElementComposition.GetElementVisual(window)?.Compositor;
            for (int i = 0; i < 2 && compositor != null && CanReleaseOnUi(ticket, token); i++)
            {
                (window.Content as Control)?.InvalidateVisual();
                using CancellationTokenSource frameTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                frameTimeoutCts.CancelAfter(500);
                Task rendered = compositor.RequestCompositionBatchCommitAsync().Rendered;
                Task timeoutTask = Task.Delay(Timeout.InfiniteTimeSpan, frameTimeoutCts.Token);
                Task completed = await Task.WhenAny(rendered, timeoutTask);
                frameTimeoutCts.Cancel();

                if (ReferenceEquals(completed, rendered))
                {
                    await rendered;
                }
                else
                {
                    _ = rendered.ContinueWith(
                        static t => _ = t.Exception,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Idle GPU trim frame failed.");
        }
        finally
        {
            try { window.Close(); } catch { }
            if (ReferenceEquals(_activeJanitorWindow, window))
            {
                _activeJanitorWindow = null;
            }
        }
    }

    private sealed class AngleTrimControl : Control
    {
        public override void Render(DrawingContext context) => context.Custom(new AngleTrimOperation());
    }

    private sealed class AngleTrimOperation : ICustomDrawOperation
    {
        private static readonly Guid IID_IDXGIDevice3 = new("6007896c-3244-4afd-bf18-a6d3beda5023");
        // IDXGIDevice3::Trim: IUnknown(3) + IDXGIObject(4) + IDXGIDevice(5) + IDXGIDevice1(2) + IDXGIDevice2(3) = slot 17.
        private const int TrimVtableSlot = 17;

        public Rect Bounds => new(0, 0, 1, 1);
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            ISkiaSharpApiLeaseFeature? feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature == null) return;

            using ISkiaSharpApiLease lease = feature.Lease();
            GRContext? gr = lease.GrContext;
            if (gr == null || gr.IsAbandoned) return;

            gr.Flush(submit: true);
            gr.PurgeUnusedResources(0);
            TrimAngleD3D11Device(lease);
        }

        private static void TrimAngleD3D11Device(ISkiaSharpApiLease lease)
        {
            try
            {
                using ISkiaSharpPlatformGraphicsApiLease? api = lease.TryLeasePlatformGraphicsApi();
                if (api?.Context is not EglContext egl || egl.IsLost || egl.Display.IsLost) return;

                IntPtr eglDisplay = egl.Display.Handle;
                if (eglDisplay == IntPtr.Zero) return;

                EglInterface eglApi = egl.Display.EglInterface;
                if (!eglApi.IsQueryDisplayAttribExtAvailable ||
                    !eglApi.IsQueryDeviceAttribExtAvailable ||
                    !eglApi.QueryDisplayAttribExt(eglDisplay, EglConsts.EGL_DEVICE_EXT, out IntPtr eglDevice) ||
                    eglDevice == IntPtr.Zero ||
                    !eglApi.QueryDeviceAttribExt(eglDevice, EglConsts.EGL_D3D11_DEVICE_ANGLE, out IntPtr d3dDevice) ||
                    d3dDevice == IntPtr.Zero)
                {
                    return;
                }

                if (Marshal.QueryInterface(d3dDevice, in IID_IDXGIDevice3, out IntPtr dxgiDevice) != 0 || dxgiDevice == IntPtr.Zero)
                {
                    return;
                }

                try
                {
                    IntPtr vtable = Marshal.ReadIntPtr(dxgiDevice);
                    IntPtr trim = Marshal.ReadIntPtr(vtable, TrimVtableSlot * IntPtr.Size);
                    Marshal.GetDelegateForFunctionPointer<TrimDelegate>(trim)(dxgiDevice);
                }
                finally
                {
                    Marshal.Release(dxgiDevice);
                }
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "ANGLE Direct3D trim failed.");
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void TrimDelegate(IntPtr self);
    }
}
