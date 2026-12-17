using System.Globalization;
using System.Runtime.InteropServices;

namespace PcControlCenter.GpuMemory;

/// <summary>One instance of a counter array: the instance name as Windows spells it and its value in bytes.</summary>
public readonly record struct CounterItem(string Instance, long Value);

/// <summary>One instance of the engine utilization counter (percent, a rate over the last two collections).</summary>
public readonly record struct EngineCounterItem(string Instance, double Value);

/// <summary>
/// Turns the counter arrays of one sample into per-process and per-adapter rows. Platform-neutral, so the parsing and the
/// null rules are tested on Linux with instance names in the format Windows uses.
/// </summary>
/// <remarks>
/// Instance names: <c>pid_1234_luid_0x00000000_0x0000C8D1_phys_0</c> (GPU Process Memory) and
/// <c>luid_0x00000000_0x0000C8D1_phys_0</c> (GPU Adapter Memory). A linked adapter can have several physical parts
/// (<c>phys_0</c>, <c>phys_1</c>); their values are added for the same process and LUID. A counter that was not available
/// gives null for everyone; a process missing from one array but present in another gets null for that value, not zero.
/// </remarks>
public static class CounterInstances
{
    public static bool TryParseProcess(string instance, out int processId, out long luid)
    {
        processId = 0;
        luid = 0;
        var span = instance.AsSpan();
        if (!ConsumeLiteral(ref span, "pid_")
            || !TryConsumeDigits(ref span, 1, 10, out var pidSpan)
            || !uint.TryParse(pidSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid > int.MaxValue
            || !ConsumeLiteral(ref span, "_luid_0x")
            || !TryConsumeLuid(ref span, out luid)
            || !ConsumeLiteral(ref span, "_phys_")
            || !TryConsumeDigits(ref span, 1, 3, out _)
            || !span.IsEmpty)
        {
            return false;
        }

        processId = (int)pid;
        return true;
    }

    public static bool TryParseAdapter(string instance, out long luid)
    {
        luid = 0;
        var span = instance.AsSpan();
        return ConsumeLiteral(ref span, "luid_0x")
            && TryConsumeLuid(ref span, out luid)
            && ConsumeLiteral(ref span, "_phys_")
            && TryConsumeDigits(ref span, 1, 3, out _)
            && span.IsEmpty;
    }

    /// <summary>
    /// Merges the arrays of one sample. Null arguments are counters that could not be added (their values stay null).
    /// <paramref name="unrecognized"/> counts instance names that matched neither format (reported, never guessed).
    /// </summary>
    public static (IReadOnlyList<GpuProcessMemory> Processes, IReadOnlyDictionary<long, (long? Dedicated, long? Shared)> Adapters) Merge(
        IReadOnlyList<CounterItem>? processDedicated,
        IReadOnlyList<CounterItem>? processShared,
        IReadOnlyList<CounterItem>? processCommitted,
        IReadOnlyList<CounterItem>? adapterDedicated,
        IReadOnlyList<CounterItem>? adapterShared,
        out int unrecognized)
    {
        unrecognized = 0;
        var dedicated = SumByProcess(processDedicated, ref unrecognized);
        var shared = SumByProcess(processShared, ref unrecognized);
        var committed = SumByProcess(processCommitted, ref unrecognized);
        var initialCapacity = Math.Max(dedicated?.Count ?? 0, Math.Max(shared?.Count ?? 0, committed?.Count ?? 0));
        var keys = new HashSet<(int Pid, long Luid)>(initialCapacity);
        if (dedicated is not null) keys.UnionWith(dedicated.Keys);
        if (shared is not null) keys.UnionWith(shared.Keys);
        if (committed is not null) keys.UnionWith(committed.Keys);

        var ordered = new List<(int Pid, long Luid)>(keys.Count);
        foreach (var k in keys) ordered.Add(k);
        ordered.Sort(static (a, b) =>
        {
            var cmp = a.Luid.CompareTo(b.Luid);
            return cmp != 0 ? cmp : a.Pid.CompareTo(b.Pid);
        });

        var processes = new List<GpuProcessMemory>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var k = ordered[i];
            processes.Add(new GpuProcessMemory
            {
                ProcessId = k.Pid,
                Luid = k.Luid,
                DedicatedBytes = Lookup(dedicated, k),
                SharedBytes = Lookup(shared, k),
                CommittedBytes = Lookup(committed, k),
            });
        }

        var adapterDedicatedMap = SumByAdapter(adapterDedicated, ref unrecognized);
        var adapterSharedMap = SumByAdapter(adapterShared, ref unrecognized);
        var adapterKeys = new HashSet<long>();
        if (adapterDedicatedMap is not null) adapterKeys.UnionWith(adapterDedicatedMap.Keys);
        if (adapterSharedMap is not null) adapterKeys.UnionWith(adapterSharedMap.Keys);

        var adapters = new Dictionary<long, (long? Dedicated, long? Shared)>(adapterKeys.Count);
        foreach (var luid in adapterKeys)
        {
            adapters[luid] = (Lookup(adapterDedicatedMap, luid), Lookup(adapterSharedMap, luid));
        }

        return (processes, adapters);
    }

