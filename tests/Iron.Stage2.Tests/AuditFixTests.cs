using System.Text.Json;
using System.Text.Json.Nodes;
using Iron.Stage2;
using Iron.Stage2.HwInfo;
using IronPoc;

namespace Iron.Stage2.Tests;

/// <summary>IRON-01 (HWiNFO measurement time, not HTTP time) and IRON-03 (loopback transport boundary).</summary>
public class HwInfoFreshnessTests
{
    private static readonly Uri Url = new("http://127.0.0.1:8764/");
    private static readonly Dictionary<string, SdbMeta> Sdb = IronModel.ParseSdb(JsonDocument.Parse(FakeHwInfo.Sdb).RootElement.Clone());

    private sealed class ManualTime : TimeProvider
    {
        public long Now { get; set; } = 1_000_000;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
        public void Advance(double seconds) => Now += TimeSpan.FromSeconds(seconds).Ticks;
    }

    /// <summary>The RC3 fixture with HWiNFO's measurement time set to <paramref name="ts"/> (RS 110 ms before, RE 25 ms after).</summary>
    private static JsonElement Read(double ts, bool synthetic = true, bool ordered = true)
    {
        var n = JsonNode.Parse(FakeHwInfo.Read)!.AsObject();
        n["Timestamp RS ms"] = ts - 110;
        n["Timestamp ms"] = ts;
        n["Timestamp RE ms"] = ordered ? ts + 25 : ts - 50;
        if (!synthetic)
        {
            n.Remove("_notice");
            var sys = n.Select(p => p.Key).Where(k => k.StartsWith("System: Synthetic", StringComparison.Ordinal)).ToList();
            foreach (var k in sys)
            {
                n.Remove(k);
            }
        }

        return JsonDocument.Parse(n.ToJsonString()).RootElement.Clone();
    }

    [Fact]
    public void RepeatedMeasurementIsNotNewAndFrozenSensorsAreNotLive()
    {
        var time = new ManualTime();
        using var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: time);
        var seqs = new List<long>();
        // HWiNFO updates every 2 s, IRON polls every 1 s: every measurement is received twice (normal, still live)
        for (var i = 0; i < 6; i++)
        {
            src.Accept(Read(10_000 + i / 2 * 2000, synthetic: false), Sdb);
            Assert.Equal(SourceState.Live, src.Status.State);
            seqs.Add(src.Latest!.Sequence);
            time.Advance(1);
        }

        Assert.Equal([1L, 1, 2, 2, 3, 3], seqs); // a repeat is never a new measurement

        // the sensors freeze (HWiNFO's time stops) while HTTP keeps answering: stale after 6 s, values hidden
        for (var i = 0; i < 7; i++)
        {
            src.Accept(Read(14_000, synthetic: false), Sdb);
            time.Advance(1);
        }

        Assert.Equal(SourceState.Stale, src.Status.State);
        Assert.Contains("측정 시각", src.Status.Detail, StringComparison.Ordinal);
        Assert.Null(src.Latest);
        Assert.True(src.Stats.Frozen > 0);

