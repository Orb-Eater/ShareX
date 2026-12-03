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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.VisualTree;
using SkiaSharp;

namespace ShareX.ImageEditor.Presentation.Controls;

/// <summary>
/// Platform-supplied direct visual surface (such as an imported GPU snapshot) drawn by <see cref="SKCanvasControl"/>
/// without copying pixels into a CPU backing store.
/// </summary>
public interface IDirectSurfaceSource : IDisposable
{
    int Width { get; }
    int Height { get; }

    /// <summary>True when active GPU/render-thread bindings need deterministic render-thread teardown.</summary>
    bool RequiresRenderThreadRetirement { get; }

    void Render(ImmediateDrawingContext context, BitmapInterpolationMode interpolationMode, BitmapBlendingMode blendingMode, EdgeMode edgeMode);

    /// <summary>Stops new image draws so a submitted frame can finish before native resources are torn down.</summary>
    void BeginRetirement();

    /// <summary>
    /// Releases GPU bindings on the owning render thread while its graphics context is current.
    /// Returns true once GPU bindings are retired (or none remain); returns false on an incompatible/software frame.
    /// </summary>
    bool RetireOnRenderThread(ImmediateDrawingContext context);
}

/// <summary>
/// A control that allows direct SkiaSharp rendering into a WriteableBitmap.
/// This acts as the high-performance raster layer.
/// </summary>
public class SKCanvasControl : Control, IDisposable
{
    private sealed class PendingSurfaceRetirement(IDirectSurfaceSource surface)
    {
        public IDirectSurfaceSource Surface { get; } = surface;
        public TaskCompletionSource<bool> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private WriteableBitmap? _bitmap;
    private DirectSource? _direct;
    private IDirectSurfaceSource? _directSurface;
    private readonly List<PendingSurfaceRetirement> _pendingSurfaceRetirements = [];
    private int _purgeGrCacheBeforeNextDirectDraw;
    private readonly object _lock = new();

    /// <summary>True while a bitmap or direct surface is shown instead of the backing store.</summary>
    public bool HasDirectSource => _direct != null || _directSurface != null;

    /// <summary>True while a platform direct surface is shown via <see cref="ShowDirectSurface"/>.</summary>
    public bool HasDirectSurface => _directSurface != null;

    /// <summary>
    /// True when <paramref name="bitmap"/> is the very bitmap shown by <see cref="ShowDirectly"/>.
    /// Only compares references: the bitmap itself may already be disposed by its owner.
    /// </summary>
    public bool IsDirectSource(SKBitmap? bitmap) => bitmap != null && ReferenceEquals(_direct?.Bitmap, bitmap);

    /// <summary>
    /// Shows a platform-supplied direct surface instead of a CPU backing store.
    /// Ownership of <paramref name="surface"/> transfers to this control.
    /// </summary>
    public void ShowDirectSurface(IDirectSurfaceSource surface)
    {
        ArgumentNullException.ThrowIfNull(surface);

        DirectSource? oldDirect;
        IDirectSurfaceSource? oldSurface;

        lock (_lock)
        {
            if (ReferenceEquals(_directSurface, surface))
            {
                oldDirect = null;
                oldSurface = null;
            }
            else
            {
                _bitmap?.Dispose();
                _bitmap = null;
                oldDirect = _direct;
                _direct = null;
                oldSurface = _directSurface;
                _directSurface = surface;
            }
        }

        RetireDirectSource(oldDirect);
        InvalidateVisual();
        ScheduleDirectSurfaceRetirement(oldSurface);
    }

    /// <summary>
    /// Shows a bitmap straight from its own pixels instead of a copy in the backing store.
    /// Every pixel must be opaque (alpha 255), as in a screen capture, and must not change while it is shown.
    /// <see cref="Initialize"/> goes back to the backing store. Throws, changing nothing, if the pixels cannot be shared.
    /// </summary>
    public void ShowDirectly(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);

        DirectSource direct = new(bitmap);
        DirectSource? old;
        IDirectSurfaceSource? oldSurface;

        lock (_lock)
        {
            _bitmap?.Dispose();
            _bitmap = null;
            old = _direct;
            _direct = direct;
            oldSurface = _directSurface;
            _directSurface = null;
        }

