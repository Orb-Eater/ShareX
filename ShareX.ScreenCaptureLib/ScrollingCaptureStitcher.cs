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

using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX.ScreenCaptureLib
{
    internal enum StitchOutcome
    {
        FirstFrame,
        Matched,
        Guessed,
        NoMovement,
        DimensionChanged,
        MaxSizeReached,
        Failed
    }

    internal readonly struct StitchResult
    {
        public StitchOutcome Outcome { get; }
        public int ShiftY { get; }
        public int OverlapHeight { get; }
        public double OverallMatch { get; }
        public double TexturedMatch { get; }
        public double GoodRowRatio { get; }
        public double Dy0OverallMatch { get; }
        public double Dy0TexturedMatch { get; }
        public int ActiveLeft { get; }
        public int ActiveRight { get; }
        public int PaneLeft { get; }
        public int PaneRight { get; }
        public int ViewportTop { get; }
        public int ViewportBottom { get; }
        public string Reason { get; }

        public StitchResult(
            StitchOutcome outcome,
            int shiftY,
            int overlapHeight,
            double overallMatch,
            double texturedMatch,
            double goodRowRatio,
            double dy0OverallMatch,
            double dy0TexturedMatch,
            int activeLeft,
            int activeRight,
            int paneLeft,
            int paneRight,
            int viewportTop,
            int viewportBottom,
            string reason)
        {
            Outcome = outcome;
            ShiftY = shiftY;
            OverlapHeight = overlapHeight;
            OverallMatch = overallMatch;
            TexturedMatch = texturedMatch;
            GoodRowRatio = goodRowRatio;
            Dy0OverallMatch = dy0OverallMatch;
            Dy0TexturedMatch = dy0TexturedMatch;
            ActiveLeft = activeLeft;
            ActiveRight = activeRight;
            PaneLeft = paneLeft;
            PaneRight = paneRight;
            ViewportTop = viewportTop;
            ViewportBottom = viewportBottom;
            Reason = reason;
        }

        public string FormatSummary()
        {
            return FormattableString.Invariant(
                $"outcome={Outcome}, dy={ShiftY}, overlap={OverlapHeight}, match={OverallMatch:0.000}, tex={TexturedMatch:0.000}, goodRows={GoodRowRatio:0.000}, dy0={Dy0OverallMatch:0.000}/{Dy0TexturedMatch:0.000}, activeX=[{ActiveLeft}..{ActiveRight}], paneX=[{PaneLeft}..{PaneRight}], vpY=[{ViewportTop}..{ViewportBottom}], reason={Reason}");
        }
    }

    internal sealed class ScrollingCaptureStitcher : IDisposable
    {
        private const int ChangeDiffTol = 6;
        private const int MatchDiffTol = 8;
        private const int StaticEdgeTol = 8;
        private const int CoarseBuckets = 16;
        private const int CoarseStride = CoarseBuckets * 3;
        private const int MinSidebarWidth = 32;
        private const int MaxTotalHeight = 65535;
        private const long MaxTotalBytes = 512L * 1024 * 1024;
        private const int DriftSegmentSamples = 32;
        private const int MaxBackgroundDrift = 40;
        private const int FadeMatchDiffTol = 12;
        private const int MinFadeVerifyOverlap = 96;
        private const int MaxFadeEdgeHeight = 64;
        private const int MaxTallFadeEdgeHeight = 128;
        private const int MinTallFadeVerifyOverlap = 320;
        private const int MaxFadeVerifyCandidates = 8;
        private const int MinCleanCoreOverlap = 160;
        private const int MinCleanCoreHeight = 160;

        private readonly List<Bitmap> segments = new();
        private Bitmap pendingFrame;
        private int pendingStartY;
        private int frameWidth;
        private int frameHeight;
        private int committedHeight;
        private int lastGoodDy;
        private bool hasEstablishedViewport;
        private int estActiveLeft;
        private int estActiveRight;
        private int estPaneLeft;
        private int estPaneRight;
        private int estVpTop;
        private int estVpBottom;
        private bool hasLeftStaticSidebar;
        private bool hasRightStaticSidebar;
        private int unionPaneLeft;
        private int unionPaneRight;
        private int finalFooterTop;

        public int StitchedFrameCount { get; private set; }
        public int CurrentHeight => pendingFrame == null ? 0 : committedHeight + (frameHeight - pendingStartY);

        // Drops every frame and learned viewport so the next AddFrame starts a new capture.
        public void Reset()
        {
            Dispose();
            frameWidth = 0;
            frameHeight = 0;
            committedHeight = 0;
            pendingStartY = 0;
            lastGoodDy = 0;
            hasEstablishedViewport = false;
            estActiveLeft = 0;
            estActiveRight = 0;
            estPaneLeft = 0;
            estPaneRight = 0;
            estVpTop = 0;
            estVpBottom = 0;
            hasLeftStaticSidebar = false;
            hasRightStaticSidebar = false;
            unionPaneLeft = 0;
            unionPaneRight = 0;
            finalFooterTop = 0;
            StitchedFrameCount = 0;
        }

        public void Dispose()
        {
            foreach (Bitmap segment in segments)
            {
                segment.Dispose();
            }

            segments.Clear();

            if (pendingFrame != null)
            {
                pendingFrame.Dispose();
                pendingFrame = null;
            }
        }

        public StitchResult AddFrame(Bitmap currentFrame, bool autoIgnoreBottomEdge)
        {
            if (currentFrame == null || currentFrame.Width < 8 || currentFrame.Height < 8)
            {
                return new StitchResult(StitchOutcome.Failed, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, "InvalidFrame");
            }

            if (pendingFrame == null)
            {
                pendingFrame = CopyBgraBitmap(currentFrame);
                frameWidth = pendingFrame.Width;
                frameHeight = pendingFrame.Height;
                pendingStartY = 0;
                committedHeight = 0;
                unionPaneLeft = 0;
                unionPaneRight = frameWidth;
                finalFooterTop = frameHeight;
                StitchedFrameCount = 1;

                return new StitchResult(StitchOutcome.FirstFrame, 0, frameHeight, 1, 1, 1, 1, 1, 0, frameWidth, 0, frameWidth, 0, frameHeight, "FirstFrame");
            }

            if (currentFrame.Width != frameWidth || currentFrame.Height != frameHeight)
            {
                return new StitchResult(StitchOutcome.DimensionChanged, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                    $"DimensionChanged({frameWidth}x{frameHeight}->{currentFrame.Width}x{currentFrame.Height})");
            }

            DetectedRoi roi;
            ShiftMatch match;
            bool usedFallbackRoi = false;
            int cutY;
            int stripHeight;
            Bitmap strip = null;
            Bitmap nextPending = null;

            using (PinnedBgra prev = PinnedBgra.Lock(pendingFrame))
            using (PinnedBgra curr = PinnedBgra.Lock(currentFrame))
            {
                if (AreFramesIdentical(prev, curr))
                {
                    return new StitchResult(StitchOutcome.NoMovement, 0, frameHeight, 1, 1, 1, 1, 1,
                        estPaneLeft, estPaneRight, estPaneLeft, estPaneRight, estVpTop, estVpBottom, "IdenticalFrames");
                }

                // If a scrolling viewport is already established, check first whether that viewport stopped moving
                // (so unrelated live UI like a status bar or sidebar spinner outside the viewport does not cause a false failure at bottom).
                // Also verify no coherent changed band exists inside the full pane so sparse content with static vertical borders isn't missed.
                if (hasEstablishedViewport)
                {
                    CandidateMetrics estDy0 = EvaluateShift(prev, curr, estActiveLeft, estActiveRight, estVpTop, estVpBottom, 0);
                    if (estDy0.OverallMatch >= 0.992 && estDy0.TexturedMatch >= 0.985
                        && !HasCoherentChangedBand(prev, curr, estPaneLeft, estPaneRight, estVpTop, estVpBottom))
                    {
                        return new StitchResult(StitchOutcome.NoMovement, 0, estVpBottom - estVpTop,
                            estDy0.OverallMatch, estDy0.TexturedMatch, estDy0.GoodRowRatio,
                            estDy0.OverallMatch, estDy0.TexturedMatch,
                            estActiveLeft, estActiveRight, estPaneLeft, estPaneRight, estVpTop, estVpBottom,
                            "EstablishedViewportUnchanged");
                    }
                }

                roi = DetectActiveScrollRegion(prev, curr, autoIgnoreBottomEdge);

                // Check if almost nothing changed anywhere (e.g. blinking caret / clock tick while already at bottom on first scroll).
                if (roi.TooSmallToScroll)
                {
                    if (hasEstablishedViewport)
                    {
                        roi = new DetectedRoi(estActiveLeft, estActiveRight, estPaneLeft, estPaneRight, estVpTop, estVpBottom,
                            hasLeftStaticSidebar, hasRightStaticSidebar, tooSmallToScroll: false);
                        usedFallbackRoi = true;
                    }
                    else
                    {
                        CandidateMetrics fullDy0 = EvaluateShift(prev, curr, 0, frameWidth, 0, frameHeight, 0);
                        if (fullDy0.OverallMatch >= 0.990 && fullDy0.TexturedMatch >= 0.980)
                        {
                            return new StitchResult(StitchOutcome.NoMovement, 0, frameHeight,
                                fullDy0.OverallMatch, fullDy0.TexturedMatch, fullDy0.GoodRowRatio,
                                fullDy0.OverallMatch, fullDy0.TexturedMatch,
                                roi.ActiveLeft, roi.ActiveRight, roi.PaneLeft, roi.PaneRight, roi.ViewportTop, roi.ViewportBottom,
                                "MinimalChangeOnly");
                        }

                        // Fall back to full-frame matching if the ROI detector couldn't isolate a band even though pixels changed.
                        roi = new DetectedRoi(0, frameWidth, 0, frameWidth, 0, frameHeight, false, false, tooSmallToScroll: false);
                        usedFallbackRoi = true;
                    }
                }

                match = FindVerticalShift(prev, curr, roi, lastGoodDy);

                // If a sparse frame (e.g. entering/exiting a tall blank gap) caused fresh ROI detection to drift into static chrome
                // (like a live bottom status bar) and fail, retry matching inside the already-established scrolling viewport.
                if (match.Outcome == StitchOutcome.Failed && hasEstablishedViewport && !usedFallbackRoi)
                {
                    DetectedRoi estRoi = new(estActiveLeft, estActiveRight, estPaneLeft, estPaneRight, estVpTop, estVpBottom,
                        hasLeftStaticSidebar, hasRightStaticSidebar, tooSmallToScroll: false);
                    ShiftMatch estMatch = FindVerticalShift(prev, curr, estRoi, lastGoodDy);
                    if (estMatch.Outcome == StitchOutcome.Matched || estMatch.Outcome == StitchOutcome.Guessed || estMatch.Outcome == StitchOutcome.NoMovement)
                    {
                        roi = estRoi;
                        match = estMatch;
                        usedFallbackRoi = true;
                    }
                }

                if (match.Outcome == StitchOutcome.NoMovement)
                {
                    return new StitchResult(StitchOutcome.NoMovement, 0, roi.ViewportHeight,
                        match.Dy0.OverallMatch, match.Dy0.TexturedMatch, match.Dy0.GoodRowRatio,
                        match.Dy0.OverallMatch, match.Dy0.TexturedMatch,
                        roi.ActiveLeft, roi.ActiveRight, roi.PaneLeft, roi.PaneRight, roi.ViewportTop, roi.ViewportBottom,
                        match.Reason);
                }

                if (match.Outcome != StitchOutcome.Matched && match.Outcome != StitchOutcome.Guessed)
                {
                    return new StitchResult(StitchOutcome.Failed, match.Best.Dy, match.Best.OverlapHeight,
                        match.Best.OverallMatch, match.Best.TexturedMatch, match.Best.GoodRowRatio,
                        match.Dy0.OverallMatch, match.Dy0.TexturedMatch,
                        roi.ActiveLeft, roi.ActiveRight, roi.PaneLeft, roi.PaneRight, roi.ViewportTop, roi.ViewportBottom,
                        match.Reason);
                }

                int dy = match.Best.Dy;
                long projectedHeight = (long)CurrentHeight + dy;
                long projectedBytes = projectedHeight * frameWidth * 4L;
                if (projectedHeight > MaxTotalHeight || projectedBytes > MaxTotalBytes)
                {
                    return new StitchResult(StitchOutcome.MaxSizeReached, dy, match.Best.OverlapHeight,
                        match.Best.OverallMatch, match.Best.TexturedMatch, match.Best.GoodRowRatio,
                        match.Dy0.OverallMatch, match.Dy0.TexturedMatch,
                        roi.ActiveLeft, roi.ActiveRight, roi.PaneLeft, roi.PaneRight, roi.ViewportTop, roi.ViewportBottom,
                        $"MaxSizeReached({frameWidth}x{projectedHeight})");
                }

                int overlapTopY = roi.ViewportTop + dy;
                int overlapHeight = Math.Max(0, roi.ViewportBottom - overlapTopY);
                int minCutY = Math.Max(pendingStartY, overlapTopY);
                int maxCutY = Math.Max(minCutY, Math.Min(frameHeight, roi.ViewportBottom));
                if (match.Reason == "MatchedFadeEdge")
                {
                    int fadeMargin = Math.Min(match.CoreStartOffset > 0 ? match.CoreStartOffset : MaxFadeEdgeHeight, match.Best.OverlapHeight / 4);
                    int coreMinCutY = Math.Max(minCutY, overlapTopY + fadeMargin);
                    int coreMaxCutY = Math.Min(maxCutY, roi.ViewportBottom - fadeMargin);
                    if (coreMinCutY < coreMaxCutY)
                    {
                        minCutY = coreMinCutY;
                        maxCutY = coreMaxCutY;
                    }
                }
                else if (match.Reason == "MatchedCleanCore" && match.CoreEndOffset > match.CoreStartOffset)
                {
                    int inset = Math.Min(4, (match.CoreEndOffset - match.CoreStartOffset) / 8);
                    int coreMinCutY = Math.Max(minCutY, overlapTopY + match.CoreStartOffset + inset);
                    int coreMaxCutY = Math.Min(maxCutY, overlapTopY + match.CoreEndOffset - inset);
                    if (coreMinCutY < coreMaxCutY)
                    {
                        minCutY = coreMinCutY;
                        maxCutY = coreMaxCutY;
                    }
                }
                cutY = ChooseSeamRow(prev, curr, roi.ActiveLeft, roi.ActiveRight, dy, minCutY, maxCutY, overlapTopY, overlapHeight);
                stripHeight = cutY - pendingStartY;

                // Allocate both new bitmaps before mutating any stitcher state so an OOM cannot leave inconsistent state.
                try
                {
                    if (stripHeight > 0)
                    {
                        strip = ExtractStrip(prev, pendingStartY, stripHeight);
                    }

                    nextPending = CopyBgraBitmap(currentFrame);
                }
                catch
                {
                    strip?.Dispose();
                    nextPending?.Dispose();
                    throw;
                }
            }

            // prev and curr are now unlocked and disposed; safely commit state and replace pendingFrame.
            int shiftY = match.Best.Dy;
            if (match.Outcome == StitchOutcome.Matched && match.Best.TexturedPixels > 0 && match.Best.OverallMatch >= 0.94)
            {
                lastGoodDy = shiftY;
            }

            if (!usedFallbackRoi && match.Outcome == StitchOutcome.Matched)
            {
                UpdateViewportState(roi);
            }

            if (strip != null)
            {
                segments.Add(strip);
                committedHeight += stripHeight;
            }

            pendingFrame.Dispose();
            pendingFrame = nextPending;
            pendingStartY = cutY - shiftY;
            StitchedFrameCount++;

            return new StitchResult(match.Outcome, shiftY, match.Best.OverlapHeight,
                match.Best.OverallMatch, match.Best.TexturedMatch, match.Best.GoodRowRatio,
                match.Dy0.OverallMatch, match.Dy0.TexturedMatch,
                roi.ActiveLeft, roi.ActiveRight, roi.PaneLeft, roi.PaneRight, roi.ViewportTop, roi.ViewportBottom,
                match.Reason);
        }

        public Bitmap BuildResult()
        {
            if (pendingFrame == null)
            {
                return null;
            }

            if (segments.Count == 0)
            {
                return CopyBgraBitmap(pendingFrame);
            }

            int tailHeight = frameHeight - pendingStartY;
            int totalHeight = committedHeight + tailHeight;
            if (totalHeight <= 0 || totalHeight > MaxTotalHeight || (long)totalHeight * frameWidth * 4L > MaxTotalBytes)
            {
                return CopyBgraBitmap(pendingFrame);
            }

            Bitmap result = CreateBgraBitmap(frameWidth, totalHeight);
            try
            {
                using PinnedBgra dst = PinnedBgra.Lock(result);

                bool maskLeft = hasLeftStaticSidebar && unionPaneLeft >= MinSidebarWidth;
                bool maskRight = hasRightStaticSidebar && (frameWidth - unionPaneRight) >= MinSidebarWidth;

                SidebarFill leftFill = default;
                SidebarFill rightFill = default;

                if (maskLeft || maskRight)
                {
                    using PinnedBgra firstSeg = PinnedBgra.Lock(segments[0]);
                    int sampleTop = Math.Clamp(estVpTop, 0, Math.Max(0, firstSeg.Height - 1));
                    int sampleBottom = Math.Clamp(Math.Min(estVpBottom, firstSeg.Height), sampleTop + 1, firstSeg.Height);

                    if (maskLeft)
                    {
                        leftFill = ComputeSidebarFill(firstSeg, 0, unionPaneLeft, sampleTop, sampleBottom, isLeft: true);
                    }

                    if (maskRight)
                    {
                        rightFill = ComputeSidebarFill(firstSeg, unionPaneRight, frameWidth, sampleTop, sampleBottom, isLeft: false);
                    }
                }

                int destY = 0;

                for (int i = 0; i < segments.Count; i++)
                {
                    using PinnedBgra seg = PinnedBgra.Lock(segments[i]);
                    if (i == 0 || (!maskLeft && !maskRight))
                    {
                        CopyRows(seg, 0, dst, destY, seg.Height, 0, frameWidth);
                    }
                    else
                    {
                        CopyRowsWithSidebarFill(seg, 0, dst, destY, seg.Height,
                            maskLeft ? unionPaneLeft : 0,
                            maskRight ? unionPaneRight : frameWidth,
                            maskLeft, leftFill,
                            maskRight, rightFill);
                    }

                    destY += seg.Height;
                }

                using PinnedBgra tail = PinnedBgra.Lock(pendingFrame);
                if (!maskLeft && !maskRight)
                {
                    CopyRows(tail, pendingStartY, dst, destY, tailHeight, 0, frameWidth);
                }
                else
                {
                    int footerStartInTail = Math.Clamp(finalFooterTop, pendingStartY, frameHeight);
                    int bodyRowsInTail = footerStartInTail - pendingStartY;
                    int footerRowsInTail = frameHeight - footerStartInTail;

                    if (bodyRowsInTail > 0)
                    {
                        CopyRowsWithSidebarFill(tail, pendingStartY, dst, destY, bodyRowsInTail,
                            maskLeft ? unionPaneLeft : 0,
                            maskRight ? unionPaneRight : frameWidth,
                            maskLeft, leftFill,
                            maskRight, rightFill);
                        destY += bodyRowsInTail;
                    }

                    if (footerRowsInTail > 0)
                    {
                        CopyRows(tail, footerStartInTail, dst, destY, footerRowsInTail, 0, frameWidth);
                    }
                }

                result.NotifyPixelsChanged();
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        private void UpdateViewportState(DetectedRoi roi)
        {
            if (!hasEstablishedViewport)
            {
                hasEstablishedViewport = true;
                estActiveLeft = roi.ActiveLeft;
                estActiveRight = roi.ActiveRight;
                estPaneLeft = roi.PaneLeft;
                estPaneRight = roi.PaneRight;
                estVpTop = roi.ViewportTop;
                estVpBottom = roi.ViewportBottom;
                unionPaneLeft = roi.PaneLeft;
                unionPaneRight = roi.PaneRight;
                hasLeftStaticSidebar = roi.HasLeftStaticSidebar;
                hasRightStaticSidebar = roi.HasRightStaticSidebar;
                finalFooterTop = roi.ViewportBottom;
            }
            else
            {
                estActiveLeft = Math.Min(estActiveLeft, roi.ActiveLeft);
                estActiveRight = Math.Max(estActiveRight, roi.ActiveRight);

                // Only disable an already-detected static sidebar if active changing pixels actually cross into it,
                // not merely because the sidebar happened to be blank in one frame's active band.
                if (hasLeftStaticSidebar)
                {
                    if (roi.ActiveLeft < unionPaneLeft - 8)
                    {
                        hasLeftStaticSidebar = false;
                        unionPaneLeft = 0;
                    }
                    else if (roi.HasLeftStaticSidebar)
                    {
                        unionPaneLeft = Math.Min(unionPaneLeft, roi.PaneLeft);
                    }
                }

                if (hasRightStaticSidebar)
                {
                    if (roi.ActiveRight > unionPaneRight + 8)
                    {
                        hasRightStaticSidebar = false;
                        unionPaneRight = frameWidth;
                    }
                    else if (roi.HasRightStaticSidebar)
                    {
                        unionPaneRight = Math.Max(unionPaneRight, roi.PaneRight);
                    }
                }

                estPaneLeft = unionPaneLeft;
                estPaneRight = unionPaneRight;
                estActiveLeft = Math.Clamp(estActiveLeft, estPaneLeft, estPaneRight - 1);
                estActiveRight = Math.Clamp(estActiveRight, estActiveLeft + 1, estPaneRight);
                estVpTop = Math.Min(estVpTop, roi.ViewportTop);
                estVpBottom = Math.Max(estVpBottom, roi.ViewportBottom);
                finalFooterTop = Math.Max(finalFooterTop, roi.ViewportBottom);
            }
        }

        private static unsafe bool AreFramesIdentical(PinnedBgra a, PinnedBgra b)
        {
            int rowBytes = a.Width * 4;
            for (int y = 0; y < a.Height; y++)
            {
                ReadOnlySpan<byte> rowA = new(a.RowPtr(y), rowBytes);
                ReadOnlySpan<byte> rowB = new(b.RowPtr(y), rowBytes);
                if (!rowA.SequenceEqual(rowB))
                {
                    return false;
                }
            }

            return true;
        }

        private static unsafe bool HasCoherentChangedBand(PinnedBgra prev, PinnedBgra curr, int xLeft, int xRight, int yTop, int yBottom)
        {
            int w = xRight - xLeft;
            int h = yBottom - yTop;
            if (w <= 0 || h < 12)
            {
                return false;
            }

            int xStep = Math.Max(1, w / 160);
            int yStep = Math.Max(1, h / 200);
            int sampledCols = (w + xStep - 1) / xStep;
            int rowThreshold = Math.Max(3, sampledCols / 50);
            int changedRows = 0;
            int neededRows = Math.Max(4, 12 / yStep);

            for (int y = yTop; y < yBottom; y += yStep)
            {
                byte* pRow = prev.RowPtr(y);
                byte* cRow = curr.RowPtr(y);
                int changed = 0;
                for (int x = xLeft; x < xRight; x += xStep)
                {
                    int off = x * 4;
                    if (MaxRgbDiff(pRow + off, cRow + off) > ChangeDiffTol)
                    {
                        changed++;
                        if (changed >= rowThreshold)
                        {
                            changedRows++;
                            if (changedRows >= neededRows)
                            {
                                return true;
                            }
                            break;
                        }
                    }
                }
            }

            return false;
        }

        private static unsafe DetectedRoi DetectActiveScrollRegion(PinnedBgra prev, PinnedBgra curr, bool autoIgnoreBottomEdge)
        {
            int w = prev.Width;
            int h = prev.Height;

            // Pass 1: Fast global scan to locate approximate vertical scrolling band (excluding top URL bar / bottom composer).
            int xStep1 = Math.Max(1, w / 256);
            int yStep1 = Math.Max(1, h / 320);
            int[] globalRowChanged = new int[h];
            int totalGlobalChanged = 0;
            int globalSampleCols = (w + xStep1 - 1) / xStep1;

            for (int y = 0; y < h; y += yStep1)
            {
                byte* pRow = prev.RowPtr(y);
                byte* cRow = curr.RowPtr(y);
                int changed = 0;
                for (int x = 0; x < w; x += xStep1)
                {
                    int off = x * 4;
                    if (MaxRgbDiff(pRow + off, cRow + off) > ChangeDiffTol)
                    {
                        changed++;
                    }
                }

                globalRowChanged[y] = changed;
                totalGlobalChanged += changed;
            }

            // If the subsampled scan found very little change, do an exact full-resolution scan before concluding minimal change.
            if (totalGlobalChanged < 12 && (xStep1 > 1 || yStep1 > 1))
            {
                Array.Clear(globalRowChanged, 0, h);
                totalGlobalChanged = 0;
                globalSampleCols = w;
                yStep1 = 1;
                for (int y = 0; y < h; y++)
                {
                    byte* pRow = prev.RowPtr(y);
                    byte* cRow = curr.RowPtr(y);
                    int changed = 0;
                    for (int x = 0; x < w; x++)
                    {
                        int off = x * 4;
                        if (MaxRgbDiff(pRow + off, cRow + off) > ChangeDiffTol)
                        {
                            changed++;
                        }
                    }

                    globalRowChanged[y] = changed;
                    totalGlobalChanged += changed;
                }
            }

            int globalRowThreshold = Math.Max(2, globalSampleCols / 80);
            (int approxTop, int approxBottom) = FindDominantApproxVerticalBand(globalRowChanged, h, yStep1, globalRowThreshold);
            if (approxBottom - approxTop < 16)
            {
                return new DetectedRoi(0, w, 0, w, 0, h, false, false, tooSmallToScroll: true);
            }

            // Pass 2: Horizontal scan strictly inside [approxTop, approxBottom) so top headers & bottom composers don't taint sidebars.
            int approxH = approxBottom - approxTop;
            int yStep2 = Math.Max(1, approxH / 240);
            int sampledRows2 = (approxH + yStep2 - 1) / yStep2;
            int[] colChanged = new int[w];
            int[] colStaticVertEdges = new int[w];

            for (int y = approxTop; y < approxBottom; y += yStep2)
            {
                byte* pRow = prev.RowPtr(y);
                byte* cRow = curr.RowPtr(y);
                byte* pPrevRow = y > approxTop ? prev.RowPtr(y - yStep2) : pRow;

                for (int x = 0; x < w; x++)
                {
                    int off = x * 4;
                    if (MaxRgbDiff(pRow + off, cRow + off) > ChangeDiffTol)
                    {
                        colChanged[x]++;
                    }
                    else if (y > approxTop && MaxRgbDiff(pRow + off, pPrevRow + off) > StaticEdgeTol)
                    {
                        colStaticVertEdges[x]++;
                    }
                }
            }

            int colActiveThreshold = Math.Max(2, sampledRows2 / 60);
            int colStaticThreshold = Math.Max(3, sampledRows2 / 30);

            bool[] colActive = new bool[w];
            bool[] colStaticBarrier = new bool[w];
            for (int x = 0; x < w; x++)
            {
                colActive[x] = colChanged[x] >= colActiveThreshold;
                colStaticBarrier[x] = !colActive[x] && colStaticVertEdges[x] >= colStaticThreshold;
            }

            (int activeLeft, int activeRight) = FindDominantHorizontalRun(colActive, colStaticBarrier, colChanged);
            if (activeRight - activeLeft < 16)
            {
                return new DetectedRoi(0, w, 0, w, approxTop, approxBottom, false, false, tooSmallToScroll: true);
            }

            // Expand active span across blank (non-textured) margins up to any static sidebar boundary.
            int paneLeft = ExpandLeftAcrossBlank(prev, activeLeft, approxTop, approxBottom, yStep2, colStaticBarrier);
            int paneRight = ExpandRightAcrossBlank(prev, activeRight, approxTop, approxBottom, yStep2, colStaticBarrier);

            bool leftSidebar = paneLeft >= MinSidebarWidth && HasSubstantialStaticTexture(colStaticBarrier, 0, paneLeft);
            bool rightSidebar = (w - paneRight) >= MinSidebarWidth && HasSubstantialStaticTexture(colStaticBarrier, paneRight, w);

            if (!leftSidebar)
            {
                paneLeft = 0;
            }

            if (!rightSidebar)
            {
                paneRight = w;
            }

            // Pass 3: Exact vertical scan restricted to x in [activeLeft, activeRight).
            int activeW = activeRight - activeLeft;
            int xStep3 = Math.Max(1, activeW / 256);
            int sampledCols3 = (activeW + xStep3 - 1) / xStep3;
            int rowChangeThreshold = Math.Max(3, sampledCols3 / 48);
            int rowEdgeThreshold = 2;

            int[] rowChanged = new int[h];
            bool[] rowIsChanged = new bool[h];
            bool[] rowIsStaticTextured = new bool[h];
            bool[] rowHasStaticVertEdge = new bool[h];

            for (int y = 0; y < h; y++)
            {
                byte* pRow = prev.RowPtr(y);
                byte* cRow = curr.RowPtr(y);
                byte* pAbove = y > 0 ? prev.RowPtr(y - 1) : pRow;
                int changed = 0;
                int horizEdges = 0;
                int vertEdges = 0;
                int prevXOff = activeLeft * 4;

                for (int x = activeLeft; x < activeRight; x += xStep3)
                {
                    int off = x * 4;
                    if (MaxRgbDiff(pRow + off, cRow + off) > ChangeDiffTol)
                    {
                        changed++;
                    }
                    else
                    {
                        if (x > activeLeft && MaxRgbDiff(pRow + off, pRow + prevXOff) > StaticEdgeTol)
                        {
                            horizEdges++;
                        }

                        if (y > 0 && MaxRgbDiff(pRow + off, pAbove + off) > StaticEdgeTol)
                        {
                            vertEdges++;
                        }
                    }

                    prevXOff = off;
                }

                rowChanged[y] = changed;
                rowIsChanged[y] = changed >= rowChangeThreshold;
                rowIsStaticTextured[y] = !rowIsChanged[y] && horizEdges >= rowEdgeThreshold;
                rowHasStaticVertEdge[y] = !rowIsChanged[y] && vertEdges >= 2;
            }

            // Detect persistent horizontal divider lines / background-color steps present in BOTH frames so blank expansion stops cleanly at chrome borders.
            bool[] rowIsHorizontalDivider = new bool[h];
            for (int y = 1; y < h; y++)
            {
                if (rowIsChanged[y] && rowIsChanged[y - 1])
                {
                    continue;
                }

                byte* pCurr = prev.RowPtr(y);
                byte* pAbove = prev.RowPtr(y - 1);
                byte* cCurr = curr.RowPtr(y);
                byte* cAbove = curr.RowPtr(y - 1);
                int diffCols = 0;
                for (int x = activeLeft; x < activeRight; x += xStep3)
                {
                    int off = x * 4;
                    if (MaxRgbDiff(pCurr + off, pAbove + off) > StaticEdgeTol
                        && MaxRgbDiff(cCurr + off, cAbove + off) > StaticEdgeTol)
                    {
                        diffCols++;
                    }
                }

                if (diffCols * 2 >= sampledCols3)
                {
                    rowIsHorizontalDivider[y] = true;
                }
            }

            (int changedTop, int changedBottom) = FindDominantVerticalBand(rowIsChanged, rowIsStaticTextured, rowHasStaticVertEdge, rowIsHorizontalDivider, rowChanged);
            if (changedBottom - changedTop < 16)
            {
                return new DetectedRoi(activeLeft, activeRight, paneLeft, paneRight, changedTop, changedBottom, leftSidebar, rightSidebar, tooSmallToScroll: true);
            }

            // Expand upward across blank rows until hitting static textured chrome or persistent horizontal chrome divider.
            int vpTop = changedTop;
            while (vpTop > 0 && !rowIsStaticTextured[vpTop - 1] && !rowIsHorizontalDivider[vpTop])
            {
                vpTop--;
            }

            // Expand downward across blank rows until hitting static textured chrome or persistent horizontal chrome divider.
            int vpBottom = changedBottom;
            while (vpBottom < h && !rowIsStaticTextured[vpBottom] && !rowIsHorizontalDivider[vpBottom])
            {
                vpBottom++;
            }

            if (!autoIgnoreBottomEdge && vpBottom < h)
            {
                // When user disables AutoIgnoreBottomEdge, keep full height unless there is a clear multi-row static barrier below vpBottom.
                int staticRowsBelow = 0;
                for (int y = vpBottom; y < h; y++)
                {
                    if (rowIsStaticTextured[y])
                    {
                        staticRowsBelow++;
                    }
                }

                if (staticRowsBelow < 8)
                {
                    vpBottom = h;
                }
            }

            if (vpBottom - vpTop < 24)
            {
                return new DetectedRoi(activeLeft, activeRight, paneLeft, paneRight, vpTop, vpBottom, leftSidebar, rightSidebar, tooSmallToScroll: true);
            }

            return new DetectedRoi(activeLeft, activeRight, paneLeft, paneRight, vpTop, vpBottom, leftSidebar, rightSidebar, tooSmallToScroll: false);
        }

        private static (int top, int bottom) FindDominantApproxVerticalBand(int[] globalRowChanged, int h, int yStep, int threshold)
        {
            List<(int Top, int Bottom, long Score)> bands = new();
            int maxGap = Math.Max(120, h / 3);

            int curTop = -1;
            int curBottom = 0;
            long curScore = 0;
            int gap = 0;

            for (int y = 0; y < h; y += yStep)
            {
                if (globalRowChanged[y] >= threshold)
                {
                    if (curTop < 0)
                    {
                        curTop = y;
                        curScore = 0;
                    }

                    curBottom = Math.Min(h, y + yStep);
                    curScore += globalRowChanged[y];
                    gap = 0;
                }
                else if (curTop >= 0)
                {
                    gap += yStep;
                    if (gap > maxGap)
                    {
                        bands.Add((curTop, curBottom, curScore));
                        curTop = -1;
                        gap = 0;
                    }
                }
            }

            if (curTop >= 0)
            {
                bands.Add((curTop, curBottom, curScore));
            }

            if (bands.Count == 0)
            {
                return (0, 0);
            }

            long totalScore = 0;
            for (int i = 0; i < bands.Count; i++)
            {
                totalScore += bands[i].Score;
            }

            int first = 0;
            int last = bands.Count - 1;
            while (first < last && bands[first].Score * 100 < totalScore * 10)
            {
                first++;
            }

            while (last > first && bands[last].Score * 100 < totalScore * 10)
            {
                last--;
            }

            return (bands[first].Top, bands[last].Bottom);
        }

        private static (int left, int right) FindDominantHorizontalRun(bool[] colActive, bool[] colStaticBarrier, int[] colChanged)
        {
            int w = colActive.Length;
            const int barrierStreakLimit = 8;

            int bestLeft = 0;
            int bestRight = 0;
            long bestScore = 0;

            int curLeft = -1;
            int curRight = 0;
            long curScore = 0;
            int barrierStreak = 0;

            for (int x = 0; x < w; x++)
            {
                if (colActive[x])
                {
                    if (curLeft < 0)
                    {
                        curLeft = x;
                        curScore = 0;
                    }

                    curRight = x + 1;
                    curScore += colChanged[x];
                    barrierStreak = 0;
                }
                else if (curLeft >= 0)
                {
                    if (colStaticBarrier[x])
                    {
                        barrierStreak++;
                        if (barrierStreak >= barrierStreakLimit)
                        {
                            if (curScore > bestScore)
                            {
                                bestScore = curScore;
                                bestLeft = curLeft;
                                bestRight = curRight;
                            }

                            curLeft = -1;
                            barrierStreak = 0;
                        }
                    }
                    else
                    {
                        barrierStreak = Math.Max(0, barrierStreak - 1);
                    }
                }
            }

            if (curLeft >= 0 && curScore > bestScore)
            {
                bestLeft = curLeft;
                bestRight = curRight;
            }

            return (bestLeft, bestRight);
        }

        private static unsafe int ExpandLeftAcrossBlank(PinnedBgra prev, int startX, int yTop, int yBottom, int yStep, bool[] colStaticBarrier)
        {
            int x = startX;
            int sampledRows = Math.Max(1, (yBottom - yTop + yStep - 1) / yStep);
            while (x > 0)
            {
                int nextX = x - 1;
                if (colStaticBarrier[nextX])
                {
                    break;
                }

                // Stop at a persistent vertical divider line or sidebar background color step across the viewport.
                int diffRows = 0;
                for (int y = yTop; y < yBottom; y += yStep)
                {
                    byte* row = prev.RowPtr(y);
                    if (MaxRgbDiff(row + nextX * 4, row + x * 4) > StaticEdgeTol)
                    {
                        diffRows++;
                    }
                }

                if (diffRows * 2 >= sampledRows)
                {
                    break;
                }

                x = nextX;
            }

            return x;
        }

        private static unsafe int ExpandRightAcrossBlank(PinnedBgra prev, int endX, int yTop, int yBottom, int yStep, bool[] colStaticBarrier)
        {
            int w = prev.Width;
            int x = endX;
            int sampledRows = Math.Max(1, (yBottom - yTop + yStep - 1) / yStep);
            while (x < w)
            {
                if (colStaticBarrier[x])
                {
                    break;
                }

                int prevX = x - 1;
                int diffRows = 0;
                for (int y = yTop; y < yBottom; y += yStep)
                {
                    byte* row = prev.RowPtr(y);
                    if (MaxRgbDiff(row + x * 4, row + prevX * 4) > StaticEdgeTol)
                    {
                        diffRows++;
                    }
                }

                if (diffRows * 2 >= sampledRows)
                {
                    break;
                }

                x++;
            }

            return x;
        }

        private static bool HasSubstantialStaticTexture(bool[] colStaticBarrier, int startX, int endX)
        {
            int count = 0;
            for (int x = startX; x < endX; x++)
            {
                if (colStaticBarrier[x])
                {
                    count++;
                }
            }

            return count >= 8;
        }

        private static (int top, int bottom) FindDominantVerticalBand(
            bool[] rowIsChanged, bool[] rowIsStaticTextured, bool[] rowHasStaticVertEdge, bool[] rowIsHorizontalDivider, int[] rowChanged)
        {
            int h = rowIsChanged.Length;
            List<(int Top, int Bottom, long Score)> bands = new();

            int curTop = -1;
            int curBottom = 0;
            long curScore = 0;
            int staticHorizCount = 0;
            int staticVertCount = 0;
            const int chromeBarrierMinRows = 8;

            for (int y = 0; y < h; y++)
            {
                if (rowIsChanged[y])
                {
                    if (curTop < 0)
                    {
                        curTop = y;
                        curScore = 0;
                    }

                    curBottom = y + 1;
                    curScore += rowChanged[y];
                    staticHorizCount = 0;
                    staticVertCount = 0;
                }
                else if (curTop >= 0)
                {
                    // Require both horizontal texture and vertical transitions (text/input boxes/dividers) inside a chrome barrier,
                    // so pure vertical rails across blank space never trigger false chrome splits, while slim single-line headers/composers do.
                    if (rowIsStaticTextured[y])
                    {
                        staticHorizCount++;
                    }

                    if (rowHasStaticVertEdge[y] || rowIsHorizontalDivider[y])
                    {
                        staticVertCount++;
                        if (rowIsHorizontalDivider[y])
                        {
                            staticHorizCount += 2;
                        }
                    }

                    if (staticHorizCount >= chromeBarrierMinRows && staticVertCount >= 2)
                    {
                        bands.Add((curTop, curBottom, curScore));
                        curTop = -1;
                        staticHorizCount = 0;
                        staticVertCount = 0;
                    }
                }
            }

            if (curTop >= 0)
            {
                bands.Add((curTop, curBottom, curScore));
            }

            if (bands.Count == 0)
            {
                return (0, 0);
            }

            long totalScore = 0;
            for (int i = 0; i < bands.Count; i++)
            {
                totalScore += bands[i].Score;
            }

            // Trim only small isolated top/bottom status islands (tab spinner, PC load bar) separated by static chrome,
            // while keeping all scrolling content in the middle merged even if short messages sit next to card overlaps.
            int first = 0;
            int last = bands.Count - 1;
            while (first < last && (bands[first].Bottom - bands[first].Top) <= 48 && bands[first].Score * 100 < totalScore * 10)
            {
                first++;
            }

            while (last > first && (bands[last].Bottom - bands[last].Top) <= 48 && bands[last].Score * 100 < totalScore * 10)
            {
                last--;
            }

            return (bands[first].Top, bands[last].Bottom);
        }

        private static ShiftMatch FindVerticalShift(PinnedBgra prev, PinnedBgra curr, DetectedRoi roi, int fallbackDy)
        {
            int xLeft = roi.ActiveLeft;
            int xRight = roi.ActiveRight;
            int yTop = roi.ViewportTop;
            int yBottom = roi.ViewportBottom;
            int roiH = yBottom - yTop;

            int minOverlap = Math.Max(16, Math.Min(40, roiH / 16));
            int maxDy = roiH - minOverlap;

            CandidateMetrics dy0 = EvaluateShift(prev, curr, xLeft, xRight, yTop, yBottom, 0);

            if (maxDy <= 0)
            {
                return new ShiftMatch(StitchOutcome.Failed, default, dy0, "ViewportTooSmall");
            }

            // Stage 1: Build coarse 16-bucket RGB row profiles for prev and curr across [yTop, yBottom).
            byte[] prevProfile = new byte[roiH * CoarseStride];
            byte[] currProfile = new byte[roiH * CoarseStride];
            bool[] prevTex = new bool[roiH];
            bool[] currTex = new bool[roiH];
            byte[] prevEdge = new byte[roiH * CoarseBuckets];
            byte[] currEdge = new byte[roiH * CoarseBuckets];
            bool[] prevEdgeTex = new bool[roiH];
            bool[] currEdgeTex = new bool[roiH];

            int prevTexRows = BuildRowProfiles(prev, xLeft, xRight, yTop, roiH, prevProfile, prevTex, prevEdge, prevEdgeTex);
            int currTexRows = BuildRowProfiles(curr, xLeft, xRight, yTop, roiH, currProfile, currTex, currEdge, currEdgeTex);
            bool hasAnyTexture = prevTexRows > 0 || currTexRows > 0;

            double[] coarseCosts = new double[maxDy + 1];

            for (int dy = 1; dy <= maxDy; dy++)
            {
                int overlap = roiH - dy;
                int kStep = Math.Max(1, overlap / 220);
                coarseCosts[dy] = EvaluateCoarseCost(prevProfile, currProfile, prevTex, currTex, dy, overlap, kStep, hasAnyTexture);
            }

            // Collect top K distinct local minima from Stage 1, refining each valley at kStep=1 before suppressing so subsampling aliasing never hides true dy.
            const int maxCandidates = 12;
            const int maxEdgeCandidates = 6;
            int[] candidates = new int[maxCandidates + maxEdgeCandidates + 4];
            int candidateCount = 0;
            int suppressRadius = Math.Max(3, roiH / 120);

            for (int c = 0; c < maxCandidates; c++)
            {
                int bestDy = -1;
                double bestCost = double.MaxValue;

                for (int dy = 1; dy <= maxDy; dy++)
                {
                    double cost = coarseCosts[dy];
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestDy = dy;
                    }
                }

                if (bestDy < 0 || bestCost >= 30.0)
                {
                    break;
                }

                int sStart = Math.Max(1, bestDy - suppressRadius);
                int sEnd = Math.Min(maxDy, bestDy + suppressRadius);

                int refinedDy = bestDy;
                double refinedCost = double.MaxValue;
                for (int dy = sStart; dy <= sEnd; dy++)
                {
                    double exactCoarse = EvaluateCoarseCost(prevProfile, currProfile, prevTex, currTex, dy, roiH - dy, kStep: 1, hasAnyTexture);
                    if (exactCoarse < refinedCost)
                    {
                        refinedCost = exactCoarse;
                        refinedDy = dy;
                    }
                }

                candidates[candidateCount++] = refinedDy;

                for (int s = sStart; s <= sEnd; s++)
                {
                    coarseCosts[s] = double.MaxValue;
                }
            }

            if (fallbackDy >= 1 && fallbackDy <= maxDy)
            {
                candidates[candidateCount++] = fallbackDy;
            }

            // Stage 2: Exact BGRA pixel verification of top candidates and their ±2 neighbors.
            // Pass 0 checks the colour-profile candidates. Pass 1 runs only when they gave no clearly good match: it adds
            // candidates from the edge-position profile, which a fixed background or a mostly blank page cannot fool
            // (see EvaluateEdgeCost), and checks them the same way.
            HashSet<int> tested = new();
            CandidateMetrics bestValid = default;
            bool hasValid = false;
            CandidateMetrics bestAny = default;
            double bestAnyScore = double.NegativeInfinity;
            CandidateMetrics[] fadeShortlist = null;
            double[] fadeShortlistScores = null;
            int fadeShortlistCount = 0;
            int verified = 0;

            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1)
                {
                    if (hasValid && bestValid.OverallMatch >= 0.94 && bestValid.TexturedMatch >= 0.88 && bestValid.GoodRowRatio >= 0.88)
                    {
                        break;
                    }

                    candidateCount = AddEdgeCandidates(prevEdge, currEdge, prevEdgeTex, currEdgeTex, roiH, maxDy, suppressRadius,
                        maxEdgeCandidates, candidates, candidateCount);
                }

                for (int i = verified; i < candidateCount; i++)
                {
                    int baseDy = candidates[i];
                    for (int delta = -2; delta <= 2; delta++)
                    {
                        int dy = baseDy + delta;
                        if (dy < 1 || dy > maxDy || !tested.Add(dy))
                        {
                            continue;
                        }

                        CandidateMetrics metrics = EvaluateShift(prev, curr, xLeft, xRight, yTop, yBottom, dy);
                        double score = ComputeCandidateScore(metrics);

                        if (score > bestAnyScore)
                        {
                            bestAnyScore = score;
                            bestAny = metrics;
                        }

                        if (IsValidShift(metrics, dy0, minOverlap, hasAnyTexture))
                        {
                            if (!hasValid || IsBetterValidCandidate(metrics, bestValid, fallbackDy))
                            {
                                bestValid = metrics;
                                hasValid = true;
                            }
                        }
                        else if (!hasValid && hasAnyTexture
                            && metrics.OverlapHeight >= MinFadeVerifyOverlap
                            && metrics.OverallMatch >= 0.80
                            && metrics.GoodRowRatio >= 0.48
                            && metrics.TexturedPixels >= 12
                            && (metrics.OverallMatch > dy0.OverallMatch + 0.01
                                || metrics.TexturedMatch > dy0.TexturedMatch + 0.025
                                || metrics.MeanDiff + 0.5 < dy0.MeanDiff * 0.75))
                        {
                            fadeShortlist ??= new CandidateMetrics[MaxFadeVerifyCandidates];
                            fadeShortlistScores ??= new double[MaxFadeVerifyCandidates];
                            InsertFadeShortlist(fadeShortlist, fadeShortlistScores, ref fadeShortlistCount, metrics, score);
                        }
                    }
                }

                verified = candidateCount;
            }

            if (hasValid)
            {
                return new ShiftMatch(StitchOutcome.Matched, bestValid, dy0, "Matched");
            }

            // If normal matching found no valid shift on a textured scroll container, check whether top/bottom CSS
            // scroll-fade masks attenuated text pixels near the viewport edges while leaving a clean unfaded interior core.
            if (hasAnyTexture && fadeShortlistCount > 0 && !(dy0.OverallMatch >= 0.995 && dy0.TexturedMatch >= 0.990))
            {
                bool IsFullFadeValid(CandidateMetrics m) =>
                    m.OverallMatch >= 0.92
                    && m.TexturedMatch >= 0.86
                    && m.GoodRowRatio >= 0.88
                    && IsValidShift(m, dy0, minOverlap, hasAnyTexture);

                CandidateMetrics bestFade = default;
                int bestFadeEdge = 0;
                bool hasFadeValid = false;

                for (int i = 0; i < fadeShortlistCount; i++)
                {
                    CandidateMetrics rawCand = fadeShortlist[i];

                    // Try the shortlisted shift first; if it fails (e.g. a weak raw frame let a +/-1 neighbor win
                    // shortlist dedup), also probe +/-1 px before discarding this valley.
                    for (int delta = 0; delta < 3; delta++)
                    {
                        int probeDy = delta == 0 ? rawCand.Dy : (delta == 1 ? rawCand.Dy - 1 : rawCand.Dy + 1);
                        if (probeDy < 1 || probeDy > maxDy) continue;
                        int probeOverlap = (yBottom - yTop) - probeDy;
                        if (probeOverlap < MinFadeVerifyOverlap) continue;

                        bool fadeMatched = TryEvaluateFadeEdgeShift(prev, curr, xLeft, xRight, yTop, yBottom, probeDy,
                            MaxFadeEdgeHeight, out CandidateMetrics fadeMetrics, out int usedFadeEdge);
                        bool fullValid = fadeMatched && IsFullFadeValid(fadeMetrics);

                        if (!fullValid && probeOverlap >= MinTallFadeVerifyOverlap)
                        {
                            if (TryEvaluateFadeEdgeShift(prev, curr, xLeft, xRight, yTop, yBottom, probeDy,
                                MaxTallFadeEdgeHeight, out CandidateMetrics tallFadeMetrics, out int tallFadeEdge)
                                && IsFullFadeValid(tallFadeMetrics))
                            {
                                fadeMetrics = tallFadeMetrics;
                                usedFadeEdge = tallFadeEdge;
                                fullValid = true;
                            }
                        }

                        if (fullValid)
                        {
                            if (!hasFadeValid || IsBetterValidCandidate(fadeMetrics, bestFade, fallbackDy))
                            {
                                bestFade = fadeMetrics;
                                bestFadeEdge = usedFadeEdge;
                                hasFadeValid = true;
                            }
                            if (delta == 0) break;
                        }
                    }
                }

                if (hasFadeValid)
                {
                    return new ShiftMatch(StitchOutcome.Matched, bestFade, dy0, "MatchedFadeEdge",
                        bestFadeEdge, Math.Max(bestFadeEdge, bestFade.OverlapHeight - bestFadeEdge));
                }

                // If neither normal matching nor linear fade verification succeeded, check whether a localized non-scrolling
                // or state-changing band (e.g. a sticky header/card, focus-ring/dimming transition, or tall non-linear edge
                // overlay) left a dominant, near-exact contiguous interior core that genuinely shifted by dy.
                // Collect all passing candidates first, collapse +/- 4 px neighbors to their highest-scoring peak, select
                // transitively from the top 0.008 band, and reject if any distinct peak is within 0.008 of the winner.
                var corePeaks = new List<(CandidateMetrics Metrics, int StartOffset, int EndOffset, double Score)>(fadeShortlistCount);

                void RecordCleanCorePeak(CandidateMetrics coreMetrics, int coreStartOffset, int coreEndOffset)
                {
                    double score = ComputeCandidateScore(coreMetrics);
                    // First-match +/-4 px cluster merge: keeps the highest-scoring peak per local valley.
                    int mergedIdx = -1;
                    for (int p = 0; p < corePeaks.Count; p++)
                    {
                        if (Math.Abs(corePeaks[p].Metrics.Dy - coreMetrics.Dy) <= 4)
                        {
                            mergedIdx = p;
                            break;
                        }
                    }

                    if (mergedIdx >= 0)
                    {
                        var existing = corePeaks[mergedIdx];
                        bool betterPeak = score > existing.Score + 1e-9
                            || (Math.Abs(score - existing.Score) <= 1e-9 && coreMetrics.OverlapHeight > existing.Metrics.OverlapHeight);
                        if (betterPeak)
                        {
                            corePeaks[mergedIdx] = (coreMetrics, coreStartOffset, coreEndOffset, score);
                        }
                    }
                    else
                    {
                        corePeaks.Add((coreMetrics, coreStartOffset, coreEndOffset, score));
                    }
                }

                for (int i = 0; i < fadeShortlistCount; i++)
                {
                    CandidateMetrics rawCand = fadeShortlist[i];
                    if (TryEvaluateCleanCoreShift(prev, curr, xLeft, xRight, yTop, yBottom, rawCand,
                        out CandidateMetrics coreMetrics, out int coreStartOffset, out int coreEndOffset))
                    {
                        RecordCleanCorePeak(coreMetrics, coreStartOffset, coreEndOffset);
                        continue;
                    }

                    // If rawCand.Dy failed (e.g. a +/-1 neighbor beat it on weak raw full-overlap score in shortlist dedup),
                    // probe +/-1 px before discarding this valley.
                    for (int d = -1; d <= 1; d += 2)
                    {
                        int probeDy = rawCand.Dy + d;
                        if (probeDy < 1 || probeDy > maxDy) continue;
                        if ((yBottom - yTop) - probeDy < MinCleanCoreOverlap) continue;
                        CandidateMetrics neighborRaw = EvaluateShift(prev, curr, xLeft, xRight, yTop, yBottom, probeDy);
                        if (TryEvaluateCleanCoreShift(prev, curr, xLeft, xRight, yTop, yBottom, neighborRaw,
                            out CandidateMetrics nbCore, out int nbStart, out int nbEnd))
                        {
                            RecordCleanCorePeak(nbCore, nbStart, nbEnd);
                        }
                    }
                }

                if (corePeaks.Count > 0)
                {
                    int maxFallbackTolerance = fallbackDy > 0 ? Math.Max(16, fallbackDy / 3) : 0;

                    // Transitive winner selection: anchor on the global max score, then pick within the [maxScore - 0.008]
                    // contender band (preferring a genuinely close fallbackDy when one exists, otherwise highest score).
                    double maxCoreScore = double.NegativeInfinity;
                    int bestIdx = 0;
                    for (int p = 0; p < corePeaks.Count; p++)
                    {
                        if (corePeaks[p].Score > maxCoreScore)
                        {
                            maxCoreScore = corePeaks[p].Score;
                            bestIdx = p;
                        }
                    }

                    if (fallbackDy > 0)
                    {
                        int closestBandIdx = -1;
                        int closestBandDist = int.MaxValue;
                        double closestBandScore = double.NegativeInfinity;
                        for (int p = 0; p < corePeaks.Count; p++)
                        {
                            if (corePeaks[p].Score < maxCoreScore - 0.008) continue;
                            int dist = Math.Abs(corePeaks[p].Metrics.Dy - fallbackDy);
                            if (dist > maxFallbackTolerance) continue;
                            if (dist < closestBandDist || (dist == closestBandDist && corePeaks[p].Score > closestBandScore))
                            {
                                closestBandIdx = p;
                                closestBandDist = dist;
                                closestBandScore = corePeaks[p].Score;
                            }
                        }

                        if (closestBandIdx >= 0)
                        {
                            bestIdx = closestBandIdx;
                        }
                    }

                    var winner = corePeaks[bestIdx];
                    bool coreAmbiguous = false;
                    for (int p = 0; p < corePeaks.Count; p++)
                    {
                        if (p == bestIdx) continue;
                        var other = corePeaks[p];
                        if (Math.Abs(other.Metrics.Dy - winner.Metrics.Dy) <= 4) continue;
                        if (other.Score >= winner.Score - 0.008)
                        {
                            bool resolvedByFallback = false;
                            if (fallbackDy > 0)
                            {
                                int winDist = Math.Abs(winner.Metrics.Dy - fallbackDy);
                                int otherDist = Math.Abs(other.Metrics.Dy - fallbackDy);
                                resolvedByFallback = winDist <= maxFallbackTolerance && winDist + 4 < otherDist;
                            }

                            if (!resolvedByFallback)
                            {
                                coreAmbiguous = true;
                                break;
                            }
                        }
                    }

                    if (!coreAmbiguous)
                    {
                        return new ShiftMatch(StitchOutcome.Matched, winner.Metrics, dy0, "MatchedCleanCore",
                            winner.StartOffset, winner.EndOffset);
                    }
                }
            }

            if (dy0.OverallMatch >= 0.992 && dy0.TexturedMatch >= 0.985)
            {
                return new ShiftMatch(StitchOutcome.NoMovement, default, dy0, "NoMovement");
            }

            // Safe blank-gap continuation fallback: only when an earlier frame succeeded, the guessed shift fits inside the viewport,
            // and the overlap at fallbackDy is genuinely uniform/matching (>= 95%) rather than an unrelated screen or Alt-Tab.
            if (fallbackDy >= 1 && fallbackDy <= maxDy)
            {
                CandidateMetrics fb = EvaluateShift(prev, curr, xLeft, xRight, yTop, yBottom, fallbackDy);
                if (fb.OverlapHeight >= minOverlap && fb.OverallMatch >= 0.95 && fb.TexturedPixels == 0)
                {
                    return new ShiftMatch(StitchOutcome.Guessed, fb, dy0, "BlankGapFallback");
                }
            }

            string failReason = bestAny.Dy == 0
                ? "NoCandidates"
                : hasAnyTexture && bestAny.TexturedPixels == 0
                    ? "BlankOnlyOverlap"
                    : "LowMatchConfidence";

            return new ShiftMatch(StitchOutcome.Failed, bestAny, dy0, failReason);
        }

        // Adds up to maxEdgeCandidates distinct low-cost shifts from the edge-position profile (each valley refined at kStep=1).
        private static int AddEdgeCandidates(byte[] prevEdge, byte[] currEdge, bool[] prevEdgeTex, bool[] currEdgeTex, int roiH, int maxDy,
            int suppressRadius, int maxEdgeCandidates, int[] candidates, int candidateCount)
        {
            double[] edgeCosts = new double[maxDy + 1];
            for (int dy = 1; dy <= maxDy; dy++)
            {
                int overlap = roiH - dy;
                edgeCosts[dy] = EvaluateEdgeCost(prevEdge, currEdge, prevEdgeTex, currEdgeTex, dy, overlap, Math.Max(1, overlap / 220));
            }

            for (int c = 0; c < maxEdgeCandidates; c++)
            {
                int bestDy = -1;
                double bestCost = double.MaxValue;
                for (int dy = 1; dy <= maxDy; dy++)
                {
                    if (edgeCosts[dy] < bestCost)
                    {
                        bestCost = edgeCosts[dy];
                        bestDy = dy;
                    }
                }

                if (bestDy < 0)
                {
                    break;
                }

                int sStart = Math.Max(1, bestDy - suppressRadius);
                int sEnd = Math.Min(maxDy, bestDy + suppressRadius);
                int refinedDy = bestDy;
                double refinedCost = double.MaxValue;
                for (int dy = sStart; dy <= sEnd; dy++)
                {
                    double exact = EvaluateEdgeCost(prevEdge, currEdge, prevEdgeTex, currEdgeTex, dy, roiH - dy, kStep: 1);
                    if (exact < refinedCost)
                    {
                        refinedCost = exact;
                        refinedDy = dy;
                    }

                    edgeCosts[dy] = double.MaxValue;
                }

                candidates[candidateCount++] = refinedDy;
            }

            return candidateCount;
        }

        private static double EvaluateCoarseCost(
            byte[] prevProfile, byte[] currProfile,
            bool[] prevTex, bool[] currTex,
            int dy, int overlap, int kStep, bool hasAnyTexture)
        {
            long weightedDiff = 0;
            long totalWeight = 0;
            int texPairs = 0;

            for (int k = 0; k < overlap; k += kStep)
            {
                int pRowIdx = dy + k;
                int cRowIdx = k;
                bool isTex = prevTex[pRowIdx] || currTex[cRowIdx];
                int weight = isTex ? 4 : 1;
                if (isTex) texPairs++;

                int pBase = pRowIdx * CoarseStride;
                int cBase = cRowIdx * CoarseStride;
                int rowDiff = 0;

                for (int i = 0; i < CoarseStride; i++)
                {
                    int d = prevProfile[pBase + i] - currProfile[cBase + i];
                    if (d < 0) d = -d;
                    if (d > 32) d = 32;
                    rowDiff += d;
                }

                weightedDiff += (long)rowDiff * weight;
                totalWeight += (long)CoarseStride * weight;
            }

            double cost = totalWeight > 0 ? (double)weightedDiff / totalWeight : 32.0;
            if (hasAnyTexture && texPairs == 0)
            {
                cost += 16.0;
            }

            return cost;
        }

        private static bool IsValidShift(CandidateMetrics c, CandidateMetrics dy0, int minOverlap, bool hasAnyTexture)
        {
            if (c.Dy <= 0 || c.OverlapHeight < minOverlap)
            {
                return false;
            }

            // Must have enough good rows in the overlap.
            int minGoodRows = Math.Max(8, minOverlap / 3);
            if (c.EstimatedGoodRows < minGoodRows)
            {
                return false;
            }

            bool tightOverlap = c.OverlapHeight < 60;
            double reqOverall = tightOverlap ? 0.93 : 0.88;
            double reqGoodRows = tightOverlap ? 0.88 : 0.82;

            if (c.OverallMatch < reqOverall && !(c.OverallMatch >= 0.85 && c.GoodRowRatio >= reqGoodRows))
            {
                return false;
            }

            if (hasAnyTexture)
            {
                // Never accept a pure blank-on-blank overlap when the viewport has actual content.
                if (c.TexturedPixels < 12)
                {
                    return false;
                }

                double reqTex = tightOverlap ? 0.88 : 0.82;
                if (c.TexturedMatch < reqTex)
                {
                    return false;
                }
            }

            // Must clearly beat dy=0 so static or periodic unmoving screens stop cleanly instead of infinitely scrolling.
            if (dy0.OverallMatch >= 0.995 && dy0.TexturedMatch >= 0.990)
            {
                return false;
            }

            bool beatsDy0 = c.OverallMatch > dy0.OverallMatch + 0.01
                || (c.TexturedPixels > 0 && c.TexturedMatch > dy0.TexturedMatch + 0.025)
                || (c.MeanDiff + 0.5 < dy0.MeanDiff * 0.75);

            return beatsDy0;
        }

        private static double ComputeCandidateScore(CandidateMetrics c)
        {
            double tex = c.TexturedPixels > 0 ? c.TexturedMatch : c.OverallMatch * 0.75;
            return tex * 0.55 + c.OverallMatch * 0.30 + c.GoodRowRatio * 0.15 - (c.MeanDiff / 255.0) * 0.5;
        }

        private static bool IsBetterValidCandidate(CandidateMetrics candidate, CandidateMetrics currentBest, int fallbackDy)
        {
            double candScore = ComputeCandidateScore(candidate);
            double bestScore = ComputeCandidateScore(currentBest);

            if (Math.Abs(candScore - bestScore) > 0.006)
            {
                return candScore > bestScore;
            }

            // Near tie (e.g. repeated list items): prefer the shift closest to previous frame's shift, otherwise larger overlap (smaller dy).
            if (fallbackDy > 0)
            {
                int candDist = Math.Abs(candidate.Dy - fallbackDy);
                int bestDist = Math.Abs(currentBest.Dy - fallbackDy);
                if (candDist != bestDist)
                {
                    return candDist < bestDist;
                }
            }

            return candidate.OverlapHeight > currentBest.OverlapHeight;
        }

        private static unsafe int BuildRowProfiles(PinnedBgra img, int xLeft, int xRight, int yTop, int roiH, byte[] profile, bool[] rowTex,
            byte[] edgeProfile, bool[] rowEdgeTex)
        {
            int roiW = xRight - xLeft;
            int texturedRowCount = 0;

            for (int r = 0; r < roiH; r++)
            {
                byte* row = img.RowPtr(yTop + r);
                int baseIdx = r * CoarseStride;
                int minB = 255, maxB = 0;
                int minG = 255, maxG = 0;
                int minR = 255, maxR = 0;
                int edgeCount = 0;
                int maxEdgeLevel = 0;

                for (int b = 0; b < CoarseBuckets; b++)
                {
                    int bx0 = xLeft + (int)((long)b * roiW / CoarseBuckets);
                    int bx1 = xLeft + (int)((long)(b + 1) * roiW / CoarseBuckets);
                    if (bx1 <= bx0) bx1 = Math.Min(xRight, bx0 + 1);

                    int bw = bx1 - bx0;
                    int xStep = Math.Max(1, bw / 8);
                    int sumB = 0, sumG = 0, sumR = 0, count = 0;
                    int edgeSum = 0, edgeSamples = 0;
                    int prevOff = bx0 * 4;

                    for (int x = bx0; x < bx1; x += xStep)
                    {
                        int off = x * 4;
                        byte cb = row[off];
                        byte cg = row[off + 1];
                        byte cr = row[off + 2];
                        sumB += cb;
                        sumG += cg;
                        sumR += cr;
                        count++;

                        if (cb < minB) minB = cb;
                        if (cb > maxB) maxB = cb;
                        if (cg < minG) minG = cg;
                        if (cg > maxG) maxG = cg;
                        if (cr < minR) minR = cr;
                        if (cr > maxR) maxR = cr;

                        if (x > bx0)
                        {
                            int step = MaxRgbDiff(row + off, row + prevOff);
                            edgeSum += step;
                            edgeSamples++;
                            if (step > StaticEdgeTol)
                            {
                                edgeCount++;
                            }
                        }

                        prevOff = off;
                    }

                    if (count > 0)
                    {
                        profile[baseIdx + b * 3] = (byte)(sumB / count);
                        profile[baseIdx + b * 3 + 1] = (byte)(sumG / count);
                        profile[baseIdx + b * 3 + 2] = (byte)(sumR / count);
                    }

                    int edgeLevel = edgeSamples > 0 ? Math.Min(255, edgeSum / edgeSamples) : 0;
                    edgeProfile[r * CoarseBuckets + b] = (byte)edgeLevel;
                    if (edgeLevel > maxEdgeLevel) maxEdgeLevel = edgeLevel;
                }

                bool hasTex = edgeCount >= 2 || (maxB - minB) > StaticEdgeTol || (maxG - minG) > StaticEdgeTol || (maxR - minR) > StaticEdgeTol;
                rowTex[r] = hasTex;
                rowEdgeTex[r] = maxEdgeLevel > 2;
                if (hasTex) texturedRowCount++;
            }

            return texturedRowCount;
        }

        // Coarse cost on where the edges are (how much each bucket's colour steps from pixel to pixel), counted only on
        // rows that have edges. A background that stays put while content scrolls shifts the colour profiles above, and
        // big blank areas make small wrong shifts look cheap there; edge positions move only with the content.
        private static double EvaluateEdgeCost(byte[] prevEdge, byte[] currEdge, bool[] prevEdgeTex, bool[] currEdgeTex, int dy, int overlap, int kStep)
        {
            long diff = 0;
            int rows = 0;

            for (int k = 0; k < overlap; k += kStep)
            {
                int pRow = dy + k;
                if (!prevEdgeTex[pRow] && !currEdgeTex[k])
                {
                    continue;
                }

                int pBase = pRow * CoarseBuckets;
                int cBase = k * CoarseBuckets;
                for (int b = 0; b < CoarseBuckets; b++)
                {
                    int d = prevEdge[pBase + b] - currEdge[cBase + b];
                    if (d < 0) d = -d;
                    diff += d > 32 ? 32 : d;
                }

                rows++;
            }

            if (rows == 0)
            {
                return double.MaxValue;
            }

            double cost = (double)diff / (rows * CoarseBuckets);
            return rows * kStep >= 8 ? cost : cost + 16.0;
        }

        private static unsafe CandidateMetrics EvaluateShift(PinnedBgra prev, PinnedBgra curr, int xLeft, int xRight, int yTop, int yBottom, int dy)
        {
            int roiW = xRight - xLeft;
            int roiH = yBottom - yTop;
            int overlap = roiH - dy;
            if (roiW <= 0 || overlap <= 0)
            {
                return default;
            }

            int xStep = Math.Max(1, roiW / 256);
            int yStep = Math.Max(1, overlap / 320);
            int maxRowSamples = (roiW + xStep - 1) / xStep;
            int segments = Math.Max(1, (maxRowSamples + DriftSegmentSamples - 1) / DriftSegmentSamples);
            // At dy = 0 a fixed background is identical in both frames, so drift could only hide real change.
            bool allowDrift = dy > 0 && segments >= 3;

            int* rawDrift = stackalloc int[segments <= 32 ? segments * 3 : 1];
            int* drift = stackalloc int[segments <= 32 ? segments * 3 : 1];
            byte* edgeFlags = stackalloc byte[maxRowSamples <= 512 ? maxRowSamples : 1];
            int[] rawDriftHeap = segments > 32 ? new int[segments * 3] : null;
            int[] driftHeap = segments > 32 ? new int[segments * 3] : null;
            byte[] edgeFlagsHeap = maxRowSamples > 512 ? new byte[maxRowSamples] : null;

            long totalPixels = 0;
            long matchedPixels = 0;
            long texturedPixels = 0;
            long matchedTexturedPixels = 0;
            long sumDiff = 0;
            int sampledRows = 0;
            int goodRows = 0;

            fixed (int* pRawDriftHeap = rawDriftHeap)
            fixed (int* pDriftHeap = driftHeap)
            fixed (byte* pEdgeFlagsHeap = edgeFlagsHeap)
            {
                int* rawDriftPtr = rawDriftHeap != null ? pRawDriftHeap : rawDrift;
                int* driftPtr = driftHeap != null ? pDriftHeap : drift;
                byte* edgeFlagsPtr = edgeFlagsHeap != null ? pEdgeFlagsHeap : edgeFlags;

                for (int k = 0; k < overlap; k += yStep)
                {
                    byte* pRow = prev.RowPtr(yTop + dy + k);
                    byte* cRow = curr.RowPtr(yTop + k);
                    EvaluateSingleRowNormal(pRow, cRow, xLeft, xRight, xStep, segments, allowDrift,
                        rawDriftPtr, driftPtr, edgeFlagsPtr,
                        out int rowSamples, out int rowMatched, out int rowTextured, out int rowTexturedMatched, out long rowDiff);

                    totalPixels += rowSamples;
                    matchedPixels += rowMatched;
                    texturedPixels += rowTextured;
                    matchedTexturedPixels += rowTexturedMatched;
                    sumDiff += rowDiff;
                    sampledRows++;
                    if (IsGoodRow(rowSamples, rowMatched))
                    {
                        goodRows++;
                    }
                }
            }

            double overallMatch = totalPixels > 0 ? (double)matchedPixels / totalPixels : 0;
            double texMatch = texturedPixels > 0 ? (double)matchedTexturedPixels / texturedPixels : overallMatch;
            double goodRowRatio = sampledRows > 0 ? (double)goodRows / sampledRows : 0;
            double meanDiff = totalPixels > 0 ? sumDiff / (totalPixels * 3.0) : 255.0;
            int estGoodRows = Math.Min(overlap, goodRows * yStep);

            return new CandidateMetrics(dy, overlap, overallMatch, texMatch, goodRowRatio, meanDiff, texturedPixels, estGoodRows);
        }

        private static void InsertFadeShortlist(
            CandidateMetrics[] items, double[] scores, ref int count, CandidateMetrics candidate, double score)
        {
            // First-match +/- 2 px cluster merge for Stage-2 refinement so 1-2 valleys cannot fill all 8 slots
            // and crowd out either the true shift or a competing periodic shift; fade/core loops probe +/- 1 on miss.
            for (int i = 0; i < count; i++)
            {
                if (Math.Abs(items[i].Dy - candidate.Dy) <= 2)
                {
                    if (score > scores[i])
                    {
                        items[i] = candidate;
                        scores[i] = score;
                    }
                    return;
                }
            }

            if (count < items.Length)
            {
                items[count] = candidate;
                scores[count] = score;
                count++;
                return;
            }

            int worstIdx = 0;
            double worstScore = scores[0];
            for (int i = 1; i < count; i++)
            {
                if (scores[i] < worstScore)
                {
                    worstScore = scores[i];
                    worstIdx = i;
                }
            }

            if (score > worstScore)
            {
                items[worstIdx] = candidate;
                scores[worstIdx] = score;
            }
        }

        // Physical scroll-fade verification for short/medium containers with top/bottom CSS scroll-fade masks
        // (e.g. mask-image: linear-gradient(transparent, black 24px, ...)). Only runs when normal matching found
        // no valid shift. Inside the interior core [maxFadeEdge .. overlap - maxFadeEdge), every row must pass
        // strict non-fade matching first. Only then are outer edge bands tested against a single row-wide monotonic
        // attenuation factor alpha in [0, 1]: (fade - bgFade) ~= alpha * (full - bgFull), requiring real partial-fade
        // correlation rather than blank/unrelated edge matches.
        private static unsafe bool TryEvaluateFadeEdgeShift(
            PinnedBgra prev, PinnedBgra curr, int xLeft, int xRight, int yTop, int yBottom, int dy,
            int maxFadeEdgeCap, out CandidateMetrics fadeMetrics, out int usedFadeEdge)
        {
            fadeMetrics = default;
            usedFadeEdge = 0;

            int roiW = xRight - xLeft;
            int roiH = yBottom - yTop;
            int overlap = roiH - dy;
            if (dy <= 0 || roiW <= 0 || overlap < MinFadeVerifyOverlap)
            {
                return false;
            }

            int maxFadeEdge = Math.Min(maxFadeEdgeCap, overlap / 4);
            int coreStart = maxFadeEdge;
            int coreEnd = overlap - maxFadeEdge;
            if (coreEnd - coreStart < 48)
            {
                return false;
            }

            int xStep = Math.Max(1, roiW / 256);
            int yStep = Math.Max(1, overlap / 320);
            int maxRowSamples = (roiW + xStep - 1) / xStep;
            int segments = Math.Max(1, (maxRowSamples + DriftSegmentSamples - 1) / DriftSegmentSamples);
            bool allowDrift = segments >= 3;
            int sampledRowCount = (overlap + yStep - 1) / yStep;

            int* rawDriftStack = stackalloc int[segments <= 32 ? segments * 3 : 1];
            int* driftStack = stackalloc int[segments <= 32 ? segments * 3 : 1];
            byte* edgeFlagsStack = stackalloc byte[maxRowSamples <= 512 ? maxRowSamples : 1];
            int* bgFullStack = stackalloc int[segments <= 32 ? segments * 3 : 1];
            int* bgFadeStack = stackalloc int[segments <= 32 ? segments * 3 : 1];
            byte* segHasBgStack = stackalloc byte[segments <= 32 ? segments : 1];

            int[] rawDriftHeap = segments > 32 ? new int[segments * 3] : null;
            int[] driftHeap = segments > 32 ? new int[segments * 3] : null;
            byte[] edgeFlagsHeap = maxRowSamples > 512 ? new byte[maxRowSamples] : null;
            int[] bgFullHeap = segments > 32 ? new int[segments * 3] : null;
            int[] bgFadeHeap = segments > 32 ? new int[segments * 3] : null;
            byte[] segHasBgHeap = segments > 32 ? new byte[segments] : null;

            long totalPixels = 0, matchedPixels = 0, texturedPixels = 0, matchedTexturedPixels = 0, sumDiff = 0;
            int goodRows = 0;
            int partialFadeRows = 0;

            fixed (int* pRawDriftHeap = rawDriftHeap)
            fixed (int* pDriftHeap = driftHeap)
            fixed (byte* pEdgeFlagsHeap = edgeFlagsHeap)
            fixed (int* pBgFullHeap = bgFullHeap)
            fixed (int* pBgFadeHeap = bgFadeHeap)
            fixed (byte* pSegHasBgHeap = segHasBgHeap)
            {
                int* rawDriftPtr = rawDriftHeap != null ? pRawDriftHeap : rawDriftStack;
                int* driftPtr = driftHeap != null ? pDriftHeap : driftStack;
                byte* edgeFlagsPtr = edgeFlagsHeap != null ? pEdgeFlagsHeap : edgeFlagsStack;
                int* bgFullPtr = bgFullHeap != null ? pBgFullHeap : bgFullStack;
                int* bgFadePtr = bgFadeHeap != null ? pBgFadeHeap : bgFadeStack;
                byte* segHasBgPtr = segHasBgHeap != null ? pSegHasBgHeap : segHasBgStack;

                // Pass 1 (Lock 1): Score the unfaded interior core [coreStart, coreEnd) first and bail out early on failure.
                int firstCoreRowIdx = (coreStart + yStep - 1) / yStep;
                int endCoreRowIdx = firstCoreRowIdx;
                int coreSampledRows = 0;
                for (int rowIdx = firstCoreRowIdx; rowIdx < sampledRowCount; rowIdx++)
                {
                    int k = rowIdx * yStep;
                    if (k >= coreEnd)
                    {
                        break;
                    }

                    endCoreRowIdx = rowIdx + 1;
                    byte* pRow = prev.RowPtr(yTop + dy + k);
                    byte* cRow = curr.RowPtr(yTop + k);
                    EvaluateSingleRowNormal(pRow, cRow, xLeft, xRight, xStep, segments, allowDrift,
                        rawDriftPtr, driftPtr, edgeFlagsPtr,
                        out int rowSamples, out int rowMatched, out int rowTex, out int rowTexMatched, out long rowDiff);

                    totalPixels += rowSamples;
                    matchedPixels += rowMatched;
                    texturedPixels += rowTex;
                    matchedTexturedPixels += rowTexMatched;
                    sumDiff += rowDiff;
                    coreSampledRows++;
                    if (IsGoodRow(rowSamples, rowMatched))
                    {
                        goodRows++;
                    }
                }

                if (totalPixels == 0 || coreSampledRows < 12)
                {
                    return false;
                }

                double coreOverall = (double)matchedPixels / totalPixels;
                double coreTexMatch = texturedPixels > 0 ? (double)matchedTexturedPixels / texturedPixels : coreOverall;
                double coreGoodRatio = (double)goodRows / coreSampledRows;
                if (coreOverall < 0.94 || coreGoodRatio < 0.90 || texturedPixels < 24 || coreTexMatch < 0.90)
                {
                    return false;
                }

                // Pass 2 (Lock 2, top edge): Walk inward from k = 0 to coreStart - 1; curr is faded, prev is unfaded.
                double topMaxAlpha = 0.0;
                for (int rowIdx = 0; rowIdx < firstCoreRowIdx; rowIdx++)
                {
                    int k = rowIdx * yStep;
                    byte* pRow = prev.RowPtr(yTop + dy + k);
                    byte* cRow = curr.RowPtr(yTop + k);
                    EvaluateSingleRowNormal(pRow, cRow, xLeft, xRight, xStep, segments, allowDrift,
                        rawDriftPtr, driftPtr, edgeFlagsPtr,
                        out int rowSamples, out int rowMatched, out int rowTex, out int rowTexMatched, out long rowDiff);

                    if (IsGoodRow(rowSamples, rowMatched) && rowTexMatched == rowTex)
                    {
                        if (rowTex >= 8)
                        {
                            double floor = ImpliedFadeAlphaFloor(pRow, cRow, xLeft, xRight, xStep);
                            if (floor > topMaxAlpha)
                            {
                                topMaxAlpha = floor;
                            }
                        }
                    }
                    else if (TryScoreFadeRow(pRow, cRow, xLeft, xRight, xStep, segments, k, topMaxAlpha,
                        bgFullPtr, bgFadePtr, segHasBgPtr,
                        out double alpha, out double cosine, out int strongContrastPixels,
                        out int fMatched, out int fTexMatched, out long fDiff))
                    {
                        if (strongContrastPixels >= 4 && alpha > topMaxAlpha)
                        {
                            topMaxAlpha = alpha;
                        }

                        if (fMatched >= rowMatched && fTexMatched >= rowTexMatched
                            && (fMatched > rowMatched || fTexMatched > rowTexMatched || fDiff < rowDiff))
                        {
                            if (alpha >= 0.10 && alpha <= 0.95 && cosine >= 0.80 && strongContrastPixels >= 4)
                            {
                                partialFadeRows++;
                            }

                            rowMatched = fMatched;
                            rowTexMatched = fTexMatched;
                            rowDiff = fDiff;
                        }
                    }

                    totalPixels += rowSamples;
                    matchedPixels += rowMatched;
                    texturedPixels += rowTex;
                    matchedTexturedPixels += rowTexMatched;
                    sumDiff += rowDiff;
                    if (IsGoodRow(rowSamples, rowMatched))
                    {
                        goodRows++;
                    }
                }

                // Pass 3 (Lock 2, bottom edge): Walk inward from k = overlap - 1 down to coreEnd; prev is faded, curr is unfaded.
                double botMaxAlpha = 0.0;
                for (int rowIdx = sampledRowCount - 1; rowIdx >= endCoreRowIdx; rowIdx--)
                {
                    int k = rowIdx * yStep;
                    int edgeDist = overlap - 1 - k;
                    byte* pRow = prev.RowPtr(yTop + dy + k);
                    byte* cRow = curr.RowPtr(yTop + k);
                    EvaluateSingleRowNormal(pRow, cRow, xLeft, xRight, xStep, segments, allowDrift,
                        rawDriftPtr, driftPtr, edgeFlagsPtr,
                        out int rowSamples, out int rowMatched, out int rowTex, out int rowTexMatched, out long rowDiff);

                    if (IsGoodRow(rowSamples, rowMatched) && rowTexMatched == rowTex)
                    {
                        if (rowTex >= 8)
                        {
                            double floor = ImpliedFadeAlphaFloor(pRow, cRow, xLeft, xRight, xStep);
                            if (floor > botMaxAlpha)
                            {
                                botMaxAlpha = floor;
                            }
                        }
                    }
                    else if (TryScoreFadeRow(cRow, pRow, xLeft, xRight, xStep, segments, edgeDist, botMaxAlpha,
                        bgFullPtr, bgFadePtr, segHasBgPtr,
                        out double alpha, out double cosine, out int strongContrastPixels,
                        out int fMatched, out int fTexMatched, out long fDiff))
                    {
                        if (strongContrastPixels >= 4 && alpha > botMaxAlpha)
                        {
                            botMaxAlpha = alpha;
                        }

                        if (fMatched >= rowMatched && fTexMatched >= rowTexMatched
                            && (fMatched > rowMatched || fTexMatched > rowTexMatched || fDiff < rowDiff))
                        {
                            if (alpha >= 0.10 && alpha <= 0.95 && cosine >= 0.80 && strongContrastPixels >= 4)
                            {
                                partialFadeRows++;
                            }

                            rowMatched = fMatched;
                            rowTexMatched = fTexMatched;
                            rowDiff = fDiff;
                        }
                    }

                    totalPixels += rowSamples;
                    matchedPixels += rowMatched;
                    texturedPixels += rowTex;
                    matchedTexturedPixels += rowTexMatched;
                    sumDiff += rowDiff;
                    if (IsGoodRow(rowSamples, rowMatched))
                    {
                        goodRows++;
                    }
                }
            }

            int requiredPartialRows = yStep >= 3 ? 1 : 2;
            if (totalPixels == 0 || partialFadeRows < requiredPartialRows)
            {
                return false;
            }

            double overallMatch = (double)matchedPixels / totalPixels;
            double texMatch = texturedPixels > 0 ? (double)matchedTexturedPixels / texturedPixels : overallMatch;
            double goodRowRatio = (double)goodRows / sampledRowCount;
            double meanDiff = sumDiff / (totalPixels * 3.0);
            int estGoodRows = Math.Min(overlap, goodRows * yStep);

            fadeMetrics = new CandidateMetrics(dy, overlap, overallMatch, texMatch, goodRowRatio, meanDiff, texturedPixels, estGoodRows);
            usedFadeEdge = maxFadeEdge;
            return true;
        }

        // Strict contiguous clean-core verification for scrolling panes where a localized non-scrolling or
        // state-changing band (e.g. sticky prompt/header, focus-ring/dimming change, or tall non-linear edge fade)
        // lowers full-overlap textured match while leaving a dominant (>=60%, >=160px) contiguous interior core
        // that matches near-identically and provably moved relative to dy=0.
        private static unsafe bool TryEvaluateCleanCoreShift(
            PinnedBgra prev, PinnedBgra curr, int xLeft, int xRight, int yTop, int yBottom,
            CandidateMetrics rawCandidate,
            out CandidateMetrics coreMetrics, out int coreStartOffset, out int coreEndOffset)
        {
            coreMetrics = default;
            coreStartOffset = 0;
            coreEndOffset = 0;

            int dy = rawCandidate.Dy;
            int roiW = xRight - xLeft;
            int roiH = yBottom - yTop;
            int overlap = roiH - dy;
            if (dy <= 0 || roiW <= 0 || overlap < MinCleanCoreOverlap)
            {
                return false;
            }

            // Full-overlap sanity floor: never rescue severely mismatched or mostly-bad overlaps.
            if (rawCandidate.OverallMatch < 0.85 || rawCandidate.GoodRowRatio < 0.65)
            {
                return false;
            }

            int xStep = Math.Max(1, roiW / 256);
            int yStep = Math.Max(1, overlap / 320);
            int maxRowSamples = (roiW + xStep - 1) / xStep;
            int segments = Math.Max(1, (maxRowSamples + DriftSegmentSamples - 1) / DriftSegmentSamples);
            bool allowDrift = segments >= 3;
            int sampledRowCount = (overlap + yStep - 1) / yStep;
            if (sampledRowCount < 24)
            {
                return false;
            }

            int[] rowSamplesArr = new int[sampledRowCount];
            int[] rowMatchedArr = new int[sampledRowCount];
            int[] rowTexArr = new int[sampledRowCount];
            int[] rowTexMatchedArr = new int[sampledRowCount];
            long[] rowDiffArr = new long[sampledRowCount];
            bool[] rowGoodArr = new bool[sampledRowCount];

            int* rawDriftStack = stackalloc int[segments <= 32 ? segments * 3 : 1];
            int* driftStack = stackalloc int[segments <= 32 ? segments * 3 : 1];
            byte* edgeFlagsStack = stackalloc byte[maxRowSamples <= 512 ? maxRowSamples : 1];
            int[] rawDriftHeap = segments > 32 ? new int[segments * 3] : null;
            int[] driftHeap = segments > 32 ? new int[segments * 3] : null;
            byte[] edgeFlagsHeap = maxRowSamples > 512 ? new byte[maxRowSamples] : null;

            fixed (int* pRawDriftHeap = rawDriftHeap)
            fixed (int* pDriftHeap = driftHeap)
            fixed (byte* pEdgeFlagsHeap = edgeFlagsHeap)
            {
                int* rawDriftPtr = rawDriftHeap != null ? pRawDriftHeap : rawDriftStack;
                int* driftPtr = driftHeap != null ? pDriftHeap : driftStack;
                byte* edgeFlagsPtr = edgeFlagsHeap != null ? pEdgeFlagsHeap : edgeFlagsStack;

                for (int rowIdx = 0; rowIdx < sampledRowCount; rowIdx++)
                {
                    int k = rowIdx * yStep;
                    byte* pRow = prev.RowPtr(yTop + dy + k);
                    byte* cRow = curr.RowPtr(yTop + k);
                    EvaluateSingleRowNormal(pRow, cRow, xLeft, xRight, xStep, segments, allowDrift,
                        rawDriftPtr, driftPtr, edgeFlagsPtr,
                        out int rSamples, out int rMatched, out int rTex, out int rTexMatched, out long rDiff);

                    rowSamplesArr[rowIdx] = rSamples;
                    rowMatchedArr[rowIdx] = rMatched;
                    rowTexArr[rowIdx] = rTex;
                    rowTexMatchedArr[rowIdx] = rTexMatched;
                    rowDiffArr[rowIdx] = rDiff;
                    rowGoodArr[rowIdx] = IsGoodRow(rSamples, rMatched) && (rTex < 8 || rTexMatched * 10 >= rTex * 8);
                }
            }

            // Find the longest contiguous clean run, tolerating an isolated single-row antialiasing blip when
            // immediately followed by clean rows (still bounded by coreGoodRatio >= 0.96 below).
            int bestStartIdx = -1;
            int bestEndIdx = -1;
            int curStartIdx = -1;
            int curEndIdx = -1;

            for (int i = 0; i < sampledRowCount; i++)
            {
                if (rowGoodArr[i])
                {
                    if (curStartIdx < 0)
                    {
                        curStartIdx = i;
                    }
                    curEndIdx = i + 1;
                }
                else if (curStartIdx >= 0 && i + 2 < sampledRowCount && rowGoodArr[i + 1] && rowGoodArr[i + 2])
                {
                    // Allow a single isolated non-good row inside a clean run; the run end stays trimmed if nothing follows.
                    continue;
                }
                else if (curStartIdx >= 0)
                {
                    if (curEndIdx - curStartIdx > bestEndIdx - bestStartIdx)
                    {
                        bestStartIdx = curStartIdx;
                        bestEndIdx = curEndIdx;
                    }
                    curStartIdx = -1;
                    curEndIdx = -1;
                }
            }

            if (curStartIdx >= 0 && curEndIdx - curStartIdx > bestEndIdx - bestStartIdx)
            {
                bestStartIdx = curStartIdx;
                bestEndIdx = curEndIdx;
            }

            if (bestStartIdx < 0 || bestEndIdx <= bestStartIdx)
            {
                return false;
            }

            int coreStartY = bestStartIdx * yStep;
            int coreEndY = Math.Min(overlap, bestEndIdx * yStep);
            int coreHeight = coreEndY - coreStartY;

            // Lock 1: Dominant contiguous coverage (>= 160 px and >= 60% of the overlap).
            if (coreHeight < MinCleanCoreHeight || coreHeight * 100 < overlap * 60)
            {
                return false;
            }

            long corePixels = 0;
            long coreMatched = 0;
            long coreTexPixels = 0;
            long coreTexMatched = 0;
            long coreDiff = 0;
            int coreGoodRows = 0;
            int coreTexRows = 0;
            int coreSampledRows = bestEndIdx - bestStartIdx;

            for (int i = bestStartIdx; i < bestEndIdx; i++)
            {
                corePixels += rowSamplesArr[i];
                coreMatched += rowMatchedArr[i];
                coreTexPixels += rowTexArr[i];
                coreTexMatched += rowTexMatchedArr[i];
                coreDiff += rowDiffArr[i];
                if (rowGoodArr[i])
                {
                    coreGoodRows++;
                }
                if (rowTexArr[i] >= 4)
                {
                    coreTexRows++;
                }
            }

            if (corePixels == 0 || coreSampledRows < 16)
            {
                return false;
            }

            double coreOverall = (double)coreMatched / corePixels;
            double coreTexMatch = coreTexPixels > 0 ? (double)coreTexMatched / coreTexPixels : 0.0;
            double coreGoodRatio = (double)coreGoodRows / coreSampledRows;
            double coreMeanDiff = coreDiff / (corePixels * 3.0);

            // Lock 2: Near-exact match with substantial dense texture inside the contiguous core.
            if (coreOverall < 0.97 || coreTexMatch < 0.94 || coreGoodRatio < 0.96
                || coreTexPixels < 120 || coreTexRows < 16)
            {
                return false;
            }

            // Lock 3: The core band itself must have genuinely moved vs dy=0 in both curr's and prev's band coordinates
            // so a static/periodic region can never pass when only an unrelated sub-region changed.
            CandidateMetrics currBandDy0 = EvaluateShift(prev, curr, xLeft, xRight, yTop + coreStartY, yTop + coreEndY, 0);
            if (currBandDy0.OverallMatch >= 0.985 || currBandDy0.TexturedMatch >= 0.85
                || coreTexMatch < currBandDy0.TexturedMatch + 0.15
                || coreMeanDiff + 1.0 >= currBandDy0.MeanDiff * 0.60)
            {
                return false;
            }

            CandidateMetrics prevBandDy0 = EvaluateShift(prev, curr, xLeft, xRight, yTop + dy + coreStartY, yTop + dy + coreEndY, 0);
            if (prevBandDy0.OverallMatch >= 0.985 || prevBandDy0.TexturedMatch >= 0.85
                || coreTexMatch < prevBandDy0.TexturedMatch + 0.15)
            {
                return false;
            }

            coreStartOffset = coreStartY;
            coreEndOffset = coreEndY;
            int estGoodRows = Math.Min(overlap, coreGoodRows * yStep);
            coreMetrics = new CandidateMetrics(dy, overlap, coreOverall, coreTexMatch, coreGoodRatio, coreMeanDiff, coreTexPixels, estGoodRows);
            return true;
        }

        // Drift-immune lower bound on row fade alpha from adjacent-pixel step amplitudes: smooth background drift
        // cancels out in |p[x]-p[x-1]| vs |c[x]-c[x-1]|, so matching high-contrast steps prove alpha >= 0.85 (>64) or 0.75 (>32).
        private static unsafe double ImpliedFadeAlphaFloor(byte* pRow, byte* cRow, int xLeft, int xRight, int xStep)
        {
            int strong64 = 0;
            int strong32 = 0;
            int prevOff = xLeft * 4;
            for (int x = xLeft; x < xRight; x += xStep)
            {
                int off = x * 4;
                if (x > xLeft)
                {
                    int pStep = MaxRgbDiff(pRow + off, pRow + prevOff);
                    int cStep = MaxRgbDiff(cRow + off, cRow + prevOff);
                    int maxStep = pStep >= cStep ? pStep : cStep;
                    int stepDiff = pStep >= cStep ? pStep - cStep : cStep - pStep;
                    if (maxStep > 32 && stepDiff <= MatchDiffTol)
                    {
                        strong32++;
                        if (maxStep > 64)
                        {
                            strong64++;
                        }
                    }
                }

                prevOff = off;
            }

            if (strong64 >= 8)
            {
                return 0.85;
            }

            return strong32 >= 8 ? 0.75 : 0.0;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static unsafe void EvaluateSingleRowNormal(
            byte* pRow, byte* cRow, int xLeft, int xRight, int xStep, int segments, bool allowDrift,
            int* rawDriftPtr, int* driftPtr, byte* edgeFlagsPtr,
            out int rowSamples, out int rowMatched, out int rowTextured, out int rowTexturedMatched, out long rowDiff)
        {
            int prevOff = xLeft * 4;
            rowSamples = 0;
            rowMatched = 0;
            rowTextured = 0;
            rowTexturedMatched = 0;
            rowDiff = 0;
            bool anyRawDrift = false;

            int x = xLeft;
            for (int s = 0; s < segments; s++)
            {
                int sb = 0, sg = 0, sr = 0, sc = 0;
                int segEnd = Math.Min(xRight, x + DriftSegmentSamples * xStep);

                for (; x < segEnd; x += xStep)
                {
                    int off = x * 4;
                    int sdb = pRow[off] - cRow[off];
                    int sdg = pRow[off + 1] - cRow[off + 1];
                    int sdr = pRow[off + 2] - cRow[off + 2];
                    int ab = sdb < 0 ? -sdb : sdb;
                    int ag = sdg < 0 ? -sdg : sdg;
                    int ar = sdr < 0 ? -sdr : sdr;
                    int rawMaxD = ab >= ag ? (ab >= ar ? ab : ar) : (ag >= ar ? ag : ar);

                    bool prevEdge = x > xLeft && MaxRgbDiff(pRow + off, pRow + prevOff) > StaticEdgeTol;
                    bool currEdge = x > xLeft && MaxRgbDiff(cRow + off, cRow + prevOff) > StaticEdgeTol;

                    bool isRawMatch = rawMaxD <= MatchDiffTol;
                    if (isRawMatch) rowMatched++;
                    int rawSum = ab + ag + ar;
                    rowDiff += rawSum > 192 ? 192 : rawSum;

                    if (prevEdge || currEdge)
                    {
                        rowTextured++;
                        if (isRawMatch) rowTexturedMatched++;
                    }

                    if (allowDrift)
                    {
                        // 0 = flat both, 1 = edge both, 2 = one-sided edge matching raw, 3 = one-sided edge mismatching raw
                        edgeFlagsPtr[rowSamples] = (byte)(prevEdge == currEdge ? (prevEdge ? 1 : 0) : (isRawMatch ? 2 : 3));
                        if (x > xLeft && !prevEdge && !currEdge)
                        {
                            sb += sdb;
                            sg += sdg;
                            sr += sdr;
                            sc++;
                        }
                    }

                    rowSamples++;
                    prevOff = off;
                }

                if (allowDrift)
                {
                    int baseS = s * 3;
                    if (sc >= 4)
                    {
                        int db = Math.Clamp(sb / sc, -MaxBackgroundDrift, MaxBackgroundDrift);
                        int dg = Math.Clamp(sg / sc, -MaxBackgroundDrift, MaxBackgroundDrift);
                        int dr = Math.Clamp(sr / sc, -MaxBackgroundDrift, MaxBackgroundDrift);
                        rawDriftPtr[baseS] = db;
                        rawDriftPtr[baseS + 1] = dg;
                        rawDriftPtr[baseS + 2] = dr;
                        if ((db | dg | dr) != 0) anyRawDrift = true;
                    }
                    else
                    {
                        rawDriftPtr[baseS] = 0;
                        rawDriftPtr[baseS + 1] = 0;
                        rawDriftPtr[baseS + 2] = 0;
                    }
                }
            }

            // Only re-score with background drift on rows that actually differ AND have a smooth neighbour-shared tint shift.
            if (allowDrift && rowDiff > 0 && anyRawDrift)
            {
                bool anyDrift = false;
                for (int s = 0; s < segments; s++)
                {
                    int a = Math.Clamp(s - 1, 0, segments - 3);
                    int a0 = a * 3;
                    int mb = Median3(rawDriftPtr[a0], rawDriftPtr[a0 + 3], rawDriftPtr[a0 + 6]);
                    int mg = Median3(rawDriftPtr[a0 + 1], rawDriftPtr[a0 + 4], rawDriftPtr[a0 + 7]);
                    int mr = Median3(rawDriftPtr[a0 + 2], rawDriftPtr[a0 + 5], rawDriftPtr[a0 + 8]);
                    int baseS = s * 3;
                    driftPtr[baseS] = mb;
                    driftPtr[baseS + 1] = mg;
                    driftPtr[baseS + 2] = mr;
                    if ((mb | mg | mr) != 0) anyDrift = true;
                }

                if (anyDrift)
                {
                    rowMatched = 0;
                    rowTexturedMatched = 0;
                    rowDiff = 0;
                    int idx = 0;
                    int x2 = xLeft;

                    for (int s = 0; s < segments; s++)
                    {
                        int baseS = s * 3;
                        int dB = driftPtr[baseS];
                        int dG = driftPtr[baseS + 1];
                        int dR = driftPtr[baseS + 2];
                        int lowB = dB < 0 ? dB : 0, highB = dB > 0 ? dB : 0;
                        int lowG = dG < 0 ? dG : 0, highG = dG > 0 ? dG : 0;
                        int lowR = dR < 0 ? dR : 0, highR = dR > 0 ? dR : 0;
                        int segEnd = Math.Min(xRight, x2 + DriftSegmentSamples * xStep);

                        for (; x2 < segEnd; x2 += xStep, idx++)
                        {
                            int off = x2 * 4;
                            int diffB = pRow[off] - cRow[off];
                            int diffG = pRow[off + 1] - cRow[off + 1];
                            int diffR = pRow[off + 2] - cRow[off + 2];
                            int db = diffB < lowB ? lowB - diffB : (diffB > highB ? diffB - highB : 0);
                            int dg = diffG < lowG ? lowG - diffG : (diffG > highG ? diffG - highG : 0);
                            int dr = diffR < lowR ? lowR - diffR : (diffR > highR ? diffR - highR : 0);
                            int maxD = db >= dg ? (db >= dr ? db : dr) : (dg >= dr ? dg : dr);
                            byte ef = edgeFlagsPtr[idx];

                            // Drift only explains a smooth tint. An edge that is in one frame and not the other is
                            // different content (say a card's border against blank page), so it must match raw.
                            if (ef != 3 && maxD <= MatchDiffTol)
                            {
                                rowMatched++;
                                if (ef != 0) rowTexturedMatched++;
                            }

                            int dSum = db + dg + dr;
                            rowDiff += dSum > 192 ? 192 : dSum;
                        }
                    }
                }
            }
        }

        // Tests whether fadeRow is a linear fade-toward-background version of fullRow with one scalar alpha in [0, 1].
        private static unsafe bool TryScoreFadeRow(
            byte* fullRow, byte* fadeRow, int xLeft, int xRight, int xStep, int segments,
            int edgeDist, double maxAlphaSeenCloserToRim,
            int* bgFullPtr, int* bgFadePtr, byte* segHasBg,
            out double alpha, out double cosine, out int strongContrastPixels,
            out int matched, out int texMatched, out long rowDiff)
        {
            alpha = 0;
            cosine = 0;
            strongContrastPixels = 0;
            matched = 0;
            texMatched = 0;
            rowDiff = 0;

            bool anyBg = false;
            int prevOff = xLeft * 4;
            int x = xLeft;

            // Step 1: Estimate local background color per 32-sample segment from flat pixels whose full/fade diff is within MaxBackgroundDrift.
            for (int s = 0; s < segments; s++)
            {
                int sumFB = 0, sumFG = 0, sumFR = 0;
                int sumDB = 0, sumDG = 0, sumDR = 0;
                int count = 0;
                int segEnd = Math.Min(xRight, x + DriftSegmentSamples * xStep);

                for (; x < segEnd; x += xStep)
                {
                    int off = x * 4;
                    if (x > xLeft
                        && MaxRgbDiff(fullRow + off, fullRow + prevOff) <= StaticEdgeTol
                        && MaxRgbDiff(fadeRow + off, fadeRow + prevOff) <= StaticEdgeTol
                        && MaxRgbDiff(fullRow + off, fadeRow + off) <= MaxBackgroundDrift)
                    {
                        sumFB += fullRow[off];
                        sumFG += fullRow[off + 1];
                        sumFR += fullRow[off + 2];
                        sumDB += fadeRow[off];
                        sumDG += fadeRow[off + 1];
                        sumDR += fadeRow[off + 2];
                        count++;
                    }

                    prevOff = off;
                }

                int baseS = s * 3;
                if (count >= 4)
                {
                    bgFullPtr[baseS] = sumFB / count;
                    bgFullPtr[baseS + 1] = sumFG / count;
                    bgFullPtr[baseS + 2] = sumFR / count;
                    bgFadePtr[baseS] = sumDB / count;
                    bgFadePtr[baseS + 1] = sumDG / count;
                    bgFadePtr[baseS + 2] = sumDR / count;
                    segHasBg[s] = 1;
                    anyBg = true;
                }
                else
                {
                    segHasBg[s] = 0;
                }
            }

            if (!anyBg)
            {
                return false;
            }

            // Fill any dense segment (e.g. an icon or thick badge) from its nearest valid neighbor segment on the same row.
            for (int s = 0; s < segments; s++)
            {
                if (segHasBg[s] != 0)
                {
                    continue;
                }

                int bestNeighbor = -1;
                int bestDist = int.MaxValue;
                for (int n = 0; n < segments; n++)
                {
                    if (segHasBg[n] != 0)
                    {
                        int d = Math.Abs(n - s);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestNeighbor = n;
                        }
                    }
                }

                int dst = s * 3;
                int src = bestNeighbor * 3;
                bgFullPtr[dst] = bgFullPtr[src];
                bgFullPtr[dst + 1] = bgFullPtr[src + 1];
                bgFullPtr[dst + 2] = bgFullPtr[src + 2];
                bgFadePtr[dst] = bgFadePtr[src];
                bgFadePtr[dst + 1] = bgFadePtr[src + 1];
                bgFadePtr[dst + 2] = bgFadePtr[src + 2];
            }

            // Step 2: Fit one row-wide scalar alpha in [0, 1] by least squares over foreground contrast in fullRow,
            // and compute cosine similarity across the union of contrast pixels in fullRow and fadeRow.
            double num = 0;
            double den = 0;
            double unionNum = 0;
            double unionDenFull = 0;
            double unionDenFade = 0;
            int fadeBrightCount = 0;
            int xFit = xLeft;
            for (int s = 0; s < segments; s++)
            {
                int baseS = s * 3;
                int bgFB = bgFullPtr[baseS], bgFG = bgFullPtr[baseS + 1], bgFR = bgFullPtr[baseS + 2];
                int bgDB = bgFadePtr[baseS], bgDG = bgFadePtr[baseS + 1], bgDR = bgFadePtr[baseS + 2];
                int segEnd = Math.Min(xRight, xFit + DriftSegmentSamples * xStep);

                for (; xFit < segEnd; xFit += xStep)
                {
                    int off = xFit * 4;
                    int dfB = fullRow[off] - bgFB;
                    int dfG = fullRow[off + 1] - bgFG;
                    int dfR = fullRow[off + 2] - bgFR;
                    int maxFullC = Math.Max(Math.Abs(dfB), Math.Max(Math.Abs(dfG), Math.Abs(dfR)));

                    int ddB = fadeRow[off] - bgDB;
                    int ddG = fadeRow[off + 1] - bgDG;
                    int ddR = fadeRow[off + 2] - bgDR;
                    int maxFadeC = Math.Max(Math.Abs(ddB), Math.Max(Math.Abs(ddG), Math.Abs(ddR)));

                    if (maxFadeC > FadeMatchDiffTol)
                    {
                        fadeBrightCount++;
                    }

                    if (maxFullC > StaticEdgeTol)
                    {
                        if (maxFullC > 24)
                        {
                            strongContrastPixels++;
                        }

                        num += (double)dfB * ddB + (double)dfG * ddG + (double)dfR * ddR;
                        den += (double)dfB * dfB + (double)dfG * dfG + (double)dfR * dfR;
                    }

                    if (maxFullC > StaticEdgeTol || maxFadeC > StaticEdgeTol)
                    {
                        unionNum += (double)dfB * ddB + (double)dfG * ddG + (double)dfR * ddR;
                        unionDenFull += (double)dfB * dfB + (double)dfG * dfG + (double)dfR * dfR;
                        unionDenFade += (double)ddB * ddB + (double)ddG * ddG + (double)ddR * ddR;
                    }
                }
            }

            if (den <= 0)
            {
                return false;
            }

            alpha = Math.Clamp(num / den, 0.0, 1.0);

            // Distance is anchored to the true overlap edge: a blank row 12+ px inside the edge cannot pass as an
            // alpha=0 fade, nor can alpha collapse after a closer-to-edge row already showed strong visibility.
            if (edgeDist >= 12 && alpha < 0.15)
            {
                return false;
            }

            if (maxAlphaSeenCloserToRim >= 0.35 && alpha < maxAlphaSeenCloserToRim - 0.25)
            {
                return false;
            }

            if (unionDenFull > 0 && unionDenFade > 0)
            {
                cosine = unionNum / Math.Sqrt(unionDenFull * unionDenFade);
            }

            // Any row with alpha >= 0.15 or bright visible contrast in fadeRow must correlate across the union of strokes.
            if ((alpha >= 0.15 || fadeBrightCount >= 3) && cosine < 0.80)
            {
                return false;
            }

            // Step 3: Verify every sampled pixel against clamp(bgFade + alpha * (full - bgFull), 0, 255).
            int samples = 0;
            int rowTex = 0;
            int fadeEdges = 0;
            int fadeEdgesMatched = 0;
            int prevOff3 = xLeft * 4;
            int xEval = xLeft;

            for (int s = 0; s < segments; s++)
            {
                int baseS = s * 3;
                int bgFB = bgFullPtr[baseS], bgFG = bgFullPtr[baseS + 1], bgFR = bgFullPtr[baseS + 2];
                int bgDB = bgFadePtr[baseS], bgDG = bgFadePtr[baseS + 1], bgDR = bgFadePtr[baseS + 2];
                int segEnd = Math.Min(xRight, xEval + DriftSegmentSamples * xStep);

                for (; xEval < segEnd; xEval += xStep)
                {
                    int off = xEval * 4;
                    bool fullEdge = xEval > xLeft && MaxRgbDiff(fullRow + off, fullRow + prevOff3) > StaticEdgeTol;
                    bool fadeEdge = xEval > xLeft && MaxRgbDiff(fadeRow + off, fadeRow + prevOff3) > StaticEdgeTol;

                    int predB = Math.Clamp(bgDB + (int)Math.Round(alpha * (fullRow[off] - bgFB)), 0, 255);
                    int predG = Math.Clamp(bgDG + (int)Math.Round(alpha * (fullRow[off + 1] - bgFG)), 0, 255);
                    int predR = Math.Clamp(bgDR + (int)Math.Round(alpha * (fullRow[off + 2] - bgFR)), 0, 255);
                    int eb = Math.Abs(fadeRow[off] - predB);
                    int eg = Math.Abs(fadeRow[off + 1] - predG);
                    int er = Math.Abs(fadeRow[off + 2] - predR);
                    int maxE = eb >= eg ? (eb >= er ? eb : er) : (eg >= er ? eg : er);

                    bool isMatch = maxE <= FadeMatchDiffTol;
                    if (isMatch)
                    {
                        matched++;
                    }

                    if (fullEdge || fadeEdge)
                    {
                        rowTex++;
                        if (isMatch)
                        {
                            texMatched++;
                        }
                    }

                    if (fadeEdge)
                    {
                        fadeEdges++;
                        if (isMatch)
                        {
                            fadeEdgesMatched++;
                        }
                    }

                    int eSum = eb + eg + er;
                    rowDiff += eSum > 192 ? 192 : eSum;
                    samples++;
                    prevOff3 = off;
                }
            }

            if (samples == 0 || !IsGoodRow(samples, matched))
            {
                return false;
            }

            if (rowTex > 0 && texMatched * 10 < rowTex * 8)
            {
                return false;
            }

            if (fadeEdges > 0 && fadeEdgesMatched * 10 < fadeEdges * 8)
            {
                return false;
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsGoodRow(int samples, int matched)
        {
            return samples > 0 && matched * 10 >= samples * 9;
        }

        // A background that stays put while the page scrolls (a window glow or gradient behind see-through content, as in
        // T3 Code) tints every scrolled pixel a little differently in each frame: a pixel of pure background changes by the
        // background's local drift, a fully opaque text pixel not at all, and anti-aliased edges by something in between.
        // So per short row segment, estimate that drift from the pixels that are flat in both frames, and treat a pixel's
        // difference as matching when it lies between zero and the drift (plus the usual tolerance). With no fixed background
        // the drift is zero and this is the plain per-pixel tolerance check.
        private static int DriftSegmentCount(int xLeft, int xRight, int xStep)
        {
            int samples = (xRight - xLeft + xStep - 1) / xStep;
            return Math.Max(1, (samples + DriftSegmentSamples - 1) / DriftSegmentSamples);
        }

        private static unsafe void EstimateRowDrift(byte* pRow, byte* cRow, int xLeft, int xRight, int xStep, Span<int> drift)
        {
            int segments = drift.Length / 3;
            int sample = 0;
            int prevOff = xLeft * 4;

            for (int s = 0; s < segments; s++)
            {
                int sumB = 0, sumG = 0, sumR = 0, count = 0;
                int end = Math.Min(xRight, xLeft + (s + 1) * DriftSegmentSamples * xStep);

                for (int x = xLeft + sample * xStep; x < end; x += xStep, sample++)
                {
                    int off = x * 4;
                    bool flat = x > xLeft
                        && MaxRgbDiff(pRow + off, pRow + prevOff) <= StaticEdgeTol
                        && MaxRgbDiff(cRow + off, cRow + prevOff) <= StaticEdgeTol;
                    prevOff = off;

                    if (flat)
                    {
                        sumB += pRow[off] - cRow[off];
                        sumG += pRow[off + 1] - cRow[off + 1];
                        sumR += pRow[off + 2] - cRow[off + 2];
                        count++;
                    }
                }

                bool enough = count >= 4;
                drift[s * 3] = enough ? Math.Clamp(sumB / count, -MaxBackgroundDrift, MaxBackgroundDrift) : 0;
                drift[s * 3 + 1] = enough ? Math.Clamp(sumG / count, -MaxBackgroundDrift, MaxBackgroundDrift) : 0;
                drift[s * 3 + 2] = enough ? Math.Clamp(sumR / count, -MaxBackgroundDrift, MaxBackgroundDrift) : 0;
            }

            // A fixed background changes smoothly across the row, so keep only drift that its neighbours share (median of
            // three). That stops a narrow thing that moved, such as a scrollbar thumb over its track, passing as drift.
            if (segments >= 3)
            {
                Span<int> raw = drift.Length <= 96 ? stackalloc int[drift.Length] : new int[drift.Length];
                drift.CopyTo(raw);
                for (int s = 0; s < segments; s++)
                {
                    int a = Math.Clamp(s - 1, 0, segments - 3);
                    for (int ch = 0; ch < 3; ch++)
                    {
                        drift[s * 3 + ch] = Median3(raw[a * 3 + ch], raw[(a + 1) * 3 + ch], raw[(a + 2) * 3 + ch]);
                    }
                }
            }
            else
            {
                drift.Clear();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Median3(int a, int b, int c)
        {
            return Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
        }

        // How far a signed difference falls outside [min(0, drift), max(0, drift)].
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int DriftExcess(int diff, int drift)
        {
            int low = drift < 0 ? drift : 0;
            int high = drift > 0 ? drift : 0;
            return diff < low ? low - diff : (diff > high ? diff - high : 0);
        }

        private static unsafe int ChooseSeamRow(PinnedBgra prev, PinnedBgra curr, int xLeft, int xRight, int dy, int minCutY, int maxCutY, int overlapTopY, int overlapHeight)
        {
            if (maxCutY <= minCutY)
            {
                return minCutY;
            }

            // Exclude a thin right scrollbar strip (scaled up to 36px for 150%-200% DPI) when checking for floating overlays
            // so a moving scrollbar thumb doesn't look like a floating overlay on every row.
            int roiW = xRight - xLeft;
            int scrollbarGuard = roiW > 200 ? Math.Min(36, roiW / 8) : (roiW > 120 ? 20 : 0);
            int checkRight = xRight - scrollbarGuard;
            int checkW = checkRight - xLeft;
            int xStep = Math.Max(1, checkW / 256);
            int searchFloor = Math.Max(minCutY, maxCutY - Math.Min(120, maxCutY - minCutY));
            int topFadeEndY = overlapTopY + Math.Min(MaxFadeEdgeHeight, Math.Max(0, overlapHeight) / 3);
            int driftLen = DriftSegmentCount(xLeft, checkRight, xStep) * 3;
            Span<int> drift = driftLen <= 96 ? stackalloc int[driftLen] : new int[driftLen];

            // Scan the bottom overlap zone [searchFloor, maxCutY) to detect any floating bottom overlay (e.g. a "scroll to bottom" button hovering above the composer).
            // Once scanning upward clears a clean interior band (>= 16 consecutive clean rows) and enters curr's actual top-fade
            // band near overlapTopY (roi.ViewportTop + dy), stop raising highestOverlayRow so tight overlaps do not jump into curr's top fade.
            int highestDriftOverlayRow = -1;
            int highestRawOverlayRow = -1;
            int driftCleanStreak = 0;
            int rawCleanStreak = 0;
            bool stopDriftOverlay = false;
            bool stopRawOverlay = false;
            bool anyRawCleanRow = false;
            int cleanestCutY = maxCutY;
            double cleanestScore = double.NegativeInfinity;

            for (int y = maxCutY - 1; y >= searchFloor; y--)
            {
                int cy = y - dy;
                if (y < 0 || y >= prev.Height || cy < 0 || cy >= curr.Height)
                {
                    continue;
                }

                byte* pRow = prev.RowPtr(y);
                byte* cRow = curr.RowPtr(cy);
                int matched = 0;
                int rawMatched = 0;
                int total = 0;
                int curMismatchRun = 0;
                int maxMismatchRun = 0;
                int curRawMismatchRun = 0;
                int maxRawMismatchRun = 0;
                long diffSum = 0;

                EstimateRowDrift(pRow, cRow, xLeft, checkRight, xStep, drift);

                for (int x = xLeft; x < checkRight; x += xStep)
                {
                    int off = x * 4;
                    int seg = ((x - xLeft) / xStep / DriftSegmentSamples) * 3;
                    int db = DriftExcess(pRow[off] - cRow[off], drift[seg]);
                    int dg = DriftExcess(pRow[off + 1] - cRow[off + 1], drift[seg + 1]);
                    int dr = DriftExcess(pRow[off + 2] - cRow[off + 2], drift[seg + 2]);
                    int maxD = Math.Max(db, Math.Max(dg, dr));

                    if (MaxRgbDiff(pRow + off, cRow + off) <= MatchDiffTol)
                    {
                        rawMatched++;
                        curRawMismatchRun = 0;
                    }
                    else if (++curRawMismatchRun > maxRawMismatchRun)
                    {
                        maxRawMismatchRun = curRawMismatchRun;
                    }

                    if (maxD <= MatchDiffTol)
                    {
                        matched++;
                        curMismatchRun = 0;
                    }
                    else
                    {
                        curMismatchRun++;
                        if (curMismatchRun > maxMismatchRun)
                        {
                            maxMismatchRun = curMismatchRun;
                        }
                    }

                    diffSum += Math.Min(db + dg + dr, 192);
                    total++;
                }

                if (total == 0)
                {
                    continue;
                }

                double ratio = (double)matched / total;
                double meanDiff = diffSum / (total * 3.0);
                bool hasLocalizedOverlay = ratio < 0.985 || (maxMismatchRun >= 3 && maxMismatchRun * xStep >= 16);
                double rawRatio = (double)rawMatched / total;
                bool hasRawOverlay = rawRatio < 0.985 || (maxRawMismatchRun >= 3 && maxRawMismatchRun * xStep >= 16);
                bool inTopFadeBand = y < topFadeEndY;

                if (hasLocalizedOverlay)
                {
                    if (inTopFadeBand && driftCleanStreak >= 16)
                    {
                        stopDriftOverlay = true;
                    }

                    if (!stopDriftOverlay)
                    {
                        highestDriftOverlayRow = y;
                        driftCleanStreak = 0;
                    }
                }
                else
                {
                    driftCleanStreak++;
                }

                if (hasRawOverlay)
                {
                    if (inTopFadeBand && rawCleanStreak >= 16)
                    {
                        stopRawOverlay = true;
                    }

                    if (!stopRawOverlay)
                    {
                        highestRawOverlayRow = y;
                        rawCleanStreak = 0;
                    }
                }
                else
                {
                    anyRawCleanRow = true;
                    rawCleanStreak++;
                }

                double score = ratio - meanDiff / 255.0;
                if (score > cleanestScore)
                {
                    cleanestScore = score;
                    cleanestCutY = y + 1;
                }
            }

            // On a plain-background page (where blank lines match raw), if a tall bottom fade or overlay reaches the top
            // of the 120px seam window, keep scanning upward (up to 240px) until a clean gap clears it. Fixed-background
            // pages have no raw-clean rows in the window and stay on the drift result so seams never climb into top chrome.
            if (anyRawCleanRow && !stopRawOverlay && highestRawOverlayRow >= 0 && highestRawOverlayRow <= searchFloor + 24 && searchFloor > minCutY)
            {
                int extFloor = Math.Max(minCutY, maxCutY - Math.Min(240, maxCutY - minCutY));
                int cleanStreak = rawCleanStreak;

                for (int y = searchFloor - 1; y >= extFloor; y--)
                {
                    int cy = y - dy;
                    if (y < 0 || y >= prev.Height || cy < 0 || cy >= curr.Height)
                    {
                        continue;
                    }

                    byte* pRow = prev.RowPtr(y);
                    byte* cRow = curr.RowPtr(cy);
                    int rawMatched = 0;
                    int total = 0;
                    int curRawMismatchRun = 0;
                    int maxRawMismatchRun = 0;

                    for (int x = xLeft; x < checkRight; x += xStep)
                    {
                        int off = x * 4;
                        if (MaxRgbDiff(pRow + off, cRow + off) <= MatchDiffTol)
                        {
                            rawMatched++;
                            curRawMismatchRun = 0;
                        }
                        else if (++curRawMismatchRun > maxRawMismatchRun)
                        {
                            maxRawMismatchRun = curRawMismatchRun;
                        }

                        total++;
                    }

                    if (total == 0)
                    {
                        continue;
                    }

                    double rawRatio = (double)rawMatched / total;
                    bool hasRawOverlay = rawRatio < 0.985 || (maxRawMismatchRun >= 3 && maxRawMismatchRun * xStep >= 16);
                    if (hasRawOverlay)
                    {
                        if (y < topFadeEndY && cleanStreak >= 16)
                        {
                            break;
                        }

                        highestRawOverlayRow = y;
                        cleanStreak = 0;
                    }
                    else if (++cleanStreak >= 48)
                    {
                        break;
                    }
                }
            }

            // Judge overlays on plain pixel differences, which also catch a full-width fade mask. Only when no row is clean
            // that way (a fixed background tints them all) use the drift-tolerant result instead.
            int highestOverlayRow = anyRawCleanRow ? highestRawOverlayRow : highestDriftOverlayRow;

            if (highestOverlayRow < 0)
            {
                return maxCutY;
            }

            // Place the seam cleanly above any detected floating overlay so the next frame overwrites it with clean scrolled content.
            int aboveOverlay = highestOverlayRow - 2;
            if (aboveOverlay >= minCutY)
            {
                return aboveOverlay;
            }

            if (anyRawCleanRow && highestRawOverlayRow - 1 >= minCutY)
            {
                return highestRawOverlayRow - 1;
            }

            return Math.Clamp(cleanestCutY, minCutY, maxCutY);
        }

        private static Bitmap CreateBgraBitmap(int width, int height)
        {
            Bitmap bitmap = new(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (bitmap.GetPixels() == IntPtr.Zero)
            {
                bitmap.Dispose();
                throw new OutOfMemoryException($"Unable to allocate {width}x{height} scrolling capture bitmap.");
            }

            return bitmap;
        }

        private static Bitmap CopyBgraBitmap(Bitmap source)
        {
            Bitmap copy = CreateBgraBitmap(source.Width, source.Height);
            try
            {
                using SKPixmap srcPix = source.PeekPixels();
                if (srcPix == null || !srcPix.ReadPixels(copy.Info, copy.GetPixels(), copy.RowBytes))
                {
                    throw new InvalidOperationException("Unable to copy scrolling capture frame pixels.");
                }

                copy.NotifyPixelsChanged();
                return copy;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        private static Bitmap ExtractStrip(PinnedBgra src, int startY, int height)
        {
            Bitmap strip = CreateBgraBitmap(src.Width, height);
            try
            {
                using PinnedBgra dst = PinnedBgra.Lock(strip);
                CopyRows(src, startY, dst, 0, height, 0, src.Width);
                strip.NotifyPixelsChanged();
                return strip;
            }
            catch
            {
                strip.Dispose();
                throw;
            }
        }

        private static unsafe void CopyRows(PinnedBgra src, int srcStartY, PinnedBgra dst, int dstStartY, int height, int xLeft, int xRight)
        {
            int copyBytes = (xRight - xLeft) * 4;
            if (copyBytes <= 0 || height <= 0)
            {
                return;
            }

            long xByteOffset = (long)xLeft * 4;
            for (int r = 0; r < height; r++)
            {
                Buffer.MemoryCopy(
                    src.RowPtr(srcStartY + r) + xByteOffset,
                    dst.RowPtr(dstStartY + r) + xByteOffset,
                    copyBytes,
                    copyBytes);
            }
        }

        private static unsafe void CopyRowsWithSidebarFill(
            PinnedBgra src, int srcStartY,
            PinnedBgra dst, int dstStartY,
            int height,
            int paneLeft, int paneRight,
            bool fillLeft, SidebarFill leftFill,
            bool fillRight, SidebarFill rightFill)
        {
            int w = src.Width;
            int paneBytes = (paneRight - paneLeft) * 4;
            long paneByteOffset = (long)paneLeft * 4;

            for (int r = 0; r < height; r++)
            {
                byte* dstRow = dst.RowPtr(dstStartY + r);

                if (fillLeft && paneLeft > 0)
                {
                    FillRowSpan(dstRow, 0, paneLeft, leftFill.BackgroundBgra);
                    if (leftFill.HasBorder1 && paneLeft >= 1)
                    {
                        ((uint*)dstRow)[paneLeft - 1] = leftFill.Border1Bgra;
                    }
                    if (leftFill.HasBorder2 && paneLeft >= 2)
                    {
                        ((uint*)dstRow)[paneLeft - 2] = leftFill.Border2Bgra;
                    }
                }

                if (paneBytes > 0)
                {
                    Buffer.MemoryCopy(
                        src.RowPtr(srcStartY + r) + paneByteOffset,
                        dstRow + paneByteOffset,
                        paneBytes,
                        paneBytes);
                }

                if (fillRight && paneRight < w)
                {
                    FillRowSpan(dstRow, paneRight, w, rightFill.BackgroundBgra);
                    if (rightFill.HasBorder1 && paneRight < w)
                    {
                        ((uint*)dstRow)[paneRight] = rightFill.Border1Bgra;
                    }
                    if (rightFill.HasBorder2 && paneRight + 1 < w)
                    {
                        ((uint*)dstRow)[paneRight + 1] = rightFill.Border2Bgra;
                    }
                }
            }
        }

        private static unsafe void FillRowSpan(byte* row, int xStart, int xEnd, uint bgra)
        {
            uint* ptr = (uint*)row;
            for (int x = xStart; x < xEnd; x++)
            {
                ptr[x] = bgra;
            }
        }

        private static unsafe SidebarFill ComputeSidebarFill(PinnedBgra frame, int xStart, int xEnd, int yTop, int yBottom, bool isLeft)
        {
            int[] counts = new int[4096];
            long[] sumB = new long[4096];
            long[] sumG = new long[4096];
            long[] sumR = new long[4096];

            int bandW = xEnd - xStart;
            int yStep = Math.Max(1, (yBottom - yTop) / 160);

            // Sample the sidebar's outer and inner padding margins (inset past any 2px divider) so card interiors don't dominate over true sidebar background.
            int marginW = Math.Min(12, Math.Max(2, bandW / 8));
            int leftMarginStart = xStart + 2;
            int leftMarginEnd = Math.Min(xEnd - 2, leftMarginStart + marginW);
            int rightMarginEnd = xEnd - 2;
            int rightMarginStart = Math.Max(xStart + 2, rightMarginEnd - marginW);

            void AccumulateRange(int rx0, int rx1)
            {
                for (int y = yTop; y < yBottom; y += yStep)
                {
                    byte* row = frame.RowPtr(y);
                    for (int x = rx0; x < rx1; x++)
                    {
                        int off = x * 4;
                        byte b = row[off];
                        byte g = row[off + 1];
                        byte r = row[off + 2];
                        int key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                        counts[key]++;
                        sumB[key] += b;
                        sumG[key] += g;
                        sumR[key] += r;
                    }
                }
            }

            AccumulateRange(leftMarginStart, leftMarginEnd);
            if (rightMarginStart > leftMarginEnd)
            {
                AccumulateRange(rightMarginStart, rightMarginEnd);
            }

            int bestKey = 0;
            int bestCount = -1;
            for (int i = 0; i < 4096; i++)
            {
                if (counts[i] > bestCount)
                {
                    bestCount = counts[i];
                    bestKey = i;
                }
            }

            uint bgBgra = 0xFF000000u;
            if (bestCount > 0)
            {
                byte avgB = (byte)(sumB[bestKey] / bestCount);
                byte avgG = (byte)(sumG[bestKey] / bestCount);
                byte avgR = (byte)(sumR[bestKey] / bestCount);
                bgBgra = 0xFF000000u | avgB | ((uint)avgG << 8) | ((uint)avgR << 16);
            }

            int border1X = isLeft ? xEnd - 1 : xStart;
            int border2X = isLeft ? xEnd - 2 : xStart + 1;
            bool hasB1 = TryGetConstantColumnColor(frame, border1X, yTop, yBottom, out uint b1Bgra);
            bool hasB2 = TryGetConstantColumnColor(frame, border2X, yTop, yBottom, out uint b2Bgra);

            return new SidebarFill(bgBgra, hasB1, b1Bgra, hasB2, b2Bgra);
        }

        private static unsafe bool TryGetConstantColumnColor(PinnedBgra frame, int x, int yTop, int yBottom, out uint bgra)
        {
            bgra = 0;
            if (x < 0 || x >= frame.Width || yBottom - yTop < 16)
            {
                return false;
            }

            int yStep = Math.Max(1, (yBottom - yTop) / 64);
            byte* refPix = frame.RowPtr((yTop + yBottom) / 2) + x * 4;
            int matched = 0;
            int total = 0;

            for (int y = yTop; y < yBottom; y += yStep)
            {
                byte* pix = frame.RowPtr(y) + x * 4;
                if (MaxRgbDiff(pix, refPix) <= 4)
                {
                    matched++;
                }
                total++;
            }

            if (total > 0 && matched * 10 >= total * 9)
            {
                bgra = 0xFF000000u | refPix[0] | ((uint)refPix[1] << 8) | ((uint)refPix[2] << 16);
                return true;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe int MaxRgbDiff(byte* a, byte* b)
        {
            int db = a[0] - b[0];
            if (db < 0) db = -db;
            int dg = a[1] - b[1];
            if (dg < 0) dg = -dg;
            int dr = a[2] - b[2];
            if (dr < 0) dr = -dr;
            return db >= dg ? (db >= dr ? db : dr) : (dg >= dr ? dg : dr);
        }

        private readonly struct DetectedRoi
        {
            public int ActiveLeft { get; }
            public int ActiveRight { get; }
            public int PaneLeft { get; }
            public int PaneRight { get; }
            public int ViewportTop { get; }
            public int ViewportBottom { get; }
            public bool HasLeftStaticSidebar { get; }
            public bool HasRightStaticSidebar { get; }
            public bool TooSmallToScroll { get; }
            public int ViewportHeight => ViewportBottom - ViewportTop;

            public DetectedRoi(int activeLeft, int activeRight, int paneLeft, int paneRight, int viewportTop, int viewportBottom,
                bool hasLeftStaticSidebar, bool hasRightStaticSidebar, bool tooSmallToScroll)
            {
                ActiveLeft = activeLeft;
                ActiveRight = activeRight;
                PaneLeft = paneLeft;
                PaneRight = paneRight;
                ViewportTop = viewportTop;
                ViewportBottom = viewportBottom;
                HasLeftStaticSidebar = hasLeftStaticSidebar;
                HasRightStaticSidebar = hasRightStaticSidebar;
                TooSmallToScroll = tooSmallToScroll;
            }
        }

        private readonly struct CandidateMetrics
        {
            public int Dy { get; }
            public int OverlapHeight { get; }
            public double OverallMatch { get; }
            public double TexturedMatch { get; }
            public double GoodRowRatio { get; }
            public double MeanDiff { get; }
            public long TexturedPixels { get; }
            public int EstimatedGoodRows { get; }

            public CandidateMetrics(int dy, int overlapHeight, double overallMatch, double texturedMatch, double goodRowRatio,
                double meanDiff, long texturedPixels, int estimatedGoodRows)
            {
                Dy = dy;
                OverlapHeight = overlapHeight;
                OverallMatch = overallMatch;
                TexturedMatch = texturedMatch;
                GoodRowRatio = goodRowRatio;
                MeanDiff = meanDiff;
                TexturedPixels = texturedPixels;
                EstimatedGoodRows = estimatedGoodRows;
            }
        }

        private readonly struct ShiftMatch
        {
            public StitchOutcome Outcome { get; }
            public CandidateMetrics Best { get; }
            public CandidateMetrics Dy0 { get; }
            public string Reason { get; }
            public int CoreStartOffset { get; }
            public int CoreEndOffset { get; }

            public ShiftMatch(StitchOutcome outcome, CandidateMetrics best, CandidateMetrics dy0, string reason,
                int coreStartOffset = 0, int coreEndOffset = 0)
            {
                Outcome = outcome;
                Best = best;
                Dy0 = dy0;
                Reason = reason;
                CoreStartOffset = coreStartOffset;
                CoreEndOffset = coreEndOffset;
            }
        }

        private readonly struct SidebarFill
        {
            public uint BackgroundBgra { get; }
            public bool HasBorder1 { get; }
            public uint Border1Bgra { get; }
            public bool HasBorder2 { get; }
            public uint Border2Bgra { get; }

            public SidebarFill(uint backgroundBgra, bool hasBorder1, uint border1Bgra, bool hasBorder2, uint border2Bgra)
            {
                BackgroundBgra = backgroundBgra;
                HasBorder1 = hasBorder1;
                Border1Bgra = border1Bgra;
                HasBorder2 = hasBorder2;
                Border2Bgra = border2Bgra;
            }
        }

        private unsafe struct PinnedBgra : IDisposable
        {
            private SKPixmap pixmap;
            private Bitmap ownedCopy;
            private Bitmap keepAliveRef;
            public byte* BasePtr;
            public int Width;
            public int Height;
            public long Stride;

            public static PinnedBgra Lock(Bitmap bitmap)
            {
                if (bitmap == null)
                {
                    throw new ArgumentNullException(nameof(bitmap));
                }

                if (bitmap.ColorType == SKColorType.Bgra8888 && bitmap.RowBytes >= bitmap.Width * 4)
                {
                    SKPixmap pix = bitmap.PeekPixels();
                    if (pix != null)
                    {
                        IntPtr ptr = pix.GetPixels();
                        if (ptr != IntPtr.Zero)
                        {
                            return new PinnedBgra
                            {
                                pixmap = pix,
                                ownedCopy = null,
                                keepAliveRef = bitmap,
                                BasePtr = (byte*)ptr,
                                Width = bitmap.Width,
                                Height = bitmap.Height,
                                Stride = pix.RowBytes
                            };
                        }

                        pix.Dispose();
                    }
                }

                Bitmap copy = CopyBgraBitmap(bitmap);
                SKPixmap copyPix = null;
                try
                {
                    copyPix = copy.PeekPixels();
                    if (copyPix == null)
                    {
                        throw new InvalidOperationException("Unable to peek scrolling capture pixel buffer.");
                    }

                    IntPtr copyPtr = copyPix.GetPixels();
                    if (copyPtr == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("Scrolling capture pixel buffer pointer is null.");
                    }

                    return new PinnedBgra
                    {
                        pixmap = copyPix,
                        ownedCopy = copy,
                        keepAliveRef = copy,
                        BasePtr = (byte*)copyPtr,
                        Width = copy.Width,
                        Height = copy.Height,
                        Stride = copyPix.RowBytes
                    };
                }
                catch
                {
                    copyPix?.Dispose();
                    copy.Dispose();
                    throw;
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public byte* RowPtr(int y) => BasePtr + (long)y * Stride;

            public void Dispose()
            {
                pixmap?.Dispose();
                pixmap = null;
                ownedCopy?.Dispose();
                ownedCopy = null;
                GC.KeepAlive(keepAliveRef);
                keepAliveRef = null;
                BasePtr = null;
            }
        }
    }
}