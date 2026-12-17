using System.Globalization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Iron.Stage2;

namespace Iron.App.Presentation;

/// <summary>One data source in 설정 › 진단 (and a line of the status tooltip when it is not live).</summary>
public sealed record SourceRowViewModel(string Name, string StateText, string? Detail, bool IsLive, StatusKind Led);

/// <summary>
/// The whole IRON window (and the tray popup) over one stream of readings: real data by default (Stage 2 readers), the mock
/// values as a developer mode. Tabs: 개요 · 프로세스 · 설정, plus 전력 · WireView and 외부 장치 when the external devices are
/// shown (<see cref="ShowExternalDevices"/>, default off). WPF-free; the app calls <see cref="Tick"/> on its timer and tests
/// call it directly.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject
{
    /// <summary>The window's refresh while it is hidden or minimized and the tray popup is closed (at least this long).</summary>
    public static readonly TimeSpan BackgroundInterval = TimeSpan.FromSeconds(3);

    public const string AutoStartNote = "시작 프로그램 등록은 지원하지 않습니다 (IRON은 레지스트리·작업 스케줄러를 바꾸지 않음)";
    public const string MissingChipText = "일부 값 N/A";
    public const string TariffUnsetText = "단가 미설정";
    public const string GpuCheckingText = "GPU 확인 중...";
    public const string GpuNotFoundText = "GPU를 찾지 못했습니다";

    private readonly MockTelemetryProvider _mock;
    private readonly ITelemetrySource _source;
    private readonly IUiScheduler _scheduler;
    private readonly AlertMonitor _alerts = new();
    private readonly History _nvmlPower = new();
    private readonly History _wireViewPower = new();
    private IDisposable? _flashEnd;
    private int _knownGpuCount;
    private bool _restoring;
    private bool? _savedExternal; // the saved value while a run overrides ShowExternalDevices (never written back)

    /// <param name="source">The real readers (Stage 2); null = the mock values.</param>
    /// <param name="identities">Stage 2: the real identity of a row; null = mock identities.</param>
    public ShellViewModel(MockTelemetryProvider mock, IUiScheduler scheduler, ITelemetrySource? source = null, IProcessIdentityProvider? identities = null)
    {
        _mock = mock;
        _source = source ?? mock;
        _scheduler = scheduler;
        Processes = identities is null ? new ProcessListViewModel() : new ProcessListViewModel { IdentityProvider = identities };
        var first = new GpuCardViewModel(0);
        first.SetPlaceholder(GpuCheckingText);
        Gpus = [first];
        TrayGpus = [first];
        // the mock names the simulated PC; real data names what Windows reports (IRON-06)
        Cpu = new SystemTileViewModel(_source.IsMock ? "CPU (9800X3D)" : "CPU");
        Ram = new SystemTileViewModel("시스템 RAM");
        Ssd = new SystemTileViewModel("SSD");
        Board = new SystemTileViewModel("GPU 전력");
        SystemTiles = [Cpu, Ram, Ssd, Board];
        // real data: IRON never opens the WireView USB port (HWiNFO reads it), so no other program can hold it "against" IRON
        WireView = new WireViewViewModel(scheduler, () => _source.IsMock && _mock.State.WireViewPortBusy, Reevaluate) { SimulatedUsb = _source.IsMock };
        GpuTemperatureLimit = new NumericSetting("GPU 온도 UI 주의 기준", "°C", 55, 95, 72, 0, _ => SettingApplied());
        PinCurrentLimit = new NumericSetting("WireView 핀 전류 UI 주의 기준", "A", 4.0, 9.0, 7.0, 1, _ => SettingApplied());
        // no default tariff: the cost appears only once the user enters their rate (nothing is assumed)
        Tariff = NumericSetting.Optional("전기요금 단가", "₩/kWh", 0, 2000, 0, _ => SettingApplied());
        // the window's refresh only: NVML/Windows (1 s), WDDM (2 s) and HWiNFO (1 s) keep their own periods (IRON-07)
        IntervalMs = new NumericSetting("화면 갱신 주기", "ms", 500, 5000, 1000, 0, _ =>
        {
            IntervalChanged?.Invoke(EffectiveInterval);
            NotifySettingsChanged();
        });
        TrendA = new TrendPanelViewModel(TrendMetric.Load, TrendMetric.Temperature);
        TrendB = new TrendPanelViewModel(TrendMetric.Vram, TrendMetric.Power);
        PowerTrend = new TrendPanelViewModel(TrendMetric.Power, TrendMetric.Power);
        Processes.PropertyChanged += OnProcessesChanged;
        _mock.State.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(MockSummary));
            RefreshNow();
        };
    }

    /// <summary>The window's refresh interval changed (the setting, or the window went to / came back from the background).</summary>
    public event Action<TimeSpan>? IntervalChanged;

    /// <summary>A remembered setting changed (the settings file is saved about a second later).</summary>
    public event Action? SettingsChanged;

    /// <summary>The window went to the background (true: hidden or minimized, tray popup closed) or came back (false).</summary>
    public event Action<bool>? BackgroundChanged;

    /// <summary>The external devices were switched on or off (tray menu, the collector's USB scan).</summary>
    public event Action<bool>? ExternalDevicesChanged;

    public MockState Mock => _mock.State;

    /// <summary>One card per GPU seen this session (NVML order); a card is never removed while IRON runs.</summary>
    public ObservableCollection<GpuCardViewModel> Gpus { get; }

    public SystemTileViewModel Cpu { get; }
    public SystemTileViewModel Ram { get; }
    public SystemTileViewModel Ssd { get; }
    public SystemTileViewModel Board { get; }
    public IReadOnlyList<SystemTileViewModel> SystemTiles { get; }
    public ProcessListViewModel Processes { get; }

    /// <summary>The overview's 최근 60초 charts: A 사용률|온도, B VRAM|전력.</summary>
    public TrendPanelViewModel TrendA { get; }

    /// <inheritdoc cref="TrendA"/>
    public TrendPanelViewModel TrendB { get; }

    /// <summary>The power view's chart: every GPU's NVML board power (no fixed scale).</summary>
    public TrendPanelViewModel PowerTrend { get; }

    /// <summary>False with the real readers: the mock controls are not shown and the mock shortcuts do nothing.</summary>
    public bool IsMockSource => _source.IsMock;

    /// <summary>
    /// The state of every source in words (settings › 진단 summary, its accessible name, the soak log). Raised on every reading
    /// where it changed: before, the binding read it once and kept showing the first reading's "연결 중" (real PC check, 2026-12-13).
    /// </summary>
    public string SourceDescription => _sourceDescription ?? _source.Describe();

    private string? _sourceDescription;

    public WireViewViewModel WireView { get; }
    public FluxViewModel Flux { get; } = new();

    public NumericSetting GpuTemperatureLimit { get; }
    public NumericSetting PinCurrentLimit { get; }

    /// <summary>₩/kWh; unset by default (<see cref="NumericSetting.Current"/> null): no cost is shown until the user enters one.</summary>
    public NumericSetting Tariff { get; }

    public NumericSetting IntervalMs { get; }

    public TelemetryFrame? Latest { get; private set; }

    // ---- GPUs --------------------------------------------------------------------------------------------------------

    public int GpuCount => Gpus.Count;
    public bool IsSingleGpu => Gpus.Count == 1;
    public bool HasMultipleGpus => Gpus.Count > 1;

    /// <summary>The window width (DIP) the view lays out; 0 = not set (tests): a typical width of the mode is assumed.</summary>
    [ObservableProperty] public partial double LayoutWidth { get; set; }

    [ObservableProperty] public partial int GpuColumns { get; private set; } = 2;
    [ObservableProperty] public partial GpuCardSize GpuCardSize { get; private set; } = GpuCardSize.L;

    /// <summary>The GPUs are drawn as full-width rows (five or more, or three or more in Narrow).</summary>
    public bool GpuRowsMode => GpuCardSize == GpuCardSize.Row;

    partial void OnLayoutWidthChanged(double value)
    {
        UpdateGpuArrangement();
        OnPropertyChanged(nameof(WorkSideBySide));
        OnPropertyChanged(nameof(WorkFirstShare));
    }

    partial void OnGpuCardSizeChanged(GpuCardSize value) => OnPropertyChanged(nameof(GpuRowsMode));

    private void UpdateGpuArrangement()
    {
        var width = LayoutWidth > 0 ? LayoutWidth : Layout switch
        {
            LayoutMode.Full => 2194,
            LayoutMode.Compact => 1097,
            _ => 720,
        };
        var (columns, size) = LayoutRules.GpuArrangement(Layout, Gpus.Count, LayoutRules.ContentWidth(Layout, width));
        GpuColumns = columns;
        GpuCardSize = size;
        foreach (var card in Gpus)
        {
            card.Size = size;
        }
    }

    // ---- navigation and layout ---------------------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverview), nameof(IsProcesses), nameof(IsPower), nameof(IsDevices), nameof(IsSettings))]
    public partial IronTab Tab { get; set; } = IronTab.Overview;

    partial void OnTabChanged(IronTab value)
    {
        IsTrend = false;
        OnPropertyChanged(nameof(WindowCaption));
        NotifySettingsChanged();
    }

    public bool IsOverview => Tab == IronTab.Overview;
    public bool IsProcesses => Tab == IronTab.Processes;
    public bool IsPower => Tab == IronTab.Power;
    public bool IsDevices => Tab == IronTab.Devices;
    public bool IsSettings => Tab == IronTab.Settings;

    /// <summary>
    /// Antec FLUX PRO and WireView Pro II: their tabs, the overview's device strip, the tray's WireView row and the pin warning.
    /// Default off: GPU·CPU·memory monitoring does not need them.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPowerTabVisible), nameof(IsDevicesTabVisible), nameof(VisibleTabs), nameof(OverviewShortcut), nameof(ProcessesShortcut),
        nameof(PowerShortcut), nameof(DevicesShortcut), nameof(SettingsShortcut), nameof(ShowTrayUsbButton), nameof(ShortcutHelpText))]
    [NotifyCanExecuteChangedFor(nameof(FlashImbalanceCommand), nameof(ToggleUsbShortcutCommand))]
    public partial bool ShowExternalDevices { get; set; }

    partial void OnShowExternalDevicesChanged(bool value)
    {
        if (!value && Tab is IronTab.Power or IronTab.Devices)
        {
            Tab = IronTab.Overview;
        }

        if (!_restoring)
        {
            _savedExternal = null; // the user chose: this value is saved
        }

        OnPropertyChanged(nameof(StatusDisplayText));
        OnPropertyChanged(nameof(ShowMissingChip));
        Reevaluate();
        ExternalDevicesChanged?.Invoke(value);
        NotifySettingsChanged();
    }

    /// <summary>Turns the external devices on or off for this run only (--external-devices, --tab power|devices): not saved.</summary>
    public void OverrideExternalDevices(bool on)
    {
        var saved = _savedExternal ?? ShowExternalDevices;
        _restoring = true;
        try
        {
            ShowExternalDevices = on;
        }
        finally
        {
            _restoring = false;
        }

        _savedExternal = saved;
    }

    public bool IsPowerTabVisible => ShowExternalDevices;
    public bool IsDevicesTabVisible => ShowExternalDevices;

    /// <summary>The tabs of the title bar, in order (Ctrl+1… select by position).</summary>
    public IReadOnlyList<IronTab> VisibleTabs => ShowExternalDevices
        ? [IronTab.Overview, IronTab.Processes, IronTab.Power, IronTab.Devices, IronTab.Settings]
        : [IronTab.Overview, IronTab.Processes, IronTab.Settings];

    private string ShortcutOf(IronTab tab) => VisibleTabs.ToList().IndexOf(tab) is var i and >= 0 ? $"Ctrl+{i + 1}" : "";

    public string OverviewShortcut => "개요 (" + ShortcutOf(IronTab.Overview) + ")";
    public string ProcessesShortcut => "프로세스 (" + ShortcutOf(IronTab.Processes) + ")";
    public string PowerShortcut => ShowExternalDevices ? "전력 · WireView (" + ShortcutOf(IronTab.Power) + ")" : "";
    public string DevicesShortcut => ShowExternalDevices ? "외부 장치 (" + ShortcutOf(IronTab.Devices) + ")" : "";
    public string SettingsShortcut => "설정 (" + ShortcutOf(IronTab.Settings) + ")";

    /// <summary>The keyboard shortcuts in words (설정 › 진단).</summary>
    public string ShortcutHelpText => (ShowExternalDevices ? "Ctrl+1~5: 탭 이동" : "Ctrl+1~3: 탭 이동")
                                      + (IsMockSource ? " · F5 정상 · F6 오류/불균형 · F7 미연결 · F8 로딩" + (ShowExternalDevices ? " · F9 USB 해제/재개 · Shift+F9 1.5초 플래시" : "") : "");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SystemColumns), nameof(WorkSideBySide), nameof(WorkFirstShare), nameof(PanelsSideBySide),
        nameof(IsFull), nameof(IsCompact), nameof(IsNarrow), nameof(PanelColumns), nameof(PowerTabLabel), nameof(DevicesTabLabel), nameof(MockBadgeText),
        nameof(StatusDisplayText), nameof(ShowMissingChip))]
    public partial LayoutMode Layout { get; set; } = LayoutMode.Full;

    partial void OnLayoutChanged(LayoutMode value) => UpdateGpuArrangement();

    public int SystemColumns => LayoutRules.SystemColumns(Layout);
    public bool WorkSideBySide => LayoutRules.WorkAreaSideBySide(Layout, LayoutWidth);
    public double WorkFirstShare => LayoutRules.WorkAreaFirstShare(Layout, LayoutWidth);
    public bool PanelsSideBySide => LayoutRules.PanelsSideBySide(Layout);
    public int PanelColumns => PanelsSideBySide ? 2 : 1;

    // Below 960 DIP the title bar keeps every switch by shortening the longest labels.
    public string PowerTabLabel => IsNarrow ? "전력" : "전력 · WireView";
    public string DevicesTabLabel => IsNarrow ? "장치" : "외부 장치";
    // Compact with the five external tabs is as tight as Narrow (CI 960 DIP: the long pin + temperature text pushed ✕ out)
    public string StatusDisplayText => IsNarrow || (IsCompact && ShowExternalDevices) ? _statusShort : StatusText;

    private string _statusShort = StatusRules.LoadingText;
    public bool IsFull => Layout == LayoutMode.Full;
    public bool IsCompact => Layout == LayoutMode.Compact;
    public bool IsNarrow => Layout == LayoutMode.Narrow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHalfWidth))]
    public partial WindowLayout PreferredLayout { get; set; } = WindowLayout.Viewer;

    partial void OnPreferredLayoutChanged(WindowLayout value) => NotifySettingsChanged();

    // Keep the original half-width setting readable by existing kits.
    public bool IsHalfWidth
    {
        get => PreferredLayout == WindowLayout.Half;
        set => PreferredLayout = value ? WindowLayout.Half : WindowLayout.Viewer;
    }

    // ---- mock badge, status, diagnostics -----------------------------------------------------------------------------

    /// <summary>The title bar's mock badge (only with the mock): a click opens 설정 › 진단.</summary>
    public bool ShowMockBadge => IsMockSource;

    public string MockBadgeText => IsNarrow ? "모의" : "모의 데이터";

    [ObservableProperty] public partial StatusKind Status { get; private set; } = StatusKind.Loading;
    [ObservableProperty] public partial string StatusText { get; private set; } = StatusRules.LoadingText;

    /// <summary>Values flow but some are N/A (a source off or partial, a value no source reports): the "일부 값 N/A" chip.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMissingChip))]
    public partial bool HasMissingValues { get; private set; }

    public bool ShowMissingChip => HasMissingValues && !IsNarrow && !(IsCompact && ShowExternalDevices);

    /// <summary>The status text plus one line per source that is not live.</summary>
    [ObservableProperty] public partial string StatusToolTip { get; private set; } = StatusRules.LoadingText;

    /// <summary>설정 › 진단 › 데이터 출처.</summary>
    public ObservableCollection<SourceRowViewModel> Sources { get; } = [];

    [ObservableProperty] public partial bool IsDiagnosticsExpanded { get; set; }

    /// <summary>The mock badge and the status: open 설정 with 진단 expanded.</summary>
    [RelayCommand]
    public void OpenDiagnostics()
    {
        IsTrend = false;
        Tab = IronTab.Settings;
        IsDiagnosticsExpanded = true;
    }

    // ---- power -------------------------------------------------------------------------------------------------------

    [ObservableProperty] public partial string TotalPowerText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial bool TotalPowerPartial { get; private set; }
    [ObservableProperty] public partial string CostPerHourText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string PowerNote { get; private set; } = "";
    [ObservableProperty] public partial string NvmlBoardText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string SlotDeltaText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial double?[] NvmlPowerTrend { get; private set; } = [];
    [ObservableProperty] public partial double?[] WireViewPowerTrend { get; private set; } = [];

    // ---- settings ----------------------------------------------------------------------------------------------------

    /// <summary>Closing the window (✕) keeps IRON in the tray. Default on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloseButtonToolTip))]
    public partial bool CloseToTray { get; set; } = true;

    [ObservableProperty] public partial bool FluxEnabled { get; set; }
    [ObservableProperty] public partial bool FluxAvailable { get; set; }
    [ObservableProperty] public partial string FluxStatus { get; set; } = "실측 모드와 --cpu-pawnio 필요";
    internal void ReportFlux(FluxState state, string text)
    {
        FluxStatus = text;
        Flux.SetOutput(state, text);
    }
    public event Action? FluxChanged;
    partial void OnFluxEnabledChanged(bool value)
    {
        NotifySettingsChanged();
        FluxChanged?.Invoke();
    }

    partial void OnCloseToTrayChanged(bool value) => NotifySettingsChanged();

    /// <summary>The title bar ✕ says what it will do (설정 › 일반 › 닫기 버튼).</summary>
    public string CloseButtonToolTip => CloseToTray ? "닫기: 트레이로 숨김 (계속 실행)" : "닫기: IRON 종료";

    /// <summary>설정 › 일반: what ✕ does (R7: hiding keeps IRON running, slower).</summary>
    public const string CloseToTrayNote =
        "켜면 ✕를 눌러도 IRON이 트레이에서 계속 실행됩니다. 창이 숨겨져 있는 동안에는 3초마다 갱신하고, 창을 열면 바로 최신 값으로 바뀝니다. 끄면 ✕로 IRON이 종료됩니다.";

    /// <summary>Where the settings are kept (설정 › 진단 › 저장 위치).</summary>
    [ObservableProperty] public partial string SettingsPathText { get; set; } = "이번 실행에서는 설정을 파일에 저장하지 않습니다.";

    /// <summary>What happened to the settings file (a damaged file kept aside, a failed write); null when nothing to say.</summary>
    [ObservableProperty] public partial string? SettingsNote { get; set; }

    private void NotifySettingsChanged()
    {
        if (!_restoring)
        {
            SettingsChanged?.Invoke();
        }
    }

    private void SettingApplied()
    {
        Reevaluate();
        NotifySettingsChanged();
    }

    private void OnProcessesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProcessListViewModel.Filter) or nameof(ProcessListViewModel.ShowSoftwareAdapter))
        {
            NotifySettingsChanged();
        }
        else if (e.PropertyName is nameof(ProcessListViewModel.TopProcess))
        {
            UpdateTrayProcess();
        }
    }

    /// <summary>The settings to save now. A run override of the external devices is not saved; nor is an external tab without them.</summary>
    public IronSettings CaptureSettings()
    {
        var external = _savedExternal ?? ShowExternalDevices;
        var tab = Tab is IronTab.Power or IronTab.Devices && !external ? IronTab.Overview : Tab;
        return new IronSettings
        {
            FluxEnabled = FluxEnabled,
            CloseToTray = CloseToTray,
            GpuTemperatureLimitC = GpuTemperatureLimit.Value,
            PinCurrentLimitA = PinCurrentLimit.Value,
            TariffKrwPerKwh = Tariff.Current,
            RefreshIntervalMs = IntervalMs.Value,
            HalfWidth = IsHalfWidth,
            StartMaximized = PreferredLayout == WindowLayout.Full,
            LastTab = tab.ToString().ToLowerInvariant(),
            ProcessFilter = Processes.Filter,
            ShowSoftwareAdapter = Processes.ShowSoftwareAdapter,
            ShowExternalDevices = external,
            Extra = _extra,
        };
    }

    private Dictionary<string, System.Text.Json.JsonElement>? _extra;

    /// <summary>
    /// Applies saved settings (before the first reading). Values outside a setting's range are clamped; each change is listed in
    /// the returned notes. Nothing is saved back while applying.
    /// </summary>
    public IReadOnlyList<string> ApplySettings(IronSettings settings)
    {
        var notes = new List<string>();
        _restoring = true;
        try
        {
            _extra = settings.Extra;
            FluxEnabled = settings.FluxEnabled;
            CloseToTray = settings.CloseToTray;
            Restore(GpuTemperatureLimit, settings.GpuTemperatureLimitC, notes);
            Restore(PinCurrentLimit, settings.PinCurrentLimitA, notes);
            if (settings.TariffKrwPerKwh is double tariff)
            {
                Restore(Tariff, tariff, notes);
            }
            else
            {
                Tariff.Restore(null);
            }

            Restore(IntervalMs, settings.RefreshIntervalMs, notes);
            PreferredLayout = settings.HalfWidth ? WindowLayout.Half
                : settings.StartMaximized ? WindowLayout.Full : WindowLayout.Viewer;
            ShowExternalDevices = settings.ShowExternalDevices;
            _savedExternal = null;
            Processes.ShowSoftwareAdapter = settings.ShowSoftwareAdapter;
            Processes.Filter = settings.ProcessFilter is { Length: > 0 } f ? f : ProcessListViewModel.All; // checked against the GPUs when they are known
            if (AppOptions.TryTab(settings.LastTab ?? "", out var tab) && (ShowExternalDevices || tab is not (IronTab.Power or IronTab.Devices)))
            {
                Tab = tab;
            }
        }
        finally
        {
            _restoring = false;
        }

        return notes;
    }

    private static void Restore(NumericSetting setting, double stored, List<string> notes)
    {
        if (!setting.Restore(stored))
        {
            notes.Add($"{setting.Label}: 저장된 값 {stored.ToString(System.Globalization.CultureInfo.InvariantCulture)}이(가) 허용 범위를 벗어나 {setting.Format(setting.Value)}(으)로 맞췄습니다.");
        }
    }

    // ---- background (hidden window) ----------------------------------------------------------------------------------

    /// <summary>The main window is shown (not hidden to the tray, not minimized). Set by the window.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackground), nameof(EffectiveInterval))]
    public partial bool IsWindowVisible { get; set; } = true;

    /// <summary>The tray popup is open (it needs fresh values like the window).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackground), nameof(EffectiveInterval))]
    public partial bool IsTrayPopupOpen { get; set; }

    /// <summary>Nobody looks at the values: the window refreshes at most every <see cref="BackgroundInterval"/>.</summary>
    public bool IsBackground => !IsWindowVisible && !IsTrayPopupOpen;

    /// <summary>The UI timer's interval: the setting, slowed to at least 3 s in the background.</summary>
    public TimeSpan EffectiveInterval
    {
        get
        {
            var set = TimeSpan.FromMilliseconds(IntervalMs.Value);
            return IsBackground && set < BackgroundInterval ? BackgroundInterval : set;
        }
    }

    private bool _wasBackground;

    partial void OnIsWindowVisibleChanged(bool value) => BackgroundMaybeChanged();

    partial void OnIsTrayPopupOpenChanged(bool value) => BackgroundMaybeChanged();

    private void BackgroundMaybeChanged()
    {
        var background = IsBackground;
        if (background == _wasBackground)
        {
            return;
        }

        _wasBackground = background;
        BackgroundChanged?.Invoke(background);
        IntervalChanged?.Invoke(EffectiveInterval);
        if (!background && Latest is not null)
        {
            Tick(); // back in front: fresh values at once, not after the slow interval
        }
    }

    // ---- tray --------------------------------------------------------------------------------------------------------

    [ObservableProperty] public partial string TrayToolTip { get; private set; } = "IRON";
    [ObservableProperty] public partial string TrayWireViewText { get; private set; } = Fmt.Missing;

    /// <summary>The tray popup's GPU rows: the first four GPUs.</summary>
    [ObservableProperty] public partial IReadOnlyList<GpuCardViewModel> TrayGpus { get; private set; } = [];

    /// <summary>"외 2개 GPU" below the rows; empty with four GPUs or fewer.</summary>
    [ObservableProperty] public partial string TrayMoreGpusText { get; private set; } = "";

    /// <summary>"CPU 84% · RAM 88/128 GB".</summary>
    [ObservableProperty] public partial string TraySystemText { get; private set; } = $"CPU {Fmt.Missing} · RAM {Fmt.Missing}";

    /// <summary>"VRAM 최다  basalt.exe 13.36 GB · 5080"; empty without rows.</summary>
    [ObservableProperty] public partial string TrayTopProcessText { get; private set; } = "";

    /// <summary>The popup's WireView button: external devices on, mock only (real data has no port to hand over).</summary>
    public bool ShowTrayUsbButton => ShowExternalDevices && IsMockSource;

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
                MockPreset.RealLike => "실제 화면 재현",
                _ => "사용자 조합",
            };
            return $"모의 상태: {preset} · GPU {Mock.GpuCount}개" + (ShowExternalDevices && WireView.Port != PortState.Active ? " · WireView USB 해제" : "");
        }
    }

    public ObservableCollection<string> RecentActions { get; } = [];

    /// <summary>Selects a tab by name; the external tabs only while the external devices are shown.</summary>
    [RelayCommand]
    public void SelectTab(string? tab)
    {
        if (tab is not null && AppOptions.TryTab(tab, out var t) && VisibleTabs.Contains(t))
        {
            IsTrend = false;
            Tab = t;
        }
    }

    /// <summary>Ctrl+1…5: the N-th visible tab ("1"…"5"); a position past the last tab does nothing.</summary>
    [RelayCommand]
    public void SelectTabByPosition(string? position)
    {
        if (int.TryParse(position, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            && n >= 1 && n <= VisibleTabs.Count)
        {
            IsTrend = false;
            Tab = VisibleTabs[n - 1];
        }
    }

    /// <summary>F5–F8: mock states. Real data has none (the command is off and does nothing).</summary>
    [RelayCommand(CanExecute = nameof(IsMockSource))]
    public void ApplyPreset(string? preset)
    {
        if (!IsMockSource)
        {
            return;
        }

        var p = preset?.ToLowerInvariant() switch
        {
            "alert" => MockPreset.Alert,
            "disconnected" => MockPreset.Disconnected,
            "loading" => MockPreset.Loading,
            "real-like" or "reallike" => MockPreset.RealLike,
            _ => MockPreset.Normal,
        };
        Mock.Apply(p);
        Log(p switch
        {
            MockPreset.Alert => "오류/불균형 적용 (5080 76°C · P3 7.94 A · 5060 Ti 전력 누락)",
            MockPreset.Disconnected => "미연결 적용",
            MockPreset.Loading => "로딩 적용",
            MockPreset.RealLike => "실제 화면 재현 적용",
            _ => "정상 적용",
        });
    }

    /// <summary>Mock data only: how many GPUs the simulated PC has ("1".."4").</summary>
    [RelayCommand(CanExecute = nameof(IsMockSource))]
    public void SetMockGpus(string? count)
    {
        if (!IsMockSource || !int.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
        {
            return;
        }

        // a simulated PC with another GPU count is a new PC: the cards of the old one are dropped, not kept as "응답 없음"
        // (real data never removes a card it has seen, SyncGpus)
        var keep = Math.Clamp(n, 1, 4);
        while (Gpus.Count > keep)
        {
            Gpus.RemoveAt(Gpus.Count - 1);
        }

        _knownGpuCount = 0;
        Mock.GpuCount = n;
        Log($"모의 GPU {Mock.GpuCount}개");
        RefreshNow();
    }

    /// <summary>
    /// RELEASE USB / F9 hand the WireView's COM port to the maker's app in the mock only. With real data IRON never opens
    /// that port (HWiNFO reads the WireView), so there is nothing to release: the command is off (IRON-05).
    /// </summary>
    public bool CanToggleUsb => _source.IsMock;

    /// <summary>F9 / Shift+F9: only with the mock and the external devices shown.</summary>
    public bool CanUseExternalShortcuts => _source.IsMock && ShowExternalDevices;

    /// <summary>Tooltip of the USB buttons with real data (they are disabled; the tooltip says why).</summary>
    public const string RealUsbToolTip = "실측 모드: IRON은 WireView USB(COM) 포트를 열지 않습니다. 값은 HWiNFO를 통해 읽으므로 해제할 포트가 없습니다.";

    public string UsbToolTipOverview => _source.IsMock ? "WireView Pro II COM 포트를 공식 앱에 양보 / 다시 사용 (Stage 1: 모의)" : RealUsbToolTip;
    public string UsbToolTipPower => _source.IsMock ? "RELEASE USB: 읽기를 멈추고 COM 포트를 닫아 공식 앱에 양보 · RESUME: 다시 연결 (Stage 1: 모의, 실제 포트를 열지 않음)" : RealUsbToolTip;
    public string UsbToolTipDevices => _source.IsMock ? "Stage 1: 모의 동작 (실제 COM 포트를 열거나 닫지 않음)" : RealUsbToolTip;

    /// <summary>The devices view's footnote: what IRON does not touch.</summary>
    public string DevicesFootnote => _source.IsMock
        ? "Stage 1: 실제 USB 장치(Antec FLUX PRO, WireView Pro II)에 접근하지 않습니다. 기존 iUnity·WireView 공식 앱은 삭제하거나 자동 시작을 끄지 마세요."
        : "실측 모드: FLUX PRO 송신은 설정에서 별도로 켭니다. WireView는 직접 USB 통신 미구현 상태입니다. WireView 값은 HWiNFO REST로만 읽습니다. 기존 iUnity·WireView 공식 앱은 삭제하거나 자동 시작을 끄지 마세요.";

    /// <summary>Where the WireView values come from (the power view's source line).</summary>
    public string WireViewSourceText => _source.IsMock ? "출처: WIREVIEW USB" : "출처: HWiNFO REST";

    [ObservableProperty] public partial string WireViewTitle { get; private set; } = "WireView Pro II Wired · RTX 5080 SOLID OC";
    [ObservableProperty] public partial string AttachedBoardLabel { get; private set; } = "RTX 5080 보드 전력";
    [ObservableProperty] public partial string AttachedTrendLabel { get; private set; } = "5080 NVML";
    [ObservableProperty] public partial string AttachedCardName { get; private set; } = "ZOTAC RTX 5080 SOLID OC";

    /// <summary>
    /// Device names shown in the external views. The mock keeps the simulated PC's names; real data names the GPU the WireView
    /// is known to sit on, else "연결 GPU 미확인" (IRON-06/10).
    /// </summary>
    private void UpdateDeviceLabels(TelemetryFrame frame)
    {
        if (_source.IsMock)
        {
            return;
        }

        var attached = frame.WireView.AttachedGpuIndex is int ai && ai >= 0 && ai < frame.Gpus.Count ? frame.Gpus[ai].Name : null;
        WireViewTitle = "WireView Pro II · " + (attached ?? "연결 GPU 미확인");
        AttachedBoardLabel = attached is null ? "보드 전력 (연결 GPU 미확인)" : attached + " 보드 전력";
        AttachedTrendLabel = attached is null ? "NVML (연결 GPU 미확인)" : ProcessRowViewModel.Short(attached) + " NVML";
        AttachedCardName = attached ?? "연결 GPU 미확인 (HWiNFO 경유)";
    }

    [RelayCommand(CanExecute = nameof(CanToggleUsb))]
    public void ToggleUsb()
    {
        if (!CanToggleUsb)
        {
            return; // the tray menu calls this directly: real data has no port to hand over (IRON-05 re-audit)
        }

        WireView.ToggleHandover();
        Log(WireView.Port is PortState.Releasing or PortState.Released ? "WireView USB 해제 (모의)" : "WireView 재개 (모의)");
    }

    /// <summary>F9: the USB handover, only with the mock and the external devices shown.</summary>
    [RelayCommand(CanExecute = nameof(CanUseExternalShortcuts))]
    private void ToggleUsbShortcut()
    {
        if (CanUseExternalShortcuts)
        {
            ToggleUsb();
        }
    }

    /// <summary>A 1.5 s pin spike: the pin flashes red while it lasts, but the warning never latches (3 readings needed).</summary>
    [RelayCommand(CanExecute = nameof(CanUseExternalShortcuts))]
    public void FlashImbalance()
    {
        if (!_source.IsMock)
        {
            return;
        }

        var now = _scheduler.Now;
        _mock.StartPinSpike(now, TimeSpan.FromSeconds(1.5));
        _flashEnd?.Dispose();
        _flashEnd = _scheduler.Schedule(TimeSpan.FromSeconds(1.5) + TimeSpan.FromMilliseconds(20), RefreshNow);
        Log("1.5초 불균형 플래시 (P3 7.6 A, 3회 연속이 아니므로 경고 LED는 켜지지 않음)");
        RefreshNow();
    }

    /// <summary>One reading of the sensors (the app's timer). Counts toward the 3-reading pin confirmation.</summary>
    public void Tick() => Ingest(_source.Next(_scheduler.Now), counts: true);

    /// <summary>
    /// Shows the effect of a switch at once (a mock state, the USB handover): a fresh reading of the same moment that
    /// does not count as one of the three readings that confirm a pin warning.
    /// </summary>
    public void RefreshNow() => Ingest(_source.Next(_scheduler.Now), counts: false);

    /// <summary>Re-applies the last reading (a threshold, the tariff or the external devices changed): the screen follows at once.</summary>
    public void Reevaluate()
    {
        if (Latest is { } frame)
        {
            Apply(frame, counts: false);
        }
    }

    internal History CpuHeat { get; } = new();
    internal History[] DimmHeat { get; } = [new(), new(), new(), new()];

    private readonly List<GpuReading> _readingsScratch = [];
    private readonly System.Text.StringBuilder _tipScratch = new(256);

    private void Ingest(TelemetryFrame frame, bool counts)
    {
        frame = CurrentValues(frame);
        Latest = frame;
        SyncGpus(frame);
        var background = IsBackground;
        if (counts)
        {
            var attachedPower = frame.WireView.AttachedGpuIndex is int ai && ai >= 0 && ai < frame.Gpus.Count ? frame.Gpus[ai].PowerW : null;
            _nvmlPower.Add(frame.Timestamp, attachedPower);
            if (frame.Dimms is { } ram)
            {
                CpuHeat.Add(frame.Timestamp, frame.Cpu.TctlC);
                for (int i = 0; i < ram.Values.Count; i++)
                    DimmHeat[i].Add(frame.Timestamp, ram.Values[i]);
            }
            _wireViewPower.Add(frame.Timestamp, frame.WireView.Connected && WireView.Port == PortState.Active ? frame.WireView.PowerW : null);
            var byIndex = ByIndex(frame);
            for (var i = 0; i < Gpus.Count; i++)
            {
                var card = Gpus[i];
                // a GPU without a reading (or not measuring) records a gap, never its last value
                card.Record(frame.Timestamp, frame.Phase == SensorPhase.Ready ? ReadingFor(frame, card.Index, byIndex) : null);
            }

            Processes.Apply(frame.ProcessCountersFresh == false ? [] : frame.Processes, frame.Phase, frame.ProcessesUnavailableReason, frame.Timestamp, frame.ProcessCountersFresh, background);
        }
        else if (frame.Phase != SensorPhase.Ready || frame.ProcessCountersFresh == false || Processes.Rows.Count == 0)
        {
            Processes.Apply(frame.ProcessCountersFresh == false ? [] : frame.Processes, frame.Phase, frame.ProcessesUnavailableReason, frame.Timestamp, frame.ProcessCountersFresh, background);
        }

        Apply(frame, counts);
    }

    /// <summary>GPUs are matched by their NVML index when the indices are distinct, else by position.</summary>
    private static bool ByIndex(TelemetryFrame frame)
    {
        var gpus = frame.Gpus;
        for (var i = 0; i < gpus.Count; i++)
        {
            var idx = gpus[i].Index;
            if (idx < 0)
            {
                return false;
            }

            for (var j = i + 1; j < gpus.Count; j++)
            {
                if (gpus[j].Index == idx)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static GpuReading? ReadingFor(TelemetryFrame frame, int card, bool byIndex)
    {
        var position = PositionOf(frame, card, byIndex);
        return position >= 0 ? frame.Gpus[position] : null;
    }

    private static int PositionOf(TelemetryFrame frame, int card, bool byIndex)
    {
        if (!byIndex)
        {
            return card < frame.Gpus.Count ? card : -1;
        }

        for (var i = 0; i < frame.Gpus.Count; i++)
        {
            if (frame.Gpus[i].Index == card)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// One card per GPU seen this session (UI_SPEC §4.2): new GPUs add cards, none is removed; with none known yet a single
    /// placeholder card says why ("GPU 확인 중...", "GPU를 찾지 못했습니다").
    /// </summary>
    private void SyncGpus(TelemetryFrame frame)
    {
        int seen;
        if (frame.Gpus.Count == 0)
        {
            seen = 0;
        }
        else if (ByIndex(frame))
        {
            var max = frame.Gpus[0].Index;
            for (var i = 1; i < frame.Gpus.Count; i++)
            {
                if (frame.Gpus[i].Index > max)
                {
                    max = frame.Gpus[i].Index;
                }
            }

            seen = max + 1;
        }
        else
        {
            seen = frame.Gpus.Count;
        }

        var target = Math.Max(seen, _knownGpuCount);
        if (target == 0)
        {
            Gpus[0].SetPlaceholder(frame.Phase == SensorPhase.NoDevice ? GpuNotFoundText : GpuCheckingText);
            return;
        }

        if (target == _knownGpuCount)
        {
            return;
        }

        while (Gpus.Count < target)
        {
            Gpus.Add(new GpuCardViewModel(Gpus.Count) { Size = GpuCardSize });
        }

        _knownGpuCount = target;
        UpdateGpuArrangement();
        TrayGpus = [.. Gpus.Take(4)];
        TrayMoreGpusText = Gpus.Count > 4 ? $"외 {Gpus.Count - 4}개 GPU" : "";
        OnPropertyChanged(nameof(GpuCount));
        OnPropertyChanged(nameof(IsSingleGpu));
        OnPropertyChanged(nameof(HasMultipleGpus));
    }

    private long? _lastPinSample;

    private void Apply(TelemetryFrame frame, bool counts)
    {
        var tempLimit = GpuTemperatureLimit.Value;
        var pinLimit = PinCurrentLimit.Value;
        var measuring = frame.Phase == SensorPhase.Ready; // the GPU cards (NVML)
        var system = frame.SystemMeasuring; // the CPU·RAM·SSD tiles (audit P1: not tied to NVML)
        var background = IsBackground;

        // GPU temperature warning (NVML): independent of WireView.
        _alerts.EvaluateGpus(frame.Gpus, tempLimit);
        var readings = _readingsScratch;
        readings.Clear();
        if (_knownGpuCount > 0)
        {
            var byIndex = ByIndex(frame);
            for (var i = 0; i < Gpus.Count; i++)
            {
                var card = Gpus[i];
                var position = PositionOf(frame, card.Index, byIndex);
                if (position >= 0)
                {
                    var gpu = frame.Gpus[position];
                    card.Apply(gpu, measuring && position < _alerts.GpuHot.Count && _alerts.GpuHot[position], measuring, tempLimit);
                    readings.Add(gpu);
                }
                else
                {
                    // seen before, no values now: "응답 없음" while the others measure; "—" when nothing measures
                    card.ApplyMissing(stale: measuring);
                    readings.Add(new GpuReading { Index = card.Index, Name = card.Name });
                }

                if (!background)
                {
                    card.Snapshot(frame.Timestamp);
                }
            }

            if (!background)
            {
                Processes.SetGpus(Gpus);
            }
        }

        if (!background)
        {
            TrendA.Update(Gpus, tempLimit);
            TrendB.Update(Gpus, tempLimit);
            PowerTrend.Update(Gpus, tempLimit);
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

        // the pin warning reaches the status only while the external devices are shown
        var status = StatusRules.For(frame.Phase, _alerts.AnyGpuHot, ShowExternalDevices && WireView.PinAlert);
        Status = status.Kind;
        _statusShort = status.ShortText;
        StatusText = status.Text;
        OnPropertyChanged(nameof(StatusDisplayText));

        ApplyTiles(frame, system);
        ApplyPower(frame, measuring, readings);

        if (!background)
        {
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
        }

        ApplySources(frame);
        if (!background)
        {
            Flux.Apply(frame, NvmlState is SourceState.Live or SourceState.Partial or SourceState.Synthetic);
        }

        ApplyTray(frame);
        FrameUpdated?.Invoke();
        if (_source.IsMock)
        {
            OnPropertyChanged(nameof(MockSummary));
        }
    }

    private void ApplyTiles(TelemetryFrame frame, bool system)
    {
        if (!_source.IsMock)
        {
            Cpu.Label = frame.Cpu.Name is { Length: > 0 } cpuName ? $"CPU ({cpuName})" : "CPU";
        }

        // every part of a tile carries its label, so an unknown part reads "온도 N/A", never a bare dash (UI_SPEC §6.3)
        string cpuPower;
        if (frame.Cpu.PackagePowerW is double pkg)
        {
            cpuPower = " · " + Fmt.Int(pkg) + " W";
        }
        else
        {
            var hasCpuSource = false;
            var sources = _source.Sources;
            for (var i = 0; i < sources.Count; i++)
            {
                if (sources[i].Name == CpuPackageSample.Source)
                {
                    hasCpuSource = true;
                    break;
                }
            }

            cpuPower = hasCpuSource ? " · 전력 N/A" : "";
        }

        Cpu.Set(frame.Cpu.LoadPercent is double load ? Fmt.Percent2(load) : Fmt.Of(null, system, _ => ""),
            "온도 " + Fmt.Of(frame.Cpu.TctlC, system, v => Fmt.Celsius(v)) + cpuPower,
            frame.Cpu.LoadPercent / 100.0, missing: system && frame.Cpu.LoadPercent is null);

        var ram = frame.Ram;
        Ram.Set(ram.UsedGb is double used
                ? ram.TotalGb is double totalRam ? $"{Fmt.Int(used)} / {Fmt.Int(totalRam)} GB" : $"{Fmt.Int(used)} GB / {Fmt.Unknown}"
                : Fmt.Of(null, system, _ => ""),
            ram.UsedGb is double u && ram.TotalGb is > 0 and double t ? Fmt.Int(u / t * 100) + "%" : "",
            ram.TotalGb is > 0 ? ram.UsedGb / ram.TotalGb : null, toolTip: frame.Dimms?.Detail, missing: system && ram.UsedGb is null);

        var ssd = frame.Ssd;
        Ssd.Set(Fmt.Of(ssd.TemperatureC, system, v => Fmt.Celsius(v)),
            "읽기 " + Fmt.Of(ssd.ReadMBps, system, v => Fmt.Int(v) + " MB/s"),
            ssd.TemperatureC / 100.0,
            toolTip: _source.IsMock ? null : SsdToolTip(ssd),
            missing: system && ssd.TemperatureC is null);
    }

    private static string SsdToolTip(SsdReading ssd)
    {
        var temperature = ssd.TemperatureSource is { } from
            ? $"온도: {from}에서 읽은 NVMe 중 가장 높은 값"
            : "온도: Windows 저장장치 드라이버(NVMe)와 HWiNFO 모두 값을 주지 않았습니다 (N/A)";
        if (ssd.TemperatureDetail is { Length: > 0 } detail)
        {
            temperature += $" ({detail})";
        }

        return temperature + "\n읽기: Windows 모든 물리 디스크 합계(PhysicalDisk _Total, 1 MB = 1,048,576 바이트). 드라이브별 값이 아닙니다.";
    }

    private void ApplyPower(TelemetryFrame frame, bool measuring, IReadOnlyList<GpuReading> readings)
    {
        // every GPU seen this session counts: one that gives no power now makes the sum partial, never 0 W
        var total = PowerTotal.Of(readings);
        if (!measuring || readings.Count == 0)
        {
            Board.Set(Fmt.Missing, "", null);
            TotalPowerText = Fmt.Missing;
            TotalPowerPartial = false;
            CostPerHourText = Fmt.Missing;
            PowerNote = frame.Phase == SensorPhase.Initializing ? "센서 초기화 중입니다." : "GPU 센서가 연결되지 않아 전력을 표시하지 않습니다.";
            return;
        }

        if (total.TotalW is double w)
        {
            string names;
            if (readings.Count == 1)
            {
                names = readings[0].Name;
            }
            else if (readings.Count == 2)
            {
                names = readings[0].Name + " + " + readings[1].Name;
            }
            else
            {
                _tipScratch.Clear();
                for (var i = 0; i < readings.Count; i++)
                {
                    if (i > 0) _tipScratch.Append(" + ");
                    _tipScratch.Append(readings[i].Name);
                }

                names = _tipScratch.ToString();
            }

            // meter scale: the sum of the GPUs' NVML power limits; no meter without every limit (never a guessed size)
            double scaleSum = 0;
            var hasAllLimits = true;
            for (var i = 0; i < readings.Count; i++)
            {
                if (readings[i].PowerLimitW is > 0 and double limit)
                {
                    scaleSum += limit;
                }
                else
                {
                    hasAllLimits = false;
                    break;
                }
            }

            var scale = hasAllLimits ? scaleSum : (double?)null;
            var cost = Tariff.Current is double rate ? total.CostPerHour((decimal)rate) : null;
            CostPerHourText = cost is decimal c ? $"{Fmt.Krw(c)} ₩/h" : TariffUnsetText;
            var wattsText = $"{Fmt.Int(w)} W";
            Board.Set(wattsText, cost is decimal c2 ? $"≈ {Fmt.Krw(c2)} ₩/h" : TariffUnsetText, scale is double sc ? w / sc : null,
                toolTip: $"NVML 보드 전력 합계 ({names})" + (cost is null ? "\n전기요금 단가를 설정 › 표시 · 주의 기준에서 입력하면 시간당 요금을 추정합니다." : ""));
            TotalPowerText = wattsText;
            TotalPowerPartial = false;
            PowerNote = cost is null
                ? "전기요금 단가가 설정되지 않아 시간당 요금을 계산하지 않습니다."
                : "시간당 요금은 GPU 보드 전력 × 단가로 낸 추정치입니다 (PC 전체 전력 아님).";
        }
        else
        {
            Board.Set("일부 미확인", "미합산", null, warning: true,
                toolTip: $"전력을 보고한 GPU {total.Reported}/{total.Expected}개 — 합계를 만들지 않습니다 (0 W로 간주하지 않음).");
            TotalPowerText = "일부 미확인";
            TotalPowerPartial = true;
            CostPerHourText = "미합산";
            PowerNote = $"GPU {total.Expected}개 중 {total.Expected - total.Reported}개의 전력 값이 없어 합계 전력과 요금을 계산하지 않습니다.";
        }
    }

    /// <summary>A source of the external devices (counted only while they are shown). HWiNFO is not: CPU and SSD temperatures come from it.</summary>
    public static bool IsExternalSource(string name) =>
        name.Contains("WireView", StringComparison.OrdinalIgnoreCase) || name.Contains("FLUX", StringComparison.OrdinalIgnoreCase)
                                                                      || name.Contains("USB", StringComparison.OrdinalIgnoreCase);

    private static bool IsDegraded(SourceState state) => state is SourceState.Offline or SourceState.Unavailable or SourceState.Stale or SourceState.Partial;

    private static StatusKind SourceLed(SourceState state) => state switch
    {
        SourceState.Live => StatusKind.Online,
        SourceState.Partial or SourceState.Connecting or SourceState.Stale or SourceState.Synthetic => StatusKind.Loading,
        _ => StatusKind.Disconnected,
    };

    private void ApplySources(TelemetryFrame frame)
    {
        var sources = _source.Sources;
        var sourcesChanged = sources.Count != Sources.Count;
        if (!sourcesChanged)
        {
            for (var i = 0; i < sources.Count; i++)
            {
                var s = sources[i];
                var existing = Sources[i];
                var stateText = RealTelemetrySource.StateText(s.State);
                var led = SourceLed(s.State);
                if (existing.Led != led
                    || existing.IsLive != (s.State == SourceState.Live)
                    || !string.Equals(existing.Name, s.Name, StringComparison.Ordinal)
                    || !string.Equals(existing.StateText, stateText, StringComparison.Ordinal)
                    || !string.Equals(existing.Detail, s.Detail, StringComparison.Ordinal))
                {
                    sourcesChanged = true;
                    break;
                }
            }
        }

        if (sourcesChanged)
        {
            Sources.Clear();
            for (var i = 0; i < sources.Count; i++)
            {
                var s = sources[i];
                Sources.Add(new SourceRowViewModel(s.Name, RealTelemetrySource.StateText(s.State), s.Detail, s.State == SourceState.Live, SourceLed(s.State)));
            }
        }

        if (sourcesChanged || _sourceDescription is null || _source is not RealTelemetrySource)
        {
            var description = _source.Describe();
            if (!string.Equals(description, _sourceDescription, StringComparison.Ordinal))
            {
                _sourceDescription = description;
                OnPropertyChanged(nameof(SourceDescription));
            }
        }

        var naShown = false;
        for (var i = 0; i < Gpus.Count; i++)
        {
            var g = Gpus[i];
            if (!g.IsPlaceholder && !g.IsStale && (g.TemperatureText == Fmt.Unknown || g.PowerText == Fmt.Unknown
                || g.LoadPercentText == Fmt.Unknown || g.VramText == Fmt.Unknown || g.VramTotalGb is null))
            {
                naShown = true;
                break;
            }
        }

        if (!naShown)
        {
            for (var i = 0; i < SystemTiles.Count; i++)
            {
                var t = SystemTiles[i];
                if (t.ValueMissing || t.Value.Contains(Fmt.Unknown, StringComparison.Ordinal) || t.Sub.Contains(Fmt.Unknown, StringComparison.Ordinal))
                {
                    naShown = true;
                    break;
                }
            }
        }

        var anyDegraded = false;
        var showExternal = ShowExternalDevices;
        for (var i = 0; i < sources.Count; i++)
        {
            var s = sources[i];
            if ((showExternal || !IsExternalSource(s.Name)) && IsDegraded(s.State))
            {
                anyDegraded = true;
                break;
            }
        }

        HasMissingValues = frame.Phase == SensorPhase.Ready && (anyDegraded || naShown);
        UpdateSignal(frame);

        var sb = _tipScratch;
        sb.Clear();
        sb.Append(StatusSummary);
        for (var i = 0; i < sources.Count; i++)
        {
            var s = sources[i];
            if (!showExternal && IsExternalSource(s.Name))
            {
                continue;
            }

            if (s.State != SourceState.Live && !(IsMockSource && s.State == SourceState.Synthetic))
            {
                sb.Append('\n').Append(s.Name).Append(": ").Append(RealTelemetrySource.StateText(s.State));
                if (s.Detail is { Length: > 0 } d)
                {
                    sb.Append(" — ").Append(d);
                }
            }
        }

        sb.Append("\n클릭: 설정 › 진단");
        StatusToolTip = sb.ToString();
    }

    private void ApplyTray(TelemetryFrame frame)
    {
        TrayWireViewText = WireView.IsReading ? $"{WireView.PowerText} W · {Fmt.Celsius(frame.WireView.ConnectorInC)}" : WireView.StateText;
        var sb = _tipScratch;
        sb.Clear();
        sb.Append("IRON · ").Append(StatusSummary);
        for (var i = 0; i < Gpus.Count; i++)
        {
            var g = Gpus[i];
            if (!g.IsPlaceholder)
            {
                sb.Append(" · ").Append(g.ShortName).Append(' ').Append(g.TemperatureText).Append(' ').Append(g.LoadPercentText);
            }
        }

        if (IsMockSource)
        {
            sb.Append(" · 모의");
        }

        TrayToolTip = Truncate(sb.ToString(), 127);
        TraySystemText = $"CPU {Cpu.Value} · RAM " + Ram.Value.Replace(" / ", "/", StringComparison.Ordinal);
        UpdateTrayProcess();
    }

    private void UpdateTrayProcess()
    {
        var top = Processes.TopProcess;
        TrayTopProcessText = top is null ? ""
            : $"VRAM 최다  {top.Identity?.Name ?? top.Name} {top.DedicatedText}" + (Processes.ShowGpuColumn && top.GpuSeriesIndex >= 0 ? " · " + top.AdapterShort : "");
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
