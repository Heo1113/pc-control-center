using System.Runtime.CompilerServices;
using Iron.ProcessIdentity;
using Iron.Stage2;

namespace Iron.App.Presentation;

/// <summary>Where the readings of the window come from: the Stage 1 mock values or Stage 2's real readers.</summary>
public interface ITelemetrySource
{
    /// <summary>The reading for the UI timer (never waits for a sensor).</summary>
    TelemetryFrame Next(DateTimeOffset now);

    bool IsMock { get; }

    /// <summary>One line per source ("NVML (GPU): 실측", "HWiNFO REST: 미연결 …"): the soak log and the diagnostics text.</summary>
    string Describe();

    /// <summary>The state of every source of the last reading (settings → 진단 → 데이터 소스).</summary>
    IReadOnlyList<SourceStatus> Sources { get; }
}

/// <summary>
/// Stage 2: the newest values of the real readers (<see cref="Stage2Collector"/>) mapped to the Stage 1 frame. Nothing is
/// invented: a value no reader gives stays null (shown as N/A). FLUX PRO output is not part of Stage 2's data connection.
/// </summary>
public sealed class RealTelemetrySource(Func<DateTimeOffset, Stage2Frame> latest) : ITelemetrySource
{
    private IReadOnlyList<Stage2Process>? _cachedStage2Processes;
    private IReadOnlyList<ProcessReading>? _cachedMappedProcesses;

    public Stage2Frame? LastFrame { get; private set; }

    public bool IsMock => false;

    internal Func<DimmSample>? ReadDimms { get; init; }

    public TelemetryFrame Next(DateTimeOffset now)
    {
        var raw = latest(now);
        var ram = ReadDimms?.Invoke();
        LastFrame = ram is null ? raw : raw with { Sources = [.. raw.Sources, ram.Status] };
        IReadOnlyList<ProcessReading> processes;
        if (ReferenceEquals(LastFrame.Processes, _cachedStage2Processes) && _cachedMappedProcesses is not null)
        {
            processes = _cachedMappedProcesses;
        }
        else
        {
            processes = MapProcesses(LastFrame.Processes);
            _cachedStage2Processes = LastFrame.Processes;
            _cachedMappedProcesses = processes;
        }

        var frame = Map(LastFrame, processes);
        return ram is null ? frame : frame with { Dimms = ram };
    }

    public string Describe() => Describe(LastFrame?.Sources ?? []);

    public IReadOnlyList<SourceStatus> Sources => LastFrame?.Sources ?? [];

    public static string Describe(IReadOnlyList<SourceStatus> sources) =>
        "실측 데이터 (Stage 2)\n" + string.Join("\n", sources.Select(s => s.Name + ": " + StateText(s.State) + (s.Detail is { Length: > 0 } d ? " — " + d : "")));

    /// <summary>A source state in words ("실측", "미연결", ...).</summary>
    public static string StateText(SourceState s) => s switch
    {
        SourceState.Live => "실측",
        SourceState.Connecting => "연결 중",
        SourceState.Stale => "값 지연(표시 안 함)",
        SourceState.Offline => "미연결",
        SourceState.Unavailable => "사용 불가",
        SourceState.Synthetic => "합성 시험 데이터(실측 아님)",
        SourceState.Partial => "일부 실측(일부 값 N/A)",
        _ => "꺼짐",
    };

    /// <summary>Where the SSD temperature came from, in the words of the tile tooltip and 진단; null without a value.</summary>
    public static string? SsdSourceText(Stage2TemperatureSource source) => source switch
    {
        Stage2TemperatureSource.WindowsStorageDriver => "Windows 저장장치 드라이버",
        Stage2TemperatureSource.HwInfo => "HWiNFO",
        _ => null,
    };

    public static TelemetryFrame Map(Stage2Frame f) => Map(f, MapProcesses(f.Processes));

    private static IReadOnlyList<ProcessReading> MapProcesses(IReadOnlyList<Stage2Process> source)
    {
        if (source.Count == 0)
        {
            return [];
        }

        var list = new List<ProcessReading>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            var p = source[i];
            IReadOnlyList<AdapterUsage>? others = null;
            if (p.OtherAdapters is { Count: > 0 } rawOthers)
            {
                var mapped = new AdapterUsage[rawOthers.Count];
                for (var j = 0; j < rawOthers.Count; j++)
                {
                    var o = rawOthers[j];
                    mapped[j] = new AdapterUsage(o.Adapter, o.Luid, o.DedicatedGb, o.SharedGb, o.UtilizationPercent, o.Engine, o.IsSoftwareAdapter);
                }

                others = mapped;
            }

            list.Add(new ProcessReading(p.Pid, p.ImageName, p.Adapter, p.DedicatedGb, p.SharedGb, p.UtilizationPercent, p.Engine,
                p.CommandLine, p.IsSoftwareAdapter, p.AdapterLuid, p.StartTicks, others));
        }

