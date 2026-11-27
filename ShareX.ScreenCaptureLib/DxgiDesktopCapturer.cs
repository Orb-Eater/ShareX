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

using ShareX.HelpersLib;
using SkiaSharp;
using System;
using Microsoft.Win32;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ShareX.ScreenCaptureLib;

/// <summary>Reads a frozen Windows desktop into a request-owned bitmap.</summary>
public static unsafe class DxgiDesktopCapturer
{
    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);

    private static readonly object SyncLock = new();
    private static IDXGIFactory1? _factory;
    private static readonly List<AdapterSession> _adapters = [];
    private static readonly List<OutputSlot> _outputs = [];
    private static bool _topologyInitialized;
    private static bool _shutdown;

    // Keep a bounded pool of pinned buffers for repeated desktop sizes.
    private static readonly object PoolLock = new();
    private static readonly Dictionary<int, Stack<byte[]>> _bufferPools = [];
    private static int _poolEpoch;
    private const int MaxBuffersPerSize = 2;

    /// <summary>
    /// Creates the D3D11 devices ahead of the first capture.
    /// Does not start desktop duplication (no DWM/MPO impact while idle).
    /// </summary>
    public static void WarmUpDevice()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (SyncLock)
        {
            if (_shutdown) return;
            try
            {
                EnsureTopologyLocked();
                foreach (AdapterSession adapter in _adapters)
                {
                    adapter.EnsureDevice();
                }
            }
            catch (Exception ex)
            {
                DisposeAllLocked();
                DebugHelper.WriteException(ex, "DXGI device warm-up failed.");
            }
        }
    }

    /// <summary>
    /// Captures <paramref name="rect"/> (virtual desktop screen coordinates) via warm DXGI Desktop Duplication.
    /// Returns null on any access loss, unsupported HDR format, desktop switch, UAC, or sandbox restriction so
    /// callers cleanly fall back to GDI BitBlt.
    /// </summary>
    internal static SKBitmap? TryCaptureToBitmap(Rectangle rect, out bool cancelRequest)
    {
        cancelRequest = false;
        if (!OperatingSystem.IsWindows() || rect.Width <= 0 || rect.Height <= 0 ||
            (long)rect.X + rect.Width > int.MaxValue || (long)rect.Y + rect.Height > int.MaxValue) return null;

        lock (SyncLock)
        {
            if (_shutdown) return null;
            int generation = Volatile.Read(ref _generation);
            List<OutputSlot>? layoutOnFailure = null;
            try
            {
                if (!EnsureTopologyLocked() || _outputs.Count == 0) return null;

                List<OutputSlot> intersecting = FindIntersectingOutputsLocked(rect);
                if (!LiveLayoutMatchesLocked(rect, intersecting))
                {
                    DisposeAllLocked();
                    return null;
                }
                if (!AreDisjoint(rect, intersecting)) return null;

                foreach (OutputSlot slot in intersecting)
                {
                    if (slot.IsHdr) return null;
                }

                // ReleaseFrame can throw after a tile was copied but before acquisition returns.
                layoutOnFailure = intersecting;
                if (!AcquireOutputsLocked(intersecting, out bool acceptedOutput))
                {
                    if (acceptedOutput && !FrozenLayoutMatchesLocked(rect, intersecting, generation))
                    {
                        cancelRequest = true;
                        DisposeAllLocked();
                        return null;
                    }

                    // An unsupported pointer or frame drops all pixel history but can keep the warm devices.
                    foreach (OutputSlot slot in _outputs) slot.ReleaseTransient();
                    return null;
                }

                if (!FrozenLayoutMatchesLocked(rect, intersecting, generation))
                {
                    cancelRequest = true;
                    DisposeAllLocked();
                    return null;
                }

                SKBitmap? bitmap = ReadbackOutputsToBitmapLocked(rect, intersecting);
                try
                {
                    if (!FrozenLayoutMatchesLocked(rect, intersecting, generation))
                    {
                        cancelRequest = true;
                        DisposeAllLocked();
                        return null;
                    }

                    SKBitmap result = bitmap;
                    bitmap = null;
                    return result;
                }
                finally
                {
                    bitmap?.Dispose();
                }
            }
            catch (Exception ex)
            {
                if (layoutOnFailure != null && !cancelRequest)
                {
                    cancelRequest = !FrozenLayoutMatchesLocked(rect, layoutOnFailure, generation);
                }
                DebugHelper.WriteException(ex, "DXGI desktop capture failed.");
                DisposeAllLocked();
                return null;
            }
        }
    }

    /// <summary>Releases all DXGI/D3D11 devices and buffers on application shutdown.</summary>
    public static void Shutdown()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (SyncLock)
        {
            _shutdown = true;
            ClearBufferPools();
            if (_listening)
            {
                SystemEvents.SessionSwitch -= Invalidate;
                SystemEvents.PowerModeChanged -= Invalidate;
                SystemEvents.DisplaySettingsChanged -= Invalidate;
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                _listening = false;
            }
            DisposeAllLocked();
        }
    }

    private static int _generation;
    private static int _topologyGeneration;
    private static bool _listening;

    private static void Invalidate(object? sender, EventArgs args) => Interlocked.Increment(ref _generation);

    private static void OnProcessExit(object? sender, EventArgs args) => Shutdown();

    private static bool EnsureTopologyLocked()
    {
        if (!_listening)
        {
            SystemEvents.SessionSwitch += Invalidate;
            SystemEvents.PowerModeChanged += Invalidate;
            SystemEvents.DisplaySettingsChanged += Invalidate;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _listening = true;
        }
        int generation = Volatile.Read(ref _generation);
        if (generation == _topologyGeneration && _topologyInitialized && _factory != null && _factory.IsCurrent)
        {
            return true;
        }

        DisposeAllLocked();

        _factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint ai = 0; ; ai++)
        {
            var adapterResult = _factory.EnumAdapters1(ai, out IDXGIAdapter1 adapter);
            if (adapterResult.Code == DXGI_ERROR_NOT_FOUND) break;
            adapterResult.CheckError();
            AdapterSession session = new(adapter);
            _adapters.Add(session);

            for (uint oi = 0; ; oi++)
            {
                var outputResult = adapter.EnumOutputs(oi, out IDXGIOutput output);
                if (outputResult.Code == DXGI_ERROR_NOT_FOUND) break;
                outputResult.CheckError();
                using (output)
                {
                    OutputDescription desc = output.Description;
                    if (!desc.AttachedToDesktop) continue;

                    Rectangle bounds = Rectangle.FromLTRB(
                        desc.DesktopCoordinates.Left,
                        desc.DesktopCoordinates.Top,
                        desc.DesktopCoordinates.Right,
                        desc.DesktopCoordinates.Bottom);
                    if (bounds.Width <= 0 || bounds.Height <= 0) continue;

                    bool isHdr = true;
                    try
                    {
                        using IDXGIOutput6 output6 = output.QueryInterface<IDXGIOutput6>();
                        ColorSpaceType cs = output6.Description1.ColorSpace;
                        isHdr = cs == ColorSpaceType.RgbFullG2084NoneP2020 || cs == ColorSpaceType.RgbFullG10NoneP709;
                    }
                    catch (SharpGen.Runtime.SharpGenException)
                    {
                        // Unknown color space takes the stock capture path.
                    }

                    bool rotated90 = desc.Rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270;
                    int texW = rotated90 ? bounds.Height : bounds.Width;
                    int texH = rotated90 ? bounds.Width : bounds.Height;

                    OutputSlot slot = new(session, oi, desc.DeviceName, bounds, desc.Rotation, texW, texH, isHdr);
                    _outputs.Add(slot);
                }
            }
        }

        _topologyGeneration = generation;
        _topologyInitialized = true;
        return _outputs.Count > 0;
    }

    private static List<OutputSlot> FindIntersectingOutputsLocked(Rectangle rect)
    {
        List<OutputSlot> slots = [];
        foreach (OutputSlot slot in _outputs)
        {
            Rectangle part = Rectangle.Intersect(rect, slot.Bounds);
            if (part.Width <= 0 || part.Height <= 0) continue;
            // Adapter/output enumeration order breaks ties for clones of the same GDI display source.
            if (!slot.IsHdr && slots.Exists(other => !other.IsHdr && other.Adapter == slot.Adapter &&
                other.Bounds == slot.Bounds && other.Rotation == slot.Rotation &&
                !string.IsNullOrEmpty(slot.DeviceName) && string.Equals(other.DeviceName, slot.DeviceName, StringComparison.OrdinalIgnoreCase))) continue;
            slots.Add(slot);
        }
        return slots;
    }

    private static bool LiveLayoutMatchesLocked(Rectangle rect, List<OutputSlot> contributing)
    {
        if (_factory == null || !_factory.IsCurrent) return false;

        // Walk the current indices too: equal-sized outputs can move or swap before a display notification arrives.
        int index = 0;
        foreach (AdapterSession adapter in _adapters)
        {
            for (uint oi = 0; ; oi++)
            {
                var result = adapter.Adapter.EnumOutputs(oi, out IDXGIOutput output);
                if (result.Code == DXGI_ERROR_NOT_FOUND) break;
                result.CheckError();
                using (output)
                {
                    OutputDescription desc = output.Description;
                    if (!desc.AttachedToDesktop) continue;
                    if (index >= _outputs.Count) return false;
                    OutputSlot slot = _outputs[index++];
                    if (slot.Adapter != adapter || slot.OutputIndex != oi || !slot.Matches(desc)) return false;
                }
            }
        }
        if (index != _outputs.Count) return false;

        var monitors = GdiMonitorInventory.Read();
        if (monitors == null) return false;
        var live = monitors.FindAll(m => m.Bounds.IntersectsWith(rect));
        bool SameMonitor(OutputSlot slot, (string DeviceName, Rectangle Bounds) monitor) =>
            slot.Bounds == monitor.Bounds && string.Equals(slot.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase);
        return live.TrueForAll(m => contributing.Exists(slot => SameMonitor(slot, m))) &&
            contributing.TrueForAll(slot => live.Exists(m => SameMonitor(slot, m)));
    }

    private static bool AreDisjoint(Rectangle rect, List<OutputSlot> slots)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            Rectangle part = Rectangle.Intersect(rect, slots[i].Bounds);
            for (int j = 0; j < i; j++)
            {
                Rectangle overlap = Rectangle.Intersect(part, slots[j].Bounds);
                if (overlap.Width > 0 && overlap.Height > 0) return false;
            }
        }
        return true;
    }

    private static bool FrozenLayoutMatchesLocked(Rectangle rect, List<OutputSlot> slots, int generation)
    {
        try
        {
            return generation == Volatile.Read(ref _generation) && LiveLayoutMatchesLocked(rect, slots) &&
                generation == Volatile.Read(ref _generation);
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "Unable to verify the frozen desktop layout.");
            return false;
        }
    }

    private static bool AcquireOutputsLocked(List<OutputSlot> slots, out bool acceptedOutput)
    {
        acceptedOutput = false;
        foreach (OutputSlot slot in slots)
        {
            if (!AcquireSingleOutputLocked(slot))
            {
                return false;
            }
            acceptedOutput = true;
        }
        return true;
    }

    private static bool AcquireSingleOutputLocked(OutputSlot slot)
    {
        if (!slot.Adapter.EnsureDevice() ||
            (slot.Duplication == null && !TryCreateDuplicationLocked(slot))) return false;

        IDXGIOutputDuplication duplication = slot.Duplication!;
        // A cold output gets one bounded wait for the first real present. A warm output never waits.
        foreach (uint timeout in (ReadOnlySpan<uint>)[0, 36])
        {
            var result = duplication.AcquireNextFrame(timeout, out OutduplFrameInfo info, out IDXGIResource resource);
            if (result.Code == DXGI_ERROR_WAIT_TIMEOUT)
            {
                if (slot.HasInitialFrame) return true;
                continue;
            }
            result.CheckError();
            try
            {
                using (resource)
                {
                    // A hidden separate pointer can mean that the driver baked it into the pixels.
                    // Only cache a present when this frame positively identifies a separate visible pointer.
                    bool separatePointer = info.LastMouseUpdateTime != 0 && info.PointerPosition.Visible;
                    if (info.ProtectedContentMaskedOut ||
                        ((info.LastPresentTime != 0 || info.LastMouseUpdateTime != 0) && !separatePointer))
                    {
                        slot.HasInitialFrame = false;
                        return false;
                    }
                    if (info.LastPresentTime != 0)
                    {
                        slot.HasInitialFrame = CopyDesktopResourceToCacheLocked(slot, resource);
                        return slot.HasInitialFrame;
                    }
                    if (slot.HasInitialFrame) return true;
                }
            }
            finally
            {
                duplication.ReleaseFrame().CheckError();
            }
        }
        return false;
    }

    private static bool CopyDesktopResourceToCacheLocked(OutputSlot slot, IDXGIResource resource)
    {
        using ID3D11Texture2D desktopTex = resource.QueryInterface<ID3D11Texture2D>();
        Texture2DDescription desc = desktopTex.Description;
        if (desc.Format != Format.B8G8R8A8_UNorm || desc.ArraySize != 1 || desc.MipLevels != 1 ||
            desc.SampleDescription.Count != 1 || desc.SampleDescription.Quality != 0)
        {
            return false;
        }

        // Reconcile actual texture dimensions against expected rotation so already-rotated or unexpected surfaces never OOB.
        int w = (int)desc.Width;
        int h = (int)desc.Height;
        bool rotated90 = slot.Rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270;
        if (rotated90)
        {
            if (w != slot.Bounds.Height || h != slot.Bounds.Width)
            {
                return false;
            }
        }
        else if (w != slot.Bounds.Width || h != slot.Bounds.Height)
        {
            return false;
        }

        if (slot.LastFrameTexture == null ||
            slot.LastFrameTexture.Description.Width != desc.Width ||
            slot.LastFrameTexture.Description.Height != desc.Height)
        {
            slot.LastFrameTexture?.Dispose();
            slot.LastFrameTexture = null;
            slot.HasInitialFrame = false;
            slot.StagingTexture?.Dispose();
            slot.StagingTexture = null;
            slot.TexWidth = w;
            slot.TexHeight = h;

            Texture2DDescription cacheDesc = new()
            {
                Width = desc.Width,
                Height = desc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None
            };
            slot.LastFrameTexture = slot.Adapter.Device!.CreateTexture2D(cacheDesc);
        }

        slot.Adapter.Context!.CopyResource(slot.LastFrameTexture, desktopTex);
        return true;
    }

    private static bool TryCreateDuplicationLocked(OutputSlot slot)
    {
        slot.Adapter.Adapter.EnumOutputs(slot.OutputIndex, out IDXGIOutput output).CheckError();
        using (output)
        {
            if (!slot.Matches(output.Description)) return false;
            using IDXGIOutput1 output1 = output.QueryInterface<IDXGIOutput1>();
            slot.Duplication = output1.DuplicateOutput(slot.Adapter.Device!);
            ModeRotation rotation = slot.Duplication.Description.Rotation;
            if (rotation != slot.Rotation) return false;
            slot.HasInitialFrame = false;
            return true;
        }
    }

    private static SKBitmap ReadbackOutputsToBitmapLocked(Rectangle captureRect, List<OutputSlot> slots)
    {
        int width = captureRect.Width;
        int height = captureRect.Height;
        int stride = checked(width * 4);

        SKBitmap bitmap = RentPooledBitmap(width, height, slots, out byte[] buffer);
        try
        {
            MemoryMarshal.Cast<byte, uint>(buffer).Fill(0xFF000000u);
            List<ReadbackJob> jobs = new(slots.Count);

            foreach (OutputSlot slot in slots)
            {
                Rectangle inter = Rectangle.Intersect(captureRect, slot.Bounds);
                if (inter.Width <= 0 || inter.Height <= 0) continue;

                int localX = inter.X - slot.Bounds.X;
                int localY = inter.Y - slot.Bounds.Y;
                Box srcBox = TransformDesktopRectToTextureBox(localX, localY, inter.Width, inter.Height,
                    slot.TexWidth, slot.TexHeight, slot.Rotation);

                ID3D11Texture2D staging = slot.EnsureStagingTexture();
                ValidateBox(srcBox, slot.LastFrameTexture!.Description);
                ValidateBox(srcBox, staging.Description);
                slot.Adapter.Context!.CopySubresourceRegion(staging, 0, (uint)srcBox.Left, (uint)srcBox.Top,
                    0, slot.LastFrameTexture, 0, srcBox);

                jobs.Add(new ReadbackJob(slot.Adapter.Context!, staging, srcBox, inter.X - captureRect.X, inter.Y - captureRect.Y,
                    inter.Width, inter.Height, slot.Rotation));
            }

            fixed (byte* dstPtr = buffer)
            {
                IntPtr dstBaseInt = (IntPtr)dstPtr;
                ExecuteMappedReadbackJobs(jobs, dstBaseInt, stride, buffer.Length);
            }

            bitmap.NotifyPixelsChanged();
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static void ValidateBox(Box box, Texture2DDescription texture)
    {
        if (box.Left < 0 || box.Top < 0 || box.Right <= box.Left || box.Bottom <= box.Top ||
            box.Right > texture.Width || box.Bottom > texture.Height || box.Front != 0 || box.Back != 1)
            throw new InvalidOperationException("Readback outside texture bounds.");
    }

    private static Box TransformDesktopRectToTextureBox(int dx, int dy, int dw, int dh, int texW, int texH, ModeRotation rotation)
    {
        int dx1 = dx + dw;
        int dy1 = dy + dh;
        return rotation switch
        {
            ModeRotation.Rotate90 => new Box(dy, texH - dx1, 0, dy1, texH - dx, 1),
            ModeRotation.Rotate180 => new Box(texW - dx1, texH - dy1, 0, texW - dx, texH - dy, 1),
            ModeRotation.Rotate270 => new Box(texW - dy1, dx, 0, texW - dy, dx1, 1),
            _ => new Box(dx, dy, 0, dx1, dy1, 1)
        };
    }

    private readonly struct ReadbackJob(ID3D11DeviceContext context, ID3D11Texture2D staging, Box srcBox,
        int dstX, int dstY, int dstW, int dstH, ModeRotation rotation)
    {
        public readonly ID3D11DeviceContext Context = context;
        public readonly ID3D11Texture2D Staging = staging;
        public readonly Box SrcBox = srcBox;
        public readonly int DstX = dstX;
        public readonly int DstY = dstY;
        public readonly int DstW = dstW;
        public readonly int DstH = dstH;
        public readonly ModeRotation Rotation = rotation;
    }

    private static void ExecuteMappedReadbackJobs(List<ReadbackJob> jobs, IntPtr dstBaseInt, int dstStride, int dstLength)
    {
        if (jobs.Count == 0) return;

        List<(ReadbackJob job, MappedSubresource mapped)> mappedList = new(jobs.Count);
        try
        {
            // Map all staging textures sequentially on their D3D11 contexts (D3D11 immediate context is single-threaded).
            foreach (ReadbackJob job in jobs)
            {
                if (job.Context.Map(job.Staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mapped).Failure)
                {
                    throw new InvalidOperationException("Failed to map D3D11 staging texture for readback.");
                }
                mappedList.Add((job, mapped));
                ValidateMapping(job, mapped, dstBaseInt, dstStride, dstLength);
            }

            // Copy + rotate + set alpha=255 across all monitors and bands in parallel!
            if (mappedList.Count == 1)
            {
                var (job, mapped) = mappedList[0];
                CopyRotatedSubrect(
                    (byte*)mapped.DataPointer, (int)mapped.RowPitch,
                    job.SrcBox.Left, job.SrcBox.Top, job.SrcBox.Right - job.SrcBox.Left, job.SrcBox.Bottom - job.SrcBox.Top,
                    (byte*)dstBaseInt, dstStride, job.DstX, job.DstY, job.Rotation, parallel: true);
            }
            else
            {
                Parallel.For(0, mappedList.Count, i =>
                {
                    var (job, mapped) = mappedList[i];
                    CopyRotatedSubrect(
                        (byte*)mapped.DataPointer, (int)mapped.RowPitch,
                        job.SrcBox.Left, job.SrcBox.Top, job.SrcBox.Right - job.SrcBox.Left, job.SrcBox.Bottom - job.SrcBox.Top,
                        (byte*)dstBaseInt, dstStride, job.DstX, job.DstY, job.Rotation, parallel: true);
                });
            }
        }
        finally
        {
            for (int i = mappedList.Count - 1; i >= 0; i--)
            {
                mappedList[i].job.Context.Unmap(mappedList[i].job.Staging, 0);
            }
        }
    }

    private static void ValidateMapping(ReadbackJob job, MappedSubresource mapped, IntPtr destination, int stride, int length)
    {
        Texture2DDescription desc = job.Staging.Description;
        Box box = job.SrcBox;
        ValidateBox(box, desc);
        int pitch = checked((int)mapped.RowPitch);
        bool transpose = job.Rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270;
        int sourceWidth = box.Right - box.Left, sourceHeight = box.Bottom - box.Top;
        checked
        {
            if (mapped.DataPointer == IntPtr.Zero || pitch <= 0 || box.Right * 4 > pitch ||
                ((long)box.Bottom - 1) * pitch + box.Right * 4 > (long)desc.Height * pitch ||
                job.DstW != (transpose ? sourceHeight : sourceWidth) || job.DstH != (transpose ? sourceWidth : sourceHeight) ||
                destination == IntPtr.Zero || job.DstX < 0 || job.DstY < 0 || stride <= 0 ||
                (job.DstX + job.DstW) * 4 > stride ||
                (long)(job.DstY + job.DstH - 1) * stride + (job.DstX + job.DstW) * 4 > length)
                throw new InvalidOperationException("Invalid mapped desktop or destination extent.");
        }
    }

    /// <summary>
    /// Copies a sub-rectangle from a mapped BGRA texture into the destination virtual desktop buffer, applying
    /// clockwise DXGI ModeRotation and forcing every pixel's alpha byte to 255 in a single pass.
    /// </summary>
    private static void CopyRotatedSubrect(byte* srcBase, int srcPitch, int srcX0, int srcY0, int srcW, int srcH,
        byte* dstBase, int dstStride, int dstX0, int dstY0, ModeRotation rotation, bool parallel)
    {
        if (srcW <= 0 || srcH <= 0) return;

        IntPtr srcBaseInt = (IntPtr)srcBase;
        IntPtr dstBaseInt = (IntPtr)dstBase;
        bool useParallel = parallel && (long)srcW * srcH >= 250_000;

        if (rotation is ModeRotation.Identity or ModeRotation.Unspecified)
        {
            int bands = useParallel ? Math.Min(8, Math.Max(1, srcH / 64)) : 1;
            void CopyBand(int y0, int y1)
            {
                byte* sb = (byte*)srcBaseInt;
                byte* db = (byte*)dstBaseInt;
                Vector<uint> alpha = new(0xFF000000u);
                int vecLen = Vector<uint>.Count;

                for (int y = y0; y < y1; y++)
                {
                    uint* s = (uint*)(sb + (long)(srcY0 + y) * srcPitch) + srcX0;
                    uint* d = (uint*)(db + (long)(dstY0 + y) * dstStride) + dstX0;
                    int x = 0;
                    for (; x <= srcW - vecLen; x += vecLen)
                    {
                        (new Vector<uint>(new ReadOnlySpan<uint>(s + x, vecLen)) | alpha)
                            .CopyTo(new Span<uint>(d + x, vecLen));
                    }
                    for (; x < srcW; x++) d[x] = s[x] | 0xFF000000u;
                }
            }

            if (bands <= 1) CopyBand(0, srcH);
            else Parallel.For(0, bands, b => CopyBand(srcH * b / bands, srcH * (b + 1) / bands));
            return;
        }

        if (rotation == ModeRotation.Rotate180)
        {
            int bands = useParallel ? Math.Min(8, Math.Max(1, srcH / 64)) : 1;
            void CopyBand180(int y0, int y1)
            {
                byte* sb = (byte*)srcBaseInt;
                byte* db = (byte*)dstBaseInt;
                for (int y = y0; y < y1; y++)
                {
                    uint* s = (uint*)(sb + (long)(srcY0 + y) * srcPitch) + srcX0;
                    uint* d = (uint*)(db + (long)(dstY0 + (srcH - 1 - y)) * dstStride) + dstX0;
                    for (int x = 0; x < srcW; x++)
                    {
                        d[srcW - 1 - x] = s[x] | 0xFF000000u;
                    }
                }
            }

            if (bands <= 1) CopyBand180(0, srcH);
            else Parallel.For(0, bands, b => CopyBand180(srcH * b / bands, srcH * (b + 1) / bands));
            return;
        }

        // Rotate90 (dx = srcH - 1 - y, dy = x) or Rotate270 (dx = y, dy = srcW - 1 - x) using 32x32 cache-friendly tiles.
        bool rot90 = rotation == ModeRotation.Rotate90;
        const int Tile = 32;
        int tileRows = (srcH + Tile - 1) / Tile;

        void CopyTileRow(int tr)
        {
            byte* sb = (byte*)srcBaseInt;
            byte* db = (byte*)dstBaseInt;
            int y0 = tr * Tile;
            int y1 = Math.Min(srcH, y0 + Tile);

            for (int x0 = 0; x0 < srcW; x0 += Tile)
            {
                int x1 = Math.Min(srcW, x0 + Tile);
                for (int y = y0; y < y1; y++)
                {
                    uint* sRow = (uint*)(sb + (long)(srcY0 + y) * srcPitch) + srcX0;
                    int dx = rot90 ? (srcH - 1 - y) : y;
                    int absDstX = dstX0 + dx;

                    if (rot90)
                    {
                        for (int x = x0; x < x1; x++)
                        {
                            uint* dRow = (uint*)(db + (long)(dstY0 + x) * dstStride);
                            dRow[absDstX] = sRow[x] | 0xFF000000u;
                        }
                    }
                    else
                    {
                        for (int x = x0; x < x1; x++)
                        {
                            uint* dRow = (uint*)(db + (long)(dstY0 + (srcW - 1 - x)) * dstStride);
                            dRow[absDstX] = sRow[x] | 0xFF000000u;
                        }
                    }
                }
            }
        }

        if (!useParallel || tileRows <= 1)
        {
            for (int tr = 0; tr < tileRows; tr++) CopyTileRow(tr);
        }
        else
        {
            Parallel.For(0, tileRows, CopyTileRow);
        }
    }

    private static SKBitmap RentPooledBitmap(int width, int height, List<OutputSlot> slots, out byte[] buffer)
    {
        int stride = checked(width * 4);
        int byteCount = checked(stride * height);
        int epoch;

        lock (PoolLock)
        {
            epoch = _poolEpoch;
            if (_bufferPools.TryGetValue(byteCount, out Stack<byte[]>? stack) && stack.Count > 0)
            {
                buffer = stack.Pop();
            }
            else
            {
                buffer = GC.AllocateUninitializedArray<byte>(byteCount, pinned: true);
            }
        }

        AdapterSession[] owners = slots.Select(slot => slot.Adapter).Distinct().ToArray();
        SKBitmap bitmap = new();
        foreach (AdapterSession owner in owners) owner.Retain();
        IntPtr pixelPtr;
        fixed (byte* data = buffer) pixelPtr = (IntPtr)data;
        byte[] capturedBuffer = buffer;
        int released = 0;

        void ReleaseOnce()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                foreach (AdapterSession owner in owners) owner.Release();
                ReturnPooledBuffer(capturedBuffer, byteCount, epoch);
            }
        }

        try
        {
            if (!bitmap.InstallPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul),
                pixelPtr, stride, (_, _) => ReleaseOnce()))
            {
                throw new InvalidOperationException("Unable to install pooled pixel buffer into SKBitmap.");
            }
            return bitmap;
        }
        catch
        {
            ReleaseOnce();
            bitmap.Dispose();
            throw;
        }
    }

    private static void ReturnPooledBuffer(byte[] buffer, int byteCount, int epoch)
    {
        lock (PoolLock)
        {
            if (epoch != _poolEpoch) return;
            if (!_bufferPools.TryGetValue(byteCount, out Stack<byte[]>? stack))
            {
                if (_bufferPools.Count >= 2) return;
                stack = new Stack<byte[]>(MaxBuffersPerSize);
                _bufferPools[byteCount] = stack;
            }
            if (stack.Count < MaxBuffersPerSize)
            {
                stack.Push(buffer);
            }
        }
    }

    private static void ClearBufferPools()
    {
        lock (PoolLock)
        {
            _poolEpoch++;
            _bufferPools.Clear();
        }
    }

    private static void DisposeAllLocked()
    {
        foreach (OutputSlot slot in _outputs)
        {
            slot.ReleaseTransient();
        }
        _outputs.Clear();

        foreach (AdapterSession adapter in _adapters)
        {
            adapter.Release();
        }
        _adapters.Clear();

        _factory?.Dispose();
        _factory = null;
        _topologyInitialized = false;
    }

    private sealed class AdapterSession(IDXGIAdapter1 adapter)
    {
        private int _references = 1;
        public IDXGIAdapter1 Adapter { get; } = adapter;
        public ID3D11Device? Device { get; private set; }
        public ID3D11DeviceContext? Context { get; private set; }
        public void Retain() => Interlocked.Increment(ref _references);

        public void Release()
        {
            if (Interlocked.Decrement(ref _references) != 0) return;
            Context?.Dispose();
            Device?.Dispose();
            Adapter.Dispose();
        }

        public bool EnsureDevice()
        {
            if (Device != null && Context != null) return true;
            if (D3D11.D3D11CreateDevice(Adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device? dev, out ID3D11DeviceContext? ctx).Failure ||
                dev == null || ctx == null)
            {
                ctx?.Dispose();
                dev?.Dispose();
                return false;
            }

            Device = dev;
            Context = ctx;
            return true;
        }

    }

    private sealed class OutputSlot(AdapterSession adapter, uint outputIndex, string deviceName,
        Rectangle bounds, ModeRotation rotation, int texWidth, int texHeight, bool isHdr)
    {
        public AdapterSession Adapter { get; } = adapter;
        public uint OutputIndex { get; } = outputIndex;
        public string DeviceName { get; } = deviceName;
        public Rectangle Bounds { get; } = bounds;
        public ModeRotation Rotation { get; set; } = rotation;
        public int TexWidth { get; set; } = texWidth;
        public int TexHeight { get; set; } = texHeight;
        public bool IsHdr { get; } = isHdr;

        public IDXGIOutputDuplication? Duplication { get; set; }
        public ID3D11Texture2D? LastFrameTexture { get; set; }
        public ID3D11Texture2D? StagingTexture { get; set; }
        public bool HasInitialFrame { get; set; }

        public bool Matches(OutputDescription desc) =>
            desc.AttachedToDesktop && desc.Rotation == Rotation &&
            string.Equals(desc.DeviceName, DeviceName, StringComparison.OrdinalIgnoreCase) &&
            desc.DesktopCoordinates.Left == Bounds.Left && desc.DesktopCoordinates.Top == Bounds.Top &&
            desc.DesktopCoordinates.Right == Bounds.Right && desc.DesktopCoordinates.Bottom == Bounds.Bottom;

        public ID3D11Texture2D EnsureStagingTexture()
        {
            if (StagingTexture != null &&
                StagingTexture.Description.Width == (uint)TexWidth &&
                StagingTexture.Description.Height == (uint)TexHeight)
            {
                return StagingTexture;
            }

            StagingTexture?.Dispose();
            StagingTexture = null;
            StagingTexture = Adapter.Device!.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)TexWidth,
                Height = (uint)TexHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            });
            return StagingTexture;
        }

        public void ReleaseDuplication()
        {
            Duplication?.Dispose();
            Duplication = null;
            HasInitialFrame = false;
        }

        public void ReleaseTransient()
        {
            ReleaseDuplication();
            StagingTexture?.Dispose();
            StagingTexture = null;
            LastFrameTexture?.Dispose();
            LastFrameTexture = null;
        }
    }
}