        // sensors advance again: live at once
        src.Accept(Read(16_000, synthetic: false), Sdb);
        Assert.Equal(SourceState.Live, src.Status.State);
        Assert.Equal(4, src.Latest!.Sequence);
    }

    [Fact]
    public void NoNewResponseHidesValuesAfterThreeIntervals()
    {
        var time = new ManualTime();
        using var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: time);
        src.Accept(Read(10_000, synthetic: false), Sdb);
        Assert.NotNull(src.Latest);
        time.Advance(3.5);
        Assert.Null(src.Latest);
    }

    [Fact]
    public void RestartedHwInfoStartsOverAndDisorderIsDropped()
    {
        var time = new ManualTime();
        using var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: time);
        src.Accept(Read(500_000, synthetic: false), Sdb);
        time.Advance(1);
        // HWiNFO restarted: its time starts again near zero. One step back is not proof (re-audit): dropped, and the new series
        // is followed once it has shown three increasing measurement times
        src.Accept(Read(2_000, synthetic: false), Sdb);
        Assert.Equal(1, src.Stats.Invalid);
        time.Advance(1);
        src.Accept(Read(4_000, synthetic: false), Sdb);
        Assert.Equal(2, src.Stats.Invalid);
        Assert.Equal(500_000, src.Latest?.MeasuredMs ?? 500_000);
        time.Advance(1);
        src.Accept(Read(6_000, synthetic: false), Sdb);
        Assert.Equal(SourceState.Live, src.Status.State); // then the new series is followed, not refused forever
        Assert.Equal(6_000, src.Latest!.MeasuredMs);
        Assert.Equal(1, src.Latest.Generation);

        // RS <= TS <= RE broken: dropped, the previous values stay as they were
        time.Advance(1);
        src.Accept(Read(8_000, synthetic: false, ordered: false), Sdb);
        Assert.Equal(3, src.Stats.Invalid);
        Assert.Equal(6_000, src.Latest!.MeasuredMs);
    }

    [Fact]
    public void SyntheticFixtureIsNotShownAsRealSensors()
    {
        var time = new ManualTime();
        using var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: time);
        src.Accept(Read(10_000), Sdb);
        Assert.Equal(SourceState.Synthetic, src.Status.State);
        Assert.True(src.Latest!.Synthetic);
        Assert.Equal(64.8, src.Latest.CpuTctlC); // values flow (CI uses the fixture), marked as test data
    }

    [Theory]
    [InlineData("https://127.0.0.1:8764/")]
    [InlineData("http://user:secret@127.0.0.1:8764/")]
    [InlineData("http://127.0.0.1:8764/api/")]
    [InlineData("http://127.0.0.1:8764/?x=1")]
    [InlineData("http://192.168.0.10:8764/")]
    [InlineData("http://127.0.0.1:8080/")]
    public void OnlyPlainLoopbackHttpIsAccepted(string url) =>
        Assert.Throws<ArgumentException>(() => HwInfoRestSource.ValidateBase(new Uri(url)));

    [Fact]
    public void LoopbackIpv4AndIpv6AreAccepted()
    {
        HwInfoRestSource.ValidateBase(new Uri("http://127.0.0.1:8764/"));
        HwInfoRestSource.ValidateBase(new Uri("http://[::1]:8764/"));
        HwInfoRestSource.ValidateBase(new Uri("http://localhost:8764/"));
    }

    [Fact]
    public void TransportFollowsNoRedirectAndUsesNoProxy()
    {
        using var h = HwInfoRestSource.CreateHandler(TimeSpan.FromSeconds(1));
        Assert.False(h.AllowAutoRedirect);
        Assert.False(h.UseProxy);
        Assert.Null(h.Proxy);
        Assert.Equal(System.Net.DecompressionMethods.None, h.AutomaticDecompression);
    }

    [Fact]
    public async Task RedirectIsRefusedNotFollowed()
    {
        using var target = new LoopbackServer(_ => LoopbackServer.Response(200, "OK", FakeHwInfo.Sdb));
        using var redirector = new LoopbackServer(_ => LoopbackServer.Response(302, "Found", "", $"Location: http://127.0.0.1:{target.Port}/api/sensors/sdb"));
        using var src = new HwInfoRestSource(new Uri($"http://127.0.0.1:{redirector.Port}/"), TimeSpan.FromMilliseconds(500));
        src.Start();
        await Task.Delay(2500, TestContext.Current.CancellationToken);
        Assert.Equal(0, target.Hits);
        Assert.True(redirector.Hits > 0);
        Assert.Contains("리디렉션 거부", src.Status.Detail, StringComparison.Ordinal);
        Assert.Null(src.Latest);
    }

    [Fact]
    public async Task OversizedResponseIsRefused()
    {
        var big = "{\"x\":\"" + new string('a', HwInfoRestSource.MaxResponseBytes + 10) + "\"}";
        using var server = new LoopbackServer(_ => LoopbackServer.Response(200, "OK", big));
        using var src = new HwInfoRestSource(new Uri($"http://127.0.0.1:{server.Port}/"), TimeSpan.FromMilliseconds(500));
        src.Start();
        await Task.Delay(2000, TestContext.Current.CancellationToken);
        Assert.Null(src.Latest);
        Assert.Contains("너무 큽니다", src.Status.Detail, StringComparison.Ordinal);
    }
}

