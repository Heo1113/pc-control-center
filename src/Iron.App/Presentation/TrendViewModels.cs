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
                return Scale(gpus.Select(g => g.VramTotalGb), Observed(gpus.Select(g => g.VramTrend), gpus.Select(g => g.VramUsedGb)), 4, 4);
            default:
                return Scale(gpus.Select(g => g.PowerLimitW), Observed(gpus.Select(g => g.PowerTrend), gpus.Select(g => g.PowerW)), 50, 100);
        }
    }

    /// <summary>
    /// The largest reported size (VRAM total, power limit) rounded up to a whole number; without one, the observed maximum
    /// rounded up to <paramref name="step"/> (at least <paramref name="minimum"/>). A reading above the reported size raises the
    /// scale instead of being clipped.
    /// </summary>
    internal static double Scale(IEnumerable<double?> sizes, double observed, double step, double minimum)
    {
        var known = sizes.OfType<double>().Where(v => v > 0 && double.IsFinite(v)).ToList();
        var nice = LayoutRules.NiceCeiling(observed, step, minimum);
        return known.Count == 0 ? nice : Math.Max(Math.Ceiling(known.Max()), observed > known.Max() ? nice : 0);
    }

    private static double Observed(IEnumerable<double?[]> series, IEnumerable<double?> current)
        => series.SelectMany(s => s).Concat(current).OfType<double>().Where(double.IsFinite).DefaultIfEmpty(0).Max();

    private void Recompute()
    {
        var metric = Metric;
        var gpus = _gpus.Where(g => !g.IsPlaceholder).ToList();
        Title = TitleOf(metric);
        Unit = UnitOf(metric);
        Threshold = metric == TrendMetric.Temperature ? _temperatureLimit : null;
        Series = gpus.Select(g => new TrendSeries(g.SeriesIndex, g.ShortName, metric switch
        {
            TrendMetric.Load => g.LoadTrend,
            TrendMetric.Temperature => g.TempTrend,
            TrendMetric.Vram => g.VramTrend,
            _ => g.PowerTrend,
        })).ToList();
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
