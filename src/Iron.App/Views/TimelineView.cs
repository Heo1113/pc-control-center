using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Iron.App.Presentation;

namespace Iron.App.Views;

/// <summary>Aligned traces; all rows use a single time cursor, scale and clock. No independent polling.</summary>
public sealed class TimelineView : DockPanel
{
    private readonly TracePlot _plot = new();
    private readonly TextBlock _offset = new() { Width = 58, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<TrendMetric, Button> _metrics = [];
    private ShellViewModel? _owner;

    public TimelineView()
    {
        var strip = new DockPanel { Height = 32, Margin = new Thickness(0, 6, 0, 14), LastChildFill = false };
        SetDock(strip, Dock.Top);
        Children.Add(strip);
        var metricBar = new StackPanel { Orientation = Orientation.Horizontal };
        var seek = new StackPanel { Orientation = Orientation.Horizontal };
        SetDock(seek, Dock.Right);
        strip.Children.Add(seek);
        strip.Children.Add(metricBar);
        var label = new TextBlock { Text = "분석 / 60 s", FontWeight = FontWeights.Bold, FontSize = 16, Margin = new Thickness(0, 0, 20, 0), VerticalAlignment = VerticalAlignment.Center };
        metricBar.Children.Add(label);
        foreach (var m in new[] { TrendMetric.Vram, TrendMetric.Load, TrendMetric.Temperature, TrendMetric.Power })
        {
            _metrics[m] = Chip(m == TrendMetric.Vram ? "VRAM 사용" : TrendPanelViewModel.TitleOf(m), () => Select(m));
            metricBar.Children.Add(_metrics[m]);
        }
        seek.Children.Add(Chip("←", () => MoveKey(Key.Left), "이전 1초"));
        seek.Children.Add(_offset);
        seek.Children.Add(Chip("→", () => MoveKey(Key.Right), "다음 1초"));
        seek.Children.Add(Chip("현재", () => MoveKey(Key.End)));
        var scroll = new ScrollViewer { Content = _plot, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        Children.Add(scroll);
        _plot.TimePicked += Move;
        DataContextChanged += (_, e) =>
        {
            if (_owner is not null) _owner.FrameUpdated -= Refresh;
            _owner = e.NewValue as ShellViewModel;
            if (_owner is not null) _owner.FrameUpdated += Refresh;
            Select(TrendMetric.Vram);
            Move(60);
        };
        SizeChanged += (_, e) =>
        {
            label.Visibility = e.NewSize.Width < 820 ? Visibility.Collapsed : Visibility.Visible;
            strip.Margin = new Thickness(0, 4, 0, e.NewSize.Height < 500 ? 6 : 14);
        };
        IsVisibleChanged += (_, _) => Refresh();
    }

    private Button Chip(string text, Action action, string? hint = null)
    {
        var b = new Button
        {
            Content = text, Padding = new Thickness(11, 2, 11, 2), FontSize = 13, MinWidth = 40,
            Background = Brushes.Transparent, BorderBrush = (Brush)Application.Current.FindResource("rule"),
            Foreground = (Brush)Application.Current.FindResource("fg"), ToolTip = hint ?? text,
        };
        AutomationProperties.SetName(b, hint ?? text);
        b.Click += (_, _) => action();
        return b;
    }

    private void Select(TrendMetric m)
    {
        foreach (var (key, b) in _metrics)
        {
            b.Background = key == m ? (Brush)FindResource("selected") : Brushes.Transparent;
            b.Foreground = (Brush)FindResource(key == m ? "ink" : "fg");
        }
        _plot.Metric = m;
        Refresh();
    }

    private void Refresh()
    {
        if (_owner is not { IsTrend: true, IsWindowVisible: true } vm) return;
        _plot.Update(vm);
    }

    private void Move(int index)
    {
        _plot.Index = Math.Clamp(index, 0, 60);
        _offset.Text = _plot.Index == 60 ? "현재" : $"{_plot.Index - 60}초";
        _plot.InvalidateVisual();
    }

    public bool MoveKey(Key key)
    {
        switch (key)
        {
            case Key.Left: Move(_plot.Index - 1); break;
            case Key.Right: Move(_plot.Index + 1); break;
            case Key.Home: Move(0); break;
            case Key.End: Move(60); break;
            default: return false;
        }
        return true;
    }

    private sealed class TracePlot : FrameworkElement
    {
        private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
        private readonly Typeface _body = new((FontFamily)Application.Current.FindResource("UiFont"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private readonly Typeface _figures = new((FontFamily)Application.Current.FindResource("ReadoutFont"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        private readonly Brush[] _colors = Enumerable.Range(0, 4).Select(i => Ink("g" + i)).ToArray();
        private readonly Pen _line = new(Ink("rule"), 1);
        private readonly Pen _minor = new(Ink("shade"), .65);
        private (GpuCardViewModel Card, double?[] Values)[] _rows = [];
        private double _top = 1;
        private double _left, _span;
        public event Action<int>? TimePicked;
        public TrendMetric Metric { get; set; } = TrendMetric.Vram;
        public int Index { get; set; } = 60;

        private static Brush Ink(string name) => (Brush)Application.Current.FindResource(name);

        public void Update(ShellViewModel vm)
        {
            if (vm.Latest is not { } latest) return;
            _rows = vm.Gpus.Select(g => (g, g.Observations(Metric, latest.Timestamp))).ToArray();
            _top = Math.Max(TrendPanelViewModel.MaximumOf(Metric, vm.Gpus),
                _rows.SelectMany(r => r.Values).OfType<double>().Where(double.IsFinite).DefaultIfEmpty(0).Max());
            MinHeight = _rows.Length * 104 + 76;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (_span <= 0) return;
            CaptureMouse();
            Pick(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) Pick(e);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
        }

        private void Pick(MouseEventArgs e)
        {
            double pos = Math.Clamp((e.GetPosition(this).X - _left) / _span, 0, 1);
            TimePicked?.Invoke((int)Math.Round(60 * pos));
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 200 || h < 70 || _rows.Length == 0) return;
            var fg = Ink("fg");
            var paper = Ink("paper");
            var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var unit = TrendPanelViewModel.UnitOf(Metric);
            var compact = w < 850;
            var header = compact ? 31 : 42;
            var foot = compact ? 28 : 39;
            var height = (h - header - foot) / _rows.Length;
            var left = _left = Math.Clamp(w * .204, 144, 315);
            var right = Math.Clamp(w * .18, 108, 255);
            var span = _span = Math.Max(5, w - left - right);
            var end = left + span;
            var cursor = left + Index * span / 60;
            var highlights = new List<string>();
            string Value(double? x) => x is double d && double.IsFinite(d) ? d.ToString(Metric == TrendMetric.Vram ? "0.0" : "0", Culture) + " " + unit : "—";
            void Label(string text, double x, double y, double size = 13, Brush? brush = null, bool strong = false,
                TextAlignment alignment = TextAlignment.Left, double limit = 0)
            {
                var ft = new FormattedText(text, Culture, FlowDirection.LeftToRight, strong ? _figures : _body, size, brush ?? fg, ppd)
                    { TextAlignment = alignment, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                if (limit > 0) ft.MaxTextWidth = limit;
                dc.DrawText(ft, new Point(x, y - ft.Height / 2));
            }
            void Rule(Pen pen, double x, double y, double x2, double y2) => dc.DrawLine(pen, new Point(x, y), new Point(x2, y2));
            dc.DrawRectangle(paper, _line, new Rect(.5, .5, w - 1, h - 1));
            Label("현재 상태", left / 2, header / 2, alignment: TextAlignment.Center);
            var time = Index == 60 ? "현재" : $"{Index - 60}초";
            Label("조회     " + time, end + right / 2, header / 2, alignment: TextAlignment.Center);
            for (var i = 0; i <= 60; i += 2)
            {
                var x = left + i * span / 60;
                bool major = i % 10 == 0;
                if (major) Label((i - 60).ToString(Culture), x, header / 2, 12, alignment: TextAlignment.Center);
                Rule(major ? _line : _minor, x, header, x, h - foot);
            }
            var y = (double)header;
            foreach (var (gpu, data) in _rows)
            {
                var ink = _colors[gpu.Index % _colors.Length];
                var pen = new Pen(ink, 2);
                var mid = y + height / 2;
                Rule(_line, 5, y, w - 5, y);
                dc.DrawRectangle(ink, null, new Rect(5, y + 1, 4, height - 1));
                Label($"{gpu.Index:00}  {gpu.Name}", 16, mid - 21, compact ? 14 : 18, ink, true, limit: left - 21);
                var memory = new MemoryScale(gpu.VramUsedGb, gpu.VramTotalGb);
                var spare = !gpu.IsPlaceholder && !gpu.IsStale && memory.Free is double free
                    ? $"{free:0.0} GB" : "N/A";
                Label("여유   " + spare, 16, mid + 6);
                Label(gpu.LoadPercentText + "     " + gpu.TemperatureText, 16, mid + 27);
                Label(Value(data[Index]), w - 17, mid - 10, compact ? 19 : 30, ink, true, TextAlignment.Right);
                Label("현재  " + Value(data[60]), w - 17, mid + 18, compact ? 11 : 13, alignment: TextAlignment.Right);
                highlights.Add($"{gpu.Name} {Value(data[Index])}");
                double bottom = y + height - 11;
                double Y(double v) => bottom - Math.Clamp(v / _top, 0, 1) * (height - 22);
                double X(int i) => left + i * span / 60;
                Rule(_minor, left, mid, end, mid);
                bool empty = true;
                for (int i = 0; i < data.Length; i++)
                {
                    if (data[i] is not double first || !double.IsFinite(first)) continue;
                    empty = false;
                    var start = i;
                    var path = new StreamGeometry();
                    using (var ctx = path.Open())
                    {
                        ctx.BeginFigure(new Point(X(i), Y(first)), true, false);
                        while (i + 1 < data.Length && data[i + 1] is double v && double.IsFinite(v))
                        {
                            ctx.LineTo(new Point(X(++i), Y(v)), true, false);
                        }
                        ctx.LineTo(new Point(X(i), bottom), false, false);
                        ctx.LineTo(new Point(X(start), bottom), false, false);
                    }
                    path.Freeze();
                    dc.PushOpacity(.09);
                    dc.DrawGeometry(ink, null, path);
                    dc.Pop();
                    if (start == i) dc.DrawEllipse(ink, null, new Point(X(i), Y(first)), 2, 2);
                    else dc.DrawGeometry(null, pen, path);
                }
                if (empty) Label("측정 기록 없음", left + span / 2, mid, alignment: TextAlignment.Center);
                Rule(new Pen(fg, 1), cursor, y, cursor, y + height);
                if (data[Index] is double value && double.IsFinite(value))
                    dc.DrawEllipse(ink, new Pen(paper, 2), new Point(cursor, Y(value)), 4.5, 4.5);
                y += height;
            }
            Rule(_line, 5, y, w - 5, y);
            Label($"0 – {_top:0.#} {unit}   동일 눈금   ·   NVML", 17, h - foot / 2, 12);
            Label("같은 시점을 클릭하거나 ← → 로 이동", w - 16, h - foot / 2, 12, alignment: TextAlignment.Right);
            AutomationProperties.SetName(this, $"{TrendPanelViewModel.TitleOf(Metric)} {time} · " + string.Join(" · ", highlights));
        }
    }
}
