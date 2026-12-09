using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Iron.Stage2;
using Iron.Stage2.HwInfo;
using Iron.Stage2.Windows;
using IronPoc;
using LocalAiPerf.Core.Hardware;
using PcControlCenter.GpuMemory;
using PcControlCenter.GpuMemory.Mock;

namespace Iron.Stage2.Tests;

/// <summary>A clock the test moves by hand (monotonic timestamps in ticks).</summary>
internal sealed class HandTime : TimeProvider
{
    public long Now { get; set; } = 1_000_000;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now;
    public void Advance(double seconds) => Now += TimeSpan.FromSeconds(seconds).Ticks;
}

/// <summary>STORAGE_TEMPERATURE_DATA_DESCRIPTOR parsing with synthetic buffers (section 4.4 of the real-data audit).</summary>
public class StorageTemperatureTests
{
    /// <summary>A descriptor as Windows lays it out: 24-byte header, then 16-byte STORAGE_TEMPERATURE_INFO entries.</summary>
    internal static byte[] Descriptor(params (ushort Index, short C)[] entries) => Descriptor(entries, count: null, size: null);

    internal static byte[] Descriptor((ushort Index, short C)[] entries, int? count, uint? size)
    {
        var b = new byte[24 + (16 * entries.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(b, 40); // Version = sizeof(descriptor) with one entry
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), size ?? (uint)b.Length);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(8), 85); // critical
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(10), 75); // warning
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(12), (ushort)(count ?? entries.Length));
        for (var i = 0; i < entries.Length; i++)
        {
            var e = b.AsSpan(24 + (16 * i));
            BinaryPrimitives.WriteUInt16LittleEndian(e, entries[i].Index);
            BinaryPrimitives.WriteInt16LittleEndian(e[2..], entries[i].C);
            BinaryPrimitives.WriteInt16LittleEndian(e[4..], 75); // over threshold
        }

        return b;
    }

    [Fact]
    public void CompositeTemperatureIsIndexZero()
    {
        var (c, reason, count) = StorageTemperature.Parse(Descriptor((0, 41), (1, 55), (2, 38)));
        Assert.Equal(41, c);
        Assert.Null(reason);
        Assert.Equal(3, count);

        // index 0 is found wherever it is listed; the hotter sensors 1..n are never taken in its place
        Assert.Equal(44, StorageTemperature.Parse(Descriptor((1, 60), (0, 44))).TemperatureC);
        var none = StorageTemperature.Parse(Descriptor((1, 60), (2, 50)));
        Assert.Null(none.TemperatureC);
        Assert.Contains("Index 0", none.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData((short)0)]
    [InlineData((short)-1)] // 0xFFFF
    [InlineData((short)-273)] // 0 K
    [InlineData((short)151)]
    [InlineData((short)-41)]
    [InlineData(short.MaxValue)]
    [InlineData(short.MinValue)]
    public void SentinelsAndImplausibleValuesAreUnknown(short raw)
    {
        var (c, reason, _) = StorageTemperature.Parse(Descriptor((0, raw)));
        Assert.Null(c);
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Theory]
    [InlineData((short)-40)]
    [InlineData((short)1)]
    [InlineData((short)150)]
    public void EdgesOfThePlausibleRangeAreShown(short raw) => Assert.Equal(raw, StorageTemperature.Parse(Descriptor((0, raw))).TemperatureC);

    [Fact]
    public void ShortOrEmptyAnswersAreUnknownWithTheReason()
    {
        Assert.Contains("너무 짧음", StorageTemperature.Parse(new byte[10]).Reason, StringComparison.Ordinal);
        Assert.Contains("InfoCount 0", StorageTemperature.Parse(Descriptor([], count: 0, size: null)).Reason, StringComparison.Ordinal);
        // the driver says 2 entries but the buffer holds none: nothing is read past the end
        var header = Descriptor([], count: 2, size: null);
        var (c, reason, count) = StorageTemperature.Parse(header);
        Assert.Null(c);
        Assert.Equal(2, count);
        Assert.Contains("센서 항목 없음", reason, StringComparison.Ordinal);
        // a declared size that cuts the second entry off: only the first is looked at
        var cut = Descriptor([(1, 50), (0, 40)], count: 2, size: 24 + 16);
        Assert.Contains("Index 0", StorageTemperature.Parse(cut).Reason, StringComparison.Ordinal);
        Assert.Contains("크기", StorageTemperature.Parse(Descriptor([(0, 40)], count: 1, size: 8)).Reason, StringComparison.Ordinal);
        // a larger buffer than the driver filled (trailing zeroes) changes nothing
        var padded = new byte[512];
        Descriptor((0, 47)).CopyTo(padded, 0);
        Assert.Equal(47, StorageTemperature.Parse(padded).TemperatureC);
    }

    [Fact]
    public void Win32ErrorsSayWhat()
    {
        Assert.Contains("지원하지 않음", StorageTemperature.Win32Reason(1), StringComparison.Ordinal);
        Assert.Contains("지원하지 않음", StorageTemperature.Win32Reason(50), StringComparison.Ordinal);
        Assert.Contains("권한", StorageTemperature.Win32Reason(5), StringComparison.Ordinal);
        Assert.Contains("1117", StorageTemperature.Win32Reason(1117), StringComparison.Ordinal);
    }

    [Fact]
    public void SourceStateFollowsTheDisks()
    {
        Assert.Equal(SourceState.Offline, StorageTemperature.Status(new NvmeTemperatureReading([], "조회가 10초 안에 끝나지 않음")).State);
        Assert.Equal(SourceState.Unavailable, StorageTemperature.Status(new NvmeTemperatureReading([])).State);
        var two = new NvmeTemperatureReading([new NvmeDiskTemperature(0, "A", 40, null, 1), new NvmeDiskTemperature(1, "B", null, "드라이버가 온도 질의를 지원하지 않음 (Win32 오류 1)")]);
        var partial = StorageTemperature.Status(two);
        Assert.Equal(SourceState.Partial, partial.State);
        Assert.Contains("1/2", partial.Detail, StringComparison.Ordinal);
        Assert.Equal(SourceState.Live, StorageTemperature.Status(new NvmeTemperatureReading([new NvmeDiskTemperature(0, "A", 40, null, 1)])).State);
        Assert.Equal(SourceState.Unavailable, StorageTemperature.Status(new NvmeTemperatureReading([new NvmeDiskTemperature(0, "A", null, "x")])).State);
        Assert.Equal(40, two.MaxC);
        Assert.Equal(1, two.ValidCount);
    }

    [Fact]
    public void BoundedReadGivesUpOnAHungCallAndStartsNoSecond()
    {
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var reader = new BoundedRead<NvmeTemperatureReading>(() =>
        {
            Interlocked.Increment(ref calls);
            release.Wait();
            return new NvmeTemperatureReading([]);
        }, TimeSpan.FromMilliseconds(100));
        var (v, err) = reader.Read(CancellationToken.None);
        Assert.Null(v);
        Assert.Contains("끝나지 않음", err, StringComparison.Ordinal);
        (v, err) = reader.Read(CancellationToken.None);
        Assert.Null(v);
        Assert.Contains("이전 조회", err, StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref calls)); // no second native call while the first hangs
        release.Set();
        SpinWait.SpinUntil(() => reader.Read(CancellationToken.None).Value is not null, TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref calls));

        var failing = new BoundedRead<NvmeTemperatureReading>(() => throw new IOException("boom"), TimeSpan.FromSeconds(5));
        Assert.Contains("boom", failing.Read(CancellationToken.None).Error, StringComparison.Ordinal);
    }
}