    /// <summary>
    /// Parses <c>pid_1234_luid_0x0_0xC8D1_phys_0_eng_3_engtype_Compute_0</c> (a <c>GPU Engine</c> instance).
    /// </summary>
    public static bool TryParseEngine(string instance, out int processId, out long luid, out int physical, out int engine, out EngineGroup group)
    {
        processId = 0;
        luid = 0;
        physical = 0;
        engine = 0;
        group = EngineGroup.Other;
        var span = instance.AsSpan();
        if (!ConsumeLiteral(ref span, "pid_")
            || !TryConsumeDigits(ref span, 1, 10, out var pidSpan)
            || !uint.TryParse(pidSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid > int.MaxValue
            || !ConsumeLiteral(ref span, "_luid_0x")
            || !TryConsumeLuid(ref span, out luid)
            || !ConsumeLiteral(ref span, "_phys_")
            || !TryConsumeDigits(ref span, 1, 3, out var physSpan)
            || !int.TryParse(physSpan, NumberStyles.None, CultureInfo.InvariantCulture, out physical)
            || !ConsumeLiteral(ref span, "_eng_")
            || !TryConsumeDigits(ref span, 1, 4, out var engSpan)
            || !int.TryParse(engSpan, NumberStyles.None, CultureInfo.InvariantCulture, out engine)
            || !ConsumeLiteral(ref span, "_engtype_")
            || span.Contains('\n'))
        {
            return false;
        }

        processId = (int)pid;
        group = GroupOf(span);
        return true;
    }

    /// <summary>Engine type names (3D, Copy, VideoDecode, Compute_0, Cuda, ...) grouped like Task Manager's graphs.</summary>
    public static EngineGroup GroupOf(string engineType) => GroupOf(engineType.AsSpan());

    private static EngineGroup GroupOf(ReadOnlySpan<char> engineType)
    {
        var t = engineType.Trim();
        return t.StartsWith("3d", StringComparison.OrdinalIgnoreCase) || t.StartsWith("graphics", StringComparison.OrdinalIgnoreCase) ? EngineGroup.ThreeD
            : t.StartsWith("compute", StringComparison.OrdinalIgnoreCase) || t.StartsWith("cuda", StringComparison.OrdinalIgnoreCase) ? EngineGroup.Compute
            : t.StartsWith("copy", StringComparison.OrdinalIgnoreCase) ? EngineGroup.Copy
            : t.StartsWith("video", StringComparison.OrdinalIgnoreCase) ? EngineGroup.Video
            : EngineGroup.Other;
    }

    private struct EngineAccum
    {
        public double ThreeD;
        public double Compute;
        public double Copy;
        public double Video;
        public double Other;

        public void MaxIn(EngineGroup group, double value)
        {
            switch (group)
            {
                case EngineGroup.ThreeD: if (value > ThreeD) ThreeD = value; break;
                case EngineGroup.Compute: if (value > Compute) Compute = value; break;
                case EngineGroup.Copy: if (value > Copy) Copy = value; break;
                case EngineGroup.Video: if (value > Video) Video = value; break;
                default: if (value > Other) Other = value; break;
            }
        }

        public readonly EngineUsage ToUsage()
        {
            static double Cap(double v) => Math.Min(100, Math.Round(v, 1));
            return new EngineUsage(Cap(ThreeD), Cap(Compute), Cap(Copy), Cap(Video), Cap(Other));
        }
    }

    /// <summary>
    /// Engine activity per process and adapter, as Task Manager counts it. A process's group is its busiest engine of that
    /// group (so <see cref="EngineUsage.Busiest"/> is the process's busiest engine, Task Manager's GPU column); an adapter's
    /// group is its busiest engine of that group with every process on that engine added (capped at 100).
    /// </summary>
    public static (IReadOnlyDictionary<(int Pid, long Luid), EngineUsage> Processes, IReadOnlyDictionary<long, EngineUsage> Adapters) MergeEngines(
        IReadOnlyList<EngineCounterItem> items, out int unrecognized)
    {
        unrecognized = 0;
        var perProcess = new Dictionary<(int, long), EngineAccum>();
        var perEngine = new Dictionary<(long Luid, int Phys, int Engine, EngineGroup Group), double>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!TryParseEngine(item.Instance, out var pid, out var luid, out var phys, out var engine, out var group))
            {
                unrecognized++;
                continue;
            }

            var value = double.IsFinite(item.Value) ? Math.Max(0, item.Value) : 0;
            ref var procGroups = ref CollectionsMarshal.GetValueRefOrAddDefault(perProcess, (pid, luid), out _);
            procGroups.MaxIn(group, value);
            ref var engTotal = ref CollectionsMarshal.GetValueRefOrAddDefault(perEngine, (luid, phys, engine, group), out _);
            engTotal += value;
        }

