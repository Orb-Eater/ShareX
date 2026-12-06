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
using Avalonia.Input;
using Avalonia.Media;
using ShareX.ImageEditor.Core.Annotations;
using ShareX.ImageEditor.Presentation.Controls;
using ShareX.ImageEditor.Presentation.Helpers;
using ShareX.ImageEditor.Presentation.Rendering;
using ShareX.ImageEditor.Presentation.ViewModels;
using ShareX.ImageEditor.Presentation.Views;
using SkiaSharp;
using static ShareX.ImageEditor.Presentation.Rendering.AnnotationCoordinateHelper;

namespace ShareX.ImageEditor.Presentation.Controllers;

public partial class EditorSelectionController
{
    private TextBox? _balloonTextEditor;
    private Func<bool>? _commitActiveBalloonEditor;
    private Action? _dismissActiveBalloonEditor;

    // The box a finished text is being edited in (ShowTextEditor), and that text's control.
    private TextBox? _textEditorBox;
    private OutlinedTextControl? _textEditorTarget;
    private Func<bool>? _commitActiveTextEditor;
    private Action? _dismissActiveTextEditor;

    /// <summary>
    /// Commits any open inline text or speech-balloon editor synchronously (same as finishing via LostFocus).
    /// Returns true if at least one of them changed its text.
    /// </summary>
    public bool CommitActiveTextEditors()
    {
        bool changedText = false;

        if (_commitActiveTextEditor is { } commitText && commitText())
        {
            changedText = true;
        }

        if (_commitActiveBalloonEditor is { } commitBalloon && commitBalloon())
        {
            changedText = true;
        }

        return changedText;
    }

    /// <summary>
    /// Removes any open inline text or speech-balloon editor without running commit callbacks,
    /// used when resetting a reusable embedded workspace between sessions.
    /// </summary>
    public void DismissActiveTextEditors()
    {
        _dismissActiveTextEditor?.Invoke();
        _dismissActiveBalloonEditor?.Invoke();
    }

    /// <summary>
    /// The rectangle the selection handles go on: the edit box while the selected text is being edited (it follows
    /// the text as it is typed), otherwise the shape's own rectangle.
    /// </summary>
    private Rect GetSelectionRect(Control shape)
    {
        if (_textEditorBox != null && ReferenceEquals(shape, _textEditorTarget))
        {
            Rect editorBounds = _textEditorBox.Bounds;
            if (editorBounds.Width > 0 && editorBounds.Height > 0)
            {
                return new Rect(
                    Canvas.GetLeft(_textEditorBox) - EditorView.OverlayCanvasBleed,
                    Canvas.GetTop(_textEditorBox) - EditorView.OverlayCanvasBleed,
                    editorBounds.Width,
                    editorBounds.Height);
            }
        }

        return GetLogicalRect(shape);
    }

