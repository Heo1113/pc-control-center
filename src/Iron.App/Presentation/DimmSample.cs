using System.Text;
using Iron.Stage2;

namespace Iron.App.Presentation;

/// <summary>One immutable sweep, indexed by LHM DIMM identifier, not a physical slot label.</summary>
internal sealed class DimmSample
{
    private const string Source = "RAM · PawnIO";
    private static readonly string[] KnownHardwareIds = ["/memory/dimm/0", "/memory/dimm/1", "/memory/dimm/2", "/memory/dimm/3"];
    private static readonly string[] KnownSensorIds =
    [
        "/memory/dimm/0/temperature/0",
        "/memory/dimm/1/temperature/0",
        "/memory/dimm/2/temperature/0",
        "/memory/dimm/3/temperature/0",
    ];
    private static readonly string[] KnownSensorNames = ["DIMM #0", "DIMM #1", "DIMM #2", "DIMM #3"];
    private static readonly DimmSample[] StaleSamples =
    [
        Missing(0, SourceState.Stale, "램 온도 응답 지연"),
        Missing(1, SourceState.Stale, "램 온도 응답 지연"),
        Missing(2, SourceState.Stale, "램 온도 응답 지연"),
        Missing(3, SourceState.Stale, "램 온도 응답 지연"),
        Missing(4, SourceState.Stale, "램 온도 응답 지연"),
    ];

    public long At { get; }
    public IReadOnlyList<double?> Values { get; }
    public SourceStatus Status { get; }
    public string Summary { get; }
    public string Detail { get; }

    public static TimeSpan Period(bool background) => TimeSpan.FromSeconds(background ? 15 : 5);

    public static string HardwareId(int index) =>
        (uint)index < (uint)KnownHardwareIds.Length ? KnownHardwareIds[index] : $"/memory/dimm/{index}";

    public static bool Match(int index, string id, string name) =>
        (uint)index < (uint)KnownSensorIds.Length
            ? id == KnownSensorIds[index] && name == KnownSensorNames[index]
            : id == $"/memory/dimm/{index}/temperature/0" && name == $"DIMM #{index}";

    public static DimmSample Missing(int count, SourceState state, string reason) =>
        new(0, new double?[count], state, reason);

    public DimmSample(long at, IReadOnlyList<double?> readings, SourceState? state = null, string? reason = null)
    {
        At = at;
        int total = readings.Count;
        var clean = new double?[total];
        int liveCount = 0;
        double min = double.PositiveInfinity;
        double max = double.NegativeInfinity;
        double sum = 0;
        for (int i = 0; i < total; i++)
        {
            if (readings[i] is > 0 and < 125 and double v)
            {
                clean[i] = v;
                liveCount++;
                sum += v;
                if (v < min) min = v;
                if (v > max) max = v;
            }
        }

        Values = Array.AsReadOnly(clean);
        var count = $"{liveCount}/{total}";
        var complete = liveCount == total;
        Status = new(Source, state ?? (liveCount == 0 ? SourceState.Unavailable :
            complete ? SourceState.Live : SourceState.Partial), reason ?? $"DIMM 온도 {count}");
        Summary = liveCount == 0 ? "온도 N/A" : $"최고 {max:0.00}°C" + (complete ? "" : $" ({count})");

        var sb = new StringBuilder(64 + total * 24);
        sb.Append("RAM  /  DIMM 온도  ·  ").Append(count).Append('\n');
        for (int i = 0; i < total; i++)
        {
            sb.Append($"DIMM {i:00}     ");
            if (clean[i] is double v)
                sb.Append($"{v:0.00}°C");
            else
                sb.Append("N/A");
            sb.Append('\n');
        }
        if (liveCount == 0)
            sb.Append(reason ?? "센서 응답 없음");
        else
            sb.Append($"최고 {max:0.00}°C   평균 {sum / liveCount:0.00}°C   차이 {max - min:0.00}°C");
        Detail = sb.ToString();
    }

    public DimmSample Fresh(TimeSpan age, bool background)
    {
        if ((Status.State is SourceState.Live or SourceState.Partial) && (age < TimeSpan.Zero || age > Period(background) * 3))
        {
            int count = Values.Count;
            return (uint)count < (uint)StaleSamples.Length ? StaleSamples[count] : Missing(count, SourceState.Stale, "램 온도 응답 지연");
        }
        return this;
    }
}
