using System.Diagnostics;
using Iron.ProcessIdentity;
using Iron.Stage2.HwInfo;
using Iron.Stage2.Windows;
using LocalAiPerf.Core.Hardware;
using LocalAiPerf.Core.Settings;
using LocalAiPerf.Telemetry;
using PcControlCenter.GpuMemory;
using PcControlCenter.GpuMemory.Windows;

namespace Iron.Stage2;

public sealed record Stage2Options
{
    /// <summary>NVML GPUs, CPU load and RAM (the existing reader of this repository).</summary>
    public TimeSpan HardwareInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Per-process GPU memory (WDDM counters) and the process list given to the identity resolver.</summary>
    public TimeSpan ProcessInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>HWiNFO REST (loopback only); null = not used (CPU temperature, NVMe temperature and WireView stay N/A).</summary>
    public Uri? HwInfoUrl { get; init; } = new("http://127.0.0.1:8764/");

    /// <summary>
    /// HWiNFO poll period while external devices are detected (<see cref="DetectExternalDevices"/>): 1 s so the WireView pin run
    /// sees every HWiNFO measurement. Without external devices the period is at least <see cref="HwInfoIntervalWithoutExternalDevices"/>.
    /// </summary>
    public TimeSpan HwInfoInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>HWiNFO poll period when external devices are not detected (CPU and NVMe temperature only; HWiNFO updates about every 2 s).</summary>
    public TimeSpan HwInfoIntervalWithoutExternalDevices { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Engine use per process (3D/Compute/Video) from the WDDM engine counters. Only the engine counters are read
    /// (<see cref="GpuMemoryReadRequest.IncludeEngines"/>): no process scans, model file reads or listener lookups.
    /// </summary>
    public bool GpuEngineDetails { get; init; } = true;

    /// <summary>
    /// Whether the USB Plug and Play list is scanned for the FLUX PRO and the WireView (read only, nothing opened). Off by
    /// default: no scan runs and <see cref="Stage2Frame.Devices"/> is null ("not known", never "absent"). Can be changed while
    /// running with <see cref="Stage2Collector.SetDetectExternalDevices"/>.
    /// </summary>
    public bool DetectExternalDevices { get; init; }

    /// <summary>Hardware loop period while in the background (window hidden; the tray still shows GPU temperature and status).</summary>
    public TimeSpan BackgroundHardwareInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Process loop period (WDDM memory, identity) while in the background; engine counters are paused there.</summary>
    public TimeSpan BackgroundProcessInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>HWiNFO poll period while in the background.</summary>
    public TimeSpan BackgroundHwInfoInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// NVMe temperature from Windows' storage driver (IOCTL_STORAGE_QUERY_PROPERTY, StorageDeviceTemperatureProperty, disks
    /// opened with no access rights). When it gives a value it is used instead of HWiNFO's; otherwise HWiNFO's stays the source.
    /// </summary>
    public bool NativeNvmeTemperature { get; init; } = true;

    /// <summary>NVMe temperature read period (NVMe temperature changes slowly).</summary>
    public TimeSpan NvmeTemperatureInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>NVMe temperature read period while in the background (the tray does not show it).</summary>
    public TimeSpan BackgroundNvmeTemperatureInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long one NVMe temperature read may take before it is given up (a call Windows does not return from).</summary>
    public TimeSpan NvmeTemperatureTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>The periods the loops run at now (depend on <see cref="Stage2Collector.IsBackground"/> and external-device detection).</summary>
/// <param name="Engines">Whether the WDDM engine counters are read now (paused in the background).</param>
public sealed record Stage2Intervals(TimeSpan Hardware, TimeSpan Process, TimeSpan HwInfo, TimeSpan NvmeTemperature, bool Engines, bool Background,
    bool DetectExternalDevices);

public sealed record Stage2Stats(long HardwareReads, long HardwareSkipped, double HardwareLastMs, long ProcessReads, long ProcessSkipped, double ProcessLastMs,
    HwInfoStats? HwInfo, ResolverStats? Identity, long HardwareErrors = 0, long ProcessErrors = 0);

/// <summary>
/// A reading and when it was taken (monotonic <see cref="TimeProvider.GetTimestamp"/>), so its age can be judged, and the loop
/// period it was taken under (zero = not recorded): a reading is judged by the longer of that period and the current one, so a
/// reading taken under the background period is not called stale because the period just got shorter.
/// </summary>
internal sealed record Timed<T>(T Value, long At, TimeSpan Interval = default);

/// <summary>One pass of the hardware loop: NVML GPUs, CPU load and RAM, the disk read rate, and whether NVML answered.</summary>
internal sealed record HardwareReading(HardwareSnapshot Snapshot, double? DiskReadBytesPerSec, bool GpuAvailable)
{
    /// <summary>No values (a failed pass, or a loop that has stopped): GPU cards, CPU and RAM show N/A, never an older value.</summary>
    public static HardwareReading Empty(DateTimeOffset at) => new(new HardwareSnapshot { Timestamp = at }, null, false);
}

/// <summary>
/// How old a reading may be before it is no longer shown: three periods of its loop, at least 3 s (the HWiNFO rule of RC3.2).
/// A loop that hangs (a driver call that does not return) or has stopped thus never leaves its last values on screen as if
/// they were current; the source is reported as <see cref="SourceState.Stale"/> instead.
/// </summary>
internal static class Freshness
{
    public static readonly TimeSpan MinAge = TimeSpan.FromSeconds(3);

    public static TimeSpan MaxAge(TimeSpan interval) => interval * 3 > MinAge ? interval * 3 : MinAge;

    /// <summary>The age limit of a reading taken under <paramref name="readingInterval"/> while the loop now runs at <paramref name="current"/>.</summary>
    public static TimeSpan MaxAge(TimeSpan current, TimeSpan readingInterval) => MaxAge(current > readingInterval ? current : readingInterval);

    /// <summary>A status aged like a reading: a live (or partial/connecting) state turns stale once its last update is too old.</summary>
    public static SourceStatus Aged(TimeProvider time, SourceStatus s, long? at, TimeSpan maxAge)
    {
        if (at is not long t)
        {
            return s;
        }

        var age = time.GetElapsedTime(t);
        return age > maxAge && s.State is SourceState.Live or SourceState.Connecting or SourceState.Partial ? Stale(s, age) : s;
    }

    public static SourceStatus Stale(SourceStatus s, TimeSpan age) =>
        s with { State = SourceState.Stale, Detail = $"마지막 값 {Math.Floor(age.TotalSeconds):0}초 전 — 표시하지 않음" };
}

/// <summary>
/// Owns the real readers on their own background threads and composes the newest values on demand (the UI timer calls
/// <see cref="Latest"/>, which never waits for a sensor). Each loop keeps its period and skips a period it missed instead
/// of catching up. Readers that cannot run on this PC report why and leave their values N/A.
/// <para>
/// Periods and how old a value may be before it is hidden (defaults; foreground / background, see <see cref="SetBackground"/>):
/// <code>
/// loop                         foreground                       background
/// hardware (NVML, CPU, RAM)    1 s  → hidden after 3 s          2 s  → 6 s
/// processes (WDDM, identity)   2 s  → 6 s, engines read         10 s → 30 s, engines paused (N/A)
/// HWiNFO REST                  1 s with external devices        5 s  → no response 15 s / frozen 12 s
///                              (3 s / frozen 6 s), else 2 s (6 s / 6 s)
/// NVMe temperature (Windows)   10 s → 30 s                      30 s → 90 s
/// USB presence (if detecting)  10 s → 36 s                      10–20 s → 60 s
/// </code>
/// A value is judged by the longer of the period it was read under and the current one: after a switch to the foreground the
/// background bound applies until the immediate read replaces the value (milliseconds when the reader answers).
/// </para>
/// </summary>
public sealed class Stage2Collector : IDisposable
{
    private readonly Stage2Options _options;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Thread> _threads = [];
    private readonly HwInfoRestSource? _hwinfo;
    private volatile Timed<HardwareReading>? _hardware;
    private volatile Timed<GpuMemorySnapshot>? _gpuMemory;
    private volatile bool _nvmlEverLive;
    private volatile Timed<Stage2Devices>? _devices;
    private volatile Timed<NvmeTemperatureReading>? _nvmeTemp;
    private long _identityAt; // when the identity status was last set by the process loop (0 = never)
    private long _identityIntervalTicks; // the process loop period it was set under
    private string? _cpuName;
    private long _nextDeviceScan;
    private volatile SourceStatus _nvml = new("NVML (GPU)", SourceState.Connecting);
    private volatile SourceStatus _system = new("Windows CPU·RAM", SourceState.Connecting);
    private volatile SourceStatus _wddm = new("WDDM 프로세스 GPU 메모리", SourceState.Connecting);
    private volatile SourceStatus _disk = new("디스크 읽기(PDH)", SourceState.Connecting);
    private volatile SourceStatus _identity = new("프로세스 식별", SourceState.Connecting);
    private volatile SourceStatus _storage = new(StorageTemperature.SourceName, SourceState.Connecting);
    private volatile bool _background;
    private volatile bool _detectExternal;
    private readonly object _mode = new();
    private readonly AutoResetEvent _wakeHardware = new(false);
    private readonly AutoResetEvent _wakeProcess = new(false);
    private readonly AutoResetEvent _wakeStorage = new(false);
    private long _storageSkipped;

    /// <summary>How often the USB Plug and Play list is scanned while external devices are detected.</summary>
    internal static readonly TimeSpan DeviceScanPeriod = TimeSpan.FromSeconds(10);
    private long _hwReads;
    private long _hwSkipped;
    private double _hwLastMs;
    private long _procReads;
    private long _procSkipped;
    private double _procLastMs;
    private long _hwErrors;
    private long _procErrors;

    public Stage2Collector(Stage2Options? options = null, TimeProvider? time = null)
    {
        _options = options ?? new Stage2Options();
        _time = time ?? TimeProvider.System;
        _detectExternal = _options.DetectExternalDevices;
        if (!_options.NativeNvmeTemperature)
        {
            _storage = new SourceStatus(StorageTemperature.SourceName, SourceState.Off, "사용 안 함");
        }
        else if (!OperatingSystem.IsWindows())
        {
            _storage = new SourceStatus(StorageTemperature.SourceName, SourceState.Unavailable, "Windows 전용");
        }
        Resolver = IdentityResolverFactory.TryCreateNative();
        if (Resolver is null)
        {
            _identity = new SourceStatus("프로세스 식별", SourceState.Unavailable, "Windows 전용");
        }

        if (_options.HwInfoUrl is { } url)
        {
            try
            {
                _hwinfo = new HwInfoRestSource(url, HwInfoIntervalFor(_options, false, _detectExternal), time: _time);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or System.Text.Json.JsonException)
            {
                HwInfoSetupError = ex.Message;
            }
        }
    }

    public ProcessIdentityResolver? Resolver { get; }

    public string? HwInfoSetupError { get; }

    private int _started;
    private readonly object _lifecycle = new();

    /// <summary>
    /// Starts the readers once (a second call does nothing; after <see cref="Dispose"/> nothing starts). Start and Dispose
    /// exclude each other (IRON-08 re-audit: a Start racing Dispose registered threads Dispose then joined unstarted, or started
    /// them after Dispose had released the token they read): either all readers start before Dispose looks at them, or none.
    /// </summary>
    public void Start()
    {
        lock (_lifecycle)
        {
            if (_disposed != 0 || _started != 0)
            {
                return;
            }

            _started = 1;
            var token = _stop.Token; // taken once, while the source is certainly alive
            _hwinfo?.Start();
            StartLoop("IRON hardware", ThreadPriority.Normal, HardwareLoop, token);
            StartLoop("IRON processes", ThreadPriority.BelowNormal, ProcessLoop, token);
            if (_options.NativeNvmeTemperature && OperatingSystem.IsWindows())
            {
                StartLoop("IRON storage", ThreadPriority.BelowNormal, StorageLoop, token);
            }
        }
    }

    /// <summary>Whether the collector runs at its background periods (<see cref="SetBackground"/>).</summary>
    public bool IsBackground => _background;

    /// <summary>Whether the USB Plug and Play list is scanned for external devices now (<see cref="SetDetectExternalDevices"/>).</summary>
    public bool DetectExternalDevices => _detectExternal;

    /// <summary>
    /// Background (window hidden or minimized, only the tray visible) or foreground. Thread-safe; may be called before
    /// <see cref="Start"/> and as often as wanted (a call that changes nothing does nothing).
    /// <list type="bullet">
    /// <item>Background: the hardware loop runs at <see cref="Stage2Options.BackgroundHardwareInterval"/> (2 s; the tray shows GPU
    /// temperature and status), the process loop (WDDM memory and identity) at <see cref="Stage2Options.BackgroundProcessInterval"/>
    /// (10 s) with the engine counters paused (engine load is N/A, not 0), HWiNFO at <see cref="Stage2Options.BackgroundHwInfoInterval"/>
    /// (5 s), the NVMe temperature at <see cref="Stage2Options.BackgroundNvmeTemperatureInterval"/> (30 s).</item>
    /// <item>Foreground: every loop reads at once (not after a background period) and then runs at its foreground period.</item>
    /// </list>
    /// Freshness follows the period: a value is hidden once it is older than three periods (at least 3 s) of the longer of the
    /// period it was read under and the current one — so nothing is called stale because of the slower background period, and
    /// right after the switch to foreground the old background values stay until the immediate read replaces them.
    /// </summary>
    public void SetBackground(bool background)
    {
        lock (_mode)
        {
            if (_background == background)
            {
                return;
            }

            _background = background;
            _hwinfo?.SetInterval(HwInfoIntervalFor(_options, background, _detectExternal)); // polls at once when it gets shorter
            if (!background)
            {
                WakeAll();
            }
        }
    }

    /// <summary>
    /// Switches the USB Plug and Play scan for the FLUX PRO and WireView on or off while running (thread-safe). Off: no scan runs
    /// and <see cref="Stage2Frame.Devices"/> is null at once (not known, never "absent"); HWiNFO polls at
    /// <see cref="Stage2Options.HwInfoIntervalWithoutExternalDevices"/>. On: the next process pass scans at once.
    /// </summary>
    public void SetDetectExternalDevices(bool detect)
    {
        lock (_mode)
        {
            if (_detectExternal == detect)
            {
                return;
            }

            _detectExternal = detect;
            _devices = null;
            _hwinfo?.SetInterval(HwInfoIntervalFor(_options, _background, detect));
            if (detect)
            {
                Interlocked.Exchange(ref _nextDeviceScan, 0);
                SignalSafe(_wakeProcess);
            }
        }
    }

    /// <summary>The periods the loops run at now.</summary>
    public Stage2Intervals Intervals => new(HardwareInterval, ProcessInterval, HwInfoIntervalFor(_options, _background, _detectExternal), StorageInterval,
        _options.GpuEngineDetails && !_background, _background, _detectExternal);

    private TimeSpan HardwareInterval => _background ? Max(_options.HardwareInterval, _options.BackgroundHardwareInterval) : _options.HardwareInterval;

    private TimeSpan ProcessInterval => _background ? Max(_options.ProcessInterval, _options.BackgroundProcessInterval) : _options.ProcessInterval;

    private TimeSpan StorageInterval => _background ? Max(_options.NvmeTemperatureInterval, _options.BackgroundNvmeTemperatureInterval) : _options.NvmeTemperatureInterval;

    /// <summary>HWiNFO poll period: 1 s with external devices, at least 2 s without, at least 5 s in the background.</summary>
    internal static TimeSpan HwInfoIntervalFor(Stage2Options o, bool background, bool detectExternal)
    {
        var foreground = detectExternal ? o.HwInfoInterval : Max(o.HwInfoInterval, o.HwInfoIntervalWithoutExternalDevices);
        return background ? Max(foreground, o.BackgroundHwInfoInterval) : foreground;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private void WakeAll()
    {
        SignalSafe(_wakeHardware);
        SignalSafe(_wakeProcess);
        SignalSafe(_wakeStorage);
    }

    private static void SignalSafe(EventWaitHandle e)
    {
        try
        {
            e.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void StartLoop(string name, ThreadPriority priority, Action<CancellationToken> body, CancellationToken token)
    {
        var t = new Thread(() => body(token)) { IsBackground = true, Name = name, Priority = priority };
        t.Start();
        _threads.Add(t); // only started threads are ever joined
    }

    /// <summary>State of every source; a source whose last reading is too old is reported as stale.</summary>
    public IReadOnlyList<SourceStatus> Sources => Snapshot().Sources;

    private SourceStatus HwInfoOff => new("HWiNFO REST", SourceState.Off, HwInfoSetupError ?? "사용 안 함");

    public Stage2Stats Stats => new(Interlocked.Read(ref _hwReads), Interlocked.Read(ref _hwSkipped), _hwLastMs, Interlocked.Read(ref _procReads),
        Interlocked.Read(ref _procSkipped), _procLastMs, _hwinfo?.Stats, Resolver?.Stats, Interlocked.Read(ref _hwErrors), Interlocked.Read(ref _procErrors));

    /// <summary>HWiNFO's measurement clock as accepted so far (probe diagnostics); null when HWiNFO is off.</summary>
    public HwInfoClockInfo? HwInfoClock => _hwinfo?.Clock;

    /// <summary>How HWiNFO's last accepted response mapped to Tctl, package power and NVMe (null without HWiNFO).</summary>
    public IReadOnlyList<HwInfoSensorMapping>? HwInfoMapping => _hwinfo?.Mapping;

    /// <summary>The HWiNFO drive groups of the last response and whether each is a confirmed NVMe drive (probe diagnostics).</summary>
    public IReadOnlyList<HwInfoDrive>? HwInfoDrives => _hwinfo?.Drives;

    /// <summary>The Windows disk list the drive mapping used, without serial numbers (probe diagnostics).</summary>
    public IReadOnlyList<object>? DiskList => _hwinfo?.DiskList is { } l
        ? l.Disks.Select(d => (object)new { d.Number, d.Model, d.FriendlyName, d.BusType, Bus = d.BusType is int b ? IronPoc.IronModel.BusName(b) : null, d.Letters }).ToList()
        : null;

    /// <summary>Why the Windows disk list could not be read (null when it was read or not needed yet).</summary>
    public string? DiskListError => _hwinfo?.DiskList?.Error;

    /// <summary>Age, last result, reads and invalidations of the disk list cache.</summary>
    public HwInfo.DiskCacheStatus? DiskCache => _hwinfo?.DiskCache;

    private sealed record ProcessListCache(GpuMemorySnapshot Snapshot, long Resolved, long Evicted, List<Stage2Process> Processes);
    private volatile ProcessListCache? _processListCache;

    /// <summary>Windows device change or resume from sleep (the window's message hook): the disk list is read again.</summary>
    public void InvalidateDiskList(string reason)
    {
        _hwinfo?.InvalidateDiskList(reason);
        if (OperatingSystem.IsWindows())
        {
            DiskInventoryReader.InvalidateNvmeCache();
        }
    }

    /// <summary>The newest values of every source as one frame (cheap; called by the UI timer).</summary>
    public Stage2Frame Latest(DateTimeOffset now)
    {
        // HWiNFO values and state come from one snapshot read once: the frame never pairs values with another moment's state
        var (hw, hwStatus) = _hwinfo?.Read() ?? (null, HwInfoOff);
        var f = Snapshot(hwStatus);
        IReadOnlyList<Stage2Process>? processes = null;
        if (f.GpuMemory is { } gm)
        {
            var resolved = Resolver?.Stats.Resolved ?? 0;
            var evicted = Resolver?.Cache.Evicted ?? 0;
            var cached = _processListCache;
            if (cached is not null && ReferenceEquals(cached.Snapshot, gm) && cached.Resolved == resolved && cached.Evicted == evicted)
            {
                processes = cached.Processes;
            }
            else
            {
                var built = Composer.Processes(gm, pid => Resolver is not null && Resolver.TryGetByPid(pid, out var info) ? info : null);
                _processListCache = new ProcessListCache(gm, resolved, evicted, built);
                processes = built;
            }
        }
        else
        {
            processes = [];
        }

        return Composer.Compose(now, f.Hardware?.Snapshot, f.Hardware?.GpuAvailable ?? false, f.GpuMemory, hw, f.Hardware?.DiskReadBytesPerSec,
            pid => Resolver is not null && Resolver.TryGetByPid(pid, out var info) ? info : null, f.Sources, f.ProcessesUnavailable, FreshDevices(), _cpuName,
            f.NvmeTemperature, f.Hardware is not null && !f.HardwareStale, processes);
    }

    /// <summary>The USB presence only while detection is on and its last scan is current (S5); otherwise null (not known).</summary>
    private Stage2Devices? FreshDevices()
    {
        var d = _devices;
        return _detectExternal && d is not null && _time.GetElapsedTime(d.At) <= Freshness.MaxAge(DeviceScanPeriod + Max(ProcessInterval, d.Interval)) ? d.Value : null;
    }

    private FreshValues Snapshot(SourceStatus? hwStatus = null)
    {
        var process = ProcessInterval;
        // identity (S6): set by the process loop; aged with that loop's period like the WDDM reading
        var at = Interlocked.Read(ref _identityAt);
        var identity = Freshness.Aged(_time, _identity, at == 0 ? null : at, Freshness.MaxAge(process, TimeSpan.FromTicks(Interlocked.Read(ref _identityIntervalTicks))));
        var f = Fresh(_time, _hardware, HardwareInterval, _gpuMemory, process,
            [_nvml, _system, _wddm, _disk, identity, hwStatus ?? _hwinfo?.Read().Status ?? HwInfoOff]);
        var (nvme, storage) = FreshNvme(_time, _nvmeTemp, StorageInterval, _storage);
        return f with { Sources = [.. f.Sources, storage], NvmeTemperature = nvme };
    }

    /// <summary>The NVMe temperature reading while it is young enough (three periods); the source turns stale otherwise.</summary>
    internal static (NvmeTemperatureReading? Reading, SourceStatus Status) FreshNvme(TimeProvider time, Timed<NvmeTemperatureReading>? reading, TimeSpan interval,
        SourceStatus status)
    {
        if (reading is null)
        {
            return (null, status);
        }

        var age = time.GetElapsedTime(reading.At);
        return age <= Freshness.MaxAge(interval, reading.Interval) ? (reading.Value, status) : (null, StaleIfLive(status, age));
    }

    /// <param name="Hardware">Null until the first pass; an empty reading when the last one is too old.</param>
    /// <param name="GpuMemory">Null until the first read, after a failed read and when the last one is too old.</param>
    /// <param name="ProcessesUnavailable">Why there is no process list to show (shown instead of "no process uses the GPU").</param>
    /// <param name="HardwareStale">The hardware reading is too old (<paramref name="Hardware"/> is then an empty reading).</param>
    /// <param name="NvmeTemperature">Windows' NVMe temperatures while current (null when off, not read yet or too old).</param>
    internal sealed record FreshValues(HardwareReading? Hardware, GpuMemorySnapshot? GpuMemory, IReadOnlyList<SourceStatus> Sources, string? ProcessesUnavailable,
        bool HardwareStale = false, NvmeTemperatureReading? NvmeTemperature = null);

    /// <summary>
    /// Keeps only readings young enough to be current (pure; tested with a hand-set clock). Sources order: NVML, Windows
    /// CPU·RAM, WDDM, disk, identity, HWiNFO (the collector appends the NVMe temperature source after them). The age limit is
    /// three periods (at least 3 s) of the longer of the given (current) interval and the one the reading was taken under.
    /// </summary>
    internal static FreshValues Fresh(TimeProvider time, Timed<HardwareReading>? hardware, TimeSpan hardwareInterval, Timed<GpuMemorySnapshot>? gpuMemory,
        TimeSpan processInterval, SourceStatus[] sources)
    {
        HardwareReading? hw = null;
        var hardwareStale = false;
        if (hardware is not null)
        {
            var age = time.GetElapsedTime(hardware.At);
            if (age <= Freshness.MaxAge(hardwareInterval, hardware.Interval))
            {
                hw = hardware.Value;
            }
            else
            {
                hw = HardwareReading.Empty(time.GetUtcNow());
                hardwareStale = true;
                sources[0] = StaleIfLive(sources[0], age); // NVML
                sources[1] = StaleIfLive(sources[1], age); // Windows CPU·RAM
                sources[3] = StaleIfLive(sources[3], age); // disk (read in the same loop)
            }
        }

        GpuMemorySnapshot? gm = null;
        string? unavailable = null;
        if (gpuMemory is not null)
        {
            var age = time.GetElapsedTime(gpuMemory.At);
            if (age <= Freshness.MaxAge(processInterval, gpuMemory.Interval))
            {
                gm = gpuMemory.Value;
                if (gm.Processes.Count == 0 && gm.DedicatedProcessCountersRead == false)
                {
                    // an empty list because the per-process counters failed is not "no process uses the GPU"
                    unavailable = "WDDM 프로세스 메모리 카운터를 읽지 못해 목록이 비어 있습니다" + (sources[2].Detail is { Length: > 0 } d ? ": " + d : ".");
                }
            }
            else
            {
                sources[2] = StaleIfLive(sources[2], age);
                unavailable = $"WDDM 카운터 값이 {Math.Floor(age.TotalSeconds):0}초째 들어오지 않아 프로세스 목록을 표시하지 않습니다.";
            }
        }
        else
        {
            unavailable = sources[2].State switch
            {
                SourceState.Connecting => "WDDM 카운터를 여는 중...",
                SourceState.Live => null,
                _ => "WDDM 카운터를 읽지 못했습니다" + (sources[2].Detail is { Length: > 0 } d ? ": " + d : "."),
            };
        }

        return new FreshValues(hw, gm, sources, unavailable, hardwareStale);
    }

    /// <summary>
    /// WDDM state of one read (IRON-04): the provider reports failed counters as issues and flags, not as exceptions. Any
    /// series not read makes the source "partial" (those values are null, shown as "—"); only a read with every series is live.
    /// </summary>
    internal static SourceStatus WddmStatus(GpuMemorySnapshot read, bool enginesWanted)
    {
        var missing = new List<string>();
        if (read.DedicatedProcessCountersRead == false)
        {
            missing.Add("프로세스 전용 메모리");
        }

        if (enginesWanted && !read.EnginesRead)
        {
            missing.Add("엔진 부하");
        }

        var problems = read.Issues.Where(i => i.Status is not SensorStatus.Ok).Select(i => i.Message).Distinct().Take(2).ToList();
        if (missing.Count == 0 && problems.Count == 0)
        {
            return new SourceStatus("WDDM 프로세스 GPU 메모리", SourceState.Live);
        }

        var detail = (missing.Count > 0 ? "읽지 못한 값: " + string.Join(", ", missing) + (problems.Count > 0 ? " — " : "") : "") + string.Join("; ", problems);
        return new SourceStatus("WDDM 프로세스 GPU 메모리", SourceState.Partial, detail.Length > 240 ? detail[..240] + "…" : detail);
    }

    private static SourceStatus StaleIfLive(SourceStatus s, TimeSpan age) => s.State is SourceState.Live or SourceState.Connecting or SourceState.Partial or SourceState.Synthetic ? Freshness.Stale(s, age) : s;

    /// <summary>NVML state of one pass: live while it reports GPUs; a lost GPU is "offline", never "live" with old values.</summary>
    internal static SourceStatus NvmlStatus(HardwareSnapshot snap, bool available, string? unavailableReason, bool everLive)
    {
        if (snap.Gpus.Count > 0)
        {
            return new SourceStatus("NVML (GPU)", SourceState.Live);
        }

        var issue = snap.Issues.FirstOrDefault(i => i.Scope == "gpu")?.Message;
        return everLive
            ? new SourceStatus("NVML (GPU)", SourceState.Offline, issue ?? "GPU가 응답하지 않습니다.")
            : new SourceStatus("NVML (GPU)", SourceState.Unavailable, available ? issue ?? "NVIDIA GPU가 없습니다." : unavailableReason ?? issue);
    }

    /// <summary>
    /// Waits on the period; returns false when stopping. Missed periods are skipped (counted), never caught up. A signal on
    /// <paramref name="wake"/> (back to the foreground) ends the wait at once; the next period then counts from now.
    /// </summary>
    private static bool WaitNext(Stopwatch clock, ref TimeSpan due, TimeSpan period, ref long skipped, CancellationToken ct, WaitHandle[]? waitHandles = null)
    {
        due += period;
        var now = clock.Elapsed;
        if (now - due >= period)
        {
            var missed = (long)((now - due) / period);
            Interlocked.Add(ref skipped, missed);
            due += period * missed;
        }

        if (due <= now)
        {
            return true;
        }

        if (waitHandles is null)
        {
            return !ct.WaitHandle.WaitOne(due - now);
        }

        var which = WaitHandle.WaitAny(waitHandles, due - now);
        if (which == 0)
        {
            return false;
        }

        if (which == 1)
        {
            due = clock.Elapsed; // woken: read now
        }

        return true;
    }

    private void HardwareLoop(CancellationToken ct)
    {
        HardwareMonitor? monitor = null;
        DiskReadCounter? disk = null;
        try
        {
            monitor = HardwareMonitor.Create(new SamplingSettings { IntervalMs = (int)_options.HardwareInterval.TotalMilliseconds }, useMock: false, _time,
                essentialGpuMetricsOnly: true);
            _cpuName = Composer.ShortCpuName(monitor.Info.CpuName ?? CpuNameFromRegistry());
            _nvml = new SourceStatus("NVML (GPU)", monitor.Gpu.IsAvailable ? SourceState.Live : SourceState.Unavailable, monitor.Gpu.UnavailableReason);
            if (OperatingSystem.IsWindows())
            {
                disk = DiskReadCounter.TryOpen(out var diskError);
                _disk = new SourceStatus("디스크 읽기(PDH)", disk is null ? SourceState.Unavailable : SourceState.Live, diskError);
            }
            else
            {
                _disk = new SourceStatus("디스크 읽기(PDH)", SourceState.Unavailable, "Windows 전용");
            }

            var clock = Stopwatch.StartNew();
            var due = TimeSpan.Zero - HardwareInterval;
            WaitHandle[] waitHandles = [ct.WaitHandle, _wakeHardware];
            while (WaitNext(clock, ref due, HardwareInterval, ref _hwSkipped, ct, waitHandles) && !ct.IsCancellationRequested)
            {
                var t0 = clock.Elapsed;
                var interval = HardwareInterval;
                try
                {
                    var snap = monitor.Sample();
                    var available = monitor.Gpu.IsAvailable;
                    double? diskRead = null;
                    if (OperatingSystem.IsWindows())
                    {
                        diskRead = disk?.Read();
                    }

                    if (ct.IsCancellationRequested)
                    {
                        break; // a read that finished after shutdown began is not published (IRON-08)
                    }

                    _hardware = new Timed<HardwareReading>(new HardwareReading(snap, diskRead, available && snap.Gpus.Count > 0), _time.GetTimestamp(), interval);
                    _nvml = NvmlStatus(snap, available, monitor.Gpu.UnavailableReason, _nvmlEverLive);
                    _nvmlEverLive |= snap.Gpus.Count > 0;
                    _system = new SourceStatus("Windows CPU·RAM", snap.System.CpuUtilizationPercent is null && snap.System.MemoryTotalBytes is null ? SourceState.Unavailable : SourceState.Live,
                        snap.Issues.FirstOrDefault(i => i.Scope == "system")?.Message);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // one failed pass: no values at once (not the previous ones), and the loop goes on
                    _hardware = new Timed<HardwareReading>(HardwareReading.Empty(_time.GetUtcNow()), _time.GetTimestamp(), interval);
                    _nvml = new SourceStatus("NVML (GPU)", SourceState.Offline, "읽기 오류: " + ex.Message);
                    _system = new SourceStatus("Windows CPU·RAM", SourceState.Offline, "읽기 오류: " + ex.Message);
                    Interlocked.Increment(ref _hwErrors);
                }

                _hwLastMs = (clock.Elapsed - t0).TotalMilliseconds;
                Interlocked.Increment(ref _hwReads);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // the loop itself could not run: nothing it read before stays on screen
            _hardware = new Timed<HardwareReading>(HardwareReading.Empty(_time.GetUtcNow()), _time.GetTimestamp());
            _nvml = new SourceStatus("NVML (GPU)", SourceState.Unavailable, "읽기 루프 오류: " + ex.Message);
            _system = new SourceStatus("Windows CPU·RAM", SourceState.Unavailable, "읽기 루프 오류: " + ex.Message);
            _disk = new SourceStatus("디스크 읽기(PDH)", SourceState.Unavailable, "읽기 루프 오류: " + ex.Message);
        }
        finally
        {
            if (OperatingSystem.IsWindows())
            {
                disk?.Dispose();
            }

            monitor?.Dispose();
        }
    }

    private void ProcessLoop(CancellationToken ct)
    {
        IGpuMemoryProvider? provider = null;
        try
        {
            provider = OperatingSystem.IsWindows()
                ? new WindowsGpuMemoryProvider(_time, processMemoryOnly: true)
                : new UnavailableGpuMemoryProvider("Windows 전용", _time);
            _wddm = new SourceStatus("WDDM 프로세스 GPU 메모리", provider.UnavailableReason is null ? SourceState.Live : SourceState.Unavailable, provider.UnavailableReason);
            IReadOnlyList<Iron.ProcessIdentity.ProcessEntry>? takenSnapshot = null;
            Func<IReadOnlyDictionary<int, (int ParentId, string Name, long CreateTimeFileTime)>>? processSnapshot = Resolver is null ? null : () =>
            {
                var snap = Resolver.TakeSnapshot();
                takenSnapshot = snap;
                var map = new Dictionary<int, (int ParentId, string Name, long CreateTimeFileTime)>(snap.Count);
                for (var i = 0; i < snap.Count; i++)
                {
                    var e = snap[i];
                    map.TryAdd(e.Pid, (e.ParentPid, e.ImageName, e.CreateTimeTicks));
                }

                return map;
            };
            // engine counters only (C2): never the provider's process details (process scans, model files, listener lookups)
            var withEngines = new GpuMemoryReadRequest(new HashSet<int>()) { IncludeEngines = _options.GpuEngineDetails, ProcessSnapshot = processSnapshot };
            var withoutEngines = new GpuMemoryReadRequest(new HashSet<int>()) { ProcessSnapshot = processSnapshot };
            var clock = Stopwatch.StartNew();
            var due = TimeSpan.Zero - ProcessInterval;
            WaitHandle[] waitHandles = [ct.WaitHandle, _wakeProcess];
            while (WaitNext(clock, ref due, ProcessInterval, ref _procSkipped, ct, waitHandles) && !ct.IsCancellationRequested)
            {
                var t0 = clock.Elapsed;
                var interval = ProcessInterval;
                // in the background the engine counters are paused (the provider calls PauseEngines when they are not asked for):
                // engine load is then N/A, and the first foreground read only takes a new baseline (values from the next read on)
                var request = _background ? withoutEngines : withEngines;
                if (OperatingSystem.IsWindows() && _detectExternal && _time.GetTimestamp() >= Interlocked.Read(ref _nextDeviceScan))
                {
                    // which USB devices Windows lists (FLUX PRO, WireView): every 10 s while detection is on, read only, nothing opened
                    Interlocked.Exchange(ref _nextDeviceScan, _time.GetTimestamp() + (long)(DeviceScanPeriod.TotalSeconds * _time.TimestampFrequency));
                    var ids = UsbPresence.PresentUsbIds();
                    var found = new Timed<Stage2Devices>(new Stage2Devices(UsbPresence.Has(ids, UsbPresence.FluxPro), UsbPresence.Has(ids, UsbPresence.WireViewVcp)),
                        _time.GetTimestamp(), interval);
                    lock (_mode)
                    {
                        if (_detectExternal)
                        {
                            _devices = found; // not published when detection was switched off during the scan
                        }
                    }
                }

                takenSnapshot = null;
                if (provider.UnavailableReason is null)
                {
                    try
                    {
                        var read = provider.Read(request);
                        if (ct.IsCancellationRequested)
                        {
                            break; // not published after shutdown began (IRON-08)
                        }

                        _gpuMemory = new Timed<GpuMemorySnapshot>(read, _time.GetTimestamp(), interval);
                        _wddm = WddmStatus(read, request.ReadsEngines);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        // a failed read: the list empties at once (it does not keep the previous processes) and the loop goes on
                        _gpuMemory = null;
                        _wddm = new SourceStatus("WDDM 프로세스 GPU 메모리", SourceState.Offline, "읽기 오류: " + ex.Message);
                        Interlocked.Increment(ref _procErrors);
                    }
                }

                if (Resolver is not null && !ct.IsCancellationRequested)
                {
                    // identities for every process (reuses the NtQuerySystemInformation snapshot taken above); resolved on the resolver's own workers
                    Resolver.Observe(takenSnapshot ?? Resolver.TakeSnapshot());
                    _identity = new SourceStatus("프로세스 식별", SourceState.Live, $"{Resolver.Stats.ProcessCache}개 식별");
                    Interlocked.Exchange(ref _identityIntervalTicks, interval.Ticks);
                    Interlocked.Exchange(ref _identityAt, _time.GetTimestamp());
                }

                _procLastMs = (clock.Elapsed - t0).TotalMilliseconds;
                Interlocked.Increment(ref _procReads);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _gpuMemory = null;
            _wddm = new SourceStatus("WDDM 프로세스 GPU 메모리", SourceState.Unavailable, "읽기 루프 오류: " + ex.Message);
        }
        finally
        {
            provider?.Dispose();
        }
    }

    /// <summary>
    /// NVMe temperatures from Windows' storage driver (Windows only): one bounded read per period (<see cref="BoundedRead{T}"/>:
    /// at most <see cref="Stage2Options.NvmeTemperatureTimeout"/>, never a second read while one hangs).
    /// </summary>
    private void StorageLoop(CancellationToken ct)
    {
        using var reader = new BoundedRead<NvmeTemperatureReading>(ReadNvme, _options.NvmeTemperatureTimeout);
        try
        {
            var clock = Stopwatch.StartNew();
            var due = TimeSpan.Zero - StorageInterval;
            WaitHandle[] waitHandles = [ct.WaitHandle, _wakeStorage];
            while (WaitNext(clock, ref due, StorageInterval, ref _storageSkipped, ct, waitHandles) && !ct.IsCancellationRequested)
            {
                var interval = StorageInterval;
                var (value, error) = reader.Read(ct);
                if (ct.IsCancellationRequested)
                {
                    break; // not published after shutdown began (IRON-08)
                }

                var reading = value ?? new NvmeTemperatureReading([], error ?? "값 없음");
                _nvmeTemp = new Timed<NvmeTemperatureReading>(reading, _time.GetTimestamp(), interval);
                _storage = StorageTemperature.Status(reading);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _nvmeTemp = null;
            _storage = new SourceStatus(StorageTemperature.SourceName, SourceState.Unavailable, "읽기 루프 오류: " + ex.Message);
        }
    }

    private static NvmeTemperatureReading ReadNvme() =>
        OperatingSystem.IsWindows() ? DiskInventoryReader.ReadNvmeTemperatures() : new NvmeTemperatureReading([], "Windows 전용");

    /// <summary>Windows' processor name (HKLM, readable by a standard user); null elsewhere.</summary>
    private static string? CpuNameFromRegistry()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private int _disposed;

    public void Dispose()
    {
        Thread[] threads;
        lock (_lifecycle)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1; // from here Start does nothing
            threads = [.. _threads];
        }

        _stop.Cancel();
        var stuck = JoinAll(threads, ShutdownTimeout);
        _hwinfo?.Dispose();
        // a reader thread that did not end in time may still be inside a driver call: what it uses is not released under it
        // (the OS frees it at exit); the report says which (IRON-08)
        if (!stuck.Contains("IRON processes"))
        {
            Resolver?.Dispose();
        }

        if (stuck.Count == 0)
        {
            _stop.Dispose();
            _wakeHardware.Dispose();
            _wakeProcess.Dispose();
            _wakeStorage.Dispose();
        }

        ShutdownReport = stuck.Count == 0
            ? "정상 종료"
            : $"제한 시간({ShutdownTimeout.TotalSeconds:0}초) 안에 끝나지 않은 수집 스레드: {string.Join(", ", stuck)} — 해당 스레드의 자원은 해제하지 않고 종료합니다.";
    }

    /// <summary>How long Dispose waits for each reader thread.</summary>
    public static TimeSpan ShutdownTimeout { get; } = TimeSpan.FromSeconds(3);

    /// <summary>What Dispose found (null before it ran): "정상 종료", or the threads that did not end in time.</summary>
    public string? ShutdownReport { get; private set; }

    /// <summary>Joins each thread with the timeout and returns the names of those still running.</summary>
    internal static List<string> JoinAll(IEnumerable<Thread> threads, TimeSpan timeout) =>
        [.. threads.Where(t => !t.Join(timeout)).Select(t => t.Name ?? "thread")];
}
