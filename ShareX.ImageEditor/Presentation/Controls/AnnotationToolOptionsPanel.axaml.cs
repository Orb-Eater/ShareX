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

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using ShareX.ImageEditor.Core.Abstractions;

namespace ShareX.ImageEditor.Presentation.Controls;

/// <summary>
/// Lazily constructed tool-options strip hosted inside <see cref="AnnotationToolbar"/> only when a tool with
/// configurable options is shown.
/// </summary>
public partial class AnnotationToolOptionsPanel : UserControl
{
    public event EventHandler<bool>? TextBoldChanged;
    public event EventHandler<bool>? TextItalicChanged;
    public event EventHandler<bool>? ShadowChanged;
    public event EventHandler<bool>? ArrowRoundedCornersChanged;
    public event EventHandler<bool>? FreehandArrowChanged;
    public event EventHandler<bool>? SpeechBalloonTailChanged;
    public event EventHandler<bool>? SpeechBalloonAutoSizeChanged;
    public event EventHandler<bool>? EffectEllipseChanged;

    public AnnotationToolOptionsPanel()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void OnTextBoldClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.TextBold = !toolbar.TextBold;
            TextBoldChanged?.Invoke(this, toolbar.TextBold);
        }
    }

    private void OnTextItalicClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.TextItalic = !toolbar.TextItalic;
            TextItalicChanged?.Invoke(this, toolbar.TextItalic);
        }
    }

    private void OnShadowClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.ShadowEnabled = !toolbar.ShadowEnabled;
            ShadowChanged?.Invoke(this, toolbar.ShadowEnabled);
        }
    }

    private void OnShadowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control)
        {
            return;
        }

        PointerPointProperties properties = e.GetCurrentPoint(control).Properties;
        if (!properties.IsRightButtonPressed)
        {
            return;
        }

        if (this.FindControl<Popup>("ShadowOptionsPopup") is Popup popup)
        {
            popup.IsOpen = true;
            e.Handled = true;
        }
    }

    private void OnArrowRoundedCornersClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.ArrowRoundedCorners = !toolbar.ArrowRoundedCorners;
            ArrowRoundedCornersChanged?.Invoke(this, toolbar.ArrowRoundedCorners);
        }
    }

    private void OnFreehandArrowClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.FreehandArrow = !toolbar.FreehandArrow;
            FreehandArrowChanged?.Invoke(this, toolbar.FreehandArrow);
        }
    }

    private void OnSpeechBalloonTailClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.SpeechBalloonTail = !toolbar.SpeechBalloonTail;
            SpeechBalloonTailChanged?.Invoke(this, toolbar.SpeechBalloonTail);
        }
    }

    private void OnSpeechBalloonAutoSizeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.SpeechBalloonAutoSize = !toolbar.SpeechBalloonAutoSize;
            SpeechBalloonAutoSizeChanged?.Invoke(this, toolbar.SpeechBalloonAutoSize);
        }
    }

    private void OnEffectEllipseClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.EffectEllipse = !toolbar.EffectEllipse;
            EffectEllipseChanged?.Invoke(this, toolbar.EffectEllipse);
        }
    }
}
