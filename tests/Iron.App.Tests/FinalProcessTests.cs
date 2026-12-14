using Iron.App.Presentation;

namespace Iron.App.Tests;

public class FinalProcessTests
{
    [Theory]
    [InlineData(295, 295, 743, false)]
    [InlineData(295, 295.57, 743, false)]
    [InlineData(295, 401, 743, true)]
    [InlineData(295, 284, 743, true)]
    [InlineData(849, 849, 743, true)]
    public void ProcessColumnsStayUnderTheirHeadersAndInsideTheViewport(double header, double cell, double viewport, bool shifted)
        => Assert.Equal(shifted, ProcessViewport.IsMisaligned(header, cell, viewport));

    [Theory]
    [InlineData(42, 84, false)]   // fully visible
    [InlineData(84, 126, false)]  // recycled beyond the bottom
    [InlineData(-42, 0, false)]   // recycled before the top
    [InlineData(42.1, 84.1, false)]
    [InlineData(44, 86, true)]
    [InlineData(-2, 40, true)]
    [InlineData(-10, 90, true)]
    public void ProcessRowsAreCheckedAtBothVisibleEdges(double top, double bottom, bool partial)
        => Assert.Equal(partial, ProcessViewport.IsPartial(top, bottom, 0, 84));

    private const string A = "RTX 5080";
    private const string B = "RTX 5060 Ti";
    private static readonly AdapterUsage Other = new(B, 22, 1.26, .06, 89, "Compute_1");
    private static readonly ProcessReading Server = new(18420, "basalt-server.exe", A, 11.86, .18, 11, "Compute_0", "",
        AdapterLuid: 11, StartTicks: 2, OtherAdapters: [Other]);
    private static readonly ProcessReading Worker = new(18421, "worker.exe", B, 6.84, .09, 51, "Compute_0", "",
        AdapterLuid: 22, StartTicks: 3);

    [Fact]
    public void ThirdWddmAdapterKeepsTheTwoIdentifiedGpuColumnsAndSortsSeparately()
    {
        var list = Create();
        var extra = new ProcessReading(103, "desktop.exe", "Integrated", 0.2, 0.3, 42, "3D", "", AdapterLuid: 104);
        var sw = new ProcessReading(104, "fallback.exe", "Basic Render", 0.4, 0.6, 0, "", "", true, 105);
        list.Apply([Server, Worker, extra, sw], SensorPhase.Ready);
        Assert.Equal([0, 1, 4], list.Columns);
        Assert.Equal("W0", ProcessListViewModel.ColumnLabel(4));
        list.SortBy(ProcessField.Dedicated, 4);
        Assert.Equal(103, list.Rows[0].Pid);
        Assert.Equal("0.20", list.Rows[0].Cells[2].Dedicated);
        Assert.Null(list.Rows[0].Cells[2].Fraction);
        Assert.Equal(Fmt.Missing, list.Rows[0].Cells[1].Dedicated);
        list.ShowSoftwareAdapter = true;
        Assert.Equal([0, 1, 4, 8], list.Columns);
        Assert.Equal("0.40", list.Rows.Single(r => r.Pid == 104).Cells[3].Dedicated);
        Assert.Equal("1.26", list.Rows.Single(r => r.Pid == 18420).Cells[1].Dedicated);
    }

    [Fact]
    public void HybridTrayJumpSelectsDiscreteEngineEvenIfIntegratedAllocationIsLarger()
    {
        var list = new ProcessListViewModel();
        list.SetGpus([A], [16]);
        var app = new ProcessReading(104, "hybrid.exe", "Integrated", 3, 0.7, 72, "3D", "", AdapterLuid: 103,
            StartTicks: 70, OtherAdapters: [new(A, 11, 1.2, .1, 16, "Compute_0")]);
        list.Apply([app], SensorPhase.Ready);
        Assert.Equal([ProcessListViewModel.All, A], list.Filters);
        Assert.Equal([0, 4], list.Columns);
        Assert.True(list.TryJump(A, app.Instance));
        Assert.Equal(A, list.Filter);
        Assert.Equal("Compute_0", list.Selected!.Engine);
        Assert.Equal(1.2, list.Selected.Reading.DedicatedGb);
        Assert.Equal(11, list.Selected.Reading.AdapterLuid);
        list.Apply([Server with { OtherAdapters = null }], SensorPhase.Ready);
        Assert.False(list.ShowGpuFilters);
        Assert.Equal(ProcessListViewModel.All, list.Filter);
        Assert.Null(list.Selected);
    }

    private static ProcessListViewModel Create()
    {
        var list = new ProcessListViewModel();
        list.SetGpus([A, B], [16, 8]);
        list.Apply([Worker, Server], SensorPhase.Ready);
        return list;
    }

