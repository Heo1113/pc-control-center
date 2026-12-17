using CommunityToolkit.Mvvm.ComponentModel;

namespace Iron.App.Presentation;

/// <summary>The bar color of a GPU block (red replaces it while the GPU is hot, except for VRAM).</summary>
public enum BlockTone
{
    Orange,
    Amber,
    Olive,
}

/// <summary>One block of a GPU card (UI_SPEC §2.3): label, KPI and unit, a segment bar and a caption row.</summary>
public sealed partial class GpuBlockViewModel(string label, BlockTone tone) : ObservableObject
{
    public string Label { get; } = label;
    public BlockTone Tone { get; } = tone;

    [ObservableProperty] public partial string ValueText { get; private set; } = Fmt.Missing;

    /// <summary>The unit after the KPI ("%", "/ 16 GB"); empty while the value is not a number.</summary>
    [ObservableProperty] public partial string UnitText { get; private set; } = "";

    /// <summary>Null: the bar is dimmed (no value, or no size to scale it to).</summary>
    [ObservableProperty] public partial double? Ratio { get; private set; }

    [ObservableProperty] public partial string Caption { get; private set; } = "";
    [ObservableProperty] public partial string CaptionRight { get; private set; } = "";
    [ObservableProperty] public partial bool IsHot { get; private set; }

    public void Set(string value, string unit, double? ratio, string caption, string captionRight = "", bool hot = false)
    {
        ValueText = value;
        UnitText = unit;
        Ratio = ratio is double r && double.IsFinite(r) ? Math.Clamp(r, 0, 1) : null;
        Caption = caption;
        CaptionRight = captionRight;
        IsHot = hot;
    }
}

/// <summary>
/// One GPU card (NVML). Its look follows <see cref="Size"/> (L/M/S/Row); every value follows the N/A rules of UI_SPEC §6.3:
/// "—" before values flow, "N/A" with its label when no source reported it while measuring, never 0 for a missing value.
/// A card stays for the whole session once its GPU was seen; a GPU missing from a later reading shows "응답 없음".
/// </summary>
public sealed partial class GpuCardViewModel : ObservableObject
{
    private readonly History _load = new();
    private readonly History _vram = new();
    private readonly History _temp = new();
    private readonly History _power = new();

    public GpuCardViewModel(int index)
    {
        Index = index;
        IndexText = (index + 1).ToString("00", System.Globalization.CultureInfo.InvariantCulture);
        LoadBlock = new GpuBlockViewModel("GPU 사용률", BlockTone.Orange);
        VramBlock = new GpuBlockViewModel("VRAM", BlockTone.Amber);
        TemperatureBlock = new GpuBlockViewModel("온도", BlockTone.Olive);
        PowerBlock = new GpuBlockViewModel("전력", BlockTone.Orange);
    }

    /// <summary>Position of the card (the NVML index of its GPU).</summary>
    public int Index { get; }

    /// <summary>The GPU's series color (chips, chart lines): the converter takes it modulo 4.</summary>
    public int SeriesIndex => Index;

    public string IndexText { get; }

    /// <summary>Row variant: every row but the first draws a 1 px divider above it.</summary>
    public bool ShowTopDivider => Index > 0;

    public GpuBlockViewModel LoadBlock { get; }
    public GpuBlockViewModel VramBlock { get; }
    public GpuBlockViewModel TemperatureBlock { get; }
    public GpuBlockViewModel PowerBlock { get; }

    [ObservableProperty] public partial GpuCardSize Size { get; set; } = GpuCardSize.M;

    [ObservableProperty] public partial string Name { get; private set; } = "";

    /// <summary>The short name for chips and legends ("5080").</summary>
    [ObservableProperty] public partial string ShortName { get; private set; } = "";

    /// <summary>Placeholder card while no GPU is known ("GPU 확인 중...", "GPU를 찾지 못했습니다").</summary>
    [ObservableProperty] public partial bool IsPlaceholder { get; private set; }

    /// <summary>The GPU was seen this session but the current reading has no values for it: chip "응답 없음", values "—".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusChipText))]
    public partial bool IsStale { get; private set; }

    [ObservableProperty] public partial string TemperatureText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial double? TemperatureC { get; private set; }

