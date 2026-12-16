using System.Windows;
using System.Windows.Media;
using Iron.App.Presentation;

namespace Iron.App.Views;

/// <summary>One device, in its main, folded, single-GPU or tray arrangement. Both surfaces share the scale renderer.</summary>
internal sealed class InstrumentDevice(bool popup = false) : InstrumentFace
{
    private InstrumentLayout _layout;
    private InstrumentReading _data;
    public string Device => _data.Name;
    protected override bool Chosen => !popup && _data.Filtered;

    public void Update(InstrumentReading value, InstrumentLayout layout = default)
    {
        if (value == _data && layout == _layout)
        {
            return;
        }

        _layout = layout;
        _data = value;
        IsEnabled = value.CanNavigate;
        var caption = $"GPU {value.Index:00} · {value.Name} · NVML 사용 {value.Pair} · VRAM 여유 {value.FreeLabel}"
            + $" · 사용률 {With(value.Load, "%")} · 온도 {With(value.Temperature, "°C")} · 전력 {With(value.Power, " W")}"
            + (value.Hot ? " · 온도 주의" : "");
        if (!popup)
        {
            caption += $"\nWDDM {value.Selection} · 전용 {value.Dedicated}";
        }

        Describe(caption, IsEnabled ? "이 GPU의 프로세스 보기" : "어댑터 연결을 확인할 수 없어 GPU 필터를 적용할 수 없습니다.");
        InvalidateVisual();
    }

    private static string With(string text, string suffix) => text == Fmt.Unknown ? text : text + suffix;

    protected override void Paint(DrawingContext dc, double w, double h)
    {
        dc.DrawRoundedRectangle(Tone(Graphite), null, new Rect(0, 0, w, h), 3, 3);
        if (w < 90 || string.IsNullOrEmpty(_data.Name))
        {
            return;
        }

        if (popup)
        {
            Popup(dc, w, h);
            return;
        }

        var pad = Math.Clamp(w * (_layout.Single ? .016 : .032), 11, 34);
        var inner = w - pad * 2;
        var signal = _layout.Folded || _layout.Inline || _layout.Short ? 24 :
            Math.Clamp(Math.Round(h * (_layout.Single ? .24 : .16)), 26, 46);
        var bottom = h - signal;
        AllocationStrip(dc, pad, inner, bottom, signal);
        if (_layout.Folded)
        {
            Compact(dc, pad, inner, bottom / 2, showName: true);
            return;
        }

        if (_layout.Inline)
        {
            Header(dc, pad, inner, 15, 16);
            Gauge(dc, pad, 29, inner, 10, false);
            Compact(dc, pad, inner, 56, showName: false);
            return;
        }

        var single = _layout.Single;
        var dense = _layout.Short || (!single && h < 170);
        var headWidth = single ? inner * .40 : inner;
        var titleSize = Math.Clamp(headWidth * .047, 17, dense ? 24 : 32);
        var barTop = single ? bottom * .475 : dense ? 35 : Math.Clamp(h * .23, 38, 66);
        var bars = single ? Math.Max(15, bottom * .22) : dense ? 13 : Math.Clamp(h * .112, 18, 40);
        Header(dc, pad, headWidth, barTop / 2, titleSize);
        Gauge(dc, pad, barTop, headWidth, bars, true);
        var x = single ? pad + inner * .43 : pad;
        var top = single ? 0 : barTop + bars + (dense ? 21 : 25);
        var width = w - pad - x;
        var middle = (top + bottom) / 2;
        var divider = x + width * .38;
        var half = Math.Max(16, (bottom - top) * .39);
        Fill(dc, Rule, divider, middle - half, 1, 2 * half);

        var stacked = width < 455 || _layout.Columns >= 3;
        var large = Math.Clamp(width * .112, dense ? 28 : 36, dense ? 43 : 68);
        large = Math.Min(large, (bottom - top) * (stacked ? .67 : .85));
        var small = Math.Clamp(width * .022, 11.5, 15);
        var max = divider - x - 6;
        var label = "VRAM 여유";
        if (stacked)
        {
            Value(dc, _data.Free, "GB", large, Bright, x, middle - 8, max, unitRatio: .46);
            Text(dc, label, Ui, small, Secondary, x, middle + large * .45, max);
        }
        else
        {
            var len = Value(dc, _data.Free, "GB", large, Bright, x, middle, max - 73, unitRatio: .46);
            Text(dc, label, Ui, small, Secondary, x + len + 10, middle, max - len - 10);
        }

        var metric = Math.Clamp(width * .054, 17, dense ? 25 : 34);
        metric = Math.Min(metric, (bottom - top) * .49);
        void Measure(string title, string number, string unit, Brush ink, double edge, double space)
        {
            var target = x + width * edge;
            var limit = width * space - 3;
            Text(dc, title, Ui, small, Secondary, target, middle - metric * .53, limit, right: true);
            Value(dc, number, unit, metric, ink, target, middle + small * .76, limit, right: true);
        }

        Measure("사용률", _data.Load, "%", Bright, .60, .22);
        Measure(_data.Hot ? "온도 주의" : "온도", _data.Temperature, "°C", _data.Hot ? Caution : Temperature, .79, .19);
        Measure("전력", _data.Power, "W", Warm, 1, .21);
    }

