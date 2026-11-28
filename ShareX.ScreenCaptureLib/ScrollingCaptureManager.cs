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

using ShareX.HelpersLib;
using System;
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
        public bool IsCapturing { get; private set; }

        private volatile bool stopRequested;
        private volatile CancellationTokenSource captureCts;
        private ScrollingCaptureStatus status;
        private WindowInfo selectedWindow;
        private Rectangle selectedRectangle;
        private readonly RegionCaptureOptions regionCaptureOptions;

        private const uint GA_ROOT = 2;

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
            if (!IsCapturing && selectedWindow != null && !selectedRectangle.IsEmpty)
            {
                IsCapturing = true;
                stopRequested = false;
                status = ScrollingCaptureStatus.Failed;
                Reset();

                Stopwatch totalTimer = Stopwatch.StartNew();
                string targetProcess = SafeProcessName(selectedWindow);
                string stopReason = "Unknown";
                int capturedFrames = 0;

                ScrollingCaptureRegionWindow regionWindow = null;
                (POINT From, POINT To)? movedCursor = null;
                using ScrollingCaptureStitcher stitcher = new();
                using CancellationTokenSource cts = new();
                captureCts = cts;

                try
                {
                    DebugHelper.WriteLine(
                        $"ScrollingCapture: Start. Target={targetProcess}, Rect={selectedRectangle.X},{selectedRectangle.Y} {selectedRectangle.Width}x{selectedRectangle.Height}, " +
                        $"Method={Options.ScrollMethod}, Amount={Options.ScrollAmount}, StartDelay={Options.StartDelay}ms, ScrollDelay={Options.ScrollDelay}ms, " +
                        $"AutoScrollTop={Options.AutoScrollTop}, AutoIgnoreBottomEdge={Options.AutoIgnoreBottomEdge}, ShowRegion={Options.ShowRegion}");

                    if (Options.ShowRegion)
                    {
                        regionWindow = new ScrollingCaptureRegionWindow(selectedRectangle);
                        regionWindow.Show();
                    }

                    bool activated = selectedWindow.IsHandleCreated && NativeMethods.SetForegroundWindow(selectedWindow.Handle);

                    await DelayCancelableAsync(Options.StartDelay, cts.Token);

                    if (stopRequested)
                    {
                        stopReason = "StoppedByUser";
                    }
                    else
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            IntPtr fgHandle = NativeMethods.GetForegroundWindow();
                            if (!activated || fgHandle != selectedWindow.Handle)
                            {
                                string fgProcess = SafeProcessName(fgHandle != IntPtr.Zero ? new WindowInfo(fgHandle) : null);
                                DebugHelper.WriteLine($"ScrollingCapture: Foreground check: SetForegroundWindow={activated}, Foreground={fgProcess}, Target={targetProcess}.");
                            }

                            if (Options.ScrollMethod == ScrollMethod.MouseWheel)
                            {
                                movedCursor = EnsureCursorInsideRegion(selectedRectangle);
                            }
                        }

                        if (Options.AutoScrollTop)
                        {
                            InputHelpers.SendKeyPress(VirtualKeyCode.HOME);
                            NativeMethods.SendMessage(selectedWindow.Handle, (int)WindowsMessages.VSCROLL, (int)ScrollBarCommands.SB_TOP, 0);

                            await DelayCancelableAsync(Options.ScrollDelay, cts.Token);
                        }

                        Screenshot screenshot = new Screenshot()
                        {
                            CaptureCursor = false
                        };

                        bool retriedFirstScroll = false;
                        bool loggedFirstRoi = false;
                        bool justBackedUpWheel = false;
                        ScrollMethod scrollMethod = Options.ScrollMethod;
                        int wheelAmount = Math.Max(1, Options.ScrollAmount);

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

                            // Move the cursor first so any hover effect settles during the wait instead of mid-capture.
                            bool cursorMovedNow = false;
                            if (movedCursor == null)
                            {
                                movedCursor = EnsureCursorInsideRegion(selectedRectangle);
                                cursorMovedNow = movedCursor != null;
                            }

                            if (scrollBack)
                            {
                                SendScrollInput(scrollMethod, reverse: true);
                                await DelayCancelableAsync(Math.Max(Options.ScrollDelay, 150), cts.Token);
                            }
                            else if (cursorMovedNow)
                            {
                                await DelayCancelableAsync(Math.Clamp(Options.ScrollDelay, 100, 200), cts.Token);
                            }

                            scrollMethod = ScrollMethod.MouseWheel;
                            wheelAmount = Math.Clamp(Options.ScrollAmount, 1, 3);
                            retriedFirstScroll = false;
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
                                    SendScrollInput(scrollMethod, reverse: false, wheelAmount);
                                    if (Options.ScrollDelay > 0)
                                    {
                                        await DelayCancelableAsync(Options.ScrollDelay, cts.Token);
                                    }
                                }

                                return;
                            }

                            // Check where the scroll-back actually landed against frame 1: exact return or undershoot keeps
                            // frame 1 intact (no lost content); overshoot resets and starts fresh from the current view.
                            using Bitmap afterBack = screenshot.CaptureRectangle(selectedRectangle);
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

                            SendScrollInput(scrollMethod, reverse: false, wheelAmount);
                            if (Options.ScrollDelay > 0)
                            {
                                await DelayCancelableAsync(Options.ScrollDelay, cts.Token);
                            }
                        }

                        while (!stopRequested)
                        {
                            using Bitmap frame = screenshot.CaptureRectangle(selectedRectangle);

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

                                    SendScrollInput(scrollMethod, reverse: false, wheelAmount);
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

                                stopReason = stitcher.StitchedFrameCount == 1 ? "NoMovementAfterFirstScroll" : "ReachedBottom";
                                DebugHelper.WriteLine($"ScrollingCapture: Stopped ({stopReason}) on frame {capturedFrames} ({stitch.FormatSummary()}).");
                                break;
                            }
                            else if (stitch.Outcome == StitchOutcome.Matched || stitch.Outcome == StitchOutcome.Guessed)
                            {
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

                                // If a large mouse-wheel step left too little usable overlap (e.g. Amount=6 under a tall
                                // translucent header), halve the step and back up by the difference so the overlap grows.
                                if (stitch.Outcome == StitchOutcome.Failed && OperatingSystem.IsWindows()
                                    && scrollMethod == ScrollMethod.MouseWheel && wheelAmount > 1 && !stopRequested)
                                {
                                    int nextAmount = Math.Max(1, wheelAmount / 2);
                                    int backNotches = wheelAmount - nextAmount;
                                    DebugHelper.WriteLine(
                                        $"ScrollingCapture: Stitch failed at MouseWheel amount={wheelAmount} on frame {capturedFrames} in {stitchTimer.ElapsedMilliseconds}ms " +
                                        $"({stitch.FormatSummary()}); scrolling back {backNotches} and retrying with amount={nextAmount}.");
                                    wheelAmount = nextAmount;
                                    justBackedUpWheel = true;
                                    SendScrollInput(ScrollMethod.MouseWheel, reverse: true, backNotches);
                                    await DelayCancelableAsync(Math.Max(Options.ScrollDelay, 150), cts.Token);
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
                            SendScrollInput(scrollMethod, reverse: false, scrollMethod == ScrollMethod.MouseWheel ? wheelAmount : null);

                            if (Options.ScrollDelay > 0)
                            {
                                await DelayCancelableAsync(Options.ScrollDelay, cts.Token);
                            }
                        }

                        if (stopRequested && stopReason == "Unknown")
                        {
                            stopReason = "StoppedByUser";
                        }

                        if (stitcher.StitchedFrameCount > 0)
                        {
                            Result = await Task.Run(() => stitcher.BuildResult());
                        }

                        if (Result == null)
                        {
                            status = ScrollingCaptureStatus.Failed;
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
                    regionWindow?.Close();
                    RestoreCursor(movedCursor);

                    IsCapturing = false;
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

        private void SendScrollInput(ScrollMethod method, bool reverse = false, int? amountOverride = null)
        {
            int amount = Math.Max(1, amountOverride ?? Options.ScrollAmount);
            switch (method)
            {
                case ScrollMethod.MouseWheel:
                    InputHelpers.SendMouseWheel((reverse ? 120 : -120) * amount);
                    break;
                case ScrollMethod.DownArrow:
                    for (int i = 0; i < amount; i++)
                    {
                        InputHelpers.SendKeyPress(reverse ? VirtualKeyCode.UP : VirtualKeyCode.DOWN);
                    }
                    break;
                case ScrollMethod.PageDown:
                    InputHelpers.SendKeyPress(reverse ? VirtualKeyCode.PRIOR : VirtualKeyCode.NEXT);
                    break;
                case ScrollMethod.ScrollMessage:
                    for (int i = 0; i < amount; i++)
                    {
                        NativeMethods.SendMessage(selectedWindow.Handle, (int)WindowsMessages.VSCROLL,
                            (int)(reverse ? ScrollBarCommands.SB_LINEUP : ScrollBarCommands.SB_LINEDOWN), 0);
                    }
                    break;
            }
        }

        // Moves the cursor to the region's centre when it is not inside, so wheel input scrolls the captured window.
        // Returns where it was and where it went, or null when it was already inside.
        private static (POINT From, POINT To)? EnsureCursorInsideRegion(Rectangle rect)
        {
            if (!NativeMethods.GetCursorPos(out POINT cursor))
            {
                return null;
            }

            int insetX = Math.Min(8, Math.Max(1, rect.Width / 4));
            int insetY = Math.Min(8, Math.Max(1, rect.Height / 4));
            bool insideInterior = cursor.X >= rect.Left + insetX
                && cursor.X < rect.Right - insetX
                && cursor.Y >= rect.Top + insetY
                && cursor.Y < rect.Bottom - insetY;

            if (insideInterior)
            {
                return null;
            }

            int centerX = rect.Left + rect.Width / 2;
            int centerY = rect.Top + rect.Height / 2;
            NativeMethods.SetCursorPos(centerX, centerY);
            DebugHelper.WriteLine($"ScrollingCapture: Repositioned cursor into capture region center ({centerX},{centerY}) for MouseWheel scrolling.");
            return (cursor, new POINT(centerX, centerY));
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
            if (IsCapturing)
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

        public async Task<bool> SelectWindowAsync()
        {
            // Window detection must stay on to select a window to scroll, so only the active monitor setting is taken from the user's region capture options.
            RegionCaptureOptions selectionOptions = new RegionCaptureOptions()
            {
                ActiveMonitorMode = regionCaptureOptions != null && regionCaptureOptions.ActiveMonitorMode
            };

            var selection = await RegionCaptureTasks.GetRectangleRegionAsync(selectionOptions);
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