    private void ShowSpeechBalloonTextEditor(SpeechBalloonControl balloonControl)
    {
        if (_view.IsWorkspaceDisposed || balloonControl.Annotation == null) return;

        // Use OverlayCanvas to ensure TextBox is on top of everything
        var overlay = _view.FindControl<Canvas>("OverlayCanvas");
        if (overlay == null) return;

        if (_balloonTextEditor != null)
        {
            _dismissActiveBalloonEditor?.Invoke();
        }

        var annotation = balloonControl.Annotation;
        var balloonRect = GetLogicalRect(balloonControl);
        var balloonLeft = balloonRect.Left;
        var balloonTop = balloonRect.Top;
        var balloonWidth = balloonRect.Width;
        var balloonHeight = balloonRect.Height;

        // Check if balloon is too small (e.g. user just clicked without dragging).
        // An auto-sized balloon keeps its size until its text changes, then fits the text.
        if (!annotation.AutoSize && (balloonWidth < 50 || balloonHeight < 30))
        {
            balloonWidth = Math.Max(balloonWidth, 200);
            balloonHeight = Math.Max(balloonHeight, 100);

            SKRect previousBounds = annotation.GetBounds();

            annotation.EndPoint = new SKPoint(
                annotation.StartPoint.X + (float)balloonWidth,
                annotation.StartPoint.Y + (float)balloonHeight
            );

            // Keep a placed tail fixed on the canvas and move a default tail with the body
            annotation.ResizeTail(previousBounds, annotation.GetBounds());

            // Fix Tail Point if it was at 0,0 or default
            if (!annotation.TailPointPlaced && annotation.TailEnabled &&
                (!annotation.HasTailPoint ||
                (Math.Abs(annotation.TailPoint.X - annotation.StartPoint.X) < 1 && Math.Abs(annotation.TailPoint.Y - annotation.StartPoint.Y) < 1)))
            {
                annotation.SetTailPoint(annotation.GetDefaultTailPoint());
            }

            AnnotationVisualFactory.UpdateVisualControl(
                balloonControl,
                annotation,
                AnnotationVisualMode.Persisted,
                _view.EditorCore.CanvasSize.Width,
                _view.EditorCore.CanvasSize.Height);
            UpdateSelectionHandles();
        }

        var textBox = annotation.CreateTextEditor();

        // Keep the editor above annotation visuals and selection handles.
        textBox.SetValue(Panel.ZIndexProperty, 9999);
        ApplySpeechBalloonTextEditorLayout(textBox, annotation, balloonLeft, balloonTop, balloonWidth, balloonHeight);

        string originalText = annotation.Text ?? string.Empty;
        bool completed = false;
        EventHandler<FocusChangedEventArgs>? lostFocusHandler = null;
        EventHandler<TextChangedEventArgs>? textChangedHandler = null;

        // TextChanged is also raised for the initial text, which must not undo a size drawn or set by hand.
        string? fittedText = textBox.Text;

        // Returns true when the balloon's text changed.
        bool CompleteEditing()
        {
            if (completed) return false;
            completed = true;

            if (lostFocusHandler != null) textBox.LostFocus -= lostFocusHandler;
            if (textChangedHandler != null) textBox.TextChanged -= textChangedHandler;

            string updatedText = textBox.Text ?? string.Empty;
            bool textChanged = !string.Equals(originalText, updatedText, StringComparison.Ordinal);

            if (annotation.AutoSize && updatedText != fittedText)
            {
                fittedText = updatedText;
                FitSpeechBalloonToText(balloonControl, updatedText);
            }

            annotation.Text = updatedText;
            balloonControl.InvalidateVisual();
            (textBox.Parent as Panel)?.Children.Remove(textBox); // Remove from OverlayCanvas
            if (ReferenceEquals(_balloonTextEditor, textBox))
            {
                _balloonTextEditor = null;
                _commitActiveBalloonEditor = null;
                _dismissActiveBalloonEditor = null;
            }

            if (textChanged && _view.DataContext is MainViewModel vm)
            {
                vm.IsDirty = true;
                _view.NotifyAnnotationTextEdited(vm);
            }

            _view.ScheduleAutoExpandCanvas(annotation);
            return textChanged;
        }

        lostFocusHandler = (s, args) => CompleteEditing();

        textChangedHandler = (s, args) =>
        {
            if (annotation.AutoSize && ReferenceEquals(_balloonTextEditor, textBox) && textBox.Text != fittedText)
            {
                fittedText = textBox.Text;
                FitSpeechBalloonToText(balloonControl, textBox.Text);
            }
        };

        textBox.LostFocus += lostFocusHandler;
        textBox.TextChanged += textChangedHandler;

        _commitActiveBalloonEditor = CompleteEditing;
        _dismissActiveBalloonEditor = () =>
        {
            if (completed) return;
            completed = true;
            if (lostFocusHandler != null) textBox.LostFocus -= lostFocusHandler;
            if (textChangedHandler != null) textBox.TextChanged -= textChangedHandler;
            (textBox.Parent as Panel)?.Children.Remove(textBox);
            if (ReferenceEquals(_balloonTextEditor, textBox))
            {
                _balloonTextEditor = null;
                _commitActiveBalloonEditor = null;
                _dismissActiveBalloonEditor = null;
            }
        };

        AnnotationTextEditorHelper.AttachKeyHandlers(textBox, () => _view.Focus());

        overlay.Children.Add(textBox); // Add to OverlayCanvas
        _balloonTextEditor = textBox;
        textBox.Focus();
        textBox.CaretIndex = textBox.Text?.Length ?? 0; // Place caret at end
    }

