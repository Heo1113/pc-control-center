namespace Iron.App.Presentation;

/// <summary>Where the sensors are in their life cycle (the LED shows it before any value).</summary>
public enum SensorPhase
{
    /// <summary>Values are flowing.</summary>
    Ready,

    /// <summary>Sensors are being opened; no value yet (amber LED, "센서 초기화 중...").</summary>
    Initializing,

    /// <summary>No GPU sensor answers (grey LED, "미연결"). CPU and RAM counters may still work.</summary>
    NoDevice,
}

/// <summary>One GPU as the NVML reader reports it (Stage 1: simulated). Null = not measured, shown as "—" or N/A.</summary>
public sealed record GpuReading
{
    public required int Index { get; init; }

    /// <summary>Short model name shown on the card ("RTX 5080").</summary>
    public required string Name { get; init; }

    public double? TemperatureC { get; init; }
    public double? PowerW { get; init; }
    public double? UtilizationPercent { get; init; }
    public double? VramUsedGb { get; init; }

    /// <summary>Total VRAM as the reader reports it; null = not known (shown as N/A, never a guessed size).</summary>
    public double? VramTotalGb { get; init; }
    public double? ClockMhz { get; init; }

    /// <summary>NVML power limit (Stage 2): scales the board power meter. Null in the mock (it states its cards' sizes itself).</summary>
    public double? PowerLimitW { get; init; }
}

/// <summary>CPU load and the three temperature sensors the FLUX PRO display can show.</summary>
/// <param name="Name">The processor model ("9800X3D", Stage 2 from Windows); null = not known.</param>
/// <param name="PackagePowerW">CPU package power (Stage 2 from HWiNFO); null without it.</param>
public sealed record CpuReading(double? LoadPercent, double? TctlC, double? PackageC, double? CoreMaxC, string? Name = null, double? PackagePowerW = null);

/// <param name="TotalGb">Installed RAM as Windows reports it; null = not known (shown as N/A, never a guessed size).</param>
public sealed record RamReading(double? UsedGb, double? TotalGb);

/// <param name="TemperatureSource">Where the temperature came from, in words ("Windows 저장장치 드라이버", "HWiNFO"); null = mock / none.</param>
/// <param name="TemperatureDetail">Stage 2: how many NVMe disks gave a value, or why the temperature is N/A (tile tooltip).</param>
public sealed record SsdReading(double? TemperatureC, double? ReadMBps, string? TemperatureSource = null, string? TemperatureDetail = null);

/// <summary>
/// Thermal Grizzly WireView Pro II (12V-2x6 connector, read-only telemetry). Measures only what passes the connector;
/// never added to or substituted for the NVML board power.
/// </summary>
public sealed record WireViewReading
{
    public static WireViewReading None { get; } = new();

    public bool Connected { get; init; }
    public double? PowerW { get; init; }
    public double? VoltageV { get; init; }
    public double? ConnectorInC { get; init; }
    public double? ConnectorOutC { get; init; }
    public double? FanDutyPercent { get; init; }
    public int? CableRatingW { get; init; }

    /// <summary>Currents of the six 12 V pins P1..P6 (empty when not connected).</summary>
    public IReadOnlyList<double> PinCurrentsA { get; init; } = [];

    /// <summary>
    /// Identity of the measurement these values come from (Stage 2: HWiNFO's measurement count; mock: one per simulated
    /// reading). Without <see cref="PinRun"/> the pin warning advances only when this is exactly one more than the last counted
    /// number: the same number again never adds (a UI tick showing the same measurement), a jump restarts the count (readings
    /// in between were not seen), null cannot show continuity and restarts it too (IRON-02).
    /// </summary>
    public long? SampleId { get; init; }

    /// <summary>
    /// Stage 2: the six pin currents of the last consecutive HWiNFO measurements as the provider saw every one of them (oldest
    /// first, at most three; gaps, failures, restarts and incomplete pin sets end it). When present, the pin warning is decided
    /// on this run alone, independent of how often the window refreshes (IRON-02 re-audit). Null = not provided.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<double>>? PinRun { get; init; }

