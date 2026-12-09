using CommunityToolkit.Mvvm.ComponentModel;

namespace Iron.App.Presentation;

/// <summary>The four states of the design package (docs/04 §2.6), plus a copy of a real PC's first screen (UI_SPEC §7.1).</summary>
public enum MockPreset
{
    Normal,
    Alert,
    Disconnected,
    Loading,

    /// <summary>The values of the real PC's screenshot: GPU 1 busy, GPU 2 idle, CPU and SSD temperatures N/A, HWiNFO off, many processes.</summary>
    RealLike,
}

/// <summary>
/// What the simulated sensors report. Each condition is independent, so combinations can be tried (for example a hot
/// RTX 5080 while the WireView port is released). The presets only set these switches.
/// </summary>
public sealed partial class MockState : ObservableObject
{
    [ObservableProperty] public partial SensorPhase Phase { get; set; } = SensorPhase.Ready;

    /// <summary>How many GPUs the simulated PC has (1–4; default 2).</summary>
    [ObservableProperty] public partial int GpuCount { get; set; } = 2;

    partial void OnGpuCountChanged(int value)
    {
        if (value is < 1 or > MockTelemetryProvider.MaxGpus)
        {
            GpuCount = Math.Clamp(value, 1, MockTelemetryProvider.MaxGpus);
        }
    }

    /// <summary>RTX 5080 under heavy load at 76 °C (above the default 72 °C UI threshold).</summary>
    [ObservableProperty] public partial bool GpuOverheat { get; set; }

    /// <summary>Uneven 12 V pin currents: P3 7.94 A (above the default 7.0 A UI threshold).</summary>
    [ObservableProperty] public partial bool PinImbalance { get; set; }

    /// <summary>The RTX 5060 Ti reports no board power (the total must become "일부 미확인").</summary>
    [ObservableProperty] public partial bool Gpu1PowerMissing { get; set; }

    [ObservableProperty] public partial bool FluxDisconnected { get; set; }

    /// <summary>Antec iUnity is running (IRON would hold its display output, never end iUnity).</summary>
    [ObservableProperty] public partial bool IUnityRunning { get; set; }

    /// <summary>Another program (the official WireView app, HWiNFO) holds the COM port when IRON resumes.</summary>
    [ObservableProperty] public partial bool WireViewPortBusy { get; set; }

    /// <summary>No source reports the CPU temperature (shown "온도 N/A").</summary>
    [ObservableProperty] public partial bool CpuTemperatureMissing { get; set; }

    /// <summary>No source reports the SSD temperature (shown "N/A").</summary>
    [ObservableProperty] public partial bool SsdTemperatureMissing { get; set; }

    /// <summary>HWiNFO is not running: its source reads "미연결"; CPU and SSD temperatures and the WireView give nothing.</summary>
    [ObservableProperty] public partial bool HwInfoOffline { get; set; }

    /// <summary>About 22 processes hold GPU memory (the overview's "외 N개 프로세스" footer).</summary>
    [ObservableProperty] public partial bool ManyProcesses { get; set; }

    /// <summary>The values of <see cref="MockPreset.RealLike"/>.</summary>
    [ObservableProperty] public partial bool RealLike { get; set; }

    public void Apply(MockPreset preset)
    {
        GpuOverheat = preset == MockPreset.Alert;
        PinImbalance = preset == MockPreset.Alert;
        Gpu1PowerMissing = preset == MockPreset.Alert;
        FluxDisconnected = false;
        IUnityRunning = false;
        var realLike = preset == MockPreset.RealLike;
        RealLike = realLike;
        CpuTemperatureMissing = realLike;
        SsdTemperatureMissing = realLike;
        HwInfoOffline = realLike;
        ManyProcesses = realLike;
        Phase = preset switch
        {
            MockPreset.Disconnected => SensorPhase.NoDevice,
            MockPreset.Loading => SensorPhase.Initializing,
            _ => SensorPhase.Ready,
        };
    }

    public MockPreset? CurrentPreset => Phase switch
    {
        SensorPhase.NoDevice => MockPreset.Disconnected,
        SensorPhase.Initializing => MockPreset.Loading,
        _ when RealLike && !GpuOverheat && !PinImbalance && !Gpu1PowerMissing => MockPreset.RealLike,
        _ when RealLike => null,
        _ when GpuOverheat && PinImbalance && Gpu1PowerMissing => MockPreset.Alert,
        _ when !GpuOverheat && !PinImbalance && !Gpu1PowerMissing => MockPreset.Normal,
        _ => null,
    };
}

/// <summary>
/// Simulated sensor readings for Stage 1 (the values of the design package's prototype, with a small random walk so the
/// screen is alive). Nothing here touches a real sensor or device.
/// </summary>
public sealed class MockTelemetryProvider(int seed = 20261124, bool jitter = true) : ITelemetrySource
{
    public const int MaxGpus = 4;

