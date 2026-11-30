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

    [Fact]
    public void Iron04_UnreadWddmValuesShowAsMissingAndSortLast()
    {
        var list = new ProcessListViewModel();
        list.Apply(
        [
            new ProcessReading(1, "a.exe", "RTX 5080", null, 0.1, null, "", ""),
            new ProcessReading(2, "b.exe", "RTX 5080", 0.5, 0, 0, "", ""),
        ], SensorPhase.Ready);
        Assert.Equal(["b.exe", "a.exe"], list.Rows.Select(r => r.Name)); // unknown memory is not "largest" nor 0
        var a = list.Rows.Single(r => r.Pid == 1);
        Assert.Equal(Fmt.Missing, a.DedicatedText);
        Assert.Equal(Fmt.Missing, a.UtilizationText);
        Assert.Equal("0.10 GB", a.SharedText);
        Assert.Equal("0%", list.Rows.Single(r => r.Pid == 2).UtilizationText); // read and idle: a real 0
    }

    [Fact]
    public void Iron05_RealDataHasNoMockUsbHandoverAndSaysWhereValuesComeFrom()
    {
        var frame = Frame() with { WireView = Stage2WireView.None, Devices = new Stage2Devices(FluxUsbPresent: true, WireViewUsbPresent: true) };
        var vm = Real(() => frame);
        vm.Tick();
        Assert.False(vm.ToggleUsbCommand.CanExecute(null)); // the button and F9 are off: IRON never opens the WireView port
        Assert.Equal(PortState.Active, vm.WireView.Port);
        Assert.Equal("출처: HWiNFO REST", vm.WireViewSourceText);
        Assert.Equal(ShellViewModel.RealUsbToolTip, vm.UsbToolTipOverview);
        Assert.Equal("USB 장치 감지됨 · HWiNFO 값 없음", vm.WireView.StateText);
        Assert.Equal(FluxState.NotSupported, vm.Flux.State);
        Assert.Equal("Antec FLUX PRO · USB 장치 감지됨 — 온도 송신은 지원하지 않음 (별도 개발 단계)", vm.Flux.BarText);
        Assert.DoesNotContain("찾지 못함", vm.Flux.BarText, StringComparison.Ordinal);

        frame = frame with { Devices = new Stage2Devices(false, false) };
        vm.Tick();
        Assert.Equal("미연결 · USB 장치 없음", vm.WireView.StateText);
        Assert.StartsWith("Antec FLUX PRO · USB 장치 없음", vm.Flux.BarText, StringComparison.Ordinal);
        frame = frame with { Devices = null };
        vm.Tick();
        Assert.StartsWith("Antec FLUX PRO · 장치 상태 미확인", vm.Flux.BarText, StringComparison.Ordinal);
    }

    [Fact]
    public void Iron05_MockKeepsItsSimulatedHandover()
    {
        var vm = new ShellViewModel(new MockTelemetryProvider(jitter: false), new TestScheduler(Rig.T0));
        vm.Tick();
        Assert.True(vm.ToggleUsbCommand.CanExecute(null));
        Assert.Equal("출처: WIREVIEW USB", vm.WireViewSourceText);
        vm.ToggleUsbCommand.Execute(null);
        Assert.Equal(PortState.Releasing, vm.WireView.Port);
    }

    [Fact]
    public void Iron06_NamesAndFiltersComeFromTheReading()
    {
        var frame = Frame(gpus: 3) with { Cpu = new Stage2Cpu(10, 60, null, null, "9950X3D", 88) };
        var vm = Real(() => frame);
        vm.Tick();
        Assert.Equal("CPU (9950X3D)", vm.Cpu.Label);
        Assert.Equal("60°C · 88W", vm.Cpu.Sub); // package power from HWiNFO (IRON-10)
        Assert.Equal("RTX 5080", vm.GpuLabel0);
        Assert.Equal("RTX 5060 Ti", vm.GpuLabel1);
        Assert.Contains("4060 50°C", vm.TrayToolTip, StringComparison.Ordinal); // every GPU of the reading, not two fixed names
        Assert.Equal(["전체", "RTX 5080", "RTX 5060 Ti"], vm.Processes.Filters);

        frame = Frame(gpus: 1) with { Gpus = [new Stage2Gpu(0, "RTX 4090", 50, 300, 10, 1, 24, 1000)] };
        vm.Tick();
        Assert.Equal("RTX 4090", vm.Processes.GpuFilter1.Value);
        Assert.Equal("4090", vm.Processes.GpuFilter1.Short);
        Assert.False(vm.Processes.GpuFilter2.IsAvailable); // one GPU: the second button is hidden
        Assert.Equal(["전체", "RTX 4090"], vm.Processes.Filters);
        Assert.Equal("GPU 없음", vm.GpuLabel1);
        Assert.Equal(Fmt.Missing, vm.Gpus[1].TemperatureText); // a GPU gone since: its card keeps its name, not its values

        var single = Real(() => Frame(gpus: 1));
        single.Tick();
        Assert.Equal("감지된 GPU 없음", single.Gpus[1].Name); // a PC with one GPU: the second card says so
    }

    [Fact]
    public void Iron06_BoardMeterScalesByPowerLimitsOrShowsNone()
    {
        var withLimits = Frame() with { Gpus = [new Stage2Gpu(0, "RTX 5080", 50, 180, 10, 1, 16, 1000, 360), new Stage2Gpu(1, "RTX 5060 Ti", 40, 60, 5, 1, 16, 900, 180)] };
        var vm = Real(() => withLimits);
        vm.Tick();
        Assert.Equal(240.0 / 540, vm.Board.Ratio!.Value, 3);
        Assert.Equal("NVML 보드 전력 합계 (RTX 5080 + RTX 5060 Ti)", vm.Board.ToolTip);
        var noLimits = Frame();
        vm = Real(() => noLimits);
        vm.Tick();
        Assert.Equal("180 W", vm.Board.Value);
        Assert.Null(vm.Board.Ratio); // no assumed 540 W scale for real cards
    }

    [Fact]
    public void Iron07_HistoryIsTheLastSixtySecondsWhateverTheRefresh()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var fast = new History();
        for (var i = 0; i < 240; i++)
        {
            fast.Add(t0.AddMilliseconds(500 * i), i); // 500 ms for 120 s
        }

        var now = t0.AddMilliseconds(500 * 239);
        var s = fast.Snapshot(now);
        Assert.Equal(60, s.Length);
        Assert.All(s, v => Assert.NotNull(v));
        Assert.Equal(239, s[^1]);
        Assert.Equal(121, s[0]); // 59 s before the last sample (not 30 s)

        var slow = new History();
        for (var i = 0; i < 30; i++)
        {
            slow.Add(t0.AddSeconds(5 * i), i); // 5 s for 150 s
        }

        now = t0.AddSeconds(5 * 29);
        s = slow.Snapshot(now);
        Assert.Equal(29, s[^1]);
        Assert.Equal(17, s[0]); // 60 s back is sample 17 (85 s) held: the chart spans 60 s, not 300 s
        Assert.Equal(28, s[^2]); // a value held until the next one

        var gap = new History();
        gap.Add(t0, 1);
        gap.Add(t0.AddSeconds(30), null); // a reading without a value
        gap.Add(t0.AddSeconds(45), 3);
        s = gap.Snapshot(t0.AddSeconds(45));
        Assert.Equal(3, s[^1]);
        Assert.Null(s[^5]); // 41 s: more than 10 s after the value-less reading at 30 s ... and no invented line
        Assert.Null(s[^16]); // 30 s: the reading without a value stays empty
        Assert.Equal(1, s[^45]); // 1 s: held from 0 s
        Assert.Null(s[^30]); // 16 s: more than 10 s after the last value
    }

    [Fact]
    public void Iron07_TheIntervalSettingIsTheScreenRefresh()
    {
        var vm = new ShellViewModel(new MockTelemetryProvider(jitter: false), new TestScheduler(Rig.T0));
        Assert.Equal("화면 갱신 주기", vm.IntervalMs.Label);
    }

    [Fact]
    public void Iron10_NoNvmlMinusWireViewWithoutKnowingTheCard()
    {
        var vm = Real(() => Frame(p1: 4));
        vm.Tick();
        Assert.True(vm.WireView.IsReading);
        Assert.Equal(Fmt.Missing, vm.SlotDeltaText);
        Assert.Equal(Fmt.Missing, vm.NvmlBoardText);
        Assert.Equal("보드 전력 (연결 GPU 미확인)", vm.AttachedBoardLabel);
        Assert.Equal("WireView Pro II · 연결 GPU 미확인", vm.WireViewTitle);

        var mock = new ShellViewModel(new MockTelemetryProvider(jitter: false), new TestScheduler(Rig.T0));
        mock.Tick();
        Assert.NotEqual(Fmt.Missing, mock.SlotDeltaText); // the mock declares its WireView on the RTX 5080
        Assert.Equal("RTX 5080 보드 전력", mock.AttachedBoardLabel);
    }

    [Fact]
    public void IdentityOfAnotherProcessInstanceIsNotShown()
    {
        var started = new DateTimeOffset(2026, 11, 30, 1, 0, 0, TimeSpan.Zero);
        var earlier = new Iron.ProcessIdentity.ProcessIdentityInfo
        {
            Key = new Iron.ProcessIdentity.ProcessKey(100, started.AddMinutes(-3).ToFileTime()),
            ImageName = "python.exe",
            Source = Iron.ProcessIdentity.IdentitySource.Native,
            Title = new Iron.ProcessIdentity.IdentityText("Python", Iron.ProcessIdentity.IdentityConfidence.Confirmed, "t"),
        };
        var provider = new RealProcessIdentityProvider(_ => earlier);
        var reused = provider.Identify(new ProcessReading(100, "node.exe", "RTX 5080", 1, 0, 0, "", "", StartTicks: started.UtcTicks));
        Assert.Equal("node.exe", reused.Name);
        Assert.Contains("식별 중", reused.Text, StringComparison.Ordinal);
        var same = provider.Identify(new ProcessReading(100, "python.exe", "RTX 5080", 1, 0, 0, "", "", StartTicks: started.AddMinutes(-3).UtcTicks));
        Assert.Equal("Python", same.Name);
    }
}
