using Iron.ProcessIdentity;

namespace Iron.Stage2;

/// <summary>Life cycle of the readers (the same meaning as Stage 1's sensor phase).</summary>
public enum Stage2Phase
{
    Ready,
    Initializing,

    /// <summary>No GPU reader answers (NVML missing or no NVIDIA GPU). CPU, RAM and the process list may still work.</summary>
    NoDevice,
}

/// <summary>State of one source for the status tooltip and the probe report.</summary>
public enum SourceState
{
    /// <summary>Not started or switched off.</summary>
    Off,
    Connecting,
    Live,

    /// <summary>Answers stopped recently, or they come but the sensors' own time has not advanced: the values are not shown.</summary>
    Stale,
    Offline,

    /// <summary>Not available on this PC (no NVIDIA driver, no counters ...). Values stay N/A.</summary>
    Unavailable,

    /// <summary>Values flow and are current, but the source says they are a synthetic test fixture (not real sensors).</summary>
    Synthetic,

    /// <summary>Values flow, but some series could not be read (those are N/A, never 0).</summary>
    Partial,
}

public sealed record SourceStatus(string Name, SourceState State, string? Detail = null);

/// <param name="PowerLimitW">NVML enforced power limit (scales the board power meter); null when not reported.</param>
public sealed record Stage2Gpu(int Index, string Name, double? TemperatureC, double? PowerW, double? UtilizationPercent, double? VramUsedGb,
    double? VramTotalGb, double? ClockMhz, double? PowerLimitW = null);

/// <param name="Name">The processor's model ("9800X3D") from Windows; null when unknown.</param>
/// <param name="PackagePowerW">CPU package power from HWiNFO (RC3 mapping); null without HWiNFO.</param>
public sealed record Stage2Cpu(double? LoadPercent, double? TctlC, double? PackageC, double? CoreMaxC, string? Name = null, double? PackagePowerW = null);

/// <summary>
/// Which USB devices Windows lists (Plug and Play, read only; nothing is opened). Null = not known (not scanned yet, not
/// Windows, external-device detection switched off (<see cref="Stage2Options.DetectExternalDevices"/>), or the last scan is too old). Presence is not ownership: IRON never opens the WireView COM port and does not send to the FLUX PRO in Stage 2.
/// </summary>
public sealed record Stage2Devices(bool? FluxUsbPresent, bool? WireViewUsbPresent);

/// <summary>WireView Pro II as HWiNFO reports it (read only; IRON never opens its USB port).</summary>
/// <param name="Sequence">HWiNFO's distinct-measurement count for these values (see <see cref="HwInfo.HwInfoValues.Sequence"/>).</param>
/// <param name="PinRun">
/// The six pin currents of the last consecutive HWiNFO measurements, oldest first, at most three (see <see cref="HwInfo.PinRun"/>):
/// the provider keeps it on every measurement it sees, so the 3-reading pin warning does not depend on the window timer
/// (IRON-02). Null = not provided (the simulation and hand-made frames): the window then counts consecutive sample numbers.
/// </param>
public sealed record Stage2WireView(bool Connected, double? PowerW, double? VoltageV, double? ConnectorInC, double? ConnectorOutC,
    IReadOnlyList<double> PinCurrentsA, string Completeness, long Sequence = 0, IReadOnlyList<IReadOnlyList<double>>? PinRun = null)
{
    public static Stage2WireView None { get; } = new(false, null, null, null, null, [], "ABSENT");
}

/// <summary>A process's memory on one more adapter (WDDM counters of that adapter only).</summary>
/// <param name="Luid">The adapter's LUID: the GPU's identity (two cards of the same model have the same name).</param>
public sealed record AdapterShare(string Adapter, double? DedicatedGb, double? SharedGb, long Luid = 0, double? UtilizationPercent = 0, string Engine = "",
    bool IsSoftwareAdapter = false);

/// <param name="CommandLine">Always the redacted command line (secrets and the user profile name removed); empty until identified.</param>
/// <param name="OtherAdapters">
/// The process's memory and engine use on adapters other than <paramref name="Adapter"/> (the representative GPU, most dedicated
/// memory). The window lists the process under each GPU filter it uses and names the others in the tooltip; see docs/IRON_STAGE2.md, "듀얼 GPU".
/// </param>
/// <param name="AdapterLuid">LUID of <paramref name="Adapter"/>.</param>
/// <param name="StartTicks">Creation time of the process (UTC ticks, from the WDDM reader's process table); 0 = not known.</param>
/// <remarks>Dedicated/shared memory and engine load are null when that counter was not read (IRON-04): never shown as 0.</remarks>
public sealed record Stage2Process(int Pid, string ImageName, string Adapter, double? DedicatedGb, double? SharedGb, double? UtilizationPercent,
    string Engine, string CommandLine, bool IsSoftwareAdapter, ProcessIdentityInfo? Identity, IReadOnlyList<AdapterShare>? OtherAdapters = null,
    long AdapterLuid = 0, long StartTicks = 0);

