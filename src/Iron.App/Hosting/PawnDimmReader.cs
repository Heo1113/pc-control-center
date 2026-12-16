using System.Diagnostics;
using Iron.App.Presentation;
using Iron.Stage2;
using LibreHardwareMonitor.Hardware;

namespace Iron.App.Hosting;

/// <summary>Called only by the existing PawnIO worker. No second Computer, bus scan or UI timer.</summary>
internal sealed class PawnDimmReader(int count, Func<bool> background)
{
    private volatile DimmSample _latest = DimmSample.Missing(count, SourceState.Connecting, "첫 측정 대기");
    private readonly IHardware?[] _dimms = new IHardware?[count];
    private readonly ISensor?[] _sensors = new ISensor?[count];
    private int _scannedHardwareCount = -1;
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
            bool rescanHardware = devices.Count != _scannedHardwareCount;
            if (rescanHardware)
            {
                Array.Clear(_dimms);
                Array.Clear(_sensors);
            }

            for (int i = 0; i < count; ++i)
            {
                try
                {
                    var dimm = _dimms[i];
                    if (dimm is null && rescanHardware)
                    {
                        dimm = FindDimm(devices, i);
                        _dimms[i] = dimm;
                    }
                    if (dimm is null) continue;
                    dimm.Update();
                    var sensor = _sensors[i] ??= FindTemperatureSensor(dimm, i);
                    values[i] = sensor?.Value;
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"DIMM {i} unavailable ({ex.GetType().Name})");
                }
            }
            _scannedHardwareCount = devices.Count;
            _latest = new DimmSample(at, values);
        }
        catch (Exception ex)
        {
            _latest = DimmSample.Missing(count, SourceState.Unavailable, $"메모리 센서 읽기 실패 ({ex.GetType().Name})");
        }
    }

    private static IHardware? FindDimm(IList<IHardware> devices, int index)
    {
        var targetId = DimmSample.HardwareId(index);
        IHardware? match = null;
        for (int j = 0; j < devices.Count; j++)
        {
            var hw = devices[j];
            if (hw.Identifier.ToString() != targetId) continue;
            if (match is not null) throw new InvalidOperationException("Duplicate DIMM identifier.");
            match = hw;
        }
        return match;
    }

    private static ISensor? FindTemperatureSensor(IHardware dimm, int index)
    {
        ISensor? match = null;
        foreach (var sensor in dimm.Sensors)
        {
            if (sensor.SensorType != SensorType.Temperature || !DimmSample.Match(index, sensor.Identifier.ToString(), sensor.Name))
                continue;
            if (match is not null) throw new InvalidOperationException("Duplicate DIMM temperature sensor.");
            match = sensor;
        }
        return match;
    }
}
