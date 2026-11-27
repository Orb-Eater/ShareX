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
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShareX.ImageEditor.Core.Abstractions;
using ShareX.ImageEditor.Core.Annotations;
using ShareX.ImageEditor.Presentation.ViewModels;
using System.ComponentModel;

namespace ShareX.ImageEditor.Presentation.Controls;

public partial class AnnotationToolbar : UserControl
{
    public static readonly StyledProperty<bool> ShowEditingActionsProperty =
        AvaloniaProperty.Register<AnnotationToolbar, bool>(nameof(ShowEditingActions), true);

    public static readonly StyledProperty<bool> ShowToolOptionsProperty =
        AvaloniaProperty.Register<AnnotationToolbar, bool>(nameof(ShowToolOptions), true);

    public static readonly StyledProperty<Thickness> MainToolbarBorderThicknessProperty =
        AvaloniaProperty.Register<AnnotationToolbar, Thickness>(nameof(MainToolbarBorderThickness), new Thickness(1));

    public static readonly StyledProperty<CornerRadius> MainToolbarCornerRadiusProperty =
        AvaloniaProperty.Register<AnnotationToolbar, CornerRadius>(nameof(MainToolbarCornerRadius), new CornerRadius(0, 0, 4, 4));

    public static readonly StyledProperty<bool> IsCompactProperty =
        AvaloniaProperty.Register<AnnotationToolbar, bool>(nameof(IsCompact));

    public static readonly StyledProperty<bool> InlineToolOptionsProperty =
        AvaloniaProperty.Register<AnnotationToolbar, bool>(nameof(InlineToolOptions));

    private IAnnotationToolbarAdapter? _toolbarAdapter;
    private ContentControl _mainToolbarLeadingContentHost = null!;
    // Room the single row needs beyond its contents: the separator before the tool options and the toolbar padding.
    private const double InlineToolOptionsExtraWidth = 12;
    // Moving back to a single row needs this much spare room, so a toolbar right at the limit does not flip back and forth.
    private const double InlineToolOptionsHysteresis = 8;

    private readonly StackPanel _mainToolbarRow;
    private readonly Panel _inlineToolOptionsArea;
    private readonly ContentControl _inlineToolOptionsHost;
    private readonly ScrollViewer _toolOptionsScrollViewer;
    private AnnotationToolOptionsPanel? _toolOptionsPanel;
    private readonly ContentControl _toolOptionsOverflowHost;
    private readonly Popup _toolOptionsOverflowPopup;
    private bool _inlineToolOptionsFit = true;

    public event EventHandler<IBrush>? ColorChanged;
    public event EventHandler<IBrush>? FillColorChanged;
    public event EventHandler<IBrush>? TextColorChanged;
    public event EventHandler<int>? WidthChanged;
    public event EventHandler<BorderStyle>? BorderStyleChanged;
    public event EventHandler<int>? CornerRadiusChanged;
    public event EventHandler<float>? FontSizeChanged;
    public event EventHandler<string>? FontFamilyChanged;
    public event EventHandler<ArrowStyle>? ArrowStyleChanged;
    public event EventHandler<CursorType>? CursorTypeChanged;
    public event EventHandler<float>? StrengthChanged;
    public event EventHandler<float>? SpotlightBlurChanged;
    public event EventHandler<bool>? TextBoldChanged;
    public event EventHandler<bool>? TextItalicChanged;
    public event EventHandler<bool>? ShadowChanged;
    public event EventHandler? ShadowSettingsChanged;
    public event EventHandler<bool>? ArrowRoundedCornersChanged;
    public event EventHandler<bool>? FreehandArrowChanged;
    public event EventHandler<bool>? SpeechBalloonTailChanged;
    public event EventHandler<bool>? SpeechBalloonAutoSizeChanged;
    public event EventHandler<bool>? EffectEllipseChanged;
    public event EventHandler<Control>? FavoriteEffectsMenuRequested;

