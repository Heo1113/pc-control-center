using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Iron.Stage2.HwInfo;
using IronPoc;
using Xunit;

namespace Iron.Stage2.Tests;

/// <summary>
/// Freshness of the Windows disk list behind the NVMe drive mapping (RC3.5 cache fix). The fixture has two NVMe disks:
/// C: (disk 0, max 43 °C) and G: (disk 1, max 38 °C). The NVMe max shows which of them counts: 43 = both or C: only,
/// 38 = G: only, null = none. HWiNFO is read once a second on a virtual clock.
/// </summary>
public class DiskInventoryCacheTests
{
    internal static readonly Uri Url = new("http://127.0.0.1:8764/");
    internal const string GroupC = "S.M.A.R.T.: SSD A 4TB [C:]";

    /// <summary>A Windows disk list the test can change (bus type of a disk, a disk removed, reads that fail).</summary>
    internal sealed class Windows
    {
        private readonly DiskInventory _base = RealSensorMappingTests.Disks("real_ko")();
        public int? BusOfC { get; set; } = 17;
        public bool CRemoved { get; set; }
        public int FailNext { get; set; }
        public int Loads;

        /// <summary>When set, a read blocks here (Windows not answering) until the test sets it.</summary>
        public ManualResetEventSlim? Hold { get; set; }
        public ManualResetEventSlim Entered { get; } = new();

        /// <summary>Runs at the end of a read, after Windows answered and before the cache takes the result.</summary>
        public Action? AfterAnswer { get; set; }

        public DiskInventory Read()
        {
            Interlocked.Increment(ref Loads);
            var fail = FailNext > 0;
            if (fail)
            {
                FailNext--;
            }

            // what Windows says is taken when the read starts; a change while it is held is not in this answer
            var disks = _base.Disks
                .Where(d => !(CRemoved && d.Number == 0))
                .Select(d => d.Number == 0 ? d with { BusType = BusOfC } : d)
                .ToList();
            Entered.Set();
            Hold?.Wait(TimeSpan.FromSeconds(30));
            if (fail)
            {
                throw new IOException("disk list read failed (test)");
            }

            var inv = new DiskInventory(disks);
            AfterAnswer?.Invoke();
            return inv;
        }
    }

    /// <summary>The HWiNFO side: the fixture read with C:'s group present or not, the measurement time moving forward.</summary>
    internal sealed class Hw : IDisposable
    {
        private readonly string _read = RealSensorMappingTests.Fx("real_ko", "read");
        private double _ts = 10_000;
        public bool CGroup { get; set; } = true;

        /// <summary>No S.M.A.R.T. group at all (every drive group gone from HWiNFO for a moment).</summary>
        public bool NoGroups { get; set; }
        public ScriptedHwInfo Handler { get; } = new() { Sdb = RealSensorMappingTests.Fx("real_ko", "sdb") };

        public Hw() => Handler.Next = () =>
        {
            var n = JsonNode.Parse(_read)!.AsObject();
            if (!CGroup)
            {
                n.Remove(GroupC);
            }

            if (NoGroups)
            {
                foreach (var k in n.Select(p => p.Key).Where(k => k.StartsWith("S.M.A.R.T.", StringComparison.Ordinal)).ToList())
                {
                    n.Remove(k);
                }
            }

            var b = n["Timestamp ms"]!.GetValue<double>();
            foreach (var k in new[] { "Timestamp RS ms", "Timestamp ms", "Timestamp RE ms" })
            {
                n[k] = _ts + (n[k]!.GetValue<double>() - b);
            }

            _ts += 1000;
            return ScriptedHwInfo.Json(n.ToJsonString());
        };

        public void Dispose() => Handler.Dispose();
    }

    internal sealed class Rig : IDisposable
    {
        public StepTime Time { get; } = new();
        public Windows Win { get; } = new();
        public Hw Hw { get; } = new();
        public HwInfoRestSource Src { get; }
        public double Clock { get; private set; }

        public Rig() => Src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: Time, handler: Hw.Handler, disks: Win.Read);

        /// <summary>One HWiNFO read at the current second; returns the NVMe max it produced.</summary>
        public async Task<double?> Poll()
        {
            await Src.PollOnceAsync(TestContext.Current.CancellationToken);
            return Src.Read().Values!.NvmeMaxTempC;
        }

