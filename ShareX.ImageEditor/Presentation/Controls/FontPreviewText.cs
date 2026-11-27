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
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;
using System.Collections.Concurrent;

namespace ShareX.ImageEditor.Presentation.Controls;

/// <summary>
/// One line of text drawn in a named font straight through Skia, for previews such as a font list.
/// </summary>
/// <remarks>
/// A TextBlock would make Avalonia load the font as a GlyphTypeface, which copies the font's whole outline table into
/// managed memory and keeps it for the life of the process. Opening the font list did that for every installed
/// family: about 400 MB on a PC with the usual CJK fonts. Skia reads the same fonts from the system's shared,
/// file-backed font mapping instead; what stays is one small typeface handle per family.
/// The text is drawn with the settings Avalonia uses for a TextBlock by default, without shaping, which font names
/// in Latin or CJK script do not need.
/// </remarks>
public sealed class FontPreviewText : Control
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<FontPreviewText, string?>(nameof(Text));

    public static readonly StyledProperty<string?> FontFamilyNameProperty =
        AvaloniaProperty.Register<FontPreviewText, string?>(nameof(FontFamilyName));

    public static readonly StyledProperty<double> FontSizeProperty =
        TextElement.FontSizeProperty.AddOwner<FontPreviewText>();

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<FontPreviewText>();

    private const string Ellipsis = "…";

    // Skia typefaces are small handles onto the shared system font files, safe to use from the render thread, and
    // there is one per installed family at most, so they are kept for reuse instead of being disposed.
    private static readonly ConcurrentDictionary<string, SKTypeface> Typefaces = new(StringComparer.OrdinalIgnoreCase);

    private SKTypeface? _typeface;
    private float _textWidth;
    private SKFontMetrics _metrics;

    static FontPreviewText()
    {
        AffectsMeasure<FontPreviewText>(TextProperty, FontFamilyNameProperty, FontSizeProperty);
        AffectsRender<FontPreviewText>(TextProperty, FontFamilyNameProperty, FontSizeProperty, ForegroundProperty);
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string? FontFamilyName
    {
        get => GetValue(FontFamilyNameProperty);
        set => SetValue(FontFamilyNameProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == TextProperty || change.Property == FontFamilyNameProperty)
        {
            _typeface = null;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        string text = Text ?? string.Empty;
        _typeface = ResolveTypeface(FontFamilyName, text);

        using SKFont font = CreateFont(_typeface, FontSize);
        font.GetFontMetrics(out _metrics);
        _textWidth = text.Length == 0 ? 0 : font.MeasureText(text);

        double height = Math.Ceiling(_metrics.Descent - _metrics.Ascent);
        return new Size(Math.Min(_textWidth, availableSize.Width), height);
    }

    public override void Render(DrawingContext context)
    {
        string? text = Text;
        IBrush? foreground = Foreground;
        if (string.IsNullOrEmpty(text) || _typeface == null || foreground is not ISolidColorBrush brush ||
            Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        float width = (float)Bounds.Width;
        bool trimmed = _textWidth > width;
        if (trimmed)
        {
            text = TrimToWidth(_typeface, (float)FontSize, text, width);
            if (text.Length == 0)
            {
                return;
            }
        }

        // Centre the line box vertically, as a TextBlock with VerticalAlignment="Center" would.
        float baseline = (float)((Bounds.Height - (_metrics.Descent - _metrics.Ascent)) / 2) - _metrics.Ascent;
        Color color = brush.Color;
        byte alpha = (byte)Math.Clamp(Math.Round(color.A * brush.Opacity), 0, 255);

        // The compositor redraws only what an operation says it covers, so report the drawn glyphs too: swashes and
        // italic overhang can reach outside the control, as with a TextBlock. A trimmed line is cut at its right edge.
        Rect box = new(Bounds.Size);
        Rect clip = new(-box.Height, -box.Height, box.Width + box.Height, 3 * box.Height);
        Rect drawn;
        using (SKFont font = CreateFont(_typeface, FontSize))
        {
            font.MeasureText(text, out SKRect ink);
            drawn = box.Union(new Rect(ink.Left, ink.Top + baseline, ink.Width, ink.Height).Inflate(1));
        }

        if (trimmed)
        {
            drawn = drawn.Intersect(clip);
        }

        context.Custom(new TextDrawOperation(box, drawn, trimmed ? clip : null, _typeface, (float)FontSize, text,
            baseline, new SKColor(color.R, color.G, color.B, alpha)));
    }

    private static SKTypeface ResolveTypeface(string? familyName, string text)
    {
        SKTypeface typeface = string.IsNullOrWhiteSpace(familyName)
            ? SKTypeface.Default
            : Typefaces.GetOrAdd(familyName, static name => SKTypeface.FromFamilyName(name) ?? SKTypeface.Default);

        if (text.Length > 0 && !ReferenceEquals(typeface, SKTypeface.Default))
        {
            // Icon and symbol fonts have no glyphs for their own name; show the name in the default font then,
            // as Avalonia's fallback does.
            using SKFont font = new(typeface);
            if (!font.ContainsGlyphs(text))
            {
                return SKTypeface.Default;
            }
        }

        return typeface;
    }

    // Avalonia's defaults for a TextBlock (GlyphRunImpl.CreateFont with unspecified text options).
    private static SKFont CreateFont(SKTypeface typeface, double size) => new(typeface, (float)size)
    {
        Edging = SKFontEdging.SubpixelAntialias,
        Subpixel = true,
        Hinting = SKFontHinting.Full,
        BaselineSnap = true
    };

    private static string TrimToWidth(SKTypeface typeface, float size, string text, float width)
    {
        using SKFont font = CreateFont(typeface, size);
        string ellipsis = font.ContainsGlyphs(Ellipsis) ? Ellipsis : "...";
        float ellipsisWidth = font.MeasureText(ellipsis);
        if (ellipsisWidth > width)
        {
            return string.Empty;
        }

        int length = text.Length;
        while (length > 0 && font.MeasureText(text.AsSpan(0, length)) + ellipsisWidth > width)
        {
            length--;
        }

        // Do not split a surrogate pair.
        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return string.Concat(text.AsSpan(0, length).TrimEnd(), ellipsis);
    }

    // box: the control (hit testing); drawn: everything this operation may paint (what the compositor redraws);
    // clip: set when the line was trimmed.
    private sealed class TextDrawOperation(Rect box, Rect drawn, Rect? clip, SKTypeface typeface, float size, string text,
        float baseline, SKColor color) : ICustomDrawOperation
    {
        public Rect Bounds => drawn;

        public bool HitTest(Point p) => box.Contains(p);

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
        }

        public void Render(ImmediateDrawingContext context)
        {
            ISkiaSharpApiLeaseFeature? feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature == null)
            {
                return;
            }

            using ISkiaSharpApiLease lease = feature.Lease();
            using SKFont font = CreateFont(typeface, size);
            using SKPaint paint = new()
            {
                Color = color.WithAlpha((byte)Math.Round(color.Alpha * lease.CurrentOpacity)),
                IsAntialias = true
            };

            SKCanvas canvas = lease.SkCanvas;
            int saved = canvas.Save();
            try
            {
                if (clip is Rect c)
                {
                    canvas.ClipRect(new SKRect((float)c.Left, (float)c.Top, (float)c.Right, (float)c.Bottom));
                }

                canvas.DrawText(text, 0, baseline, SKTextAlign.Left, font, paint);
            }
            finally
            {
                canvas.RestoreToCount(saved);
            }
        }
    }
}