        return list;
    }

    private static TelemetryFrame Map(Stage2Frame f, IReadOnlyList<ProcessReading> processes)
    {
        List<GpuReading> gpus;
        if (f.Gpus.Count == 0)
        {
            gpus = [];
        }
        else
        {
            gpus = new List<GpuReading>(f.Gpus.Count);
            for (var i = 0; i < f.Gpus.Count; i++)
            {
                var g = f.Gpus[i];
                gpus.Add(new GpuReading
                {
                    Index = g.Index,
                    Name = g.Name,
                    TemperatureC = g.TemperatureC,
                    PowerW = g.PowerW,
                    UtilizationPercent = g.UtilizationPercent,
                    VramUsedGb = g.VramUsedGb,
                    VramTotalGb = g.VramTotalGb, // null stays null (N/A): no assumed card size
                    ClockMhz = g.ClockMhz,
                    PowerLimitW = g.PowerLimitW,
                });
            }
        }

        return new()
        {
            Timestamp = f.Timestamp,
            IsMock = false,
            Phase = f.Phase switch
            {
                Stage2Phase.Ready => SensorPhase.Ready,
                Stage2Phase.NoDevice => SensorPhase.NoDevice,
                _ => SensorPhase.Initializing,
            },
            Gpus = gpus,
            Cpu = new CpuReading(f.Cpu.LoadPercent, f.Cpu.TctlC, f.Cpu.PackageC, f.Cpu.CoreMaxC, f.Cpu.Name, f.Cpu.PackagePowerW),
            Devices = f.Devices is { } d ? new DeviceInventory(d.FluxUsbPresent, d.WireViewUsbPresent) : null,
            Ram = new RamReading(f.RamUsedGb, f.RamTotalGb), // null stays null (N/A): no assumed RAM size
            Ssd = new SsdReading(f.SsdTemperatureC, f.SsdReadMBps, SsdSourceText(f.SsdTemperatureSource), f.SsdTemperatureDetail),
            HardwareFresh = f.HardwareFresh,
            ProcessCountersFresh = f.ProcessCountersFresh,
            WireView = f.WireView.Connected
                ? new WireViewReading
                {
                    Connected = true,
                    PowerW = f.WireView.PowerW,
                    VoltageV = f.WireView.VoltageV,
                    ConnectorInC = f.WireView.ConnectorInC,
                    ConnectorOutC = f.WireView.ConnectorOutC,
                    PinCurrentsA = f.WireView.PinCurrentsA,
                    SampleId = f.WireView.Sequence, // HWiNFO's measurement count: a repeated measurement is not a new reading
                    PinRun = f.WireView.PinRun, // consecutive measurements as the provider saw them (pin warning, IRON-02)
                    AttachedGpuIndex = null, // which card the WireView is on is not known from HWiNFO
                }
                : WireViewReading.None,
            // no send in Stage 2: the display's state is what Windows lists, never "not found" when it is plugged in (IRON-05)
            Flux = new FluxReading(false, false, SendSupported: false, DevicePresent: f.Devices?.FluxUsbPresent),
            // the command line is the identity module's redacted text, never the process's own
            ProcessesUnavailableReason = f.ProcessesUnavailable,
            Processes = processes,
        };
    }
}

/// <summary>
/// Stage 2 identity of a row: the native resolver's result for the PID (looked up in its last snapshot, so a reused PID is
/// never given the old identity). Until it is resolved the row shows its executable name and "식별 중".
/// </summary>
public sealed class RealProcessIdentityProvider(Func<int, ProcessIdentityInfo?> identityOf) : IProcessIdentityProvider
{
    /// <summary>The resolver's identity for a row only when it is the same process instance (creation time, or name when unknown).</summary>
    private ProcessIdentityInfo? Of(ProcessReading r) => identityOf(r.Pid) is { } i && Composer.SameInstance(i, r.StartTicks, r.Name) ? i : null;

    private readonly ConditionalWeakTable<ProcessIdentityInfo, ProcessIdentityView> _views = new();
    private readonly Dictionary<(int, string), ProcessIdentityView> _pending = [];

    public ProcessIdentityView Identify(ProcessReading reading)
    {
        if (Of(reading) is { } info)
        {
            return _views.GetValue(info, ProcessIdentityView.From);
        }

        if (_pending.Count > 512)
        {
            _pending.Clear();
        }

        var key = (reading.Pid, reading.Name);
        if (!_pending.TryGetValue(key, out var view))
        {
            _pending[key] = view = ProcessIdentityView.From(IdentityComposer.ComposePending(reading.Pid, reading.Name));
        }

        return view;
    }
}