    [Fact]
    public void SameInstanceUsesItsOwnAdapterForMemoryRailsAndPeak()
    {
        var list = Create();
        Assert.Equal([0, 1], list.Columns);
        var selected = list.Selected!;
        Assert.Equal(Server.Instance, selected.Instance);
        Assert.Equal("0·1", selected.DeviceIds);
        Assert.Equal(["11.86", "1.26"], selected.Cells.Select(c => c.Dedicated));
        Assert.Equal(["0.18", "0.06"], selected.Cells.Select(c => c.Shared));
        Assert.Equal(11.86 / 16, selected.Cells[0].Fraction);
        Assert.Equal(1.26 / 8, selected.Cells[1].Fraction);
        Assert.Equal("89%", selected.Peak);
        Assert.Equal("11%", selected.Details[0].Load);
        Assert.Equal(Other, list.SelectedOn(B));
        list.Filter = A;
        Assert.Equal("11%", selected.Peak);
        Assert.Equal(2, selected.Details.Length);
        Assert.Equal(Other, list.SelectedOn(B));
        Assert.Same(selected, list.Selected);
    }

    [Fact]
    public void PerAdapterSortKeepsMissingAfterZeroAndPreservesSelection()
    {
        var list = Create();
        var noUsage = Server with { Pid = 101, OtherAdapters = null };
        var missing = Worker with { Pid = 102, DedicatedGb = null };
        var idle = Worker with { Pid = 103, DedicatedGb = 0, UtilizationPercent = 0 };
        list.Apply([Worker, Server, noUsage, missing, idle], SensorPhase.Ready);
        var before = list.Selected!;
        list.SortBy(ProcessField.Dedicated, 1);
        Assert.Equal([18421, 18420, 103, 101, 102], list.Rows.Select(r => r.Pid));
        Assert.Equal(Fmt.Missing, list.Rows[3].Cells[1].Dedicated);
        Assert.Equal(Fmt.Unknown, list.Rows[4].Cells[1].Dedicated);
        list.SortBy(ProcessField.Dedicated, 1);
        Assert.Equal([103, 18420, 18421, 101, 102], list.Rows.Select(r => r.Pid));
        Assert.Equal("0%", list.Rows[0].Peak);
        Assert.Same(before, list.Selected);
        list.SortBy(ProcessField.Shared, 0);
        Assert.Equal(101, list.Rows[0].Pid);
        list.SortBy(ProcessField.Load);
        Assert.Equal("89%", list.Rows[0].Peak);
        list.SortBy(ProcessField.Pid);
        Assert.Equal([101, 102, 103, 18420, 18421], list.Rows.Select(r => r.Pid));
    }

    [Fact]
    public void SearchingAndFilteringNeverChangeTheTrayLeaderForAnotherGpu()
    {
        var list = Create();
        list.Search = "worker";
        Assert.Equal(Worker.Instance, list.Selected!.Instance);
        Assert.Equal(Server.Instance, list.LeaderOn(A)!.Instance);
        list.Filter = A;
        Assert.Empty(list.Rows);
        Assert.False(list.HasSelection);
        Assert.Null(list.SelectedOn(A));
        Assert.Equal(Worker.Instance, list.LeaderOn(B)!.Instance);
        list.Apply([Server], SensorPhase.Ready);
        var secondary = list.LeaderOn(B)!;
        Assert.Equal(Other, secondary.Shown);
        Assert.Equal(Server.Instance, secondary.Instance);
        Assert.True(list.TryJump(B, Server.Instance));
        Assert.Equal("", list.Search);
        Assert.Equal(B, list.Filter);
        Assert.Equal(Server.Instance, list.Selected!.Instance);
        Assert.Equal(Other, list.Selected.Reading.Shown);
        Assert.True(list.DetailOpen);
    }