    private void Header(DrawingContext dc, double x, double width, double y, double size)
    {
        var small = Math.Clamp(width * .023, 10.5, 15);
        var prefix = Text(dc, $"GPU {_data.Index:00}", Mono, small, Quiet, x, y + 1) + (width < 400 ? 6 : 10);
        // Tighten separators before reducing type. Keep the source and GB unit together
        // even when both the used and total amounts have two digits before the decimal.
        var pair = width < 380 ? "NVML 사용 " + _data.Pair.Replace(" / ", "/") : "NVML  사용 " + _data.Pair;
        var taken = Text(dc, pair, Mono, Math.Clamp(width * .025, 11, 16), Secondary,
            x + width, y + 1, width * (width < 380 ? .54 : .49), right: true);
        Text(dc, _data.Name, Display, size, Bright, x + prefix, y, width - prefix - taken - 6);
    }

    private static readonly Pen TrackHatchPen = FrozenPen(Track, 2);

    private void Gauge(DrawingContext dc, double x, double y, double width, double height, bool ticks)
    {
        var scale = _data.Memory;
        if (scale.Ratio is double ratio)
        {
            Bar(dc, x, y, width, height, ratio, 32, Math.Clamp(width / 190, 2, 5), Orange, Track);
        }
        else
        {
            Fill(dc, Rule, x, y, width, height);
            var stroke = SystemParameters.HighContrast ? new Pen(Tone(Track), 2) : TrackHatchPen;
            for (var left = x; left + height < x + width; left += 12)
            {
                dc.DrawLine(stroke, new Point(left, y + height), new Point(left + height, y));
            }

            var noteHeight = Math.Max(14, height);
            var noteWidth = Math.Min(width, 24 + _data.NoGauge.Length * Math.Clamp(noteHeight - 2, 11, 14));
            Fill(dc, Graphite, x + (width - noteWidth) / 2, y, noteWidth, noteHeight);
            Text(dc, _data.NoGauge, Ui, Math.Clamp(noteHeight - 2, 11, 14), Caution,
                x + width * .5, y + noteHeight / 2, noteWidth - 6, center: true);
        }

        if (!ticks || scale.Total is null)
        {
            return;
        }

        var top = y + height + 2;
        var size = Math.Clamp(width * .022, 10.5, 14);
        for (var i = 0; i <= 16; i++)
        {
            if (i % 4 != 0)
            {
                Fill(dc, Rule, x + width * i / 16, top, 1, 3);
                continue;
            }

            var (position, label) = scale.Tick(i / 4);
            var left = x + position * (width - 1);
            Fill(dc, Quiet, left, top, 1, 6);
            Text(dc, label, Mono, size, Quiet, left - (i is 0 or 16 ? 0 : size * label.Length * .29),
                top + size + 1, width * .23, right: i == 16);
        }
    }

    private void AllocationStrip(DrawingContext dc, double x, double width, double top, double height)
    {
        Fill(dc, Rule, x, top, width, 1);
        var size = Math.Clamp(width * .023, 11, 15);
        var y = top + height / 2;
        var left = x + Text(dc, "WDDM", Bold, size, Allocation, x, y) + 7;
        left += Text(dc, _data.Selection, Mono, size, Secondary, left, y) + 8;
        var right = x + width;
        var amount = _data.Current && _data.Mapped ? "전용 " + _data.Dedicated : _data.Dedicated;
        right -= Text(dc, amount, Bold, size * 1.06, _data.Current ? Allocation : Quiet,
            right, y, right - left, true) + 9;

        if (_data.AllocationRatio is double ratio && right > left)
        {
            var barHeight = width < 385 ? 4 : 7;
            Bar(dc, left, y - barHeight / 2.0, right - left, barHeight, ratio,
                width < 385 ? 1 : 16, 2, Allocation, Track);
        }
    }

    private void Compact(DrawingContext dc, double x, double width, double mid, bool showName)
    {
        var size = Math.Clamp(width * .034, 14, showName ? 23 : 19);
        var first = showName ? .345 : 0;
        if (showName)
        {
            Text(dc, $"{_data.Index:00} {_data.Name}", Display, size, Bright, x, mid, width * first - 5);
        }

        var room = width * (1 - first);
        x += width * first;
        var available = room * .36;
        var labelWidth = Text(dc, "여유", Ui, Math.Clamp(size * .84, 11, 15), Secondary, x, mid, available * .38) + 4;
        Value(dc, _data.Free, "GB", size * 1.13, Bright, x + labelWidth, mid, available - labelWidth);
        Text(dc, With(_data.Load, "%"), Display, size, Bright, x + room * .54, mid, room * .17, true);
        Text(dc, With(_data.Temperature, "°C"), Display, size, _data.Hot ? Caution : Temperature,
            x + room * .76, mid, room * .20, true);
        Text(dc, With(_data.Power, "W"), Display, size, Warm, x + room, mid, room * .22, true);
    }

    private void Popup(DrawingContext dc, double w, double h)
    {
        const double pad = 13;
        var width = w - 2 * pad;
        var offset = Text(dc, $"{_data.Index:00}", Mono, 12, Quiet, pad, h * .25) + 9;
        var prefix = "여유 " + _data.FreeLabel;
        var reserve = Text(dc, prefix, Display, 17, Warm, pad + width, h * .25, width * .42, true);
        Text(dc, _data.Name, Display, 18, Bright, pad + offset, h * .25, width - offset - reserve - 8);
        Gauge(dc, pad, h * .47, width, h >= 80 ? 14 : 10, false);
        var mid = h * .81;
        Text(dc, "사용 " + _data.Pair, Mono, 12, Secondary, pad, mid, width * .415);
        Text(dc, "GPU " + With(_data.Load, "%"), Display, 14, Bright, pad + width * .62, mid, width * .19, true);
        Text(dc, With(_data.Temperature, "°C"), Display, 14, _data.Hot ? Caution : Bright,
            pad + width * .8, mid, width * .16, true);
        Text(dc, With(_data.Power, " W"), Display, 14, Bright, pad + width, mid, width * .18, true);
    }
}