    public AnnotationToolbar()
    {
        InitializeComponent();
        _mainToolbarLeadingContentHost = this.FindControl<ContentControl>("MainToolbarLeadingContentHost")!;
        _mainToolbarRow = this.FindControl<StackPanel>("MainToolbarRow")!;
        _inlineToolOptionsArea = this.FindControl<Panel>("InlineToolOptionsArea")!;
        _inlineToolOptionsHost = this.FindControl<ContentControl>("InlineToolOptionsHost")!;
        _toolOptionsScrollViewer = this.FindControl<ScrollViewer>("ToolOptionsScrollViewer")!;
        _toolOptionsOverflowHost = this.FindControl<ContentControl>("ToolOptionsOverflowHost")!;
        _toolOptionsOverflowPopup = this.FindControl<Popup>("ToolOptionsOverflowPopup")!;
        LayoutUpdated += OnLayoutUpdated;
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    internal bool HasRealizedToolOptionsPanel => _toolOptionsPanel != null;

    public bool ShowEditingActions
    {
        get => GetValue(ShowEditingActionsProperty);
        set => SetValue(ShowEditingActionsProperty, value);
    }

    public bool ShowToolOptions
    {
        get => GetValue(ShowToolOptionsProperty);
        set => SetValue(ShowToolOptionsProperty, value);
    }

    public Thickness MainToolbarBorderThickness
    {
        get => GetValue(MainToolbarBorderThicknessProperty);
        set => SetValue(MainToolbarBorderThicknessProperty, value);
    }

    public CornerRadius MainToolbarCornerRadius
    {
        get => GetValue(MainToolbarCornerRadiusProperty);
        set => SetValue(MainToolbarCornerRadiusProperty, value);
    }

    /// <summary>
    /// Uses the dense layout of the ShareX 21 region capture toolbar:
    /// small flat buttons, square corners and tight spacing.
    /// </summary>
    public bool IsCompact
    {
        get => GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    /// <summary>
    /// Shows the tool options at the end of the main toolbar row instead of in a second row below it,
    /// like the single toolbar strip of the ShareX 21 image editor. When they do not fit, a button at the
    /// end of the row opens them in a popup, so the toolbar stays one row high.
    /// </summary>
    public bool InlineToolOptions
    {
        get => GetValue(InlineToolOptionsProperty);
        set => SetValue(InlineToolOptionsProperty, value);
    }

    public Control? MainToolbarLeadingContent
    {
        get => _mainToolbarLeadingContentHost.Content as Control;
        set
        {
            _mainToolbarLeadingContentHost.Content = value;
            _mainToolbarLeadingContentHost.IsVisible = value != null;
        }
    }

    public void OpenFileMenu()
    {
        Button? fileButton = this.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(button => button.DataContext is ToolbarCustomizationItemViewModel item && item.IsFileMenu);

        if (fileButton?.Flyout is FlyoutBase flyout)
        {
            flyout.ShowAt(fileButton);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsCompactProperty)
        {
            PseudoClasses.Set(":compact", change.GetNewValue<bool>());
        }
        else if (change.Property == InlineToolOptionsProperty ||
                 change.Property == ShowToolOptionsProperty ||
                 change.Property == IsVisibleProperty)
        {
            UpdateToolOptionsPlacement();
        }
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        CheckInlineToolOptionsFit();
    }

    private bool ShouldRealizeToolOptions() =>
        IsVisible && ShowToolOptions && DataContext is IAnnotationToolbarAdapter { ShowToolOptionsSeparator: true };

    private AnnotationToolOptionsPanel EnsureToolOptionsPanel()
    {
        if (_toolOptionsPanel != null)
        {
            return _toolOptionsPanel;
        }

        AnnotationToolOptionsPanel panel = new();
        WireCompatibilityEvents(panel);
        _toolOptionsPanel = panel;
        return panel;
    }

    private void CheckInlineToolOptionsFit()
    {
        if (!InlineToolOptions || !ShowToolOptions || _toolOptionsPanel == null)
        {
            return;
        }

        bool isInline = _inlineToolOptionsHost.Content == _toolOptionsPanel;
        bool isInPopup = _toolOptionsOverflowHost.Content == _toolOptionsPanel;

        // Without visible tool options there is nothing to measure, so keep the current placement.
        if (DataContext is not IAnnotationToolbarAdapter { ShowToolOptionsSeparator: true } ||
            (!isInPopup && !_toolOptionsPanel.IsEffectivelyVisible))
        {
            return;
        }

        double available = double.IsFinite(MaxWidth) ? MaxWidth : (Parent as Control)?.Bounds.Width ?? double.PositiveInfinity;
        if (!double.IsFinite(available) || available <= 0)
        {
            return;
        }

        // A closed popup does not lay out its content, so measure the options here to get their width.
        if (isInPopup && !_toolOptionsPanel.IsAttachedToVisualTree())
        {
            _toolOptionsPanel.Measure(Size.Infinity);
        }

        // The main row measures its contents at full width inside its scroll viewer, so these are the natural widths
        // wherever the tool options currently are.
        double mainRowWidth = _mainToolbarRow.DesiredSize.Width - (isInline ? _inlineToolOptionsArea.DesiredSize.Width : 0);
        double needed = mainRowWidth + _toolOptionsPanel.DesiredSize.Width + InlineToolOptionsExtraWidth;
        bool fits = isInline ? needed <= available : needed + InlineToolOptionsHysteresis <= available;

        if (fits != _inlineToolOptionsFit)
        {
            _inlineToolOptionsFit = fits;
            // Moving the panel during a layout pass would start another one, so do it afterwards.
            Dispatcher.UIThread.Post(UpdateToolOptionsPlacement);
        }
    }

    private void UpdateToolOptionsPlacement()
    {
        bool inline = InlineToolOptions && ShowToolOptions && _inlineToolOptionsFit;
        bool overflow = InlineToolOptions && ShowToolOptions && !_inlineToolOptionsFit;
        PseudoClasses.Set(":inline-options", inline);
        PseudoClasses.Set(":overflow-options", overflow);

        if (!overflow)
        {
            _toolOptionsOverflowPopup.IsOpen = false;
        }

        if (_toolOptionsPanel == null && !ShouldRealizeToolOptions())
        {
            return;
        }

        AnnotationToolOptionsPanel panel = EnsureToolOptionsPanel();

        // The same panel moves between its hosts, so its named pickers and their event wiring stay as they are.
        ContentControl target = inline ? _inlineToolOptionsHost : overflow ? _toolOptionsOverflowHost : _toolOptionsScrollViewer;
        if (target.Content != panel)
        {
            _inlineToolOptionsHost.Content = null;
            _toolOptionsOverflowHost.Content = null;
            _toolOptionsScrollViewer.Content = null;
            target.Content = panel;
        }
    }

    private void OnToolOptionsOverflowClick(object? sender, RoutedEventArgs e)
    {
        if (!_toolOptionsOverflowPopup.IsOpen && ShouldRealizeToolOptions())
        {
            UpdateToolOptionsPlacement();
        }

        _toolOptionsOverflowPopup.IsOpen = !_toolOptionsOverflowPopup.IsOpen;
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void WireCompatibilityEvents(AnnotationToolOptionsPanel panel)
    {
        if (panel.FindControl<ColorPickerDropdown>("StrokeColorPicker") is ColorPickerDropdown strokePicker)
        {
            strokePicker.ColorChanged += (_, brush) => ColorChanged?.Invoke(this, brush);
        }

        if (panel.FindControl<ColorPickerDropdown>("FillColorPicker") is ColorPickerDropdown fillPicker)
        {
            fillPicker.ColorChanged += (_, brush) => FillColorChanged?.Invoke(this, brush);
        }

        if (panel.FindControl<ColorPickerDropdown>("TextColorPicker") is ColorPickerDropdown textColorPicker)
        {
            textColorPicker.ColorChanged += (_, brush) => TextColorChanged?.Invoke(this, brush);
        }

        if (panel.FindControl<WidthPickerDropdown>("StrokeWidthPicker") is WidthPickerDropdown widthPicker)
        {
            widthPicker.WidthChanged += (_, width) => WidthChanged?.Invoke(this, width);
        }

        if (panel.FindControl<BorderStylePickerDropdown>("BorderStylePicker") is BorderStylePickerDropdown borderStylePicker)
        {
            borderStylePicker.BorderStyleChanged += (_, borderStyle) => BorderStyleChanged?.Invoke(this, borderStyle);
        }

        if (panel.FindControl<CornerRadiusPickerDropdown>("CornerRadiusPicker") is CornerRadiusPickerDropdown cornerRadiusPicker)
        {
            cornerRadiusPicker.CornerRadiusChanged += (_, cornerRadius) => CornerRadiusChanged?.Invoke(this, cornerRadius);
        }

        if (panel.FindControl<FontSizePickerDropdown>("FontSizePicker") is FontSizePickerDropdown fontSizePicker)
        {
            fontSizePicker.FontSizeChanged += (_, fontSize) => FontSizeChanged?.Invoke(this, fontSize);
        }

        if (panel.FindControl<FontFamilyPickerDropdown>("FontFamilyPicker") is FontFamilyPickerDropdown fontFamilyPicker)
        {
            fontFamilyPicker.FontFamilyChanged += (_, fontFamily) => FontFamilyChanged?.Invoke(this, fontFamily);
        }

        if (panel.FindControl<ArrowStylePickerDropdown>("ArrowStylePicker") is ArrowStylePickerDropdown arrowStylePicker)
        {
            arrowStylePicker.ArrowStyleChanged += (_, arrowStyle) => ArrowStyleChanged?.Invoke(this, arrowStyle);
        }

        if (panel.FindControl<CursorTypePickerDropdown>("CursorTypePicker") is CursorTypePickerDropdown cursorTypePicker)
        {
            cursorTypePicker.CursorTypeChanged += (_, cursorType) => CursorTypeChanged?.Invoke(this, cursorType);
        }

        if (panel.FindControl<StrengthSlider>("EffectStrengthSlider") is StrengthSlider strengthSlider)
        {
            strengthSlider.StrengthChanged += (_, strength) => StrengthChanged?.Invoke(this, strength);
        }

        if (panel.FindControl<StrengthSlider>("SpotlightBlurSlider") is StrengthSlider spotlightBlurSlider)
        {
            spotlightBlurSlider.StrengthChanged += (_, blurAmount) => SpotlightBlurChanged?.Invoke(this, blurAmount);
        }

        panel.TextBoldChanged += (_, v) => TextBoldChanged?.Invoke(this, v);
        panel.TextItalicChanged += (_, v) => TextItalicChanged?.Invoke(this, v);
        panel.ShadowChanged += (_, v) => ShadowChanged?.Invoke(this, v);
        panel.ArrowRoundedCornersChanged += (_, v) => ArrowRoundedCornersChanged?.Invoke(this, v);
        panel.FreehandArrowChanged += (_, v) => FreehandArrowChanged?.Invoke(this, v);
        panel.SpeechBalloonTailChanged += (_, v) => SpeechBalloonTailChanged?.Invoke(this, v);
        panel.SpeechBalloonAutoSizeChanged += (_, v) => SpeechBalloonAutoSizeChanged?.Invoke(this, v);
        panel.EffectEllipseChanged += (_, v) => EffectEllipseChanged?.Invoke(this, v);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        SetToolbarAdapter(DataContext as IAnnotationToolbarAdapter);
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        SetToolbarAdapter(null);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        SetToolbarAdapter(DataContext as IAnnotationToolbarAdapter);
    }

    private void SetToolbarAdapter(IAnnotationToolbarAdapter? toolbarAdapter)
    {
        if (ReferenceEquals(_toolbarAdapter, toolbarAdapter))
        {
            return;
        }

        if (_toolbarAdapter != null)
        {
            _toolbarAdapter.PropertyChanged -= OnToolbarAdapterPropertyChanged;
        }

        _toolbarAdapter = toolbarAdapter;

        if (_toolbarAdapter != null)
        {
            _toolbarAdapter.PropertyChanged += OnToolbarAdapterPropertyChanged;
            if (ShouldRealizeToolOptions())
            {
                UpdateToolOptionsPlacement();
            }
        }
    }

    private void OnToolbarAdapterPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_toolOptionsPanel == null && ShouldRealizeToolOptions())
        {
            UpdateToolOptionsPlacement();
        }

        // A different tool or option can change how wide the options are, and options in a closed popup
        // do not cause a layout pass that would check again.
        if (_toolOptionsPanel != null && _toolOptionsOverflowHost.Content == _toolOptionsPanel)
        {
            Dispatcher.UIThread.Post(CheckInlineToolOptionsFit);
        }

        if (e.PropertyName is nameof(IAnnotationToolbarAdapter.ShadowColorBrush)
            or nameof(IAnnotationToolbarAdapter.ShadowBlurRadius)
            or nameof(IAnnotationToolbarAdapter.ShadowOpacity)
            or nameof(IAnnotationToolbarAdapter.ShadowOffsetX)
            or nameof(IAnnotationToolbarAdapter.ShadowOffsetY))
        {
            ShadowSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnSelectToolClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: EditorTool tool } && DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.SelectTool(tool);
        }
    }

    private void OnToolbarItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ToolbarCustomizationItemViewModel item } &&
            DataContext is EditorToolbarAdapter toolbar)
        {
            toolbar.ExecuteToolbarItem(item);
            e.Handled = true;
        }
    }

    private void OnUndoClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.Undo();
        }
    }

    private void OnRedoClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.Redo();
        }
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.DeleteSelection();
        }
    }

    private void OnClearClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.ClearSelection();
        }
    }

    private void OnToolbarItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ToolbarCustomizationItemViewModel item } control ||
            item.Id != ToolbarCustomizationItemViewModel.ImageEffectsItemId)
        {
            return;
        }

        PointerPointProperties properties = e.GetCurrentPoint(control).Properties;
        if (!properties.IsRightButtonPressed)
        {
            return;
        }

        FavoriteEffectsMenuRequested?.Invoke(this, control);
        e.Handled = true;
    }
}
