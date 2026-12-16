using System.Text.RegularExpressions;
using Iron.ProcessIdentity;
using LocalAiPerf.Core.Hardware;
using PcControlCenter.GpuMemory;
using Iron.Stage2.HwInfo;

namespace Iron.Stage2;

/// <summary>
/// Builds one <see cref="Stage2Frame"/> from the newest reading of each source. Pure (no I/O): tested on Linux with
/// hand-made readings. Rules kept from Stage 1 and RC3: no value is invented (missing = null = N/A), NVML and the WDDM
/// counters are never mixed, HWiNFO only fills what NVML/Windows cannot read, a process's command line is only ever the
/// redacted one from the identity module.
/// </summary>
public static partial class Composer
{
    private const double Gb = 1024.0 * 1024 * 1024;
    private static readonly string[] GpuPrefixes = ["NVIDIA GeForce ", "NVIDIA ", "AMD Radeon ", "AMD ", "Intel(R) "];

    [GeneratedRegex(@"\((R|TM)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CpuTrademarkRegex();

    [GeneratedRegex(@"Ryzen(?: Threadripper)?(?: PRO)? \d+ (\w+)|Ryzen(?: Threadripper)? (\w+)|Core (Ultra \d+ \w+|i\d-\w+)|Xeon\S* (\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex CpuModelRegex();

    [GeneratedRegex(@"\s+\d+-Core Processor$|\s+Processor$|\s+CPU @.*$", RegexOptions.CultureInvariant)]
    private static partial Regex CpuSuffixRegex();

    public static Stage2Frame Compose(DateTimeOffset now, HardwareSnapshot? hardware, bool gpuReaderAvailable, GpuMemorySnapshot? gpuMemory,
        HwInfoValues? hwinfo, double? diskReadBytesPerSec, Func<int, ProcessIdentityInfo?> identityOf, IReadOnlyList<SourceStatus> sources,
        string? processesUnavailable = null, Stage2Devices? devices = null, string? cpuName = null, NvmeTemperatureReading? storageTemperature = null,
        bool? hardwareFresh = null, IReadOnlyList<Stage2Process>? precomputedProcesses = null)
    {
        var (ssdC, ssdSource, ssdDetail) = SsdTemperature(storageTemperature, hwinfo);
        var phase = hardware is null ? Stage2Phase.Initializing : gpuReaderAvailable && hardware.Gpus.Count > 0 ? Stage2Phase.Ready : Stage2Phase.NoDevice;
        List<Stage2Gpu> gpus;
        if (hardware is null || hardware.Gpus.Count == 0)
        {
            gpus = [];
        }
        else
        {
            gpus = new List<Stage2Gpu>(hardware.Gpus.Count);
            for (var i = 0; i < hardware.Gpus.Count; i++)
            {
                var g = hardware.Gpus[i];
                gpus.Add(new Stage2Gpu(
                    g.Index,
                    ShortGpuName(g.Name) ?? $"GPU {g.Index}",
                    g.TemperatureC,
                    g.PowerW,
                    g.UtilizationPercent,
                    g.MemoryUsedBytes is long used ? Math.Round(used / Gb, 2) : null,
                    g.MemoryTotalBytes is long total ? Math.Round(total / Gb, 1) : null,
                    g.GraphicsClockMhz,
                    g.PowerLimitW));
            }

            if (gpus.Count > 1)
            {
                gpus.Sort(static (a, b) => a.Index.CompareTo(b.Index));
            }
        }

        var system = hardware?.System;
        return new Stage2Frame
        {
            Timestamp = now,
            Phase = phase,
            Gpus = gpus,
            Cpu = new Stage2Cpu(system?.CpuUtilizationPercent, hwinfo?.CpuTctlC, null, null, cpuName, hwinfo?.CpuPackagePowerW),
            Devices = devices,
            RamUsedGb = system?.MemoryUsedBytes is long ru ? Math.Round(ru / Gb, 1) : null,
            RamTotalGb = system?.MemoryTotalBytes is long rt ? Math.Round(rt / Gb, 0) : null,
            SsdTemperatureC = ssdC,
            SsdTemperatureSource = ssdSource,
            SsdTemperatureDetail = ssdDetail,
            NvmeDisks = storageTemperature?.Disks ?? [],
            SsdReadMBps = diskReadBytesPerSec is double b ? Math.Round(b / (1024 * 1024), 1) : null,
            WireView = hwinfo is { WireView.Connected: true } h ? h.WireView with { Sequence = h.Sequence } : Stage2WireView.None,
            Processes = precomputedProcesses ?? (gpuMemory is null ? [] : Processes(gpuMemory, identityOf)),
            ProcessesUnavailable = gpuMemory is null || gpuMemory.Processes.Count == 0 ? processesUnavailable : null,
            Sources = sources,
            // per-source indicators (P1): the GPU cards depend on NVML, CPU/RAM on the hardware loop, the process list on WDDM only
            HardwareFresh = hardwareFresh ?? hardware is not null,
            GpuSensorAvailable = phase == Stage2Phase.Ready,
            ProcessCountersFresh = gpuMemory is not null,
        };
    }

    /// <summary>
    /// The NVMe temperature shown: Windows' storage driver when at least one NVMe disk gave a plausible value (the highest of
    /// them; disks without a value are named in the detail), otherwise HWiNFO's highest confirmed NVMe drive, otherwise N/A with
    /// both reasons. The two sources are never mixed in one value.
    /// </summary>
    internal static (double? C, Stage2TemperatureSource Source, string? Detail) SsdTemperature(NvmeTemperatureReading? native, HwInfoValues? hwinfo)
    {
        if (native?.MaxC is double c)
        {
            var n = native.Disks.Count;
            var missing = native.Disks.Where(d => d.TemperatureC is null).Select(d => $"디스크 {d.DiskNumber?.ToString() ?? "?"}: {d.Reason}").ToList();
            var detail = $"Windows 저장장치 드라이버 · NVMe {native.ValidCount}/{n}개 중 최고" + (missing.Count > 0 ? " · 값 없음 — " + string.Join("; ", missing) : "")
                         + (native.Note is { Length: > 0 } note ? " · " + note : "");
            return (c, Stage2TemperatureSource.WindowsStorageDriver, detail);
        }

        var why = NativeReason(native);
        if (hwinfo?.NvmeMaxTempC is double h)
        {
            return (h, Stage2TemperatureSource.HwInfo, "HWiNFO S.M.A.R.T. (확인된 NVMe 드라이브 중 최고)" + (why is null ? "" : " · Windows 질의: " + why));
        }

        return (null, Stage2TemperatureSource.None, (why is null ? "" : "Windows 질의: " + why + " · ") + (hwinfo is null ? "HWiNFO 값 없음" : "HWiNFO: NVMe 온도 매핑 없음"));
    }

    private static string? NativeReason(NvmeTemperatureReading? native) => native switch
    {
        null => "사용 안 함 또는 값 없음",
        { Error: { Length: > 0 } e } => e,
        { Disks.Count: 0 } => "NVMe 디스크 없음" + (native.Note is { Length: > 0 } note ? " · " + note : ""),
        _ => "온도를 준 NVMe 디스크 없음 — " + string.Join("; ", native.Disks.Select(d => $"디스크 {d.DiskNumber?.ToString() ?? "?"}: {d.Reason}")),
    };

    /// <summary>
    /// The model of a Windows processor name for the CPU tile ("AMD Ryzen 7 9800X3D 8-Core Processor" → "9800X3D",
    /// "Intel(R) Core(TM) i9-14900K" → "i9-14900K", "Intel(R) Core(TM) Ultra 9 285K" → "Ultra 9 285K"); the trimmed name otherwise.
    /// </summary>
    public static string? ShortCpuName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var n = CpuTrademarkRegex().Replace(name, "").Trim();
        var m = CpuModelRegex().Match(n);
        if (m.Success)
        {
            for (var i = 1; i < m.Groups.Count; i++)
            {
                if (m.Groups[i].Success)
                {
                    return m.Groups[i].Value;
                }
            }
        }

        n = CpuSuffixRegex().Replace(n, "").Trim();
        return n.Length > 24 ? n[..24] : n;
    }

    /// <summary>"NVIDIA GeForce RTX 5080" → "RTX 5080" (the card label of Stage 1).</summary>
    public static string? ShortGpuName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var n = name.Trim();
        foreach (var prefix in GpuPrefixes)
        {
            if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return n[prefix.Length..];
            }
        }

        return n;
    }

    /// <summary>
    /// One row per process (Stage 1's list is keyed by PID): the adapter where it holds the most dedicated memory. Values are
    /// that adapter's WDDM counters only (never summed with NVML). Command line: the identity module's redacted text only.
    /// </summary>
    internal static List<Stage2Process> Processes(GpuMemorySnapshot s, Func<int, ProcessIdentityInfo?> identityOf)
    {
        var adapters = new Dictionary<long, GpuAdapterInfo>(s.Adapters.Count);
        for (var i = 0; i < s.Adapters.Count; i++)
        {
            var a = s.Adapters[i];
            if (a.Info is not null)
            {
                adapters[a.Luid] = a.Info;
            }
        }

        // Most processes use a single GPU: track primary entry inline and only allocate an overflow list for multi-GPU PIDs.
        var primary = new Dictionary<int, GpuProcessMemory>(s.Processes.Count);
        Dictionary<int, List<GpuProcessMemory>>? extras = null;
        var pidOrder = new List<int>(s.Processes.Count);
        for (var i = 0; i < s.Processes.Count; i++)
        {
            var item = s.Processes[i];
            if (!GpuMemoryRules.IsListed(item))
            {
                continue;
            }

            if (!primary.TryGetValue(item.ProcessId, out var existing))
            {
                primary[item.ProcessId] = item;
                pidOrder.Add(item.ProcessId);
                continue;
            }

            extras ??= new Dictionary<int, List<GpuProcessMemory>>();
            if (!extras.TryGetValue(item.ProcessId, out var list))
            {
                extras[item.ProcessId] = list = [existing];
            }

            list.Add(item);
        }

        var rows = new List<Stage2Process>(pidOrder.Count);
        for (var i = 0; i < pidOrder.Count; i++)
        {
            var pid = pidOrder[i];
            GpuProcessMemory p;
            List<AdapterShare> others;
            if (extras is not null && extras.TryGetValue(pid, out var group))
            {
                // Pick primary by highest DedicatedBytes, then highest SharedBytes (preserve first on ties).
                p = group[0];
                for (var j = 1; j < group.Count; j++)
                {
                    var candidate = group[j];
                    var cmp = (candidate.DedicatedBytes ?? 0).CompareTo(p.DedicatedBytes ?? 0);
                    if (cmp > 0 || (cmp == 0 && (candidate.SharedBytes ?? 0) > (p.SharedBytes ?? 0)))
                    {
                        p = candidate;
                    }
                }

                var otherRaw = new List<GpuProcessMemory>(group.Count - 1);
                for (var j = 0; j < group.Count; j++)
                {
                    var x = group[j];
                    if (!ReferenceEquals(x, p) && ((x.DedicatedBytes ?? 0) > 0 || (x.SharedBytes ?? 0) > 0))
                    {
                        otherRaw.Add(x);
                    }
                }

                if (otherRaw.Count > 1)
                {
                    otherRaw.Sort(static (a, b) => (b.DedicatedBytes ?? 0).CompareTo(a.DedicatedBytes ?? 0));
                }

                others = new List<AdapterShare>(otherRaw.Count);
                for (var j = 0; j < otherRaw.Count; j++)
                {
                    var x = otherRaw[j];
                    others.Add(Share(x, adapters.GetValueOrDefault(x.Luid), s.EnginesRead));
                }
            }
            else
            {
                p = primary[pid];
                others = [];
            }

            adapters.TryGetValue(p.Luid, out var info);
            var name = s.ProcessTable.TryGetValue(p.ProcessId, out var entry) ? entry.Name : "PID " + p.ProcessId;
            var image = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.StartsWith("PID ", StringComparison.Ordinal) ? name : name + ".exe";
            var (util, engine) = TopEngine(p.Engines, s.EnginesRead);
            var start = entry?.StartTime?.UtcTicks ?? 0;
            // the resolver's identity of this PID only if it is the same process instance as this WDDM row (a PID reused
            // between the two snapshots must not get the earlier process's name, role or command line)
            var identity = identityOf(p.ProcessId) is { } found && SameInstance(found, start, image) ? found : null;
            rows.Add(new Stage2Process(
                p.ProcessId,
                identity?.ImageName ?? image,
                ShortGpuName(info?.Name) ?? GpuLuid.Format(p.Luid),
                ToGb(p.DedicatedBytes),
                ToGb(p.SharedBytes),
                util,
                engine,
                identity?.RedactedCommandLine ?? "",
                info?.IsSoftware ?? false,
                identity,
                others,
                p.Luid,
                start));
        }

        return rows;
    }

    /// <summary>A counter value that was not read stays null (shown as "—"), never 0 (IRON-04).</summary>
    private static double? ToGb(long? bytes) => bytes is long b ? Math.Round(b / Gb, 2) : null;

    /// <summary>
    /// Whether the resolver's identity is the process of this WDDM row: same creation time when both are known (the resolver
    /// keeps the kernel FILETIME, the WDDM table a UTC DateTimeOffset); when WDDM could not read the creation time (protected
    /// or other users' processes), the executable names must agree.
    /// </summary>
    public static bool SameInstance(ProcessIdentityInfo info, long startUtcTicks, string imageName)
    {
        if (startUtcTicks > 0 && info.Key.CreateTimeTicks > 0)
        {
            var fileTime = new DateTime(startUtcTicks, DateTimeKind.Utc).ToFileTimeUtc();
            return Math.Abs(fileTime - info.Key.CreateTimeTicks) <= TimeSpan.TicksPerMillisecond;
        }

        return string.Equals(info.ImageName, imageName, StringComparison.OrdinalIgnoreCase);
    }

    private static AdapterShare Share(GpuProcessMemory x, GpuAdapterInfo? info, bool enginesRead)
    {
        var (util, engine) = TopEngine(x.Engines, enginesRead);
        return new AdapterShare(ShortGpuName(info?.Name) ?? GpuLuid.Format(x.Luid), ToGb(x.DedicatedBytes), ToGb(x.SharedBytes), x.Luid, util, engine,
            info?.IsSoftware ?? false);
    }

    /// <summary>Engine load: null when the engine counters were not read for this reading; 0 when read and the process was idle.</summary>
    private static (double? Util, string Engine) TopEngine(EngineUsage? e, bool enginesRead)
    {
        if (!enginesRead)
        {
            return (null, "");
        }

        if (e is null)
        {
            return (0, "");
        }

        var bestName = "3D";
        var bestVal = e.ThreeD;
        if (e.Compute > bestVal) { bestVal = e.Compute; bestName = "Compute"; }
        if (e.Copy > bestVal) { bestVal = e.Copy; bestName = "Copy"; }
        if (e.Video > bestVal) { bestVal = e.Video; bestName = "Video"; }
        if (e.Other > bestVal) { bestVal = e.Other; bestName = "기타"; }
        return (Math.Round(bestVal, 1), bestVal > 0 ? bestName : "");
    }
}