    [Fact]
    public void ReusedPidRejectedByTrayDoesNotBecomeSelectedOnNextSample()
    {
        var list = Create();
        var replacement = Server with { StartTicks = Server.StartTicks + 1 };
        list.Apply([Worker, replacement], SensorPhase.Ready);
        Assert.False(list.TryJump(A, Server.Instance));
        list.Apply([Worker, replacement], SensorPhase.Ready);
        Assert.False(list.HasSelection);
        Assert.Contains(Server.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture), list.JumpMessage, StringComparison.Ordinal);
        list.ListSelection = list.Rows[0];
        Assert.Equal("", list.JumpMessage);
        Assert.Equal(replacement.Instance, list.Selected!.Instance);
        list.RejectJump("GPU 연결 끊김");
        list.Search = "work";
        Assert.Equal("", list.JumpMessage);
        Assert.Equal(Worker.Instance, list.Selected!.Instance);
    }

    [Fact]
    public void TrayTargetDoesNotFollowANewProcessOrAdapterOrDisappearIntoAnAutomaticSelection()
    {
        var list = Create();
        Assert.True(list.TryJump(B, Server.Instance));
        list.Apply([Worker, Server], SensorPhase.Ready);
        Assert.Equal(Server.Instance, list.Selected!.Instance);
        list.Apply([Worker, Server with { StartTicks = 100 }], SensorPhase.Ready);
        Assert.Null(list.Selected);
        Assert.NotEmpty(list.JumpMessage);
        list.Apply([Worker], SensorPhase.Ready);
        Assert.Null(list.Selected);
        Assert.True(list.TryJump(B, Worker.Instance));
        list.Apply([Worker with { AdapterLuid = 99 }], SensorPhase.Ready);
        Assert.Null(list.Selected);
        Assert.NotEmpty(list.JumpMessage);
        list.Apply([Worker, Server], SensorPhase.Ready);
        Assert.True(list.TryJump(B, Worker.Instance));
        list.SetGpus([A], [16]);
        Assert.Null(list.Selected);
        Assert.NotEmpty(list.JumpMessage);
        list.SetGpus([A, B], [16, 8]);
        Assert.True(list.TryJump(A, Server.Instance));
        list.Filter = ProcessListViewModel.All;
        list.Selected = list.Rows.Single(r => r.Instance == Worker.Instance);
        list.Apply([Worker], SensorPhase.Ready);
        Assert.Equal(Worker.Instance, list.Selected!.Instance);
        Assert.Empty(list.JumpMessage);
    }

    [Fact]
    public void StaleWddmDropsBothRankingAndSelectedAllocationWhileNvmlLossDoesNot()
    {
        var list = Create();
        list.Apply([Server], SensorPhase.NoDevice, countersFresh: true);
        Assert.NotNull(list.SelectedOn(B));
        list.Apply([Server], SensorPhase.Ready, "WDDM 지연", countersFresh: false);
        Assert.Empty(list.Rows);
        Assert.Empty(list.SelectedHistory);
        Assert.Equal("WDDM 지연", list.ListMessage);
        Assert.Null(list.LeaderOn(A));
        Assert.Null(list.SelectedOn(B));
        Assert.False(list.TryJump(A, Server.Instance));
    }

    [Fact]
    public void NonFreshStage2FrameNeverRestoresAnExpiredPidFromThePayload()
    {
        var frame = new Stage2.Stage2Frame
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            Phase = Stage2.Stage2Phase.Ready,
            Processes = [new Stage2.Stage2Process(100, "python.exe", A, 6, 0, 40, "Compute", "", false, null)],
        };
        var vm = new ShellViewModel(new MockTelemetryProvider(jitter: false), new TestScheduler(Rig.T0), new RealTelemetrySource(_ => frame));
        vm.Tick();
        Assert.False(frame.ProcessCountersFresh);
        Assert.Empty(vm.Processes.Rows);
        Assert.Null(vm.Processes.Selected);
        Assert.Null(vm.Processes.LeaderOn(A));
    }

    [Fact]
    public void DuplicateNvmlOrWddmNamesLeaveIndividualLuidReadingsUnassigned()
    {
        var list = Create();
        list.SetGpus([A, A], [16, 16]);
        Assert.False(list.CanMap(A));
        Assert.False(list.TryJump(A, Server.Instance));
        Assert.Null(list.LeaderOn(A));
        list.SetGpus([A, B], [16, 16]);
        list.Apply([Server with { OtherAdapters = [Other with { Adapter = A }] }], SensorPhase.Ready);
        Assert.False(list.CanMap(A));
        Assert.Null(list.SelectedOn(A));
        Assert.Null(list.LeaderOn(A));
        var details = Assert.Single(list.Rows).Details;
        Assert.Equal(2, details.Length);
        Assert.NotEqual(details[0].Label, details[1].Label);
        Assert.All(details, cell => Assert.Null(cell.Fraction));
    }

    [Fact]
    public void UnknownOrInvalidCapacityIsNeverGuessedAndRowsAreReused()
    {
        var list = Create();
        var before = list.Selected!;
        var cells = before.Cells;
        list.SetGpus([A, B], [null, 0]);
        Assert.Same(before, list.Selected);
        Assert.Same(cells, list.Selected!.Cells);
        Assert.All(cells, c => Assert.Null(c.Fraction));
        list.SetGpus([A, B], [1, 8]);
        Assert.Null(cells[0].Fraction);
        Assert.Equal(1.26 / 8, cells[1].Fraction);
        Assert.Equal("11.86", cells[0].Dedicated);
        list.Apply([Server, Worker with { DedicatedGb = 14 }], SensorPhase.Ready);
        Assert.Same(before, list.Rows[1]);
        Assert.Same(cells, list.Selected.Cells);
    }
}
