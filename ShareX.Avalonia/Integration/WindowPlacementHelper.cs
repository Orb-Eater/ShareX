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
using Avalonia.Platform;

namespace ShareX.AvaloniaUI.Integration;

public readonly record struct ScreenPlacementArea(
    PixelRect Bounds,
    PixelRect WorkingArea,
    double Scaling,
    bool IsPrimary);

/// <summary>
/// Resolved window placement returned by <see cref="WindowPlacementHelper.ResolveSavedPlacement"/>.
/// </summary>
/// <param name="Width">Resolved client width in DIPs, or <see langword="null"/> to leave unchanged.</param>
/// <param name="Height">Resolved client height in DIPs, or <see langword="null"/> to leave unchanged.</param>
/// <param name="Position">
/// When <paramref name="UseManualPosition"/> is <see langword="true"/>, the exact top-left window position in physical pixels.
/// When <paramref name="UseManualPosition"/> is <see langword="false"/>, an optional anchor inside the target screen's
/// working area used to steer Avalonia's <see cref="WindowStartupLocation.CenterScreen"/> onto that screen.
/// </param>
/// <param name="UseManualPosition">
/// <see langword="true"/> to use <see cref="WindowStartupLocation.Manual"/> at <paramref name="Position"/>;
/// <see langword="false"/> to fall back to <see cref="WindowStartupLocation.CenterScreen"/>.
/// </param>
public readonly record struct ResolvedWindowPlacement(
    double? Width,
    double? Height,
    PixelPoint? Position,
    bool UseManualPosition);

/// <summary>
/// Validates and recovers saved window bounds against the currently connected screens so
/// windows never reopen mostly off-screen or with an unreachable title bar after a monitor layout change.
/// </summary>
public static class WindowPlacementHelper
{
    // Conservative grab-band approximation: native Windows captions are ~31 DIP and custom title bars
    // (MainWindow/PhotoEditor/PixelEditor) are 32-38 DIP; requiring 16 DIP visible keeps all of them grabbable.
    internal const double TitleBarHeightDip = 32;
    internal const double MinVisibleTitleBarWidthDip = 160;
    internal const double MinVisibleTitleBarHeightDip = 16;
    internal const double MinKeepVisibleFraction = 0.85;
    internal const double MinClampVisibleFraction = 0.50;
    internal const double FallbackProbeWidthDip = 300;
    internal const double FallbackProbeHeightDip = 200;

    // Estimated outer non-client chrome (title bar + borders) for standard system-decorated windows before FrameSize is known.
    internal const double DefaultSystemChromeWidthDip = 16;
    internal const double DefaultSystemChromeHeightDip = 40;

    public static void ApplySavedWindowPlacement(
        Window window,
        double? savedWidth,
        double? savedHeight,
        PixelPoint? savedPosition,
        bool? isMaximized = null,
        bool? usesSystemChrome = null)
    {
        ArgumentNullException.ThrowIfNull(window);

        IReadOnlyList<ScreenPlacementArea> screens = GetScreenPlacementAreas(window);
        (double frameW, double frameH) = GetFrameAllowanceDip(window, usesSystemChrome);

        ResolvedWindowPlacement resolved = ResolveSavedPlacement(
            screens,
            window.Width,
            window.Height,
            window.MinWidth,
            window.MinHeight,
            savedWidth,
            savedHeight,
            savedPosition,
            frameW,
            frameH);

        if (resolved.Width.HasValue)
        {
            window.Width = resolved.Width.Value;
        }

        if (resolved.Height.HasValue)
        {
            window.Height = resolved.Height.Value;
        }

        if (resolved.UseManualPosition && resolved.Position.HasValue)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = resolved.Position.Value;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            if (resolved.Position.HasValue)
            {
                window.Position = resolved.Position.Value;
            }
        }