    /// <summary>
    /// Fits the selected speech balloon to its text, or to the text being typed when its editor is open.
    /// </summary>
    public void FitSelectedSpeechBalloonToText()
    {
        if (_selectedShape is not SpeechBalloonControl { Annotation: SpeechBalloonAnnotation annotation } balloonControl) return;

        FitSpeechBalloonToText(balloonControl, _balloonTextEditor != null ? _balloonTextEditor.Text : annotation.Text);
    }

    private void FitSpeechBalloonToText(SpeechBalloonControl balloonControl, string? text)
    {
        if (balloonControl.Annotation is not SpeechBalloonAnnotation annotation) return;

        annotation.FitToText(text);

        AnnotationVisualFactory.UpdateVisualControl(
            balloonControl,
            annotation,
            AnnotationVisualMode.Persisted,
            _view.EditorCore.CanvasSize.Width,
            _view.EditorCore.CanvasSize.Height);
        balloonControl.InvalidateVisual();

        if (_balloonTextEditor != null && ReferenceEquals(_selectedShape, balloonControl))
        {
            var bodyBounds = annotation.GetBounds();
            ApplySpeechBalloonTextEditorLayout(_balloonTextEditor, annotation, bodyBounds.Left, bodyBounds.Top, bodyBounds.Width, bodyBounds.Height);
        }

        if (ReferenceEquals(_selectedShape, balloonControl))
        {
            UpdateSelectionHandles();
        }
    }

    public void UpdateActiveTextEditorProperties()
    {
        if (_balloonTextEditor == null || _selectedShape is not SpeechBalloonControl balloonControl) return;
        if (balloonControl.Annotation is not SpeechBalloonAnnotation annotation) return;

        annotation.UpdateTextEditorAppearance(_balloonTextEditor);

        var bodyBounds = annotation.GetBounds();
        ApplySpeechBalloonTextEditorLayout(
            _balloonTextEditor,
            annotation,
            bodyBounds.Left,
            bodyBounds.Top,
            bodyBounds.Width,
            bodyBounds.Height);
    }

    private static void ApplySpeechBalloonTextEditorLayout(TextBox textBox, SpeechBalloonAnnotation annotation, double left, double top, double width, double height)
    {
        Canvas.SetLeft(textBox, ToOverlayCoordinate(left));
        Canvas.SetTop(textBox, ToOverlayCoordinate(top));
        textBox.Width = width;
        textBox.Height = height;

        if (annotation.RotationAngle != 0)
        {
            textBox.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
            textBox.RenderTransform = new RotateTransform(annotation.RotationAngle);
        }
        else
        {
            textBox.RenderTransform = null;
        }
    }