        /// <summary>Moves the clock one second, then reads.</summary>
        public async Task<double?> Tick()
        {
            Time.Advance(1);
            Clock += 1;
            return await Poll();
        }

        public void Dispose()
        {
            Src.Dispose();
            Hw.Dispose();
        }
    }

    private static string? ClassOfC(HwInfoRestSource s) => s.Drives?.Single(d => d.Sensor == GroupC).Class;

    // ---------- same drive groups, the disk behind them changed (no Windows event reached the cache) ----------

    [Fact]
    public async Task SameGroup_Bus17To11_IsSeenAtTheTtl()
    {
        using var r = new Rig();
        Assert.Equal(43.0, await r.Poll()); // t=0, first read: both NVMe
        for (var i = 0; i < 10; i++)
        {
            await r.Tick();
        }

        r.Win.BusOfC = 11; // C: is now on SATA, the HWiNFO group name did not change
        while (r.Clock < 59)
        {
            Assert.Equal(43.0, await r.Tick()); // within the TTL the list read at t=0 is used
        }

        Assert.Equal(38.0, await r.Tick()); // t=60: read again, C: is not counted
        Assert.Equal("NOT_NVME", ClassOfC(r.Src));
        Assert.Equal(2, r.Win.Loads);
        Assert.Equal("TTL", r.Src.DiskCache.LastReason);
    }

    [Fact]
    public async Task SameGroup_Bus11To17_IsSeenAtTheTtl()
    {
        using var r = new Rig();
        r.Win.BusOfC = 11;
        Assert.Equal(38.0, await r.Poll());
        r.Win.BusOfC = 17;
        while (r.Clock < 59)
        {
            Assert.Equal(38.0, await r.Tick());
        }

        Assert.Equal(43.0, await r.Tick());
        Assert.Equal("NVME", ClassOfC(r.Src));
    }

    [Fact]
    public async Task SameGroup_BusChange_WithDeviceEvent_IsSeenOnTheNextRead()
    {
        using var r = new Rig();
        await r.Poll();
        for (var i = 0; i < 10; i++)
        {
            await r.Tick();
        }

        r.Win.BusOfC = 11;
        r.Src.InvalidateDiskList("장치 변경");
        Assert.Equal(38.0, await r.Tick()); // t=11: 11 s since the last read ≥ the 5 s gap: read at once
        Assert.Equal("장치 변경", r.Src.DiskCache.LastReason);
        Assert.Null(r.Src.DiskCache.Pending);
    }

    [Fact]
    public async Task EventWithinTheGap_CountsNothingUntilTheListIsReadAgain()
    {
        using var r = new Rig();
        Assert.Equal(43.0, await r.Poll()); // t=0
        r.Win.BusOfC = 11;
        r.Src.InvalidateDiskList("절전 복귀");
        for (var t = 1; t <= 4; t++)
        {
            Assert.Null(await r.Tick()); // the old list (C: = NVMe) is out of date: not used
            Assert.Equal("BUS_UNCONFIRMED", r.Src.Mapping!.Single(m => m.Item == "NVMe 최대 기본 온도").State);
            Assert.Contains("갱신 대기", r.Src.Mapping!.Single(m => m.Item == "NVMe 최대 기본 온도").Reason, StringComparison.Ordinal);
            Assert.Equal("절전 복귀", r.Src.DiskCache.Pending);
        }

        Assert.Equal(38.0, await r.Tick()); // t=5
        Assert.Equal(2, r.Win.Loads);
    }

    // ---------- drive groups changed ----------

    [Fact]
    public async Task RemoveAndReconnect()
    {
        using var r = new Rig();
        await r.Poll();
        for (var i = 0; i < 9; i++)
        {
            await r.Tick();
        }

        // t=10: C: unplugged; Windows and HWiNFO both drop it
        r.Win.CRemoved = true;
        r.Hw.CGroup = false;
        Assert.Equal(38.0, await r.Tick());
        Assert.Equal(2, r.Win.Loads);
        Assert.Equal("드라이브 그룹 변경", r.Src.DiskCache.LastReason);
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(38.0, await r.Tick());
        }

        // t=20: plugged back into a SATA port: same name, other bus
        r.Win.CRemoved = false;
        r.Win.BusOfC = 11;
        r.Hw.CGroup = true;
        Assert.Equal(38.0, await r.Tick());
        Assert.Equal("NOT_NVME", ClassOfC(r.Src));
        Assert.Equal(3, r.Win.Loads);
    }

    [Fact]
    public async Task ReconnectedWithinTheGap_OldListIsNotUsed()
    {
        using var r = new Rig();
        await r.Poll(); // t=0
        r.Win.CRemoved = true;
        r.Hw.CGroup = false;
        await r.Tick();
        await r.Tick();
        await r.Tick();
        await r.Tick();
        Assert.Equal(38.0, await r.Tick()); // t=5: read, C: gone
        r.Win.CRemoved = false;
        r.Win.BusOfC = 11; // came back on SATA
        r.Hw.CGroup = true;
        for (var t = 6; t <= 9; t++)
        {
            Assert.Null(await r.Tick()); // groups changed 1–4 s after a read: nothing counted, the t=5 list is not used
        }

        Assert.Equal(38.0, await r.Tick()); // t=10
        Assert.Equal("NOT_NVME", ClassOfC(r.Src));
    }

    [Fact]
    public async Task GroupChangeThenBack()
    {
        using var r = new Rig();
        await r.Poll();
        for (var i = 0; i < 9; i++)
        {
            await r.Tick();
        }

        r.Hw.CGroup = false; // t=10: C: group missing for a moment
        Assert.Equal(38.0, await r.Tick());
        Assert.Equal(2, r.Win.Loads);
        r.Hw.CGroup = true; // t=11: back; meanwhile C: went to SATA
        r.Win.BusOfC = 11;
        for (var t = 11; t <= 14; t++)
        {
            Assert.Null(await r.Tick()); // not the t=0 mapping, not the t=10 one
        }

        Assert.Equal(38.0, await r.Tick()); // t=15
        Assert.Equal("NOT_NVME", ClassOfC(r.Src));
        Assert.Equal(3, r.Win.Loads);
    }

    // ---------- TTL boundary (cache alone) ----------

    [Fact]
    public void TtlBoundary()
    {
        var time = new StepTime();
        var loads = 0;
        var cache = new DiskInventoryCache(() => { loads++; return new DiskInventory([]); }, time);
        string[] g = [GroupC];
        cache.For(g);
        time.Advance(59.9);
        cache.For(g);
        Assert.Equal(1, loads);
        Assert.Equal(59.9, cache.Status.AgeSeconds);
        time.Advance(0.1);
        cache.For(g);
        Assert.Equal(2, loads);
        Assert.Equal(0, cache.Status.AgeSeconds);
    }

    // ---------- failures ----------

    [Fact]
    public async Task FailureThenRecovery()
    {
        using var r = new Rig();
        r.Win.FailNext = 2;
        Assert.Null(await r.Poll()); // t=0 fails
        Assert.StartsWith("오류: IOException", r.Src.DiskCache.LastResult, StringComparison.Ordinal);
        while (r.Clock < 15)
        {
            Assert.Null(await r.Tick());
        }

        Assert.Equal(2, r.Win.Loads); // t=15 retried, failed again
        Assert.Equal("실패 재시도", r.Src.DiskCache.LastReason);
        while (r.Clock < 29)
        {
            Assert.Null(await r.Tick());
        }

        Assert.Equal(43.0, await r.Tick()); // t=30: recovered
        Assert.Equal(3, r.Win.Loads);
        Assert.Equal("OK 2개", r.Src.DiskCache.LastResult);
    }

    [Fact]
    public async Task FailureAtTheTtl_DoesNotKeepTheOldList()
    {
        using var r = new Rig();
        Assert.Equal(43.0, await r.Poll());
        while (r.Clock < 59)
        {
            await r.Tick();
        }

        r.Win.FailNext = 1;
        Assert.Null(await r.Tick()); // t=60: the TTL read failed: the t=0 list is not used for longer
        Assert.Equal("BUS_UNCONFIRMED", r.Src.Mapping!.Single(m => m.Item == "NVMe 최대 기본 온도").State);
        while (r.Clock < 74)
        {
            Assert.Null(await r.Tick());
        }

        Assert.Equal(43.0, await r.Tick()); // t=75
    }

    [Fact]
    public async Task IncompleteList_CountsNothing()
    {
        using var r = new Rig();
        var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: r.Time, handler: r.Hw.Handler,
            disks: () => new DiskInventory([], "디스크 목록 불완전: 디스크 장치 2개 중 1개를 질의하지 못함"));
        using (src)
        {
            await src.PollOnceAsync(TestContext.Current.CancellationToken);
            Assert.Null(src.Read().Values!.NvmeMaxTempC);
            Assert.All(src.Drives!, d => Assert.NotEqual("NVME", d.Class));
            Assert.Contains("불완전", src.Mapping!.Single(m => m.Item == "NVMe 최대 기본 온도").Reason, StringComparison.Ordinal);
        }
    }

    // ---------- 12 hours on the virtual clock ----------

    [Fact]
    public void TwelveHours_SameGroups()
    {
        var time = new StepTime();
        var loads = 0;
        var cache = new DiskInventoryCache(() => { loads++; return new DiskInventory([]); }, time);
        string[] g = [GroupC];
        var maxAge = 0.0;
        for (var s = 0; s < 12 * 3600; s++)
        {
            cache.For(g);
            maxAge = Math.Max(maxAge, cache.Status.AgeSeconds!.Value);
            time.Advance(1);
        }

        Assert.Equal(720, loads); // t = 0, 60, …, 43140
        Assert.Equal(59.0, maxAge); // never older than the TTL
        Assert.Equal(720, cache.Status.Loads);
    }

    [Fact]
    public void TwelveHours_EventStorms()
    {
        // a USB hub or a sleep/resume every 10 minutes, each sending 20 device-change messages within a second
        var time = new StepTime();
        var loads = 0;
        var cache = new DiskInventoryCache(() => { loads++; return new DiskInventory([]); }, time);
        string[] g = [GroupC];
        for (var s = 0; s < 12 * 3600; s++)
        {
            if (s % 600 == 300)
            {
                for (var k = 0; k < 20; k++)
                {
                    cache.Invalidate("장치 변경");
                }
            }

            cache.For(g);
            time.Advance(1);
        }

        // 720 TTL reads; each storm adds one read (never 20), and resets the TTL clock
        Assert.InRange(loads, 720, 720 + 72);
        Assert.Equal(72 * 20, cache.Status.Invalidations);
        Assert.InRange(loads, 0, 12 * 3600 / 5); // never more than one read per gap
    }

    [Fact]
    public async Task OneHourThroughTheSource()
    {
        using var r = new Rig();
        await r.Poll();
        var maxAge = 0.0;
        while (r.Clock < 3600)
        {
            Assert.Equal(43.0, await r.Tick());
            maxAge = Math.Max(maxAge, r.Src.DiskCache.AgeSeconds!.Value);
        }

        Assert.Equal(61, r.Win.Loads); // t = 0, 60, …, 3600
        Assert.True(maxAge < 60, $"age {maxAge}");
        Assert.Equal(61, r.Src.Stats.DiskListReads);
    }

    // ---------- concurrency and shutdown ----------

    [Fact]
    public async Task ConcurrentCallers_OneRead()
    {
        var time = new StepTime();
        var loads = 0;
        var cache = new DiskInventoryCache(() => { Interlocked.Increment(ref loads); Thread.Sleep(50); return new DiskInventory([]); }, time);
        string[] g = [GroupC];
        cache.For(g);
        time.Advance(61);
        using var go = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() => { go.Wait(TestContext.Current.CancellationToken); return cache.For(g); }, TestContext.Current.CancellationToken)).ToArray();
        go.Set();
        var results = await Task.WhenAll(tasks);
        Assert.Equal(2, loads);
        Assert.All(results, x => Assert.Same(results[0], x));
    }

    [Fact]
    public async Task Close_NeverWaitsForARunningRead_AndItsResultIsNotUsed()
    {
        var time = new StepTime();
        var loads = 0;
        using var inRead = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var cache = new DiskInventoryCache(() =>
        {
            Interlocked.Increment(ref loads);
            inRead.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return new DiskInventory([]);
        }, time);
        string[] g = [GroupC];
        var first = Task.Run(() => cache.For(g), TestContext.Current.CancellationToken);
        Assert.True(inRead.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var sw = Stopwatch.StartNew();
        Assert.True(cache.Close()); // a read was running
        cache.Invalidate("장치 변경");
        Assert.True(sw.ElapsedMilliseconds < 500, $"{sw.ElapsedMilliseconds} ms");
        release.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first); // the waiting caller gets no list
        time.Advance(120);
        Assert.Throws<OperationCanceledException>(() => cache.For(g));
        Assert.Equal(1, loads);
        Assert.Equal(1, cache.Status.Discarded);
        Assert.Null(cache.Last); // the late result never became the list in use
    }

    [Fact]
    public async Task SourceDispose_NoReadAfterwards()
    {
        var r = new Rig();
        await r.Poll();
        r.Src.Dispose();
        r.Time.Advance(120);
        r.Src.InvalidateDiskList("장치 변경");
        Assert.Equal(1, r.Win.Loads);
        r.Hw.Dispose();
    }

    [Fact]
    public void InvalidateBeforeTheFirstRead_IsHarmless()
    {
        var time = new StepTime();
        var loads = 0;
        var cache = new DiskInventoryCache(() => { loads++; return new DiskInventory([]); }, time);
        cache.Invalidate("장치 변경");
        cache.For([GroupC]);
        Assert.Equal(1, loads);
        Assert.Null(cache.Status.Pending);
        Assert.Equal("첫 조회", cache.Status.LastReason);
    }

    [Fact]
    public void NoDriveGroup_NoRead_EvenWhenInvalidated()
    {
        var time = new StepTime();
        var loads = 0;
        var cache = new DiskInventoryCache(() => { loads++; return new DiskInventory([]); }, time);
        cache.Invalidate("장치 변경");
        Assert.Null(cache.For([]));
        Assert.Equal(0, loads);
    }

    // ---------- diagnostics ----------

    [Fact]
    public async Task DiagnosticsAreInProbeShape()
    {
        using var r = new Rig();
        await r.Poll();
        await r.Tick();
        r.Src.InvalidateDiskList("장치 변경");
        var s = r.Src.DiskCache;
        Assert.Equal(1.0, s.AgeSeconds);
        Assert.Equal("OK 2개", s.LastResult);
        Assert.Equal(1, s.Loads);
        Assert.Equal("첫 조회", s.LastReason);
        Assert.Equal(1, s.Invalidations);
        Assert.Equal("장치 변경", s.Pending);
        Assert.NotNull(s.LastLoadMs);
        Assert.NotNull(s.MaxLoadMs);
        var json = JsonSerializer.Serialize(s, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var k in new[] { "ageSeconds", "lastResult", "loads", "lastReason", "invalidations", "pending", "lastLoadMs", "maxLoadMs" })
        {
            Assert.Contains($"\"{k}\"", json, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("FAKE-SN", json, StringComparison.Ordinal); // no serial in diagnostics
    }

    // ---------- real Windows cost ----------

    /// <summary>On Windows (CI runner, user's PC): how long one disk list read takes. The numbers go to disk-read-cost.json
    /// next to the test assembly; the CI prints them. On Linux the test only checks it is skipped cleanly.</summary>
    [Fact]
    public void RealWindowsReadCost()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var first = Stopwatch.StartNew();
        var inv = Windows_Read();
        var firstMs = first.Elapsed.TotalMilliseconds;
        var times = new List<double>();
        for (var i = 0; i < 30; i++)
        {
            var sw = Stopwatch.StartNew();
            var x = Windows_Read();
            times.Add(sw.Elapsed.TotalMilliseconds);
            Assert.Null(x.Error);
        }

        times.Sort();
        var report = new
        {
            disks = inv.Disks.Count,
            error = inv.Error,
            firstMs = Math.Round(firstMs, 2),
            runs = times.Count,
            medianMs = Math.Round(times[times.Count / 2], 2),
            p95Ms = Math.Round(times[(int)(times.Count * 0.95)], 2),
            maxMs = Math.Round(times[^1], 2),
            readsPer12h = 720,
            msPer12hAtMedian = Math.Round(times[times.Count / 2] * 720, 1),
        };
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "disk-read-cost.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Assert.Null(inv.Error);
        Assert.True(times[times.Count / 2] < 1000, $"median {times[times.Count / 2]} ms");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static DiskInventory Windows_Read() => Iron.Stage2.Windows.DiskInventoryReader.Read();
}
