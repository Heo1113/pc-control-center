using Iron.Stage2.HwInfo;

namespace Iron.Stage2.Tests;

/// <summary>
/// HWiNFO 8.61-6135 Beta on a Korean Windows (real 30 s comparison, 2026-12-05): REST was live and every request succeeded, but
/// a103abb left CPU Tctl, CPU package power and the NVMe temperature empty in 30/30 samples — the first CPU group had no
/// target reading (Tctl and power are in the ": Enhanced" group) and the read names are Korean while the SDB names are English.
/// These run the real-derived fixtures (stage2-rc3/tools/make_real_fixtures.py) through the production HWiNFO client.
/// </summary>
public class RealSensorMappingTests
{
    internal static string Fx(string name, string kind) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "real", $"{name}_{kind}_v1.json"));

    /// <summary>The fixture's Windows disk list (<c>&lt;name&gt;_drives_v1.json</c>), or an unreadable list when the fixture has none.</summary>
    internal static Func<IronPoc.DiskInventory> Disks(string name)
    {
        var p = Path.Combine(AppContext.BaseDirectory, "fixtures", "real", $"{name}_drives_v1.json");
        if (!File.Exists(p))
        {
            return () => new IronPoc.DiskInventory([], "장치 목록 없음(시험)");
        }

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
        var inv = IronPoc.DiskInventory.FromJson(doc.RootElement.Clone());
        return () => inv;
    }

    internal static async Task<(HwInfoValues? Values, SourceStatus Status, IReadOnlyList<HwInfoSensorMapping> Mapping)> Run(string fixture)
    {
        using var hw = new ScriptedHwInfo { Sdb = Fx(fixture, "sdb") };
        var read = Fx(fixture, "read");
        hw.Next = () => ScriptedHwInfo.Json(read);
        using var src = new HwInfoRestSource(new Uri("http://127.0.0.1:8764/"), TimeSpan.FromSeconds(1), time: new StepTime(), handler: hw, disks: Disks(fixture));
        await src.PollOnceAsync(TestContext.Current.CancellationToken);
        var (values, status) = src.Read();
        return (values, status, src.Mapping!);
    }

    [Theory]
    [InlineData("real_ko")] // a103abb: null, null, null
    [InlineData("real_ko_enhanced_first")] // a103abb: 42.9, 30.1 (CPU PPT, another channel), null
    [InlineData("real_en")] // a103abb: null, null, 43
    [InlineData("real_ko_two_cpus")] // CPU [#1] (61 °C, 90 W) is never mixed in
    public async Task TheThreeValuesOfTheRealResponse(string fixture)
    {
        var (values, status, mapping) = await Run(fixture);
        Assert.Equal(SourceState.Live, status.State); // a real-derived fixture is not marked synthetic
        Assert.Equal((42.9, 30.0, 43.0), (values!.CpuTctlC, values.CpuPackagePowerW, values.NvmeMaxTempC));
        Assert.All(mapping, m => Assert.Equal("OK", m.State));
        // Korean names join the English SDB through the verified alias; English names match it exactly
        Assert.Equal(fixture == "real_en" ? "exact" : "alias", mapping.Single(m => m.Item == "CPU 패키지 전력").Join);
    }

    [Theory]
    [InlineData("real_ko_cpu0_missing", null, null, 43.0, "CPU Tctl", "NO_CANDIDATE")]
    [InlineData("real_ko_duplicate_tctl", null, 30.0, 43.0, "CPU Tctl", "AMBIGUOUS")]
    [InlineData("real_ko_unit_mismatch", 42.9, null, 38.0, "CPU 패키지 전력", "UNIT_MISMATCH")]
    [InlineData("real_ko_unknown_alias", 42.9, null, 43.0, "CPU 패키지 전력", "NO_CANDIDATE")]
    public async Task UnmappedOrAmbiguousValuesStayEmptyWithTheReason(string fixture, double? tctl, double? pkg, double? nvme, string item, string state)
    {
        var (values, status, mapping) = await Run(fixture);
        Assert.Equal(SourceState.Live, status.State); // the connection is fine; only the sensor is not mapped
        Assert.Equal((tctl, pkg, nvme), (values!.CpuTctlC, values.CpuPackagePowerW, values.NvmeMaxTempC));
        var m = mapping.Single(x => x.Item == item);
        Assert.Equal(state, m.State);
        Assert.False(string.IsNullOrWhiteSpace(m.Reason));
    }

    [Fact]
    public async Task SecondaryDriveTemperaturesAreNotTheBaseTemperature()
    {
        // drive B has only "디스크 온도 2/3" (38, 46): the highest base temperature stays drive A's 43, not 46
        var (values, _, mapping) = await Run("real_ko_nvme_secondary_only");
        Assert.Equal(43.0, values!.NvmeMaxTempC);
        var nvme = mapping.Single(x => x.Item == "NVMe 최대 기본 온도");
        Assert.Equal("OK", nvme.State);
        Assert.Contains("1/2", nvme.Reason, StringComparison.Ordinal);
    }
}
