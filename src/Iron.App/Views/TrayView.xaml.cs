using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Iron.App.Hosting;
using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Views;

public partial class TrayView : UserControl
{
    private ShellViewModel? _shell;

    public TrayView()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
        OpenButton.Click += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
        StateButton.Click += (_, _) => Open(vm => vm.OpenDiagnostics());
        TrendButton.Click += (_, _) => Open(Trend);
        DataContextChanged += (_, e) => Connect(e.NewValue as ShellViewModel);
        Loaded += (_, _) => Connect(DataContext as ShellViewModel);
        Unloaded += (_, _) => Connect(null);
        IsVisibleChanged += (_, _) => Refresh();
    }

    public event EventHandler? CloseRequested;
    public event EventHandler? OpenRequested;

    private void Connect(ShellViewModel? vm)
    {
        if (_shell != vm)
        {
            if (_shell is not null)
            {
                _shell.FrameUpdated -= OnFrame;
            }

            _shell = vm;
            if (vm is not null)
            {
                vm.FrameUpdated += OnFrame;
            }
        }

        Refresh();
    }

    private void OnFrame()
    {
        // The tray is created before its HWND first opens. Defer work until it is actually visible.
        if (IsVisible)
        {
            Refresh();
        }
    }

    private void Open(Action<ShellViewModel> select)
    {
        if (_shell is { } vm)
        {
            // Restore first. A refresh while restoring may retire the captured PID or its adapter.
            OpenRequested?.Invoke(this, EventArgs.Empty);
            select(vm);
        }
    }

    private static void Trend(ShellViewModel vm)
    {
        vm.Tab = IronTab.Overview;
        vm.IsTrend = true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.T)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.Key == Key.G)
        {
            Open(Trend);
            e.Handled = true;
        }

        base.OnPreviewKeyDown(e);
    }

    private bool? _lastCompact;
    private Brush? _g1Brush;
    private Brush? _mutedBrush;
    private Brush? _markerBrush;
    private Brush? _dangerBrush;
    private Brush? _okBrush;
    private Brush? _quietBrush;
    private Brush? _lagBrush;

    private Brush DotBrush(SourceState state) => state switch
    {
        SourceState.Live or SourceState.Synthetic => _g1Brush ??= (Brush)FindResource("g1"),
        SourceState.Off or SourceState.Unavailable => _mutedBrush ??= (Brush)FindResource("muted"),
        _ => _markerBrush ??= (Brush)FindResource("marker"),
    };

    private Brush StateBrush(StatusKind status, SourceState signal) => status == StatusKind.Alert
        ? (_dangerBrush ??= (Brush)FindResource("danger"))
        : signal switch
        {
            SourceState.Live or SourceState.Synthetic => _okBrush ??= (Brush)FindResource("ok"),
            SourceState.Off or SourceState.Unavailable => _quietBrush ??= (Brush)FindResource("quiet"),
            _ => _lagBrush ??= (Brush)FindResource("lag"),
        };

    private void Refresh()
    {
        if (_shell is not { } vm || (IsLoaded && !IsVisible))
        {
            return;
        }

        var count = vm.Gpus.Count;
        var compact = count > 2;
        var compactChanged = _lastCompact != compact;
        while (Devices.Children.Count > count * 2)
        {
            Devices.Children.RemoveAt(Devices.Children.Count - 1);
        }

        for (var i = 0; i < count; i++)
        {
            var created = Devices.Children.Count <= i * 2;
            if (created)
            {
                var face = new InstrumentDevice(popup: true);
                var leader = new InstrumentLeader();
                face.Click += (_, _) =>
                {
                    var gpu = face.Device;
                    Open(model => model.JumpToProcess(gpu, null));
                };
                leader.Requested += row => Open(model => model.JumpToProcess(row.Adapter, row.Instance, row.Shown.Id));
                Devices.Children.Add(face);
                Devices.Children.Add(leader);
            }

            var device = (InstrumentDevice)Devices.Children[i * 2];
            var key = (InstrumentLeader)Devices.Children[i * 2 + 1];
            if (created || compactChanged)
            {
                device.Height = compact ? 68 : 89;
                device.Margin = new Thickness(0, i == 0 ? 0 : compact ? 5 : 7, 0, 0);
                key.Height = compact ? 28 : 32;
            }

            var state = InstrumentReading.For(vm, vm.Gpus[i]);
            device.Update(state);
            key.Update(vm, state);
        }

        _lastCompact = compact;

        static string Reading(string label, double? value, string unit, bool tenths = false) =>
            label + "  " + Fmt.Of(value, true, n => (tenths ? Fmt.One(n) : Fmt.Int(n)) + unit);
        var frame = vm.Latest;
        CpuLabel.Text = Reading("CPU", frame?.SystemMeasuring == true ? frame.Cpu.LoadPercent : null, "%");
        RamLabel.Text = Reading("RAM", frame?.SystemMeasuring == true ? frame.Ram.UsedGb : null, " GB", true);
        SsdLabel.Text = Reading("SSD", frame?.Ssd.TemperatureC, "°C");

        StateButton.Foreground = StateBrush(vm.Status, vm.SignalState);
        NvmlDot.Fill = DotBrush(vm.NvmlState);
        WddmDot.Fill = DotBrush(vm.WddmState);
    }

    /// <summary>One ranking link per device. The press captures the exact process instance even across a frame update.</summary>
    private sealed class InstrumentLeader : InstrumentFace
    {
        private static readonly IconPixelsToImageConverter Icons = new();
        private ProcessReading? _row;
        private ProcessReading? _pressed;
        private ImageSource? _icon;
        private string _message = "";
        public event Action<ProcessReading>? Requested;

        public void Update(ShellViewModel vm, InstrumentReading state)
        {
            var row = state.Current && state.Mapped ? vm.Processes.LeaderOn(state.Name) : null;
            var confirmed = state.CanNavigate && row is not null && (vm.IsMockSource || row.StartTicks > 0);
            var message = !state.Current ? vm.WddmLabel + " · 순위 숨김" : !state.Mapped ? "WDDM · 어댑터 매핑 미확인"
                : row is null ? "WDDM · 전용 할당 기록 없음" : row.Name + (confirmed ? "" : !state.CanNavigate ? " · GPU 확인 대기" : " · 식별 대기");
            var icon = row is not null && vm.Processes.IdentityProvider.Identify(row).Icon is { } px
                ? Icons.Convert(px, typeof(ImageSource), this, CultureInfo.InvariantCulture) as ImageSource : null;
            if (_row?.Instance == row?.Instance && _row?.DedicatedGb == row?.DedicatedGb && _row?.AdapterLuid == row?.AdapterLuid
                && _row?.Adapter == row?.Adapter && _message == message && _icon == icon)
            {
                return;
            }

            _row = row;
            _icon = icon;
            _message = message;
            IsEnabled = confirmed;
            Describe($"GPU {state.Index} · {message}" + (row is null ? "" : $" · PID {row.Pid} · 전용 {Fmt.Gb(row.DedicatedGb)}"),
                confirmed ? "본창에서 이 GPU와 프로세스 선택" : "현재 이동할 수 없습니다.");
            InvalidateVisual();
        }

        protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            _pressed = _row;
            base.OnPreviewMouseLeftButtonDown(e);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (!e.IsRepeat && e.Key is Key.Space or Key.Enter)
            {
                _pressed = _row;
            }

            base.OnPreviewKeyDown(e);
        }

        protected override void OnClick()
        {
            var item = _pressed ?? _row;
            _pressed = null;
            if (item is not null)
            {
                Requested?.Invoke(item);
            }

            base.OnClick();
        }

        protected override void Paint(DrawingContext dc, double w, double h)
        {
            Fill(dc, Selected, 0, 0, w, h);
            Fill(dc, Rule, 0, 0, w, 1);
            var y = h / 2;
            if (_row is not null)
            {
                if (_icon is not null)
                {
                    dc.DrawImage(_icon, new Rect(13, y - 8, 16, 16));
                }
                else
                {
                    Text(dc, ">_", Mono, 12, Secondary, 13, y);
                }

                var end = w - 13;
                if (IsEnabled)
                {
                    end -= Text(dc, "→", Ui, 14, Bright, end, y, 18, true) + 8;
                }

                end -= Text(dc, Fmt.Gb(_row.DedicatedGb), Bold, 13, Allocation, end, y, 110, true) + 8;
                Text(dc, _message, Mono, 13, Bright, 36, y, end - 36);
            }
            else
            {
                Text(dc, _message, Mono, 12, Quiet, 13, y, w - 26);
            }
        }
    }
}