        var processes = new Dictionary<(int Pid, long Luid), EngineUsage>(perProcess.Count);
        foreach (var (key, accum) in perProcess)
        {
            processes[key] = accum.ToUsage();
        }

        var adapterAccum = new Dictionary<long, EngineAccum>();
        foreach (var (key, value) in perEngine)
        {
            ref var groups = ref CollectionsMarshal.GetValueRefOrAddDefault(adapterAccum, key.Luid, out _);
            groups.MaxIn(key.Group, value);
        }

        var adapters = new Dictionary<long, EngineUsage>(adapterAccum.Count);
        foreach (var (luid, accum) in adapterAccum)
        {
            adapters[luid] = accum.ToUsage();
        }

        return (processes, adapters);
    }

    private static Dictionary<(int Pid, long Luid), long>? SumByProcess(IReadOnlyList<CounterItem>? items, ref int unrecognized)
    {
        if (items is null)
        {
            return null;
        }

        var map = new Dictionary<(int, long), long>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!TryParseProcess(item.Instance, out var pid, out var luid))
            {
                unrecognized++;
                continue;
            }

            ref var total = ref CollectionsMarshal.GetValueRefOrAddDefault(map, (pid, luid), out _);
            total += Math.Max(0, item.Value);
        }

        return map;
    }

    private static Dictionary<long, long>? SumByAdapter(IReadOnlyList<CounterItem>? items, ref int unrecognized)
    {
        if (items is null)
        {
            return null;
        }

        var map = new Dictionary<long, long>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!TryParseAdapter(item.Instance, out var luid))
            {
                unrecognized++;
                continue;
            }

            ref var total = ref CollectionsMarshal.GetValueRefOrAddDefault(map, luid, out _);
            total += Math.Max(0, item.Value);
        }

        return map;
    }

    private static long? Lookup<TKey>(Dictionary<TKey, long>? map, TKey key) where TKey : notnull
        => map is not null && map.TryGetValue(key, out var value) ? value : null;

    private static bool ConsumeLiteral(ref ReadOnlySpan<char> span, ReadOnlySpan<char> literal)
    {
        if (!span.StartsWith(literal, StringComparison.Ordinal))
        {
            return false;
        }

        span = span[literal.Length..];
        return true;
    }

    private static bool TryConsumeDigits(ref ReadOnlySpan<char> span, int min, int max, out ReadOnlySpan<char> digits)
    {
        var i = 0;
        var limit = Math.Min(span.Length, max);
        while (i < limit && char.IsAsciiDigit(span[i]))
        {
            i++;
        }

        if (i < min || (i < span.Length && char.IsAsciiDigit(span[i])))
        {
            digits = default;
            return false;
        }

        digits = span[..i];
        span = span[i..];
        return true;
    }

    private static bool TryConsumeHex(ref ReadOnlySpan<char> span, int min, int max, out ReadOnlySpan<char> hex)
    {
        var i = 0;
        var limit = Math.Min(span.Length, max);
        while (i < limit && char.IsAsciiHexDigit(span[i]))
        {
            i++;
        }

        if (i < min || (i < span.Length && char.IsAsciiHexDigit(span[i])))
        {
            hex = default;
            return false;
        }

        hex = span[..i];
        span = span[i..];
        return true;
    }

    private static bool TryConsumeLuid(ref ReadOnlySpan<char> span, out long luid)
    {
        luid = 0;
        return TryConsumeHex(ref span, 1, 8, out var high)
            && ConsumeLiteral(ref span, "_0x")
            && TryConsumeHex(ref span, 1, 8, out var low)
            && TryLuid(high, low, out luid);
    }

    private static bool TryLuid(ReadOnlySpan<char> high, ReadOnlySpan<char> low, out long luid)
    {
        luid = 0;
        if (!uint.TryParse(high, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var h)
            || !uint.TryParse(low, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var l))
        {
            return false;
        }

        luid = GpuLuid.From(h, l);
        return true;
    }
}