        RetireDirectSource(old);
        InvalidateVisual();
        ScheduleDirectSurfaceRetirement(oldSurface);
    }

    /// <summary>
    /// Immediately clears and disposes CPU direct/bitmap sources without the 1-second compositor delay.
    /// Only call once the host window is already hidden so no frame can draw the cleared sources.
    /// Does not dispose any detached <see cref="IDirectSurfaceSource"/> (the caller owns its EGL teardown).
    /// </summary>
    public void ClearSourceImmediate()
    {
        DirectSource? oldDirect;
        WriteableBitmap? oldBitmap;
        PendingSurfaceRetirement[]? pending = null;

        lock (_lock)
        {
            oldDirect = _direct;
            _direct = null;
            _directSurface = null;
            oldBitmap = _bitmap;
            _bitmap = null;
            if (_pendingSurfaceRetirements.Count > 0)
            {
                pending = _pendingSurfaceRetirements.ToArray();
                _pendingSurfaceRetirements.Clear();
            }
        }

        oldDirect?.Dispose();
        oldBitmap?.Dispose();
        if (oldDirect != null)
        {
            Interlocked.Exchange(ref _purgeGrCacheBeforeNextDirectDraw, 1);
        }
        if (oldDirect != null || oldBitmap != null)
        {
            InvalidateVisual();
        }
        if (pending != null)
        {
            foreach (PendingSurfaceRetirement item in pending)
            {
                item.Completed.TrySetResult(true);
            }
        }
    }

    /// <summary>
    /// Initializes or resizes the backing store.
    /// </summary>
    public void Initialize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;

        DirectSource? oldDirect;
        IDirectSurfaceSource? oldSurface;

        bool unchangedSize = false;
        lock (_lock)
        {
            oldDirect = _direct;
            _direct = null;
            oldSurface = _directSurface;
            _directSurface = null;

            if (_bitmap?.PixelSize.Width == width && _bitmap?.PixelSize.Height == height)
            {
                unchangedSize = true;
            }
            else
            {
                _bitmap?.Dispose();
                // Create a WriteableBitmap with Bgra8888 which is standard for Skia/Avalonia interop
                _bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            }
        }

