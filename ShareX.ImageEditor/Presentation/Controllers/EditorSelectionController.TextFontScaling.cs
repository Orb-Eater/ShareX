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
using Avalonia.Input;
using ShareX.ImageEditor.Core.Annotations;
using ShareX.ImageEditor.Presentation.Controls;
using ShareX.ImageEditor.Presentation.ViewModels;
using SkiaSharp;
using static ShareX.ImageEditor.Presentation.Rendering.AnnotationCoordinateHelper;

namespace ShareX.ImageEditor.Presentation.Controllers;

public partial class EditorSelectionController
{
    /// <summary>
    /// Modifier key that scales a Text annotation's font size while dragging any resize handle.
    /// Shift is already used for aspect-locked box resizing (and 45-degree rotation snapping),
    /// and Ctrl suppresses selection/handles in drawing tools so new shapes can be drawn on top.
    /// </summary>
    internal const KeyModifiers TextFontScaleModifier = KeyModifiers.Alt;

    internal const float MinScaledFontSize = FontSizePickerDropdown.MinimumFontSize;
    internal const float MaxScaledFontSize = FontSizePickerDropdown.MaximumFontSize;

    private bool _isTextFontScaling;
    private bool _didTextFontScaleDuringDrag;
    private Rect _textFontScaleStartRect;
    private Point _textFontScaleStartPoint;
    private float _textFontScaleStartFontSize;
    private bool _textFontScaleWasNaturalSize;

    private TextAnnotation? _textFontScaleUndoAnnotation;
    private SKPoint _textFontScaleUndoStartPoint;
    private SKPoint _textFontScaleUndoEndPoint;
    private float _textFontScaleUndoFontSize;
    private bool _suppressNextAltKeyUp;

    internal bool IsDraggingHandle => _isDraggingHandle;

    internal bool TryConsumeModifierKeyDuringHandleDrag(Key key, bool isKeyUp)
    {
        bool isAltKey = key is Key.LeftAlt or Key.RightAlt;

        if (_isDraggingHandle && _selectedShape is OutlinedTextControl)
        {
            if (isAltKey)
            {
                _suppressNextAltKeyUp = !isKeyUp;
                return true;
            }

            return false;
        }

        if (isKeyUp && _suppressNextAltKeyUp && isAltKey)
        {
            _suppressNextAltKeyUp = false;
            return true;
        }

        if (!isAltKey)
        {
            _suppressNextAltKeyUp = false;
        }

        return false;
    }

    private void BeginTextFontScaleDragTracking(Point startPoint, string? handleTag, bool isAltHeld)
    {
        ResetTextFontScaleDragState();

        if (_selectedShape is not OutlinedTextControl outlinedText
            || outlinedText.Tag is not TextAnnotation textAnnotation
            || string.IsNullOrEmpty(handleTag)
            || handleTag == "Rotate")
        {
            return;
        }

        if (isAltHeld && _textEditorBox != null && ReferenceEquals(_textEditorTarget, outlinedText))
        {
            CommitActiveTextEditors();
            _resizeStartRect = GetLogicalRect(outlinedText);
            RebindDraggedHandle(handleTag);
        }

        CaptureTextFontScaleUndoSnapshot(textAnnotation);

        if (isAltHeld)
        {
            StartTextFontScaleAnchor(textAnnotation, startPoint);
        }
    }

    private void CaptureTextFontScaleUndoSnapshot(TextAnnotation textAnnotation)
    {
        _textFontScaleUndoAnnotation = textAnnotation;
        _textFontScaleUndoStartPoint = textAnnotation.StartPoint;
        _textFontScaleUndoEndPoint = textAnnotation.EndPoint;
        _textFontScaleUndoFontSize = textAnnotation.FontSize;
    }

    private void RebindDraggedHandle(string handleTag)
    {
        foreach (var handle in _selectionHandles)
        {
            if (handle is Avalonia.Controls.Border border
                && string.Equals(border.Tag?.ToString(), handleTag, StringComparison.Ordinal))
            {
                _draggedHandle = border;
                return;
            }
        }
    }

    private void StartTextFontScaleAnchor(TextAnnotation textAnnotation, Point startPoint)
    {
        _isTextFontScaling = true;
        _textFontScaleStartRect = _selectedShape != null ? GetLogicalRect(_selectedShape) : default;
        _textFontScaleStartPoint = startPoint;
        _textFontScaleStartFontSize = textAnnotation.FontSize;
        _textFontScaleWasNaturalSize = textAnnotation.HasNaturalSize();
    }

