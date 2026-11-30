using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Tests;

/// <summary>Regression tests for the Windows audit findings (IRON-xx) on the window logic.</summary>
public class AuditFixTests
{
    private static Stage2Frame Frame(long wireViewSequence = 1, double p1 = 8, int gpus = 2) => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        Phase = Stage2Phase.Ready,
        Gpus = [.. Enumerable.Range(0, gpus).Select(i => new Stage2Gpu(i, i == 0 ? "RTX 5080" : i == 1 ? "RTX 5060 Ti" : "RTX 4060", 50, 100 - 20 * i, 10, 1, 16, 1000))],
        Cpu = new Stage2Cpu(10, 60, null, null),
        RamUsedGb = 10,
        RamTotalGb = 64,
        WireView = new Stage2WireView(true, 300, 12, null, null, [p1, 4, 4, 4, 4, 4], "COMPLETE", wireViewSequence),
        Sources = [],
    };

    private static ShellViewModel Real(Func<Stage2Frame> frame) =>
        new(new MockTelemetryProvider(jitter: false), new TestScheduler(Rig.T0), new RealTelemetrySource(_ => frame()));

    [Fact]
    public void Iron02_SameMeasurementShownAgainNeverConfirmsThePinWarning()
    {
        var frame = Frame(wireViewSequence: 7); // one HWiNFO measurement with P1 = 8 A
        var vm = Real(() => frame);
        for (var i = 0; i < 5; i++)
        {
            vm.Tick(); // UI timer faster than HWiNFO: the same measurement again
            Assert.False(vm.WireView.PinAlert);
        }

        Assert.Equal("주의 기준 초과 확인 중 1/3", vm.WireView.ConfirmText);
    }

    [Fact]
    public void Iron02_ThreeDistinctMeasurementsConfirmIt()
    {
        long seq = 1;
        var vm = Real(() => Frame(seq));
        var states = new List<bool>();
        foreach (var s in new long[] { 1, 1, 2, 2, 3 })
        {
            seq = s;
            vm.Tick();
            states.Add(vm.WireView.PinAlert);
        }

        Assert.Equal([false, false, false, false, true], states);
    }

    [Fact]
    public void Iron02_MissingOrNormalMeasurementResetsTheCount()
    {
        long seq = 1;
        var normal = false;
        var connected = true;
        var vm = Real(() => connected ? Frame(seq, normal ? 4 : 8) : Frame(seq) with { WireView = Stage2WireView.None });
        vm.Tick();
        seq = 2;
        vm.Tick();
        Assert.Equal("주의 기준 초과 확인 중 2/3", vm.WireView.ConfirmText);
        connected = false; // HWiNFO stale/offline: no WireView reading
        vm.Tick();
        Assert.Equal("", vm.WireView.ConfirmText);
        connected = true;
        seq = 3;
        vm.Tick();
        seq = 4;
        normal = true;
        vm.Tick();
        Assert.Equal("", vm.WireView.ConfirmText);
        Assert.False(vm.WireView.PinAlert);
    }

    [Fact]
    public void Iron02_GpuTemperatureWarningStaysIndependent()
    {
        var vm = Real(() => Frame(1) with { Gpus = [new Stage2Gpu(0, "RTX 5080", 80, 300, 99, 15, 16, 2800)] });
        vm.Tick();
        Assert.True(vm.Gpus[0].IsHot); // GPU temperature: one reading is enough, WireView rule untouched
        Assert.False(vm.WireView.PinAlert);
    }
}
