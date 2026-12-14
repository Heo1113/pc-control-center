using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Tests;

public sealed class FinalInstrumentTests
{
    [Fact]
    public void GaugeUsesRealCapacityAndPartialSegment()
    {
        var scale = new MemoryScale(14.6, 15.9);
        Assert.Equal(1.3, scale.Free!.Value, 8);
        Assert.Equal("4", scale.Tick(1).Label);
        Assert.Equal(4 / 15.9, scale.Tick(1).Position, 8);
        Assert.Equal("15.9 GB", scale.Tick(4).Label);
        Assert.Equal(1d, scale.Tick(4).Position);
        var ratio = scale.Ratio!.Value;
        Assert.Equal(1, MemoryScale.Fraction(ratio, 28, 32));
        Assert.InRange(MemoryScale.Fraction(ratio, 29, 32), .38, .39);
        Assert.Equal(0, MemoryScale.Fraction(ratio, 30, 32));
        Assert.Equal(ratio * 32, Enumerable.Range(0, 32).Sum(i => MemoryScale.Fraction(ratio, i, 32)), 8);
    }

    [Theory]
    [InlineData(null, 16d)]
    [InlineData(1d, null)]
    [InlineData(0d, 0d)]
    [InlineData(-1d, 16d)]
    [InlineData(16.01, 16d)]
    [InlineData(double.NaN, 16d)]
    [InlineData(1d, double.PositiveInfinity)]
    public void UnmeasuredMemoryNeverTurnsIntoZeroFreeOrAFullGauge(double? used, double? total)
    {
        var scale = new MemoryScale(used, total);
        Assert.Null(scale.Ratio);
        Assert.Null(scale.Free);
    }

    [Fact]
    public void SameFrameGivesIndependentNvmlAndWddmScalesOnBothAdapters()
    {
        var source = new Sample();
        var vm = new ShellViewModel(new MockTelemetryProvider(jitter: false), new TestScheduler(Rig.T0), source);
        vm.Tick();
        vm.Processes.Selected = vm.Processes.Rows.Single(r => r.Reading.Pid == 38);
        var a = InstrumentReading.For(vm, vm.Gpus[0]);
        var b = InstrumentReading.For(vm, vm.Gpus[1]);
        Assert.Equal("PID 38", a.Selection);
        Assert.Equal("PID 38", b.Selection);
        Assert.Equal("1.50 GB", a.Dedicated);
        Assert.Equal("0.00 GB", b.Dedicated);
        Assert.Equal(1.5 / 16, a.AllocationRatio!.Value);
        Assert.Equal(0d, b.AllocationRatio!.Value);
        Assert.Equal("<0.1", a.Free);
        Assert.Equal("8.0", b.Free);
        Assert.Equal(0d, b.Memory.Ratio!.Value);
        Assert.Equal(38, vm.Processes.LeaderOn("GPU A")!.Pid);
        Assert.Equal(9, vm.Processes.LeaderOn("GPU B")!.Pid);
        Assert.Equal(1, source.Reads);
    }

    [Theory]
    [InlineData(SourceState.Stale)]
    [InlineData(SourceState.Off)]
    [InlineData(SourceState.Unavailable)]
    [InlineData(SourceState.Offline)]
    public void InvalidatedSourceDoesNotHideIndependentReadingOrAllowStaleValues(SourceState state)
    {
        var source = new Sample { Nvml = state };
        var vm = new ShellViewModel(new MockTelemetryProvider(jitter: false), new TestScheduler(Rig.T0), source);
        vm.Tick();
        vm.Processes.Selected = vm.Processes.Rows.Single(r => r.Reading.Pid == 38);
        var measurement = InstrumentReading.For(vm, vm.Gpus[0]);
        Assert.Null(measurement.Memory.Ratio);
        Assert.Equal(Fmt.Unknown, measurement.Temperature);
        Assert.Equal(ShellViewModel.SignalName(state), measurement.NoGauge);
        Assert.Equal("1.50 GB", measurement.Dedicated);
        Assert.Null(measurement.AllocationRatio);
        source.Nvml = SourceState.Live;
        source.Wddm = state;
        vm.Tick();
        measurement = InstrumentReading.For(vm, vm.Gpus[0]);
        Assert.NotNull(measurement.Memory.Ratio);
        Assert.False(measurement.Current);
        Assert.Null(measurement.AllocationRatio);
        Assert.Equal(ShellViewModel.SignalName(state), measurement.Dedicated);
        Assert.Equal(2, source.Reads);
    }

