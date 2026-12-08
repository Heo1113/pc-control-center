using System.Text.Json;
using System.Text.Json.Nodes;
using Iron.Stage2.HwInfo;
using IronPoc;

namespace Iron.Stage2.Tests;

/// <summary>
/// Codex's run 17 re-check (3847c29, HWiNFO 8.61-6135, 2026-12-07) passed on the real PC but reproduced two mapping defects with
/// synthetic input (alias-cases.json): (1) a string eType counted as a missing one, a reading without a type key and a package
/// power reading under type key 4 (current) with unit W were accepted, and the type checks applied to localized names only; (2)
/// an NVMe drive at 43 °C and a SATA drive at 65 °C gave "NVMe 65 °C / OK" — every S.M.A.R.T. group counted as NVMe. These run the
/// fixtures of stage2-rc3/tools/make_real_fixtures.py through the production HWiNFO client with each fixture's Windows disk list.
/// </summary>
public class SensorTypeAndDriveBusTests
{
    private static readonly Uri Url = new("http://127.0.0.1:8764/");

    private static string Dir(string sub) => Path.Combine(AppContext.BaseDirectory, "fixtures", sub);

    public static TheoryData<string> Manifest()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir("real"), "real_manifest_v1.json")));
        var data = new TheoryData<string>();
        foreach (var f in doc.RootElement.GetProperty("frames").EnumerateArray())
        {
            data.Add(f.GetProperty("name").GetString()!);
        }

        return data;
    }

    private static HwInfoSensorMapping Item(IReadOnlyList<HwInfoSensorMapping> m, string item) => m.Single(x => x.Item == item);

    /// <summary>Serves the fixture's read with HWiNFO's measurement time moved forward by a second on every request (a repeated time reads as frozen).</summary>
    private static Func<HttpResponseMessage> Advancing(Func<string> fixture)
    {
        var ts = 10_000.0;
        return () =>
        {
            var n = JsonNode.Parse(fixture())!.AsObject();
            var base0 = n["Timestamp ms"]!.GetValue<double>();
            foreach (var k in new[] { "Timestamp RS ms", "Timestamp ms", "Timestamp RE ms" })
            {
                n[k] = ts + (n[k]!.GetValue<double>() - base0);
            }

            ts += 1000;
            return ScriptedHwInfo.Json(n.ToJsonString());
        };
    }

    [Theory]
    [MemberData(nameof(Manifest))]
    public async Task TheProductionClientGivesTheReferenceValues(string fixture)
    {
        var model = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir("expected"), fixture + ".model.json")))!["model"]!;
        var temps = model["nvme"]!.AsArray().Select(n => n!["temp"]).Where(t => t is not null).Select(t => t!.GetValue<double>()).ToList();
        var states = model["mapping"]!["items"]!.AsArray().ToDictionary(i => i!["item"]!.GetValue<string>() + "|" + i["sensor"], i => i!["state"]!.GetValue<string>(), StringComparer.Ordinal);
        var (v, status, mapping) = await RealSensorMappingTests.Run(fixture);
        Assert.Equal(SourceState.Live, status.State); // REST is connected in every case; only the sensors differ
        Assert.Equal((model["cpu"]!["tctlC"]?.GetValue<double>(), model["cpu"]!["packagePowerW"]?.GetValue<double>(), temps.Count > 0 ? temps.Max() : (double?)null),
            (v!.CpuTctlC, v.CpuPackagePowerW, v.NvmeMaxTempC));
        Assert.Equal(states.Single(s => s.Key.StartsWith("cpu.tctl|", StringComparison.Ordinal)).Value, Item(mapping, "CPU Tctl").State);
        Assert.Equal(states.Single(s => s.Key.StartsWith("cpu.packagePower|", StringComparison.Ordinal)).Value, Item(mapping, "CPU 패키지 전력").State);
    }

    // ---- 1. sensor types: the same checks for exact names (CPU Tctl, drive A) and verified aliases (package power) ----

    [Theory]
    [InlineData("type_etype_mismatch", "TYPE_MISMATCH")] // alias-cases "mismatching": eType 4 under type key 5
    [InlineData("type_etype_string", "TYPE_INVALID")] // "malformedStringEType": eType "5" is malformed, not missing
    [InlineData("type_etype_float_null", "TYPE_INVALID")] // eType 1.5 / null / true
    [InlineData("type_no_type_key", "TYPE_MISSING")] // "noTypeKey": the spec makes the type a tree level, always present
    [InlineData("type_unexpected_key", "TYPE_MISMATCH")] // "sameUnexpectedTypeKey": package power under 4 (CURRENT) with unit W
    [InlineData("type_unexpected_key_etype", "TYPE_MISMATCH")] // "sameUnexpectedTypeKeyAndEType"
    public async Task MalformedOrUnexpectedTypesStayEmptyWithTheReason(string fixture, string state)
    {
        var (v, status, mapping) = await RealSensorMappingTests.Run(fixture);
        Assert.Equal(SourceState.Live, status.State);
        // 3847c29: 42.9 / 30 / 43 for all but the eType mismatch (42.9 / N/A / 38): exact names were not checked
        Assert.Equal((null, null, 38.0), (v!.CpuTctlC, v.CpuPackagePowerW, v.NvmeMaxTempC)); // drive A excluded, drive B (sound) remains
        Assert.Equal(state, Item(mapping, "CPU Tctl").State);
        Assert.Equal(state, Item(mapping, "CPU 패키지 전력").State);
        Assert.Contains("S.M.A.R.T.: SSD A 4TB [C:]: " + state, Item(mapping, "NVMe 최대 기본 온도").Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingETypeIsJudgedByTheTypeKeyAndSaysSo()
    {
        var (v, _, mapping) = await RealSensorMappingTests.Run("type_etype_missing"); // alias-cases "missing"
        Assert.Equal((42.9, 30.0, 43.0), (v!.CpuTctlC, v.CpuPackagePowerW, v.NvmeMaxTempC));
        Assert.Contains("SDB eType 없음 — type 키 5(POWER)로 판정(호환)", Item(mapping, "CPU 패키지 전력").Reason, StringComparison.Ordinal);
        Assert.Contains("type 키 1(TEMP)로 판정(호환)", Item(mapping, "CPU Tctl").Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRulesAgreeWithTheTypeUnitTable() => Assert.Empty(IronModel.CheckRules(HwInfoRestSource.EmbeddedConfig().Rules));

    // ---- 2. drive bus: an S.M.A.R.T. group counts only once matched to a Windows disk whose bus is NVMe ----

    [Fact]
    public async Task NvmeAt43AndSataAt65GiveTheNvme43()
    {
        var (v, _, mapping) = await RealSensorMappingTests.Run("bus_nvme_sata"); // 3847c29: 65 °C, OK
        Assert.Equal(43.0, v!.NvmeMaxTempC);
        var nvme = Item(mapping, "NVMe 최대 기본 온도");
        Assert.Equal("OK", nvme.State);
        Assert.Contains("1/1개 NVMe", nvme.Reason, StringComparison.Ordinal);
        Assert.Contains("NOT_NVME", nvme.Reason, StringComparison.Ordinal);
        Assert.Contains("버스 SATA", nvme.Reason, StringComparison.Ordinal);
        Assert.Equal(["NVME", "NOT_NVME"], v.Drives!.Select(d => d.Class));
    }

    [Fact]
    public async Task OnlySataGivesNoNvmeValue()
    {
        var (v, status, mapping) = await RealSensorMappingTests.Run("bus_sata_only"); // 3847c29: 65 °C, OK
        Assert.Equal(SourceState.Live, status.State);
        Assert.Null(v!.NvmeMaxTempC);
        Assert.Equal("NOT_NVME", Item(mapping, "NVMe 최대 기본 온도").State);
    }

    [Theory]
    [InlineData("bus_no_inventory")] // the disk list could not be had
    [InlineData("bus_inventory_error")]
    [InlineData("bus_same_model_no_letter")] // two disks of that model, the group names neither letter nor serial
    [InlineData("bus_letter_model_mismatch")] // the letter's disk has another model
    [InlineData("bus_letters_span")] // the letter is on two disks
    public async Task AnAmbiguousOrUnknownDriveIsNotCountedAsNvme(string fixture)
    {
        var (v, _, mapping) = await RealSensorMappingTests.Run(fixture); // 3847c29: 43 (counted unverified)
        Assert.Null(v!.NvmeMaxTempC);
        var nvme = Item(mapping, "NVMe 최대 기본 온도");
        Assert.Equal("BUS_UNCONFIRMED", nvme.State);
        Assert.Contains("NVMe로 세지 않음", nvme.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bus_same_model_letters", 43.0)] // same model in a USB enclosure (60) told apart by its drive letter
    [InlineData("bus_same_model_serial", 43.0)] // ... or by the serial number in the group name
    [InlineData("bus_no_letter", 47.0)] // an NVMe drive without a drive letter, unique model
    [InlineData("bus_multi_partition", 43.0)] // C: and E: on one disk, SATA D: 65
    [InlineData("bus_usb_raid_unknown", 43.0)] // USB 55, RAID 70, Unknown 72, SCSI 74 are not counted
    [InlineData("bus_three_nvme", 45.0)] // three NVMe drives, secondary sensors (51, 46, 70) never count
    [InlineData("bus_truncated_name", 43.0)] // Windows product name cut to 16 characters: accepted only with the drive letter
    public async Task DrivesAreToldApartByTheirWindowsDisk(string fixture, double nvme)
    {
        var (v, _, _) = await RealSensorMappingTests.Run(fixture);
        Assert.Equal(nvme, v!.NvmeMaxTempC);
    }

    [Fact]
    public async Task TheDiskListIsReadOnceNotOnEveryHwInfoRead()
    {
        var loads = 0;
        var disks = RealSensorMappingTests.Disks("real_ko");
        var time = new StepTime();
        using var hw = new ScriptedHwInfo { Sdb = RealSensorMappingTests.Fx("real_ko", "sdb") };
        var read = RealSensorMappingTests.Fx("real_ko", "read");
        hw.Next = Advancing(() => read);
        using var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: time, handler: hw, disks: () => { loads++; return disks(); });
        for (var i = 0; i < 10; i++)
        {
            await src.PollOnceAsync(TestContext.Current.CancellationToken);
            time.Advance(1);
        }

        Assert.Equal(1, loads);
        Assert.Equal(1, src.Stats.DiskListReads);
        Assert.Equal(43.0, src.Read().Values!.NvmeMaxTempC);

        // another drive group appears 10 s after the first read: read again at once (≥ 5 s since the last read)
        read = RealSensorMappingTests.Fx("bus_three_nvme", "read");
        await src.PollOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, loads);
        for (var i = 0; i < 59; i++)
        {
            time.Advance(1);
            await src.PollOnceAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(2, loads); // same groups, 59 s old
        time.Advance(1);
        await src.PollOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, loads); // 60 s: read again even though the groups did not change (TTL)
        for (var i = 0; i < 120; i++)
        {
            time.Advance(1);
            await src.PollOnceAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(5, loads); // once a minute, not once a second
        Assert.Equal(5, src.Stats.DiskListReads);
    }

    [Fact]
    public async Task AFailedDiskListIsRetriedEvery15SecondsAndNothingIsCountedMeanwhile()
    {
        var loads = 0;
        var time = new StepTime();
        using var hw = new ScriptedHwInfo { Sdb = RealSensorMappingTests.Fx("real_ko", "sdb") };
        var read = RealSensorMappingTests.Fx("real_ko", "read");
        hw.Next = Advancing(() => read);
        using var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: time, handler: hw,
            disks: () => { loads++; throw new UnauthorizedAccessException("denied (test)"); });
        for (var i = 0; i < 15; i++)
        {
            await src.PollOnceAsync(TestContext.Current.CancellationToken);
            time.Advance(1);
        }

        Assert.Equal(1, loads); // 14 s after the failure: not yet retried
        var (values, status) = src.Read();
        Assert.Equal(SourceState.Live, status.State);
        Assert.Null(values!.NvmeMaxTempC);
        Assert.Equal((42.9, 30.0), (values.CpuTctlC, values.CpuPackagePowerW)); // the CPU values do not depend on the disk list
        var nvme = Item(src.Mapping!, "NVMe 최대 기본 온도");
        Assert.Equal("BUS_UNCONFIRMED", nvme.State);
        Assert.Contains("denied (test)", nvme.Reason, StringComparison.Ordinal);
        await src.PollOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, loads); // 15 s
    }

    [Fact]
    public async Task NoDriveGroupNoDiskListRead()
    {
        var loads = 0;
        var node = JsonNode.Parse(RealSensorMappingTests.Fx("real_ko", "read"))!.AsObject();
        foreach (var k in node.Select(p => p.Key).Where(k => k.StartsWith("S.M.A.R.T.", StringComparison.Ordinal)).ToList())
        {
            node.Remove(k);
        }

        using var hw = new ScriptedHwInfo { Sdb = RealSensorMappingTests.Fx("real_ko", "sdb") };
        hw.Next = () => ScriptedHwInfo.Json(node.ToJsonString());
        using var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: new StepTime(), handler: hw, disks: () => { loads++; return new DiskInventory([]); });
        await src.PollOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, loads);
        Assert.Equal("NO_CANDIDATE", Item(src.Mapping!, "NVMe 최대 기본 온도").State);
    }

    [Fact]
    public void The140RealResponsesOf1205KeepTheHighestBaseNvmeTemperatureAt43()
    {
        // HWiNFO 8.61-6135, 2026-12-05: two physical NVMe drives (C: 43 °C, G: 38–41 °C), the second without "NVMe" in its model name
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir("real"), "real_ko_replay_v1.json")));
        var rp = doc.RootElement;
        var sdb = IronModel.ParseSdb(rp.GetProperty("sdb"));
        var inv = DiskInventory.FromJson(rp.GetProperty("drives"));
        using var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), disks: () => inv);
        var n = 0;
        foreach (var f in rp.GetProperty("frames").EnumerateArray())
        {
            var v = src.Map(f.GetProperty("read"), sdb, DateTimeOffset.UnixEpoch);
            var raw = f.GetProperty("raw");
            double R(string id) => Math.Round(double.Parse(raw.GetProperty(id).GetString()!, System.Globalization.CultureInfo.InvariantCulture), 1, MidpointRounding.AwayFromZero);
            Assert.Equal(43.0, v.NvmeMaxTempC);
            Assert.Equal(R("0"), v.CpuTctlC);
            Assert.Equal(R("1"), v.CpuPackagePowerW);
            Assert.Equal(["NVME", "NVME"], v.Drives!.Select(d => d.Class));
            n++;
        }

        Assert.Equal(140, n);
    }
}
