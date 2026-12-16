using System.Globalization;
using Iron.Stage2;

namespace Iron.App.Presentation;

/// <summary>NVML only. No addition of process allocations and no rounding before subtraction or division.</summary>
internal readonly record struct MemoryScale
{
    public MemoryScale(double? used, double? total)
    {
        Total = total is > 0 && double.IsFinite(total.Value) ? total : null;
        Used = used is >= 0 && double.IsFinite(used.Value) && !(used > Total) ? used : null;
    }

    public double? Used { get; }
    public double? Total { get; }
    public double? Free => Total - Used;
    public double? Ratio => Used / Total;

    /// <summary>Major divisions are positioned by their displayed values, not by an assumed integer capacity.</summary>
    public (double Position, string Label) Tick(int quarter)
    {
        if (Total is not double total)
        {
            return (0, "");
        }

        var value = quarter == 4 ? total : Math.Round(total * quarter / 4, total < 4 ? 2 : 0, MidpointRounding.AwayFromZero);
        return (value / total, value.ToString("0.##", CultureInfo.InvariantCulture) + (quarter == 4 ? " GB" : ""));
    }

    public static double Fraction(double ratio, int segment, int count) => Math.Clamp(ratio * count - segment, 0, 1);
}

/// <summary>One adapter from the shell's existing frame. The popup and main view use the same projection.</summary>
internal readonly record struct InstrumentReading(
    int Index, string Name, MemoryScale Memory, string Load, string Temperature, string Power,
    bool Hot, string NoGauge, bool Mapped, bool Current, string Selection, string Dedicated,
    double? AllocationRatio, bool Filtered, bool CanNavigate)
{
    public string Pair => $"{Number(Memory.Used)} / {Number(Memory.Total)} GB";
    public string Free => Memory.Free is > 0 and < .05 ? "<0.1" : Number(Memory.Free);
    public string FreeLabel => Memory.Free.HasValue ? Free + " GB" : Free;

    private static string Number(double? value) => value.HasValue ? Fmt.One(value) : Fmt.Unknown;

    private static string Read(bool current, double? value) => current ? Fmt.IntOr(value, true) : Fmt.Unknown;
    private static bool Available(SourceState state) =>
        state is SourceState.Live or SourceState.Partial or SourceState.Synthetic;

    public static InstrumentReading For(ShellViewModel vm, GpuCardViewModel gpu)
    {
        var frame = vm.Latest;
        var now = frame?.Phase == SensorPhase.Ready && !gpu.IsPlaceholder && !gpu.IsStale && Available(vm.NvmlState);
        var memory = new MemoryScale(now ? gpu.VramUsedGb : null, now ? gpu.VramTotalGb : null);
        var mapped = !gpu.IsPlaceholder && vm.Processes.CanMap(gpu.Name);
        var active = Available(vm.WddmState) && frame is not null
            && (frame.ProcessCountersFresh ?? (frame.Processes.Count > 0 || frame.Phase == SensorPhase.Ready))
            && frame.ProcessesUnavailableReason is null;
        var pid = active ? vm.Processes.Selected?.Reading.Pid : null;
        var allocation = mapped && pid.HasValue ? vm.Processes.SelectedOn(gpu.Name) : null;
        var dedicated = allocation?.DedicatedGb is >= 0 and double d && double.IsFinite(d) ? d : (double?)null;
        var amount = !active ? (Available(vm.WddmState) ? "갱신 대기" : ShellViewModel.SignalName(vm.WddmState))
            : !mapped ? "매핑 미확인" : allocation is null ? Fmt.Missing
            : dedicated is null ? Fmt.Unknown : Fmt.Gb(dedicated);
        var missing = !Available(vm.NvmlState) ? ShellViewModel.SignalName(vm.NvmlState)
            : frame is null || frame.Phase == SensorPhase.Initializing ? "수집 대기"
            : gpu.IsStale || !now ? "응답 없음" : "VRAM N/A";
        return new(gpu.Index, gpu.Name, memory, Read(now, gpu.LoadRatio * 100), Read(now, gpu.TemperatureC),
            Read(now, gpu.PowerW), now && gpu.IsHot, missing, mapped, active,
            pid is int id ? $"PID {id}" : "선택 없음", amount,
            dedicated <= memory.Total ? dedicated / memory.Total : null, vm.Processes.Filter == gpu.Name,
            now && vm.CanOpenAdapter(gpu.Name));
    }
}

/// <summary>Space is based on the client area in DIP. Only the process tab and very short multi-GPU layouts fold the slab.</summary>
internal readonly record struct InstrumentLayout(
    int Columns, double Gap, double SlabHeight, double HostHeight, bool Inline, bool Folded, bool Single, bool Short)
{
    public static InstrumentLayout Fit(double width, double height, int count, bool processes)
    {
        var columns = count <= 1 ? 1 : width >= 1520 ? Math.Min(count, 4) : 2;
        var rows = (count + columns - 1) / columns;
        var small = height < 630;
        var folded = processes || (rows > 1 && height < 620);
        var single = count == 1 && width >= 865;
        var inline = !folded && rows > 1 && (height < 735 || width < 910);
        var gap = rows > 1 || small ? 5 : Math.Clamp(Math.Round(width * .0085), 7, 16);
        var host = small ? 36 : Math.Clamp(Math.Round(height * .057), 42, 72);
        // Bound the full two-GPU scale by available height, including in wide, floating windows.
        var normal = Math.Min((height + 32) * .174 + width * .060, height * .27 - 30);
        var slab = folded ? (width < 960 ? 54 : 61)
            : inline ? 98
            : rows > 1 ? 162
            : single ? Math.Clamp(Math.Round((height + 32) * .184), 118, 185)
            : small ? 145
            : Math.Clamp(Math.Round(normal), 174, 283);
        return new(columns, gap, slab, host, inline, folded, single, small);
    }
}

/// <summary>Monitor-local popup bounds in physical pixels. The work area can have a negative origin.</summary>
internal readonly record struct InstrumentPopup(int Left, int Top, int Width, int Height)
{
    public static InstrumentPopup Inset(int left, int top, int width, int height, int margin)
    {
        var pad = Math.Clamp(margin, 0, Math.Max(0, (Math.Min(width, height) - 1) / 2));
        return new(left + pad, top + pad, Math.Max(1, width - 2 * pad), Math.Max(1, height - 2 * pad));
    }

    public InstrumentPopup Anchor(int width, int height, bool left, bool top)
    {
        var w = Math.Clamp(width, 1, Width);
        var h = Math.Clamp(height, 1, Height);
        return new(left ? Left : Left + Width - w, top ? Top : Top + Height - h, w, h);
    }
}
