using Iron.Stage2;

namespace Iron.App.Presentation;

/// <summary>One immutable sweep, indexed by LHM DIMM identifier, not a physical slot label.</summary>
internal sealed class DimmSample
{
    private const string Source = "RAM · PawnIO";
    public long At { get; }
    public IReadOnlyList<double?> Values { get; }
    public SourceStatus Status { get; }
    public string Summary { get; }
    public string Detail { get; }

    public static TimeSpan Period(bool background) => TimeSpan.FromSeconds(background ? 15 : 5);

    public static bool Match(int index, string id, string name) =>
        id == $"/memory/dimm/{index}/temperature/0" && name == $"DIMM #{index}";

    public static DimmSample Missing(int count, SourceState state, string reason) =>
        new(0, new double?[count], state, reason);

    public DimmSample(long at, IReadOnlyList<double?> readings, SourceState? state = null, string? reason = null)
    {
        At = at;
        Values = Array.AsReadOnly(readings.Select(v => v is > 0 and < 125 ? v : null).ToArray());
        var live = Values.OfType<double>().ToArray();
        var count = $"{live.Length}/{Values.Count}";
        var complete = live.Length == Values.Count;
        Status = new(Source, state ?? (live.Length == 0 ? SourceState.Unavailable :
            complete ? SourceState.Live : SourceState.Partial), reason ?? $"DIMM 온도 {count}");
        Summary = live.Length == 0 ? "온도 N/A" : $"최고 {live.Max():0.00}°C" + (complete ? "" : $" ({count})");
        var rows = Values.Select((v,i) => $"DIMM {i:00}     " + (v.HasValue ? $"{v:0.00}°C" : "N/A"));
        var stats = live.Length == 0 ? reason ?? "센서 응답 없음" :
            $"최고 {live.Max():0.00}°C   평균 {live.Average():0.00}°C   차이 {live.Max()-live.Min():0.00}°C";
        Detail = $"RAM  /  DIMM 온도  ·  {count}\n" + string.Join("\n", rows) + "\n" + stats;
    }

    public DimmSample Fresh(TimeSpan age, bool background) =>
        (Status.State is SourceState.Live or SourceState.Partial) && (age < TimeSpan.Zero || age > Period(background) * 3)
            ? Missing(Values.Count, SourceState.Stale, "램 온도 응답 지연") : this;
}