    bool ITelemetrySource.IsMock => true;

    string ITelemetrySource.Describe() => "모의 데이터 (Stage 1) — 상태 전환: F5 정상 · F6 오류/불균형 · F7 미연결 · F8 로딩 · F9 USB 해제/재개 · Shift+F9 1.5초 플래시";

    /// <summary>The simulated sources: the mock itself, and HWiNFO when it is switched off.</summary>
    public IReadOnlyList<Iron.Stage2.SourceStatus> Sources => State.HwInfoOffline
        ? [new("모의 데이터", Iron.Stage2.SourceState.Synthetic, "Stage 1 시뮬레이션 (실측 아님)"), new("HWiNFO REST", Iron.Stage2.SourceState.Offline, "모의: HWiNFO가 실행 중이 아님")]
        : [new("모의 데이터", Iron.Stage2.SourceState.Synthetic, "Stage 1 시뮬레이션 (실측 아님)")];

    public static readonly double[] NormalPins = [1.31, 1.34, 1.29, 1.35, 1.32, 1.20];
    public static readonly double[] ImbalancedPins = [1.82, 2.15, 7.94, 5.10, 3.85, 3.33];

    /// <summary>During a short spike (the "1.5s 불균형 플래시" test) P3 carries this current.</summary>
    public const double SpikePinA = 7.6;

    /// <summary>The simulated cards: name, VRAM (GB) and NVML power limit (W). Only the mock states sizes; real data shows N/A without them.</summary>
    public static readonly (string Name, double VramGb, double PowerLimitW)[] Cards =
    [
        ("RTX 5080", 16, 360),
        ("RTX 5060 Ti", 16, 180),
        ("RTX 4070", 12, 200),
        ("RTX 3060", 12, 170),
    ];

    private readonly Random _random = new(seed);
    private DateTimeOffset? _spikeUntil;

    public MockState State { get; } = new();
    public bool Jitter { get; set; } = jitter;

    public void StartPinSpike(DateTimeOffset now, TimeSpan duration) => _spikeUntil = now + duration;

    public bool IsSpikeActive(DateTimeOffset now) => _spikeUntil is { } until && now < until;

    private long _sample;

    private IReadOnlyList<GpuReading> Names() =>
        [.. Cards.Take(State.GpuCount).Select((c, i) => new GpuReading { Index = i, Name = c.Name, VramTotalGb = c.VramGb, PowerLimitW = c.PowerLimitW })];