    /// <summary>At or above the GPU temperature UI threshold: only this card's temperature and load bar turn red.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusChipText))]
    public partial bool IsHot { get; private set; }

    /// <summary>L header chip: "응답 없음" or "온도 주의"; empty otherwise.</summary>
    public string StatusChipText => IsStale ? "응답 없음" : IsHot ? "온도 주의" : "";

    [ObservableProperty] public partial string PowerText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial bool PowerMissing { get; private set; }
    [ObservableProperty] public partial string ClockText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string LoadText { get; private set; } = Fmt.Missing;

    /// <summary>"99%" (Row variant, tray, legend); "N/A" / "—" without a value.</summary>
    [ObservableProperty] public partial string LoadPercentText { get; private set; } = Fmt.Missing;

    [ObservableProperty] public partial double? LoadRatio { get; private set; }
    [ObservableProperty] public partial string VramText { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string VramTotalText { get; private set; } = "/ " + Fmt.Unknown;
    [ObservableProperty] public partial double? VramRatio { get; private set; }
    [ObservableProperty] public partial string VramShortText { get; private set; } = Fmt.Missing;

    /// <summary>"15.3 / 16 GB", "15.3 GB / N/A" when the total is unknown.</summary>
    [ObservableProperty] public partial string VramPairText { get; private set; } = Fmt.Missing;

    [ObservableProperty] public partial double? VramUsedGb { get; private set; }
    [ObservableProperty] public partial double? VramTotalGb { get; private set; }
    [ObservableProperty] public partial double? PowerW { get; private set; }
    [ObservableProperty] public partial double? PowerLimitW { get; private set; }

    /// <summary>The S card's caption line: "전력 144W · 클럭 2910 MHz".</summary>
    [ObservableProperty] public partial string CompactMetaText { get; private set; } = "";

    [ObservableProperty] public partial double?[] LoadTrend { get; private set; } = [];
    [ObservableProperty] public partial double?[] VramTrend { get; private set; } = [];
    [ObservableProperty] public partial double?[] TempTrend { get; private set; } = [];
    [ObservableProperty] public partial double?[] PowerTrend { get; private set; } = [];

    /// <summary>One reading for the 60 s histories (null reading = a gap, never a held value).</summary>
    public void Record(DateTimeOffset at, GpuReading? r)
    {
        _load.Add(at, r?.UtilizationPercent);
        _vram.Add(at, r?.VramUsedGb);
        _temp.Add(at, r?.TemperatureC);
        _power.Add(at, r?.PowerW);
    }

    /// <summary>Only observed slots for the cross-device cursor. Do not carry the last value across missing slots.</summary>
    public double?[] Observations(TrendMetric metric, DateTimeOffset now) => (metric switch
    {
        TrendMetric.Load => _load,
        TrendMetric.Temperature => _temp,
        TrendMetric.Power => _power,
        _ => _vram,
    }).Observed(now);

    /// <summary>Refreshes the trend snapshots for the time of the reading.</summary>
    public void Snapshot(DateTimeOffset now)
    {
        LoadTrend = _load.Snapshot(now);
        VramTrend = _vram.Snapshot(now);
        TempTrend = _temp.Snapshot(now);
        PowerTrend = _power.Snapshot(now);
    }

    /// <summary>No GPU is known yet (or none was found): one card that says so, every value "—".</summary>
    public void SetPlaceholder(string text)
    {
        Apply(new GpuReading { Index = Index, Name = text }, false, measuring: false);
        IsPlaceholder = true;
    }

    /// <summary>The GPU is known but the reading has no values for it (NVML lost it, a stale reader, no device).</summary>
    public void ApplyMissing(bool stale) => Apply(new GpuReading { Index = Index, Name = Name }, false, measuring: false, stale: stale);

    /// <param name="measuring">Values flow (phase Ready): a missing value reads "N/A" with its label instead of "—".</param>
    /// <param name="temperatureLimit">The GPU temperature UI threshold (caption of the L card's 온도 block).</param>
    public void Apply(GpuReading gpu, bool hot, bool measuring, double temperatureLimit = 72, bool stale = false)
    {
        var m = measuring && !stale;
        if (gpu.Name.Length > 0)
        {
            Name = gpu.Name;
            ShortName = ProcessRowViewModel.Short(gpu.Name);
        }

        IsPlaceholder = false;
        IsStale = stale;
        TemperatureC = gpu.TemperatureC;
        TemperatureText = Fmt.Of(gpu.TemperatureC, m, v => Fmt.Celsius(v));
        IsHot = hot;
        PowerW = gpu.PowerW;
        PowerLimitW = gpu.PowerLimitW is > 0 ? gpu.PowerLimitW : null;
        PowerMissing = m && gpu.PowerW is null;
        PowerText = Fmt.Of(gpu.PowerW, m, v => Fmt.Watts(v));
        ClockText = Fmt.Of(gpu.ClockMhz, m, v => Fmt.Mhz(v));
        LoadText = Fmt.IntOr(gpu.UtilizationPercent, m);
        LoadPercentText = Fmt.Of(gpu.UtilizationPercent, m, v => Fmt.Int(v) + "%");
        LoadRatio = gpu.UtilizationPercent / 100.0;
        VramUsedGb = gpu.VramUsedGb;
        VramTotalGb = gpu.VramTotalGb is > 0 ? gpu.VramTotalGb : null;
        VramText = Fmt.Of(gpu.VramUsedGb, m, v => Fmt.One(v));
        VramTotalText = VramTotalGb is double total ? $"/ {Fmt.Int(total)} GB" : "/ " + Fmt.Unknown;
        VramRatio = gpu.VramUsedGb is double used && VramTotalGb is double t ? used / t : null;
        VramShortText = Fmt.Of(gpu.VramUsedGb, m, v => Fmt.One(v) + " GB");
        VramPairText = gpu.VramUsedGb is double u
            ? VramTotalGb is double tt ? $"{Fmt.One(u)} / {Fmt.Int(tt)} GB" : $"{Fmt.One(u)} GB / {Fmt.Unknown}"
            : Fmt.Of(null, m, _ => "");
        var power = Fmt.Of(gpu.PowerW, m, v => Fmt.Watts(v));
        CompactMetaText = $"전력 {power} · 클럭 {ClockText}";

        LoadBlock.Set(LoadText, gpu.UtilizationPercent is null ? "" : "%", LoadRatio, "클럭 " + ClockText, hot: hot);
        var percent = VramRatio is double vr ? $"{Fmt.Int(vr * 100)}% 사용" : "";
        var free = VramTotalGb is double tot
            ? gpu.VramUsedGb is double usedGb ? $"여유 {Fmt.One(Math.Max(0, tot - usedGb))} GB" : "여유 " + Fmt.Of(null, m, _ => "")
            : m ? "총량 " + Fmt.Unknown : "총량 " + Fmt.Missing;
        VramBlock.Set(VramText, gpu.VramUsedGb is null ? "" : VramTotalText, VramRatio, percent, free);
        TemperatureBlock.Set(Fmt.IntOr(gpu.TemperatureC, m), gpu.TemperatureC is null ? "" : "°C", gpu.TemperatureC / 100.0,
            $"주의 기준 {Fmt.Int(temperatureLimit)}°C", hot: hot);
        var powerRatio = gpu.PowerW is double p && PowerLimitW is double limit ? p / limit : (double?)null;
        PowerBlock.Set(Fmt.IntOr(gpu.PowerW, m), gpu.PowerW is null ? "" : "W", powerRatio,
            PowerLimitW is double l ? $"한도 {Fmt.Int(l)} W" : m ? "한도 " + Fmt.Unknown : "한도 " + Fmt.Missing);
    }
}

/// <summary>One stone module of the system row (CPU, system RAM, SSD, GPU power).</summary>
public sealed partial class SystemTileViewModel(string label) : ObservableObject
{
    /// <summary>The module's caption ("CPU (9800X3D)"); Stage 2 sets the CPU model Windows reports.</summary>
    [ObservableProperty] public partial string Label { get; set; } = label;

