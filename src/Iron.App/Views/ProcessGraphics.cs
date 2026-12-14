using System.Windows;
using System.Windows.Media;

namespace Iron.App.Views;

/// <summary>One drawing surface per allocation, including the partial last segment. No per-tick objects.</summary>
public sealed class ProcessBar : FrameworkElement
{
    public static readonly DependencyProperty FractionProperty = Register(nameof(Fraction), typeof(double?), null);
    public static readonly DependencyProperty SelectedProperty = Register(nameof(Selected), typeof(bool), false);
    public static readonly DependencyProperty InspectorProperty = Register(nameof(Inspector), typeof(bool), false);
    private static DependencyProperty Register(string name, Type type, object? value) =>
        DependencyProperty.Register(name, type, typeof(ProcessBar), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    public double? Fraction { get => (double?)GetValue(FractionProperty); set => SetValue(FractionProperty, value); }
    public bool Selected { get => (bool)GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
    public bool Inspector { get => (bool)GetValue(InspectorProperty); set => SetValue(InspectorProperty, value); }

    internal static SolidColorBrush Frozen(byte red, byte green, byte blue, byte alpha = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush Idle = Frozen(0x73, 0x81, 0x5e);
    private static readonly Brush Active = Frozen(0xf1, 0x8a, 0x46);
    private static readonly Brush Inset = Frozen(0x99, 0x3b, 0x0a);
    private static readonly Brush Light = Frozen(0xdd, 0xdf, 0xd3);
    private static readonly Brush Dark = Frozen(0x56, 0x61, 0x4e);
    private static readonly Brush Detail = Frozen(0xbf, 0xc6, 0xb6);

    protected override void OnRender(DrawingContext context)
    {
        if (Fraction is not double ratio || ActualWidth < 12 || ActualHeight < 1)
        {
            return;
        }

        var fill = Selected ? (Inspector ? Inset : Active) : Idle;
        var track = Inspector ? Detail : Selected ? Dark : Light;
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var count = ActualWidth < 33 ? 1 : 12;
        var pitch = ActualWidth * scale / count;
        var gap = count > 1 ? Math.Max(1, Math.Round(scale * 1.3)) : 0;
        for (var i = 0; i < count; i++)
        {
            var start = Math.Round(i * pitch);
            var width = Math.Max(0, Math.Round((i + 1) * pitch) - gap - start) / scale;
            var part = Math.Clamp(ratio * count - i, 0, 1);
            if (part < 1)
            {
                context.DrawRectangle(track, null, new Rect(start / scale, 0, width, ActualHeight));
            }
            if (part > 0)
            {
                context.DrawRectangle(fill, null, new Rect(start / scale, 0, width * part, ActualHeight));
            }
        }
    }
}

/// <summary>The selected adapter's engine. Gaps begin a fresh figure instead of descending to zero.</summary>
public sealed class ProcessTrace : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(double?[]),
        typeof(ProcessTrace), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public double?[]? Values { get => (double?[]?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }

    private static readonly Brush Fill = ProcessBar.Frozen(0x99, 0x3b, 0x0a, 21);
    private static readonly Pen Line = Pen(ProcessBar.Frozen(0x99, 0x3b, 0x0a), 1.75, DashStyles.Solid);
    private static readonly Pen Grid = Pen(ProcessBar.Frozen(0x99, 0x3b, 0x0a, 62), 1, DashStyles.Dot);

    private static Pen Pen(Brush brush, double width, DashStyle dash)
    {
        var pen = new Pen(brush, width) { DashStyle = dash, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext context)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 8 || h < 8)
        {
            return;
        }

        for (var j = 0; j <= 12; j++)
        {
            var x = w * j / 12;
            context.DrawLine(Grid, new Point(x, 0), new Point(x, h));
        }
        for (var j = 0; j <= 4; j++)
        {
            var y = h * j / 4;
            context.DrawLine(Grid, new Point(0, y), new Point(w, y));
        }

        if (Values is not { Length: > 1 } values)
        {
            return;
        }

        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            var start = true;
            for (var i = 0; i < values.Length; i++)
            {
                var x = w * i / (values.Length - 1);
                if (values[i] is not double v || !double.IsFinite(v))
                {
                    continue;
                }

                var point = new Point(x, 2 + (h - 4) * (1 - Math.Clamp(v / 100, 0, 1)));
                if (start)
                {
                    path.BeginFigure(new Point(x, h), true, false);
                }
                path.LineTo(point, !start, false);
                var end = i == values.Length - 1 || values[i + 1] is not double next || !double.IsFinite(next);
                if (end)
                {
                    path.LineTo(new Point(x, h), false, false);
                    if (start)
                    {
                        context.DrawEllipse(Line.Brush, null, point, 1.8, 1.8);
                    }
                }
                start = end;
            }
        }
        shape.Freeze();
        context.DrawGeometry(Fill, Line, shape);
    }
}
