using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Tests;

/// <summary>Fixes from the short real-PC check of the standalone kit (2026-12-13, run 48359681283).</summary>
public class RealPcCheckFixTests
{
    /// <summary>The mock's readings with source states the test sets (like the real source while NVML connects).</summary>
    private sealed class SwitchingSource(MockTelemetryProvider mock) : ITelemetrySource
    {
        public List<SourceStatus> States { get; set; } = [new("NVML (GPU)", SourceState.Connecting), new("Windows (CPU·RAM)", SourceState.Connecting)];

        public bool IsMock => false;

        public TelemetryFrame Next(DateTimeOffset now) => ((ITelemetrySource)mock).Next(now);

        public string Describe() => RealTelemetrySource.Describe(States);

        public IReadOnlyList<SourceStatus> Sources => States;
    }

    [Fact]
    public void Diagnostics_summary_follows_the_sources_instead_of_keeping_the_first_reading()
    {
        var clock = new TestScheduler(Rig.T0);
        var mock = new MockTelemetryProvider(jitter: false);
        var source = new SwitchingSource(mock);
        var vm = new ShellViewModel(mock, clock, source);
        var raised = 0;
        vm.PropertyChanged += (_, e) => raised += e.PropertyName == nameof(ShellViewModel.SourceDescription) ? 1 : 0;

        clock.Advance(TimeSpan.FromSeconds(1));
        vm.Tick();
        Assert.Contains("연결 중", vm.SourceDescription, StringComparison.Ordinal);
        var first = raised;

        source.States = [new("NVML (GPU)", SourceState.Live), new("Windows (CPU·RAM)", SourceState.Live)];
        clock.Advance(TimeSpan.FromSeconds(1));
        vm.Tick();

        Assert.DoesNotContain("연결 중", vm.SourceDescription, StringComparison.Ordinal);
        Assert.Contains("NVML (GPU): 실측", vm.SourceDescription, StringComparison.Ordinal);
        Assert.Equal(first + 1, raised);

        // the same states again: no change notification (no needless redraw every second)
        clock.Advance(TimeSpan.FromSeconds(1));
        vm.Tick();
        Assert.Equal(first + 1, raised);
    }

    private static readonly WindowPlacement HalfRight = new(false, 1932, 0, 1932, 2100);
    private static readonly WindowPlacement Full = new(true, -8, -8, 3880, 2116);

    [Fact]
    public void Placement_set_by_the_app_is_not_the_users()
    {
        Assert.False(PlacementRules.IsUserPlaced(HalfRight, HalfRight));
        Assert.False(PlacementRules.IsUserPlaced(Full, Full with { Left = 0, Width = 3864 })); // maximized: only the state counts
        Assert.False(PlacementRules.IsUserPlaced(null, HalfRight));
    }

    [Theory]
    [InlineData(false, 0, 0, 1920, 2076)]    // resized by hand or Win+← from the full layout (the real PC case)
    [InlineData(false, 1932, 0, 1932, 1000)] // ◧ half, then made shorter
    [InlineData(false, 100, 50, 1932, 2100)] // ◧ half, then dragged
    public void A_size_or_position_the_app_did_not_set_is_the_users(bool maximized, int left, int top, int width, int height)
    {
        var now = new WindowPlacement(maximized, left, top, width, height);
        Assert.True(PlacementRules.IsUserPlaced(HalfRight, now));
        Assert.True(PlacementRules.IsUserPlaced(Full, now));
        Assert.False(PlacementRules.ReapplyLayout(Full, userPlaced: true));
    }

    [Fact]
    public void Maximized_by_the_user_from_the_half_layout_is_kept()
    {
        Assert.True(PlacementRules.IsUserPlaced(HalfRight, Full));
        Assert.False(PlacementRules.ReapplyLayout(HalfRight, userPlaced: true));
    }

    [Fact]
    public void The_apps_own_layout_is_applied_again_only_when_untouched_or_never_placed()
    {
        Assert.True(PlacementRules.ReapplyLayout(null, userPlaced: false));   // started in the tray: first show places it
        Assert.True(PlacementRules.ReapplyLayout(HalfRight, userPlaced: false)); // ◧ half stays half (another work area is followed)
        Assert.True(PlacementRules.ReapplyLayout(Full, userPlaced: false));
    }
}
