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
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Egl;
using Avalonia.Platform;
using Avalonia.Skia;
using Avalonia.Threading;
using ShareX.HelpersLib;
using ShareX.ImageEditor.Presentation.Controls;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ShareX.ScreenCaptureLib.Presentation.RegionCapture;

/// <summary>
/// Direct GPU display source for <see cref="SKCanvasControl"/> that imports a <see cref="DxgiGpuDesktopSnapshot"/>'s
/// dedicated shared preview textures into Avalonia's active ANGLE EGL/Skia context.
/// HUD sampling, crops, CPU promotion, and software/non-Skia fallbacks always read from the snapshot's separate
/// immutable readback textures.
/// </summary>
public sealed class DxgiAngleSurfaceSource : IDirectSurfaceSource
{
    private const uint GL_BGRA8_EXT = 0x93A1;
    private const int GL_CLAMP_TO_EDGE = 0x812F;
    private const int EGL_BIND_TO_TEXTURE_RGBA = 0x303A;
    private const string RequiredD3DTextureClientBufferExtension = "EGL_ANGLE_d3d_texture_client_buffer";

    // Teardown off the render thread never waits on the GPU without a deadline: an unbounded glFinish() there once
    // hung while holding the EGL lock, so the render thread and then the UI thread waited behind it forever.
    private const int GpuFenceTimeoutMs = 500;
    private const int TeardownWaitTimeoutMs = 1000;

    // OpenGL ES 3.0 sync objects (core in ES 3.0, which Avalonia's ANGLE contexts use).
    private const uint GL_SYNC_GPU_COMMANDS_COMPLETE = 0x9117;
    private const uint GL_SYNC_FLUSH_COMMANDS_BIT = 0x00000001;
    private const uint GL_ALREADY_SIGNALED = 0x911A;
    private const uint GL_TIMEOUT_EXPIRED = 0x911B;
    private const uint GL_CONDITION_SATISFIED = 0x911C;

    // Scoped strictly to each live Avalonia EglDisplay object lifetime so recreated displays never inherit stale symbols/configs.
    private static readonly ConditionalWeakTable<EglDisplay, DisplayInteropCache> DisplayCaches = new();

    private static int _activeBindingCount;
    private static int _gpuImportSuccessCount;
    private static int _cpuFallbackRenderCount;
    private static int _nonSkiaFallbackRenderCount;
    private static int _contextReplacementReimportCount;
    private static int _renderThreadRetirementCount;
    private static int _lostContextAbandonmentCount;
    private static int _offUiThreadTeardownCount;

    internal static int ActiveBindingCount => Volatile.Read(ref _activeBindingCount);
    internal static int GpuImportSuccessCount => Volatile.Read(ref _gpuImportSuccessCount);
    internal static int CpuFallbackRenderCount => Volatile.Read(ref _cpuFallbackRenderCount);
    internal static int NonSkiaFallbackRenderCount => Volatile.Read(ref _nonSkiaFallbackRenderCount);
    internal static int ContextReplacementReimportCount => Volatile.Read(ref _contextReplacementReimportCount);
    internal static int RenderThreadRetirementCount => Volatile.Read(ref _renderThreadRetirementCount);
    internal static int LostContextAbandonmentCount => Volatile.Read(ref _lostContextAbandonmentCount);

    /// <summary>Owner-context teardowns that ran off the UI thread because the UI thread could not take them.</summary>
    internal static int OffUiThreadTeardownCount => Volatile.Read(ref _offUiThreadTeardownCount);

    private static int _forceGpuFenceTimeoutForTesting;

    /// <summary>Tests only: every teardown fence reads as not yet signalled, so the fence deadline path runs.</summary>
    internal static bool ForceGpuFenceTimeoutForTesting
    {
        get => Volatile.Read(ref _forceGpuFenceTimeoutForTesting) != 0;
        set => Volatile.Write(ref _forceGpuFenceTimeoutForTesting, value ? 1 : 0);
    }

    internal static void ResetDiagnosticsCounters()
    {
        Volatile.Write(ref _gpuImportSuccessCount, 0);
        Volatile.Write(ref _cpuFallbackRenderCount, 0);
        Volatile.Write(ref _nonSkiaFallbackRenderCount, 0);
        Volatile.Write(ref _contextReplacementReimportCount, 0);
        Volatile.Write(ref _renderThreadRetirementCount, 0);
        Volatile.Write(ref _lostContextAbandonmentCount, 0);
        Volatile.Write(ref _offUiThreadTeardownCount, 0);
    }

    private readonly object _sync = new();
    private readonly DxgiGpuDesktopSnapshot _snapshot;
    private readonly int _abandonmentsAtStart;
    private readonly bool _tilesCoverWholeCanvas;
    private readonly RegionCaptureSessionDiagnostics? _diagnostics;
    private readonly Action? _requestInvalidateVisual;

    private List<TileBinding>? _bindings;
    private List<DxgiPreviewResource>? _replacementPreviewResources;
    private List<DxgiPreviewResource>? _pendingReplacementResources;
    private List<Task>? _pendingCrossContextTeardowns;
    private List<OwnerContextTeardown>? _ownerContextTeardowns;
    // A finished context-replacement teardown leaves the list; if ANGLE's GPU work on it was not seen to finish, this
    // remembers it so Dispose still keeps the snapshot's textures out of the pool.
    private bool _finishedTeardownLeftGpuWork;
    private bool _reimportInFlight;
    private bool _reimportFailed;
    private GRContext? _boundGrContext;
    private EglDisplay? _boundEglDisplay;
    private EglContext? _boundEglContext;
    private IntPtr _boundEglContextHandle;
    private DisplayInteropCache? _boundDisplayCache;
    private bool _bindingAttempted;
    private bool _hasEverBoundPreviewTiles;
    private bool _initialImportRecorded;
    private bool _retiring;
    private bool _retired;
    private bool _firstRenderRecorded;

    private SKBitmap? _softwareFallbackBitmap;
    private SKImage? _softwareFallbackImage;
    private Bitmap? _nonSkiaFallbackBitmap;
    private string _lastRenderBackend = "None";

    public DxgiAngleSurfaceSource(DxgiGpuDesktopSnapshot snapshot) : this(snapshot, null, null, null)
    {
    }

    internal DxgiAngleSurfaceSource(DxgiGpuDesktopSnapshot snapshot, RegionCaptureSessionDiagnostics? diagnostics,
        Action? requestInvalidateVisual = null, List<DxgiPreviewResource>? initialReplacementResources = null)
    {
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _abandonmentsAtStart = Volatile.Read(ref _lostContextAbandonmentCount);
        _diagnostics = diagnostics;
        _requestInvalidateVisual = requestInvalidateVisual;
        long coveredPixels = 0;
        foreach (DxgiGpuOutputTile tile in _snapshot.Tiles)
        {
            System.Drawing.Rectangle inter = System.Drawing.Rectangle.Intersect(_snapshot.VirtualBounds, tile.Bounds);
            if (inter.Width > 0 && inter.Height > 0)
            {
                coveredPixels += (long)inter.Width * inter.Height;
            }
        }
        _tilesCoverWholeCanvas = coveredPixels == (long)_snapshot.Width * _snapshot.Height;
        if (initialReplacementResources != null)
        {
            _pendingReplacementResources = initialReplacementResources;
            _bindingAttempted = true;
        }
    }

    public int Width => _snapshot.Width;
    public int Height => _snapshot.Height;

