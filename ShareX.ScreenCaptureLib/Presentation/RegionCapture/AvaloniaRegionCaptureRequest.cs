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

using ShareX.ImageEditor.Integration;
using SkiaSharp;
using System.Drawing;

namespace ShareX.ScreenCaptureLib.Presentation.RegionCapture;

public sealed class AvaloniaRegionCaptureRequest
{
    /// <summary>Frozen CPU screenshot when not backed by <see cref="GpuSnapshot"/>. Ownership transfers to the capture window.</summary>
    public SKBitmap? Screenshot { get; init; }

    /// <summary>Frozen dual-texture GPU snapshot when captured via DXGI. Ownership transfers to the capture window.</summary>
    internal DxgiGpuDesktopSnapshot? GpuSnapshot { get; init; }

    /// <summary>Opt-in monotonic startup diagnostics for this request.</summary>
    internal RegionCaptureSessionDiagnostics? Diagnostics { get; init; }

    /// <summary>
    /// Every pixel of <see cref="Screenshot"/> has alpha 255, as in a screen capture. The overlay then draws
    /// the screenshot's own pixels instead of a full-size copy.
    /// </summary>
    public bool ScreenshotIsOpaque { get; init; }

    /// <summary>Physical-pixel desktop bounds represented by the frozen screenshot.</summary>
    public required Rectangle ScreenBounds { get; init; }

    public required RegionCaptureOptions RegionCaptureOptions { get; init; }

    public required ImageEditorOptions ImageEditorOptions { get; init; }

    public bool EnableAnnotations { get; init; } = true;

    /// <summary>
    /// Allows <see cref="RegionCaptureOptions.MultiRegionMode"/> to select several regions. Only image captures
    /// enable this; callers that need a single rectangle leave it off.
    /// </summary>
    public bool AllowMultipleRegions { get; init; }

    /// <summary>Optional captured cursor bitmap. Ownership transfers to the capture window.</summary>
    public SKBitmap? CursorBitmap { get; init; }

    /// <summary>Cursor draw position in screenshot pixel coordinates.</summary>
    public Point CursorPosition { get; init; }

    /// <summary>When true, opens off-screen once to warm ANGLE/XAML/JIT and parks the window without user visibility.</summary>
    internal bool Prewarm { get; init; }

    /// <summary>
    /// With <see cref="Prewarm"/>: rehearse a whole capture at the real desktop bounds with the user's options while the
    /// window is DWM-cloaked (never drawn on screen, never activated or hit-tested), so XAML, layout, every overlay shader
    /// and the geometry check are done before the first real capture; the window then parks shrunk to 1x1. Falls back to
    /// the small off-screen prewarm when the window cannot be cloaked or the rehearsal cannot finish.
    /// </summary>
    internal bool Rehearsal { get; init; }

    internal void DisposeOwnedResources()
    {
        Screenshot?.Dispose();
        GpuSnapshot?.Dispose();
        CursorBitmap?.Dispose();
    }
}

/// <summary>
/// The capture options the start-up rehearsal uses: the same instances a region capture with the default task
/// settings receives, so the parked window's view model, toolbar and magnifier match the first real capture.
/// </summary>
public sealed record RegionCaptureRehearsalOptions(
    RegionCaptureOptions RegionCaptureOptions,
    ImageEditorOptions ImageEditorOptions,
    bool EnableAnnotations);