/// <summary>Where <see cref="Stage2Frame.SsdTemperatureC"/> came from.</summary>
public enum Stage2TemperatureSource
{
    /// <summary>No source gave a value (the temperature is N/A; <see cref="Stage2Frame.SsdTemperatureDetail"/> says why).</summary>
    None,

    /// <summary>Windows' storage driver (IOCTL_STORAGE_QUERY_PROPERTY, StorageDeviceTemperatureProperty) — "Windows 저장장치 드라이버".</summary>
    WindowsStorageDriver,

    /// <summary>HWiNFO's S.M.A.R.T. drive groups matched to Windows NVMe disks (RC3 mapping) — "HWiNFO".</summary>
    HwInfo,
}

/// <summary>
/// One NVMe disk's temperature as Windows' storage driver reports it (no administrator rights: the disk is opened with no access
/// rights and only queried). <paramref name="TemperatureC"/> is the composite temperature (sensor index 0 of
/// STORAGE_TEMPERATURE_DATA_DESCRIPTOR), null with <paramref name="Reason"/> when it was not reported, not plausible or not read.
/// </summary>
/// <param name="DiskNumber">Windows' physical disk number (PhysicalDriveN); null when Windows did not give it.</param>
/// <param name="Model">The disk's product id or Plug and Play name (never the serial number).</param>
/// <param name="SensorCount">How many temperature entries the driver returned (0 when none were read).</param>
public sealed record NvmeDiskTemperature(int? DiskNumber, string? Model, double? TemperatureC, string? Reason, int SensorCount = 0);

/// <summary>One read of every NVMe disk's temperature through Windows' storage driver.</summary>
/// <param name="Disks">NVMe disks only (STORAGE_BUS_TYPE 17); empty when there are none or the read failed.</param>
/// <param name="Error">Why nothing could be read (the read failed or did not finish in time); null when it ran.</param>
/// <param name="Note">Something that limits the result although it ran (for example a disk that could not be opened, whose bus is therefore unknown).</param>
public sealed record NvmeTemperatureReading(IReadOnlyList<NvmeDiskTemperature> Disks, string? Error = null, string? Note = null)
{
    /// <summary>Disks with a plausible temperature.</summary>
    public int ValidCount => Disks.Count(d => d.TemperatureC is not null);

    /// <summary>The highest plausible NVMe temperature; null when no disk gave one.</summary>
    public double? MaxC => ValidCount > 0 ? Disks.Where(d => d.TemperatureC is not null).Max(d => d.TemperatureC!.Value) : null;
}

public sealed record Stage2Frame
{
    public required DateTimeOffset Timestamp { get; init; }
    public Stage2Phase Phase { get; init; } = Stage2Phase.Initializing;
    public IReadOnlyList<Stage2Gpu> Gpus { get; init; } = [];
    public Stage2Cpu Cpu { get; init; } = new(null, null, null, null);
    public double? RamUsedGb { get; init; }
    public double? RamTotalGb { get; init; }
    /// <summary>Highest NVMe temperature: from Windows' storage driver when at least one NVMe disk gave a value, otherwise from HWiNFO.</summary>
    public double? SsdTemperatureC { get; init; }

    /// <summary>Which source <see cref="SsdTemperatureC"/> came from (<see cref="Stage2TemperatureSource.None"/> when it is null).</summary>
    public Stage2TemperatureSource SsdTemperatureSource { get; init; }

    /// <summary>For the tile tooltip: how many NVMe disks gave a value, or why the temperature is N/A.</summary>
    public string? SsdTemperatureDetail { get; init; }

    /// <summary>Each NVMe disk as Windows' storage driver reported it (empty when that reader is off, not Windows or its value is too old).</summary>
    public IReadOnlyList<NvmeDiskTemperature> NvmeDisks { get; init; } = [];

    public double? SsdReadMBps { get; init; }
    public Stage2WireView WireView { get; init; } = Stage2WireView.None;
    public IReadOnlyList<Stage2Process> Processes { get; init; } = [];

    /// <summary>Why <see cref="Processes"/> is empty because the WDDM counters gave nothing current (null when they did).</summary>
    public string? ProcessesUnavailable { get; init; }

    public IReadOnlyList<SourceStatus> Sources { get; init; } = [];

    public Stage2Devices? Devices { get; init; }

    /// <summary>
    /// The hardware loop (NVML, Windows CPU·RAM, disk read rate) has a current reading. False before its first pass and when its
    /// last pass is too old (then <see cref="Phase"/> is NoDevice/Initializing although NVML may exist): judge CPU and RAM by this,
    /// not by <see cref="Phase"/>.
    /// </summary>
    public bool HardwareFresh { get; init; }

    /// <summary>NVML reports at least one GPU in a current reading (the GPU cards have values). Only the GPU cards depend on it.</summary>
    public bool GpuSensorAvailable { get; init; }

    /// <summary>The WDDM per-process counters have a current reading (the process list is independent of NVML and of <see cref="Phase"/>).</summary>
    public bool ProcessCountersFresh { get; init; }
}
