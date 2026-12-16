using Iron.App.Presentation;

namespace Iron.App.Tests;

public sealed class ViewerLayoutTests
{
    [Fact]
    public void CenterOnCurrentDisplayAndClampToItsWorkArea()
    {
        Assert.Equal(new WindowPlacement(false, 957, 320, 1925, 1435),
            PlacementRules.ViewerBounds(0, 0, 3840, 2076, 1.75, 1.75));
        Assert.Equal(new WindowPlacement(false, -1510, 230, 1100, 820),
            PlacementRules.ViewerBounds(-1920, 120, 1920, 1040, 1, 1));
        Assert.Equal(new WindowPlacement(false, 64, -900, 1280, 880),
            PlacementRules.ViewerBounds(64, -900, 1280, 880, 1.5, 1.5));
    }

    [Fact]
    public void DefaultAndLegacySettingsAndExplicitChoicesStayDistinct()
    {
        var vm = Rig.Create(external: false).Vm;
        Assert.Empty(vm.ApplySettings(new IronSettings()));
        Assert.Equal(WindowLayout.Viewer, vm.PreferredLayout);
        Assert.Equal(WindowLayout.Viewer, AppOptions.Parse([]).Layout);
        Assert.Empty(vm.ApplySettings(new IronSettings { HalfWidth = true }));
        Assert.Equal(WindowLayout.Half, vm.PreferredLayout);
        foreach (var choice in new[] { WindowLayout.Full, WindowLayout.Viewer, WindowLayout.Half })
        {
            var args = AppOptions.Parse(["--layout", choice.ToString().ToLowerInvariant()]);
            Assert.Empty(args.Errors);
            Assert.True(args.LayoutGiven);
            Assert.Equal(choice, args.Layout);
            vm.PreferredLayout = PlacementRules.NextLayout(vm.PreferredLayout);
            var saved = vm.CaptureSettings();
            vm.PreferredLayout = WindowLayout.Viewer;
            Assert.Empty(vm.ApplySettings(saved));
            Assert.Equal(choice, vm.PreferredLayout);
        }
    }

    [Theory]
    [InlineData(980, 710)]
    [InlineData(1084, 778)]
    [InlineData(1140, 846)]
    public void KeepBothScalesAndThePidGraphWhenResizingNearTheReference(double width, double height)
    {
        var layout = InstrumentLayout.Fit(width, height, 2, false);
        Assert.Equal(2, layout.Columns);
        Assert.False(layout.Folded || layout.Short || layout.Inline);
        Assert.InRange(layout.SlabHeight, 170, height * .25);
        var content = width - 2 * LayoutRules.WindowInset(width);
        var detail = ProcessSizing.InspectorWidth(content, 9);
        Assert.InRange(detail, 272, 330);
        Assert.True(content - detail - 9 - 2 >= 672);
        Assert.Equal(0, ProcessSizing.InspectorWidth(688, 7));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2)]
    public void ItemScrollingFitsWholeRowsInDevicePixels(double scale)
    {
        foreach (var height in new[] { 345.5, 374, 382.86, 390, 421.2 })
        {
            var (row, list) = ProcessSizing.FitRows(height, scale, 32);
            Assert.InRange(row, 31, 35);
            Assert.Equal(Math.Round(row * scale), row * scale, 6);
            Assert.Equal(Math.Round(list / row), list / row, 6);
            Assert.True(list / row >= 10);
            Assert.InRange(Math.Round(height * scale) - list * scale, -.001, 14);
        }
    }
}