    [Fact]
    public void StaleDeviceDoesNotLeakIntoHistoryTooltipOrNavigationWhileWddmStillWorks()
    {
        var source = new Sample();
        var clock = new TestScheduler(Rig.T0);
        var vm = new ShellViewModel(new MockTelemetryProvider(), clock, source);
        vm.Tick();
        Assert.True(InstrumentReading.For(vm, vm.Gpus[0]).CanNavigate);
        source.Nvml = SourceState.Stale;
        vm.Tick();
        var device = InstrumentReading.For(vm, vm.Gpus[0]);
        Assert.False(device.CanNavigate);
        Assert.True(device.Current && device.Mapped);
        Assert.NotNull(vm.Processes.LeaderOn("GPU A"));
        Assert.Null(vm.Gpus[0].Observations(TrendMetric.Vram, vm.Latest!.Timestamp)[60]);
        Assert.DoesNotContain("45°C", vm.TrayToolTip, StringComparison.Ordinal);
        Assert.Contains("수집 지연", vm.TrayToolTip, StringComparison.Ordinal);
        Assert.Equal(StatusKind.Loading, vm.TrayStatus);
        source.Nvml = SourceState.Live;
        source.Wddm = SourceState.Offline;
        vm.Tick();
        Assert.Equal(StatusKind.Disconnected, vm.TrayStatus);
        Assert.Contains("읽기 실패", vm.TrayToolTip, StringComparison.Ordinal);
        Assert.StartsWith("읽기 실패", vm.StatusToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void PopupStaysInWorkAreaEvenOnNegativeOriginAt175Percent()
    {
        var area = InstrumentPopup.Inset(-3840, -80, 3840, 2076, 21);
        var lowerRight = area.Anchor(714, 724, false, false);
        Assert.Equal(-21, lowerRight.Left + lowerRight.Width);
        Assert.Equal(1975, lowerRight.Top + lowerRight.Height);
        Assert.Equal(new InstrumentPopup(-3819, -59, 714, 724), area.Anchor(714, 724, true, true));
        var narrow = InstrumentPopup.Inset(0, 0, 640, 480, 21);
        Assert.Equal(narrow, narrow.Anchor(714, 724, false, true));
    }

    [Fact]
    public void ResponsiveLayoutsFitTheClientInLogicalUnits()
    {
        Assert.Equal(4, InstrumentLayout.Fit(2194, 1154, 4, false).Columns);
        Assert.Equal(2, InstrumentLayout.Fit(1097, 1154, 4, false).Columns);
        Assert.True(InstrumentLayout.Fit(1280, 808, 1, false).Single);
        var narrow = InstrumentLayout.Fit(704, 652, 2, false);
        Assert.Equal(2, narrow.Columns);
        Assert.InRange(narrow.SlabHeight, 170, 184);
        Assert.True(InstrumentLayout.Fit(704, 520, 4, false).Folded);
        Assert.True(InstrumentLayout.Fit(1280, 808, 2, true).Folded);
    }

    private sealed class Sample : ITelemetrySource
    {
        public int Reads { get; private set; }
        public SourceState Nvml { get; set; } = SourceState.Live;
        public SourceState Wddm { get; set; } = SourceState.Live;
        public bool IsMock => true;
        public string Describe() => "test";
        public IReadOnlyList<SourceStatus> Sources => [new("NVML", Nvml), new("WDDM", Wddm)];

        public TelemetryFrame Next(DateTimeOffset now)
        {
            Reads++;
            return new TelemetryFrame
            {
                Timestamp = now,
                ProcessCountersFresh = Wddm == SourceState.Live,
                Gpus =
                [
                    new() { Index = 0, Name = "GPU A", VramUsedGb = 15.98, VramTotalGb = 16, TemperatureC = 45 },
                    new() { Index = 1, Name = "GPU B", VramUsedGb = 0, VramTotalGb = 8 },
                ],
                Processes =
                [
                    new(38, "main.exe", "GPU A", 1.5, 7, 36, "Compute", "", AdapterLuid: 1, StartTicks: 42,
                        OtherAdapters: [new("GPU B", 2, 0, 99, 0, "Copy")]),
                    new(9, "test.exe", "GPU B", .8, 0, 0, "Copy", "", AdapterLuid: 2, StartTicks: 4),
                ],
            };
        }
    }
}