    private bool TryHandleTextFontScaleResize(Point currentPoint, string handleTag, bool isAltHeld)
    {
        if (_selectedShape is not OutlinedTextControl outlinedText
            || outlinedText.Tag is not TextAnnotation textAnnotation
            || handleTag == "Rotate")
        {
            return false;
        }

        if (!isAltHeld)
        {
            if (_isTextFontScaling)
            {
                _isTextFontScaling = false;
            }

            return false;
        }

        if (_textEditorBox != null && ReferenceEquals(_textEditorTarget, outlinedText))
        {
            bool alreadyResizedBeforeAlt = textAnnotation.StartPoint != _textFontScaleUndoStartPoint
                || textAnnotation.EndPoint != _textFontScaleUndoEndPoint;

            bool textChanged = CommitActiveTextEditors();
            RebindDraggedHandle(handleTag);

            if (!_didTextFontScaleDuringDrag && (textChanged || !alreadyResizedBeforeAlt))
            {
                CaptureTextFontScaleUndoSnapshot(textAnnotation);
            }

            _resizeStartRect = GetLogicalRect(outlinedText);
            _resizeStartPoint = currentPoint;
            _startPoint = currentPoint;
            _isTextFontScaling = false;
        }

        if (!_isTextFontScaling)
        {
            StartTextFontScaleAnchor(textAnnotation, _startPoint);
        }

        float currentFontSize = textAnnotation.FontSize;
        Size MeasureNaturalAt(float candidateFontSize)
        {
            textAnnotation.FontSize = candidateFontSize;
            try
            {
                return OutlinedTextControl.MeasureNaturalSize(textAnnotation);
            }
            finally
            {
                textAnnotation.FontSize = currentFontSize;
            }
        }

        if (!TryComputeScaledTextLayout(
                _textFontScaleStartRect,
                _textFontScaleStartPoint,
                currentPoint,
                handleTag,
                _textFontScaleStartFontSize,
                textAnnotation.RotationAngle,
                textAnnotation.StrokeWidth,
                textAnnotation.HorizontalAlignment,
                _textFontScaleWasNaturalSize,
                MeasureNaturalAt,
                out float scaledFontSize,
                out Rect scaledRect))
        {
            return false;
        }

        textAnnotation.FontSize = scaledFontSize;
        textAnnotation.SetStoredRect(scaledRect.Left, scaledRect.Top, scaledRect.Width, scaledRect.Height);
        textAnnotation.UpdateVisual(outlinedText);

        if (_view.DataContext is MainViewModel vm)
        {
            if (!vm.ToolbarShowsAnnotation(textAnnotation))
            {
                // Another tool is active (Step, say): its toolbar size stays, and a changed size is saved as the Text default.
                if (Math.Abs(scaledFontSize - currentFontSize) > 0.001f)
                {
                    vm.Options.TextFontSize = scaledFontSize;
                }
            }
            else if (Math.Abs(vm.FontSize - scaledFontSize) > 0.001f)
            {
                vm.FontSize = scaledFontSize;
            }
        }

        _didTextFontScaleDuringDrag = true;
        _startPoint = currentPoint;
        _resizeStartRect = GetLogicalRect(outlinedText);
        _resizeStartPoint = currentPoint;
        UpdateSelectionHandles();
        return true;
    }

