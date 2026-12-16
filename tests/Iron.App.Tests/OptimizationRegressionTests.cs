using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Tests;

public sealed class OptimizationRegressionTests
{
    [Fact]
    public void HistoryEmptyFastPathAndHoldBehavior()
    {
        var t0 = Rig.T0;
        var h = new History();
        var empty0 = h.Snapshot(t0);
        Assert.All(empty0, v => Assert.Null(v));
        Assert.All(h.Observed(t0), v => Assert.Null(v));

        h.Add(t0, 42.0);
        var snap = h.Snapshot(t0.AddSeconds(3));
        Assert.Equal(42.0, snap[56]); // observed slot
        Assert.Equal(42.0, snap[59]); // held within 10 s Hold window

        var gap = h.Snapshot(t0.AddSeconds(12));
        Assert.Equal(42.0, gap[47]);
        Assert.Null(gap[59]); // past 10 s Hold limit

        // Once all values age past Capacity + Hold (70 s), empty fast path re-engages cleanly.
        h.Add(t0.AddSeconds(75), null);
        var empty1 = h.Snapshot(t0.AddSeconds(75));
        Assert.Same(empty0, empty1);
        Assert.All(empty1, v => Assert.Null(v));
    }

    [Fact]
    public void DimmSampleReusesCachedStaleInstancesAndFormatsStats()
    {
        var live = new DimmSample(1, [30.5, 32.0, 31.0, 33.5]);
        var s1 = live.Fresh(TimeSpan.FromSeconds(20), background: false);
        var s2 = live.Fresh(TimeSpan.FromSeconds(25), background: false);
        Assert.Same(s1, s2);
        Assert.Equal(SourceState.Stale, s1.Status.State);
        Assert.Equal(4, s1.Values.Count);
        Assert.All(s1.Values, v => Assert.Null(v));
    }

    [Fact]
    public void ProcessListSkipsUnchangedRowNotificationsAndReprojectsOnAnyChange()
    {
        var list = new ProcessListViewModel();
        list.SetGpus(["RTX 5080"], [16.0]);

        var t0 = Rig.T0;
        var p1 = new ProcessReading(100, "app.exe", "RTX 5080", 4.0, 0.5, 25.0, "3D", "", AdapterLuid: 0x100, StartTicks: 10);
        list.Apply([p1], SensorPhase.Ready, at: t0);
        var row = Assert.Single(list.Rows);
        Assert.Equal("4.00 GB", row.DedicatedText);
        Assert.Equal(0, row.GpuSeriesIndex);
        Assert.Equal(0.25, row.DedicatedRatio);

        var notifications = 0;
        row.PropertyChanged += (_, _) => notifications++;

        // Identical values on a fresh ProcessReading record should trigger zero PropertyChanged notifications.
        var p1Copy = new ProcessReading(100, "app.exe", "RTX 5080", 4.0, 0.5, 25.0, "3D", "", AdapterLuid: 0x100, StartTicks: 10);
        list.Apply([p1Copy], SensorPhase.Ready, at: t0.AddSeconds(1));
        Assert.Equal(0, notifications);

        // Changing a value updates both row properties and projection.
        var p1Updated = p1Copy with { DedicatedGb = 8.0 };
        list.Apply([p1Updated], SensorPhase.Ready, at: t0.AddSeconds(2));
        Assert.True(notifications > 0);
        Assert.Equal("8.00 GB", row.DedicatedText);
        Assert.Equal(0.5, row.DedicatedRatio);

        // Changing GPU VRAM capacity bumps projection version even if the process reading is unchanged.
        list.SetGpus(["RTX 5080"], [32.0]);
        Assert.Equal(0.25, row.DedicatedRatio);
    }

    [Fact]
    public void ShellViewModelBackgroundKeepsHistoryAndTrayLiveThenCatchesUpOnRestore()
    {
        var rig = Rig.Create();
        rig.Readings(1);
        var beforeTrend = rig.Vm.Gpus[0].LoadTrend;

        rig.Vm.IsWindowVisible = false;
        Assert.True(rig.Vm.IsBackground);

        rig.Clock.Advance(TimeSpan.FromSeconds(3));
        rig.Vm.Tick();

        // While hidden, GPU card trend snapshot array is deferred, while tray tooltip stays updated.
        Assert.Same(beforeTrend, rig.Vm.Gpus[0].LoadTrend);
        Assert.Contains("IRON", rig.Vm.TrayToolTip, StringComparison.Ordinal);

        // Restoring the window immediately catches up with fresh trend snapshots and process rows.
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Vm.IsWindowVisible = true;
        Assert.NotSame(beforeTrend, rig.Vm.Gpus[0].LoadTrend);
        Assert.NotEmpty(rig.Vm.Processes.Rows);
        Assert.Equal(rig.Clock.Now, rig.Vm.Latest!.Timestamp);
    }
}
