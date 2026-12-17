using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Iron.App.Presentation;

namespace Iron.App.Views;

/// <summary>Keep one surface per adapter. A collapsed tab and a hidden main window do no painting work.</summary>
public sealed class InstrumentPanel : StackPanel
{
    private readonly Grid _deck = new();
    private readonly ScrollViewer _viewport;
    private readonly UniformGrid _hosts = new() { Columns = 3 };
    private ShellViewModel? _shell;
    private InstrumentLayout? _layout;
    internal event Action? RamRequested;

    public InstrumentPanel()
    {
        _viewport = new ScrollViewer
        {
            Content = _deck,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
        };
        Children.Add(_viewport);
        Children.Add(_hosts);
        for (var index = 0; index < 3; index++)
        {
            var host = new InstrumentHost(index);
            bool isRam = index == 1;
            host.Click += (_, _) =>
            {
                if (isRam && _shell?.Latest?.Dimms is not null) RamRequested?.Invoke();
                else _shell?.OpenDiagnostics();
            };
            _hosts.Children.Add(host);
        }

        DataContextChanged += (_, e) => Connect(e.NewValue as ShellViewModel);
        Loaded += (_, _) => Connect(DataContext as ShellViewModel);
        Unloaded += (_, _) => Connect(null);
        IsVisibleChanged += (_, _) => Refresh();
    }

    private void Connect(ShellViewModel? shell)
    {
        if (_shell != shell)
        {
            if (_shell is { } old)
            {
                old.FrameUpdated -= Refresh;
                old.PropertyChanged -= ViewChanged;
                old.Processes.PropertyChanged -= SelectionChanged;
            }

            _shell = shell;
            if (_shell is { } vm)
            {
                vm.FrameUpdated += Refresh;
                vm.PropertyChanged += ViewChanged;
                vm.Processes.PropertyChanged += SelectionChanged;
            }
        }

        Refresh();
    }

    private void ViewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.IsWindowVisible) or nameof(ShellViewModel.LayoutWidth)
            or nameof(ShellViewModel.ClientHeight) or nameof(ShellViewModel.IsTrend) or nameof(ShellViewModel.Tab))
        {
            Refresh();
        }
    }

    private void SelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProcessListViewModel.Selected) or nameof(ProcessListViewModel.Filter))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        if (_shell is not { IsWindowVisible: true } vm || (IsLoaded && !IsVisible))
        {
            return;
        }

        var count = vm.Gpus.Count;
        var layout = InstrumentLayout.Fit(vm.LayoutWidth, vm.ClientHeight, count, vm.IsProcesses);
        _viewport.Visibility = vm.IsTrend ? Visibility.Collapsed : Visibility.Visible;
        _hosts.Height = layout.HostHeight;
        foreach (InstrumentHost host in _hosts.Children)
        {
            host.Update(vm);
        }

        if (vm.IsTrend)
        {
            return;
        }

        if (_layout != layout || count != _deck.Children.Count)
        {
            ArrangeDevices(count, layout);
            _layout = layout;
        }

        for (var i = 0; i < count; i++)
        {
            var device = (InstrumentDevice)_deck.Children[i];
            device.Update(InstrumentReading.For(vm, vm.Gpus[i]), layout);
        }
    }

    private void ArrangeDevices(int count, InstrumentLayout layout)
    {
        var (columns, gap, height) = (layout.Columns, layout.Gap, layout.SlabHeight);
        _viewport.MaxHeight = 2 * height + gap + 1;
        _viewport.Margin = new Thickness(0, 0, 0, Math.Clamp(Math.Round(layout.HostHeight * .16), 5, 12));
        _deck.ColumnDefinitions.Clear();
        _deck.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++)
        {
            _deck.ColumnDefinitions.Add(new ColumnDefinition());
        }

        while (_deck.Children.Count > count)
        {
            _deck.Children.RemoveAt(_deck.Children.Count - 1);
        }

        for (var i = 0; i < count; i++)
        {
            if (_deck.Children.Count <= i)
            {
                var face = new InstrumentDevice();
                face.Click += (_, _) => _shell?.JumpToProcess(face.Device, null);
                _deck.Children.Add(face);
            }

            var child = (InstrumentDevice)_deck.Children[i];
            var row = i / columns;
            var col = i % columns;
            if (col == 0)
            {
                _deck.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            Grid.SetRow(child, row);
            Grid.SetColumn(child, col);
            child.Height = height;
            child.Margin = new Thickness(gap * col / columns, row == 0 ? 0 : gap, gap * (columns - col - 1) / columns, 0);
        }
    }
}

