using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Iron.App.Presentation;

/// <summary>What a 60 s trend chart plots for every GPU.</summary>
public enum TrendMetric
{
    Load,
    Temperature,
    Vram,
    Power,
}

/// <summary>One GPU's line: its series color/dash (index), its short name and one value per second (null = gap).</summary>
public sealed record TrendSeries(int SeriesIndex, string ShortName, double?[] Values);

/// <summary>One legend entry: "■ 5080 99%".</summary>
public sealed partial class TrendLegendItem(int seriesIndex, string shortName) : ObservableObject
{
    public int SeriesIndex { get; } = seriesIndex;

    [ObservableProperty] public partial string ShortName { get; set; } = shortName;
    [ObservableProperty] public partial string ValueText { get; set; } = Fmt.Missing;
}

/// <summary>
/// One chart of the overview's 최근 60초 panel (UI_SPEC §2.4, §4.6): a two-chip metric switch, one line per GPU and a legend with
/// the current values. The Y maximum never comes from a guessed card size: VRAM uses the largest reported total (else the
/// observed maximum rounded up to 4 GB), power the largest NVML power limit (else the observed maximum rounded up to 50 W).
/// </summary>
public sealed partial class TrendPanelViewModel : ObservableObject
{
    private IReadOnlyList<GpuCardViewModel> _gpus = [];
    private double _temperatureLimit = 72;

    public TrendPanelViewModel(TrendMetric first, TrendMetric second)
    {
        Choices = [first, second];
        Metric = first;
    }

    public IReadOnlyList<TrendMetric> Choices { get; }

    [ObservableProperty] public partial TrendMetric Metric { get; set; }

    [ObservableProperty] public partial IReadOnlyList<TrendSeries> Series { get; private set; } = [];
    [ObservableProperty] public partial double Maximum { get; private set; } = 100;
    [ObservableProperty] public partial double? Threshold { get; private set; }
    [ObservableProperty] public partial string Unit { get; private set; } = "%";
    [ObservableProperty] public partial string Title { get; private set; } = "사용률";

    public ObservableCollection<TrendLegendItem> Legend { get; } = [];

    partial void OnMetricChanged(TrendMetric value) => Recompute();

    /// <summary>Called by the shell after every reading (and when the GPU temperature threshold changes).</summary>
    public void Update(IReadOnlyList<GpuCardViewModel> gpus, double temperatureLimit)
    {
        _gpus = gpus;
        _temperatureLimit = temperatureLimit;
        Recompute();
    }

    public static string TitleOf(TrendMetric metric) => metric switch
    {
        TrendMetric.Load => "사용률",
        TrendMetric.Temperature => "온도",
        TrendMetric.Vram => "VRAM",
        _ => "전력",
    };

    public static string UnitOf(TrendMetric metric) => metric switch
    {
        TrendMetric.Load => "%",
        TrendMetric.Temperature => "°C",
        TrendMetric.Vram => "GB",
        _ => "W",
    };

    /// <summary>The Y maximum for a metric over these GPUs (UI_SPEC §2.4 table).</summary>
    public static double MaximumOf(TrendMetric metric, IReadOnlyList<GpuCardViewModel> gpus)
    {
        switch (metric)
        {
            case TrendMetric.Load:
            case TrendMetric.Temperature:
                return 100;
            case TrendMetric.Vram:
                return ScaleFromGpus(gpus, isVram: true, 4, 4);
            default:
                return ScaleFromGpus(gpus, isVram: false, 50, 100);
        }
    }

    private static double ScaleFromGpus(IReadOnlyList<GpuCardViewModel> gpus, bool isVram, double step, double minimum)
    {
        var hasKnown = false;
        var maxKnown = 0.0;
        var observed = 0.0;
        for (var i = 0; i < gpus.Count; i++)
        {
            var g = gpus[i];
            var size = isVram ? g.VramTotalGb : g.PowerLimitW;
            if (size is double s && s > 0 && double.IsFinite(s) && (!hasKnown || s > maxKnown))
            {
                hasKnown = true;
                maxKnown = s;
            }

            var current = isVram ? g.VramUsedGb : g.PowerW;
            if (current is double c && double.IsFinite(c) && c > observed)
            {
                observed = c;
            }

            var trend = isVram ? g.VramTrend : g.PowerTrend;
            for (var j = 0; j < trend.Length; j++)
            {
                if (trend[j] is double v && double.IsFinite(v) && v > observed)
                {
                    observed = v;
                }
            }
        }

        var nice = LayoutRules.NiceCeiling(observed, step, minimum);
        return !hasKnown ? nice : Math.Max(Math.Ceiling(maxKnown), observed > maxKnown ? nice : 0);
    }

    /// <summary>
    /// The largest reported size (VRAM total, power limit) rounded up to a whole number; without one, the observed maximum
    /// rounded up to <paramref name="step"/> (at least <paramref name="minimum"/>). A reading above the reported size raises the
    /// scale instead of being clipped.
    /// </summary>
    internal static double Scale(IEnumerable<double?> sizes, double observed, double step, double minimum)
    {
        var hasKnown = false;
        var maxKnown = 0.0;
        foreach (var size in sizes)
        {
            if (size is double v && v > 0 && double.IsFinite(v) && (!hasKnown || v > maxKnown))
            {
                hasKnown = true;
                maxKnown = v;
            }
        }

        var nice = LayoutRules.NiceCeiling(observed, step, minimum);
        return !hasKnown ? nice : Math.Max(Math.Ceiling(maxKnown), observed > maxKnown ? nice : 0);
    }

    private void Recompute()
    {
        var metric = Metric;
        var count = 0;
        for (var i = 0; i < _gpus.Count; i++)
        {
            if (!_gpus[i].IsPlaceholder) count++;
        }

        var gpus = count == 0 ? [] : new List<GpuCardViewModel>(count);
        for (var i = 0; i < _gpus.Count; i++)
        {
            if (!_gpus[i].IsPlaceholder) gpus.Add(_gpus[i]);
        }

        Title = TitleOf(metric);
        Unit = UnitOf(metric);
        Threshold = metric == TrendMetric.Temperature ? _temperatureLimit : null;
        var series = count == 0 ? [] : new TrendSeries[count];
        for (var i = 0; i < count; i++)
        {
            var g = gpus[i];
            series[i] = new TrendSeries(g.SeriesIndex, g.ShortName, metric switch
            {
                TrendMetric.Load => g.LoadTrend,
                TrendMetric.Temperature => g.TempTrend,
                TrendMetric.Vram => g.VramTrend,
                _ => g.PowerTrend,
            });
        }

        Series = series;
        Maximum = MaximumOf(metric, gpus);

        // legend: kept in place (no flicker), one entry per GPU
        while (Legend.Count > gpus.Count)
        {
            Legend.RemoveAt(Legend.Count - 1);
        }

        for (var i = 0; i < gpus.Count; i++)
        {
            var g = gpus[i];
            if (i >= Legend.Count || Legend[i].SeriesIndex != g.SeriesIndex)
            {
                if (i < Legend.Count)
                {
                    Legend.RemoveAt(i);
                }

                Legend.Insert(i, new TrendLegendItem(g.SeriesIndex, g.ShortName));
            }

            Legend[i].ShortName = g.ShortName;
            Legend[i].ValueText = metric switch
            {
                TrendMetric.Load => g.LoadPercentText,
                TrendMetric.Temperature => g.TemperatureText,
                TrendMetric.Vram => g.VramShortText,
                _ => g.PowerText,
            };
        }
    }
}