/// <summary>IRON-04 (a counter not read is not 0) and the identity / WDDM process-instance check.</summary>
public class WddmAndIdentityTests
{
    private static readonly DateTimeOffset Started = new(2026, 11, 30, 1, 2, 3, TimeSpan.Zero);

    private static PcControlCenter.GpuMemory.GpuMemorySnapshot Snapshot(bool enginesRead, bool? dedicatedRead, DateTimeOffset? start, params PcControlCenter.GpuMemory.GpuProcessMemory[] p) => new()
    {
        Timestamp = DateTimeOffset.UnixEpoch,
        Source = "test",
        EnginesRead = enginesRead,
        DedicatedProcessCountersRead = dedicatedRead,
        Adapters = [new PcControlCenter.GpuMemory.GpuAdapterMemory { Luid = 1, Info = new PcControlCenter.GpuMemory.GpuAdapterInfo(1, "NVIDIA GeForce RTX 5080", 0x10DE, 16L << 30, 0, false) }],
        Processes = p,
        ProcessTable = new Dictionary<int, PcControlCenter.GpuMemory.ProcessEntry>
        {
            [100] = new(100, 4, "python.exe", start, start is null ? PcControlCenter.GpuMemory.ProcessIdentityState.StartTimeUnavailable : PcControlCenter.GpuMemory.ProcessIdentityState.Verified),
        },
    };

    private static Iron.ProcessIdentity.ProcessIdentityInfo Identity(string image, long fileTime) => new()
    {
        Key = new Iron.ProcessIdentity.ProcessKey(100, fileTime),
        ImageName = image,
        Source = Iron.ProcessIdentity.IdentitySource.Native,
        Title = new Iron.ProcessIdentity.IdentityText(image, Iron.ProcessIdentity.IdentityConfidence.Confirmed, "test"),
        RedactedCommandLine = image + " --x",
    };

    [Fact]
    public void UnreadCountersAreNullNotZero()
    {
        var notRead = Composer.Processes(Snapshot(false, false, Started,
            new PcControlCenter.GpuMemory.GpuProcessMemory { ProcessId = 100, Luid = 1, DedicatedBytes = null, SharedBytes = 32L << 20 }), _ => null).Single();
        Assert.Null(notRead.DedicatedGb);
        Assert.Equal(0.03, notRead.SharedGb);
        Assert.Null(notRead.UtilizationPercent); // engines not read: unknown, not idle
        Assert.Equal("", notRead.Engine);

        var idle = Composer.Processes(Snapshot(true, true, Started,
            new PcControlCenter.GpuMemory.GpuProcessMemory { ProcessId = 100, Luid = 1, DedicatedBytes = 1L << 30, SharedBytes = 0, Engines = null }), _ => null).Single();
        Assert.Equal(1, idle.DedicatedGb);
        Assert.Equal(0, idle.SharedGb); // read and zero: a real 0
        Assert.Equal(0, idle.UtilizationPercent); // engines read, none for this process: idle
    }

    [Fact]
    public void FailedSeriesMakeWddmPartialAndAnEmptyListSaysWhy()
    {
        var ok = Snapshot(true, true, Started, new PcControlCenter.GpuMemory.GpuProcessMemory { ProcessId = 100, Luid = 1, DedicatedBytes = 1L << 30 });
        Assert.Equal(SourceState.Live, Stage2Collector.WddmStatus(ok, enginesWanted: true).State);

        var failed = Snapshot(false, false, Started) with
        {
            Issues = [new LocalAiPerf.Core.Hardware.SensorIssue("Windows PDH", "counters", LocalAiPerf.Core.Hardware.SensorStatus.Error, "PDH_CSTATUS_NO_COUNTER")],
        };
        var state = Stage2Collector.WddmStatus(failed, enginesWanted: true);
        Assert.Equal(SourceState.Partial, state.State);
        Assert.Contains("프로세스 전용 메모리", state.Detail, StringComparison.Ordinal);
        Assert.Contains("엔진 부하", state.Detail, StringComparison.Ordinal);
        Assert.Contains("PDH_CSTATUS_NO_COUNTER", state.Detail, StringComparison.Ordinal);

        var time = TimeProvider.System;
        var timed = new Timed<PcControlCenter.GpuMemory.GpuMemorySnapshot>(failed, time.GetTimestamp());
        SourceStatus[] sources =
        [
            new("NVML (GPU)", SourceState.Live), new("Windows CPU·RAM", SourceState.Live), state,
            new("디스크 읽기(PDH)", SourceState.Live), new("프로세스 식별", SourceState.Live), new("HWiNFO REST", SourceState.Off),
        ];
        var fresh = Stage2Collector.Fresh(time, null, TimeSpan.FromSeconds(1), timed, TimeSpan.FromSeconds(2), sources);
        Assert.StartsWith("WDDM 프로세스 메모리 카운터를 읽지 못해", fresh.ProcessesUnavailable, StringComparison.Ordinal);
        var frame = Composer.Compose(DateTimeOffset.UnixEpoch, null, false, fresh.GpuMemory, null, null, _ => null, fresh.Sources, fresh.ProcessesUnavailable);
        Assert.Empty(frame.Processes);
        Assert.Equal(fresh.ProcessesUnavailable, frame.ProcessesUnavailable); // not "no process uses the GPU"
    }

