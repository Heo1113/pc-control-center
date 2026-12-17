using LocalAiPerf.Core.Hardware;

namespace PcControlCenter.GpuMemory;

/// <summary>
/// Reads GPU memory per adapter and per process. Implementations are created and called on the monitor's own thread only,
/// must not throw for API failures (they report issues and leave values null) and never open NVML.
/// </summary>
public interface IGpuMemoryProvider : IDisposable
{
    /// <summary>Short source name for the status line.</summary>
    string Name { get; }

    bool IsMock { get; }

    /// <summary>Null when the provider can read; otherwise why every value is N/A (shown to the user).</summary>
    string? UnavailableReason { get; }

    /// <summary>One reading. <see cref="GpuMemorySnapshot.ExpectedInterval"/> is filled in by the monitor.</summary>
    GpuMemorySnapshot Read(GpuMemoryReadRequest request);
}

/// <summary>
/// What a reading should include besides the memory counters. <see cref="WatchedPorts"/>: local TCP ports whose listening
/// process should be identified (for example the port of the Strata server the local AI module is connected to); other
/// listeners are not looked up. <see cref="IncludeDetails"/>: engine activity and the libraries / model files of the larger
/// GPU processes, read only while the GPU memory page is visible (they cost more than the memory counters).
/// </summary>
public sealed record GpuMemoryReadRequest(IReadOnlySet<int> WatchedPorts, bool IncludeDetails = false)
{
    public static GpuMemoryReadRequest None { get; } = new(new HashSet<int>());

    /// <summary>
    /// Engine activity only (the "GPU Engine" utilization counters per process and adapter), without what
    /// <see cref="IncludeDetails"/> adds besides it: no process scans (no process opened for reading, no module or model file
    /// lookups) and no TCP listener lookups for local AI servers. <see cref="IncludeDetails"/> still reads engines too.
    /// </summary>
    public bool IncludeEngines { get; init; }

    /// <summary>Whether this request reads the engine counters (<see cref="IncludeDetails"/> or <see cref="IncludeEngines"/>).</summary>
    public bool ReadsEngines => IncludeDetails || IncludeEngines;

    /// <summary>
    /// Optional callback returning a process snapshot (PID → parent PID, executable name, kernel FILETIME creation ticks)
    /// taken right after counter collection so callers that already query NtQuerySystemInformation avoid a duplicate
    /// Toolhelp snapshot and per-process OpenProcess/GetProcessTimes syscalls.
    /// </summary>
    public Func<IReadOnlyDictionary<int, (int ParentId, string Name, long CreateTimeFileTime)>>? ProcessSnapshot { get; init; }
}

/// <summary>Where per-process GPU memory is not available (not Windows, or switched off in the settings).</summary>
public sealed class UnavailableGpuMemoryProvider(string reason, TimeProvider? time = null) : IGpuMemoryProvider
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Name => "없음";
    public bool IsMock => false;
    public string? UnavailableReason { get; } = reason;

    public GpuMemorySnapshot Read(GpuMemoryReadRequest request) => new()
    {
        Timestamp = _time.GetUtcNow(),
        Source = Name,
        Issues = [new SensorIssue("GPU 메모리", "provider", SensorStatus.Unavailable, UnavailableReason!)],
    };

    public void Dispose()
    {
    }
}
