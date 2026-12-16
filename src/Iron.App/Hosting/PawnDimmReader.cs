using System.Diagnostics;
using Iron.App.Presentation;
using Iron.Stage2;
using LibreHardwareMonitor.Hardware;

namespace Iron.App.Hosting;

/// <summary>Called only by the existing PawnIO worker. No second Computer, bus scan or UI timer.</summary>
internal sealed class PawnDimmReader(int count, Func<bool> background)
{
    private volatile DimmSample _latest = DimmSample.Missing(count, SourceState.Connecting, "첫 측정 대기");
    private long? _last;
    private bool _enabled;

    public DimmSample Latest()
    {
        var sample = _latest;
        return sample.Fresh(Stopwatch.GetElapsedTime(sample.At), background());
    }

    public void Stop(string reason)
    {
        _enabled = false;
        _latest = DimmSample.Missing(count, SourceState.Unavailable, reason);
    }

    public void Start(Computer computer)
    {
        try
        {
            computer.IsMemoryEnabled = true;
            _enabled = true;
        }
        catch (Exception ex) { Stop($"메모리 센서 열기 실패 ({ex.GetType().Name})"); }
    }

    public void Poll(Computer computer)
    {
        if (!_enabled || (_last is long last && Stopwatch.GetElapsedTime(last) < DimmSample.Period(background()))) return;
        long at = Stopwatch.GetTimestamp();
        _last = at;
        try
        {
            var values = new double?[count];
            var devices = computer.Hardware;
            for (int i = 0; i < count; ++i)
            {
                try
                {
                    var dimm = devices.SingleOrDefault(h => h.Identifier.ToString() == $"/memory/dimm/{i}");
                    if (dimm is null) continue;
                    dimm.Update();
                    values[i] = dimm.Sensors.SingleOrDefault(s => s.SensorType == SensorType.Temperature &&
                        DimmSample.Match(i, s.Identifier.ToString(), s.Name))?.Value;
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"DIMM {i} unavailable ({ex.GetType().Name})");
                }
            }
            _latest = new DimmSample(at, values);
        }
        catch (Exception ex)
        {
            _latest = DimmSample.Missing(count, SourceState.Unavailable, $"메모리 센서 읽기 실패 ({ex.GetType().Name})");
        }
    }
}
