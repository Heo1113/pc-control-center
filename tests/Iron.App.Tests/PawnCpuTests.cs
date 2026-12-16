using Iron.App.Presentation;
using Iron.Stage2;

namespace Iron.App.Tests;

public sealed class PawnCpuTests
{
    private static Stage2Frame Frame => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        Phase = Stage2Phase.Ready,
        Cpu = new(7, null, null, null, "9800X3D"),
        Sources = [new("Windows CPU·RAM", SourceState.Live)],
    };

    [Fact]
    public void ExplicitModeIsIsolatedRegardlessOfArgumentOrder()
    {
        Assert.False(AppOptions.Parse([]).CpuPawnIo);
        var o = AppOptions.Parse(["--cpu-pawnio", "--hwinfo-url", "http://127.0.0.1:8764/"]);
        Assert.Empty(o.Errors);
        Assert.True(o.CpuPawnIo && o.RealData);
        Assert.False(o.ExternalDevicesOverride);
        Assert.Equal("off", o.HwInfoUrl);
        Assert.NotEmpty(AppOptions.Parse(["--cpu-pawnio", "--source", "mock"]).Errors);
        Assert.NotEmpty(AppOptions.Parse(["--external-devices", "on", "--cpu-pawnio"]).Errors);
        Assert.NotEmpty(AppOptions.Parse(["--cpu-pawnio", "--probe-real", "out"]).Errors);
    }

    [Fact]
    public void BothSensorsReachTheUiWithoutReplacingWindowsLoad()
    {
        var sample = CpuPackageSample.Read(1, 42.875, 33.640);
        var source = new RealTelemetrySource(_ => sample.Apply(Frame, TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        var cpu = source.Next(Frame.Timestamp).Cpu;
        Assert.Equal(7, cpu.LoadPercent);
        Assert.Equal(42.875, cpu.TctlC);
        Assert.Equal(33.640, cpu.PackagePowerW);
        Assert.Null(cpu.PackageC);
        Assert.Equal(2, source.Sources.Count);
        Assert.Equal(SourceState.Live, source.Sources.Last().State);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, -1)]
    [InlineData(double.NaN, double.PositiveInfinity)]
    [InlineData(126, 501)]
    public void InvalidReadingsNeverBecomeZeroOrLive(double t, double p)
    {
        var sample = CpuPackageSample.Read(1, t, p);
        Assert.Null(sample.Tctl);
        Assert.Null(sample.Watts);
        Assert.Equal(SourceState.Unavailable, sample.Status.State);
    }

    [Fact]
    public void PartialAndStaleSamplesDoNotCarryForward()
    {
        var sample = CpuPackageSample.Read(1, 43, 0);
        Assert.Equal(SourceState.Partial, sample.Status.State);
        Assert.Null(sample.Watts);
        var age = TimeSpan.FromSeconds(4);
        var tray = sample.Apply(Frame, age, TimeSpan.FromSeconds(2));
        Assert.Equal(43, tray.Cpu.TctlC);
        var foreground = sample.Apply(Frame, age, TimeSpan.FromSeconds(1));
        Assert.Null(foreground.Cpu.TctlC);
        Assert.Equal(SourceState.Stale, foreground.Sources.Last().State);
        var next = CpuPackageSample.Read(2, null, 35).Apply(tray, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.Null(next.Cpu.TctlC);
        Assert.Equal(35, next.Cpu.PackagePowerW);
    }
}