/// <summary>Which NVMe temperature the frame shows and from where (Windows storage driver first, HWiNFO otherwise).</summary>
public class NvmeSourceSelectionTests
{
    private static HwInfoValues Hw(double? nvme) => new(DateTimeOffset.UnixEpoch, 60, 80, nvme, Stage2WireView.None);

    [Fact]
    public void WindowsValueWinsWhenAtLeastOneDiskGivesOne()
    {
        var native = new NvmeTemperatureReading([new NvmeDiskTemperature(0, "A", 38, null, 1), new NvmeDiskTemperature(2, "B", 51, null, 3)]);
        var f = Composer.Compose(DateTimeOffset.UnixEpoch, null, false, null, Hw(70), null, _ => null, [], storageTemperature: native);
        Assert.Equal(51, f.SsdTemperatureC); // the highest NVMe disk, not HWiNFO's 70
        Assert.Equal(Stage2TemperatureSource.WindowsStorageDriver, f.SsdTemperatureSource);
        Assert.Contains("Windows 저장장치 드라이버", f.SsdTemperatureDetail, StringComparison.Ordinal);
        Assert.Equal(2, f.NvmeDisks.Count);

        var partial = new NvmeTemperatureReading([new NvmeDiskTemperature(0, "A", 38, null, 1), new NvmeDiskTemperature(1, "B", null, "센서 값 0 — 보고되지 않은 값으로 취급")]);
        var (c, source, detail) = Composer.SsdTemperature(partial, Hw(70));
        Assert.Equal(38, c);
        Assert.Equal(Stage2TemperatureSource.WindowsStorageDriver, source);
        Assert.Contains("1/2", detail, StringComparison.Ordinal);
        Assert.Contains("디스크 1", detail, StringComparison.Ordinal); // the disk without a value is named
    }

