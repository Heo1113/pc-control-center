using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Tests;

public sealed class DimmTests
{
    [Fact]
    public void ExplicitModeOnlyForRealIsolatedReaders()
    {
        Assert.Equal(0, AppOptions.Parse(["--cpu-pawnio"]).RamDimms);
        var options = AppOptions.Parse(["--ram-pawnio", "4"]);
        Assert.Empty(options.Errors);
        Assert.Equal(4, options.RamDimms);
        Assert.True(options.CpuPawnIo);
        Assert.False(options.ExternalDevicesOverride);
        Assert.Equal("off", options.HwInfoUrl);
        Assert.NotEmpty(AppOptions.Parse(["--ram-pawnio", "4", "--source", "mock"]).Errors);
        Assert.NotEmpty(AppOptions.Parse(["--ram-pawnio", "4", "--external-devices", "on"]).Errors);
        Assert.NotEmpty(AppOptions.Parse(["--ram-pawnio", "5"]).Errors);
        Assert.NotEmpty(AppOptions.Parse(["--ram-pawnio", "0"]).Errors);
    }

    [Fact]
    public void OnlyLiveChannelAtExpectedIndex()
    {
        Assert.True(DimmSample.Match(2, "/memory/dimm/2/temperature/0", "DIMM #2"));
        Assert.False(DimmSample.Match(2, "/memory/dimm/2/temperature/5", "Thermal Sensor Critical High Limit"));
        Assert.False(DimmSample.Match(2, "/memory/dimm/2/temperature/0", "DIMM #3"));
        Assert.False(DimmSample.Match(2, "/memory/dimm/1/temperature/0", "DIMM #2"));
    }

    [Fact]
    public void StatisticsOnFourChannelsAndClock()
    {
        var sample = new DimmSample(1, [26.25,26.25,26,24.75]);
        Assert.Equal(SourceState.Live, sample.Status.State);
        Assert.Contains("4/4", sample.Detail);
        Assert.Contains("26.25", sample.Detail);
        Assert.Contains("25.81", sample.Detail);
        Assert.Contains("1.50", sample.Detail);
        Assert.Same(sample, sample.Fresh(TimeSpan.FromSeconds(15), false));
        var stale = sample.Fresh(TimeSpan.FromSeconds(16), false);
        Assert.Equal(SourceState.Stale, stale.Status.State);
        Assert.All(stale.Values, v => Assert.Null(v));
        Assert.Same(sample, sample.Fresh(TimeSpan.FromSeconds(45), true));
        Assert.Equal(SourceState.Stale, sample.Fresh(TimeSpan.FromSeconds(46), true).Status.State);
    }

    [Fact]
    public void NoSubstitutionAndNoCarryOver()
    {
        var sample = new DimmSample(1, [26, null, 0, double.NaN]);
        Assert.Equal(SourceState.Partial, sample.Status.State);
        Assert.Contains("1/4",sample.Summary);
        Assert.Contains("N/A",sample.Detail);
        var empty = new DimmSample(2, [null, 0, double.PositiveInfinity, -2]);
        Assert.Equal(SourceState.Unavailable, empty.Status.State);
        Assert.DoesNotContain("0°C", empty.Detail);
    }

    [Fact]
    public void HistoryAndStatusComeFromOneSnapshot()
    {
        var clock = new TestScheduler(Rig.T0);
        var sample = new DimmSample(1, [26,27,28,29]);
        int reads = 0;
        var source = new RealTelemetrySource(time => new Stage2Frame
        {
            Timestamp = time, Phase = Stage2Phase.Ready, Cpu = new(3,43,null,null), RamTotalGb = 128,
        }) { ReadDimms = () => { reads++; return sample; } };
        var vm = new ShellViewModel(new MockTelemetryProvider(jitter: false), clock, source);
        var before = reads;
        vm.Tick();
        Assert.Equal(before+1,reads);
        Assert.Equal(128,vm.Latest!.Ram.TotalGb);
        Assert.Equal(29,vm.DimmHeat[3].Observed(clock.Now)[60]);
        Assert.Equal(43,vm.CpuHeat.Observed(clock.Now)[60]);
        Assert.Contains("DIMM 03",vm.Ram.ToolTip);
        clock.Advance(TimeSpan.FromSeconds(5));
        sample = new DimmSample(2,[26,27,28,null]);
        vm.Tick();
        Assert.Equal(SourceState.Partial, source.Sources.Last().State);
        var trace = vm.DimmHeat[3].Observed(clock.Now);
        Assert.Equal(29,trace[55]);
        Assert.Null(trace[60]);
    }
}