    public bool RequiresRenderThreadRetirement
    {
        get
        {
            lock (_sync)
            {
                return _bindings != null && _bindings.Count > 0;
            }
        }
    }

    internal bool HasActiveGpuBindings => RequiresRenderThreadRetirement;
    internal bool HasEverBoundPreviewTiles
    {
        get
        {
            lock (_sync)
            {
                return _hasEverBoundPreviewTiles;
            }
        }
    }
    internal string LastRenderBackend => _lastRenderBackend;

    public void BeginRetirement()
    {
        lock (_sync)
        {
            _retiring = true;
        }
    }

    public bool RetireOnRenderThread(ImmediateDrawingContext context)
    {
        lock (_sync)
        {
            _retiring = true;
            if (_bindings == null || _bindings.Count == 0)
            {
                DisposePendingReplacementResourcesLocked();
                DisposeFallbacksLocked();
                _retired = true;
                return true;
            }
        }

        ISkiaSharpApiLeaseFeature? feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (feature == null)
        {
            return false;
        }

        // Acquire the Skia/ANGLE lease before _sync to match Render()'s lock ordering.
        using ISkiaSharpApiLease lease = feature.Lease();
        if (lease.GrContext == null)
        {
            return false;
        }

        lock (_sync)
        {
            _retiring = true;
            if (_bindings == null || _bindings.Count == 0)
            {
                DisposePendingReplacementResourcesLocked();
                DisposeFallbacksLocked();
                _retired = true;
                return true;
            }

            if (TryTeardownBindingsOnCurrentLeaseLocked(lease, _bindings, _boundGrContext, _boundEglDisplay,
                _boundEglContext, _boundEglContextHandle, _boundDisplayCache, _replacementPreviewResources))
            {
                _bindings = null;
                _replacementPreviewResources = null;
                DisposePendingReplacementResourcesLocked();
                _boundGrContext = null;
                _boundEglDisplay = null;
                _boundEglContext = null;
                _boundEglContextHandle = IntPtr.Zero;
                _boundDisplayCache = null;
                DisposeFallbacksLocked();
                _retired = true;
                Interlocked.Increment(ref _renderThreadRetirementCount);
                return true;
            }

            return false;
        }
    }

    private readonly record struct DetachedBindings(
        List<TileBinding> Bindings,
        GRContext? OwnerGrContext,
        EglDisplay? OwnerDisplay,
        EglContext? OwnerContext,
        IntPtr OwnerContextHandle,
        DisplayInteropCache? DisplayCache,
        List<DxgiPreviewResource>? ReplacementResources);

    /// <summary>
    /// One teardown of detached bindings on their owner context. It runs exactly once, on whichever thread claims it
    /// first: the UI thread it was posted to, or a UI-thread <see cref="Dispose"/> that finds it still queued (so the
    /// UI thread never waits for work queued to itself).
    /// </summary>
    private sealed class OwnerContextTeardown(DetachedBindings bindings, Action? onDone = null)
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _claimed;
        private volatile bool _gpuWorkFinished;

        public Task Completion => _done.Task;

        /// <summary>True once ANGLE has provably finished all GPU work on the bindings (their textures may be pooled).</summary>
        public bool GpuWorkFinished => _gpuWorkFinished;

        /// <summary>Runs the teardown unless another thread already claimed it. Returns true if this call ran it.</summary>
        public bool TryRun()
        {
            if (Interlocked.Exchange(ref _claimed, 1) != 0) return false;

            try
            {
                if (!IsUiThread())
                {
                    Interlocked.Increment(ref _offUiThreadTeardownCount);
                }

                _gpuWorkFinished = TeardownBindingsOnOwnerOrLostContext(bindings.Bindings, bindings.OwnerGrContext,
                    bindings.OwnerDisplay, bindings.OwnerContext, bindings.DisplayCache, bindings.ReplacementResources);
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "ANGLE owner-context teardown failed.");
            }
            finally
            {
                try { onDone?.Invoke(); } catch { }
                _done.TrySetResult();
            }