    [Fact]
    public void HwInfoIsTheFallbackAndNothingIsInvented()
    {
        var failed = new NvmeTemperatureReading([new NvmeDiskTemperature(0, "A", null, "권한 없음 — 관리자 권한 없이 읽을 수 없음 (Win32 오류 5)")]);
        var (c, source, detail) = Composer.SsdTemperature(failed, Hw(44.5));
        Assert.Equal(44.5, c);
        Assert.Equal(Stage2TemperatureSource.HwInfo, source);
        Assert.Contains("Win32 오류 5", detail, StringComparison.Ordinal);

        (c, source, detail) = Composer.SsdTemperature(null, Hw(44.5));
        Assert.Equal(Stage2TemperatureSource.HwInfo, source);

        (c, source, detail) = Composer.SsdTemperature(failed, Hw(null));
        Assert.Null(c);
        Assert.Equal(Stage2TemperatureSource.None, source);
        Assert.Contains("Win32 오류 5", detail, StringComparison.Ordinal);
        Assert.Contains("HWiNFO", detail, StringComparison.Ordinal);

        (c, source, _) = Composer.SsdTemperature(new NvmeTemperatureReading([], "조회가 10초 안에 끝나지 않음"), null);
        Assert.Null(c);
        Assert.Equal(Stage2TemperatureSource.None, source);

        var f = Composer.Compose(DateTimeOffset.UnixEpoch, null, false, null, null, null, _ => null, []);
        Assert.Null(f.SsdTemperatureC);
        Assert.Equal(Stage2TemperatureSource.None, f.SsdTemperatureSource);
        Assert.Empty(f.NvmeDisks);
    }

    [Fact]
    public void NvmeReadingGoesStaleAfterThreePeriods()
    {
        var time = new HandTime();
        var reading = new Timed<NvmeTemperatureReading>(new NvmeTemperatureReading([new NvmeDiskTemperature(0, "A", 40, null, 1)]), time.GetTimestamp(), TimeSpan.FromSeconds(10));
        var live = new SourceStatus(StorageTemperature.SourceName, SourceState.Live);
        time.Advance(29);
        Assert.NotNull(Stage2Collector.FreshNvme(time, reading, TimeSpan.FromSeconds(10), live).Reading);
        time.Advance(2);
        var (r, s) = Stage2Collector.FreshNvme(time, reading, TimeSpan.FromSeconds(10), live);
        Assert.Null(r);
        Assert.Equal(SourceState.Stale, s.State);
    }

    [Fact]
    public void CompositeNullsStayNull()
    {
        // N1: PackageC and CoreMaxC have no source in real mode — they stay null (N/A), never a copy of Tctl
        var f = Composer.Compose(DateTimeOffset.UnixEpoch, null, false, null, Hw(40), null, _ => null, []);
        Assert.Equal(60, f.Cpu.TctlC);
        Assert.Null(f.Cpu.PackageC);
        Assert.Null(f.Cpu.CoreMaxC);
    }
}

/// <summary>Background slow-down, external-device detection and per-source indicators (C1/C3/C5/C7, E5, P1, S5/S6).</summary>
public class BackgroundModeTests
{
    private static readonly Dictionary<string, SdbMeta> Sdb = IronModel.ParseSdb(JsonDocument.Parse(FakeHwInfo.Sdb).RootElement.Clone());

    private static JsonElement Read(double ts)
    {
        var n = JsonNode.Parse(FakeHwInfo.Read)!.AsObject();
        n["Timestamp RS ms"] = ts - 110;
        n["Timestamp ms"] = ts;
        n["Timestamp RE ms"] = ts + 25;
        return JsonDocument.Parse(n.ToJsonString()).RootElement.Clone();
    }

