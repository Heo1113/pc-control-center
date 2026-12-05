using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Iron.App.Presentation;

/// <summary>
/// The whole IRON window (and the tray popup): five tabs over one stream of readings. Stage 1: the readings come from
/// <see cref="MockTelemetryProvider"/>; every device action is simulated. WPF-free; the app calls <see cref="Tick"/>
/// on its timer and tests call it directly.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject
{
    public const double GpuBoardScaleW = 540; // RTX 5080 360 W + RTX 5060 Ti 180 W: the board power meter's full scale

    private readonly MockTelemetryProvider _mock;
    private readonly ITelemetrySource _source;
    private readonly IUiScheduler _scheduler;
    private readonly AlertMonitor _alerts = new();
    private readonly History _nvmlPower = new();
    private readonly History _wireViewPower = new();
    private IDisposable? _flashEnd;

    /// <param name="source">Stage 2: the real readers; null = the mock values (Stage 1).</param>
    /// <param name="identities">Stage 2: the real identity of a row; null = mock identities.</param>
    public ShellViewModel(MockTelemetryProvider mock, IUiScheduler scheduler, ITelemetrySource? source = null, IProcessIdentityProvider? identities = null)
    {
        _mock = mock;
        _source = source ?? mock;
        _scheduler = scheduler;
        Processes = identities is null ? new ProcessListViewModel() : new ProcessListViewModel { IdentityProvider = identities };
        Gpus = new[] { new GpuCardViewModel(0), new GpuCardViewModel(1) }; // an array: XAML binds Gpus[0], Gpus[1]
        // the mock names the simulated PC; real data names what Windows reports (IRON-06)
        Cpu = new SystemTileViewModel(_source.IsMock ? "CPU (9800X3D)" : "CPU");
        Ram = new SystemTileViewModel("시스템 RAM");
        Ssd = new SystemTileViewModel("NVMe SSD");
        Board = new SystemTileViewModel("GPU 보드 전력");
        SystemTiles = [Cpu, Ram, Ssd, Board];
        // real data: IRON never opens the WireView USB port (HWiNFO reads it), so no other program can hold it "against" IRON
        WireView = new WireViewViewModel(scheduler, () => _source.IsMock && _mock.State.WireViewPortBusy, Reevaluate) { SimulatedUsb = _source.IsMock };
        GpuTemperatureLimit = new NumericSetting("GPU 온도 UI 주의 기준", "°C", 55, 95, 72, 0, _ => Reevaluate());
        PinCurrentLimit = new NumericSetting("WireView 핀 전류 UI 주의 기준", "A", 4.0, 9.0, 7.0, 1, _ => Reevaluate());
        Tariff = new NumericSetting("전기요금 단가", "₩/kWh", 0, 2000, 185, 0, _ => Reevaluate());
        // the window's refresh only: NVML/Windows (1 s), WDDM (2 s) and HWiNFO (1 s) keep their own periods (IRON-07)
        IntervalMs = new NumericSetting("화면 갱신 주기", "ms", 500, 5000, 1000, 0, v => IntervalChanged?.Invoke(TimeSpan.FromMilliseconds(v)));
        _mock.State.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(MockSummary));
            RefreshNow();
        };
    }

    /// <summary>The collection interval changed (the app restarts its timer).</summary>
    public event Action<TimeSpan>? IntervalChanged;

    public MockState Mock => _mock.State;

    public IReadOnlyList<GpuCardViewModel> Gpus { get; }
    public SystemTileViewModel Cpu { get; }
    public SystemTileViewModel Ram { get; }
    public SystemTileViewModel Ssd { get; }
    public SystemTileViewModel Board { get; }
    public IReadOnlyList<SystemTileViewModel> SystemTiles { get; }
    public ProcessListViewModel Processes { get; }

    /// <summary>False with Stage 2's real readers: the mock switch panel then does nothing and is disabled.</summary>
    public bool IsMockSource => _source.IsMock;

    /// <summary>Tooltip of the title-bar data switch: the mock shortcuts, or the state of each real source.</summary>
    public string SourceToolTip => _source.Describe();
    public WireViewViewModel WireView { get; }
    public FluxViewModel Flux { get; } = new();

    public NumericSetting GpuTemperatureLimit { get; }
    public NumericSetting PinCurrentLimit { get; }
    public NumericSetting Tariff { get; }
    public NumericSetting IntervalMs { get; }

    public TelemetryFrame? Latest { get; private set; }

    // ---- navigation and layout ---------------------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverview), nameof(IsProcesses), nameof(IsPower), nameof(IsDevices), nameof(IsSettings))]
    public partial IronTab Tab { get; set; } = IronTab.Overview;

    public bool IsOverview => Tab == IronTab.Overview;
    public bool IsProcesses => Tab == IronTab.Processes;
    public bool IsPower => Tab == IronTab.Power;
    public bool IsDevices => Tab == IronTab.Devices;
    public bool IsSettings => Tab == IronTab.Settings;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GpuColumns), nameof(SystemColumns), nameof(WorkSideBySide), nameof(WorkFirstShare), nameof(PanelsSideBySide),
        nameof(IsFull), nameof(IsCompact), nameof(IsNarrow), nameof(PanelColumns), nameof(PowerTabLabel), nameof(DevicesTabLabel), nameof(MockButtonLabel),
        nameof(StatusDisplayText))]
    public partial LayoutMode Layout { get; set; } = LayoutMode.Full;

    public int GpuColumns => LayoutRules.GpuColumns(Layout);
    public int SystemColumns => LayoutRules.SystemColumns(Layout);
    public bool WorkSideBySide => LayoutRules.WorkAreaSideBySide(Layout);
    public double WorkFirstShare => LayoutRules.WorkAreaFirstShare(Layout);
    public bool PanelsSideBySide => LayoutRules.PanelsSideBySide(Layout);
    public int PanelColumns => PanelsSideBySide ? 2 : 1;

    // Below 960 DIP the title bar keeps every switch by shortening the longest labels.
    public string PowerTabLabel => IsNarrow ? "전력" : "전력 · WireView";
    public string DevicesTabLabel => IsNarrow ? "장치" : "외부 장치";
    public string MockButtonLabel => _source.IsMock ? (IsNarrow ? "모의" : "모의 데이터") : (IsNarrow ? "실측" : "실측 데이터");
    public string StatusDisplayText => IsNarrow ? _statusShort : StatusText;

    private string _statusShort = StatusRules.LoadingText;
    public bool IsFull => Layout == LayoutMode.Full;
    public bool IsCompact => Layout == LayoutMode.Compact;
    public bool IsNarrow => Layout == LayoutMode.Narrow;

    /// <summary>The window fills the work area (true) or its half (false); the title bar button switches.</summary>
    [ObservableProperty] public partial bool IsHalfWidth { get; set; }

    // ---- status ------------------------------------------------------------------------------------------------------

    [ObservableProperty] public partial StatusKind Status { get; private set; } = StatusKind.Loading;
    [ObservableProperty] public partial string StatusText { get; private set; } = StatusRules.LoadingText;

    // ---- power -------------------------------------------------------------------------------------------------------

    [ObservableProperty] public partial string TotalPowerText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial bool TotalPowerPartial { get; private set; }
    [ObservableProperty] public partial string CostPerHourText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string PowerNote { get; private set; } = "";
    [ObservableProperty] public partial string NvmlBoardText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string SlotDeltaText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial double?[] NvmlPowerTrend { get; private set; } = [];
    [ObservableProperty] public partial double?[] WireViewPowerTrend { get; private set; } = [];

    // ---- settings (Stage 1: kept in memory only) ---------------------------------------------------------------------

    /// <summary>Closing the window (✕) keeps IRON in the tray. Default on.</summary>
    [ObservableProperty] public partial bool CloseToTray { get; set; } = true;

    /// <summary>Start in the tray at Windows sign-in. Stage 1 only remembers the switch; nothing is registered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoStartNote))]
    public partial bool AutoStartMock { get; set; }

    public string AutoStartNote => AutoStartMock
        ? "모의: 켜짐으로 표시만 합니다. Stage 1은 시작 프로그램(Run 키·작업 스케줄러)에 아무것도 등록하지 않습니다."
        : "기본 꺼짐. 실기 검증을 마친 뒤 켜세요. Stage 1은 시작 프로그램에 아무것도 등록하지 않습니다.";

    // ---- tray --------------------------------------------------------------------------------------------------------

    [ObservableProperty] public partial string TrayToolTip { get; private set; } = "IRON";
    [ObservableProperty] public partial string TrayWireViewText { get; private set; } = Fmt.Missing;

    // ---- mock --------------------------------------------------------------------------------------------------------

    public string MockSummary
    {
        get
        {
            var preset = Mock.CurrentPreset switch
            {
                MockPreset.Normal => "정상",
                MockPreset.Alert => "오류/불균형",
                MockPreset.Disconnected => "미연결",
                MockPreset.Loading => "로딩",
                _ => "사용자 조합",
            };
            return $"모의 상태: {preset}" + (WireView.Port != PortState.Active ? " · WireView USB 해제" : "");
        }
    }

    public ObservableCollection<string> RecentActions { get; } = [];

    [RelayCommand]
    public void SelectTab(string? tab)
    {
        if (tab is not null && AppOptions.TryTab(tab, out var t))
        {
            Tab = t;
        }
    }

    [RelayCommand]
    public void ApplyPreset(string? preset)
    {
        var p = preset?.ToLowerInvariant() switch
        {
            "alert" => MockPreset.Alert,
            "disconnected" => MockPreset.Disconnected,
            "loading" => MockPreset.Loading,
            _ => MockPreset.Normal,
        };
        Mock.Apply(p);
        Log(p switch
        {
            MockPreset.Alert => "오류/불균형 적용 (5080 76°C · P3 7.94 A · 5060 Ti 전력 누락)",
            MockPreset.Disconnected => "미연결 적용",
            MockPreset.Loading => "로딩 적용",
            _ => "정상 적용",
        });
    }

    /// <summary>
    /// RELEASE USB / F9 hand the WireView's COM port to the maker's app in the mock only. With real data IRON never opens
    /// that port (HWiNFO reads the WireView), so there is nothing to release: the command is off (IRON-05).
    /// </summary>
    public bool CanToggleUsb => _source.IsMock;

    /// <summary>Tooltip of the USB buttons with real data (they are disabled; the tooltip says why).</summary>
    public const string RealUsbToolTip = "실측 모드: IRON은 WireView USB(COM) 포트를 열지 않습니다. 값은 HWiNFO를 통해 읽으므로 해제할 포트가 없습니다.";

    public string UsbToolTipOverview => _source.IsMock ? "WireView Pro II COM 포트를 공식 앱에 양보 / 다시 사용 (Stage 1: 모의)" : RealUsbToolTip;
    public string UsbToolTipPower => _source.IsMock ? "RELEASE USB: 읽기를 멈추고 COM 포트를 닫아 공식 앱에 양보 · RESUME: 다시 연결 (Stage 1: 모의, 실제 포트를 열지 않음)" : RealUsbToolTip;
    public string UsbToolTipDevices => _source.IsMock ? "Stage 1: 모의 동작 (실제 COM 포트를 열거나 닫지 않음)" : RealUsbToolTip;

    /// <summary>The devices view's footnote: what IRON does not touch.</summary>
    public string DevicesFootnote => _source.IsMock
        ? "Stage 1: 실제 USB 장치(Antec FLUX PRO, WireView Pro II)에 접근하지 않습니다. 기존 iUnity·WireView 공식 앱은 삭제하거나 자동 시작을 끄지 마세요."
        : "실측 모드: IRON은 USB 장치(Antec FLUX PRO, WireView Pro II)와 직접 통신하지 않습니다(직접 USB 통신 미구현). WireView 값은 HWiNFO REST로만 읽습니다. 기존 iUnity·WireView 공식 앱은 삭제하거나 자동 시작을 끄지 마세요.";

    /// <summary>Where the WireView values come from (the power view's source line).</summary>
    public string WireViewSourceText => _source.IsMock ? "출처: WIREVIEW USB" : "출처: HWiNFO REST";

    [ObservableProperty] public partial string GpuLabel0 { get; private set; } = "RTX 5080";
    [ObservableProperty] public partial string GpuLabel1 { get; private set; } = "RTX 5060 Ti";
    [ObservableProperty] public partial string WireViewTitle { get; private set; } = "WireView Pro II Wired · RTX 5080 SOLID OC";
    [ObservableProperty] public partial string AttachedBoardLabel { get; private set; } = "RTX 5080 보드 전력";
    [ObservableProperty] public partial string AttachedTrendLabel { get; private set; } = "5080 NVML";
    [ObservableProperty] public partial string AttachedCardName { get; private set; } = "ZOTAC RTX 5080 SOLID OC";

    /// <summary>
    /// Device names shown in fixed places (tray rows, power view, devices view). The mock keeps the simulated PC's names;
    /// real data shows the GPUs NVML reports, and "연결 GPU 미확인" where only the WireView's card would be named (IRON-06/10).
    /// </summary>
    private void UpdateDeviceLabels(TelemetryFrame frame)
    {
        if (_source.IsMock)
        {
            return;
        }

        GpuLabel0 = frame.Gpus.Count > 0 ? frame.Gpus[0].Name : "GPU 없음";
        GpuLabel1 = frame.Gpus.Count > 1 ? frame.Gpus[1].Name : "GPU 없음";
        var attached = frame.WireView.AttachedGpuIndex is int ai && ai >= 0 && ai < frame.Gpus.Count ? frame.Gpus[ai].Name : null;
        WireViewTitle = "WireView Pro II · " + (attached ?? "연결 GPU 미확인");
        AttachedBoardLabel = attached is null ? "보드 전력 (연결 GPU 미확인)" : attached + " 보드 전력";
        AttachedTrendLabel = attached is null ? "NVML (연결 GPU 미확인)" : ProcessRowViewModel.Short(attached) + " NVML";
        AttachedCardName = attached ?? "연결 GPU 미확인 (HWiNFO 경유)";
        for (var i = 0; i < Gpus.Count; i++)
        {
            if (i >= frame.Gpus.Count && Gpus[i].Name.Length == 0)
            {
                Gpus[i].Apply(new GpuReading { Index = i, Name = "감지된 GPU 없음" }, false, false);
            }
        }

        Processes.SetGpus(frame.Gpus.Select(x => x.Name).ToList());
    }

    [RelayCommand(CanExecute = nameof(CanToggleUsb))]
    public void ToggleUsb()
    {
        if (!CanToggleUsb)
        {
            return; // the tray menu and F9 call this directly: real data has no port to hand over (IRON-05 re-audit)
        }

        WireView.ToggleHandover();
        Log(WireView.Port is PortState.Releasing or PortState.Released ? "WireView USB 해제 (모의)" : "WireView 재개 (모의)");
    }

    /// <summary>A 1.5 s pin spike: the pin flashes red while it lasts, but the warning never latches (3 readings needed).</summary>
    [RelayCommand]
    public void FlashImbalance()
    {
        var now = _scheduler.Now;
        _mock.StartPinSpike(now, TimeSpan.FromSeconds(1.5));
        _flashEnd?.Dispose();
        _flashEnd = _scheduler.Schedule(TimeSpan.FromSeconds(1.5) + TimeSpan.FromMilliseconds(20), RefreshNow);
        Log("1.5초 불균형 플래시 (P3 7.6 A, 3회 연속이 아니므로 경고 LED는 켜지지 않음)");
        RefreshNow();
    }

    /// <summary>One reading of the sensors (the app's timer). Counts toward the 3-reading pin confirmation.</summary>
    public void Tick()
    {
        Ingest(_source.Next(_scheduler.Now), counts: true);
        if (!_source.IsMock)
        {
            OnPropertyChanged(nameof(SourceToolTip));
        }
    }

    /// <summary>
    /// Shows the effect of a switch at once (a mock state, the USB handover): a fresh reading of the same moment that
    /// does not count as one of the three readings that confirm a pin warning.
    /// </summary>
    public void RefreshNow() => Ingest(_source.Next(_scheduler.Now), counts: false);

    /// <summary>Re-applies the last reading (a threshold or the tariff changed): colors follow the new value at once.</summary>
    public void Reevaluate()
    {
        if (Latest is { } frame)
        {
            Apply(frame, counts: false);
        }
    }

    private void Ingest(TelemetryFrame frame, bool counts)
    {
        Latest = frame;
        if (counts)
        {
            var attachedPower = frame.WireView.AttachedGpuIndex is int ai && ai >= 0 && ai < frame.Gpus.Count ? frame.Gpus[ai].PowerW : null;
            _nvmlPower.Add(frame.Timestamp, attachedPower);
            _wireViewPower.Add(frame.Timestamp, frame.WireView.Connected && WireView.Port == PortState.Active ? frame.WireView.PowerW : null);
            Processes.Apply(frame.Processes, frame.Phase, frame.ProcessesUnavailableReason, frame.Timestamp);
        }
        else if (frame.Phase != SensorPhase.Ready || Processes.Rows.Count == 0)
        {
            Processes.Apply(frame.Processes, frame.Phase, frame.ProcessesUnavailableReason, frame.Timestamp);
        }

        Apply(frame, counts);
    }

    private long? _lastPinSample;

    private void Apply(TelemetryFrame frame, bool counts)
    {
        var tempLimit = GpuTemperatureLimit.Value;
        var pinLimit = PinCurrentLimit.Value;
        var measuring = frame.Phase == SensorPhase.Ready;

        // GPU temperature warning (NVML): independent of WireView.
        _alerts.EvaluateGpus(frame.Gpus, tempLimit);
        for (var i = 0; i < Gpus.Count; i++)
        {
            // a card the frame has no reading for (NVML lost the GPU, a stopped or stale reader) shows N/A, not its last values
            Gpus[i].Apply(i < frame.Gpus.Count ? frame.Gpus[i] : new GpuReading { Index = i, Name = Gpus[i].Name },
                i < frame.Gpus.Count && i < _alerts.GpuHot.Count && _alerts.GpuHot[i], measuring);
        }

        // WireView pin warning: only while IRON reads the device; a released or missing port clears it at once.
        var reading = frame.WireView.Connected && WireView.Port == PortState.Active;
        if (!reading)
        {
            _alerts.ResetPins();
            _lastPinSample = null; // after a gap in telemetry the next reading cannot follow the last one
        }
        else if (frame.WireView.PinRun is { } run)
        {
            // Stage 2: the provider saw every HWiNFO measurement and kept the consecutive ones; the window timer counts nothing
            _alerts.EvaluatePinRun(run, pinLimit, frame.WireView.PinCurrentsA);
        }
        else
        {
            // simulation / hand-made frames: only the next sample number advances the 3-reading confirmation (IRON-02). The
            // same number again (a UI tick faster than the sensor, a re-evaluation) never adds; a jump (1 → 3: a reading was not
            // seen) or an unknown number restarts the count at this reading
            var id = frame.WireView.SampleId;
            var step = !counts || (id is long same && same == _lastPinSample) ? PinStep.Same
                : id is long next && _lastPinSample is long last && next == last + 1 ? PinStep.Next
                : PinStep.Restart;
            if (step != PinStep.Same)
            {
                _lastPinSample = id;
            }

            _alerts.AddPinReading(frame.WireView.PinCurrentsA, pinLimit, step);
        }
        WireView.Apply(frame.WireView, frame.Phase, _alerts, pinLimit, frame.Devices);

        var status = StatusRules.For(frame.Phase, _alerts.AnyGpuHot, WireView.PinAlert);
        Status = status.Kind;
        _statusShort = status.ShortText;
        StatusText = status.Text;
        OnPropertyChanged(nameof(StatusDisplayText));

        // System modules.
        if (!_source.IsMock)
        {
            Cpu.Label = frame.Cpu.Name is { Length: > 0 } cpuName ? $"CPU ({cpuName})" : "CPU";
        }

        // package power from HWiNFO when it is mapped (IRON-10); the mock has none, so its tile is unchanged
        Cpu.Set(Fmt.Percent2(frame.Cpu.LoadPercent),
            Fmt.Celsius(frame.Cpu.TctlC) + (frame.Cpu.PackagePowerW is double pkg ? " · " + Fmt.Int(pkg) + "W" : ""),
            frame.Cpu.LoadPercent / 100.0);
        Ram.Set(frame.Ram.UsedGb is double used
                ? frame.Ram.TotalGb is double totalRam ? $"{Fmt.Int(used)} / {Fmt.Int(totalRam)} GB" : $"{Fmt.Int(used)} GB / {Fmt.Unknown}"
                : Fmt.Missing,
            "", frame.Ram.TotalGb is > 0 ? frame.Ram.UsedGb / frame.Ram.TotalGb : null);
        Ssd.Set(Fmt.Celsius(frame.Ssd.TemperatureC), frame.Ssd.ReadMBps is double mb ? Fmt.Int(mb) + "MB/s" : "", frame.Ssd.TemperatureC / 100.0,
            toolTip: _source.IsMock ? null
                : "온도: HWiNFO가 보고한 NVMe 중 가장 높은 값 · 읽기: Windows 모든 물리 디스크 합계(PhysicalDisk _Total, 1 MB = 1,048,576 바이트). 드라이브별 값이 아닙니다.");

        var total = PowerTotal.Of(frame.Gpus);
        var rate = (decimal)Tariff.Value;
        if (!measuring)
        {
            Board.Set(Fmt.Missing, "", null);
            TotalPowerText = Fmt.Missing;
            TotalPowerPartial = false;
            CostPerHourText = Fmt.Missing;
            PowerNote = frame.Phase == SensorPhase.Initializing ? "센서 초기화 중입니다." : "GPU 센서가 연결되지 않아 전력을 표시하지 않습니다.";
        }
        else if (total.TotalW is double w)
        {
            // meter scale: the mock's cards (360 + 180 W); real data the sum of the GPUs' NVML power limits, no meter without them
            var scale = _source.IsMock ? GpuBoardScaleW
                : frame.Gpus.Count > 0 && frame.Gpus.All(g => g.PowerLimitW is > 0) ? frame.Gpus.Sum(g => g.PowerLimitW!.Value) : (double?)null;
            Board.Set($"{Fmt.Int(w)} W", "", scale is double sc ? w / sc : null,
                toolTip: "NVML 보드 전력 합계 (" + (_source.IsMock ? "RTX 5080 + RTX 5060 Ti" : string.Join(" + ", frame.Gpus.Select(g => g.Name))) + ")");
            TotalPowerText = $"{Fmt.Int(w)} W";
            TotalPowerPartial = false;
            CostPerHourText = $"{Fmt.Krw(total.CostPerHour(rate)!.Value)} ₩/h";
            PowerNote = "시간당 요금은 GPU 보드 전력 × 단가로 낸 추정치입니다 (PC 전체 전력 아님).";
        }
        else
        {
            Board.Set("일부 미확인", "", null, warning: true,
                toolTip: $"전력을 보고한 GPU {total.Reported}/{total.Expected}개 — 합계를 만들지 않습니다 (0 W로 간주하지 않음).");
            TotalPowerText = "일부 미확인";
            TotalPowerPartial = true;
            CostPerHourText = "미합산";
            PowerNote = $"GPU {total.Expected}개 중 {total.Expected - total.Reported}개의 전력 값이 없어 합계 전력과 요금을 계산하지 않습니다.";
        }

        // NVML board power next to the WireView, and their difference, only for the GPU the WireView is known to sit on
        // (IRON-10): Stage 2 does not know it, so nothing is subtracted from another card's power
        var attached = frame.WireView.AttachedGpuIndex is int ai && ai >= 0 && ai < frame.Gpus.Count ? frame.Gpus[ai] : null;
        NvmlBoardText = measuring && attached is not null ? Fmt.Watts(attached.PowerW).Replace("W", " W", StringComparison.Ordinal) : Fmt.Missing;
        SlotDeltaText = measuring && WireView.IsReading && attached?.PowerW is double nv && WireView.PowerW is double wv
            ? (nv - wv).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " W"
            : Fmt.Missing;
        UpdateDeviceLabels(frame);
        NvmlPowerTrend = _nvmlPower.Snapshot(frame.Timestamp);
        WireViewPowerTrend = _wireViewPower.Snapshot(frame.Timestamp);

        Flux.Apply(frame);

        // Tray.
        TrayWireViewText = WireView.IsReading ? $"{WireView.PowerText} W · {Fmt.Celsius(frame.WireView.ConnectorInC)}" : WireView.StateText;
        var g = Gpus;
        TrayToolTip = _source.IsMock
            ? Truncate($"IRON · {StatusText} · 5080 {g[0].TemperatureText} · 5060 Ti {g[1].TemperatureText} · 모의 데이터", 120)
            : Truncate($"IRON · {StatusText} · " + string.Concat(frame.Gpus.Select((x, i) => $"{ProcessRowViewModel.Short(x.Name)} {Fmt.Celsius(x.TemperatureC)} · ")) + "실측 데이터", 120);
        OnPropertyChanged(nameof(MockSummary));
    }

    private void Log(string action)
    {
        RecentActions.Insert(0, $"{_scheduler.Now.ToLocalTime():HH:mm:ss}  {action}");
        while (RecentActions.Count > 6)
        {
            RecentActions.RemoveAt(RecentActions.Count - 1);
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
