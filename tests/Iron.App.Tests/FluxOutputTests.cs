using Iron.App.Hosting;
using Iron.App.Presentation;
using Iron.Stage2;
using System.Threading.Channels;

namespace Iron.App.Tests;

public sealed class FluxOutputTests
{
    private static readonly GpuReading Zero = new() { Index = 0, Name = "RTX 5080", TemperatureC = 34 };
    private static readonly GpuReading One = new() { Index = 1, Name = "RTX 5060 Ti", TemperatureC = 61 };
    private static TelemetryFrame Frame => new()
    {
        IsMock = false, Timestamp = Rig.T0, Cpu = new(null, 42.4, null, null), Gpus = [One, Zero]
    };

    [Fact]
    public void Case_switch_is_opt_in_and_independent()
    {
        var vm = Rig.Create(external: false).Vm;
        Assert.False(vm.FluxEnabled);
        vm.FluxEnabled = true;
        var settings = vm.CaptureSettings();
        Assert.True(settings.FluxEnabled);
        Assert.False(settings.ShowExternalDevices);
        var copy = Rig.Create().Vm;
        copy.ApplySettings(settings);
        Assert.True(copy.FluxEnabled);
        Assert.False(copy.FluxAvailable);
    }

    [Fact]
    public void Only_current_real_gpu_zero_and_valid_cpu_are_eligible()
    {
        Assert.Equal(new FluxSample(Rig.T0, 42.4, 34), FluxSample.From(Frame, SourceState.Live));
        Assert.Null(FluxSample.From(Frame, SourceState.Stale));
        Assert.Null(FluxSample.From(Frame, SourceState.Synthetic));
        Assert.Null(FluxSample.From(Frame with { IsMock = true }, SourceState.Live));
        Assert.Null(FluxSample.From(Frame with { Gpus = [One] }, SourceState.Live));
        Assert.Null(FluxSample.From(Frame with { Gpus = [Zero, Zero] }, SourceState.Live));
        Assert.Null(FluxSample.From(Frame with { Phase = SensorPhase.NoDevice }, SourceState.Live));
        foreach (var bad in new double?[] { null, 0, -1, 100, double.NaN, double.PositiveInfinity })
        {
            Assert.Null(FluxSample.From(Frame with { Cpu = Frame.Cpu with { TctlC = bad } }, SourceState.Live));
            Assert.Null(FluxSample.From(Frame with { Gpus = [Zero with { TemperatureC = bad }, One] }, SourceState.Live));
        }
    }

    private sealed class Clock : TimeProvider
    {
        private sealed class Timer(TimerCallback callback, object? state) : ITimer
        {
            public bool Active;
            public void Fire() { if (Active) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Active = dueTime != Timeout.InfiniteTimeSpan;
                if (Active)
                {
                    Assert.Equal(TimeSpan.FromSeconds(1), dueTime);
                    Assert.Equal(dueTime, period);
                }
                return true;
            }
            public void Dispose() => Active = false;
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
        private Timer? _timer;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => _timer = new Timer(callback, state);
        public void Pulse() => _timer!.Fire();
        public bool Active => _timer!.Active;
        public int Seconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Seconds * 1000L;
        public override DateTimeOffset GetUtcNow() => Rig.T0.AddSeconds(Seconds);
    }

    private sealed class Port : IFluxPort
    {
        public int Closed, Writes;
        public byte[]? Last;
        public Exception? Error;
        public void Send(byte[] report)
        {
            Writes++;
            if (Error != null) throw Error;
            Last = report.ToArray();
        }
        public void Dispose() => Closed++;
    }

    [Fact]
    public async Task Rate_limit_conflict_recovery_stale_and_disable_release_the_handle()
    {
        var notices = Channel.CreateUnbounded<string>();
        var clock = new Clock();
        var port = new Port();
        bool busy = false;
        int opens = 0;
        using var output = new FluxOutput((_, s) => notices.Writer.TryWrite(s), () => { opens++; return port; }, () => busy, clock);
        Task<string> Next() => notices.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        void Tick(int second, bool enabled = true)
        {
            clock.Seconds = second;
            output.Update(enabled, new(clock.GetUtcNow(), 42.4, 34));
        }
        Tick(0, false);
        Assert.Equal(0, opens);
        Tick(0);
        Assert.StartsWith("송신 중", await Next());
        Assert.True(IronFluxV1Packet.ValidReport(port.Last!));
        Assert.Equal(new byte[] { 4, 2, 4, 3, 4, 0 }, port.Last![6..12]);
        port.Last[12]++;
        Assert.False(IronFluxV1Packet.ValidReport(port.Last));
        Assert.True(clock.Active);
        for (int i = 1; i <= 2; i++)
        {
            clock.Seconds = i;
            clock.Pulse();
            Assert.StartsWith("송신 중", await Next());
        }
        Assert.Equal(3, port.Writes);
        busy = true;
        Tick(3);
        clock.Pulse();
        Assert.Contains("iUnity", await Next());
        Assert.Equal(3, port.Writes);
        Assert.Equal(1, port.Closed);
        busy = false;
        Tick(6);
        clock.Pulse();
        Assert.StartsWith("송신 중", await Next());

        clock.Seconds = 14;
        clock.Pulse();
        Assert.Contains("보류", await Next());
        Assert.Equal(2, port.Closed);
        Tick(15);
        clock.Pulse();
        Assert.StartsWith("송신 중", await Next());
        Tick(15, false);
        Assert.False(clock.Active);
        Assert.Equal("꺼짐", await Next());
        Assert.Equal(3, port.Closed);
        Assert.Equal(5, port.Writes);
    }

    [Fact]
    public async Task System_timer_repeats_a_single_sample_without_ui_frames()
    {
        var sent = Channel.CreateUnbounded<long>();
        var port = new Port();
        using var output = new FluxOutput((state, _) =>
        {
            if (state == FluxState.Sending) sent.Writer.TryWrite(Environment.TickCount64);
        }, () => port, () => false);
        output.Update(true, new(DateTimeOffset.UtcNow, 42, 34));
        Task<long> Next() => sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var first = await Next();
        await Next();
        var third = await Next();
        Assert.InRange(third - first, 1400L, 3500L);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_write_releases_port_and_unconfirmed_cancel_latches(bool stuck)
    {
        var notices = Channel.CreateUnbounded<string>();
        var clock = new Clock();
        var port = new Port { Error = stuck ? new TimeoutException() : new IOException() };
        using var output = new FluxOutput((_, s) => notices.Writer.TryWrite(s), () => port, () => false, clock);
        Task<string> Next() => notices.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        output.Update(true, new(Rig.T0, 42, 34));
        Assert.Contains("USB", await Next());
        Assert.Equal(1, port.Closed);
        port.Error = null;
        clock.Seconds = 3;
        output.Update(true, new(clock.GetUtcNow(), 42, 34));
        clock.Pulse();
        if (stuck) Assert.Contains("재시작", await Next());
        clock.Seconds = 15;
        output.Update(true, new(clock.GetUtcNow(), 42, 34));
        clock.Pulse();
        Assert.Contains(stuck ? "재시작" : "송신 중", await Next());
        Assert.Equal(stuck ? 1 : 2, port.Writes);
    }
}