    private static HardwareSnapshot Hardware() => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        System = SystemSample.Empty with { CpuUtilizationPercent = 12.5, MemoryUsedBytes = 40L << 30, MemoryTotalBytes = 128L << 30 },
        Gpus = [new GpuSample { Index = 0, Name = "NVIDIA GeForce RTX 5080", TemperatureC = 61 }],
    };

    private static GpuMemorySnapshot Memory() => new() { Timestamp = DateTimeOffset.UnixEpoch, Source = "test" };

    private static SourceStatus[] Live() =>
    [
        new("NVML (GPU)", SourceState.Live), new("Windows CPU·RAM", SourceState.Live), new("WDDM 프로세스 GPU 메모리", SourceState.Live),
        new("디스크 읽기(PDH)", SourceState.Live), new("프로세스 식별", SourceState.Live), new("HWiNFO REST", SourceState.Live),
    ];

    [Fact]
    public void IntervalTable()
    {
        var o = new Stage2Options();
        Assert.False(o.DetectExternalDevices);
        Assert.Equal(TimeSpan.FromSeconds(2), Stage2Collector.HwInfoIntervalFor(o, background: false, detectExternal: false));
        Assert.Equal(TimeSpan.FromSeconds(1), Stage2Collector.HwInfoIntervalFor(o, background: false, detectExternal: true));
        Assert.Equal(TimeSpan.FromSeconds(5), Stage2Collector.HwInfoIntervalFor(o, background: true, detectExternal: true));
        Assert.Equal(TimeSpan.FromSeconds(5), Stage2Collector.HwInfoIntervalFor(o, background: true, detectExternal: false));

        using var c = new Stage2Collector(new Stage2Options { HwInfoUrl = null });
        var fg = c.Intervals;
        Assert.Equal((TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), true, false), (fg.Hardware, fg.Process, fg.NvmeTemperature, fg.Engines, fg.Background));
        c.SetBackground(true);
        var bg = c.Intervals;
        Assert.True(c.IsBackground);
        Assert.Equal((TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), false), (bg.Hardware, bg.Process, bg.NvmeTemperature, bg.Engines));
        c.SetBackground(false);
        Assert.Equal(fg, c.Intervals);
    }

    [Fact]
    public void ReadingsTakenInTheBackgroundAreJudgedByTheBackgroundPeriod()
    {
        var time = new HandTime();
        var one = TimeSpan.FromSeconds(1);
        var two = TimeSpan.FromSeconds(2);
        var bgHw = TimeSpan.FromSeconds(2);
        var bgProc = TimeSpan.FromSeconds(10);
        // taken while hidden (2 s / 10 s periods)
        var hw = new Timed<HardwareReading>(new HardwareReading(Hardware(), null, true), time.GetTimestamp(), bgHw);
        var gm = new Timed<GpuMemorySnapshot>(Memory(), time.GetTimestamp(), bgProc);

        // background: 5 s old hardware and 25 s old process reading are current (limits 6 s and 30 s)
        time.Advance(5);
        var f = Stage2Collector.Fresh(time, hw, bgHw, gm, bgProc, Live());
        Assert.False(f.HardwareStale);
        Assert.NotEmpty(f.Hardware!.Snapshot.Gpus);
        time.Advance(20);
        f = Stage2Collector.Fresh(time, hw, bgHw, gm, bgProc, Live());
        Assert.NotNull(f.GpuMemory);

        // back to foreground (1 s / 2 s): the background readings are not called stale only because the period got shorter
        f = Stage2Collector.Fresh(time, null, one, gm, two, Live());
        Assert.NotNull(f.GpuMemory);
        Assert.Equal(SourceState.Live, f.Sources[2].State);

        // ... but they are bounded: past 3 background periods they are hidden
        time.Advance(5.5);
        f = Stage2Collector.Fresh(time, hw, one, gm, two, Live());
        Assert.Null(f.GpuMemory);
        Assert.True(f.HardwareStale);
        Assert.Equal(SourceState.Stale, f.Sources[2].State);

        // a reading taken in the foreground while the collector is now in the background: judged by the (longer) current period
        var fgRead = new Timed<GpuMemorySnapshot>(Memory(), time.GetTimestamp(), two);
        time.Advance(20);
        Assert.NotNull(Stage2Collector.Fresh(time, null, bgHw, fgRead, bgProc, Live()).GpuMemory);
        Assert.Null(Stage2Collector.Fresh(time, null, one, fgRead, two, Live()).GpuMemory);
    }

    [Fact]
    public void StatusesAgeLikeReadings()
    {
        var time = new HandTime();
        var at = time.GetTimestamp();
        var live = new SourceStatus("프로세스 식별", SourceState.Live, "12개 식별");
        time.Advance(5);
        Assert.Equal(SourceState.Live, Freshness.Aged(time, live, at, Freshness.MaxAge(TimeSpan.FromSeconds(2))).State);
        time.Advance(2);
        var aged = Freshness.Aged(time, live, at, Freshness.MaxAge(TimeSpan.FromSeconds(2)));
        Assert.Equal(SourceState.Stale, aged.State);
        Assert.Equal(SourceState.Live, Freshness.Aged(time, live, null, TimeSpan.FromSeconds(1)).State); // never set: unchanged
        var unavailable = new SourceStatus("프로세스 식별", SourceState.Unavailable, "Windows 전용");
        Assert.Equal(unavailable, Freshness.Aged(time, unavailable, at, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void PerSourceIndicatorsLetTheWindowAvoidAGlobalNotConnected()
    {
        // NVML has no GPU, but CPU/RAM and the WDDM list are current
        var noGpu = Hardware() with { Gpus = [] };
        var f = Composer.Compose(DateTimeOffset.UnixEpoch, noGpu, false, Memory(), null, null, _ => null, [], hardwareFresh: true);
        Assert.Equal(Stage2Phase.NoDevice, f.Phase); // kept as before
        Assert.True(f.HardwareFresh);
        Assert.False(f.GpuSensorAvailable);
        Assert.True(f.ProcessCountersFresh);

        // the hardware loop is stale (an empty reading): not fresh, the process list still is
        f = Composer.Compose(DateTimeOffset.UnixEpoch, HardwareReading.Empty(DateTimeOffset.UnixEpoch).Snapshot, false, Memory(), null, null, _ => null, [], hardwareFresh: false);
        Assert.False(f.HardwareFresh);
        Assert.True(f.ProcessCountersFresh);

        f = Composer.Compose(DateTimeOffset.UnixEpoch, Hardware(), true, null, null, null, _ => null, []);
        Assert.True(f.GpuSensorAvailable);
        Assert.True(f.HardwareFresh); // inferred from a reading when not given
        Assert.False(f.ProcessCountersFresh);
        Assert.False(Composer.Compose(DateTimeOffset.UnixEpoch, null, false, null, null, null, _ => null, []).HardwareFresh);
    }

    [Fact]
    public void ExternalDeviceDetectionIsOffByDefaultAndSaysNotKnown()
    {
        using var c = new Stage2Collector(new Stage2Options { HwInfoUrl = null, HardwareInterval = TimeSpan.FromMilliseconds(100), ProcessInterval = TimeSpan.FromMilliseconds(100) });
        Assert.False(c.DetectExternalDevices);
        c.Start();
        Thread.Sleep(300);
        Assert.Null(c.Latest(DateTimeOffset.Now).Devices); // not scanned: unknown, never "absent"
        c.SetDetectExternalDevices(true);
        Assert.True(c.DetectExternalDevices);
        Assert.Equal(TimeSpan.FromSeconds(1), c.Intervals.HwInfo);
        c.SetDetectExternalDevices(false);
        Assert.Null(c.Latest(DateTimeOffset.Now).Devices);
        Assert.Equal(TimeSpan.FromSeconds(2), c.Intervals.HwInfo);
        // the NVMe temperature source is listed (Windows only; elsewhere it says so)
        var storage = c.Latest(DateTimeOffset.Now).Sources.Single(s => s.Name == StorageTemperature.SourceName);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(SourceState.Unavailable, storage.State);
        }
    }

    [Fact]
    public void ReturningToTheForegroundReadsAtOnce()
    {
        // foreground 20 s, background 60 s: only the wake-up can give a second read within seconds
        using var c = new Stage2Collector(new Stage2Options
        {
            HwInfoUrl = null,
            HardwareInterval = TimeSpan.FromSeconds(20),
            BackgroundHardwareInterval = TimeSpan.FromSeconds(60),
            ProcessInterval = TimeSpan.FromSeconds(20),
            BackgroundProcessInterval = TimeSpan.FromSeconds(60),
        });
        c.SetBackground(true);
        c.Start();
        Assert.True(SpinWait.SpinUntil(() => c.Stats.HardwareReads >= 1 && c.Stats.ProcessReads >= 1, TimeSpan.FromSeconds(10)));
        Thread.Sleep(200);
        Assert.Equal(1, c.Stats.HardwareReads);
        c.SetBackground(false);
        Assert.True(SpinWait.SpinUntil(() => c.Stats.HardwareReads >= 2 && c.Stats.ProcessReads >= 2, TimeSpan.FromSeconds(10)));

        // many switches from several threads: no exception, the last call wins
        var threads = Enumerable.Range(0, 4).Select(i => new Thread(() =>
        {
            for (var k = 0; k < 200; k++)
            {
                c.SetBackground((k + i) % 2 == 0);
                c.SetDetectExternalDevices(k % 3 == 0);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        c.SetBackground(true);
        Assert.True(c.Intervals.Background);
        c.Dispose();
        Assert.Equal("정상 종료", c.ShutdownReport);
    }

    [Fact]
    public void HwInfoFreshnessFollowsThePollPeriod()
    {
        Assert.Equal(6000, HwInfoRestSource.FrozenLimitMs(6000, 1000));
        Assert.Equal(6000, HwInfoRestSource.FrozenLimitMs(6000, 2000));
        Assert.Equal(12000, HwInfoRestSource.FrozenLimitMs(6000, 5000));

        var time = new HandTime();
        using var src = new HwInfoRestSource(new Uri("http://127.0.0.1:8764/"), TimeSpan.FromSeconds(1), time: time);
        src.SetInterval(TimeSpan.FromSeconds(5)); // background
        Assert.Equal(TimeSpan.FromSeconds(5), src.Interval);
        src.Accept(Read(10_000), Sdb);
        time.Advance(5);
        src.Accept(Read(15_000), Sdb);
        time.Advance(11.5); // 11.5 s without a new response: within 3 × 5 s and the 12 s frozen limit
        Assert.NotNull(src.Latest);
        time.Advance(1); // 12.5 s: measurement time frozen too long for a 5 s poll
        Assert.Null(src.Latest);
        Assert.Equal(SourceState.Stale, src.Status.State);

        // back to the foreground: the response received under 5 s is still judged by 5 s until the next one arrives
        src.Accept(Read(30_000), Sdb);
        time.Advance(4);
        src.SetInterval(TimeSpan.FromSeconds(1));
        Assert.NotNull(src.Latest); // 4 s > 3 × 1 s, but it was received under the 5 s period
        src.Accept(Read(34_000), Sdb); // the immediate foreground poll
        time.Advance(3.5);
        Assert.Null(src.Latest); // from here the 1 s rule (3 s) holds again
        src.SetInterval(TimeSpan.FromMilliseconds(100));
        Assert.Equal(TimeSpan.FromMilliseconds(500), src.Interval); // never below 0.5 s
    }

    [Fact]
    public void EnginesAloneDoNotReadProcessDetails()
    {
        using var mock = new MockGpuMemoryProvider();
        var engines = mock.Read(new GpuMemoryReadRequest(new HashSet<int>()) { IncludeEngines = true });
        Assert.True(engines.EnginesRead);
        Assert.Contains(engines.Processes, p => p.Engines is not null);
        Assert.Empty(engines.Details); // no process scans / model files
        Assert.Empty(engines.ServiceListeners); // no listener lookups

        var details = mock.Read(new GpuMemoryReadRequest(new HashSet<int>(), IncludeDetails: true));
        Assert.True(details.EnginesRead); // unchanged for callers of IncludeDetails
        Assert.NotEmpty(details.Details);
        Assert.NotEmpty(details.ServiceListeners);

        var plain = mock.Read(GpuMemoryReadRequest.None);
        Assert.False(plain.EnginesRead);
        Assert.All(plain.Processes, p => Assert.Null(p.Engines));

        Assert.True(new GpuMemoryReadRequest(new HashSet<int>()) { IncludeEngines = true }.ReadsEngines);
        Assert.False(new GpuMemoryReadRequest(new HashSet<int>()) { IncludeEngines = true }.IncludeDetails);
        // WDDM state: engines not asked for (background) is not "partial"
        Assert.Equal(SourceState.Live, Stage2Collector.WddmStatus(plain, enginesWanted: false).State);
    }
}
