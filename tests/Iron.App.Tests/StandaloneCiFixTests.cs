using Iron.App.Presentation;

namespace Iron.App.Tests;

/// <summary>Fixes from the first Windows CI run of the standalone branch (layout audit and live smoke findings).</summary>
public class StandaloneCiFixTests
{
    [Theory]
    [InlineData(LayoutMode.Full, 1200, true)]
    [InlineData(LayoutMode.Compact, 1097, true)]   // 4K half width: table and trend side by side
    [InlineData(LayoutMode.Compact, 1060, true)]
    [InlineData(LayoutMode.Compact, 1059, false)]  // narrower: the trend goes under the table, names keep their width
    [InlineData(LayoutMode.Compact, 960, false)]
    [InlineData(LayoutMode.Compact, 0, true)]      // not laid out yet: the mode decides
    [InlineData(LayoutMode.Narrow, 900, false)]
    public void Work_area_stacks_below_1060_dip(LayoutMode mode, double width, bool sideBySide)
    {
        Assert.Equal(sideBySide, LayoutRules.WorkAreaSideBySide(mode, width));
        Assert.Equal(sideBySide ? LayoutRules.WorkAreaFirstShare(mode) : 0.9, LayoutRules.WorkAreaFirstShare(mode, width));
    }

    [Fact]
    public void The_view_model_follows_the_window_width()
    {
        var rig = Rig.Create(external: false);
        rig.Vm.Layout = LayoutMode.Compact;
        rig.Vm.LayoutWidth = 1097;
        Assert.True(rig.Vm.WorkSideBySide);
        rig.Vm.LayoutWidth = 960;
        Assert.False(rig.Vm.WorkSideBySide);
    }

    [Fact]
    public void Another_mock_gpu_count_drops_the_old_cards_instead_of_showing_them_as_not_responding()
    {
        var rig = Rig.Create(external: false, gpus: 4);
        rig.Readings(2);
        Assert.Equal(4, rig.Vm.Gpus.Count);

        rig.Vm.SetMockGpus("2");
        rig.Readings(1);
        Assert.Equal(2, rig.Vm.Gpus.Count);
        Assert.All(rig.Vm.Gpus, g => Assert.False(g.IsStale));
        Assert.Equal(2, rig.Vm.TrayGpus.Count);
    }

    [Fact]
    public void Compact_without_external_tabs_keeps_the_full_status_text()
    {
        var rig = Rig.Create(MockPreset.Alert, external: false);
        rig.Readings(3);
        rig.Vm.Layout = LayoutMode.Compact;
        Assert.Equal(rig.Vm.StatusText, rig.Vm.StatusDisplayText);
    }
}