    internal static bool TryComputeScaledTextLayout(
        Rect startRect,
        Point startPointer,
        Point currentPointer,
        string handleTag,
        float startFontSize,
        double rotationAngle,
        double strokeWidth,
        TextHorizontalAlignment alignment,
        bool wasNaturalSize,
        Func<float, Size> measureNaturalSize,
        out float scaledFontSize,
        out Rect scaledRect)
    {
        scaledFontSize = startFontSize;
        scaledRect = startRect;

        if (!SelectionResizeNode.TryGetDirection(handleTag, out int h, out int v)
            || startRect.Width <= 0
            || startRect.Height <= 0
            || !float.IsFinite(startFontSize)
            || startFontSize <= 0)
        {
            return false;
        }

        Point origin = default;
        Point startLocalCenter = UnrotatePoint(startRect.Center, origin, rotationAngle);
        Point startLocalPointer = UnrotatePoint(startPointer, origin, rotationAngle);
        Point currentLocalPointer = UnrotatePoint(currentPointer, origin, rotationAngle);

        double localDeltaX = currentLocalPointer.X - startLocalPointer.X;
        double localDeltaY = currentLocalPointer.Y - startLocalPointer.Y;
        double desiredWidth = startRect.Width + (localDeltaX * h);
        double desiredHeight = startRect.Height + (localDeltaY * v);

        // Scale the text content area while keeping fixed box padding + stroke width constant so
        // shrinking does not squeeze the inner text width faster than the glyphs and cause spurious wrapping.
        double inset = (OutlinedTextControl.TextPadding + Math.Max(0, strokeWidth)) * 2.0;
        bool useContentScale = startRect.Width > inset + 1.0 && startRect.Height > inset + 1.0;

        double scaleX = h != 0
            ? (useContentScale ? (desiredWidth - inset) / (startRect.Width - inset) : desiredWidth / startRect.Width)
            : 0;
        double scaleY = v != 0
            ? (useContentScale ? (desiredHeight - inset) / (startRect.Height - inset) : desiredHeight / startRect.Height)
            : 0;

        double rawScale = (h != 0 && v != 0)
            ? Math.Min(scaleX, scaleY)
            : (h != 0 ? scaleX : scaleY);

        if (!double.IsFinite(rawScale))
        {
            rawScale = 1.0;
        }

        double rawFontSize = startFontSize * rawScale;
        float clampedFontSize = (float)Math.Clamp(rawFontSize, MinScaledFontSize, MaxScaledFontSize);
        scaledFontSize = Math.Clamp(
            MathF.Round(clampedFontSize, 1, MidpointRounding.AwayFromZero),
            MinScaledFontSize,
            MaxScaledFontSize);

        const double minBoxSize = 10.0;
        double appliedScale = scaledFontSize / startFontSize;
        double newWidth;
        double newHeight;

        if (wasNaturalSize)
        {
            Size naturalSize = measureNaturalSize(scaledFontSize);
            if (naturalSize.Width > 0 && naturalSize.Height > 0)
            {
                double wholeWidth = Math.Ceiling(naturalSize.Width);
                if (alignment == TextHorizontalAlignment.Center && wholeWidth % 2 != 0)
                {
                    wholeWidth += 1;
                }

                newWidth = Math.Max(minBoxSize, wholeWidth);
                newHeight = Math.Max(minBoxSize, Math.Ceiling(naturalSize.Height));
            }
            else
            {
                newWidth = Math.Max(minBoxSize, useContentScale ? inset + ((startRect.Width - inset) * appliedScale) : startRect.Width * appliedScale);
                newHeight = Math.Max(minBoxSize, useContentScale ? inset + ((startRect.Height - inset) * appliedScale) : startRect.Height * appliedScale);
            }
        }
        else
        {
            newWidth = Math.Max(minBoxSize, useContentScale ? inset + ((startRect.Width - inset) * appliedScale) : startRect.Width * appliedScale);
            newHeight = Math.Max(minBoxSize, useContentScale ? inset + ((startRect.Height - inset) * appliedScale) : startRect.Height * appliedScale);
        }

        double anchorLocalX = startLocalCenter.X - (h * startRect.Width / 2.0);
        double anchorLocalY = startLocalCenter.Y - (v * startRect.Height / 2.0);
        double newLocalCenterX = anchorLocalX + (h * newWidth / 2.0);
        double newLocalCenterY = anchorLocalY + (v * newHeight / 2.0);

        Point newWorldCenter = RotatePoint(new Point(newLocalCenterX, newLocalCenterY), origin, rotationAngle);
        scaledRect = new Rect(
            newWorldCenter.X - (newWidth / 2.0),
            newWorldCenter.Y - (newHeight / 2.0),
            newWidth,
            newHeight);

        return true;
    }

    private void CommitTextFontScaleHistoryIfNeeded()
    {
        if (!_didTextFontScaleDuringDrag || _textFontScaleUndoAnnotation is not { } textAnnotation)
        {
            return;
        }

        _didTextFontScaleDuringDrag = false;

        SKPoint preStart = _textFontScaleUndoStartPoint;
        SKPoint preEnd = _textFontScaleUndoEndPoint;
        float preFontSize = _textFontScaleUndoFontSize;

        SKPoint postStart = textAnnotation.StartPoint;
        SKPoint postEnd = textAnnotation.EndPoint;
        float postFontSize = textAnnotation.FontSize;

        bool changed = Math.Abs(postFontSize - preFontSize) > 0.001f
            || postStart != preStart
            || postEnd != preEnd;

        if (!changed)
        {
            return;
        }

        _view.EditorCore.RecordAnnotationStateChange(
            textAnnotation,
            restoreBefore: () =>
            {
                textAnnotation.StartPoint = preStart;
                textAnnotation.EndPoint = preEnd;
                textAnnotation.FontSize = preFontSize;
            },
            reapplyAfter: () =>
            {
                textAnnotation.StartPoint = postStart;
                textAnnotation.EndPoint = postEnd;
                textAnnotation.FontSize = postFontSize;
            });
    }

    internal void DiscardPendingDragState()
    {
        ResetTextFontScaleDragState();
    }

    private void ResetTextFontScaleDragState(bool suppressNextAltKeyUp = false)
    {
        _isTextFontScaling = false;
        _didTextFontScaleDuringDrag = false;
        _textFontScaleStartRect = default;
        _textFontScaleStartPoint = default;
        _textFontScaleStartFontSize = 0;
        _textFontScaleWasNaturalSize = false;
        _textFontScaleUndoAnnotation = null;
        _textFontScaleUndoStartPoint = default;
        _textFontScaleUndoEndPoint = default;
        _textFontScaleUndoFontSize = 0;
        _suppressNextAltKeyUp = suppressNextAltKeyUp;
    }
}