internal sealed class InstrumentHost(int index) : InstrumentFace
{
    private static readonly Geometry[] Icons =
    [
        Glyph("M3,3H15V15H3Z M6,6H12V12H6Z M6,0V3 M12,0V3 M6,15V18 M12,15V18 M0,6H3 M0,12H3 M15,6H18 M15,12H18"),
        Glyph("M1,4H17V13H1Z M4,7V10 M7,7V10 M10,7V10 M13,7V10 M5,13V16 M8,13V16 M11,13V16 M14,13V16"),
        Glyph("M1,11L4,3H14L17,11V15H1Z M1,11H17 M4,13H6 M8,13H9"),
    ];

    private static Geometry Glyph(string path)
    {
        var data = Geometry.Parse(path);
        data.Freeze();
        return data;
    }

    private static readonly Pen IconPen = FrozenPen(Fore, 1.4);

    private readonly string _name = index switch { 0 => "CPU", 1 => "RAM", _ => "SSD" };
    private readonly string _unit = index switch { 0 => "%", 1 => "GB", _ => "°C" };
    private (string Value, string Note, double? Ratio, string? Help) _reading;
    private TranslateTransform? _iconTransform;
    private double _iconX = double.NaN;
    private double _iconY = double.NaN;
    protected override bool Light => true;

    public void Update(ShellViewModel vm)
    {
        var f = vm.Latest;
        var live = f?.SystemMeasuring == true;
        static string Of(double? number, string unit = "") => Fmt.Of(number, true, n => Fmt.Int(n) + unit);

        var ram = new MemoryScale(live ? f?.Ram.UsedGb : null, live ? f?.Ram.TotalGb : null);
        var reading = index switch
        {
            0 => (Of(live ? f?.Cpu.LoadPercent : null), vm.Cpu.Sub,
                live ? f?.Cpu.LoadPercent / 100 : null, vm.Cpu.Label + " · " + vm.Cpu.Sub),
            1 => (ram.Used.HasValue ? Fmt.One(ram.Used) : Fmt.Unknown,
                "/ " + Of(ram.Total, " GB") + (f?.Dimms is { } d ? " · " + d.Summary : ""),
                ram.Ratio, vm.Ram.ToolTip ?? vm.Ram.Sub),
            _ => (Of(f?.Ssd.TemperatureC), "읽기 " + Of(live ? f?.Ssd.ReadMBps : null, " MB/s"), null, vm.Ssd.ToolTip),
        };

        if (_reading != reading)
        {
            _reading = reading;
            Describe($"{_name}  {_reading.Value}{(_reading.Value == Fmt.Unknown ? "" : _unit)}  {_reading.Note}",
                (string.IsNullOrEmpty(_reading.Help) ? "" : _reading.Help + "\n") +
                (index == 1 && f?.Dimms is not null ? "클릭 · CPU와 램 온도 추세" : "수집 상태 열기"));
            InvalidateVisual();
        }
    }

    protected override void Paint(DrawingContext dc, double w, double h)
    {
        Fill(dc, Shade, 0, 0, w, h);
        Fill(dc, Edge, 0, 0, w, 1);
        Fill(dc, Edge, 0, h - 1, w, 1);
        if (index != 0)
        {
            Fill(dc, Edge, 0, h * .19, 1, h * .62);
        }

        if (string.IsNullOrEmpty(_reading.Value) || w < 120)
        {
            return;
        }

        var pad = Math.Clamp(.04 * w, 9, 20);
        var font = Math.Clamp(.032 * w, 12, 17);
        var x = pad;
        var y = h * .5;
        if (w >= 282)
        {
            var iy = y - 9;
            if (_iconTransform is null || _iconX != pad || _iconY != iy)
            {
                var t = new TranslateTransform(pad, iy);
                t.Freeze();
                _iconTransform = t;
                _iconX = pad;
                _iconY = iy;
            }

            dc.PushTransform(_iconTransform);
            dc.DrawGeometry(null, SystemParameters.HighContrast ? new Pen(Tone(Fore), 1.4) : IconPen, Icons[index]);
            dc.Pop();
            x += 28;
        }

        x += Text(dc, _name, Bold, font, Fore, x, y) + 8;
        x += Value(dc, _reading.Value, _unit, Math.Min(h * .63, Math.Clamp(w * .063, 20, 34)),
            Fore, x, y, w * .41, unitRatio: .58) + 8;
        var rest = w - pad - x;
        var note = _reading.Note;
        if (index == 1 && rest < 153)
        {
            int split = note.IndexOf(" · ", StringComparison.Ordinal);
            if (split > 0) note = note[(split + 3)..];
        }
        x += Text(dc, note, Ui, font * .93, Muted, x, y, rest) + 12;
        if (_reading.Ratio is >= 0 and <= 1 and double fraction && w > 325 && w - x - pad >= 48)
        {
            var width = Math.Min(.24 * w, w - x - pad);
            Bar(dc, w - width - pad, y - 4, width, 8, fraction, 16, 2, HostFill, HostTrack);
        }
    }
}