    [ObservableProperty] public partial string Value { get; private set; } = Fmt.Missing;
    [ObservableProperty] public partial string Sub { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMeter))]
    public partial double? Ratio { get; private set; }

    /// <summary>The value is not a number but a state ("일부 미확인"): drawn in the error ink, no meter.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMeter))]
    public partial bool IsWarning { get; private set; }

    /// <summary>The main value is "N/A" (no source reported it): drawn in the muted ink.</summary>
    [ObservableProperty] public partial bool ValueMissing { get; private set; }

    /// <summary>The meter is drawn only with a ratio (never an empty grey track) and never next to a warning.</summary>
    public bool ShowMeter => Ratio is not null && !IsWarning;

    /// <summary>Null when there is nothing to explain (no empty tooltip box).</summary>
    [ObservableProperty] public partial string? ToolTip { get; private set; }

    public void Set(string value, string sub, double? ratio, bool warning = false, string? toolTip = null, bool missing = false)
    {
        Value = value;
        Sub = sub;
        Ratio = ratio is double r && double.IsFinite(r) ? Math.Clamp(r, 0, 1) : null;
        IsWarning = warning;
        ValueMissing = missing;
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

    private static readonly double?[] Empty60 = new double?[60];

    private readonly Queue<(DateTimeOffset At, double? Value)> _samples = new();
    private int _nonNullCount;

    /// <summary>Slots (seconds) of the snapshot.</summary>
    public int Capacity { get; } = seconds;

    public double?[] Observed(DateTimeOffset now)
    {
        var result = new double?[Capacity + 1];
        if (_nonNullCount == 0)
        {
            return result;
        }

        foreach (var sample in _samples)
        {
            double age = (now - sample.At).TotalSeconds;
            if (age < 0 || age > Capacity) continue;
            result[Capacity - (int)Math.Round(age, MidpointRounding.AwayFromZero)] = sample.Value;
        }
        return result;
    }

    public void Add(DateTimeOffset at, double? value)
    {
        _samples.Enqueue((at, value));
        if (value.HasValue)
        {
            _nonNullCount++;
        }

        var oldest = at - TimeSpan.FromSeconds(Capacity) - Hold;
        while (_samples.Count > 0 && _samples.Peek().At < oldest)
        {
            if (_samples.Dequeue().Value.HasValue)
            {
                _nonNullCount--;
            }
        }

        var cap = 20 * Capacity;
        while (_samples.Count > cap) // a safety cap (20 samples a second)
        {
            if (_samples.Dequeue().Value.HasValue)
            {
                _nonNullCount--;
            }
        }
    }

    /// <summary>One value per second for the <see cref="Capacity"/> seconds ending at <paramref name="now"/> (oldest first).</summary>
    public double?[] Snapshot(DateTimeOffset now)
    {
        if (_nonNullCount == 0)
        {
            return Capacity == 60 ? Empty60 : new double?[Capacity];
        }

        var nowUtcTicks = now.UtcTicks;
        var windowStartUtcTicks = nowUtcTicks - (Capacity * TimeSpan.TicksPerSecond);
        var holdTicks = Hold.Ticks;
        var slots = new double?[Capacity];
        Span<bool> filled = Capacity <= 256 ? stackalloc bool[Capacity] : new bool[Capacity];
        Span<long> lastAtTicks = Capacity <= 256 ? stackalloc long[Capacity] : new long[Capacity];
        var hasHeld = false;
        long heldAtTicks = 0;
        double? heldValue = null;

        foreach (var (at, value) in _samples)
        {
            var atUtc = at.UtcTicks;
            if (atUtc <= windowStartUtcTicks)
            {
                hasHeld = true;
                heldAtTicks = atUtc;
                heldValue = value;
            }

            var back = nowUtcTicks - atUtc;
            if (back < 0)
            {
                continue;
            }

            var slot = Capacity - 1 - (int)(back / TimeSpan.TicksPerSecond);
            if (slot >= 0)
            {
                slots[slot] = value; // samples come in time order: the newest in a second wins
                filled[slot] = true;
                lastAtTicks[slot] = atUtc;
            }
        }

        // carry a value over empty seconds while its sample is recent enough (slow refresh), never across a long gap
        for (var i = 0; i < Capacity; i++)
        {
            if (filled[i])
            {
                hasHeld = true;
                heldAtTicks = lastAtTicks[i];
                heldValue = slots[i];
                continue;
            }

            var slotEndTicks = nowUtcTicks - ((Capacity - 1 - i) * TimeSpan.TicksPerSecond);
            if (hasHeld && slotEndTicks - heldAtTicks <= holdTicks)
            {
                slots[i] = heldValue;
            }
        }

        return slots;
    }

    public void Clear()
    {
        _samples.Clear();
        _nonNullCount = 0;
    }
}
