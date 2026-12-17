using System.Diagnostics;
using System.Threading.Channels;
using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Hosting;

internal readonly record struct FluxSample(DateTimeOffset Time, double Cpu, double Gpu)
{
    public static FluxSample? From(TelemetryFrame? frame, SourceState nvml)
    {
        if (frame is not { IsMock: false, Phase: SensorPhase.Ready } ||
            nvml is not (SourceState.Live or SourceState.Partial) ||
            frame.Cpu.TctlC is not double cpu || !(cpu is >= 0.1 and <= 99.9))
            return null;

        double? temp = null;
        foreach (var device in frame.Gpus)
        {
            if (device.Index != 0) continue;
            if (temp.HasValue || device.TemperatureC is not (>= 0.1 and <= 99.9)) return null;
            temp = device.TemperatureC;
        }
        return temp.HasValue ? new(frame.Timestamp, cpu, temp.Value) : null;
    }

    public bool Current(DateTimeOffset now) => (now - Time).TotalSeconds is >= -0.25 and <= 7;
}

internal interface IFluxPort : IDisposable
{
    void Send(byte[] report);
}

internal sealed class FluxPort : IFluxPort
{
    private readonly IronFluxV1Writer _writer;
    private FluxPort(string path) => _writer = new(path);

    internal static IFluxPort? Open()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var matches = IronFluxV1Hid.Find();
        return matches.Count == 1 && matches[0]["match"] is true
            ? new FluxPort((string)matches[0]["path"]) : null;
    }

    internal static bool Busy()
    {
        foreach (var name in new[] { "iUnity", "iUnityService", "AntecHardwareMonitorWindowsService", "FluxProDisplay" })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var p in processes) p.Dispose();
            if (processes.Length != 0) return true;
        }
        return false;
    }

    public void Send(byte[] report)
    {
        var result = _writer.Write(report, 500);
        if (_writer.IoStuck) throw new TimeoutException();
        if (!result.Ok) throw new System.IO.IOException(result.Kind);
    }

    public void Dispose() => _writer.Dispose();
}

// A single consumer owns the handle. Only the most recent reading survives a slow write.
internal sealed class FluxOutput : IDisposable
{
    private readonly record struct Request(int Generation, bool Enabled, FluxSample? Sample);
    private readonly Channel<Request> _queue = Channel.CreateBounded<Request>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Func<IFluxPort?> _open;
    private readonly Func<bool> _busy;
    private readonly Action<FluxState, string> _status;
    private readonly TimeProvider _clock;
    private readonly Task _worker;
    private volatile bool _closed;
    private int _generation;
    private readonly object _gate = new();
    private readonly ITimer _timer;
    private Request _latest;
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(1);
    private long? _last;
    private readonly byte[] _report = new byte[IronFluxV1Packet.ReportLength];

    internal FluxOutput(Action<FluxState, string> status, Func<IFluxPort?>? open = null, Func<bool>? busy = null, TimeProvider? clock = null)
    {
        _status = status;
        _open = open ?? FluxPort.Open;
        _busy = busy ?? FluxPort.Busy;
        _clock = clock ?? TimeProvider.System;
        _timer = _clock.CreateTimer(_ => Pulse(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _worker = Task.Run(Consume);
    }

    // UI frames only replace the cached sample. The case needs a heartbeat even
    // when the tray has throttled collection or the temperature has not changed.
    public void Update(bool enabled, FluxSample? sample)
    {
        lock (_gate)
        {
            if (_closed) return;
            bool changed = enabled != _latest.Enabled;
            if (!changed && !enabled) return;
            bool resumed = _last is long previous && _clock.GetElapsedTime(previous).TotalSeconds > 12;
            bool lost = _latest.Sample.HasValue && !sample.HasValue;
            if (changed || resumed || lost) Interlocked.Increment(ref _generation);
            _last = _clock.GetTimestamp();
            _latest = new(_generation, enabled, enabled ? sample : null);
            if (changed)
                _timer.Change(enabled ? Period : Timeout.InfiniteTimeSpan, Period);
            if (changed || lost || resumed) _queue.Writer.TryWrite(_latest);
        }
    }

    private void Pulse()
    {
        lock (_gate)
        {
            if (!_closed && _latest.Enabled) _queue.Writer.TryWrite(_latest);
        }
    }

    private async Task Consume()
    {
        IFluxPort? port = null;
        int generation = -1;
        long? failure = null;
        bool stuck = false;
        void Release() { port?.Dispose(); port = null; }
        try
        {
            await foreach (var request in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (_closed) break;
                if (generation != request.Generation)
                {
                    Release();
                    generation = request.Generation;
                    failure = null;
                }
                if (!request.Enabled) { _status(FluxState.NotSupported, "꺼짐"); continue; }
                if (stuck) { _status(FluxState.Checking, "USB 응답 지연 · IRON 재시작 필요"); continue; }
                if (failure is long since && _clock.GetElapsedTime(since).TotalSeconds < 15) continue;
                try
                {
                    if (request.Sample is not { } sample || !sample.Current(_clock.GetUtcNow()))
                    {
                        Release();
                        _status(FluxState.Checking, "송신 보류 · CPU 또는 GPU 00 온도 확인 중");
                        continue;
                    }
                    if (_busy())
                    {
                        Release();
                        _status(FluxState.Conflict, "송신 보류 · iUnity 또는 다른 표시 앱 실행 중");
                        continue;
                    }
                    port ??= _open();
                    if (port is null)
                    {
                        failure = _clock.GetTimestamp();
                        _status(FluxState.Checking, "FLUX PRO 단일 장치 확인 실패 · 15초 후 재시도");
                        continue;
                    }
                    FluxPacket.Build(sample.Cpu, sample.Gpu).CopyTo(_report, 1);

                    if (_closed || generation != Volatile.Read(ref _generation)) continue;
                    if (!sample.Current(_clock.GetUtcNow())) { Release(); _status(FluxState.Checking, "송신 보류 · 오래된 온도"); continue; }
                    port.Send(_report);
                    failure = null;
                    _status(FluxState.Sending, $"송신 중 · CPU {sample.Cpu:0.0}°C / GPU 00 {sample.Gpu:0.0}°C");
                }
                catch (Exception ex)
                {
                    Release();
                    stuck = ex is TimeoutException;
                    failure = _clock.GetTimestamp();
                    _status(FluxState.Checking, stuck ? "USB 응답 지연 · IRON 재시작 필요" : "USB 접근 또는 송신 실패 · 15초 후 재시도");
                }
            }
        }
        finally { Release(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            _timer.Dispose();
            _queue.Writer.TryComplete();
        }
        _worker.Wait(1700);
    }
}