    public TelemetryFrame Next(DateTimeOffset now)
    {
        var s = State;
        if (s.Phase == SensorPhase.Initializing)
        {
            return new TelemetryFrame
            {
                Timestamp = now,
                Phase = SensorPhase.Initializing,
                Gpus = Names(),
            };
        }

        if (s.Phase == SensorPhase.NoDevice)
        {
            return new TelemetryFrame
            {
                Timestamp = now,
                Phase = SensorPhase.NoDevice,
                Gpus = Names(),
                Cpu = new CpuReading(J(6, 1.5, 0), null, null, null),
                Ram = new RamReading(J(21, 0.2, 0), 128),
                HardwareFresh = true, // CPU and RAM still answer without a GPU sensor
                ProcessesUnavailableReason = "GPU 어댑터 카운터를 찾지 못했습니다.",
            };
        }

        var hot = s.GpuOverheat;
        var real = s.RealLike;
        var gpus = new List<GpuReading>();
        for (var i = 0; i < s.GpuCount; i++)
        {
            var card = Cards[i];
            var (temp, power, load, vram, clock) = i switch
            {
                0 when real => (J(39, 0.4, 0), J(144, 2.5, 0), Clamp(J(99, 0.6, 0), 0, 100), J(15.3, 0.03, 1), J(2910, 15, -1)),
                1 when real => (J(28, 0.3, 0), J(6, 0.5, 0), 0.0, J(0.3, 0.02, 1), J(180, 0, -1)),
                0 => hot ? (J(76, 0.4, 0), J(318, 4, 0), Clamp(J(98, 1, 0), 0, 100), J(14.6, 0.05, 1), J(2790, 15, -1))
                         : (J(48, 0.4, 0), J(112, 2.5, 0), Clamp(J(66, 3, 0), 0, 100), J(10.8, 0.05, 1), J(2610, 15, -1)),
                1 => hot ? (J(64, 0.4, 0), J(142, 3, 0), Clamp(J(84, 2, 0), 0, 100), J(11.2, 0.05, 1), J(2540, 15, -1))
                         : (J(36, 0.4, 0), J(14, 1, 0), Clamp(J(29, 2, 0), 0, 100), J(4.2, 0.05, 1), J(1890, 15, -1)),
                2 => hot ? (J(58, 0.4, 0), J(182, 3, 0), Clamp(J(88, 2, 0), 0, 100), J(10.2, 0.05, 1), J(2610, 15, -1))
                         : (J(41, 0.4, 0), J(95, 2, 0), Clamp(J(45, 3, 0), 0, 100), J(6.1, 0.05, 1), J(2475, 15, -1)),
                _ => hot ? (J(55, 0.4, 0), J(150, 3, 0), Clamp(J(79, 2, 0), 0, 100), J(9.8, 0.05, 1), J(1867, 15, -1))
                         : (J(38, 0.4, 0), J(62, 2, 0), Clamp(J(18, 2, 0), 0, 100), J(3.4, 0.05, 1), J(1777, 15, -1)),
            };
            gpus.Add(new GpuReading
            {
                Index = i,
                Name = card.Name,
                VramTotalGb = card.VramGb,
                PowerLimitW = card.PowerLimitW,
                TemperatureC = temp,
                PowerW = i == 1 && s.Gpu1PowerMissing ? null : power,
                UtilizationPercent = load,
                VramUsedGb = vram,
                ClockMhz = clock,
            });
        }

        var tctl = hot ? J(71.4, 0.3, 1) : J(52.4, 0.3, 1);
        var cpuLoad = Clamp(real ? J(84, 2, 0) : hot ? J(42, 2, 0) : J(9, 1.5, 0), 0, 100);
        var cpu = s.CpuTemperatureMissing || s.HwInfoOffline ? new CpuReading(cpuLoad, null, null, null) : new CpuReading(cpuLoad, tctl, tctl + 0.6, tctl + 3.4);
        var ram = new RamReading(real ? J(88, 0.3, 0) : hot ? J(68, 0.3, 0) : J(22, 0.2, 0), 128);
        var ssd = new SsdReading(s.SsdTemperatureMissing || s.HwInfoOffline ? null : hot ? J(47, 0.4, 0) : J(39, 0.4, 0),
            real ? J(3, 0.5, 0) : hot ? J(1840, 60, -1) : J(142, 12, 0));

        double[] pins = s.PinImbalance ? [.. ImbalancedPins] : [.. NormalPins];
        for (var i = 0; i < pins.Length; i++)
        {
            pins[i] = Math.Max(0, J(pins[i], 0.03, 2));
        }

        if (IsSpikeActive(now))
        {
            pins[2] = SpikePinA;
        }

        var volts = s.PinImbalance ? J(11.84, 0.02, 2) : J(12.12, 0.02, 2);
        var wireView = s.HwInfoOffline ? WireViewReading.None : new WireViewReading
        {
            Connected = true,
            PinCurrentsA = pins,
            VoltageV = volts,
            PowerW = Math.Round(pins.Sum() * volts, 1),
            ConnectorInC = s.PinImbalance ? J(68.5, 0.3, 1) : J(41.0, 0.3, 1),
            ConnectorOutC = s.PinImbalance ? J(72.1, 0.3, 1) : J(42.4, 0.3, 1),
            FanDutyPercent = s.PinImbalance ? 85 : 0,
            CableRatingW = 600,
            SampleId = ++_sample, // every simulated reading is a new measurement
            AttachedGpuIndex = 0, // the simulated WireView sits on the simulated RTX 5080
        };

        return new TelemetryFrame
        {
            Timestamp = now,
            Phase = SensorPhase.Ready,
            Gpus = gpus,
            Cpu = cpu,
            Ram = ram,
            Ssd = ssd,
            WireView = wireView,
            Flux = new FluxReading(!s.FluxDisconnected, s.IUnityRunning),
            Processes = Processes(hot, real),
        };
    }

