using System.Diagnostics;
using System.Security.Principal;
using System.Threading;
using Iron.App.Presentation;
using Iron.Stage2;
using LibreHardwareMonitor.Hardware;

namespace Iron.App.Hosting;

/// <summary>Single owner of the CPU and optional DIMM readers.</summary>
internal sealed class PawnCpuReader : IDisposable
{
    private readonly Func<TimeSpan> _interval;
    private readonly Thread? _thread;
    private readonly ManualResetEvent _stop = new(false);
    private volatile CpuPackageSample _latest = CpuPackageSample.Empty("첫 측정 대기", SourceState.Connecting);

    private readonly PawnDimmReader? _ram;
    public PawnCpuReader(Func<TimeSpan> interval, PawnDimmReader? ram = null)
    {
        _ram = ram;
        _interval = interval;
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            _latest = CpuPackageSample.Empty("CPU 온도·전력에 관리자 권한이 필요합니다.");
            _ram?.Stop("램 온도에 관리자 권한이 필요합니다.");
            return;
        }

        _thread = new Thread(Poll) { Name = "IRON CPU", IsBackground = true, Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public Stage2Frame Apply(Stage2Frame frame)
    {
        var sample = _latest;
        return sample.Apply(frame, Stopwatch.GetElapsedTime(sample.Timestamp), _interval());
    }

    private void Poll()
    {
        try
        {
            var computer = new Computer { IsCpuEnabled = true };
            if (computer.IsGpuEnabled || computer.IsControllerEnabled || computer.IsPowerMonitorEnabled ||
                computer.IsMotherboardEnabled || computer.IsPsuEnabled || computer.IsNetworkEnabled ||
                computer.IsStorageEnabled || computer.IsBatteryEnabled || computer.IsMemoryEnabled)
            {
                _latest = CpuPackageSample.Empty("CPU 전용 모드를 사용할 수 없습니다.");
                _ram?.Stop("센서 그룹 확인 실패");
                return;
            }

            try
            {
                computer.Open();
                var hardware = computer.Hardware;
                if (hardware.Count != 1 || hardware[0].HardwareType != HardwareType.Cpu ||
                    !hardware[0].Name.Contains("Ryzen", StringComparison.OrdinalIgnoreCase))
                {
                    _latest = CpuPackageSample.Empty("단일 Ryzen CPU만 지원합니다.");
                    _ram?.Stop("단일 Ryzen CPU만 지원합니다.");
                    return;
                }

                var cpu = hardware[0];
                _ram?.Start(computer);
                _ram?.Poll(computer);
                ISensor? tctl = null;
                ISensor? pkg = null;
                // Package power is a delta. Wait for a full interval and re-prime after sleep.
                var previous = Stopwatch.GetTimestamp();
                while (!_stop.WaitOne(_interval()))
                {
                    var now = Stopwatch.GetTimestamp();
                    cpu.Update();
                    if (Stopwatch.GetElapsedTime(previous, now) > _interval() * 3)
                    {
                        _latest = CpuPackageSample.Empty("측정 재개 중", SourceState.Stale);
                    }
                    else
                    {
                        if (tctl is null || pkg is null)
                        {
                            foreach (var sensor in cpu.Sensors)
                            {
                                if (tctl is null && sensor.SensorType == SensorType.Temperature && sensor.Name == "Core (Tctl/Tdie)")
                                    tctl = sensor;
                                else if (pkg is null && sensor.SensorType == SensorType.Power && sensor.Name == "Package")
                                    pkg = sensor;
                                if (tctl is not null && pkg is not null)
                                    break;
                            }
                        }
                        _latest = CpuPackageSample.Read(now, tctl?.Value, pkg?.Value);
                    }
                    previous = now;
                    _ram?.Poll(computer);
                }
            }
            finally
            {
                computer.Close();
            }
        }
        catch (Exception ex)
        {
            _latest = CpuPackageSample.Empty($"CPU 수집 중단 ({ex.GetType().Name})");
            _ram?.Stop("PawnIO 수집 중단");
        }
    }

    public void Dispose()
    {
        _stop.Set();
        if (_thread is null || _thread.Join(1000))
            _stop.Dispose();
    }
}