    /// <summary>
    /// Index of the GPU whose 12V-2x6 connector the WireView sits on, when known (mock: GPU 0). Null in Stage 2: nothing
    /// tells IRON which card it is on, so the NVML − WireView difference is not computed (IRON-10).
    /// </summary>
    public int? AttachedGpuIndex { get; init; }
}

/// <summary>Antec FLUX PRO side-panel display (one-way USB HID temperature output).</summary>
/// <param name="SendSupported">False in Stage 2: IRON does not send to the display (a separate development step).</param>
/// <param name="DevicePresent">Whether Windows lists the display's USB device (Stage 2, read only); null = not known.</param>
public sealed record FluxReading(bool Connected, bool IUnityRunning, bool SendSupported = true, bool? DevicePresent = null);

/// <summary>Which USB devices Windows lists (Stage 2, Plug and Play, read only). Null fields = not known; the mock has none.</summary>
public sealed record DeviceInventory(bool? FluxUsbPresent, bool? WireViewUsbPresent);

/// <summary>One process's memory and engine use on one GPU (that adapter's WDDM counters only; never summed across GPUs).</summary>
/// <param name="Luid">The adapter's LUID (Stage 2); 0 = not known (Stage 1 mock rows), then the name identifies the GPU.</param>
/// <remarks>Memory and engine load are null when that WDDM counter was not read (IRON-04): shown as "—", sorted last, never 0.</remarks>
public sealed record AdapterUsage(string Adapter, long Luid, double? DedicatedGb, double? SharedGb, double? UtilizationPercent, string Engine,
    bool IsSoftwareAdapter = false)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> LuidIds = new();

    /// <summary>
    /// Internal identity of the GPU: its LUID, never its model name (two cards of the same model stay apart). The name is
    /// used only for mock rows, which have no LUID.
    /// </summary>
    public string Id => FormatId(Luid, Adapter);

    internal static string FormatId(long luid, string adapter) => luid != 0
        ? LuidIds.GetOrAdd(luid, static v => "luid:" + v.ToString("X", System.Globalization.CultureInfo.InvariantCulture))
        : "name:" + adapter;
}

