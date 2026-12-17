using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Iron.App.Presentation;

namespace Iron.App.Views;

/// <summary>
/// A real focusable WPF button with one retained drawing. Scales, divisions and meters are drawing commands,
/// not controls. Keep typefaces, frozen brushes and a bounded per-face cache of glyph layouts across samples.
/// </summary>
internal abstract class InstrumentFace : Button
{
    private static readonly CultureInfo Korean = CultureInfo.GetCultureInfo("ko-KR");
    private static readonly FontFamily Numbers = new("Bahnschrift, Arial Narrow, Segoe UI");
    private static readonly FontFamily Data = new("Cascadia Mono, Consolas, Malgun Gothic");
    private static readonly FontFamily Interface = new("Segoe UI Variable, Segoe UI, Malgun Gothic");
    protected static readonly Typeface Ui = Face(Interface, FontWeights.Normal);
    protected static readonly Typeface Mono = Face(Data, FontWeights.Normal);
    protected static readonly Typeface Bold = Face(Data, FontWeights.Bold);
    protected static readonly Typeface Display = Face(Numbers, FontWeights.Bold);
    protected static readonly Typeface Unit = Face(Numbers, FontWeights.Medium);

    private static Typeface Face(FontFamily family, FontWeight weight) =>
        new(family, FontStyles.Normal, weight, FontStretches.Normal);

    protected static readonly Brush Graphite = Ink(0x232923);
    protected static readonly Brush Selected = Ink(0x313a31);
    protected static readonly Brush Bright = Ink(0xf8f5e9);
    protected static readonly Brush Secondary = Ink(0xd6dacd);
    protected static readonly Brush Quiet = Ink(0xbbc4b8);
    protected static readonly Brush Rule = Ink(0x535d51);
    protected static readonly Brush Track = Ink(0x485047);
    protected static readonly Brush Orange = Ink(0xf18a46);
    protected static readonly Brush Allocation = Ink(0xcada9f);
    protected static readonly Brush Warm = Ink(0xffb279);
    protected static readonly Brush Temperature = Ink(0xd1deb5);
    protected static readonly Brush Caution = Ink(0xf4c66a);
    protected static readonly Brush Fore = Ink(0x20251f);
    protected static readonly Brush Shade = Ink(0xd1d1c5);
    protected static readonly Brush Muted = Ink(0x42483f);
    protected static readonly Brush Edge = Ink(0xa7ac9f);
    protected static readonly Brush HostTrack = Ink(0xb2b6a8);
    protected static readonly Brush HostFill = Ink(0x59694b);

    private static Brush Ink(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    protected static Pen FrozenPen(Brush brush, double thickness, DashStyle? dash = null)
    {
        var pen = new Pen(brush, thickness);
        if (dash is not null)
        {
            pen.DashStyle = dash;
        }

        pen.Freeze();
        return pen;
    }

    private static readonly Pen FocusLight1 = FrozenPen(Fore, 1, DashStyles.Dash);
    private static readonly Pen FocusLight2 = FrozenPen(Fore, 2, DashStyles.Dash);
    private static readonly Pen FocusDark1 = FrozenPen(Bright, 1, DashStyles.Dash);
    private static readonly Pen FocusDark2 = FrozenPen(Bright, 2, DashStyles.Dash);
    private static readonly Pen HoverLight1 = FrozenPen(HostFill, 1);
    private static readonly Pen HoverLight2 = FrozenPen(HostFill, 2);
    private static readonly Pen HoverDark1 = FrozenPen(Orange, 1);
    private static readonly Pen HoverDark2 = FrozenPen(Orange, 2);

    private readonly Dictionary<(string, Typeface, double, Brush), FormattedText> _text = [];
    private double _dpi;
    protected virtual bool Chosen => false;
    protected virtual bool Light => false;

    protected InstrumentFace()
    {
        Style = null;
        Template = null;
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        FocusVisualStyle = null;
        ToolTipService.SetShowOnDisabled(this, true);
        IsMouseDirectlyOverChanged += (_, _) => InvalidateVisual();
        IsKeyboardFocusedChanged += (_, _) => InvalidateVisual();
    }

    protected void Describe(string title, string hint)
    {
        AutomationProperties.SetName(this, title);
        AutomationProperties.SetHelpText(this, hint);
        ToolTip = title + "\n" + hint;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_dpi != dpi || _text.Count > 96)
        {
            _dpi = dpi;
            _text.Clear();
        }

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 12 || height < 12)
        {
            return;
        }

