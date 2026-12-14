using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Tests;

public sealed class MonitorSessionTests
{
    [Fact]
    public void TimelineUsesObservedSecondsAndPreservesGaps()
    {
        var clock = DateTimeOffset.UnixEpoch.AddMinutes(2);
        var history = new History();
        history.Add(clock.AddSeconds(-61), 450);
        history.Add(clock.AddSeconds(-60), 14.1);
        history.Add(clock.AddSeconds(-43), 0);
        history.Add(clock.AddSeconds(-2), null);
        history.Add(clock, 11.5);
        history.Add(clock.AddSeconds(1), 400);
        var visible = history.Observed(clock);
        Assert.Equal(61, visible.Length);
        Assert.Equal(14.1, visible[0]);
        Assert.Equal(0d, visible[17]);
        Assert.Null(visible[18]);
        Assert.Null(visible[59]);
        Assert.Equal(11.5, visible[60]);
        Assert.Equal(3, visible.Count(x => x.HasValue));
    }

    [Fact]
    public void ViewingHistoryDoesNotPersistCursorOrChangeTheActiveProcess()
    {
        var vm = new ShellViewModel(new MockTelemetryProvider(jitter: false), new TestScheduler(Rig.T0));
        vm.Tick();
        var selected = vm.Processes.Selected;
        var original = vm.CaptureSettings().LastTab;
        vm.IsTrend = true;
        Assert.Equal(original, vm.CaptureSettings().LastTab);
        Assert.Same(selected, vm.Processes.Selected);
        vm.SelectTabByPosition("1");
        Assert.False(vm.IsTrend);
        vm.IsTrend = true;
        vm.OpenDiagnostics();
        Assert.True(vm.IsSettings && vm.IsDiagnosticsExpanded && !vm.IsTrend);
    }

    [Fact]
    public void DisabledSourceIsNotAReadFailure()
    {
        var source = new RealTelemetrySource(now => new Stage2Frame
        {
            Timestamp = now, Phase = Stage2Phase.Ready, HardwareFresh = true, ProcessCountersFresh = true,
            Sources = [new("NVML (GPU)", SourceState.Live), new("WDDM 프로세스 GPU 메모리", SourceState.Live),
                new("HWiNFO REST", SourceState.Off)],
        });
        var vm = new ShellViewModel(new MockTelemetryProvider(), new TestScheduler(Rig.T0), source);
        vm.Tick();
        Assert.NotEqual(SourceState.Offline, vm.SignalState);
        Assert.Equal(SourceState.Live, vm.NvmlState);
        Assert.Equal(SourceState.Live, vm.WddmState);
        Assert.Contains(vm.Sources, row => row.Name == "HWiNFO REST" && row.StateText == "꺼짐");
    }
}