    private void ShowTextEditor(OutlinedTextControl textControl)
    {
        if (_view.IsWorkspaceDisposed || textControl.Annotation is not TextAnnotation annotation) return;

        var overlay = _view.FindControl<Canvas>("OverlayCanvas");
        if (overlay == null) return;

        _dismissActiveTextEditor?.Invoke();

        // Hide the original control while editing
        textControl.IsVisible = false;

        var textBox = annotation.CreateTextEditor();

        var annotationBounds = annotation.GetBounds();
        Canvas.SetLeft(textBox, ToOverlayCoordinate(annotationBounds.Left));
        Canvas.SetTop(textBox, ToOverlayCoordinate(annotationBounds.Top));
        // The box follows the text while it is typed, and the rectangle is fitted to it afterwards.
        annotation.SizeTextEditor(textBox);
        _view.KeepInsideImage(textBox);

        // The text stays selected while it is edited: its handles go on the edit box and move when it grows or
        // shrinks. Before, they stayed on the rectangle the text had when it was opened.
        _textEditorBox = textBox;
        _textEditorTarget = textControl;

        // After the layout pass, not on the Bounds change itself: that is raised while the overlay is still arranging
        // its children, and the handles are children of the overlay too ("Collection was modified").
        Rect lastEditorRect = default;

        void OnTextEditorLayoutUpdated(object? s, EventArgs args)
        {
            Rect editorRect = new(Canvas.GetLeft(textBox), Canvas.GetTop(textBox), textBox.Bounds.Width, textBox.Bounds.Height);
            if (editorRect == lastEditorRect || !ReferenceEquals(_selectedShape, textControl))
            {
                return;
            }

            lastEditorRect = editorRect;
            MoveTextEditorHandles(textControl, annotation);
        }

        textBox.LayoutUpdated += OnTextEditorLayoutUpdated;

        string originalText = annotation.Text ?? string.Empty;
        bool completed = false;
        EventHandler<FocusChangedEventArgs>? lostFocusHandler = null;

        // Returns true when the text changed.
        bool CompleteEditing()
        {
            if (completed) return false;
            completed = true;

            if (lostFocusHandler != null) textBox.LostFocus -= lostFocusHandler;
            textBox.LayoutUpdated -= OnTextEditorLayoutUpdated;
            if (ReferenceEquals(_textEditorBox, textBox))
            {
                _textEditorBox = null;
                _textEditorTarget = null;
                _commitActiveTextEditor = null;
                _dismissActiveTextEditor = null;
            }

            string updatedText = textBox.Text ?? string.Empty;
            bool textChanged = !string.Equals(originalText, updatedText, StringComparison.Ordinal);

            // The text, and a rectangle that holds all of it: a resized one keeps its width (the lines wrap
            // inside it) and grows downwards, one that was never resized takes the text's own size.
            annotation.SetEditedText(textBox);

            // Remove from overlay
            overlay.Children.Remove(textBox);

            textControl.IsVisible = true;
            annotation.UpdateVisual(textControl);

            if (textChanged && _view.DataContext is MainViewModel vm)
            {
                vm.IsDirty = true;
                _view.NotifyAnnotationTextEdited(vm);
            }

            // Fire RequestUpdateEffect to save new state if needed
            RequestUpdateEffect?.Invoke(textControl);

            UpdateSelectionHandles();
            UpdateHoverOutline();

            _view.ScheduleAutoExpandCanvas(annotation);
            return textChanged;
        }

        lostFocusHandler = (s, args) => CompleteEditing();

        _commitActiveTextEditor = CompleteEditing;
        _dismissActiveTextEditor = () =>
        {
            if (completed) return;
            completed = true;
            if (lostFocusHandler != null) textBox.LostFocus -= lostFocusHandler;
            textBox.LayoutUpdated -= OnTextEditorLayoutUpdated;
            overlay.Children.Remove(textBox);
            textControl.IsVisible = true;
            if (ReferenceEquals(_textEditorBox, textBox))
            {
                _textEditorBox = null;
                _textEditorTarget = null;
                _commitActiveTextEditor = null;
                _dismissActiveTextEditor = null;
            }
        };

        textBox.LostFocus += lostFocusHandler;
        AnnotationTextEditorHelper.AttachKeyHandlers(textBox, () => _view.Focus());

        overlay.Children.Add(textBox);
        textBox.Focus();
        textBox.CaretIndex = textBox.Text?.Length ?? 0;
        textBox.SelectionStart = textBox.CaretIndex;
        textBox.SelectionEnd = textBox.CaretIndex;
    }

    private void MoveTextEditorHandles(OutlinedTextControl target, TextAnnotation annotation)
    {
        if (_selectionHandles.Count == 0 || ShouldSuppressSelectionHandles())
        {
            UpdateSelectionHandles();
            return;
        }

        // Typing changes the rectangle, not the set of resize nodes. Keep the same visuals attached.
        Rect rect = GetSelectionRect(target);
        Point Turn(Point p) => RotatePoint(p, rect.Center, annotation.RotationAngle);
        Point rotate = Turn(new Point(rect.Center.X, rect.Top - 30));
        foreach (Control handle in _selectionHandles)
        {
            if (handle is global::Avalonia.Controls.Shapes.Line line)
            {
                line.StartPoint = ToOverlayPoint(Turn(SelectionResizeNode.GetPosition(rect, SelectionResizeNodeKind.TopCenter)));
                line.EndPoint = ToOverlayPoint(rotate);
            }
            else if (handle.Tag is string tag && tag == "Rotate")
            {
                SelectionResizeNode.SetPosition(handle, rotate, EditorView.OverlayCanvasBleed);
            }
            else if (SelectionResizeNode.TryGetKind(handle.Tag, out var node))
            {
                SelectionResizeNode.SetPosition(handle, Turn(SelectionResizeNode.GetPosition(rect, node)), EditorView.OverlayCanvasBleed);
            }
        }
        UpdateHoverOutline();
    }
}