        Paint(dc, width, height);
        if (IsKeyboardFocused || IsMouseOver || Chosen)
        {
            var thin = IsMouseOver && !Chosen;
            Pen pen;
            if (SystemParameters.HighContrast)
            {
                pen = new Pen(SystemColors.HighlightBrush, thin ? 1 : 2);
                if (IsKeyboardFocused)
                {
                    pen.DashStyle = DashStyles.Dash;
                }
            }
            else if (IsKeyboardFocused)
            {
                pen = Light ? (thin ? FocusLight1 : FocusLight2) : (thin ? FocusDark1 : FocusDark2);
            }
            else
            {
                pen = Light ? (thin ? HoverLight1 : HoverLight2) : (thin ? HoverDark1 : HoverDark2);
            }

            dc.DrawRectangle(null, pen, new Rect(1, 1, width - 2, height - 2));
        }
    }

    protected abstract void Paint(DrawingContext dc, double width, double height);

    protected static Brush Tone(Brush ink)
    {
        if (!SystemParameters.HighContrast)
        {
            return ink;
        }

        if (ink == Graphite || ink == Shade || ink == Selected)
        {
            return SystemColors.WindowBrush;
        }

        if (ink == Track || ink == HostTrack)
        {
            return SystemColors.GrayTextBrush;
        }

        return SystemColors.WindowTextBrush;
    }

    protected void Fill(DrawingContext dc, Brush ink, double x, double y, double w, double h)
    {
        if (w > 0 && h > 0)
        {
            dc.DrawRectangle(Tone(ink), null, new Rect(x, y, w, h));
        }
    }

    private FormattedText Type(string text, Typeface face, double size, Brush color)
    {
        var key = (text, face, Math.Round(size, 1), Tone(color));
        if (!_text.TryGetValue(key, out var layout))
        {
            layout = new FormattedText(text, Korean, FlowDirection.LeftToRight, face, key.Item3, key.Item4, _dpi);
            _text[key] = layout;
        }

        return layout;
    }

    protected double Text(DrawingContext dc, string text, Typeface face, double size, Brush color,
        double x, double middle, double max = double.PositiveInfinity, bool right = false, bool center = false)
    {
        if (max < 6 || text.Length == 0)
        {
            return 0;
        }

        var value = Type(text, face, size, color);
        if (value.Width > max)
        {
            var smaller = Math.Max(Math.Min(11, size), Math.Floor(size * max / value.Width * 9.9) / 10);
            value = Type(text, face, smaller, color);
            if (value.Width > max)
            {
                value = new FormattedText(text, Korean, FlowDirection.LeftToRight, face, smaller, Tone(color), _dpi)
                {
                    MaxTextWidth = max,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                };
            }
        }

        var width = Math.Min(value.Width, max);
        dc.DrawText(value, new Point(center ? x - width / 2 : right ? x - width : x, middle - value.Height / 2));
        return width;
    }

    protected double Value(DrawingContext dc, string number, string unit, double size, Brush color,
        double x, double middle, double max, bool right = false, double unitRatio = .71)
    {
        if (number is Fmt.Unknown or Fmt.Missing)
        {
            return Text(dc, number, Display, size, color, x, middle, max, right);
        }

        var value = Type(number, Display, size, color);
        var suffix = Type(unit, Unit, size * unitRatio, color);
        var gap = size * unitRatio * .13;
        var width = value.Width + gap + suffix.Width;
        var ratio = Math.Min(1, max / width);
        if (ratio < 1)
        {
            // Fit both runs together and retain the smaller baseline-aligned unit on half-width displays.
            var fit = Math.Floor(size * ratio * 9.95) / 10;
            if (fit < 11 || fit * unitRatio < 8)
            {
                return Text(dc, number + unit, Display, size, color, x, middle, max, right);
            }

            value = Type(number, Display, fit, color);
            suffix = Type(unit, Unit, fit * unitRatio, color);
            gap = fit * unitRatio * .13;
            width = value.Width + gap + suffix.Width;
        }

        var left = right ? x - width : x;
        var top = middle - value.Height / 2;
        dc.DrawText(value, new Point(left, top));
        dc.DrawText(suffix, new Point(left + value.Width + gap, top + value.Baseline - suffix.Baseline));
        return width;
    }

    protected void Bar(DrawingContext dc, double x, double y, double width, double height, double ratio,
        int count, double gap, Brush fill, Brush track)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        if (width < count * (gap + 1))
        {
            count = 1;
            gap = 0;
        }

        var stride = (width + gap) / count;
        for (var i = 0; i < count; i++)
        {
            var left = Math.Round((x + i * stride) * _dpi) / _dpi;
            var right = Math.Round((x + (i + 1) * stride - gap) * _dpi) / _dpi;
            var fraction = MemoryScale.Fraction(ratio, i, count);
            Fill(dc, fraction == 1 ? fill : track, left, y, right - left, height);
            if (fraction is > 0 and < 1)
            {
                Fill(dc, fill, left, y, (right - left) * fraction, height);
            }
        }
    }
}
