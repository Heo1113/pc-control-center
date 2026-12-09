using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Tests;

/// <summary>The standalone redesign (UI_SPEC §7.2): N GPUs, hidden external devices, N/A rules, tray, settings file.</summary>
public class RedesignTests
{
    private static Stage2Frame Frame(int gpus = 2, Stage2Phase phase = Stage2Phase.Ready) => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        Phase = phase,
        Gpus = [.. Enumerable.Range(0, gpus).Select(i => new Stage2Gpu(i, i switch { 0 => "RTX 5080", 1 => "RTX 5060 Ti", 2 => "RTX 4070", _ => "RTX 3060" }, 40 + i, 100, 50, 4, 16, 2000, 360))],
        Cpu = new Stage2Cpu(84, null, null, null),
        RamUsedGb = 88,
        RamTotalGb = 128,
        SsdReadMBps = 3,
        HardwareFresh = true,
        GpuSensorAvailable = phase == Stage2Phase.Ready && gpus > 0,
        ProcessCountersFresh = true,
        Sources = [new SourceStatus("NVML (GPU)", SourceState.Live), new SourceStatus("HWiNFO REST", SourceState.Offline, "connection refused")],
    };

    private static ShellViewModel Real(Func<Stage2Frame> frame) =>
        new(new MockTelemetryProvider(jitter: false), new TestScheduler(Rig.T0), new RealTelemetrySource(_ => frame()));

    // ---- layout ------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(2194, 1, 1, GpuCardSize.L)]
    [InlineData(2194, 2, 2, GpuCardSize.M)]
    [InlineData(2194, 3, 3, GpuCardSize.M)]
    [InlineData(2194, 4, 4, GpuCardSize.M)]
    [InlineData(2194, 5, 1, GpuCardSize.Row)]
    [InlineData(1200, 1, 1, GpuCardSize.M)]
    [InlineData(1199, 1, 1, GpuCardSize.M)]
    [InlineData(1097, 1, 1, GpuCardSize.M)]
    [InlineData(1097, 2, 2, GpuCardSize.M)]
    [InlineData(1097, 3, 3, GpuCardSize.S)]
    [InlineData(1097, 4, 2, GpuCardSize.M)]
    [InlineData(1097, 6, 1, GpuCardSize.Row)]
    [InlineData(960, 2, 2, GpuCardSize.M)]
    [InlineData(959, 1, 1, GpuCardSize.M)]
    [InlineData(959, 2, 2, GpuCardSize.M)]
    [InlineData(959, 3, 1, GpuCardSize.Row)]
    [InlineData(720, 2, 2, GpuCardSize.S)]
    [InlineData(720, 4, 1, GpuCardSize.Row)]
    [InlineData(2194, 0, 1, GpuCardSize.L)]
    public void GpuArrangementFollowsTheTable(double width, int gpus, int columns, GpuCardSize size)
    {
        var mode = LayoutRules.For(width);
        var (c, s) = LayoutRules.GpuArrangement(mode, gpus, LayoutRules.ContentWidth(mode, width));
        Assert.Equal(columns, c);
        Assert.Equal(size, s);
        Assert.True(c == 1 || Math.Max(1, gpus) % c == 0); // a grid row is never partly filled
    }

    [Fact]
    public void ShortFullWindowsUseCompactMetrics()
    {
        Assert.Equal(LayoutMode.Full, LayoutRules.For(1280));
        Assert.Equal(LayoutMode.Compact, LayoutRules.MetricsFor(LayoutMode.Full, 688));
        Assert.Equal(LayoutMode.Full, LayoutRules.MetricsFor(LayoutMode.Full, 1186));
        Assert.Equal(LayoutMode.Narrow, LayoutRules.MetricsFor(LayoutMode.Narrow, 560));
    }

    [Fact]
    public void TheViewModelPushesTheCardSizeToEveryCard()
    {
        var rig = Rig.Create(gpus: 4);
        rig.Readings(1);
        rig.Vm.Layout = LayoutMode.Compact;
        rig.Vm.LayoutWidth = 1097;
        Assert.Equal(2, rig.Vm.GpuColumns);
        Assert.All(rig.Vm.Gpus, g => Assert.Equal(GpuCardSize.M, g.Size));
        rig.Vm.Layout = LayoutMode.Narrow;
        rig.Vm.LayoutWidth = 900;
        Assert.True(rig.Vm.GpuRowsMode);
        Assert.All(rig.Vm.Gpus, g => Assert.Equal(GpuCardSize.Row, g.Size));
    }

    // ---- tabs and external devices -----------------------------------------------------------------------------------

    [Fact]
    public void ShortcutsArePositionalOverTheVisibleTabs()
    {
        var rig = Rig.Create(external: false);
        Assert.Equal([IronTab.Overview, IronTab.Processes, IronTab.Settings], rig.Vm.VisibleTabs);
        rig.Vm.SelectTabByPosition("3");
        Assert.Equal(IronTab.Settings, rig.Vm.Tab);
        rig.Vm.SelectTabByPosition("5"); // no fifth tab: nothing happens
        Assert.Equal(IronTab.Settings, rig.Vm.Tab);
        rig.Vm.SelectTab("power"); // a hidden tab cannot be selected
        Assert.Equal(IronTab.Settings, rig.Vm.Tab);
        Assert.Equal("설정 (Ctrl+3)", rig.Vm.SettingsShortcut);

        rig.Vm.ShowExternalDevices = true;
        Assert.Equal(5, rig.Vm.VisibleTabs.Count);
        rig.Vm.SelectTabByPosition("3");
        Assert.Equal(IronTab.Power, rig.Vm.Tab);
        rig.Vm.SelectTabByPosition("5");
        Assert.Equal(IronTab.Settings, rig.Vm.Tab);
        Assert.Equal("설정 (Ctrl+5)", rig.Vm.SettingsShortcut);
    }

    [Fact]
    public void SwitchingExternalDevicesOffOnTheirTabReturnsToTheOverview()
    {
        var rig = Rig.Create(external: true);
        rig.Vm.Tab = IronTab.Power;
        rig.Vm.ShowExternalDevices = false;
        Assert.Equal(IronTab.Overview, rig.Vm.Tab);
        rig.Vm.ShowExternalDevices = true;
        rig.Vm.Tab = IronTab.Devices;
        rig.Vm.ShowExternalDevices = false;
        Assert.Equal(IronTab.Overview, rig.Vm.Tab);
    }

    [Fact]
    public void ThePinWarningReachesTheStatusOnlyWithExternalDevices()
    {
        var rig = Rig.Create(external: false);
        rig.Vm.Mock.PinImbalance = true;
        rig.Readings(3);
        Assert.True(rig.Vm.WireView.PinAlert); // the WireView logic itself is unchanged
        Assert.Equal(StatusRules.OnlineText, rig.Vm.StatusText);
        Assert.Equal("정상", rig.Vm.StatusText);

        rig.Vm.ShowExternalDevices = true; // re-evaluated at once
        Assert.Equal(StatusRules.PinText, rig.Vm.StatusText);
        Assert.True(rig.Vm.FlashImbalanceCommand.CanExecute(null));
        rig.Vm.ShowExternalDevices = false;
        Assert.False(rig.Vm.FlashImbalanceCommand.CanExecute(null)); // F9 / Shift+F9 off
        Assert.False(rig.Vm.ToggleUsbShortcutCommand.CanExecute(null));
    }

    [Fact]
    public void StatusOpensDiagnostics()
    {
        var rig = Rig.Create();
        rig.Vm.OpenDiagnostics();
        Assert.Equal(IronTab.Settings, rig.Vm.Tab);
        Assert.True(rig.Vm.IsDiagnosticsExpanded);
    }

    // ---- GPUs --------------------------------------------------------------------------------------------------------

    [Fact]
    public void NoGpuKnownShowsOnePlaceholderCard()
    {
        var frame = Frame(gpus: 0, phase: Stage2Phase.Initializing);
        var vm = Real(() => frame);
        Assert.Single(vm.Gpus);
        Assert.True(vm.Gpus[0].IsPlaceholder);
        Assert.Equal(ShellViewModel.GpuCheckingText, vm.Gpus[0].Name);
        vm.Tick();
        Assert.Equal(ShellViewModel.GpuCheckingText, vm.Gpus[0].Name);

        frame = Frame(gpus: 0, phase: Stage2Phase.NoDevice);
        vm.Tick();
        Assert.Single(vm.Gpus);
        Assert.Equal(ShellViewModel.GpuNotFoundText, vm.Gpus[0].Name);
        Assert.Equal(Fmt.Missing, vm.Gpus[0].TemperatureText);
        Assert.Equal(StatusRules.DisconnectedText, vm.StatusText);

        frame = Frame(gpus: 2);
        vm.Tick();
        Assert.Equal(2, vm.Gpus.Count);
        Assert.False(vm.Gpus[0].IsPlaceholder);
        Assert.Equal("RTX 5080", vm.Gpus[0].Name);
    }

    [Fact]
    public void AGpuMissingFromTheReadingStaysAsNoResponse()
    {
        var frame = Frame(gpus: 2);
        var vm = Real(() => frame);
        vm.Tick();
        frame = Frame(gpus: 1);
        vm.Tick();
        Assert.Equal(2, vm.Gpus.Count);
        Assert.False(vm.Gpus[0].IsStale);
        Assert.True(vm.Gpus[1].IsStale);
        Assert.Equal("응답 없음", vm.Gpus[1].StatusChipText);
        Assert.Equal(Fmt.Missing, vm.Gpus[1].LoadPercentText);
        Assert.Equal("RTX 5060 Ti", vm.Gpus[1].Name);
        Assert.True(vm.TotalPowerPartial); // a known GPU without power: no sum, never 0 W

        frame = Frame(gpus: 3);
        vm.Tick();
        Assert.Equal(3, vm.Gpus.Count);
        Assert.False(vm.Gpus[1].IsStale);
        Assert.Equal(3, vm.GpuColumns);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void TheMockSimulatesOneToFourGpus(int count)
    {
        var rig = Rig.Create(gpus: count);
        rig.Readings(2);
        Assert.Equal(count, rig.Vm.Gpus.Count);
        Assert.Equal(count >= 2, rig.Vm.Processes.ShowGpuFilters);
        Assert.Equal(count >= 2, rig.Vm.Processes.ShowGpuColumn);
        Assert.Equal(count >= 2 ? count + 1 : 1, rig.Vm.Processes.Filters.Count);
        Assert.Equal(count, rig.Vm.TrendA.Series.Count);
        Assert.Equal(count, rig.Vm.TrendA.Legend.Count);
        Assert.Equal(count, rig.Vm.TrayGpus.Count);
        Assert.True(rig.Vm.TrayToolTip.Length <= 127);
        Assert.Contains(count == 1 ? "5080 48°C 66%" : "5060 Ti", rig.Vm.TrayToolTip, StringComparison.Ordinal);
        Assert.EndsWith(" · 모의", rig.Vm.TrayToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void TheMockGpuCountCanChangeWhileRunningButNotWithRealData()
    {
        var rig = Rig.Create(gpus: 2);
        rig.Readings(2);
        Assert.True(rig.Vm.SetMockGpusCommand.CanExecute("4"));
        rig.Vm.SetMockGpusCommand.Execute("4");
        rig.Readings(2);
        Assert.Equal(4, rig.Vm.Gpus.Count);
        rig.Vm.SetMockGpusCommand.Execute("9"); // clamped to the mock's four cards
        Assert.Equal(4, rig.Vm.Mock.GpuCount);

        var real = Real(() => Frame());
        Assert.False(real.SetMockGpusCommand.CanExecute("4"));
        real.SetMockGpus("4");
        Assert.Equal(2, real.Mock.GpuCount);
    }

    [Fact]
    public void TheCloseButtonSaysWhatItWillDo()
    {
        var rig = Rig.Create();
        Assert.True(rig.Vm.CloseToTray);
        Assert.Contains("트레이", rig.Vm.CloseButtonToolTip, StringComparison.Ordinal);
        var raised = new List<string?>();
        rig.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        rig.Vm.CloseToTray = false;
        Assert.Contains(nameof(ShellViewModel.CloseButtonToolTip), raised);
        Assert.Contains("종료", rig.Vm.CloseButtonToolTip, StringComparison.Ordinal);
        Assert.Contains("3초", ShellViewModel.CloseToTrayNote, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTrayTooltipStaysWithinTheLimitWithFourHotGpus()
    {
        var rig = Rig.Create(MockPreset.Alert, gpus: 4);
        rig.Readings(3);
        Assert.InRange(rig.Vm.TrayToolTip.Length, 1, 127);
        Assert.StartsWith("IRON · 핀 불균형 · GPU 온도 주의 · 5080 76°C 98%", rig.Vm.TrayToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void TwoCardsOfOneModelGetNoFilterChips()
    {
        var list = new ProcessListViewModel();
        list.SetGpus(["RTX 5080", "RTX 5080"], [16, 16]);
        Assert.False(list.ShowGpuFilters);
        Assert.True(list.ShowGpuColumn);
        Assert.Equal([ProcessListViewModel.All], list.Filters);
        list.Apply([new ProcessReading(1, "a.exe", "RTX 5080", 4, 0, 1, "3D", "")], SensorPhase.Ready);
        Assert.Equal(-1, list.Rows[0].GpuSeriesIndex); // grey: which of the two is not known
        Assert.Null(list.Rows[0].DedicatedRatio);

        list.SetGpus(["RTX 5080", "RTX 5060 Ti"], [16, null]);
        Assert.True(list.ShowGpuFilters);
        Assert.Equal(0, list.Rows[0].GpuSeriesIndex);
        Assert.Equal(0.25, list.Rows[0].DedicatedRatio);
        Assert.Equal(1, list.GpuFilters[1].SeriesIndex);
    }

    [Fact]
    public void TheOverviewFooterCountsTheProcessesWithoutRoom()
    {
        var rig = Rig.Create(MockPreset.RealLike);
        rig.Readings(1);
        var p = rig.Vm.Processes;
        p.SetOverviewLimit(4);
        Assert.Equal(22 - 4, p.HiddenCount);
        Assert.Equal("외 18개 프로세스", p.MoreText);
        p.SetOverviewLimit(50);
        Assert.Equal(0, p.HiddenCount);
        Assert.Equal("", p.MoreText);
        Assert.StartsWith("VRAM 최다  basalt-server.exe 13.94 GB · 5080", rig.Vm.TrayTopProcessText, StringComparison.Ordinal);
    }

    // ---- N/A rules ---------------------------------------------------------------------------------------------------

    [Fact]
    public void RealLikeTilesLabelEveryUnknownPart()
    {
        var rig = Rig.Create(MockPreset.RealLike, external: false);
        rig.Readings(1);
        Assert.Equal("84%", rig.Vm.Cpu.Value);
        Assert.Equal("온도 N/A", rig.Vm.Cpu.Sub);
        Assert.Equal("88 / 128 GB", rig.Vm.Ram.Value);
        Assert.Equal("69%", rig.Vm.Ram.Sub);
        Assert.Equal("SSD", rig.Vm.Ssd.Label);
        Assert.Equal("N/A", rig.Vm.Ssd.Value);
        Assert.True(rig.Vm.Ssd.ValueMissing);
        Assert.Equal("읽기 3 MB/s", rig.Vm.Ssd.Sub);
        Assert.False(rig.Vm.Ssd.ShowMeter); // no empty meter
        Assert.Equal("GPU 전력", rig.Vm.Board.Label);
        Assert.Equal("150 W", rig.Vm.Board.Value);
        Assert.Equal("단가 미설정", rig.Vm.Board.Sub);
        Assert.True(rig.Vm.HasMissingValues);
        Assert.Equal("일부 값 N/A", ShellViewModel.MissingChipText);
        Assert.Contains("HWiNFO REST", rig.Vm.StatusToolTip, StringComparison.Ordinal);
        Assert.Equal("15.3 / 16 GB", rig.Vm.Gpus[0].VramPairText);
        Assert.Equal("99", rig.Vm.Gpus[0].LoadBlock.ValueText);
        Assert.Equal("클럭 2910 MHz", rig.Vm.Gpus[0].LoadBlock.Caption);
        Assert.Equal("여유 0.7 GB", rig.Vm.Gpus[0].VramBlock.CaptionRight);
        Assert.Equal("한도 360 W", rig.Vm.Gpus[0].PowerBlock.Caption);
        Assert.Equal("0%", rig.Vm.Gpus[1].LoadPercentText); // a real 0, measured
    }

    [Fact]
    public void WithoutNvmlTheSystemTilesAndProcessesStillShow()
    {
        // audit P1: NVML missing makes only the GPU cards "—"; CPU·RAM and the process list follow their own sources
        var frame = Frame(gpus: 0, phase: Stage2Phase.NoDevice) with
        {
            Processes = [new Stage2Process(100, "python.exe", "RTX 5080", 6, 0.5, 40, "Compute", "", false, null)],
        };
        var vm = Real(() => frame);
        vm.Tick();
        Assert.Equal("84%", vm.Cpu.Value);
        Assert.Equal("온도 N/A", vm.Cpu.Sub); // measuring: the label says N/A, not a bare dash
        Assert.Equal("88 / 128 GB", vm.Ram.Value);
        Assert.Single(vm.Processes.Rows);
        Assert.Equal("", vm.Processes.EmptyText);
        Assert.Equal(Fmt.Missing, vm.Board.Value);
        Assert.Equal(StatusRules.DisconnectedText, vm.StatusText);
    }

    [Fact]
    public void TheProcessListSaysWhenItsCountersAreStillOpening()
    {
        var frame = Frame() with { ProcessCountersFresh = false };
        var vm = Real(() => frame);
        vm.Tick();
        Assert.Equal(ProcessListViewModel.OpeningText, vm.Processes.EmptyText);
        Assert.DoesNotContain("WDDM", vm.Processes.EmptyText, StringComparison.Ordinal);
        frame = Frame();
        vm.Tick();
        Assert.Equal(ProcessListViewModel.NoProcessText, vm.Processes.EmptyText);
    }

    [Fact]
    public void SsdTooltipNamesTheTemperatureSource()
    {
        var frame = Frame() with { SsdTemperatureC = 41, SsdTemperatureSource = Stage2TemperatureSource.WindowsStorageDriver, SsdTemperatureDetail = "NVMe 2개 중 2개" };
        var vm = Real(() => frame);
        vm.Tick();
        Assert.Equal("41°C", vm.Ssd.Value);
        Assert.Contains("Windows 저장장치 드라이버", vm.Ssd.ToolTip, StringComparison.Ordinal);
        Assert.Contains("NVMe 2개 중 2개", vm.Ssd.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTariffIsUnsetUntilEntered()
    {
        var rig = Rig.Create();
        rig.Readings(1);
        Assert.False(rig.Vm.Tariff.IsSet);
        Assert.Null(rig.Vm.Tariff.Current);
        Assert.Equal("단가 미설정", rig.Vm.CostPerHourText);
        rig.Vm.Tariff.Text = "185";
        Assert.Equal("23 ₩/h", rig.Vm.CostPerHourText);
        rig.Vm.Tariff.Text = ""; // cleared: unset again, nothing assumed
        Assert.Null(rig.Vm.Tariff.Current);
        Assert.Equal("단가 미설정", rig.Vm.CostPerHourText);
    }

    // ---- trend -------------------------------------------------------------------------------------------------------

    [Fact]
    public void TrendMaximaComeFromReportedSizesOrObservedValues()
    {
        var rig = Rig.Create();
        rig.Readings(3);
        Assert.Equal(100, TrendPanelViewModel.MaximumOf(TrendMetric.Load, rig.Vm.Gpus));
        Assert.Equal(16, TrendPanelViewModel.MaximumOf(TrendMetric.Vram, rig.Vm.Gpus));
        Assert.Equal(360, TrendPanelViewModel.MaximumOf(TrendMetric.Power, rig.Vm.Gpus)); // the largest NVML limit, not 540
        rig.Vm.TrendB.Metric = TrendMetric.Power;
        Assert.Equal(360, rig.Vm.TrendB.Maximum);
        Assert.Equal("W", rig.Vm.TrendB.Unit);
        rig.Vm.TrendA.Metric = TrendMetric.Temperature;
        Assert.Equal(72, rig.Vm.TrendA.Threshold);

        // without reported sizes: the observed maximum rounded up (VRAM 4 GB, power 50 W, with a floor)
        Assert.Equal(12, TrendPanelViewModel.Scale([null], 9.1, 4, 4));
        Assert.Equal(150, TrendPanelViewModel.Scale([null], 144, 50, 100));
        Assert.Equal(100, TrendPanelViewModel.Scale([], 6, 50, 100));
        Assert.Equal(400, TrendPanelViewModel.Scale([360], 371, 50, 100)); // above the limit: raised, not clipped
    }

    // ---- command line ------------------------------------------------------------------------------------------------

    [Fact]
    public void RealDataIsTheDefaultAndDeveloperRunsImplyTheMock()
    {
        Assert.True(AppOptions.Parse([]).RealData);
        Assert.True(AppOptions.Parse(["--tab", "settings"]).RealData);
        Assert.False(AppOptions.Parse(["--source", "mock"]).RealData);
        Assert.False(AppOptions.Parse(["--smoke-test", "x"]).RealData);
        Assert.False(AppOptions.Parse(["--render-screens", "x"]).RealData);
        Assert.False(AppOptions.Parse(["--mock-gpus", "3"]).RealData);
        var real = AppOptions.Parse(["--smoke-test", "x", "--source", "real"]);
        Assert.True(real.RealData);
        Assert.Empty(real.Errors);

        var o = AppOptions.Parse(["--mock-gpus", "4", "--external-devices", "on", "--render-gpus", "1,2,4", "--settings-dir", "d", "--mock-state", "real-like"]);
        Assert.Empty(o.Errors);
        Assert.Equal(4, o.MockGpus);
        Assert.True(o.ExternalDevicesOverride);
        Assert.Equal([1, 2, 4], o.RenderGpus);
        Assert.Equal("d", o.SettingsDir);
        Assert.Equal(MockPreset.RealLike, o.Preset);
        Assert.Null(AppOptions.Parse([]).ExternalDevicesOverride);
        Assert.Equal([1, 2], AppOptions.Parse([]).RenderGpus);
        Assert.NotEmpty(AppOptions.Parse(["--mock-gpus", "5"]).Errors);
        Assert.NotEmpty(AppOptions.Parse(["--external-devices", "maybe"]).Errors);
        Assert.Contains("기본 real", AppOptions.Usage, StringComparison.Ordinal);
    }

    // ---- background --------------------------------------------------------------------------------------------------

    [Fact]
    public void AHiddenWindowRefreshesSlowlyAndCatchesUpWhenShown()
    {
        var rig = Rig.Create();
        rig.Readings(1);
        var changes = new List<bool>();
        var intervals = new List<TimeSpan>();
        rig.Vm.BackgroundChanged += changes.Add;
        rig.Vm.IntervalChanged += intervals.Add;

        rig.Vm.IsWindowVisible = false;
        Assert.True(rig.Vm.IsBackground);
        Assert.Equal(TimeSpan.FromSeconds(3), rig.Vm.EffectiveInterval);
        rig.Vm.IsTrayPopupOpen = true; // the popup needs fresh values
        Assert.Equal(TimeSpan.FromSeconds(1), rig.Vm.EffectiveInterval);
        rig.Vm.IsTrayPopupOpen = false;
        rig.Vm.IntervalMs.Text = "5000";
        Assert.Equal(TimeSpan.FromSeconds(5), rig.Vm.EffectiveInterval); // never faster than the setting

        rig.Clock.Advance(TimeSpan.FromSeconds(7));
        rig.Vm.IsWindowVisible = true;
        Assert.Equal(rig.Clock.Now, rig.Vm.Latest!.Timestamp); // an immediate reading on return
        Assert.Equal([true, false, true, false], changes);
        Assert.Contains(TimeSpan.FromSeconds(3), intervals);
    }

    // ---- settings file -----------------------------------------------------------------------------------------------

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "iron-settings-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void SettingsRoundTripThroughTheFile()
    {
        var dir = TempDir();
        try
        {
            var store = new IronSettingsStore(dir);
            var rig = Rig.Create(external: false);
            rig.Readings(1);
            rig.Vm.CloseToTray = false;
            rig.Vm.GpuTemperatureLimit.Text = "80";
            rig.Vm.Tariff.Text = "185";
            rig.Vm.IsHalfWidth = true;
            rig.Vm.Tab = IronTab.Processes;
            rig.Vm.Processes.Filter = "RTX 5060 Ti";
            rig.Vm.Processes.ShowSoftwareAdapter = true;
            store.Save(rig.Vm.CaptureSettings());

            var loaded = store.Load();
            Assert.Empty(loaded.Notes);
            Assert.False(loaded.WasCreated);
            var again = Rig.Create(external: false);
            Assert.Empty(again.Vm.ApplySettings(loaded.Settings));
            Assert.False(again.Vm.CloseToTray);
            Assert.Equal(80, again.Vm.GpuTemperatureLimit.Value);
            Assert.Equal(185, again.Vm.Tariff.Current);
            Assert.True(again.Vm.IsHalfWidth);
            Assert.Equal(IronTab.Processes, again.Vm.Tab);
            Assert.True(again.Vm.Processes.ShowSoftwareAdapter);
            again.Readings(1);
            Assert.Equal("RTX 5060 Ti", again.Vm.Processes.Filter);
            Assert.Contains("\"tariffKrwPerKwh\": 185", File.ReadAllText(store.Path), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ADamagedFileIsKeptAsideAndValuesAreClamped()
    {
        var dir = TempDir();
        try
        {
            var store = new IronSettingsStore(dir);
            File.WriteAllText(store.Path, "{ not json");
            var loaded = store.Load();
            Assert.Single(loaded.Notes);
            Assert.False(File.Exists(store.Path));
            Assert.Single(Directory.GetFiles(dir, "settings.corrupt-*.json"));
            Assert.Null(loaded.Settings.TariffKrwPerKwh);

            File.WriteAllText(store.Path, """{ "schemaVersion": 1, "gpuTemperatureLimitC": 150, "refreshIntervalMs": 10, "lastTab": "power", "futureField": 3 }""");
            loaded = store.Load();
            var rig = Rig.Create(external: false);
            var notes = rig.Vm.ApplySettings(loaded.Settings);
            Assert.Equal(2, notes.Count);
            Assert.Equal(95, rig.Vm.GpuTemperatureLimit.Value);
            Assert.Equal(500, rig.Vm.IntervalMs.Value);
            Assert.Equal(IronTab.Overview, rig.Vm.Tab); // an external tab without the external devices is not restored
            store.Save(rig.Vm.CaptureSettings());
            Assert.Contains("futureField", File.ReadAllText(store.Path), StringComparison.Ordinal); // unknown fields kept
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ChangesAreSavedOnceAfterASecondAndARunOverrideIsNotSaved()
    {
        var dir = TempDir();
        try
        {
            var store = new IronSettingsStore(dir);
            var rig = Rig.Create(external: false);
            rig.Vm.OverrideExternalDevices(true); // --tab power for this run
            rig.Vm.Tab = IronTab.Power;
            using var save = new SettingsAutoSave(rig.Vm, store, rig.Clock);
            rig.Vm.GpuTemperatureLimit.Text = "75";
            rig.Vm.CloseToTray = false;
            Assert.False(File.Exists(store.Path));
            rig.Clock.Advance(TimeSpan.FromMilliseconds(1100));
            Assert.Equal(1, save.Writes);
            var saved = store.Load().Settings;
            Assert.Equal(75, saved.GpuTemperatureLimitC);
            Assert.False(saved.ShowExternalDevices); // the run override is not remembered
            Assert.Equal("overview", saved.LastTab);

            rig.Vm.ShowExternalDevices = false; // the user's own choice is
            rig.Vm.ShowExternalDevices = true;
            save.Flush();
            Assert.True(store.Load().Settings.ShowExternalDevices);
            save.Flush();
            Assert.Equal(2, save.Writes); // nothing changed: no write
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
