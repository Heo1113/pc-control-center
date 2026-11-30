using CommunityToolkit.Mvvm.ComponentModel;

namespace Iron.App.Presentation;

/// <summary>One slim graphite GPU card: model, temperature · power · clock, GPU load and VRAM (NVML only).</summary>
public sealed partial class GpuCardViewModel(int index) : ObservableObject
{
    public string IndexText { get; } = (index + 1).ToString("00", System.Globalization.CultureInfo.InvariantCulture);

    [ObservableProperty] public partial string Name { get; private set; } = "";
    [ObservableProperty] public partial string TemperatureText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial double? TemperatureC { get; private set; }

    /// <summary>At or above the GPU temperature UI threshold: only this card's temperature and load bar turn red.</summary>
    [ObservableProperty] public partial bool IsHot { get; private set; }

    [ObservableProperty] public partial string PowerText { get; private set; } = "N/A";
    [ObservableProperty] public partial bool PowerMissing { get; private set; }
    [ObservableProperty] public partial string ClockText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string LoadText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial double? LoadRatio { get; private set; }
    [ObservableProperty] public partial string VramText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string VramTotalText { get; private set; } = "/ " + Fmt.Unknown;
    [ObservableProperty] public partial double? VramRatio { get; private set; }
    [ObservableProperty] public partial string VramShortText { get; private set; } = Fmt.Missing;

    public void Apply(GpuReading gpu, bool hot, bool measuring)
    {
        Name = gpu.Name;
        TemperatureC = gpu.TemperatureC;
        TemperatureText = Fmt.Celsius(gpu.TemperatureC);
        IsHot = hot;
        PowerMissing = measuring && gpu.PowerW is null;
        PowerText = measuring ? Fmt.Watts(gpu.PowerW) : Fmt.Missing;
        ClockText = Fmt.Mhz(gpu.ClockMhz);
        LoadText = Fmt.Int(gpu.UtilizationPercent);
        LoadRatio = gpu.UtilizationPercent / 100.0;
        VramText = Fmt.One(gpu.VramUsedGb);
        VramTotalText = gpu.VramTotalGb is double total ? $"/ {Fmt.Int(total)} GB" : "/ " + Fmt.Unknown;
        VramRatio = gpu.VramUsedGb is double used && gpu.VramTotalGb is double t && t > 0 ? used / t : null;
        VramShortText = gpu.VramUsedGb is double v ? Fmt.One(v) + " GB" : Fmt.Missing;
    }
}

/// <summary>One stone module of the system row (CPU, system RAM, NVMe SSD, GPU board power).</summary>
public sealed partial class SystemTileViewModel(string label) : ObservableObject
{
    /// <summary>The module's caption ("CPU (9800X3D)"); Stage 2 sets the CPU model Windows reports.</summary>
    [ObservableProperty] public partial string Label { get; set; } = label;

    [ObservableProperty] public partial string Value { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string Sub { get; private set; } = "";
    [ObservableProperty] public partial double? Ratio { get; private set; }

    /// <summary>The value is not a number but a state ("일부 미확인"): drawn in the error ink, no meter.</summary>
    [ObservableProperty] public partial bool IsWarning { get; private set; }

    /// <summary>Null when there is nothing to explain (no empty tooltip box).</summary>
    [ObservableProperty] public partial string? ToolTip { get; private set; }

    public void Set(string value, string sub, double? ratio, bool warning = false, string? toolTip = null)
    {
        Value = value;
        Sub = sub;
        Ratio = ratio is double r ? Math.Clamp(r, 0, 1) : null;
        IsWarning = warning;
        ToolTip = string.IsNullOrEmpty(toolTip) ? null : toolTip;
    }
}

/// <summary>One 12 V pin of the WireView connector (P1..P6).</summary>
public sealed partial class PinViewModel(int index) : ObservableObject
{
    public string Label { get; } = $"P{index + 1}";

    [ObservableProperty] public partial double? CurrentA { get; private set; }
    [ObservableProperty] public partial string Text { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string ShortText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial PinLevel Level { get; private set; } = PinLevel.Inactive;

    public void Set(double? currentA, PinLevel level)
    {
        CurrentA = level == PinLevel.Inactive ? null : currentA;
        Text = Fmt.Two(CurrentA);
        ShortText = Fmt.One(CurrentA);
        Level = level;
    }
}

/// <summary>
/// The last 60 seconds of a value, by time (IRON-07): samples are kept with their time and the chart gets 60 one-second
/// slots, so "최근 60초" is 60 s whatever the screen refresh interval is (500 ms: the newer of two samples per second;
/// 5 s: each value held until the next one). A slot more than <see cref="Hold"/> after the last sample is empty (a gap, not
/// an invented line); a sample whose value is null stays null.
/// </summary>
public sealed class History(int seconds = 60)
{
    /// <summary>How long a value is carried over empty slots (longer than the slowest refresh, 5 s).</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(10);

    private readonly Queue<(DateTimeOffset At, double? Value)> _samples = new();

    /// <summary>Slots (seconds) of the snapshot.</summary>
    public int Capacity { get; } = seconds;

    public void Add(DateTimeOffset at, double? value)
    {
        _samples.Enqueue((at, value));
        var oldest = at - TimeSpan.FromSeconds(Capacity) - Hold;
        while (_samples.Count > 0 && _samples.Peek().At < oldest)
        {
            _samples.Dequeue();
        }

        while (_samples.Count > 20 * Capacity) // a safety cap (20 samples a second)
        {
            _samples.Dequeue();
        }
    }

    /// <summary>One value per second for the <see cref="Capacity"/> seconds ending at <paramref name="now"/> (oldest first).</summary>
    public double?[] Snapshot(DateTimeOffset now)
    {
        var slots = new double?[Capacity];
        var filled = new bool[Capacity];
        var lastAt = new DateTimeOffset[Capacity];
        foreach (var (at, value) in _samples)
        {
            var back = (now - at).Ticks;
            if (back < 0)
            {
                continue;
            }

            var slot = Capacity - 1 - (int)(back / TimeSpan.TicksPerSecond);
            if (slot >= 0)
            {
                slots[slot] = value; // samples come in time order: the newest in a second wins
                filled[slot] = true;
                lastAt[slot] = at;
            }
        }

        // carry a value over empty seconds while its sample is recent enough (slow refresh), never across a long gap
        (DateTimeOffset At, double? Value)? held = _samples.Where(s => s.At <= now - TimeSpan.FromSeconds(Capacity)).Select(s => ((DateTimeOffset, double?)?)s).LastOrDefault();
        for (var i = 0; i < Capacity; i++)
        {
            if (filled[i])
            {
                held = (lastAt[i], slots[i]);
                continue;
            }

            var slotEnd = now - TimeSpan.FromSeconds(Capacity - 1 - i);
            if (held is { } h && slotEnd - h.At <= Hold)
            {
                slots[i] = h.Value;
            }
        }

        return slots;
    }

    public void Clear() => _samples.Clear();
}
