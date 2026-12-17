using Iron.Stage2;

namespace Iron.App.Presentation;

internal sealed record CpuPackageSample(long Timestamp, double? Tctl, double? Watts, SourceStatus Status)
{
    internal const string Source = "CPU · PawnIO";
    private static readonly CpuPackageSample UnavailableSample = Empty("Tctl/Tdie와 패키지 전력을 읽을 수 없습니다. PawnIO 상태를 확인하세요.");
    private static readonly CpuPackageSample StaleSample = Empty("CPU 응답 지연", SourceState.Stale);

    public static CpuPackageSample Empty(string reason, SourceState state = SourceState.Unavailable) =>
        new(0, null, null, new(Source, state, reason));

    public static CpuPackageSample Read(long timestamp, double? temperature, double? power)
    {
        // Reject the zeros LHM reports on this Ryzen when driver access is denied.
        var t = temperature is > 0 and <= 125 ? temperature : null;
        var p = power is > 0 and <= 500 ? power : null;
        if (t is null && p is null)
            return UnavailableSample;

        var state = t.HasValue && p.HasValue ? SourceState.Live : SourceState.Partial;
        return new(timestamp, t, p, new(Source, state,
            (t.HasValue ? "Tctl/Tdie" : "온도 N/A") + " · " + (p.HasValue ? "CPU Package" : "전력 N/A")));
    }

    public Stage2Frame Apply(Stage2Frame frame, TimeSpan age, TimeSpan interval)
    {
        var stale = (Tctl.HasValue || Watts.HasValue) && (age < TimeSpan.Zero || age > interval * 3);
        var value = stale ? StaleSample : this;
        return frame with
        {
            Cpu = frame.Cpu with { TctlC = value.Tctl, PackagePowerW = value.Watts },
            Sources = [.. frame.Sources, value.Status],
        };
    }
}