        RetireDirectSource(oldDirect);
        if (!unchangedSize || oldDirect != null || oldSurface != null)
        {
            InvalidateVisual();
        }
        ScheduleDirectSurfaceRetirement(oldSurface);
    }

    /// <summary>
    /// Stops issuing draws for any active or pending direct surface, waits for a confirmed compositor frame
    /// to retire GPU bindings on the owning render thread, and falls back to explicit disposal if detached.
    /// </summary>
    public async Task RetireDirectSurfaceAsync()
    {
        List<PendingSurfaceRetirement> toAwait = [];
        bool anyRequiresRenderThread = false;

        lock (_lock)
        {
            if (_directSurface != null)
            {
                IDirectSurfaceSource active = _directSurface;
                _directSurface = null;
                active.BeginRetirement();

                if (active.RequiresRenderThreadRetirement)
                {
                    PendingSurfaceRetirement item = new(active);
                    _pendingSurfaceRetirements.Add(item);
                    toAwait.Add(item);
                    anyRequiresRenderThread = true;
                }
                else
                {
                    active.Dispose();
                }
            }

            foreach (PendingSurfaceRetirement pending in _pendingSurfaceRetirements)
            {
                if (!toAwait.Contains(pending))
                {
                    toAwait.Add(pending);
                }

                if (pending.Surface.RequiresRenderThreadRetirement && !pending.Completed.Task.IsCompleted)
                {
                    anyRequiresRenderThread = true;
                }
            }
        }

        if (toAwait.Count == 0)
        {
            return;
        }

        if (anyRequiresRenderThread)
        {
            InvalidateVisual();

            Task? rendered = null;
            try
            {
                rendered = ElementComposition.GetElementVisual(this)?.Compositor.RequestCompositionBatchCommitAsync().Rendered;
            }
            catch (Exception)
            {
                // Not attached to a live compositor.
            }

            if (rendered != null)
            {
                List<Task> waitTasks = new(toAwait.Count + 1) { rendered };
                foreach (PendingSurfaceRetirement item in toAwait)
                {
                    waitTasks.Add(item.Completed.Task);
                }

                // Wait for both the compositor render fence and the render-thread retirement callback.
                await Task.WhenAny(Task.WhenAll(waitTasks), Task.Delay(500));
            }
        }

        lock (_lock)
        {
            foreach (PendingSurfaceRetirement item in toAwait)
            {
                _pendingSurfaceRetirements.Remove(item);
            }
        }

        foreach (PendingSurfaceRetirement item in toAwait)
        {
            item.Surface.Dispose();
        }
    }

    private void ScheduleDirectSurfaceRetirement(IDirectSurfaceSource? surface)
    {
        if (surface == null) return;

        surface.BeginRetirement();
        if (!surface.RequiresRenderThreadRetirement)
        {
            surface.Dispose();
            return;
        }

        PendingSurfaceRetirement item = new(surface);
        lock (_lock)
        {
            _pendingSurfaceRetirements.Add(item);
        }

        Task? rendered = null;
        try
        {
            rendered = ElementComposition.GetElementVisual(this)?.Compositor.RequestCompositionBatchCommitAsync().Rendered;
        }
        catch (Exception)
        {
        }

        if (rendered == null)
        {
            lock (_lock)
            {
                _pendingSurfaceRetirements.Remove(item);
            }

            surface.Dispose();
            return;
        }

        _ = Task.WhenAny(Task.WhenAll(rendered, item.Completed.Task), Task.Delay(500)).ContinueWith(_ =>
        {
            lock (_lock)
            {
                _pendingSurfaceRetirements.Remove(item);
            }

            surface.Dispose();
        }, TaskScheduler.Default);
    }

    // A scene already sent to the render thread may still draw the old source, and drawing a disposed one leaves
    // the area black for a frame. Dispose it once the next frame, which no longer uses it, has been rendered.
    private void RetireDirectSource(DirectSource? source)
    {
        if (source == null) return;

        Task? rendered = null;
        try
        {
            rendered = ElementComposition.GetElementVisual(this)?.Compositor.RequestCompositionBatchCommitAsync().Rendered;
        }
        catch (Exception)
        {
            // Not attached to a compositor: nothing on screen uses it.
        }

        if (rendered == null)
        {
            source.Dispose();
            return;
        }

        // A tray-only app may not render again soon; do not hold the pixels longer than a second.
        Task.WhenAny(rendered, Task.Delay(1000)).ContinueWith(_ => source.Dispose(), TaskScheduler.Default);
    }

    public override void Render(DrawingContext context)
    {
        IDirectSurfaceSource? directSurface;
        DirectSource? direct;
        WriteableBitmap? bitmap;
        PendingSurfaceRetirement[]? retirements = null;

        lock (_lock)
        {
            directSurface = _directSurface;
            direct = _direct;
            bitmap = _bitmap;
            if (_pendingSurfaceRetirements.Count > 0)
            {
                retirements = _pendingSurfaceRetirements.ToArray();
            }
        }

        if (retirements != null)
        {
            foreach (PendingSurfaceRetirement retirement in retirements)
            {
                if (!retirement.Completed.Task.IsCompleted)
                {
                    context.Custom(new RetireSurfaceDrawOperation(retirement));
                }
            }
        }

        if (directSurface != null)
        {
            context.Custom(new DirectSurfaceDrawOperation(directSurface, this));
        }
        else if (direct != null)
        {
            context.Custom(new DirectDrawOperation(direct, this));
        }
        else if (bitmap != null)
        {
            // Keep raster pixels at their native size. Stretching the backing bitmap to
            // transient stale bounds causes freshly resized images (crop/cut/undo) to be
            // painted into the previous canvas size until layout catches up.
            context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height));
        }
    }

    /// <summary>
    /// Update the canvas using a SkiaSharp drawing action.
    /// </summary>
    public void Draw(Action<SKCanvas> drawAction)
    {
        if (_bitmap == null) return;

        lock (_lock)
        {
            if (_bitmap == null) return;

            using (var buffer = _bitmap.Lock())
            {
                var info = new SKImageInfo(
                    _bitmap.PixelSize.Width,
                    _bitmap.PixelSize.Height,
                    SKColorType.Bgra8888,
                    SKAlphaType.Premul);

                using (var surface = SKSurface.Create(info, buffer.Address, buffer.RowBytes))
                {
                    if (surface != null)
                    {
                        drawAction(surface.Canvas);
                    }
                }
            }
        }

        // Try to invalidate only if on UI thread, otherwise dispatcher?
        // Render method is called by UI thread. Draw might be called from Core.
        // We need to request invalidation on UI thread.
        Avalonia.Threading.Dispatcher.UIThread.Post(InvalidateVisual, Avalonia.Threading.DispatcherPriority.Render);
    }

    /// <summary>
    /// Releases resources
    /// </summary>
    public virtual void Dispose()
    {
        WriteableBitmap? bitmap;
        DirectSource? direct;
        IDirectSurfaceSource? directSurface;
        PendingSurfaceRetirement[] retirements;

        lock (_lock)
        {
            bitmap = _bitmap;
            _bitmap = null;
            direct = _direct;
            _direct = null;
            directSurface = _directSurface;
            _directSurface = null;
            retirements = _pendingSurfaceRetirements.ToArray();
            _pendingSurfaceRetirements.Clear();
        }

        bitmap?.Dispose();
        // At once: the owner is closing, and the pixel memory is large.
        direct?.Dispose();
        directSurface?.BeginRetirement();
        directSurface?.Dispose();
        foreach (PendingSurfaceRetirement item in retirements)
        {
            item.Surface.Dispose();
            item.Completed.TrySetResult(false);
        }
    }

    /// <summary>
    /// An image over a bitmap's own pixel memory. A second bitmap over the same memory keeps it alive until Skia
    /// lets go of the image, so the render thread or a recorded picture never reads freed memory, also when the
    /// source bitmap is disposed first.
    /// </summary>
    private sealed class DirectSource : IDisposable
    {
        private SKImage? _image;

        public DirectSource(SKBitmap bitmap)
        {
            Bitmap = bitmap;
            Width = bitmap.Width;
            Height = bitmap.Height;

            SKBitmap keepAlive = new();
            if (!bitmap.ExtractSubset(keepAlive, new SKRectI(0, 0, Width, Height)))
            {
                keepAlive.Dispose();
                throw new InvalidOperationException("Unable to share the bitmap's pixels.");
            }

            // Premultiplied, like the backing store: for opaque pixels the bytes are the same, and Skia filters
            // premultiplied and unpremultiplied images differently, so only this gives the same picture.
            SKImageInfo info = keepAlive.Info;
            if (info.AlphaType == SKAlphaType.Unpremul) info = info.WithAlphaType(SKAlphaType.Premul);

            using SKPixmap pixmap = new(info, keepAlive.GetPixels(), keepAlive.RowBytes);
            _image = SKImage.FromPixels(pixmap, (address, context) => ((SKBitmap?)context)?.Dispose(), keepAlive);
            if (_image == null)
            {
                keepAlive.Dispose();
                throw new InvalidOperationException("Unable to create an image over the bitmap's pixels.");
            }
        }

        // Only compared by reference: it may already be disposed by its owner.
        public SKBitmap Bitmap { get; }

        public int Width { get; }

        public int Height { get; }

        // Read and used only while holding a lock on this object.
        public SKImage? Image => _image;

        public void Dispose()
        {
            lock (this)
            {
                _image?.Dispose();
                _image = null;
            }
        }
    }

    /// <summary>
    /// Draws a <see cref="DirectSource"/> the way Avalonia 12.1.5 draws a bitmap (DrawingContextImpl.DrawBitmap
    /// and WriteableBitmapImpl.Draw), so the result is the same as drawing the backing store.
    /// </summary>
    private sealed class DirectDrawOperation : ICustomDrawOperation
    {
        private readonly SKCanvasControl? _owner;
        private readonly DirectSource _source;
        private readonly BitmapInterpolationMode _interpolationMode;
        private readonly BitmapBlendingMode _blendingMode;
        private readonly EdgeMode _edgeMode;

        public DirectDrawOperation(DirectSource source, Visual visual)
        {
            _owner = visual as SKCanvasControl;
            _source = source;

            // A pushed render option keeps an outer value over an inner one (RenderOptions.MergeWith).
            for (Visual? current = visual; current != null; current = current.GetVisualParent())
            {
                BitmapInterpolationMode interpolationMode = RenderOptions.GetBitmapInterpolationMode(current);
                if (interpolationMode != BitmapInterpolationMode.Unspecified) _interpolationMode = interpolationMode;

                BitmapBlendingMode blendingMode = RenderOptions.GetBitmapBlendingMode(current);
                if (blendingMode != BitmapBlendingMode.Unspecified) _blendingMode = blendingMode;

                EdgeMode edgeMode = RenderOptions.GetEdgeMode(current);
                if (edgeMode != EdgeMode.Unspecified) _edgeMode = edgeMode;
            }
        }

        public Rect Bounds => new(0, 0, _source.Width, _source.Height);

        // Same as a drawn bitmap: hit inside its rectangle.
        public bool HitTest(Point p) => Bounds.Contains(p);

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
        }

        public void Render(ImmediateDrawingContext context)
        {
            ISkiaSharpApiLeaseFeature? feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature == null) return;

            using ISkiaSharpApiLease lease = feature.Lease();

            if (_owner != null && Interlocked.Exchange(ref _owner._purgeGrCacheBeforeNextDirectDraw, 0) != 0)
            {
                lease.GrContext?.PurgeUnusedResources(0);
            }

            lock (_source)
            {
                SKImage? image = _source.Image;
                if (image == null) return;

                // Source and destination are the same size, so this is never upscaling.
                SKSamplingOptions sampling = _interpolationMode == BitmapInterpolationMode.HighQuality
                    ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
                    : _interpolationMode.ToSKSamplingOptions();

                using SKPaint paint = new()
                {
                    Color = new SKColor(255, 255, 255, (byte)(255 * lease.CurrentOpacity)),
                    BlendMode = _blendingMode.ToSKBlendMode(),
                    IsAntialias = _edgeMode != EdgeMode.Aliased
                };

                SKRect rect = new(0, 0, _source.Width, _source.Height);
                lease.SkCanvas.DrawImage(image, rect, rect, sampling, paint);
            }
        }
    }

    private sealed class DirectSurfaceDrawOperation : ICustomDrawOperation
    {
        private readonly IDirectSurfaceSource _surface;
        private readonly BitmapInterpolationMode _interpolationMode;
        private readonly BitmapBlendingMode _blendingMode;
        private readonly EdgeMode _edgeMode;

        public DirectSurfaceDrawOperation(IDirectSurfaceSource surface, Visual visual)
        {
            _surface = surface;

            for (Visual? current = visual; current != null; current = current.GetVisualParent())
            {
                BitmapInterpolationMode interpolationMode = RenderOptions.GetBitmapInterpolationMode(current);
                if (interpolationMode != BitmapInterpolationMode.Unspecified) _interpolationMode = interpolationMode;

                BitmapBlendingMode blendingMode = RenderOptions.GetBitmapBlendingMode(current);
                if (blendingMode != BitmapBlendingMode.Unspecified) _blendingMode = blendingMode;

                EdgeMode edgeMode = RenderOptions.GetEdgeMode(current);
                if (edgeMode != EdgeMode.Unspecified) _edgeMode = edgeMode;
            }
        }

        public Rect Bounds => new(0, 0, _surface.Width, _surface.Height);

        public bool HitTest(Point p) => Bounds.Contains(p);

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
        }

        public void Render(ImmediateDrawingContext context)
        {
            _surface.Render(context, _interpolationMode, _blendingMode, _edgeMode);
        }
    }

    private sealed class RetireSurfaceDrawOperation(PendingSurfaceRetirement retirement) : ICustomDrawOperation
    {
        public Rect Bounds => new(0, 0, Math.Max(1, retirement.Surface.Width), Math.Max(1, retirement.Surface.Height));

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
        }

        public void Render(ImmediateDrawingContext context)
        {
            try
            {
                if (retirement.Surface.RetireOnRenderThread(context))
                {
                    retirement.Completed.TrySetResult(true);
                }
            }
            catch
            {
                retirement.Completed.TrySetResult(false);
            }
        }
    }
}