            return true;
        }
    }

    private static bool IsUiThread()
    {
        try
        {
            return Dispatcher.UIThread.CheckAccess();
        }
        catch
        {
            return false;
        }
    }

    // ANGLE teardown makes the owner context current, which takes its EGL lock. The render thread must not do that
    // mid-frame, and a ThreadPool thread doing it is what hung before, so it runs on the UI thread, like a parked
    // window's teardown. Only if the UI thread cannot be reached does it run elsewhere, still with bounded GPU waits:
    // on the ThreadPool when posting throws, or on the disposing thread when the UI thread does not start it in time
    // (see Dispose).
    private static void StartOnUiThread(OwnerContextTeardown teardown)
    {
        if (IsUiThread())
        {
            teardown.TryRun();
            return;
        }

        try
        {
            Dispatcher.UIThread.Post(() => teardown.TryRun(), DispatcherPriority.Send);
        }
        catch
        {
            _ = Task.Run(() => teardown.TryRun());
        }
    }

    private static bool WaitAll(List<Task> waits, int timeoutMs)
    {
        if (waits.Count == 0) return true;

        try
        {
            return Task.WhenAll(waits).Wait(timeoutMs);
        }
        catch
        {
            return false;
        }
    }

    private DetachedBindings? DetachActiveBindingsLocked()
    {
        if (_bindings == null || _bindings.Count == 0)
        {
            _bindings = null;
            _replacementPreviewResources = null;
            _boundGrContext = null;
            _boundEglDisplay = null;
            _boundEglContext = null;
            _boundEglContextHandle = IntPtr.Zero;
            _boundDisplayCache = null;
            return null;
        }

        DetachedBindings detached = new(
            _bindings,
            _boundGrContext,
            _boundEglDisplay,
            _boundEglContext,
            _boundEglContextHandle,
            _boundDisplayCache,
            _replacementPreviewResources);

        _bindings = null;
        _replacementPreviewResources = null;
        _boundGrContext = null;
        _boundEglDisplay = null;
        _boundEglContext = null;
        _boundEglContextHandle = IntPtr.Zero;
        _boundDisplayCache = null;
        return detached;
    }

    public void Dispose()
    {
        OwnerContextTeardown? ownTeardown = null;
        OwnerContextTeardown[]? teardowns;
        bool finishedTeardownLeftGpuWork;
        List<DxgiPreviewResource>? pendingReplacements;
        Task[]? pendingTeardowns;
        SKImage? fallbackImage;
        SKBitmap? fallbackBitmap;
        Bitmap? nonSkiaFallback;

        // Detach all owned state under _sync and release _sync BEFORE calling ownerContext.EnsureCurrent()
        // (which acquires EglDisplay's lock). Render() / RetireOnRenderThread() run under EglDisplay's lock
        // and then acquire _sync; releasing _sync first prevents an AB-BA deadlock with the render thread.
        lock (_sync)
        {
            _retiring = true;
            _retired = true;
            if (DetachActiveBindingsLocked() is { } active)
            {
                ownTeardown = new OwnerContextTeardown(active);
                (_ownerContextTeardowns ??= []).Add(ownTeardown);
            }

            // A teardown another caller (or a context replacement) already started counts too: this call must not
            // return, and let the caller pool the snapshot's textures, while that teardown still runs.
            teardowns = _ownerContextTeardowns?.ToArray();
            finishedTeardownLeftGpuWork = _finishedTeardownLeftGpuWork;
            pendingReplacements = _pendingReplacementResources;
            _pendingReplacementResources = null;
            pendingTeardowns = _pendingCrossContextTeardowns is { Count: > 0 }
                ? _pendingCrossContextTeardowns.ToArray()
                : null;
            fallbackImage = _softwareFallbackImage;
            _softwareFallbackImage = null;
            fallbackBitmap = _softwareFallbackBitmap;
            _softwareFallbackBitmap = null;
            nonSkiaFallback = _nonSkiaFallbackBitmap;
            _nonSkiaFallbackBitmap = null;
        }

        DisposePreviewResources(pendingReplacements);
        if (ownTeardown != null)
        {
            StartOnUiThread(ownTeardown);
        }

        bool onUiThread = IsUiThread();
        List<Task> waits = [];
        if (teardowns != null)
        {
            foreach (OwnerContextTeardown teardown in teardowns)
            {
                if (onUiThread) teardown.TryRun();
                waits.Add(teardown.Completion);
            }
        }

        if (pendingTeardowns != null)
        {
            waits.AddRange(pendingTeardowns);
        }

        bool teardownsFinished = WaitAll(waits, TeardownWaitTimeoutMs);
        if (!teardownsFinished && !onUiThread && teardowns != null)
        {
            // The UI thread did not start them in time: it is blocked, or its dispatcher no longer runs work (app
            // shutdown calls ForceRetireGpuResourcesOffThread exactly when it could not reach the UI thread). Run every
            // teardown nobody has started on this thread instead; each of its GPU waits has a deadline.
            bool ranHere = false;
            foreach (OwnerContextTeardown teardown in teardowns)
            {
                ranHere |= teardown.TryRun();
            }

            if (ranHere)
            {
                teardownsFinished = WaitAll(waits, 0);
            }
        }

        bool gpuWorkFinished = !finishedTeardownLeftGpuWork;
        if (teardowns != null)
        {
            foreach (OwnerContextTeardown teardown in teardowns)
            {
                gpuWorkFinished &= teardown.Completion.IsCompleted && teardown.GpuWorkFinished;
            }
        }

        // The snapshot's texture pairs go back to a pool and the next capture writes into them, so they must not while
        // ANGLE may still hold them open: after bindings were abandoned (a lost or unusable context, counted globally,
        // so any abandonment during this source's life counts), a teardown did not finish in time, or ANGLE's GPU work
        // on them was not seen to finish.
        if (!teardownsFinished || !gpuWorkFinished ||
            Volatile.Read(ref _lostContextAbandonmentCount) != _abandonmentsAtStart)
        {
            _snapshot.ForbidTexturePooling();
        }

        fallbackImage?.Dispose();
        fallbackBitmap?.Dispose();
        nonSkiaFallback?.Dispose();
    }

    public void Render(ImmediateDrawingContext context, BitmapInterpolationMode interpolationMode,
        BitmapBlendingMode blendingMode, EdgeMode edgeMode)
    {
        long renderStart = _diagnostics != null && !_firstRenderRecorded ? Stopwatch.GetTimestamp() : 0;

        ISkiaSharpApiLeaseFeature? feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (feature == null)
        {
            RenderNonSkiaFallback(context, renderStart);
            return;
        }

        OwnerContextTeardown? deferredCrossContextTeardown = null;

        try
        {
            using ISkiaSharpApiLease lease = feature.Lease();
            lock (_sync)
            {
                if (_retiring || _retired) return;

                SKSamplingOptions sampling = interpolationMode == BitmapInterpolationMode.HighQuality
                    ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
                    : interpolationMode.ToSKSamplingOptions();

                using SKPaint paint = new()
                {
                    Color = new SKColor(255, 255, 255, (byte)(255 * lease.CurrentOpacity)),
                    BlendMode = blendingMode.ToSKBlendMode(),
                    IsAntialias = edgeMode != EdgeMode.Aliased
                };

                if (lease.GrContext != null && !lease.GrContext.IsAbandoned && OperatingSystem.IsWindows())
                {
                    if (_bindings != null && !IsCurrentLeaseCompatibleWithOwnerLocked(lease))
                    {
                        deferredCrossContextTeardown = StartAsyncContextReplacementLocked(lease);
                    }
                    else if (_bindings == null && _pendingReplacementResources != null)
                    {
                        List<DxgiPreviewResource> readyReplacement = _pendingReplacementResources;
                        _pendingReplacementResources = null;
                        bool recordInitialImport = !_initialImportRecorded && _diagnostics != null;
                        long importStart = recordInitialImport ? Stopwatch.GetTimestamp() : 0;
                        List<TileBinding>? rebound = TryBindTilesOnAngleLocked(lease, _snapshot, readyReplacement);
                        if (recordInitialImport)
                        {
                            _initialImportRecorded = true;
                            _diagnostics!.RecordAngleImport(importStart, Stopwatch.GetTimestamp(), rebound != null);
                        }
                        if (rebound != null)
                        {
                            _bindings = rebound;
                            _replacementPreviewResources = readyReplacement;
                            Interlocked.Increment(ref _contextReplacementReimportCount);
                        }
                        else
                        {
                            DisposePreviewResources(readyReplacement);
                            _reimportFailed = true;
                        }
                    }
                    else if (!_bindingAttempted)
                    {
                        _bindingAttempted = true;
                        _initialImportRecorded = true;
                        long importStart = _diagnostics != null ? Stopwatch.GetTimestamp() : 0;
                        _bindings = TryBindTilesOnAngleLocked(lease, _snapshot, replacementResources: null);
                        if (_diagnostics != null)
                        {
                            _diagnostics.RecordAngleImport(importStart, Stopwatch.GetTimestamp(), _bindings != null);
                        }
                    }

                    if (_bindings != null)
                    {
                        DrawBoundTilesLocked(lease, sampling, paint, blendingMode);
                        _lastRenderBackend = "ANGLE-D3D11";
                        if (!_firstRenderRecorded && _diagnostics != null)
                        {
                            _firstRenderRecorded = true;
                            _diagnostics.RecordFirstRender(renderStart, Stopwatch.GetTimestamp(), _lastRenderBackend);
                        }
                        return;
                    }
                }

                RenderSkiaCpuFallbackLocked(lease, sampling, paint, renderStart);
            }
        }
        finally
        {
            if (deferredCrossContextTeardown != null)
            {
                StartOnUiThread(deferredCrossContextTeardown);
            }
        }
    }

    private void DrawBoundTilesLocked(ISkiaSharpApiLease lease, SKSamplingOptions sampling, SKPaint paint,
        BitmapBlendingMode blendingMode)
    {
        DrawBoundTilesToCanvasLocked(lease.SkCanvas, (float)lease.CurrentOpacity, sampling, paint, blendingMode);
    }

    private void DrawBoundTilesToCanvasLocked(SKCanvas canvas, float opacity, SKSamplingOptions sampling, SKPaint paint,
        BitmapBlendingMode blendingMode)
    {
        SKRect canvasRect = new(0, 0, Width, Height);
        canvas.Save();
        canvas.ClipRect(canvasRect);

        // Skip the full-canvas black clear when disjoint opaque tiles provably cover 100% of the canvas.
        bool skipClear = _tilesCoverWholeCanvas && opacity >= 0.999f && blendingMode == BitmapBlendingMode.SourceOver;
        if (skipClear)
        {
            foreach (TileBinding binding in _bindings!)
            {
                if (binding.Image == null)
                {
                    skipClear = false;
                    break;
                }
            }
        }
        if (!skipClear)
        {
            using SKPaint bgPaint = new()
            {
                Color = new SKColor(0, 0, 0, (byte)(255 * opacity)),
                BlendMode = blendingMode.ToSKBlendMode()
            };
            canvas.DrawRect(canvasRect, bgPaint);
        }

        int originX = _snapshot.VirtualBounds.X;
        int originY = _snapshot.VirtualBounds.Y;

        foreach (TileBinding binding in _bindings!)
        {
            if (binding.Image == null) continue;

            float destX = binding.Bounds.X - originX;
            float destY = binding.Bounds.Y - originY;

            canvas.Save();
            switch (binding.Rotation)
            {
                case ModeRotation.Rotate90:
                    canvas.Translate(destX + binding.Bounds.Width, destY);
                    canvas.RotateDegrees(90f);
                    break;
                case ModeRotation.Rotate180:
                    canvas.Translate(destX + binding.Bounds.Width, destY + binding.Bounds.Height);
                    canvas.RotateDegrees(180f);
                    break;
                case ModeRotation.Rotate270:
                    canvas.Translate(destX, destY + binding.Bounds.Height);
                    canvas.RotateDegrees(270f);
                    break;
                default:
                    canvas.Translate(destX, destY);
                    break;
            }

            canvas.DrawImage(binding.Image, 0, 0, sampling, paint);
            canvas.Restore();
        }

        canvas.Restore();
    }

    private bool IsCurrentLeaseCompatibleWithOwnerLocked(ISkiaSharpApiLease lease)
    {
        if (lease.GrContext == null || lease.GrContext.IsAbandoned || !ReferenceEquals(lease.GrContext, _boundGrContext))
        {
            return false;
        }

        try
        {
            using ISkiaSharpPlatformGraphicsApiLease? api = lease.TryLeasePlatformGraphicsApi();
            if (api?.Context is not EglContext egl || egl.IsLost || egl.Display.IsLost)
            {
                return false;
            }

            if (!ReferenceEquals(egl.Display, _boundEglDisplay))
            {
                return false;
            }

            return egl.Context == _boundEglContextHandle ||
                (_boundEglContext != null && egl.IsSharedWith(_boundEglContext));
        }
        catch
        {
            return false;
        }
    }

    private OwnerContextTeardown? StartAsyncContextReplacementLocked(ISkiaSharpApiLease lease)
    {
        OwnerContextTeardown? deferred = null;
        if (DetachActiveBindingsLocked() is { } old)
        {
            bool ownerLost = old.OwnerGrContext == null || old.OwnerGrContext.IsAbandoned ||
                old.OwnerDisplay == null || old.OwnerDisplay.IsLost ||
                old.OwnerContext == null || old.OwnerContext.IsLost ||
                old.DisplayCache == null;

            if (ownerLost)
            {
                AbandonBindingsLocked(old.Bindings);
                ReleaseNativeOwners(old.Bindings, old.ReplacementResources);
            }
            else if (TryTeardownBindingsOnSameEglContext(lease, old))
            {
                ReleaseNativeOwners(old.Bindings, old.ReplacementResources);
            }
            else
            {
                // A distinct live EglContext (even a shared one) must not have old.OwnerGrContext flushed
                // while another context is current, nor be made current while holding _sync and an active
                // ISkiaSharpApiLease; track and defer its teardown until both _sync and the lease are released.
                OwnerContextTeardown? teardown = null;
                teardown = new OwnerContextTeardown(old, () =>
                {
                    lock (_sync)
                    {
                        _pendingCrossContextTeardowns?.Remove(teardown!.Completion);
                        _ownerContextTeardowns?.Remove(teardown!);
                        if (!teardown!.GpuWorkFinished)
                        {
                            _finishedTeardownLeftGpuWork = true;
                        }
                    }
                });
                (_pendingCrossContextTeardowns ??= []).Add(teardown.Completion);
                (_ownerContextTeardowns ??= []).Add(teardown);
                deferred = teardown;
            }
        }

        if (_reimportInFlight || _reimportFailed || _retiring || _retired)
        {
            return deferred;
        }

        // EGL 1.5 §3.6.2 leaves previously bound pbuffer contents undefined after release. Populate fresh preview
        // textures from the immutable readback storage and wait on producer D3D11_QUERY_EVENTs off the render/UI
        // thread while the current frame displays the exact same-frame immutable CPU fallback without blocking.
        _reimportInFlight = true;
        _ = Task.Run(() =>
        {
            List<DxgiPreviewResource>? replacement = null;
            try
            {
                replacement = _snapshot.TryCreateReplacementPreviewResources();
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "Off-thread replacement preview allocation failed.");
            }

            Action? invalidate = null;
            lock (_sync)
            {
                _reimportInFlight = false;
                if (_retiring || _retired)
                {
                    DisposePreviewResources(replacement);
                    return;
                }

                if (replacement != null)
                {
                    DisposePendingReplacementResourcesLocked();
                    _pendingReplacementResources = replacement;
                    invalidate = _requestInvalidateVisual;
                }
                else
                {
                    _reimportFailed = true;
                }
            }

            try { invalidate?.Invoke(); } catch { }
        });

        return deferred;
    }

    private static bool TryTeardownBindingsOnSameEglContext(ISkiaSharpApiLease lease, DetachedBindings old)
    {
        bool sameExactContext = false;
        try
        {
            using ISkiaSharpPlatformGraphicsApiLease? probe = lease.TryLeasePlatformGraphicsApi();
            if (probe?.Context is EglContext egl && !egl.IsLost && !egl.Display.IsLost &&
                ReferenceEquals(egl.Display, old.OwnerDisplay) &&
                egl.Context != IntPtr.Zero && egl.Context == old.OwnerContextHandle)
            {
                sameExactContext = true;
            }
        }
        catch
        {
            return false;
        }

        if (!sameExactContext)
        {
            return false;
        }

        try
        {
            if (old.OwnerGrContext != null && !old.OwnerGrContext.IsAbandoned)
            {
                try
                {
                    old.OwnerGrContext.ResetContext();
                    old.OwnerGrContext.Flush(submit: true, synchronous: true);
                }
                catch { }
            }

            foreach (TileBinding b in old.Bindings)
            {
                b.Image?.Dispose();
                b.Image = null;
                b.BackendTexture?.Dispose();
                b.BackendTexture = null;
            }

            bool destroyed = false;
            try
            {
                using ISkiaSharpPlatformGraphicsApiLease? api = lease.TryLeasePlatformGraphicsApi();
                if (api?.Context is EglContext egl && !egl.IsLost && !egl.Display.IsLost &&
                    ReferenceEquals(egl.Display, old.OwnerDisplay) &&
                    egl.Context == old.OwnerContextHandle &&
                    old.DisplayCache != null)
                {
                    egl.GlInterface.Finish();
                    DestroyEglAndGlObjects(egl, old.DisplayCache, old.Bindings);
                    destroyed = true;
                }
            }
            catch
            {
            }

            if (!destroyed)
            {
                AbandonBindingsLocked(old.Bindings);
            }
        }
        finally
        {
            if (old.OwnerGrContext != null && !old.OwnerGrContext.IsAbandoned)
            {
                try { old.OwnerGrContext.ResetContext(GRGlBackendState.TextureBinding); } catch { }
            }

            if (lease.GrContext != null && !lease.GrContext.IsAbandoned &&
                !ReferenceEquals(lease.GrContext, old.OwnerGrContext))
            {
                // Flushing old.OwnerGrContext on the shared EGL context may have modified arbitrary GL state.
                try { lease.GrContext.ResetContext(); } catch { }
            }
        }

        return true;
    }

    private void DisposePendingReplacementResourcesLocked()
    {
        DisposePreviewResources(_pendingReplacementResources);
        _pendingReplacementResources = null;
    }

    internal static void DisposePreviewResources(List<DxgiPreviewResource>? resources)
    {
        if (resources == null) return;
        foreach (DxgiPreviewResource res in resources)
        {
            res.Dispose();
        }
    }

    private void RenderSkiaCpuFallbackLocked(ISkiaSharpApiLease lease, SKSamplingOptions sampling, SKPaint paint, long renderStart)
    {
        try
        {
            if (_softwareFallbackImage == null)
            {
                if (_softwareFallbackBitmap == null)
                {
                    _softwareFallbackBitmap = _snapshot.ReadbackFullBitmap();
                    _softwareFallbackBitmap.SetImmutable();
                }

                _softwareFallbackImage = SKImage.FromBitmap(_softwareFallbackBitmap);
            }

            if (_softwareFallbackImage != null)
            {
                SKRect rect = new(0, 0, Width, Height);
                lease.SkCanvas.DrawImage(_softwareFallbackImage, rect, rect, sampling, paint);
                Interlocked.Increment(ref _cpuFallbackRenderCount);
                _lastRenderBackend = lease.GrContext == null ? "Skia-Software-CPU" : "Skia-GPU-CPUFallback";
                if (!_firstRenderRecorded && _diagnostics != null)
                {
                    _firstRenderRecorded = true;
                    _diagnostics.RecordFirstRender(renderStart, Stopwatch.GetTimestamp(), _lastRenderBackend);
                }
            }
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "DxgiAngleSurfaceSource CPU fallback failed.");
        }
    }

    private void RenderNonSkiaFallback(ImmediateDrawingContext context, long renderStart)
    {
        lock (_sync)
        {
            if (_retiring || _retired) return;

            try
            {
                if (_nonSkiaFallbackBitmap == null)
                {
                    if (_softwareFallbackBitmap == null)
                    {
                        _softwareFallbackBitmap = _snapshot.ReadbackFullBitmap();
                        _softwareFallbackBitmap.SetImmutable();
                    }

                    IntPtr pixels = _softwareFallbackBitmap.GetPixels();
                    if (pixels != IntPtr.Zero)
                    {
                        _nonSkiaFallbackBitmap = new Bitmap(
                            PixelFormat.Bgra8888,
                            AlphaFormat.Premul,
                            pixels,
                            new PixelSize(_softwareFallbackBitmap.Width, _softwareFallbackBitmap.Height),
                            new Vector(96, 96),
                            _softwareFallbackBitmap.RowBytes);
                        GC.KeepAlive(_softwareFallbackBitmap);
                    }
                }

                if (_nonSkiaFallbackBitmap != null)
                {
                    Rect rect = new(0, 0, Width, Height);
                    context.DrawBitmap(_nonSkiaFallbackBitmap, rect, rect);
                    Interlocked.Increment(ref _nonSkiaFallbackRenderCount);
                    _lastRenderBackend = "NonSkia-BitmapFallback";
                    if (!_firstRenderRecorded && _diagnostics != null)
                    {
                        _firstRenderRecorded = true;
                        _diagnostics.RecordFirstRender(renderStart, Stopwatch.GetTimestamp(), _lastRenderBackend);
                    }
                }
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "DxgiAngleSurfaceSource non-Skia fallback failed.");
            }
        }
    }

    private List<TileBinding>? TryBindTilesOnAngleLocked(
        ISkiaSharpApiLease lease,
        DxgiGpuDesktopSnapshot snapshot,
        List<DxgiPreviewResource>? replacementResources)
    {
        if (!OperatingSystem.IsWindows() || lease.GrContext == null || lease.GrContext.IsAbandoned)
        {
            return null;
        }

        List<TileBinding> bindings = new(snapshot.Tiles.Count);
        EglDisplay? ownerDisplay = null;
        EglContext? ownerContext = null;
        IntPtr ownerContextHandle = IntPtr.Zero;
        DisplayInteropCache? displayCache = null;
        bool touchedGlTextureBinding = false;

        try
        {
            using (ISkiaSharpPlatformGraphicsApiLease? api = lease.TryLeasePlatformGraphicsApi())
            {
                if (api?.Context is not EglContext egl || egl.IsLost || egl.Display.IsLost)
                {
                    return null;
                }

                EglDisplay display = egl.Display;
                EglInterface eglApi = display.EglInterface;
                GlInterface glApi = egl.GlInterface;
                IntPtr eglDisplay = display.Handle;
                if (eglDisplay == IntPtr.Zero)
                {
                    return null;
                }

                displayCache = GetOrCreateDisplayCache(display);
                if (!displayCache.IsSupported)
                {
                    return null;
                }

                if (!eglApi.IsQueryDisplayAttribExtAvailable || !eglApi.IsQueryDeviceAttribExtAvailable ||
                    !eglApi.QueryDisplayAttribExt(eglDisplay, EglConsts.EGL_DEVICE_EXT, out IntPtr eglDevice) ||
                    eglDevice == IntPtr.Zero ||
                    !eglApi.QueryDeviceAttribExt(eglDevice, EglConsts.EGL_D3D11_DEVICE_ANGLE, out IntPtr d3dDevicePtr) ||
                    d3dDevicePtr == IntPtr.Zero)
                {
                    return null;
                }

                ownerDisplay = display;
                ownerContext = egl;
                ownerContextHandle = egl.Context;

                // ANGLE owns d3dDevicePtr: AddRef before wrapping in a disposable Vortice wrapper.
                Marshal.AddRef(d3dDevicePtr);
                using ID3D11Device angleDevice = new(d3dDevicePtr);
                using ID3D11Device1? angleDevice1 = TryQueryDevice1(angleDevice);

                int[] pbufAttribs =
                [
                    EglConsts.EGL_TEXTURE_FORMAT, EglConsts.EGL_TEXTURE_RGBA,
                    EglConsts.EGL_TEXTURE_TARGET, EglConsts.EGL_TEXTURE_2D,
                    EglConsts.EGL_NONE
                ];

                for (int i = 0; i < snapshot.Tiles.Count; i++)
                {
                    DxgiGpuOutputTile tile = snapshot.Tiles[i];
                    IntPtr handle = replacementResources != null ? replacementResources[i].SharedHandle : tile.PreviewHandle;
                    bool isNtHandle = replacementResources != null ? replacementResources[i].IsNtHandle : tile.IsNtHandle;

                    ID3D11Texture2D? openedTex = null;
                    IntPtr pbuffer = IntPtr.Zero;
                    int glTex = 0;
                    bool boundTexImage = false;

                    try
                    {
                        openedTex = OpenSharedPreviewTexture(angleDevice, angleDevice1, handle, isNtHandle);
                        if (openedTex == null)
                        {
                            throw new InvalidOperationException("Unable to open shared D3D11 preview texture on ANGLE device.");
                        }

                        pbuffer = eglApi.CreatePbufferFromClientBuffer(
                            eglDisplay,
                            EglConsts.EGL_D3D_TEXTURE_ANGLE,
                            openedTex.NativePointer,
                            displayCache.EglConfig,
                            pbufAttribs);
                        if (pbuffer == IntPtr.Zero)
                        {
                            throw new InvalidOperationException($"eglCreatePbufferFromClientBuffer failed (0x{eglApi.GetError():X}).");
                        }

                        if (replacementResources == null)
                        {
                            _hasEverBoundPreviewTiles = true;
                        }

                        glTex = glApi.GenTexture();
                        if (glTex == 0)
                        {
                            throw new InvalidOperationException("glGenTextures returned 0.");
                        }

                        touchedGlTextureBinding = true;
                        glApi.BindTexture(GlConsts.GL_TEXTURE_2D, glTex);
                        glApi.TexParameteri(GlConsts.GL_TEXTURE_2D, GlConsts.GL_TEXTURE_MIN_FILTER, GlConsts.GL_LINEAR);
                        glApi.TexParameteri(GlConsts.GL_TEXTURE_2D, GlConsts.GL_TEXTURE_MAG_FILTER, GlConsts.GL_LINEAR);
                        glApi.TexParameteri(GlConsts.GL_TEXTURE_2D, GlConsts.GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
                        glApi.TexParameteri(GlConsts.GL_TEXTURE_2D, GlConsts.GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);

                        if (eglApi.BindTexImage(eglDisplay, pbuffer, EglConsts.EGL_BACK_BUFFER) == 0)
                        {
                            throw new InvalidOperationException($"eglBindTexImage failed (0x{eglApi.GetError():X}).");
                        }

                        boundTexImage = true;
                        glApi.BindTexture(GlConsts.GL_TEXTURE_2D, 0);

                        bindings.Add(new TileBinding
                        {
                            EglDisplayHandle = eglDisplay,
                            OpenedTexture = openedTex,
                            Pbuffer = pbuffer,
                            GlTextureId = (uint)glTex,
                            Bounds = tile.Bounds,
                            Rotation = tile.Rotation,
                            TexWidth = tile.TexWidth,
                            TexHeight = tile.TexHeight
                        });
                    }
                    catch
                    {
                        if (boundTexImage && pbuffer != IntPtr.Zero)
                        {
                            displayCache.EglReleaseTexImage!(eglDisplay, pbuffer, EglConsts.EGL_BACK_BUFFER);
                        }
                        if (glTex != 0)
                        {
                            glApi.BindTexture(GlConsts.GL_TEXTURE_2D, 0);
                            glApi.DeleteTexture(glTex);
                        }
                        if (pbuffer != IntPtr.Zero)
                        {
                            eglApi.DestroySurface(eglDisplay, pbuffer);
                        }
                        openedTex?.Dispose();
                        throw;
                    }
                }
            }

            // Platform API lease is now closed: sync Skia's GL state before wrapping or drawing.
            if (touchedGlTextureBinding)
            {
                lease.GrContext.ResetContext(GRGlBackendState.TextureBinding);
            }

            foreach (TileBinding binding in bindings)
            {
                GRGlTextureInfo glInfo = new((uint)GlConsts.GL_TEXTURE_2D, binding.GlTextureId, GL_BGRA8_EXT);
                GRBackendTexture backendTexture = new(binding.TexWidth, binding.TexHeight, false, glInfo);
                SKImage? image = SKImage.FromTexture(
                    lease.GrContext, backendTexture, GRSurfaceOrigin.TopLeft, SKColorType.Bgra8888, SKAlphaType.Opaque);
                if (image == null)
                {
                    backendTexture.Dispose();
                    throw new InvalidOperationException("SKImage.FromTexture returned null for shared D3D11 tile.");
                }

                binding.BackendTexture = backendTexture;
                binding.Image = image;
            }

            _boundGrContext = lease.GrContext;
            _boundEglDisplay = ownerDisplay;
            _boundEglContext = ownerContext;
            _boundEglContextHandle = ownerContextHandle;
            _boundDisplayCache = displayCache;
            Interlocked.Add(ref _activeBindingCount, bindings.Count);
            Interlocked.Increment(ref _gpuImportSuccessCount);
            return bindings;
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "D3D11->ANGLE texture import failed; using frozen CPU readback.");
            if (bindings.Count > 0)
            {
                TeardownPartialBindingsAfterImportFailure(lease, bindings, ownerDisplay, ownerContext, displayCache);
            }
            else if (touchedGlTextureBinding)
            {
                try { lease.GrContext.ResetContext(GRGlBackendState.TextureBinding); } catch { }
            }
            return null;
        }
    }

    private static void TeardownPartialBindingsAfterImportFailure(
        ISkiaSharpApiLease lease,
        List<TileBinding> bindings,
        EglDisplay? ownerDisplay,
        EglContext? ownerContext,
        DisplayInteropCache? displayCache)
    {
        foreach (TileBinding b in bindings)
        {
            b.Image?.Dispose();
            b.Image = null;
            b.BackendTexture?.Dispose();
            b.BackendTexture = null;
        }

        bool destroyedOnCurrentLease = false;
        try
        {
            using ISkiaSharpPlatformGraphicsApiLease? api = lease.TryLeasePlatformGraphicsApi();
            if (api?.Context is EglContext egl && ownerDisplay != null && displayCache != null &&
                ReferenceEquals(egl.Display, ownerDisplay) && !egl.IsLost && !egl.Display.IsLost)
            {
                DestroyEglAndGlObjects(egl, displayCache, bindings);
                destroyedOnCurrentLease = true;
            }
        }
        catch
        {
        }

        // Never call ownerContext.EnsureCurrent() while holding _sync and an active ISkiaSharpApiLease;
        // if the current lease could not destroy the partial bindings, abandon them safely.
        if (!destroyedOnCurrentLease)
        {
            AbandonBindingsLocked(bindings);
        }

        try { lease.GrContext?.ResetContext(GRGlBackendState.TextureBinding); } catch { }

        foreach (TileBinding b in bindings)
        {
            b.OpenedTexture?.Dispose();
            b.OpenedTexture = null;
        }
    }

    private static bool TryTeardownBindingsOnCurrentLeaseLocked(
        ISkiaSharpApiLease lease,
        List<TileBinding> bindings,
        GRContext? ownerGrContext,
        EglDisplay? ownerDisplay,
        EglContext? ownerContext,
        IntPtr ownerContextHandle,
        DisplayInteropCache? displayCache,
        List<DxgiPreviewResource>? replacementResources)
    {
        if (lease.GrContext == null || lease.GrContext.IsAbandoned || !ReferenceEquals(lease.GrContext, ownerGrContext))
        {
            return false;
        }

        bool compatible = false;
        try
        {
            using ISkiaSharpPlatformGraphicsApiLease? probe = lease.TryLeasePlatformGraphicsApi();
            if (probe?.Context is EglContext egl && ReferenceEquals(egl.Display, ownerDisplay) &&
                !egl.IsLost && !egl.Display.IsLost &&
                (egl.Context == ownerContextHandle || (ownerContext != null && egl.IsSharedWith(ownerContext))))
            {
                compatible = true;
            }
        }
        catch
        {
            return false;
        }

        if (!compatible)
        {
            return false;
        }

        // Wait for all submitted Skia GPU draws referencing these textures to finish before tearing down GL/EGL/D3D objects.
        try
        {
            lease.GrContext.Flush(submit: true, synchronous: true);
        }
        catch
        {
        }

        foreach (TileBinding b in bindings)
        {
            b.Image?.Dispose();
            b.Image = null;
            b.BackendTexture?.Dispose();
            b.BackendTexture = null;
        }

        try
        {
            using ISkiaSharpPlatformGraphicsApiLease? api = lease.TryLeasePlatformGraphicsApi();
            if (api?.Context is EglContext egl && displayCache != null && !egl.IsLost && !egl.Display.IsLost)
            {
                DestroyEglAndGlObjects(egl, displayCache, bindings);
            }
        }
        catch
        {
        }

        try
        {
            lease.GrContext.ResetContext(GRGlBackendState.TextureBinding);
        }
        catch
        {
        }

        ReleaseNativeOwners(bindings, replacementResources);
        return true;
    }

    /// <summary>Returns true only when ANGLE's GPU work on the bindings was seen to finish.</summary>
    private static bool TeardownBindingsOnOwnerOrLostContext(
        List<TileBinding> bindings,
        GRContext? ownerGrContext,
        EglDisplay? ownerDisplay,
        EglContext? ownerContext,
        DisplayInteropCache? displayCache,
        List<DxgiPreviewResource>? replacementResources)
    {
        bool contextLost = ownerGrContext == null || ownerGrContext.IsAbandoned ||
            ownerDisplay == null || ownerDisplay.IsLost ||
            ownerContext == null || ownerContext.IsLost;

        bool gpuWorkFinished = false;
        if (contextLost || displayCache == null)
        {
            // Explicit lost-context contract: never delete GL/EGL objects through an unrelated context.
            foreach (TileBinding b in bindings)
            {
                b.Image?.Dispose();
                b.Image = null;
                b.BackendTexture?.Dispose();
                b.BackendTexture = null;
                b.Pbuffer = IntPtr.Zero;
                b.GlTextureId = 0;
            }
            Interlocked.Increment(ref _lostContextAbandonmentCount);
        }
        else
        {
            gpuWorkFinished = DestroyOrAbandonOnOwnerContext(ownerGrContext, ownerContext!, displayCache, bindings);
        }

        ReleaseNativeOwners(bindings, replacementResources);
        return gpuWorkFinished;
    }

    /// <summary>
    /// Tears the bindings down on their owner context (not the render thread) and returns true only when ANGLE's GPU
    /// work on them was seen to finish. The owner context, and with it the EGL lock the render thread needs, is held
    /// only for short steps: never across a GPU wait, and every GPU wait has a deadline. A synchronous Skia flush or
    /// glFinish() has none, and once never returned while holding that lock.
    /// </summary>
    private static bool DestroyOrAbandonOnOwnerContext(
        GRContext? ownerGrContext,
        EglContext ownerContext,
        DisplayInteropCache displayCache,
        List<TileBinding> bindings)
    {
        if (ownerContext.IsLost || ownerContext.Display.IsLost)
        {
            AbandonBindingsLocked(bindings);
            return false;
        }

        // Step 1: submit Skia's queued draws without waiting, free Skia's wrappers, and fence the submitted work.
        GlFenceApi? fenceApi = null;
        IntPtr fence = IntPtr.Zero;
        try
        {
            using (ownerContext.EnsureCurrent())
            {
                if (ownerGrContext != null && !ownerGrContext.IsAbandoned)
                {
                    try { ownerGrContext.Flush(submit: true, synchronous: false); } catch { }
                }

                foreach (TileBinding b in bindings)
                {
                    b.Image?.Dispose();
                    b.Image = null;
                    b.BackendTexture?.Dispose();
                    b.BackendTexture = null;
                }

                fenceApi = GlFenceApi.TryGet(ownerContext);
                if (fenceApi != null)
                {
                    fence = fenceApi.FenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
                }
            }
        }
        catch
        {
            AbandonBindingsLocked(bindings);
            return false;
        }

        // Step 2: wait for the fence, up to a deadline, without holding the context between checks.
        bool gpuWorkFinished = fence != IntPtr.Zero && WaitForFence(ownerContext, fenceApi!, fence);

        // Step 3: destroy. GL and EGL defer freeing objects the GPU still uses, so this is safe even when the wait
        // ran out; the caller then keeps the textures out of the pool.
        try
        {
            using (ownerContext.EnsureCurrent())
            {
                if (fence != IntPtr.Zero)
                {
                    try { fenceApi!.DeleteSync(fence); } catch { }
                }

                if (ownerContext.IsLost || ownerContext.Display.IsLost)
                {
                    AbandonBindingsLocked(bindings);
                    return false;
                }

                try
                {
                    DestroyEglAndGlObjects(ownerContext, displayCache, bindings);
                }
                finally
                {
                    if (ownerGrContext != null && !ownerGrContext.IsAbandoned)
                    {
                        try { ownerGrContext.ResetContext(GRGlBackendState.TextureBinding); } catch { }
                    }
                }
            }
        }
        catch
        {
            AbandonBindingsLocked(bindings);
            return false;
        }

        return gpuWorkFinished;
    }

    private static bool WaitForFence(EglContext ownerContext, GlFenceApi fenceApi, IntPtr fence)
    {
        long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * GpuFenceTimeoutMs / 1000;
        uint flags = GL_SYNC_FLUSH_COMMANDS_BIT;
        while (true)
        {
            uint status;
            try
            {
                if (ownerContext.IsLost || ownerContext.Display.IsLost) return false;

                using (ownerContext.EnsureCurrent())
                {
                    status = fenceApi.ClientWaitSync(fence, flags, 0);
                }
            }
            catch
            {
                return false;
            }

            if (Volatile.Read(ref _forceGpuFenceTimeoutForTesting) != 0) status = GL_TIMEOUT_EXPIRED;
            if (status is GL_ALREADY_SIGNALED or GL_CONDITION_SATISFIED) return true;
            if (status != GL_TIMEOUT_EXPIRED || Stopwatch.GetTimestamp() >= deadline) return false;

            flags = 0;
            Thread.Sleep(1);
        }
    }

    private static void AbandonBindingsLocked(List<TileBinding> bindings)
    {
        foreach (TileBinding b in bindings)
        {
            b.Image?.Dispose();
            b.Image = null;
            b.BackendTexture?.Dispose();
            b.BackendTexture = null;
            b.Pbuffer = IntPtr.Zero;
            b.GlTextureId = 0;
        }
        Interlocked.Increment(ref _lostContextAbandonmentCount);
    }

    private static void DestroyEglAndGlObjects(EglContext egl, DisplayInteropCache displayCache, List<TileBinding> bindings)
    {
        IntPtr display = egl.Display.Handle;
        EglInterface eglApi = egl.Display.EglInterface;
        GlInterface glApi = egl.GlInterface;

        foreach (TileBinding b in bindings)
        {
            if (b.EglDisplayHandle != display) continue;

            // EGL 1.5 spec order: release bound pbuffer texture before deleting GL texture and destroying pbuffer.
            if (b.Pbuffer != IntPtr.Zero)
            {
                displayCache.EglReleaseTexImage!(display, b.Pbuffer, EglConsts.EGL_BACK_BUFFER);
            }

            if (b.GlTextureId != 0)
            {
                glApi.DeleteTexture((int)b.GlTextureId);
                b.GlTextureId = 0;
            }

            if (b.Pbuffer != IntPtr.Zero)
            {
                eglApi.DestroySurface(display, b.Pbuffer);
                b.Pbuffer = IntPtr.Zero;
            }
        }
    }

    private static void ReleaseNativeOwners(List<TileBinding> bindings, List<DxgiPreviewResource>? replacementResources)
    {
        foreach (TileBinding b in bindings)
        {
            b.OpenedTexture?.Dispose();
            b.OpenedTexture = null;
        }

        if (replacementResources != null)
        {
            foreach (DxgiPreviewResource res in replacementResources)
            {
                res.Dispose();
            }
        }

        Interlocked.Add(ref _activeBindingCount, -bindings.Count);
    }

    private void DisposeFallbacksLocked()
    {
        _softwareFallbackImage?.Dispose();
        _softwareFallbackImage = null;
        _softwareFallbackBitmap?.Dispose();
        _softwareFallbackBitmap = null;
        _nonSkiaFallbackBitmap?.Dispose();
        _nonSkiaFallbackBitmap = null;
    }

    private static ID3D11Device1? TryQueryDevice1(ID3D11Device device)
    {
        try
        {
            return device.QueryInterface<ID3D11Device1>();
        }
        catch
        {
            return null;
        }
    }

    private static ID3D11Texture2D? OpenSharedPreviewTexture(
        ID3D11Device angleDevice,
        ID3D11Device1? angleDevice1,
        IntPtr handle,
        bool isNtHandle)
    {
        if (handle == IntPtr.Zero) return null;

        if (isNtHandle)
        {
            return angleDevice1?.OpenSharedResource1<ID3D11Texture2D>(handle);
        }

        return angleDevice.OpenSharedResource<ID3D11Texture2D>(handle);
    }

    private static DisplayInteropCache GetOrCreateDisplayCache(EglDisplay display)
    {
        return DisplayCaches.GetValue(display, static d => CreateDisplayCache(d));
    }

    private static DisplayInteropCache CreateDisplayCache(EglDisplay display)
    {
        try
        {
            IntPtr handle = display.Handle;
            EglInterface eglApi = display.EglInterface;
            if (handle == IntPtr.Zero)
            {
                return DisplayInteropCache.Unsupported;
            }

            string? extensions = eglApi.QueryString(handle, EglConsts.EGL_EXTENSIONS);
            if (!HasExtensionToken(extensions, RequiredD3DTextureClientBufferExtension))
            {
                return DisplayInteropCache.Unsupported;
            }

            IntPtr releasePtr = ResolveEglProc(eglApi, "eglReleaseTexImage");
            if (releasePtr == IntPtr.Zero)
            {
                return DisplayInteropCache.Unsupported;
            }

            EglReleaseTexImageDelegate releaseTexImage = Marshal.GetDelegateForFunctionPointer<EglReleaseTexImageDelegate>(releasePtr);

            int[] attribs =
            [
                EglConsts.EGL_SURFACE_TYPE, EglConsts.EGL_PBUFFER_BIT,
                EglConsts.EGL_RED_SIZE, 8,
                EglConsts.EGL_GREEN_SIZE, 8,
                EglConsts.EGL_BLUE_SIZE, 8,
                EglConsts.EGL_ALPHA_SIZE, 8,
                EGL_BIND_TO_TEXTURE_RGBA, EglConsts.EGL_TRUE,
                EglConsts.EGL_RENDERABLE_TYPE, EglConsts.EGL_OPENGL_ES2_BIT,
                EglConsts.EGL_NONE
            ];

            IntPtr[] configs = new IntPtr[1];
            if (!eglApi.ChooseConfigs(handle, attribs, configs, 1, out int numConfigs) ||
                numConfigs <= 0 || configs[0] == IntPtr.Zero)
            {
                return DisplayInteropCache.Unsupported;
            }

            return new DisplayInteropCache(true, configs[0], releaseTexImage);
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "ANGLE EGL display capability probe failed.");
            return DisplayInteropCache.Unsupported;
        }
    }

    private static bool HasExtensionToken(string? extensions, string required)
    {
        if (string.IsNullOrWhiteSpace(extensions)) return false;

        foreach (string token in extensions.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(token, required, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static IntPtr ResolveEglProc(EglInterface eglApi, string name)
    {
        IntPtr ansi = Marshal.StringToHGlobalAnsi(name);
        try
        {
            return eglApi.GetProcAddress(ansi);
        }
        finally
        {
            Marshal.FreeHGlobal(ansi);
        }
    }

    private sealed class DisplayInteropCache(bool isSupported, IntPtr eglConfig, EglReleaseTexImageDelegate? eglReleaseTexImage)
    {
        public static readonly DisplayInteropCache Unsupported = new(false, IntPtr.Zero, null);

        public bool IsSupported { get; } = isSupported;
        public IntPtr EglConfig { get; } = eglConfig;
        public EglReleaseTexImageDelegate? EglReleaseTexImage { get; } = eglReleaseTexImage;
    }

    private sealed class TileBinding
    {
        public IntPtr EglDisplayHandle;
        public ID3D11Texture2D? OpenedTexture;
        public IntPtr Pbuffer;
        public uint GlTextureId;
        public GRBackendTexture? BackendTexture;
        public SKImage? Image;
        public System.Drawing.Rectangle Bounds;
        public ModeRotation Rotation;
        public int TexWidth;
        public int TexHeight;
    }

    /// <summary>The GL fence entry points of one context's <see cref="GlInterface"/>; null on a context without them.</summary>
    private sealed class GlFenceApi
    {
        private static readonly ConditionalWeakTable<GlInterface, GlFenceApi?[]> Cache = new();

        private GlFenceApi(GlFenceSyncDelegate fenceSync, GlClientWaitSyncDelegate clientWaitSync, GlDeleteSyncDelegate deleteSync)
        {
            FenceSync = fenceSync;
            ClientWaitSync = clientWaitSync;
            DeleteSync = deleteSync;
        }

        public GlFenceSyncDelegate FenceSync { get; }
        public GlClientWaitSyncDelegate ClientWaitSync { get; }
        public GlDeleteSyncDelegate DeleteSync { get; }

        public static GlFenceApi? TryGet(EglContext context)
        {
            if (context.Version.Major < 3) return null;

            // A one-element array so a context without the entry points is cached as null too.
            return Cache.GetValue(context.GlInterface, static gl => [Resolve(gl)])[0];
        }

        private static GlFenceApi? Resolve(GlInterface gl)
        {
            try
            {
                IntPtr fenceSync = gl.GetProcAddress("glFenceSync");
                IntPtr clientWaitSync = gl.GetProcAddress("glClientWaitSync");
                IntPtr deleteSync = gl.GetProcAddress("glDeleteSync");
                if (fenceSync == IntPtr.Zero || clientWaitSync == IntPtr.Zero || deleteSync == IntPtr.Zero)
                {
                    return null;
                }

                return new GlFenceApi(
                    Marshal.GetDelegateForFunctionPointer<GlFenceSyncDelegate>(fenceSync),
                    Marshal.GetDelegateForFunctionPointer<GlClientWaitSyncDelegate>(clientWaitSync),
                    Marshal.GetDelegateForFunctionPointer<GlDeleteSyncDelegate>(deleteSync));
            }
            catch
            {
                return null;
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglReleaseTexImageDelegate(IntPtr dpy, IntPtr surface, int buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr GlFenceSyncDelegate(uint condition, uint flags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint GlClientWaitSyncDelegate(IntPtr sync, uint flags, ulong timeout);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GlDeleteSyncDelegate(IntPtr sync);
}