/// <summary>
/// One process's GPU memory as the Windows WDDM counters (PDH) report it. Never mixed with NVML values. The row values are
/// one GPU's: the representative GPU (most dedicated memory) in "전체", the chosen GPU under a GPU filter.
/// </summary>
/// <param name="AdapterLuid">LUID of <paramref name="Adapter"/> (Stage 2); 0 for mock rows.</param>
/// <param name="StartTicks">The process's creation time (UTC ticks, Stage 2): with the PID it tells a reused PID apart; 0 = not known.</param>
/// <param name="OtherAdapters">The process's use of the other GPUs (Stage 2), shown in the tooltip, never added to the row values.</param>
public sealed record ProcessReading(
    int Pid,
    string Name,
    string Adapter,
    double? DedicatedGb,
    double? SharedGb,
    double? UtilizationPercent,
    string Engine,
    string CommandLine,
    bool IsSoftwareAdapter = false,
    long AdapterLuid = 0,
    long StartTicks = 0,
    IReadOnlyList<AdapterUsage>? OtherAdapters = null)
{
    /// <summary>The GPU the row values belong to.</summary>
    public AdapterUsage Shown => new(Adapter, AdapterLuid, DedicatedGb, SharedGb, UtilizationPercent, Engine, IsSoftwareAdapter);

    /// <summary>Identity of the representative GPU without allocating an <see cref="AdapterUsage"/>.</summary>
    internal string ShownId => AdapterUsage.FormatId(AdapterLuid, Adapter);

    /// <summary>Every GPU the process uses: the shown one first.</summary>
    public IEnumerable<AdapterUsage> Usages => OtherAdapters is { Count: > 0 } o ? [Shown, .. o] : [Shown];

    /// <summary>The process instance: PID plus creation time (a reused PID is another process).</summary>
    public (int Pid, long StartTicks) Instance => (Pid, StartTicks);

    /// <summary>True when two readings carry identical values (including OtherAdapters) so UI row projection can be skipped.</summary>
    internal bool SameValues(ProcessReading other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (Pid != other.Pid || StartTicks != other.StartTicks || AdapterLuid != other.AdapterLuid
            || IsSoftwareAdapter != other.IsSoftwareAdapter || DedicatedGb != other.DedicatedGb
            || SharedGb != other.SharedGb || UtilizationPercent != other.UtilizationPercent
            || !string.Equals(Name, other.Name, StringComparison.Ordinal)
            || !string.Equals(Adapter, other.Adapter, StringComparison.Ordinal)
            || !string.Equals(Engine, other.Engine, StringComparison.Ordinal)
            || !string.Equals(CommandLine, other.CommandLine, StringComparison.Ordinal))
        {
            return false;
        }

        var a = OtherAdapters;
        var b = other.OtherAdapters;
        var aCount = a?.Count ?? 0;
        var bCount = b?.Count ?? 0;
        if (aCount != bCount)
        {
            return false;
        }

        for (var i = 0; i < aCount; i++)
        {
            if (a![i] != b![i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The same process with the values of one of its GPUs (the others move to <see cref="OtherAdapters"/>).</summary>
    public ProcessReading On(AdapterUsage u) => this with
    {
        Adapter = u.Adapter,
        AdapterLuid = u.Luid,
        DedicatedGb = u.DedicatedGb,
        SharedGb = u.SharedGb,
        UtilizationPercent = u.UtilizationPercent,
        Engine = u.Engine,
        IsSoftwareAdapter = u.IsSoftwareAdapter,
        OtherAdapters = [.. Usages.Where(x => x.Id != u.Id)],
    };
}

/// <summary>Everything one reading of the sensors gives (Stage 1: one simulated reading).</summary>
public sealed record TelemetryFrame
{
    public required DateTimeOffset Timestamp { get; init; }
    public SensorPhase Phase { get; init; } = SensorPhase.Ready;
    public required IReadOnlyList<GpuReading> Gpus { get; init; }
    public CpuReading Cpu { get; init; } = new(null, null, null, null);
    public RamReading Ram { get; init; } = new(null, null);
    internal DimmSample? Dimms { get; init; }
    public SsdReading Ssd { get; init; } = new(null, null);
    public WireViewReading WireView { get; init; } = WireViewReading.None;
    public FluxReading Flux { get; init; } = new(false, false);
    public IReadOnlyList<ProcessReading> Processes { get; init; } = [];

    /// <summary>Stage 2: the USB devices Windows lists (null in the mock).</summary>
    public DeviceInventory? Devices { get; init; }

    /// <summary>Stage 2: why the process list is empty when the WDDM counters gave nothing current (null otherwise).</summary>
    public string? ProcessesUnavailableReason { get; init; }

    /// <summary>Stage 1: every value is simulated.</summary>
    public bool IsMock { get; init; } = true;

    /// <summary>
    /// Stage 2: the CPU·RAM·disk counters have a current reading, whatever NVML does (audit P1). Null = not reported (the mock,
    /// hand-made frames): then <see cref="Phase"/> decides.
    /// </summary>
    public bool? HardwareFresh { get; init; }

    /// <summary>Stage 2: the per-process GPU memory counters have a current reading (independent of NVML). Null = not reported.</summary>
    public bool? ProcessCountersFresh { get; init; }

    /// <summary>The CPU, RAM and SSD tiles show values (or N/A with their label) instead of "—".</summary>
    public bool SystemMeasuring => HardwareFresh ?? Phase == SensorPhase.Ready;
}