        if (isMaximized.HasValue)
        {
            window.WindowState = isMaximized.Value
                ? WindowState.Maximized
                : WindowState.Normal;
        }
    }

    public static bool IsWindowPlacementUsable(Window window, PixelPoint position)
    {
        ArgumentNullException.ThrowIfNull(window);

        IReadOnlyList<ScreenPlacementArea> screens = GetScreenPlacementAreas(window);
        double probeWidth = GetEffectiveLength(window.Width, window.MinWidth, FallbackProbeWidthDip);
        double probeHeight = GetEffectiveLength(window.Height, window.MinHeight, FallbackProbeHeightDip);
        ScreenPlacementArea? screen = FindScreenForWindow(screens, position, probeWidth, probeHeight);
        return screen.HasValue && IsPlacementUsable(screens, position, probeWidth, probeHeight, screen.Value.Scaling);
    }

    public static IReadOnlyList<ScreenPlacementArea> GetScreenPlacementAreas(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        IReadOnlyList<Screen>? rawScreens = window.Screens?.All;
        if (rawScreens == null || rawScreens.Count == 0)
        {
            return Array.Empty<ScreenPlacementArea>();
        }

        List<ScreenPlacementArea> result = new(rawScreens.Count);
        foreach (Screen screen in rawScreens)
        {
            if (screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0)
            {
                result.Add(new ScreenPlacementArea(
                    screen.Bounds,
                    screen.WorkingArea,
                    SanitizeScaling(screen.Scaling),
                    screen.IsPrimary));
            }
        }

        return result;
    }

    public static ResolvedWindowPlacement ResolveSavedPlacement(
        IReadOnlyList<ScreenPlacementArea> screens,
        double currentWidth,
        double currentHeight,
        double minWidth,
        double minHeight,
        double? savedWidth,
        double? savedHeight,
        PixelPoint? savedPosition,
        double frameWidthDip = 0,
        double frameHeightDip = 0)
    {
        double safeMinW = SanitizeNonNegative(minWidth);
        double safeMinH = SanitizeNonNegative(minHeight);
        double safeFrameW = SanitizeNonNegative(frameWidthDip);
        double safeFrameH = SanitizeNonNegative(frameHeightDip);

        double? desiredWidth = ResolveDimension(savedWidth, currentWidth, safeMinW);
        double? desiredHeight = ResolveDimension(savedHeight, currentHeight, safeMinH);

        List<ScreenPlacementArea> validScreens = FilterValidScreens(screens);
        if (validScreens.Count == 0)
        {
            return new ResolvedWindowPlacement(desiredWidth, desiredHeight, null, UseManualPosition: false);
        }

        ScreenPlacementArea primaryScreen = GetPrimaryScreen(validScreens);

        if (!savedPosition.HasValue)
        {
            (double? clampedW, double? clampedH) = ClampSizeToWorkingArea(
                desiredWidth, desiredHeight, safeMinW, safeMinH,
                primaryScreen.WorkingArea, primaryScreen.Scaling, safeFrameW, safeFrameH);
            return new ResolvedWindowPlacement(clampedW, clampedH, null, UseManualPosition: false);
        }

        double probeWidth = desiredWidth ?? FallbackProbeWidthDip;
        double probeHeight = desiredHeight ?? FallbackProbeHeightDip;
        ScreenPlacementArea? bestScreen = FindScreenForValidScreens(validScreens, savedPosition.Value, probeWidth, probeHeight);

        if (!bestScreen.HasValue)
        {
            (double? clampedW, double? clampedH) = ClampSizeToWorkingArea(
                desiredWidth, desiredHeight, safeMinW, safeMinH,
                primaryScreen.WorkingArea, primaryScreen.Scaling, safeFrameW, safeFrameH);
            return new ResolvedWindowPlacement(clampedW, clampedH, primaryScreen.WorkingArea.Position, UseManualPosition: false);
        }

        ScreenPlacementArea target = bestScreen.Value;
        double scaling = SanitizeScaling(target.Scaling);
        int widthPx = ToPositivePixels(probeWidth, scaling);
        int heightPx = ToPositivePixels(probeHeight, scaling);

        double visibleFraction = ComputeVisibleFraction(validScreens, savedPosition.Value, widthPx, heightPx);
        bool titleBarReachable = IsTitleBarReachable(validScreens, savedPosition.Value, widthPx, heightPx, scaling);

        if (titleBarReachable && visibleFraction >= MinKeepVisibleFraction)
        {
            return new ResolvedWindowPlacement(desiredWidth, desiredHeight, savedPosition.Value, UseManualPosition: true);
        }

        (double? recoveredW, double? recoveredH) = ClampSizeToWorkingArea(
            desiredWidth, desiredHeight, safeMinW, safeMinH,
            target.WorkingArea, scaling, safeFrameW, safeFrameH);

        if (visibleFraction < MinClampVisibleFraction)
        {
            return new ResolvedWindowPlacement(recoveredW, recoveredH, target.WorkingArea.Position, UseManualPosition: false);
        }

        int clampedOuterWidthPx = ToPositivePixels((recoveredW ?? probeWidth) + safeFrameW, scaling);
        int clampedOuterHeightPx = ToPositivePixels((recoveredH ?? probeHeight) + safeFrameH, scaling);
        PixelPoint clampedPos = ClampPositionToWorkingArea(
            savedPosition.Value, clampedOuterWidthPx, clampedOuterHeightPx, target.WorkingArea);

        return new ResolvedWindowPlacement(recoveredW, recoveredH, clampedPos, UseManualPosition: true);
    }

    public static ScreenPlacementArea? FindScreenForWindow(
        IReadOnlyList<ScreenPlacementArea> screens,
        PixelPoint position,
        double widthDip,
        double heightDip)
    {
        List<ScreenPlacementArea> validScreens = FilterValidScreens(screens);
        return validScreens.Count == 0
            ? null
            : FindScreenForValidScreens(validScreens, position, widthDip, heightDip);
    }

    public static bool IsPlacementUsable(
        IReadOnlyList<ScreenPlacementArea> screens,
        PixelPoint position,
        double widthDip,
        double heightDip,
        double scaling)
    {
        List<ScreenPlacementArea> validScreens = FilterValidScreens(screens);
        if (validScreens.Count == 0)
        {
            return false;
        }

        double safeScaling = SanitizeScaling(scaling);
        int widthPx = ToPositivePixels(widthDip > 0 && double.IsFinite(widthDip) ? widthDip : FallbackProbeWidthDip, safeScaling);
        int heightPx = ToPositivePixels(heightDip > 0 && double.IsFinite(heightDip) ? heightDip : FallbackProbeHeightDip, safeScaling);

        return IsTitleBarReachable(validScreens, position, widthPx, heightPx, safeScaling) &&
            ComputeVisibleFraction(validScreens, position, widthPx, heightPx) >= MinKeepVisibleFraction;
    }

    public static (double? Width, double? Height) ClampSizeToWorkingArea(
        double? widthDip,
        double? heightDip,
        double minWidthDip,
        double minHeightDip,
        PixelRect workingArea,
        double scaling,
        double frameWidthDip = 0,
        double frameHeightDip = 0)
    {
        if (workingArea.Width <= 0 || workingArea.Height <= 0)
        {
            return (widthDip, heightDip);
        }

        double safeScaling = SanitizeScaling(scaling);
        double safeFrameW = SanitizeNonNegative(frameWidthDip);
        double safeFrameH = SanitizeNonNegative(frameHeightDip);
        double workWidthDip = workingArea.Width / safeScaling;
        double workHeightDip = workingArea.Height / safeScaling;

        double maxW = Math.Max(1, workWidthDip - safeFrameW);
        double maxH = Math.Max(1, workHeightDip - safeFrameH);
        double safeMinW = Math.Min(SanitizeNonNegative(minWidthDip), maxW);
        double safeMinH = Math.Min(SanitizeNonNegative(minHeightDip), maxH);

        double? clampedW = widthDip.HasValue && double.IsFinite(widthDip.Value)
            ? Math.Clamp(widthDip.Value, safeMinW, maxW)
            : widthDip;
        double? clampedH = heightDip.HasValue && double.IsFinite(heightDip.Value)
            ? Math.Clamp(heightDip.Value, safeMinH, maxH)
            : heightDip;

        return (clampedW, clampedH);
    }

    public static (double FrameWidthDip, double FrameHeightDip) GetFrameAllowanceDip(Window window, bool? usesSystemChrome = null)
    {
        ArgumentNullException.ThrowIfNull(window);

        if (window.FrameSize.HasValue && window.ClientSize.Width > 0 && window.ClientSize.Height > 0)
        {
            double extraW = Math.Max(0, window.FrameSize.Value.Width - window.ClientSize.Width);
            double extraH = Math.Max(0, window.FrameSize.Value.Height - window.ClientSize.Height);
            return (extraW, extraH);
        }

        bool hasSystemChrome = usesSystemChrome ??
            (!window.ExtendClientAreaToDecorationsHint && window.WindowDecorations != WindowDecorations.None);
        return hasSystemChrome
            ? (DefaultSystemChromeWidthDip, DefaultSystemChromeHeightDip)
            : (0, 0);
    }

    internal static void ApplyClampedSize(Window window, PixelRect workingArea, double scaling, bool? usesSystemChrome = null)
    {
        double? currentW = double.IsFinite(window.Width) && window.Width > 0 ? window.Width : null;
        double? currentH = double.IsFinite(window.Height) && window.Height > 0 ? window.Height : null;
        (double frameW, double frameH) = GetFrameAllowanceDip(window, usesSystemChrome);
        (double? clampedW, double? clampedH) = ClampSizeToWorkingArea(
            currentW, currentH, window.MinWidth, window.MinHeight, workingArea, scaling, frameW, frameH);

        if (clampedW.HasValue && clampedW.Value < window.Width)
        {
            window.Width = clampedW.Value;
        }

        if (clampedH.HasValue && clampedH.Value < window.Height)
        {
            window.Height = clampedH.Value;
        }
    }

    internal static double GetEffectiveLength(double currentLength, double minLength, double fallback)
    {
        double safeMin = SanitizeNonNegative(minLength);
        if (double.IsFinite(currentLength) && currentLength > 0)
        {
            return Math.Max(currentLength, safeMin);
        }

        return safeMin > 0 ? safeMin : fallback;
    }

    internal static ScreenPlacementArea GetPrimaryScreen(IReadOnlyList<ScreenPlacementArea> screens)
    {
        foreach (ScreenPlacementArea screen in screens)
        {
            if (screen.IsPrimary)
            {
                return screen;
            }
        }

        return screens[0];
    }

    private static ScreenPlacementArea? FindScreenForValidScreens(
        List<ScreenPlacementArea> validScreens,
        PixelPoint position,
        double widthDip,
        double heightDip)
    {
        ScreenPlacementArea? best = null;
        long bestOverlap = 0;
        bool bestContainsOrigin = false;

        double safeWidthDip = widthDip > 0 && double.IsFinite(widthDip) ? widthDip : FallbackProbeWidthDip;
        double safeHeightDip = heightDip > 0 && double.IsFinite(heightDip) ? heightDip : FallbackProbeHeightDip;

        foreach (ScreenPlacementArea screen in validScreens)
        {
            double scaling = SanitizeScaling(screen.Scaling);
            int wPx = ToPositivePixels(safeWidthDip, scaling);
            int hPx = ToPositivePixels(safeHeightDip, scaling);

            long overlap = ComputeIntersectionArea(position.X, position.Y, wPx, hPx, screen.WorkingArea);
            if (overlap <= 0)
            {
                continue;
            }

            bool containsOrigin = ContainsPoint(screen.WorkingArea, position);
            if (!best.HasValue ||
                overlap > bestOverlap ||
                (overlap == bestOverlap && containsOrigin && !bestContainsOrigin) ||
                (overlap == bestOverlap && containsOrigin == bestContainsOrigin && screen.IsPrimary && !best.Value.IsPrimary))
            {
                best = screen;
                bestOverlap = overlap;
                bestContainsOrigin = containsOrigin;
            }
        }

        return best;
    }

    private static List<ScreenPlacementArea> FilterValidScreens(IReadOnlyList<ScreenPlacementArea>? screens)
    {
        List<ScreenPlacementArea> result = new(screens?.Count ?? 0);
        if (screens == null)
        {
            return result;
        }

        foreach (ScreenPlacementArea screen in screens)
        {
            if (screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0)
            {
                result.Add(screen);
            }
        }

        return result;
    }

    private static bool IsTitleBarReachable(
        IReadOnlyList<ScreenPlacementArea> screens,
        PixelPoint position,
        int widthPx,
        int heightPx,
        double scaling)
    {
        int titleBarHeightPx = Math.Min(heightPx, ToPositivePixels(TitleBarHeightDip, scaling));
        int requiredWidthPx = Math.Min(widthPx, ToPositivePixels(MinVisibleTitleBarWidthDip, scaling));
        int requiredHeightPx = Math.Min(titleBarHeightPx, ToPositivePixels(MinVisibleTitleBarHeightDip, scaling));

        long rectLeft = position.X;
        long rectTop = position.Y;
        long rectRight = rectLeft + widthPx;
        long rectBottom = rectTop + titleBarHeightPx;

        foreach (ScreenPlacementArea screen in screens)
        {
            PixelRect work = screen.WorkingArea;
            long left = Math.Max(rectLeft, work.X);
            long top = Math.Max(rectTop, work.Y);
            long right = Math.Min(rectRight, (long)work.X + work.Width);
            long bottom = Math.Min(rectBottom, (long)work.Y + work.Height);

            if (right - left >= requiredWidthPx && bottom - top >= requiredHeightPx)
            {
                return true;
            }
        }

        return false;
    }

    private static double ComputeVisibleFraction(
        IReadOnlyList<ScreenPlacementArea> screens,
        PixelPoint position,
        int widthPx,
        int heightPx)
    {
        long totalArea = (long)widthPx * heightPx;
        if (totalArea <= 0)
        {
            return 0;
        }

        long rectLeft = position.X;
        long rectTop = position.Y;
        long rectRight = rectLeft + widthPx;
        long rectBottom = rectTop + heightPx;

        List<(long Left, long Top, long Right, long Bottom)> clips = new(screens.Count);
        List<long> xs = new(screens.Count * 2);

        foreach (ScreenPlacementArea screen in screens)
        {
            PixelRect work = screen.WorkingArea;
            long left = Math.Max(rectLeft, work.X);
            long top = Math.Max(rectTop, work.Y);
            long right = Math.Min(rectRight, (long)work.X + work.Width);
            long bottom = Math.Min(rectBottom, (long)work.Y + work.Height);

            if (right > left && bottom > top)
            {
                clips.Add((left, top, right, bottom));
                xs.Add(left);
                xs.Add(right);
            }
        }

        if (clips.Count == 0)
        {
            return 0;
        }

        if (clips.Count == 1)
        {
            (long left, long top, long right, long bottom) = clips[0];
            return (double)((right - left) * (bottom - top)) / totalArea;
        }

        xs.Sort();
        List<(long Top, long Bottom)> yIntervals = new(clips.Count);
        long coveredArea = 0;

        for (int i = 0; i < xs.Count - 1; i++)
        {
            long x0 = xs[i];
            long x1 = xs[i + 1];
            if (x1 <= x0)
            {
                continue;
            }

            yIntervals.Clear();
            foreach (var clip in clips)
            {
                if (clip.Left <= x0 && clip.Right >= x1)
                {
                    yIntervals.Add((clip.Top, clip.Bottom));
                }
            }

            if (yIntervals.Count == 0)
            {
                continue;
            }

            yIntervals.Sort(static (a, b) => a.Top.CompareTo(b.Top));
            long currentTop = yIntervals[0].Top;
            long currentBottom = yIntervals[0].Bottom;
            long coveredY = 0;

            for (int j = 1; j < yIntervals.Count; j++)
            {
                if (yIntervals[j].Top <= currentBottom)
                {
                    if (yIntervals[j].Bottom > currentBottom)
                    {
                        currentBottom = yIntervals[j].Bottom;
                    }
                }
                else
                {
                    coveredY += currentBottom - currentTop;
                    currentTop = yIntervals[j].Top;
                    currentBottom = yIntervals[j].Bottom;
                }
            }

            coveredY += currentBottom - currentTop;
            coveredArea += (x1 - x0) * coveredY;
        }

        return (double)coveredArea / totalArea;
    }

    private static PixelPoint ClampPositionToWorkingArea(
        PixelPoint position,
        int widthPx,
        int heightPx,
        PixelRect workingArea)
    {
        int maxX = Math.Max(workingArea.X, workingArea.Right - widthPx);
        int maxY = Math.Max(workingArea.Y, workingArea.Bottom - heightPx);
        int x = Math.Clamp(position.X, workingArea.X, maxX);
        int y = Math.Clamp(position.Y, workingArea.Y, maxY);
        return new PixelPoint(x, y);
    }

    private static long ComputeIntersectionArea(int x, int y, int widthPx, int heightPx, PixelRect work)
    {
        long left = Math.Max((long)x, work.X);
        long top = Math.Max((long)y, work.Y);
        long right = Math.Min((long)x + widthPx, (long)work.X + work.Width);
        long bottom = Math.Min((long)y + heightPx, (long)work.Y + work.Height);
        if (right <= left || bottom <= top)
        {
            return 0;
        }

        return (right - left) * (bottom - top);
    }

    private static bool ContainsPoint(PixelRect rect, PixelPoint point) =>
        point.X >= rect.X && point.X < (long)rect.X + rect.Width &&
        point.Y >= rect.Y && point.Y < (long)rect.Y + rect.Height;

    private static double? ResolveDimension(double? saved, double current, double min)
    {
        if (saved.HasValue && double.IsFinite(saved.Value) && saved.Value > 0)
        {
            return Math.Max(saved.Value, min);
        }

        if (double.IsFinite(current) && current > 0)
        {
            return Math.Max(current, min);
        }

        return null;
    }

    private static double SanitizeScaling(double scaling) =>
        double.IsFinite(scaling) && scaling > 0 ? scaling : 1.0;

    private static double SanitizeNonNegative(double value) =>
        double.IsFinite(value) && value > 0 ? value : 0;

    private static int ToPositivePixels(double dips, double scaling)
    {
        double raw = Math.Ceiling(dips * scaling);
        if (!double.IsFinite(raw) || raw < 1)
        {
            return 1;
        }

        return raw >= int.MaxValue ? int.MaxValue : (int)raw;
    }
}