    [Fact]
    public void IdentityIsAttachedOnlyToTheSameProcessInstance()
    {
        var mem = new PcControlCenter.GpuMemory.GpuProcessMemory { ProcessId = 100, Luid = 1, DedicatedBytes = 1L << 30 };
        var same = Identity("python.exe", Started.ToFileTime());
        var earlier = Identity("python.exe", Started.AddMinutes(-5).ToFileTime()); // an earlier process that had PID 100

        var row = Composer.Processes(Snapshot(true, true, Started, mem), _ => same).Single();
        Assert.Same(same, row.Identity);
        Assert.Equal("python.exe --x", row.CommandLine);

        row = Composer.Processes(Snapshot(true, true, Started, mem), _ => earlier).Single();
        Assert.Null(row.Identity); // PID reused: no name, role or command line of the earlier process
        Assert.Equal("", row.CommandLine);

        // the WDDM reader could not read the creation time (protected process): only the same executable name is accepted
        row = Composer.Processes(Snapshot(true, true, null, mem), _ => earlier).Single();
        Assert.Same(earlier, row.Identity);
        row = Composer.Processes(Snapshot(true, true, null, mem), _ => Identity("node.exe", Started.ToFileTime())).Single();
        Assert.Null(row.Identity);
        Assert.Equal(0, row.StartTicks);
    }
}

/// <summary>IRON-08: shutdown waits for the reader threads, reports one that does not end, and releases nothing it still uses.</summary>
public class ShutdownTests
{
    [Fact]
    public void JoinReportsAThreadThatDoesNotEndInTime()
    {
        using var hold = new ManualResetEventSlim(false);
        var stuck = new Thread(() => hold.Wait()) { IsBackground = true, Name = "IRON processes" };
        var quick = new Thread(() => { }) { IsBackground = true, Name = "IRON hardware" };
        stuck.Start();
        quick.Start();
        var still = Stage2Collector.JoinAll([quick, stuck], TimeSpan.FromMilliseconds(200));
        Assert.Equal(["IRON processes"], still);
        hold.Set();
        Assert.True(stuck.Join(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void StartOnceDisposeTwiceAndNothingAfterDispose()
    {
        var collector = new Stage2Collector(new Stage2Options { HwInfoUrl = null, HardwareInterval = TimeSpan.FromMilliseconds(200), ProcessInterval = TimeSpan.FromMilliseconds(200) });
        collector.Start();
        collector.Start(); // no second set of threads
        var deadline = Environment.TickCount64 + 5000; // the first pass (NVML, counters) can be slow on a busy runner
        while (collector.Stats.HardwareReads == 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(50);
        }

        Assert.True(collector.Stats.HardwareReads > 0);
        collector.Dispose();
        Assert.Equal("정상 종료", collector.ShutdownReport);
        var reads = collector.Stats.HardwareReads;
        collector.Dispose(); // idempotent
        collector.Start(); // nothing starts after Dispose
        Thread.Sleep(400);
        Assert.Equal(reads, collector.Stats.HardwareReads); // no read was published after shutdown
    }
}
