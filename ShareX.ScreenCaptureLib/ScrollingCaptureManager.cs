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

using ShareX.AvaloniaUI.Integration;
using ShareX.HelpersLib;
using ShareX.ScreenCaptureLib.Presentation.RegionCapture;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX.ScreenCaptureLib
{
    internal class ScrollingCaptureManager : IDisposable
    {
        public ScrollingCaptureOptions Options { get; private set; }
        public Bitmap Result { get; private set; }
        public bool IsCapturing => isCapturing;
        public bool WasCanceled => cancelRequested;

        private static readonly object EscapeHookLock = new();
        private static readonly HashSet<WindowsRegionEscapeHook> ActiveEscapeHooks = new();
        private static WindowsRegionEscapeHook _lingeringEscapeHook;

        private volatile bool isCapturing;
        private volatile bool stopRequested;
        private volatile bool cancelRequested;
        private volatile bool canceledByEscape;
        private volatile CancellationTokenSource captureCts;
        private ScrollingCaptureStatus status;
        private WindowInfo selectedWindow;
        private Rectangle selectedRectangle;
        private readonly RegionCaptureOptions regionCaptureOptions;

        // Test seams for headless/automated scrolling capture verification (null in production).
        internal Func<RegionCaptureOptions, Task<(Rectangle Rectangle, WindowInfo WindowInfo)?>> SelectRegionOverride { get; set; }
        internal Func<Rectangle, Bitmap> CaptureFrameOverride { get; set; }
        internal Func<ScrollMethod, bool, int?, ScrollingWheelInputMode, bool, CancellationToken, Task<bool>> SendScrollOverride { get; set; }
        internal bool SkipNativeWindowActivationForTesting { get; set; }
        internal Action<bool> OnEscapeHookLifecycleForTesting { get; set; }

        private const uint GA_ROOT = 2;
        internal const int WheelDeltaPerNotch = 120;
        internal const int MinWheelDelta = 30;
        private const int ModifierReleaseTimeoutMs = 400;
        private const int ModifierPollIntervalMs = 20;
        private const int VkShift = 0x10;
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        public ScrollingCaptureManager(ScrollingCaptureOptions options, RegionCaptureOptions regionCaptureOptions = null)
        {
            Options = options;
            this.regionCaptureOptions = regionCaptureOptions;
        }

        public void Dispose()
        {
            StopCapture();
            Reset();
        }

        private void Reset(bool keepResult = false)
        {
            if (!keepResult && Result != null)
            {
                Result.Dispose();
                Result = null;
            }
        }

        public async Task<ScrollingCaptureStatus> StartCapture()
        {
            if (!isCapturing && selectedWindow != null && !selectedRectangle.IsEmpty)
            {
                isCapturing = true;
                stopRequested = false;
                cancelRequested = false;
                canceledByEscape = false;
                status = ScrollingCaptureStatus.Failed;
                Reset();

                Stopwatch totalTimer = Stopwatch.StartNew();
                string targetProcess = SafeProcessName(selectedWindow);
                string stopReason = "Unknown";
                int capturedFrames = 0;

                ScrollingCaptureRegionWindow regionWindow = null;
                EscapeHookHandle escapeHook = null;
                (POINT From, POINT To)? movedCursor = null;
                ScrollingWheelInputMode wheelInputMode = NormalizeWheelInputMode(Options.WheelInputMode);
                using ScrollingCaptureStitcher stitcher = new();
                using CancellationTokenSource cts = new();
                captureCts = cts;

                try
                {
                    DebugHelper.WriteLine(
                        $"ScrollingCapture: Start. Target={targetProcess}, Rect={selectedRectangle.X},{selectedRectangle.Y} {selectedRectangle.Width}x{selectedRectangle.Height}, " +
                        $"Method={Options.ScrollMethod}, WheelMode={wheelInputMode}, Amount={Options.ScrollAmount}, StartDelay={Options.StartDelay}ms, ScrollDelay={Options.ScrollDelay}ms, " +
                        $"AutoScrollTop={Options.AutoScrollTop}, AutoIgnoreBottomEdge={Options.AutoIgnoreBottomEdge}, ShowRegion={Options.ShowRegion}");

                    escapeHook = StartEscapeHook(() => CancelCapture(byEscape: true));

                    if (Options.ShowRegion && !SkipNativeWindowActivationForTesting)
                    {
                        regionWindow = new ScrollingCaptureRegionWindow(selectedRectangle);
                        regionWindow.Show();
                    }

                    bool activated = !SkipNativeWindowActivationForTesting && selectedWindow.IsHandleCreated && NativeMethods.SetForegroundWindow(selectedWindow.Handle);

                    bool isFullWindow = selectedWindow.IsHandleCreated && IsFullWindowCapture(selectedRectangle, selectedWindow.Rectangle);
                    bool useCenterTarget = isFullWindow;

                    if (OperatingSystem.IsWindows()
                        && !SkipNativeWindowActivationForTesting
                        && Options.ScrollMethod == ScrollMethod.MouseWheel
                        && wheelInputMode == ScrollingWheelInputMode.QuietGutterPark)
                    {
                        POINT initialTarget = useCenterTarget ? GetRegionCenterPoint(selectedRectangle) : GetQuietGutterPoint(selectedRectangle);
                        movedCursor = EnsureCursorAtTarget(initialTarget, useCenterTarget ? "region center" : "quiet gutter");
                    }

                    await DelayCancelableAsync(Options.StartDelay, cts.Token);

                    if (cancelRequested)
                    {
                        stopReason = canceledByEscape ? "CanceledByEscape" : "CanceledByUser";
                        status = ScrollingCaptureStatus.Canceled;
                    }
                    else if (stopRequested)
                    {
                        stopReason = "StoppedByUser";
                    }
                    else
                    {
                        if (OperatingSystem.IsWindows() && !SkipNativeWindowActivationForTesting)
                        {
                            IntPtr fgHandle = NativeMethods.GetForegroundWindow();
                            if (!activated || fgHandle != selectedWindow.Handle)
                            {
                                string fgProcess = SafeProcessName(fgHandle != IntPtr.Zero ? new WindowInfo(fgHandle) : null);
                                DebugHelper.WriteLine($"ScrollingCapture: Foreground check: SetForegroundWindow={activated}, Foreground={fgProcess}, Target={targetProcess}.");
                            }
                        }

                        if (Options.AutoScrollTop && !SkipNativeWindowActivationForTesting)
                        {
                            await WaitForModifiersReleasedAsync(cts.Token);
                            if (!stopRequested && !cts.Token.IsCancellationRequested)
                            {
                                if (!InputHelpers.SendKeyPress(VirtualKeyCode.HOME))
                                {
                                    DebugHelper.WriteLine("ScrollingCapture: SendInput failed for AutoScrollTop HOME.");
                                }
                                NativeMethods.SendMessage(selectedWindow.Handle, (int)WindowsMessages.VSCROLL, (int)ScrollBarCommands.SB_TOP, 0);

                                await DelayCancelableAsync(Options.ScrollDelay, cts.Token);
                            }
                        }

                        Screenshot screenshot = CaptureFrameOverride == null
                            ? new Screenshot() { CaptureCursor = false }
                            : null;

                        Bitmap CaptureNextFrame() => CaptureFrameOverride != null
                            ? CaptureFrameOverride(selectedRectangle)
                            : screenshot.CaptureRectangle(selectedRectangle);

                        bool retriedFirstScroll = false;
                        bool retriedCenterTarget = isFullWindow;
                        bool retriedMidNoMovement = false;
                        bool retriedMidLowConfidence = false;
                        bool loggedFirstRoi = false;
                        bool justBackedUpWheel = false;
                        ScrollMethod scrollMethod = Options.ScrollMethod;
                        int wheelDelta = Math.Max(1, Options.ScrollAmount) * WheelDeltaPerNotch;

                        // Browsers ignore scroll messages, keys go to whatever has focus (often a text box), and Page Down
                        // scrolls almost a full screen, leaving an overlap a page's own title bar can cover completely.
                        // So when the chosen method gives no usable first scroll, switch to the mouse wheel once, which
                        // scrolls whatever is under the cursor by a stitchable amount.
                        bool CanSwitchToMouseWheel() => OperatingSystem.IsWindows() && scrollMethod != ScrollMethod.MouseWheel
                            && stitcher.StitchedFrameCount == 1 && !stopRequested;

                        async Task SwitchToMouseWheelAsync(string why, bool scrollBack)
                        {
                            DebugHelper.WriteLine($"ScrollingCapture: {scrollMethod} gave no usable first scroll ({why}); " +
                                (scrollBack ? "scrolling back and " : "") + "switching to MouseWheel.");

                            // Move the cursor first when parking it so any hover effect settles during the wait instead of mid-capture.
                            bool cursorMovedNow = false;
                            if (!SkipNativeWindowActivationForTesting && wheelInputMode == ScrollingWheelInputMode.QuietGutterPark && movedCursor == null)
                            {
                                POINT parkTarget = useCenterTarget ? GetRegionCenterPoint(selectedRectangle) : GetQuietGutterPoint(selectedRectangle);
                                movedCursor = EnsureCursorAtTarget(parkTarget, useCenterTarget ? "region center" : "quiet gutter");
                                cursorMovedNow = movedCursor != null;
                            }

                            if (scrollBack)
                            {
                                await WaitForModifiersReleasedAsync(cts.Token);
                                bool scrolledBack = await SendScrollInputAsync(scrollMethod, reverse: true, null, wheelInputMode, useCenterTarget, cts.Token);
                                if (!scrolledBack && !stopRequested)
                                {
                                    stopReason = "InputBlocked";
                                    status = ScrollingCaptureStatus.Failed;
                                    stopRequested = true;
                                    return;
                                }
                                await DelayCancelableAsync(Math.Max(Options.ScrollDelay, 150), cts.Token);
                            }
                            else if (cursorMovedNow)
                            {
                                await DelayCancelableAsync(Math.Clamp(Options.ScrollDelay, 100, 200), cts.Token);
                            }

                            scrollMethod = ScrollMethod.MouseWheel;
                            wheelDelta = Math.Clamp(Options.ScrollAmount, 1, 3) * WheelDeltaPerNotch;
                            retriedFirstScroll = false;
                            retriedCenterTarget = isFullWindow;
                            useCenterTarget = isFullWindow;
                            retriedMidNoMovement = false;
                            retriedMidLowConfidence = false;
                            justBackedUpWheel = false;

                            if (stopRequested)
                            {
                                return; // keep the first frame as the result
                            }

                            if (!scrollBack)
                            {
                                if (cursorMovedNow)
                                {
                                    // Re-capture a settled reference frame so hover UI triggered by moving the cursor matches frame 2.
                                    stitcher.Reset();
                                }
                                else
                                {
                                    // The page never moved, so frame 1 is still exact; start scrolling with the wheel directly.
                                    await WaitForModifiersReleasedAsync(cts.Token);
                                    bool sent = await SendScrollInputAsync(scrollMethod, reverse: false, wheelDelta, wheelInputMode, useCenterTarget, cts.Token);
                                    if (!sent && !stopRequested)
                                    {
                                        stopReason = "InputBlocked";
                                        status = ScrollingCaptureStatus.Failed;
                                        stopRequested = true;
                                        return;
                                    }
                                    if (Options.ScrollDelay > 0)
                                    {
                                        await DelayCancelableAsync(Options.ScrollDelay, cts.Token);
                                    }
                                }

                                return;
                            }

                            // Check where the scroll-back actually landed against frame 1: exact return or undershoot keeps
                            // frame 1 intact (no lost content); overshoot resets and starts fresh from the current view.
                            using Bitmap afterBack = CaptureNextFrame();
                            if (afterBack == null)
                            {
                                stopReason = "CaptureReturnedNull";
                                DebugHelper.WriteLine($"ScrollingCapture: Post-scroll-back capture returned null for rect {selectedRectangle.Width}x{selectedRectangle.Height}.");
                                status = stitcher.StitchedFrameCount == 0
                                    ? ScrollingCaptureStatus.Failed
                                    : ScrollingCaptureStatus.PartiallySuccessful;
                                stopRequested = true;
                                return;
                            }

                            capturedFrames++;
                            StitchResult backStitch = await Task.Run(() => stitcher.AddFrame(afterBack, Options.AutoIgnoreBottomEdge));

                            if (backStitch.Outcome == StitchOutcome.Matched || backStitch.Outcome == StitchOutcome.Guessed)
                            {
                                DebugHelper.WriteLine($"ScrollingCapture: Scroll-back landed below frame 1; kept frame 1 and stitched ({backStitch.FormatSummary()}).");
                                if (backStitch.Outcome == StitchOutcome.Guessed)
                                {
                                    status = ScrollingCaptureStatus.PartiallySuccessful;
                                }
                                else if (status != ScrollingCaptureStatus.PartiallySuccessful)
                                {
                                    status = ScrollingCaptureStatus.Successful;
                                }
                            }
                            else if (backStitch.Outcome != StitchOutcome.NoMovement)
                            {
                                DebugHelper.WriteLine($"ScrollingCapture: Scroll-back did not land at or below frame 1 ({backStitch.FormatSummary()}); starting fresh from current view.");
                                stitcher.Reset();
                                await Task.Run(() => stitcher.AddFrame(afterBack, Options.AutoIgnoreBottomEdge));
                                status = ScrollingCaptureStatus.Successful;
                            }

                            if (stopRequested)
                            {
                                return;
                            }

                            await WaitForModifiersReleasedAsync(cts.Token);
                            bool sentAfterBack = await SendScrollInputAsync(scrollMethod, reverse: false, wheelDelta, wheelInputMode, useCenterTarget, cts.Token);
                            if (!sentAfterBack && !stopRequested)
                            {
                                stopReason = "InputBlocked";
                                status = stitcher.StitchedFrameCount <= 1
                                    ? ScrollingCaptureStatus.Failed
                                    : ScrollingCaptureStatus.PartiallySuccessful;
                                stopRequested = true;
                                return;
                            }
                            if (Options.ScrollDelay > 0)
                            {
                                await DelayCancelableAsync(Options.ScrollDelay, cts.Token);
                            }
                        }

                        while (!stopRequested)
                        {
                            using Bitmap frame = CaptureNextFrame();

                            if (cancelRequested)
                            {
                                stopReason = canceledByEscape ? "CanceledByEscape" : "CanceledByUser";
                                status = ScrollingCaptureStatus.Canceled;
                                break;
                            }

                            if (frame == null)
                            {
                                stopReason = "CaptureReturnedNull";
                                DebugHelper.WriteLine($"ScrollingCapture: Frame {capturedFrames + 1} capture returned null for rect {selectedRectangle.Width}x{selectedRectangle.Height}.");
                                status = stitcher.StitchedFrameCount == 0
                                    ? ScrollingCaptureStatus.Failed
                                    : ScrollingCaptureStatus.PartiallySuccessful;
                                break;
                            }

                            capturedFrames++;

                            Stopwatch stitchTimer = Stopwatch.StartNew();
                            StitchResult stitch = await Task.Run(() => stitcher.AddFrame(frame, Options.AutoIgnoreBottomEdge));
                            stitchTimer.Stop();

                            if (cancelRequested)
                            {
                                stopReason = canceledByEscape ? "CanceledByEscape" : "CanceledByUser";
                                status = ScrollingCaptureStatus.Canceled;
                                break;
                            }

                            if (stitch.Outcome == StitchOutcome.FirstFrame)
                            {
                                status = ScrollingCaptureStatus.Successful;
                            }
                            else if (stitch.Outcome == StitchOutcome.NoMovement)
                            {
                                if (justBackedUpWheel)
                                {
                                    // Backing up landed back on the previous frame (e.g. clamped at the top of the page);
                                    // send one forward scroll at the smaller step instead of stopping early.
                                    justBackedUpWheel = false;
                                    if (stopRequested)
                                    {
                                        stopReason = "StoppedByUser";
                                        break;
                                    }

                                    await WaitForModifiersReleasedAsync(cts.Token);
                                    bool sentRetry = await SendScrollInputAsync(scrollMethod, reverse: false, wheelDelta, wheelInputMode, useCenterTarget, cts.Token);
                                    if (!sentRetry && !stopRequested)
                                    {
                                        stopReason = "InputBlocked";
                                        status = stitcher.StitchedFrameCount <= 1
                                            ? ScrollingCaptureStatus.Failed
                                            : ScrollingCaptureStatus.PartiallySuccessful;
                                        break;
                                    }
                                    await DelayCancelableAsync(Math.Max(Options.ScrollDelay, 150), cts.Token);
                                    continue;
                                }

                                if (stitcher.StitchedFrameCount == 1 && !retriedFirstScroll)
                                {
                                    retriedFirstScroll = true;
                                    int settleDelay = Math.Clamp(Options.ScrollDelay, 150, 350);
                                    DebugHelper.WriteLine($"ScrollingCapture: No movement after first scroll ({stitch.FormatSummary()}); waiting {settleDelay}ms to re-check.");
                                    await DelayCancelableAsync(settleDelay, cts.Token);
                                    continue;
                                }

                                if (CanSwitchToMouseWheel())
                                {
                                    await SwitchToMouseWheelAsync("no movement", scrollBack: false);
                                    continue;
                                }

                                // If the quiet left gutter landed on a non-scrolling sidebar or border on a sub-region capture,
                                // fall back once to the region center before giving up.
                                if (stitcher.StitchedFrameCount == 1 && OperatingSystem.IsWindows()
                                    && scrollMethod == ScrollMethod.MouseWheel && !retriedCenterTarget && !stopRequested)
                                {
                                    retriedCenterTarget = true;
                                    useCenterTarget = true;
                                    retriedFirstScroll = false;
                                    DebugHelper.WriteLine($"ScrollingCapture: Quiet gutter gave no movement on first scroll ({stitch.FormatSummary()}); falling back to region center.");

                                    if (!SkipNativeWindowActivationForTesting && wheelInputMode == ScrollingWheelInputMode.QuietGutterPark)
                                    {
                                        movedCursor = EnsureCursorAtTarget(GetRegionCenterPoint(selectedRectangle), "region center", movedCursor);
                                    }

                                    await WaitForModifiersReleasedAsync(cts.Token);
                                    bool sentCenter = await SendScrollInputAsync(scrollMethod, reverse: false, wheelDelta, wheelInputMode, useCenterTarget, cts.Token);
                                    if (!sentCenter && !stopRequested)
                                    {
                                        stopReason = "InputBlocked";
                                        status = ScrollingCaptureStatus.Failed;
                                        break;
                                    }

                                    await DelayCancelableAsync(Math.Max(Options.ScrollDelay, 150), cts.Token);
                                    continue;
                                }

                                if (stitcher.StitchedFrameCount > 1 && !retriedMidNoMovement && !stopRequested)
                                {
                                    retriedMidNoMovement = true;
                                    int settleDelay = Math.Clamp(Options.ScrollDelay, 150, 350);
                                    DebugHelper.WriteLine($"ScrollingCapture: No movement on frame {capturedFrames} ({stitch.FormatSummary()}); waiting {settleDelay}ms to re-check.");
                                    await DelayCancelableAsync(settleDelay, cts.Token);
                                    continue;
                                }

                                stopReason = stitcher.StitchedFrameCount == 1 ? "NoMovementAfterFirstScroll" : "ReachedBottom";
                                DebugHelper.WriteLine($"ScrollingCapture: Stopped ({stopReason}) on frame {capturedFrames} ({stitch.FormatSummary()}).");
                                break;
                            }
                            else if (stitch.Outcome == StitchOutcome.Matched || stitch.Outcome == StitchOutcome.Guessed)
                            {
                                retriedMidNoMovement = false;
                                retriedMidLowConfidence = false;

                                if (!loggedFirstRoi)
                                {
                                    loggedFirstRoi = true;
                                    DebugHelper.WriteLine($"ScrollingCapture: Frame {capturedFrames} stitched in {stitchTimer.ElapsedMilliseconds}ms ({stitch.FormatSummary()}).");
                                }
                                else if (stitch.Outcome == StitchOutcome.Guessed)
                                {
                                    DebugHelper.WriteLine($"ScrollingCapture: Frame {capturedFrames} used blank-gap fallback in {stitchTimer.ElapsedMilliseconds}ms ({stitch.FormatSummary()}).");
                                }

                                if (stitch.Outcome == StitchOutcome.Guessed)
                                {
                                    status = ScrollingCaptureStatus.PartiallySuccessful;
                                }
                                else if (status != ScrollingCaptureStatus.PartiallySuccessful)
                                {
                                    status = ScrollingCaptureStatus.Successful;
                                }
                            }
                            else if (stitch.Outcome == StitchOutcome.MaxSizeReached)
                            {
                                status = ScrollingCaptureStatus.PartiallySuccessful;
                                stopReason = stitch.Reason;
                                DebugHelper.WriteLine($"ScrollingCapture: Stopped on frame {capturedFrames} ({stitch.FormatSummary()}).");
                                break;
                            }
                            else
                            {
                                if (stitch.Outcome == StitchOutcome.Failed && CanSwitchToMouseWheel())
                                {
                                    await SwitchToMouseWheelAsync($"stitch failed on frame {capturedFrames}: {stitch.FormatSummary()}", scrollBack: true);
                                    continue;
                                }

                                // If a mouse-wheel step left too little usable overlap (e.g. short pane with CSS fade masks),
                                // halve the wheel delta (including fractional deltas 120 -> 60 -> 30) and back up by the difference.
                                if (stitch.Outcome == StitchOutcome.Failed && OperatingSystem.IsWindows()
                                    && scrollMethod == ScrollMethod.MouseWheel && wheelDelta > MinWheelDelta && !stopRequested)
                                {
                                    int nextDelta = ComputeNextWheelDelta(wheelDelta);
                                    int backDelta = wheelDelta - nextDelta;
                                    DebugHelper.WriteLine(
                                        $"ScrollingCapture: Stitch failed at MouseWheel delta={wheelDelta} on frame {capturedFrames} in {stitchTimer.ElapsedMilliseconds}ms " +
                                        $"({stitch.FormatSummary()}); scrolling back delta={backDelta} and retrying with delta={nextDelta}.");
                                    wheelDelta = nextDelta;
                                    retriedMidLowConfidence = false;
                                    await WaitForModifiersReleasedAsync(cts.Token);
                                    bool backedUp = await SendScrollInputAsync(ScrollMethod.MouseWheel, reverse: true, backDelta, wheelInputMode, useCenterTarget, cts.Token);
                                    if (!backedUp && !stopRequested)
                                    {
                                        stopReason = "InputBlocked";
                                        status = stitcher.StitchedFrameCount <= 1
                                            ? ScrollingCaptureStatus.Failed
                                            : ScrollingCaptureStatus.PartiallySuccessful;
                                        break;
                                    }
                                    justBackedUpWheel = backedUp;
                                    await DelayCancelableAsync(Math.Max(Options.ScrollDelay, 150), cts.Token);
                                    continue;
                                }

                                if (stitch.Outcome == StitchOutcome.Failed && stitch.Reason == "LowMatchConfidence"
                                    && !retriedMidLowConfidence && !stopRequested)
                                {
                                    retriedMidLowConfidence = true;
                                    int settleDelay = Math.Clamp(Options.ScrollDelay, 150, 350);
                                    DebugHelper.WriteLine(
                                        $"ScrollingCapture: LowMatchConfidence on frame {capturedFrames} in {stitchTimer.ElapsedMilliseconds}ms " +
                                        $"({stitch.FormatSummary()}); waiting {settleDelay}ms to re-check.");
                                    await DelayCancelableAsync(settleDelay, cts.Token);
                                    continue;
                                }

                                status = ScrollingCaptureStatus.Failed;
                                stopReason = stitch.Reason;
                                DebugHelper.WriteLine($"ScrollingCapture: Stitch failed on frame {capturedFrames} in {stitchTimer.ElapsedMilliseconds}ms ({stitch.FormatSummary()}).");
                                break;
                            }

                            if (stopRequested)
                            {
                                stopReason = "StoppedByUser";
                                break;
                            }

                            justBackedUpWheel = false;
                            await WaitForModifiersReleasedAsync(cts.Token);
                            bool sentForward = await SendScrollInputAsync(scrollMethod, reverse: false, scrollMethod == ScrollMethod.MouseWheel ? wheelDelta : null, wheelInputMode, useCenterTarget, cts.Token);
                            if (!sentForward && !stopRequested)
                            {
                                stopReason = "InputBlocked";
                                status = stitcher.StitchedFrameCount <= 1
                                    ? ScrollingCaptureStatus.Failed
                                    : ScrollingCaptureStatus.PartiallySuccessful;
                                break;
                            }

                            if (Options.ScrollDelay > 0)
                            {
                                await DelayCancelableAsync(Options.ScrollDelay, cts.Token);
                            }
                        }

                        if (cancelRequested)
                        {
                            stopReason = canceledByEscape ? "CanceledByEscape" : "CanceledByUser";
                            status = ScrollingCaptureStatus.Canceled;
                            Reset();
                        }
                        else
                        {
                            if (stopRequested && stopReason == "Unknown")
                            {
                                stopReason = "StoppedByUser";
                            }

                            if (stitcher.StitchedFrameCount > 0)
                            {
                                Result = await Task.Run(() => stitcher.BuildResult());
                            }

                            // Disarm Escape before finalizing status/result so a late press cannot race with teardown.
                            escapeHook?.Disarm();

                            if (cancelRequested)
                            {
                                stopReason = canceledByEscape ? "CanceledByEscape" : "CanceledByUser";
                                status = ScrollingCaptureStatus.Canceled;
                                Reset();
                            }
                            else if (Result == null)
                            {
                                status = ScrollingCaptureStatus.Failed;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    stopReason = $"Exception({ex.GetType().Name})";
                    throw;
                }
                finally
                {
                    captureCts = null;
                    escapeHook?.Disarm();
                    StopEscapeHook(escapeHook, triggeredByEscape: canceledByEscape);
                    regionWindow?.Close();
                    RestoreCursor(movedCursor);

                    isCapturing = false;
                    totalTimer.Stop();

                    string sizeText = Result != null ? $"{Result.Width}x{Result.Height}" : "none";
                    DebugHelper.WriteLine(
                        $"ScrollingCapture: Finished. Status={status}, Frames={capturedFrames}, StitchedFrames={stitcher.StitchedFrameCount}, " +
                        $"Result={sizeText}, Elapsed={totalTimer.ElapsedMilliseconds}ms, Reason={stopReason}");
                }
            }

            return status;
        }

        private static async Task DelayCancelableAsync(int delayMs, CancellationToken token)
        {
            if (delayMs <= 0)
            {
                return;
            }

            try
            {
                await Task.Delay(delayMs, token);
            }
            catch (OperationCanceledException)
            {
            }
        }

        internal static int ComputeNextWheelDelta(int currentDelta)
        {
            if (currentDelta > WheelDeltaPerNotch)
            {
                int notches = currentDelta / WheelDeltaPerNotch;
                int nextNotches = Math.Max(1, notches / 2);
                return nextNotches * WheelDeltaPerNotch;
            }

            return Math.Max(MinWheelDelta, currentDelta / 2);
        }

        internal static POINT GetQuietGutterPoint(Rectangle rect)
        {
            int insetX = Math.Min(4, Math.Max(1, rect.Width / 4));
            int x = Math.Clamp(rect.Left + insetX, rect.Left, Math.Max(rect.Left, rect.Right - 1));
            int y = rect.Top + rect.Height / 2;
            return new POINT(x, y);
        }

        internal static POINT GetRegionCenterPoint(Rectangle rect)
        {
            return new POINT(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
        }

        // Full-window captures often have a scrollable left sidebar (e.g. T3, Discord, VS Code, docs TOC).
        // Target region center on full-window captures; use quiet left gutter on user-drawn sub-regions.
        internal static bool IsFullWindowCapture(Rectangle selectedRect, Rectangle windowRect)
        {
            if (windowRect.Width <= 0 || windowRect.Height <= 0 || selectedRect.Width <= 0 || selectedRect.Height <= 0)
            {
                return false;
            }

            if (Math.Abs(selectedRect.Left - windowRect.Left) > 24
                || Math.Abs(selectedRect.Right - windowRect.Right) > 24)
            {
                return false;
            }

            if (selectedRect.Height >= windowRect.Height - 96)
            {
                return true;
            }

            // Click-selected browser viewports with a bookmarks bar or >=125% DPI can have >96 px top chrome
            // while still aligning with the left, right, and bottom edges of the outer window.
            int chromeHeightMargin = Math.Max(96, windowRect.Height / 4);
            return Math.Abs(selectedRect.Bottom - windowRect.Bottom) <= 24
                && selectedRect.Height >= windowRect.Height - chromeHeightMargin;
        }

        internal static ScrollingWheelInputMode NormalizeWheelInputMode(ScrollingWheelInputMode mode)
        {
            return mode == ScrollingWheelInputMode.QuietGutterPark
                ? ScrollingWheelInputMode.QuietGutterPark
                : ScrollingWheelInputMode.BlinkWarp;
        }

        private static bool AreScrollModifiersHeld()
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            return (NativeMethods.GetAsyncKeyState(VkControl) & 0x8000) != 0
                || (NativeMethods.GetAsyncKeyState(VkShift) & 0x8000) != 0
                || (NativeMethods.GetAsyncKeyState(VkMenu) & 0x8000) != 0;
        }

        private static async Task WaitForModifiersReleasedAsync(CancellationToken token)
        {
            if (!AreScrollModifiersHeld())
            {
                return;
            }

            Stopwatch sw = Stopwatch.StartNew();
            while (AreScrollModifiersHeld() && sw.ElapsedMilliseconds < ModifierReleaseTimeoutMs && !token.IsCancellationRequested)
            {
                await DelayCancelableAsync(ModifierPollIntervalMs, token);
            }

            if (AreScrollModifiersHeld() && !token.IsCancellationRequested)
            {
                DebugHelper.WriteLine($"ScrollingCapture: Modifier key still held after {sw.ElapsedMilliseconds}ms; proceeding with scroll input.");
            }
        }

        private async Task<bool> SendScrollInputAsync(
            ScrollMethod method, bool reverse, int? wheelDeltaOverride, ScrollingWheelInputMode wheelInputMode, bool useCenterTarget, CancellationToken token)
        {
            if (stopRequested || token.IsCancellationRequested)
            {
                return false;
            }

            if (SendScrollOverride != null)
            {
                return await SendScrollOverride(method, reverse, wheelDeltaOverride, wheelInputMode, useCenterTarget, token);
            }

            bool ok = true;
            switch (method)
            {
                case ScrollMethod.MouseWheel:
                {
                    int delta = Math.Max(MinWheelDelta, wheelDeltaOverride ?? Math.Max(1, Options.ScrollAmount) * WheelDeltaPerNotch);
                    if (wheelInputMode == ScrollingWheelInputMode.BlinkWarp && OperatingSystem.IsWindows())
                    {
                        POINT target = useCenterTarget ? GetRegionCenterPoint(selectedRectangle) : GetQuietGutterPoint(selectedRectangle);
                        ok = await SendBlinkWarpWheelAsync(target, reverse ? delta : -delta, token);
                    }
                    else
                    {
                        ok = InputHelpers.SendMouseWheel(reverse ? delta : -delta);
                    }

                    if (!ok)
                    {
                        DebugHelper.WriteLine($"ScrollingCapture: SetCursorPos/SendInput failed for MouseWheel (mode={wheelInputMode}, reverse={reverse}, delta={delta}); target may be elevated (UIPI) or input blocked.");
                    }
                    break;
                }
                case ScrollMethod.DownArrow:
                {
                    int amount = Math.Max(1, Options.ScrollAmount);
                    for (int i = 0; i < amount; i++)
                    {
                        if (!InputHelpers.SendKeyPress(reverse ? VirtualKeyCode.UP : VirtualKeyCode.DOWN))
                        {
                            ok = false;
                        }
                    }
                    if (!ok)
                    {
                        DebugHelper.WriteLine($"ScrollingCapture: SendInput failed for DownArrow (reverse={reverse}, amount={amount}); target may be elevated (UIPI) or input blocked.");
                    }
                    break;
                }
                case ScrollMethod.PageDown:
                    ok = InputHelpers.SendKeyPress(reverse ? VirtualKeyCode.PRIOR : VirtualKeyCode.NEXT);
                    if (!ok)
                    {
                        DebugHelper.WriteLine($"ScrollingCapture: SendInput failed for PageDown (reverse={reverse}); target may be elevated (UIPI) or input blocked.");
                    }
                    break;
                case ScrollMethod.ScrollMessage:
                {
                    int amount = Math.Max(1, Options.ScrollAmount);
                    for (int i = 0; i < amount; i++)
                    {
                        NativeMethods.SendMessage(selectedWindow.Handle, (int)WindowsMessages.VSCROLL,
                            (int)(reverse ? ScrollBarCommands.SB_LINEUP : ScrollBarCommands.SB_LINEDOWN), 0);
                    }
                    break;
                }
            }

            return ok;
        }

        private static async Task<bool> SendBlinkWarpWheelAsync(POINT target, int signedDelta, CancellationToken token)
        {
            bool hadCursor = NativeMethods.GetCursorPos(out POINT saved);
            if (!NativeMethods.SetCursorPos(target.X, target.Y))
            {
                return false;
            }

            bool gotWarped = NativeMethods.GetCursorPos(out POINT warpedPos);
            try
            {
                bool ok = InputHelpers.SendMouseWheel(signedDelta);
                if (ok)
                {
                    // Brief pause so Windows' Raw Input Thread routes WM_MOUSEWHEEL to the target before restoring the cursor.
                    await DelayCancelableAsync(10, token);
                }
                return ok;
            }
            finally
            {
                // Restore the cursor only if the user hasn't actively moved it during the brief settle window.
                if (hadCursor && (!gotWarped || (NativeMethods.GetCursorPos(out POINT now)
                    && Math.Abs(now.X - warpedPos.X) <= 2 && Math.Abs(now.Y - warpedPos.Y) <= 2)))
                {
                    NativeMethods.SetCursorPos(saved.X, saved.Y);
                }
            }
        }

        // Parks the cursor at the chosen target point (quiet left gutter for sub-regions, or region center for full windows/fallback).
        // Reads back the actual OS-clamped position so RestoreCursor matches even when target is near a monitor edge,
        // and only preserves a prior origin if the user has not moved the cursor away since the previous park.
        private static (POINT From, POINT To)? EnsureCursorAtTarget(POINT target, string label, (POINT From, POINT To)? previousMove = null)
        {
            if (!NativeMethods.GetCursorPos(out POINT cursor))
            {
                return previousMove;
            }

            bool userStillAtPrevious = previousMove is { } prev
                && Math.Abs(cursor.X - prev.To.X) <= 2 && Math.Abs(cursor.Y - prev.To.Y) <= 2;

            if (Math.Abs(cursor.X - target.X) <= 2 && Math.Abs(cursor.Y - target.Y) <= 2)
            {
                return userStillAtPrevious ? previousMove : null;
            }

            if (!NativeMethods.SetCursorPos(target.X, target.Y))
            {
                return userStillAtPrevious ? previousMove : null;
            }

            POINT actual = NativeMethods.GetCursorPos(out POINT clamped) ? clamped : target;
            POINT origin = userStillAtPrevious ? previousMove.Value.From : cursor;
            DebugHelper.WriteLine($"ScrollingCapture: Parked cursor in {label} ({actual.X},{actual.Y}) for MouseWheel scrolling.");
            return (origin, actual);
        }

        // Puts the cursor back after the capture, unless the user has moved it since.
        private static void RestoreCursor((POINT From, POINT To)? moved)
        {
            if (moved is { } m && NativeMethods.GetCursorPos(out POINT now) && now.X == m.To.X && now.Y == m.To.Y)
            {
                NativeMethods.SetCursorPos(m.From.X, m.From.Y);
            }
        }

        private static string SafeProcessName(WindowInfo window)
        {
            try
            {
                string name = window?.ProcessName;
                return string.IsNullOrEmpty(name) ? "unknown" : name;
            }
            catch
            {
                return "unknown";
            }
        }

        public void StopCapture()
        {
            if (isCapturing)
            {
                stopRequested = true;
                try
                {
                    captureCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void CancelCapture(bool byEscape = false)
        {
            if (isCapturing)
            {
                if (byEscape)
                {
                    canceledByEscape = true;
                }

                cancelRequested = true;
                stopRequested = true;
                try
                {
                    captureCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        internal sealed class EscapeHookHandle
        {
            private Action _callback;

            public WindowsRegionEscapeHook Hook { get; internal set; }

            public EscapeHookHandle(Action callback)
            {
                _callback = callback;
            }

            public void Fire() => Volatile.Read(ref _callback)?.Invoke();

            public void Disarm()
            {
                Volatile.Write(ref _callback, null);
                Hook?.UpdateState(0, isArmed: false);
            }
        }

        internal static EscapeHookHandle StartEscapeHookInternal(Action onEscapePressed, Action<bool> testLifecycleCallback = null)
        {
            testLifecycleCallback?.Invoke(true);

            if (!OperatingSystem.IsWindows() || SimHarnessGuard.IsActive)
            {
                if (SimHarnessGuard.IsActive)
                {
                    SimHarnessGuard.RecordEscapeHookBlocked();
                }
                return null;
            }

            WindowsRegionEscapeHook previousLingering;
            lock (EscapeHookLock)
            {
                previousLingering = _lingeringEscapeHook;
                _lingeringEscapeHook = null;
            }
            if (previousLingering != null)
            {
                DisposeHookOffUi(previousLingering);
            }

            // Construct the handle before starting the hook thread so Disarm() cleanly clears _callback
            // with zero shared-variable race and never pins a canceled manager or window in memory.
            EscapeHookHandle handle = new(onEscapePressed);
            WindowsRegionEscapeHook hook = WindowsRegionEscapeHook.Start(
                handle.Fire,
                initialHwnd: 0,
                initialArmed: true);
            handle.Hook = hook;

            lock (EscapeHookLock)
            {
                ActiveEscapeHooks.Add(hook);
            }

            return handle;
        }

        internal static void StopEscapeHookInternal(EscapeHookHandle handle, bool triggeredByEscape, Action<bool> testLifecycleCallback = null)
        {
            testLifecycleCallback?.Invoke(false);

            if (handle == null)
            {
                return;
            }

            handle.Disarm();
            WindowsRegionEscapeHook hook = handle.Hook;
            if (hook == null)
            {
                return;
            }

            if (triggeredByEscape)
            {
                WindowsRegionEscapeHook oldLingering;
                lock (EscapeHookLock)
                {
                    ActiveEscapeHooks.Remove(hook);
                    oldLingering = _lingeringEscapeHook;
                    _lingeringEscapeHook = hook;
                }
                if (oldLingering != null)
                {
                    DisposeHookOffUi(oldLingering);
                }
                BeginLingerStopOffUi(hook);
            }
            else
            {
                lock (EscapeHookLock)
                {
                    ActiveEscapeHooks.Remove(hook);
                }
                DisposeHookOffUi(hook);
            }
        }

        internal static void ShutdownEscapeHooks()
        {
            WindowsRegionEscapeHook lingering;
            List<WindowsRegionEscapeHook> active;
            lock (EscapeHookLock)
            {
                lingering = _lingeringEscapeHook;
                _lingeringEscapeHook = null;
                active = ActiveEscapeHooks.Count > 0 ? new List<WindowsRegionEscapeHook>(ActiveEscapeHooks) : null;
                ActiveEscapeHooks.Clear();
            }

            if (active != null)
            {
                foreach (WindowsRegionEscapeHook hook in active)
                {
                    try { hook.Dispose(); } catch { }
                }
            }

            if (lingering != null)
            {
                try { lingering.Dispose(); } catch { }
            }
        }

        private static void BeginLingerStopOffUi(WindowsRegionEscapeHook hook)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static h =>
            {
                try { h.BeginLingerStop(triggeredByEscape: true); } catch { }
            }, hook, preferLocal: false);
        }

        private static void DisposeHookOffUi(WindowsRegionEscapeHook hook)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static h =>
            {
                try { h.Dispose(); } catch { }
            }, hook, preferLocal: false);
        }

        private EscapeHookHandle StartEscapeHook(Action onEscapePressed)
        {
            if (CaptureFrameOverride != null)
            {
                OnEscapeHookLifecycleForTesting?.Invoke(true);
                return null;
            }

            return StartEscapeHookInternal(onEscapePressed, OnEscapeHookLifecycleForTesting);
        }

        private void StopEscapeHook(EscapeHookHandle handle, bool triggeredByEscape)
        {
            if (CaptureFrameOverride != null)
            {
                OnEscapeHookLifecycleForTesting?.Invoke(false);
                return;
            }

            StopEscapeHookInternal(handle, triggeredByEscape, OnEscapeHookLifecycleForTesting);
        }

        public async Task<bool> SelectWindowAsync()
        {
            // Window detection must stay on to select a window to scroll, so only the active monitor setting is taken from the user's region capture options.
            RegionCaptureOptions selectionOptions = new RegionCaptureOptions()
            {
                ActiveMonitorMode = regionCaptureOptions != null && regionCaptureOptions.ActiveMonitorMode
            };

            var selection = SelectRegionOverride != null
                ? await SelectRegionOverride(selectionOptions)
                : await RegionCaptureTasks.GetRectangleRegionAsync(selectionOptions);
            if (selection == null)
            {
                DebugHelper.WriteLine("ScrollingCapture: Selection cancelled.");
                return false;
            }

            selectedRectangle = selection.Value.Rectangle;
            selectedWindow = selection.Value.WindowInfo;

            if (selectedWindow == null && OperatingSystem.IsWindows() && !selectedRectangle.IsEmpty)
            {
                selectedWindow = TryResolveWindowFromRectangle(selectedRectangle);
                if (selectedWindow != null)
                {
                    DebugHelper.WriteLine($"ScrollingCapture: Resolved target window via point fallback (Target={SafeProcessName(selectedWindow)}).");
                }
            }

            if (selectedWindow == null)
            {
                DebugHelper.WriteLine(
                    $"ScrollingCapture: Selection failed to resolve a target window for rect {selectedRectangle.X},{selectedRectangle.Y} {selectedRectangle.Width}x{selectedRectangle.Height}.");
                return false;
            }

            return true;
        }

        private static WindowInfo TryResolveWindowFromRectangle(Rectangle rect)
        {
            int cx = rect.Left + rect.Width / 2;
            int cy = rect.Top + rect.Height / 2;
            int qx = Math.Max(1, rect.Width / 4);
            int qy = Math.Max(1, rect.Height / 4);

            POINT[] probes =
            {
                new(cx, cy),
                new(rect.Left + qx, rect.Top + qy),
                new(rect.Right - qx, rect.Top + qy),
                new(rect.Left + qx, rect.Bottom - qy),
                new(rect.Right - qx, rect.Bottom - qy)
            };

            foreach (POINT pt in probes)
            {
                IntPtr hwnd = WindowFromPoint(pt);
                if (hwnd == IntPtr.Zero)
                {
                    continue;
                }

                IntPtr root = GetAncestor(hwnd, GA_ROOT);
                if (root != IntPtr.Zero)
                {
                    hwnd = root;
                }

                WindowInfo candidate = new(hwnd);
                if (candidate.ProcessId == Environment.ProcessId)
                {
                    continue;
                }

                string className = candidate.ClassName;
                if (string.Equals(className, "Progman", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(className, "WorkerW", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(className, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return candidate;
            }

            return null;
        }
    }
}