    private IReadOnlyList<ProcessReading> Processes(bool heavy, bool realLike)
    {
        var count = State.GpuCount;
        // each row's GPU: its place on the two-GPU PC of the design, another card on a PC with three or four
        string On(int two, int four) => Cards[(count <= 2 ? two : four) % count].Name;
        var rows = new List<ProcessReading>
        {
            new(18420, "basalt-server.exe", On(0, 0), realLike ? 13.94 : heavy ? 11.86 : 9.42, 0.18, U(realLike ? 98 : heavy ? 97 : 64, 3), "Compute_0",
                @"C:\AI\basalt\basalt-server.exe --profile dual-quality --port 8080"),
            new(18421, "basalt-worker-1.exe", On(1, 1), realLike ? 0.12 : heavy ? 9.64 : 3.85, 0.09, U(realLike ? 0 : heavy ? 82 : 28, 3), "Compute_0",
                @"C:\AI\basalt\basalt-worker.exe --device 1 --offload-layers 18"),
            new(2028, "dwm.exe", On(0, 0), 1.12, 0.04, U(3, 1), "3D", @"C:\Windows\System32\dwm.exe"),
            new(14196, "chrome.exe", On(0, 2), 0.24, 0.08, U(2, 1), "VideoDecode",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe --type=gpu-process"),
            new(9912, "Antigravity.exe", On(1, 3), 0.31, 0.02, U(1, 1), "3D", @"%LOCALAPPDATA%\Programs\Antigravity\Antigravity.exe"),
            new(6120, "Code.exe", On(0, 2), 0.18, 0.05, U(1, 1), "3D", @"%LOCALAPPDATA%\Programs\Microsoft VS Code\Code.exe --type=gpu-process"),
            new(7716, "msedgewebview2.exe", On(1, 3), 0.07, 0.02, U(0, 1), "3D",
                @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\msedgewebview2.exe --type=gpu-process"),
            new(10988, "WindowsTerminal.exe", On(0, 0), 0.09, 0.03, U(0, 1), "3D", @"C:\Program Files\WindowsApps\Microsoft.WindowsTerminal\WindowsTerminal.exe"),
            new(13776, "explorer.exe", On(0, 0), 0.06, 0.01, U(0, 1), "3D", @"C:\Windows\explorer.exe"),
            new(5532, "ShellExperienceHost.exe", On(0, 0), 0.05, 0.01, U(0, 1), "3D",
                @"C:\Windows\SystemApps\ShellExperienceHost_cw5n1h2txyewy\ShellExperienceHost.exe"),
            new(8840, "steamwebhelper.exe", On(1, 2), 0.04, 0.02, U(0, 1), "3D", @"C:\Program Files (x86)\Steam\bin\cef\cef.win64\steamwebhelper.exe --type=gpu-process"),
            new(11204, "Discord.exe", On(1, 3), 0.04, 0.01, U(0, 1), "3D", @"%LOCALAPPDATA%\Discord\app\Discord.exe --type=gpu-process"),
            new(6408, "SearchHost.exe", On(0, 0), 0.03, 0.01, U(0, 1), "3D", @"C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\SearchHost.exe"),
            new(7312, "TextInputHost.exe", On(0, 0), 0.02, 0.01, U(0, 1), "3D", @"C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\TextInputHost.exe"),
            new(9020, "OneDrive.exe", On(0, 1), 0.02, 0.00, U(0, 1), "3D", @"%LOCALAPPDATA%\Microsoft\OneDrive\OneDrive.exe"),
            new(3964, "PhoneExperienceHost.exe", On(0, 0), 0.01, 0.00, U(0, 1), "3D", @"C:\Program Files\WindowsApps\Microsoft.YourPhone\PhoneExperienceHost.exe"),
        };

        if (State.ManyProcesses)
        {
            rows.AddRange(
            [
                new(21304, "python.exe", On(0, 1), 0.52, 0.03, U(realLike ? 1 : 4, 1), "Compute_0", @"C:\AI\venv\Scripts\python.exe -m server"),
                new(15872, "obs64.exe", On(1, 2), 0.41, 0.06, U(2, 1), "VideoEncode", @"C:\Program Files\obs-studio\bin\64bit\obs64.exe"),
                new(12044, "NVIDIA Overlay.exe", On(0, 0), 0.08, 0.02, U(0, 1), "3D", @"C:\Program Files\NVIDIA Corporation\NVIDIA app\CEF\NVIDIA Overlay.exe"),
                new(16620, "Spotify.exe", On(1, 3), 0.06, 0.01, U(0, 1), "3D", @"%APPDATA%\Spotify\Spotify.exe --type=gpu-process"),
                new(17208, "slack.exe", On(0, 2), 0.05, 0.01, U(0, 1), "3D", @"%LOCALAPPDATA%\slack\slack.exe --type=gpu-process"),
                new(19932, "Notion.exe", On(1, 1), 0.04, 0.01, U(0, 1), "3D", @"%LOCALAPPDATA%\Programs\Notion\Notion.exe --type=gpu-process"),
            ]);
        }

        rows.Add(new(4, "Basic Render Driver", "Microsoft Basic Render Driver", 0.00, 0.02, 0, "3D", "(소프트웨어 어댑터 — 실제 GPU 아님)", IsSoftwareAdapter: true));
        return rows;
    }

    private double U(double baseline, double amplitude) => Math.Clamp(J(baseline, amplitude, 0), 0, 100);

    /// <summary>Baseline with a small symmetric random offset, rounded to <paramref name="digits"/> (negative = tens).</summary>
    private double J(double baseline, double amplitude, int digits)
    {
        var value = Jitter ? baseline + (_random.NextDouble() * 2 - 1) * amplitude : baseline;
        return digits >= 0 ? Math.Round(value, digits) : Math.Round(value / 10) * 10;
    }

    private static double Clamp(double value, double min, double max) => Math.Clamp(value, min, max);
}
