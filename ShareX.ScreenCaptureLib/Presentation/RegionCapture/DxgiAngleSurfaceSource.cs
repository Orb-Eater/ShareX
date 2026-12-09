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
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Avalonia.Threading;
using ShareX.HelpersLib;
using ShareX.ImageEditor.Presentation.Controls;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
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
    // Normal UI-thread teardown is routed onto Avalonia's compositor/render thread (where synchronous Skia flush is
    // serialized with rendering/dcomp), while the UI thread's wait stays bounded by TeardownWaitTimeoutMs.
    private const int GpuFenceTimeoutMs = 500;
    private const int TeardownWaitTimeoutMs = 1000;
    private const int ServerCompositorLockTimeoutMs = 400;
    private static int _loggedMissingCommitMethod;

    // OpenGL ES 3.0 sync objects (core in ES 3.0, which Avalonia's ANGLE contexts use).
    private const uint GL_SYNC_GPU_COMMANDS_COMPLETE = 0x9117;
    private const uint GL_SYNC_FLUSH_COMMANDS_BIT = 0x00000001;
    private const uint GL_ALREADY_SIGNALED = 0x911A;
    private const uint GL_TIMEOUT_EXPIRED = 0x911B;
    private const uint GL_CONDITION_SATISFIED = 0x911C;

    // Scoped strictly to each live Avalonia EglDisplay object lifetime so recreated displays never inherit stale symbols/configs.
    private static readonly ConditionalWeakTable<EglDisplay, DisplayInteropCache> DisplayCaches = new();
    private static readonly object DeferredCleanupSync = new();
    private static readonly List<DeferredEglEntry> DeferredEglCleanups = [];
    private static int _pendingDeferredEglCleanupCount;

    private static readonly object CompositorReflectionSync = new();
    private static int _compositorReflectionInitialized;
    private static FieldInfo? _compositorServerField;
    private static FieldInfo? _serverCompositorLockField;
    private static MethodInfo? _compositorInvokeServerJobMethod;
    private static MethodInfo? _compositorCommitMethod;

    private static int _activeBindingCount;
    private static int _gpuImportSuccessCount;
    private static int _cpuFallbackRenderCount;
    private static int _nonSkiaFallbackRenderCount;
    private static int _contextReplacementReimportCount;
    private static int _renderThreadRetirementCount;
    private static int _lostContextAbandonmentCount;
    private static int _offUiThreadTeardownCount;
    private static int _compositorThreadTeardownCount;

    public static int PendingDeferredCleanupCount => Volatile.Read(ref _pendingDeferredEglCleanupCount);
    internal static int ActiveBindingCount => Volatile.Read(ref _activeBindingCount);
    internal static int GpuImportSuccessCount => Volatile.Read(ref _gpuImportSuccessCount);
    internal static int CpuFallbackRenderCount => Volatile.Read(ref _cpuFallbackRenderCount);
    internal static int NonSkiaFallbackRenderCount => Volatile.Read(ref _nonSkiaFallbackRenderCount);
    internal static int ContextReplacementReimportCount => Volatile.Read(ref _contextReplacementReimportCount);
    internal static int RenderThreadRetirementCount => Volatile.Read(ref _renderThreadRetirementCount);
    internal static int LostContextAbandonmentCount => Volatile.Read(ref _lostContextAbandonmentCount);

    /// <summary>Owner-context teardowns that ran off the UI thread because the UI thread could not take them.</summary>
    internal static int OffUiThreadTeardownCount => Volatile.Read(ref _offUiThreadTeardownCount);

    /// <summary>Owner-context teardowns executed on Avalonia's compositor/render thread via InvokeServerJobAsync.</summary>
    internal static int CompositorThreadTeardownCount => Volatile.Read(ref _compositorThreadTeardownCount);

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
        Volatile.Write(ref _compositorThreadTeardownCount, 0);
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
    /// One teardown of detached bindings on their owner context. It runs exactly once, preferably on Avalonia's
    /// compositor/render thread (same thread that owns WinUiCompositorConnection/dcomp, EglContext, and GRContext)
    /// so the UI thread never calls ANGLE/EGL/D3D11 concurrently with DirectComposition. Falls back to the bounded
    /// off-render-thread path only when no Avalonia Compositor is available (e.g. headless unit tests or shutdown).
    /// </summary>
    private sealed class OwnerContextTeardown(DetachedBindings bindings, Action? onDone = null)
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _claimed;
        private int _scheduledOnCompositor;
        private volatile bool _gpuWorkFinished;

        public Task Completion => _done.Task;

        /// <summary>True once ANGLE has provably finished all GPU work on the bindings (their textures may be pooled).</summary>
        public bool GpuWorkFinished => _gpuWorkFinished;

        public bool IsClaimed => Volatile.Read(ref _claimed) != 0;

        public bool TryClaimCompositorSchedule() =>
            Volatile.Read(ref _claimed) == 0 && Interlocked.Exchange(ref _scheduledOnCompositor, 1) == 0;

        public void ReleaseCompositorScheduleOnFailure() => Volatile.Write(ref _scheduledOnCompositor, 0);

        /// <summary>Runs the teardown on Avalonia's compositor/render thread unless already claimed.</summary>
        public bool TryRunOnCompositorThread()
        {
            if (Interlocked.Exchange(ref _claimed, 1) != 0) return false;

            try
            {
                _gpuWorkFinished = TeardownBindingsOnCompositorThread(bindings.Bindings, bindings.OwnerGrContext,
                    bindings.OwnerDisplay, bindings.OwnerContext, bindings.DisplayCache, bindings.ReplacementResources);
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "ANGLE compositor-thread teardown failed.");
            }
            finally
            {
                try { onDone?.Invoke(); } catch { }
                _done.TrySetResult();
            }

            return true;
        }

        /// <summary>Runs the teardown via the fallback off-compositor path unless already claimed.</summary>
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

    // Schedule ANGLE teardown on Avalonia's compositor/render thread (WinUiCompositorConnection on Windows) so it runs
    // serially with both ServerCompositor rendering and DirectComposition (dcomp) on the shared ANGLE D3D11 device.
    // Running ANGLE/D3D11 calls directly on the UI thread can race dcomp's CoreMessaging callbacks and deadlock the UI
    // thread (and all WM_HOTKEY processing) inside D3D11's device critical section.
    private static bool TryScheduleOnCompositorFromUi(OwnerContextTeardown teardown, out Compositor? compositor)
    {
        compositor = null;
        if (teardown.IsClaimed)
        {
            return true;
        }

        EnsureCompositorReflectionInitialized();
        Compositor? comp = Compositor.TryGetDefaultCompositor();
        MethodInfo? invokeMethod = _compositorInvokeServerJobMethod;
        if (comp == null || invokeMethod == null)
        {
            return false;
        }

        compositor = comp;
        if (teardown.TryClaimCompositorSchedule())
        {
            try
            {
                Action serverJob = () => teardown.TryRunOnCompositorThread();
                if (invokeMethod.Invoke(comp, [serverJob, false]) is Task serverTask)
                {
                    _ = serverTask.ContinueWith(
                        static t => _ = t.Exception,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                }
                else
                {
                    teardown.ReleaseCompositorScheduleOnFailure();
                    compositor = null;
                    return false;
                }
            }
            catch
            {
                teardown.ReleaseCompositorScheduleOnFailure();
                compositor = null;
                return false;
            }
        }

        return true;
    }

    private static bool TryFlushCompositorCommit(Compositor? comp)
    {
        if (comp == null)
        {
            return false;
        }

        MethodInfo? commitMethod = _compositorCommitMethod;
        if (commitMethod == null)
        {
            if (Interlocked.Exchange(ref _loggedMissingCommitMethod, 1) == 0)
            {
                DebugHelper.WriteLine("ANGLE teardown: Compositor.Commit() reflection handle missing; skipping synchronous UI wait.");
            }
            return false;
        }

        try
        {
            commitMethod.Invoke(comp, null);
            return true;
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "ANGLE teardown: Compositor.Commit() failed; skipping synchronous UI wait.");
            return false;
        }
    }

    internal static void WaitForAsyncParkCleanup(Task? cleanupTask, bool onUiThread)
    {
        if (cleanupTask == null || cleanupTask.IsCompleted)
        {
            return;
        }

        bool commitFlushed = true;
        if (onUiThread && IsUiThread())
        {
            EnsureCompositorReflectionInitialized();
            Compositor? comp = Compositor.TryGetDefaultCompositor();
            if (comp != null)
            {
                commitFlushed = TryFlushCompositorCommit(comp);
            }
        }

        if (onUiThread && !commitFlushed)
        {
            return;
        }

        try
        {
            if (!cleanupTask.Wait(TeardownWaitTimeoutMs))
            {
                DebugHelper.WriteLine($"ANGLE teardown: shutdown wait for in-flight async park cleanup timed out after {TeardownWaitTimeoutMs} ms.");
            }
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "ANGLE teardown: shutdown wait for in-flight async park cleanup faulted.");
        }
    }

    private static int CountUnclaimedTeardowns(OwnerContextTeardown[]? teardowns)
    {
        if (teardowns == null) return 0;
        int unclaimed = 0;
        foreach (OwnerContextTeardown t in teardowns)
        {
            if (!t.IsClaimed) unclaimed++;
        }
        return unclaimed;
    }

    private static void StartOnUiThread(OwnerContextTeardown teardown)
    {
        if (IsUiThread())
        {
            if (!TryScheduleOnCompositorFromUi(teardown, out _))
            {
                teardown.TryRun();
            }
            return;
        }

        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!TryScheduleOnCompositorFromUi(teardown, out _))
                {
                    teardown.TryRun();
                }
            }, DispatcherPriority.Send);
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
        bool onUiThread = IsUiThread();
        List<Task> waits = [];
        Compositor? compositorToFlush = null;
        bool hasPendingCompositorWork = false;

        if (teardowns != null)
        {
            foreach (OwnerContextTeardown teardown in teardowns)
            {
                if (onUiThread)
                {
                    if (!teardown.IsClaimed)
                    {
                        if (TryScheduleOnCompositorFromUi(teardown, out Compositor? comp))
                        {
                            if (comp != null && !teardown.Completion.IsCompleted)
                            {
                                compositorToFlush ??= comp;
                                hasPendingCompositorWork = true;
                            }
                        }
                        else
                        {
                            teardown.TryRun();
                        }
                    }
                }
                else if (ReferenceEquals(teardown, ownTeardown))
                {
                    StartOnUiThread(ownTeardown);
                }

                waits.Add(teardown.Completion);
            }
        }

        if (pendingTeardowns != null)
        {
            waits.AddRange(pendingTeardowns);
        }

        bool commitFlushed = true;
        if (onUiThread && hasPendingCompositorWork)
        {
            commitFlushed = TryFlushCompositorCommit(compositorToFlush);
        }

        bool teardownsFinished = (onUiThread && hasPendingCompositorWork && !commitFlushed)
            ? WaitAll(waits, 0)
            : WaitAll(waits, TeardownWaitTimeoutMs);

        if (onUiThread && !teardownsFinished && commitFlushed)
        {
            DebugHelper.WriteLine($"ANGLE teardown: UI-thread Dispose timed out after {TeardownWaitTimeoutMs} ms waiting on compositor teardown (unclaimed={CountUnclaimedTeardowns(teardowns)}); forbidding texture pooling.");
        }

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

    /// <summary>
    /// Non-blocking UI-thread disposal for parked <see cref="RegionCaptureWindow"/> cleanup: schedules ANGLE/EGL
    /// teardown on Avalonia's compositor/render thread and disposes <paramref name="snapshot"/> only after teardown
    /// finishes (or after <see cref="TeardownWaitTimeoutMs"/> with texture pooling forbidden), so the UI thread never
    /// touches ANGLE/D3D11 or stalls hotkey dispatch.
    /// </summary>
    internal Task DisposeAsyncAndReleaseSnapshot(DxgiGpuDesktopSnapshot? snapshot)
    {
        OwnerContextTeardown? ownTeardown = null;
        OwnerContextTeardown[]? teardowns;
        bool finishedTeardownLeftGpuWork;
        List<DxgiPreviewResource>? pendingReplacements;
        Task[]? pendingTeardowns;
        SKImage? fallbackImage;
        SKBitmap? fallbackBitmap;
        Bitmap? nonSkiaFallback;

        lock (_sync)
        {
            _retiring = true;
            _retired = true;
            if (DetachActiveBindingsLocked() is { } active)
            {
                ownTeardown = new OwnerContextTeardown(active);
                (_ownerContextTeardowns ??= []).Add(ownTeardown);
            }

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
        fallbackImage?.Dispose();
        fallbackBitmap?.Dispose();
        nonSkiaFallback?.Dispose();

        bool onUiThread = IsUiThread();
        List<Task> waits = [];
        if (teardowns != null)
        {
            foreach (OwnerContextTeardown teardown in teardowns)
            {
                if (onUiThread)
                {
                    if (!teardown.IsClaimed && !TryScheduleOnCompositorFromUi(teardown, out _))
                    {
                        teardown.TryRun();
                    }
                }
                else if (ReferenceEquals(teardown, ownTeardown))
                {
                    StartOnUiThread(ownTeardown);
                }

                waits.Add(teardown.Completion);
            }
        }

        if (pendingTeardowns != null)
        {
            waits.AddRange(pendingTeardowns);
        }

        if (waits.Count == 0)
        {
            if (finishedTeardownLeftGpuWork ||
                Volatile.Read(ref _lostContextAbandonmentCount) != _abandonmentsAtStart)
            {
                _snapshot.ForbidTexturePooling();
            }

            snapshot?.Dispose();
            return Task.CompletedTask;
        }

        return ReleaseSnapshotAfterTeardownsAsync(waits, teardowns, finishedTeardownLeftGpuWork, snapshot);
    }

    private async Task ReleaseSnapshotAfterTeardownsAsync(
        List<Task> waits,
        OwnerContextTeardown[]? teardowns,
        bool finishedTeardownLeftGpuWork,
        DxgiGpuDesktopSnapshot? snapshot)
    {
        try
        {
            Task all = Task.WhenAll(waits);
            using CancellationTokenSource delayCts = new();
            Task timeoutTask = Task.Delay(TeardownWaitTimeoutMs, delayCts.Token);
            Task completed = await Task.WhenAny(all, timeoutTask).ConfigureAwait(false);
            if (ReferenceEquals(completed, all))
            {
                delayCts.Cancel();
            }

            bool teardownsFinished = ReferenceEquals(completed, all) && all.IsCompletedSuccessfully;
            if (!teardownsFinished)
            {
                DebugHelper.WriteLine($"ANGLE teardown: async parked cleanup reached {TeardownWaitTimeoutMs} ms deadline before compositor teardown completed (unclaimed={CountUnclaimedTeardowns(teardowns)}); forbidding texture pooling.");
            }

            bool gpuWorkFinished = !finishedTeardownLeftGpuWork;
            if (teardowns != null)
            {
                foreach (OwnerContextTeardown teardown in teardowns)
                {
                    gpuWorkFinished &= teardown.Completion.IsCompleted && teardown.GpuWorkFinished;
                }
            }

            if (!teardownsFinished || !gpuWorkFinished ||
                Volatile.Read(ref _lostContextAbandonmentCount) != _abandonmentsAtStart)
            {
                _snapshot.ForbidTexturePooling();
            }
        }
        catch
        {
            _snapshot.ForbidTexturePooling();
        }
        finally
        {
            try
            {
                snapshot?.Dispose();
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "Deferred DXGI snapshot disposal failed.");
            }
        }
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

                if (IsGrContextAlive(lease.GrContext) && OperatingSystem.IsWindows())
                {
                    if (Volatile.Read(ref _pendingDeferredEglCleanupCount) > 0)
                    {
                        TryDrainDeferredCleanupsOnLease(lease);
                    }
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
        if (!IsGrContextAlive(lease.GrContext) || !ReferenceEquals(lease.GrContext, _boundGrContext))
        {
            return false;
        }

        try
        {
            using ISkiaSharpPlatformGraphicsApiLease? api = TryLeasePlatformApiIfAlive(lease);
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
            bool eglLost = old.OwnerDisplay == null || old.OwnerDisplay.IsLost ||
                old.OwnerContext == null || old.OwnerContext.IsLost ||
                old.DisplayCache == null;

            if (eglLost)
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
            using ISkiaSharpPlatformGraphicsApiLease? probe = TryLeasePlatformApiIfAlive(lease);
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

        bool grLockTaken = false;
        bool ownerFlushed = false;
        try
        {
            if (old.OwnerGrContext != null && !ReferenceEquals(old.OwnerGrContext, lease.GrContext))
            {
                Monitor.Enter(old.OwnerGrContext, ref grLockTaken);
            }

            if (IsGrContextAlive(old.OwnerGrContext))
            {
                try
                {
                    old.OwnerGrContext.ResetContext();
                    old.OwnerGrContext.Flush(submit: true, synchronous: true);
                    ownerFlushed = true;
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
                using ISkiaSharpPlatformGraphicsApiLease? api = TryLeasePlatformApiIfAlive(lease);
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
                EnqueueOrAbandonEglOnlyBindings(old.OwnerContext, old.OwnerDisplay, old.DisplayCache, old.Bindings, ownerFlushed: ownerFlushed);
            }
        }
        finally
        {
            if (IsGrContextAlive(old.OwnerGrContext))
            {
                try { old.OwnerGrContext.ResetContext(GRGlBackendState.All); } catch { }
            }

            if (grLockTaken)
            {
                Monitor.Exit(old.OwnerGrContext!);
            }

            if (IsGrContextAlive(lease.GrContext) &&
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
        if (!OperatingSystem.IsWindows() || !IsGrContextAlive(lease.GrContext))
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
            using (ISkiaSharpPlatformGraphicsApiLease? api = TryLeasePlatformApiIfAlive(lease))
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
            if (touchedGlTextureBinding && IsGrContextAlive(lease.GrContext))
            {
                try { lease.GrContext.ResetContext(GRGlBackendState.TextureBinding); } catch { }
            }

            if (!IsGrContextAlive(lease.GrContext))
            {
                throw new InvalidOperationException("Skia GRContext became unavailable during ANGLE tile import.");
            }

            foreach (TileBinding binding in bindings)
            {
                if (!IsGrContextAlive(lease.GrContext))
                {
                    throw new InvalidOperationException("Skia GRContext became unavailable during ANGLE tile import.");
                }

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
            else if (touchedGlTextureBinding && IsGrContextAlive(lease.GrContext))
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
            using ISkiaSharpPlatformGraphicsApiLease? api = TryLeasePlatformApiIfAlive(lease);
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
        // if the current lease could not destroy the partial bindings, queue them for owner-context cleanup.
        if (!destroyedOnCurrentLease)
        {
            EnqueueOrAbandonEglOnlyBindings(ownerContext, ownerDisplay, displayCache, bindings, ownerFlushed: false);
        }

        if (IsGrContextAlive(lease.GrContext))
        {
            try { lease.GrContext.ResetContext(GRGlBackendState.TextureBinding); } catch { }
        }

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
        if (!IsGrContextAlive(lease.GrContext) || !ReferenceEquals(lease.GrContext, ownerGrContext))
        {
            return false;
        }

        bool compatible = false;
        try
        {
            using ISkiaSharpPlatformGraphicsApiLease? probe = TryLeasePlatformApiIfAlive(lease);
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
        bool ownerFlushed = false;
        if (IsGrContextAlive(lease.GrContext))
        {
            try
            {
                lease.GrContext.Flush(submit: true, synchronous: true);
                ownerFlushed = true;
            }
            catch
            {
            }
        }

        foreach (TileBinding b in bindings)
        {
            b.Image?.Dispose();
            b.Image = null;
            b.BackendTexture?.Dispose();
            b.BackendTexture = null;
        }

        bool destroyedEglObjects = false;
        try
        {
            using ISkiaSharpPlatformGraphicsApiLease? api = TryLeasePlatformApiIfAlive(lease);
            if (api?.Context is EglContext egl && displayCache != null && !egl.IsLost && !egl.Display.IsLost)
            {
                DestroyEglAndGlObjects(egl, displayCache, bindings);
                if (Volatile.Read(ref _pendingDeferredEglCleanupCount) > 0)
                {
                    DrainDeferredCleanupsForCurrentContext(egl);
                }
                destroyedEglObjects = true;
            }
        }
        catch
        {
        }

        if (!destroyedEglObjects)
        {
            EnqueueOrAbandonEglOnlyBindings(ownerContext, ownerDisplay, displayCache, bindings, ownerFlushed: ownerFlushed);
        }

        if (IsGrContextAlive(lease.GrContext))
        {
            try
            {
                lease.GrContext.ResetContext(GRGlBackendState.TextureBinding);
            }
            catch
            {
            }
        }

        ReleaseNativeOwners(bindings, replacementResources);
        return true;
    }

    /// <summary>
    /// Tears bindings down on Avalonia's compositor/render thread (same thread as WinUiCompositorConnection/dcomp,
    /// ServerCompositor, EglContext, and GRContext). Returns true only when Skia's GPU work was flushed synchronously.
    /// </summary>
    private static bool TeardownBindingsOnCompositorThread(
        List<TileBinding> bindings,
        GRContext? ownerGrContext,
        EglDisplay? ownerDisplay,
        EglContext? ownerContext,
        DisplayInteropCache? displayCache,
        List<DxgiPreviewResource>? replacementResources)
    {
        bool eglLost = ownerDisplay == null || ownerDisplay.IsLost ||
            ownerContext == null || ownerContext.IsLost;

        bool gpuWorkFinished = false;
        bool skiaDisposed = false;
        try
        {
            if (eglLost || displayCache == null)
            {
                AbandonBindingsLocked(bindings);
            }
            else
            {
                using (ownerContext!.EnsureCurrent())
                {
                    bool grLockTaken = false;
                    try
                    {
                        if (ownerGrContext != null)
                        {
                            Monitor.Enter(ownerGrContext, ref grLockTaken);
                        }

                        if (IsGrContextAlive(ownerGrContext))
                        {
                            try
                            {
                                ownerGrContext.Flush(submit: true, synchronous: true);
                                gpuWorkFinished = Volatile.Read(ref _forceGpuFenceTimeoutForTesting) == 0;
                            }
                            catch
                            {
                            }
                        }

                        foreach (TileBinding b in bindings)
                        {
                            b.Image?.Dispose();
                            b.Image = null;
                            b.BackendTexture?.Dispose();
                            b.BackendTexture = null;
                        }
                        skiaDisposed = true;

                        if (!ownerContext.IsLost && !ownerDisplay!.IsLost)
                        {
                            DestroyEglAndGlObjects(ownerContext, displayCache, bindings);
                            if (Volatile.Read(ref _pendingDeferredEglCleanupCount) > 0)
                            {
                                DrainDeferredCleanupsForCurrentContext(ownerContext);
                            }
                        }
                        else
                        {
                            AbandonBindingsLocked(bindings);
                            gpuWorkFinished = false;
                        }
                    }
                    finally
                    {
                        if (IsGrContextAlive(ownerGrContext))
                        {
                            try { ownerGrContext.ResetContext(GRGlBackendState.All); } catch { }
                        }

                        if (grLockTaken)
                        {
                            Monitor.Exit(ownerGrContext!);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "ANGLE compositor-thread teardown threw; abandoning bindings.");
            gpuWorkFinished = false;
            if (ownerContext == null || ownerDisplay == null || ownerContext.IsLost || ownerDisplay.IsLost || skiaDisposed)
            {
                AbandonBindingsLocked(bindings);
            }
            else
            {
                // Matches DeferFullTeardownToCompositor: if EnsureCurrent threw on a live context, do not dispose
                // Skia wrappers without a current GL context (risking native EGL/Skia faults); zero handles and
                // bump abandonment so the snapshot's textures cannot be pooled.
                foreach (TileBinding b in bindings)
                {
                    b.Pbuffer = IntPtr.Zero;
                    b.GlTextureId = 0;
                }
                Interlocked.Increment(ref _lostContextAbandonmentCount);
            }
        }
        finally
        {
            ReleaseNativeOwners(bindings, replacementResources);
            Interlocked.Increment(ref _compositorThreadTeardownCount);
        }

        return gpuWorkFinished;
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
        bool eglLost = ownerDisplay == null || ownerDisplay.IsLost ||
            ownerContext == null || ownerContext.IsLost;

        bool gpuWorkFinished = false;
        if (eglLost || displayCache == null)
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
    /// work on them was seen to finish. Any direct Skia <see cref="GRContext"/> access is serialized with Avalonia's
    /// compositor render lock before entering <see cref="EglContext.EnsureCurrent"/> (matching the render thread's own
    /// lock order) so off-render-thread teardowns cannot corrupt Skia's GL state cache while a window renders.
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
        object? serverLock = TryGetServerCompositorLock();
        bool step1ServerLockTaken = false;
        bool step1Flushed = false;
        int skiaDisposedCount = 0;
        GlFenceApi? fenceApi = null;
        IntPtr fence = IntPtr.Zero;
        try
        {
            if (serverLock == null)
            {
                DeferFullTeardownToCompositor(ownerGrContext, ownerContext, displayCache, bindings);
                return false;
            }

            Monitor.TryEnter(serverLock, ServerCompositorLockTimeoutMs, ref step1ServerLockTaken);
            if (!step1ServerLockTaken)
            {
                // Render thread held ServerCompositor._lock past deadline: hand off Skia wrapper disposal and
                // subsequent EGL/GL teardown to the compositor thread so GrDirectContext is never touched off-lock
                // and GL textures are never deleted while Skia still wraps them.
                DeferFullTeardownToCompositor(ownerGrContext, ownerContext, displayCache, bindings);
                return false;
            }

            try
            {
                using (ownerContext.EnsureCurrent())
                {
                    bool grLockTaken = false;
                    try
                    {
                        if (ownerGrContext != null)
                        {
                            Monitor.Enter(ownerGrContext, ref grLockTaken);
                        }

                        if (IsGrContextAlive(ownerGrContext))
                        {
                            try
                            {
                                ownerGrContext.Flush(submit: true, synchronous: false);
                                step1Flushed = true;
                            }
                            catch
                            {
                            }
                        }

                        for (int i = 0; i < bindings.Count; i++)
                        {
                            TileBinding b = bindings[i];
                            b.Image?.Dispose();
                            b.Image = null;
                            b.BackendTexture?.Dispose();
                            b.BackendTexture = null;
                            skiaDisposedCount = i + 1;
                        }
                    }
                    finally
                    {
                        if (IsGrContextAlive(ownerGrContext))
                        {
                            try { ownerGrContext.ResetContext(GRGlBackendState.All); } catch { }
                        }

                        if (grLockTaken)
                        {
                            Monitor.Exit(ownerGrContext!);
                        }
                    }

                    fenceApi = GlFenceApi.TryGet(ownerContext);
                    if (fenceApi != null)
                    {
                        fence = fenceApi.FenceSync(GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
                    }
                }
            }
            finally
            {
                if (step1ServerLockTaken)
                {
                    Monitor.Exit(serverLock);
                }
            }
        }
        catch
        {
            if (skiaDisposedCount > 0)
            {
                EnqueueOrAbandonEglOnlyBindings(
                    ownerContext,
                    ownerContext.Display,
                    displayCache,
                    bindings.GetRange(0, skiaDisposedCount),
                    ownerFlushed: step1Flushed,
                    fenceApi,
                    fence);
            }

            if (skiaDisposedCount < bindings.Count)
            {
                DeferFullTeardownToCompositor(
                    ownerGrContext,
                    ownerContext,
                    displayCache,
                    bindings.GetRange(skiaDisposedCount, bindings.Count - skiaDisposedCount));
            }

            return false;
        }

        // Step 2: wait for the fence, up to a deadline, without holding the context or compositor lock between checks.
        bool gpuWorkFinished = fence != IntPtr.Zero && WaitForFence(ownerContext, fenceApi!, fence);

        // Step 3: destroy. GL and EGL defer freeing objects the GPU still uses, so this is safe even when the wait
        // ran out; the caller then keeps the textures out of the pool. Never delete GL textures without holding
        // ServerCompositor._lock when ownerGrContext is alive, so Skia's GL state cache cannot desync.
        bool step3ServerLockTaken = false;
        try
        {
            Monitor.TryEnter(serverLock, 150, ref step3ServerLockTaken);
            if (!step3ServerLockTaken)
            {
                EnqueueOrAbandonEglOnlyBindings(
                    ownerContext,
                    ownerContext.Display,
                    displayCache,
                    bindings,
                    ownerFlushed: step1Flushed,
                    fenceApi,
                    fence);
                return false;
            }

            try
            {
                using (ownerContext.EnsureCurrent())
                {
                    if (fence != IntPtr.Zero)
                    {
                        try { fenceApi!.DeleteSync(fence); } catch { }
                        fence = IntPtr.Zero;
                    }

                    if (ownerContext.IsLost || ownerContext.Display.IsLost)
                    {
                        AbandonBindingsLocked(bindings);
                        return false;
                    }

                    bool grLockTaken = false;
                    try
                    {
                        if (ownerGrContext != null)
                        {
                            Monitor.Enter(ownerGrContext, ref grLockTaken);
                        }

                        DestroyEglAndGlObjects(ownerContext, displayCache, bindings);
                        if (Volatile.Read(ref _pendingDeferredEglCleanupCount) > 0)
                        {
                            DrainDeferredCleanupsForCurrentContext(ownerContext);
                        }
                    }
                    finally
                    {
                        try
                        {
                            if (IsGrContextAlive(ownerGrContext))
                            {
                                ownerGrContext.ResetContext(GRGlBackendState.All);
                            }
                        }
                        catch
                        {
                        }

                        if (grLockTaken)
                        {
                            Monitor.Exit(ownerGrContext!);
                        }
                    }
                }
            }
            finally
            {
                if (step3ServerLockTaken)
                {
                    Monitor.Exit(serverLock!);
                }
            }
        }
        catch
        {
            EnqueueOrAbandonEglOnlyBindings(
                ownerContext,
                ownerContext.Display,
                displayCache,
                bindings,
                ownerFlushed: step1Flushed,
                fenceApi,
                fence);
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
            DestroySingleEglAndGlObject(eglApi, glApi, displayCache, display, b.Pbuffer, b.GlTextureId);
            b.GlTextureId = 0;
            b.Pbuffer = IntPtr.Zero;
        }
    }

    private static void DestroySingleEglAndGlObject(
        EglInterface eglApi,
        GlInterface glApi,
        DisplayInteropCache displayCache,
        IntPtr display,
        IntPtr pbuffer,
        uint glTextureId)
    {
        // EGL 1.5 spec order: release bound pbuffer texture before deleting GL texture and destroying pbuffer.
        if (pbuffer != IntPtr.Zero)
        {
            try { displayCache.EglReleaseTexImage!(display, pbuffer, EglConsts.EGL_BACK_BUFFER); } catch { }
        }

        if (glTextureId != 0)
        {
            try { glApi.DeleteTexture((int)glTextureId); } catch { }
        }

        if (pbuffer != IntPtr.Zero)
        {
            try { eglApi.DestroySurface(display, pbuffer); } catch { }
        }
    }

    private static ISkiaSharpPlatformGraphicsApiLease? TryLeasePlatformApiIfAlive(ISkiaSharpApiLease lease) =>
        IsGrContextAlive(lease.GrContext) ? lease.TryLeasePlatformGraphicsApi() : null;

    private static bool IsGrContextAlive([NotNullWhen(true)] GRContext? gr)
    {
        if (gr == null) return false;
        try
        {
            return gr.Handle != IntPtr.Zero && !gr.IsAbandoned;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private static void EnsureCompositorReflectionInitialized()
    {
        if (Volatile.Read(ref _compositorReflectionInitialized) != 0) return;

        lock (CompositorReflectionSync)
        {
            if (Volatile.Read(ref _compositorReflectionInitialized) != 0) return;

            try
            {
                _compositorServerField = typeof(Compositor).GetField("_server", BindingFlags.Instance | BindingFlags.NonPublic);
                Type? serverType = _compositorServerField?.FieldType;
                _serverCompositorLockField = serverType?.GetField("_lock", BindingFlags.Instance | BindingFlags.NonPublic);
                _compositorInvokeServerJobMethod = ResolveCompositorInvokeServerJobMethod();
                _compositorCommitMethod = typeof(Compositor).GetMethod("Commit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
            }
            catch
            {
            }
            finally
            {
                Volatile.Write(ref _compositorReflectionInitialized, 1);
            }
        }
    }

    private static MethodInfo? ResolveCompositorInvokeServerJobMethod()
    {
        foreach (MethodInfo method in typeof(Compositor).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (method.IsGenericMethodDefinition || !string.Equals(method.Name, "InvokeServerJobAsync", StringComparison.Ordinal))
            {
                continue;
            }

            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length == 2 &&
                parameters[0].ParameterType == typeof(Action) &&
                parameters[1].ParameterType == typeof(bool))
            {
                return method;
            }
        }

        return null;
    }

    private static object? TryGetServerCompositorLock()
    {
        EnsureCompositorReflectionInitialized();
        try
        {
            Compositor? comp = Compositor.TryGetDefaultCompositor();
            if (comp == null || _compositorServerField == null || _serverCompositorLockField == null) return null;
            object? server = _compositorServerField.GetValue(comp);
            return server != null ? _serverCompositorLockField.GetValue(server) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void DeferFullTeardownToCompositor(
        GRContext? ownerGrContext,
        EglContext ownerContext,
        DisplayInteropCache displayCache,
        IReadOnlyList<TileBinding> bindings)
    {
        Interlocked.Increment(ref _lostContextAbandonmentCount);

        List<IDisposable> skiaObjects = new(bindings.Count * 2);
        List<(IntPtr DisplayHandle, IntPtr Pbuffer, uint GlTex)> eglObjects = new(bindings.Count);
        for (int i = 0; i < bindings.Count; i++)
        {
            TileBinding b = bindings[i];
            if (b.Image != null)
            {
                skiaObjects.Add(b.Image);
                b.Image = null;
            }
            if (b.BackendTexture != null)
            {
                skiaObjects.Add(b.BackendTexture);
                b.BackendTexture = null;
            }
            if (b.Pbuffer != IntPtr.Zero || b.GlTextureId != 0)
            {
                eglObjects.Add((b.EglDisplayHandle, b.Pbuffer, b.GlTextureId));
                b.Pbuffer = IntPtr.Zero;
                b.GlTextureId = 0;
            }
        }

        EnsureCompositorReflectionInitialized();
        MethodInfo? invokeMethod = _compositorInvokeServerJobMethod;
        if (invokeMethod == null)
        {
            // Never queue raw GL texture deletion while Skia wrappers remain undisposed.
            return;
        }

        WeakReference<EglContext> weakCtx = new(ownerContext);
        Action serverJob = () =>
        {
            if (!weakCtx.TryGetTarget(out EglContext? ctx) || ctx.IsLost || ctx.Display.IsLost)
            {
                foreach (IDisposable item in skiaObjects)
                {
                    try { item.Dispose(); } catch { }
                }
                return;
            }

            try
            {
                using (ctx.EnsureCurrent())
                {
                    bool grLockTaken = false;
                    try
                    {
                        if (ownerGrContext != null)
                        {
                            Monitor.Enter(ownerGrContext, ref grLockTaken);
                        }

                        if (IsGrContextAlive(ownerGrContext))
                        {
                            try { ownerGrContext.Flush(submit: true, synchronous: false); } catch { }
                        }

                        foreach (IDisposable item in skiaObjects)
                        {
                            try { item.Dispose(); } catch { }
                        }

                        if (!ctx.IsLost && !ctx.Display.IsLost)
                        {
                            IntPtr display = ctx.Display.Handle;
                            EglInterface eglApi = ctx.Display.EglInterface;
                            GlInterface glApi = ctx.GlInterface;
                            foreach ((IntPtr dpy, IntPtr pbuf, uint tex) in eglObjects)
                            {
                                if (dpy == display)
                                {
                                    DestroySingleEglAndGlObject(eglApi, glApi, displayCache, display, pbuf, tex);
                                }
                            }
                        }
                    }
                    finally
                    {
                        try
                        {
                            if (IsGrContextAlive(ownerGrContext))
                            {
                                ownerGrContext.ResetContext(GRGlBackendState.All);
                            }
                        }
                        catch
                        {
                        }

                        if (grLockTaken)
                        {
                            Monitor.Exit(ownerGrContext!);
                        }
                    }
                }
            }
            catch
            {
                // If EnsureCurrent threw on a non-lost context, leave both Skia wrappers and GL textures abandoned
                // rather than queueing GL texture ID deletion while Skia wrappers may still reference them.
            }
        };

        void ScheduleOnUiThread()
        {
            try
            {
                Compositor? comp = Compositor.TryGetDefaultCompositor();
                if (comp == null) return;
                if (invokeMethod.Invoke(comp, [serverJob, false]) is Task serverTask)
                {
                    _ = serverTask.ContinueWith(
                        static t => _ = t.Exception,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                }
            }
            catch
            {
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ScheduleOnUiThread();
        }
        else
        {
            try
            {
                Dispatcher.UIThread.Post(ScheduleOnUiThread, DispatcherPriority.Send);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Enqueues or abandons EGL/GL objects whose Skia wrappers have already been disposed on their owning context.
    /// Never disposes Skia <see cref="SKImage"/> or <see cref="GRBackendTexture"/> off-lock or off-context.
    /// </summary>
    private static void EnqueueOrAbandonEglOnlyBindings(
        EglContext? ownerContext,
        EglDisplay? ownerDisplay,
        DisplayInteropCache? displayCache,
        IReadOnlyList<TileBinding> bindings,
        bool ownerFlushed,
        GlFenceApi? fenceApi = null,
        IntPtr fence = default)
    {
        Interlocked.Increment(ref _lostContextAbandonmentCount);

        bool canDefer = ownerContext != null && ownerDisplay != null && displayCache is { IsSupported: true } &&
            !ownerContext.IsLost && !ownerDisplay.IsLost;

        if (!canDefer)
        {
            for (int i = 0; i < bindings.Count; i++)
            {
                TileBinding b = bindings[i];
                b.Pbuffer = IntPtr.Zero;
                b.GlTextureId = 0;
            }
            return;
        }

        lock (DeferredCleanupSync)
        {
            PruneLostDeferredCleanupsLocked();
            WeakReference<EglContext> weakCtx = new(ownerContext!);
            GlFenceApi? pendingFenceApi = fence != IntPtr.Zero ? fenceApi : null;
            IntPtr pendingFence = fence;
            for (int i = 0; i < bindings.Count; i++)
            {
                TileBinding b = bindings[i];
                if (b.Pbuffer != IntPtr.Zero || b.GlTextureId != 0 || pendingFence != IntPtr.Zero)
                {
                    DeferredEglCleanups.Add(new DeferredEglEntry(
                        weakCtx,
                        displayCache!,
                        b.EglDisplayHandle != IntPtr.Zero ? b.EglDisplayHandle : ownerDisplay!.Handle,
                        b.Pbuffer,
                        b.GlTextureId,
                        ownerFlushed,
                        pendingFenceApi,
                        pendingFence));
                    pendingFenceApi = null;
                    pendingFence = IntPtr.Zero;
                }
                b.Pbuffer = IntPtr.Zero;
                b.GlTextureId = 0;
            }

            if (pendingFence != IntPtr.Zero)
            {
                DeferredEglCleanups.Add(new DeferredEglEntry(
                    weakCtx,
                    displayCache!,
                    ownerDisplay!.Handle,
                    IntPtr.Zero,
                    0,
                    ownerFlushed,
                    pendingFenceApi,
                    pendingFence));
            }

            Volatile.Write(ref _pendingDeferredEglCleanupCount, DeferredEglCleanups.Count);
        }
    }

    private static void PruneLostDeferredCleanupsLocked()
    {
        for (int i = DeferredEglCleanups.Count - 1; i >= 0; i--)
        {
            DeferredEglEntry entry = DeferredEglCleanups[i];
            if (!entry.OwnerContextRef.TryGetTarget(out EglContext? ctx) || ctx.IsLost || ctx.Display.IsLost)
            {
                DeferredEglCleanups.RemoveAt(i);
            }
        }
    }

    private static void TryDrainDeferredCleanupsOnLease(ISkiaSharpApiLease lease)
    {
        try
        {
            using ISkiaSharpPlatformGraphicsApiLease? api = TryLeasePlatformApiIfAlive(lease);
            if (api?.Context is EglContext egl && !egl.IsLost && !egl.Display.IsLost)
            {
                DrainDeferredCleanupsForCurrentContext(egl);
            }
        }
        catch
        {
        }
    }

    public static void DrainDeferredCleanupsForCurrentContext(EglContext currentEgl)
    {
        if (Volatile.Read(ref _pendingDeferredEglCleanupCount) == 0 ||
            currentEgl.IsLost || currentEgl.Display.IsLost)
        {
            return;
        }

        List<DeferredEglEntry>? matched = null;
        lock (DeferredCleanupSync)
        {
            PruneLostDeferredCleanupsLocked();
            for (int i = DeferredEglCleanups.Count - 1; i >= 0; i--)
            {
                DeferredEglEntry entry = DeferredEglCleanups[i];
                if (entry.OwnerContextRef.TryGetTarget(out EglContext? owner) &&
                    entry.EglDisplayHandle == currentEgl.Display.Handle &&
                    (ReferenceEquals(owner, currentEgl) ||
                     (entry.OwnerFlushed && ReferenceEquals(owner.Display, currentEgl.Display) && currentEgl.IsSharedWith(owner))))
                {
                    (matched ??= []).Add(entry);
                    DeferredEglCleanups.RemoveAt(i);
                }
            }
            Volatile.Write(ref _pendingDeferredEglCleanupCount, DeferredEglCleanups.Count);
        }

        if (matched == null) return;

        EglInterface eglApi = currentEgl.Display.EglInterface;
        GlInterface glApi = currentEgl.GlInterface;
        IntPtr display = currentEgl.Display.Handle;
        foreach (DeferredEglEntry entry in matched)
        {
            if (entry.Fence != IntPtr.Zero && entry.FenceApi != null)
            {
                try { entry.FenceApi.DeleteSync(entry.Fence); } catch { }
            }
            DestroySingleEglAndGlObject(eglApi, glApi, entry.DisplayCache, display, entry.Pbuffer, entry.GlTextureId);
        }
    }

    private readonly record struct DeferredEglEntry(
        WeakReference<EglContext> OwnerContextRef,
        DisplayInteropCache DisplayCache,
        IntPtr EglDisplayHandle,
        IntPtr Pbuffer,
        uint GlTextureId,
        bool OwnerFlushed,
        GlFenceApi? FenceApi = null,
        IntPtr Fence = default);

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
