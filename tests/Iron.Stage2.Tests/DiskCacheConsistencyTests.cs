using System.Diagnostics;
using System.Text.Json;
using Iron.Stage2.HwInfo;
using IronPoc;
using Xunit;
using static Iron.Stage2.Tests.DiskInventoryCacheTests;

namespace Iron.Stage2.Tests;

/// <summary>
/// The user's run 20 conditions (run20-cache-cases.json) and the three defects their run 21 verification found
/// (independent-edge-cases.json): every drive group gone and back under the same name, an invalidation while a read runs, and
/// shutdown while a read hangs. Plus invalidation at each point between the read and the published frame.
/// </summary>
public class DiskCacheConsistencyTests
{
    private static JsonElement Case(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "cache", file))).RootElement.Clone();

    private const string GroupA = "S.M.A.R.T.: Drive A [C:]";
    private const string GroupB = "S.M.A.R.T.: Drive B [D:]";

    /// <summary>Disk 0 = A (bus as set), disk 1 = B (NVMe). Groups by count as in the case files: 0 none, 1 A, 2 A and B.</summary>
    private sealed class Disks
    {
        public int? BusA { get; set; } = 17;
        public bool Fail { get; set; }
        public int Loads;

        public DiskInventory Read()
        {
            Interlocked.Increment(ref Loads);
            return Fail
                ? throw new IOException("read error")
                : new DiskInventory([new DiskInfo(0, "A", "A", null, BusA, ["C"]), new DiskInfo(1, "B", "B", null, 17, ["D"])]);
        }

        public static string[] Groups(int count) => count switch { 0 => [], 1 => [GroupA], _ => [GroupA, GroupB] };
    }

    private static int? BusOfA(DiskInventory? inv) => inv is null || inv.Error is not null ? null : inv.Disks.FirstOrDefault(d => d.Number == 0)?.BusType;

    // ---------- run20-cache-cases.json (8 changes + 3 failure points) ----------

    [Fact]
    public void Run20ChangeCases_NeverAnOldBus()
    {
        var steps = Case("run20-cache-cases.json").GetProperty("changeCases").EnumerateArray().ToList();
        Assert.Equal(8, steps.Count);
        var time = new StepTime();
        var disks = new Disks();
        var cache = new DiskInventoryCache(disks.Read, time);
        var at = 0.0;
        var got = new List<int?>();
        var loads = new List<int>();
        foreach (var s in steps)
        {
            var sec = s.GetProperty("seconds").GetDouble();
            time.Advance(sec - at);
            at = sec;
            var actual = s.GetProperty("actualA").GetInt32();
            disks.BusA = actual;
            var bus = BusOfA(cache.For(Disks.Groups(s.GetProperty("groupCount").GetInt32())));
            Assert.True(bus is null || bus == actual, $"{s.GetProperty("step").GetString()} at {sec} s: returned bus {bus}, Windows says {actual}");
            got.Add(bus);
            loads.Add(disks.Loads);
        }

        // 0 first · 120 TTL · 121 group added 1 s after a read (waits) · 130 group removed (reads) · 140 no group (not read,
        // remembered) · 180 group back after none (reads again) · 181 same · 1981 TTL
        Assert.Equal(new int?[] { 17, 11, null, 17, null, 17, 17, 11 }, got);
        Assert.Equal([1, 2, 2, 3, 3, 4, 4, 5], loads);
    }

    [Fact]
    public void Run20FailureRecovery()
    {
        var points = Case("run20-cache-cases.json").GetProperty("failureRecovery").EnumerateArray().Select(p => p.GetProperty("seconds").GetDouble()).ToList();
        Assert.Equal([0.0, 59, 60], points);
        var time = new StepTime();
        var disks = new Disks { Fail = true };
        var cache = new DiskInventoryCache(disks.Read, time);
        Assert.NotNull(cache.For([GroupA])!.Error); // 0: read error
        disks.Fail = false;
        time.Advance(59);
        Assert.Equal(17, BusOfA(cache.For([GroupA]))); // 59: retried (≥ 15 s) and recovered
        time.Advance(1);
        Assert.Equal(17, BusOfA(cache.For([GroupA]))); // 60: recovered, not read again
        Assert.Equal(2, disks.Loads);
    }

    [Fact]
    public void RetryBoundary_14And15Seconds()
    {
        var b = Case("independent-edge-cases.json").GetProperty("retryBoundary").EnumerateArray().Select(p => p.GetProperty("sec").GetDouble()).ToList();
        Assert.Equal([0.0, 14, 15], b);
        var time = new StepTime();
        var disks = new Disks { Fail = true };
        var cache = new DiskInventoryCache(disks.Read, time);
        cache.For([GroupA]);
        disks.Fail = false;
        time.Advance(14);
        Assert.NotNull(cache.For([GroupA])!.Error);
        Assert.Equal(1, disks.Loads);
        time.Advance(1);
        Assert.Equal(17, BusOfA(cache.For([GroupA])));
        Assert.Equal(2, disks.Loads);
    }

    // ---------- defect 1: every drive group gone, back under the same name ----------

    [Fact]
    public void AllGroupsGoneAndBack_Cache()
    {
        var rows = Case("independent-edge-cases.json").GetProperty("disappearance").EnumerateArray().ToList();
        var time = new StepTime();
        var disks = new Disks();
        var cache = new DiskInventoryCache(disks.Read, time);
        var at = 0.0;
        foreach (var r in rows)
        {
            var sec = r.GetProperty("sec").GetDouble();
            time.Advance(sec - at);
            at = sec;
            disks.BusA = r.GetProperty("actual").GetInt32();
            var bus = BusOfA(cache.For(Disks.Groups(r.GetProperty("groups").GetInt32())));
            Assert.True(bus is null || bus == disks.BusA, $"{sec} s: returned bus {bus}, Windows says {disks.BusA} (run 21 returned {r.GetProperty("returned")})");
        }

        Assert.Equal(2, disks.Loads); // 0 and 11 (the TTL at 60 is counted from 11)
        Assert.Equal("드라이브 그룹 없음", cache.Status.LastReason);
    }

    [Fact]
    public async Task AllGroupsGoneAndBack_Source_NoWindowsEvent()
    {
        using var r = new Rig();
        Assert.Equal(43.0, await r.Poll());
        while (r.Clock < 9)
        {
            await r.Tick();
        }

        r.Hw.NoGroups = true; // t=10: HWiNFO lists no drive group; meanwhile C: moved to SATA
        r.Win.BusOfC = 11;
        Assert.Null(await r.Tick());
        Assert.Equal(1, r.Win.Loads); // nothing read without a group
        r.Hw.NoGroups = false; // t=11: the same names are back
        Assert.Equal(38.0, await r.Tick());
        Assert.Equal("NOT_NVME", r.Src.Drives!.Single(d => d.Sensor == GroupC).Class);
        Assert.Equal(2, r.Win.Loads);
    }

    // ---------- defect 2: invalidated while a read runs, and every point up to the published frame ----------

    [Fact]
    public async Task InvalidatedDuringTheFirstRead_TheFrameShowsNoNvme_CpuStays()
    {
        var expected = Case("independent-edge-cases.json").GetProperty("inFlight").GetProperty("publish").EnumerateArray()
            .Select(p => (p.GetProperty("sec").GetInt32(), p.GetProperty("frame").GetProperty("nvme"))).ToList();
        Assert.Equal([0, 1, 4, 5], expected.Select(e => e.Item1));
        using var r = new Rig();
        using var hold = new ManualResetEventSlim();
        r.Win.Hold = hold;
        var poll = Task.Run(() => r.Src.PollOnceAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Assert.True(r.Win.Entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        r.Win.BusOfC = 11; // Windows changed after the read took its answer
        var sw = Stopwatch.StartNew();
        r.Src.InvalidateDiskList("장치 변경");
        Assert.True(sw.ElapsedMilliseconds < 200, $"Invalidate waited {sw.ElapsedMilliseconds} ms");
        r.Win.Hold = null;
        hold.Set();
        await poll;
        var (v, st) = r.Src.Read();
        Assert.Null(v!.NvmeMaxTempC); // run 21 published 43 °C Live here
        Assert.DoesNotContain(v.Drives!, d => d.Class == "NVME");
        Assert.Equal(SourceState.Live, st.State);
        Assert.Equal((42.9, 30.0), (v.CpuTctlC, v.CpuPackagePowerW));
        Assert.Equal(1, r.Src.DiskCache.Discarded);
        for (var t = 1; t <= 4; t++)
        {
            Assert.Null(await r.Tick());
        }

        Assert.Equal(38.0, await r.Tick()); // t=5, the gap after the thrown-away read
        Assert.Equal(2, r.Win.Loads);
        Assert.Equal(6, r.Src.Clock.Sequence); // the measurement clock counted every frame (t = 0…5)
    }

    public enum When
    {
        BeforeTheRead,
        DuringTheRead,
        RightAfterWindowsAnswered,
        JustBeforePublish,
        AfterPublish,
    }

    [Theory]
    [InlineData(When.BeforeTheRead)]
    [InlineData(When.DuringTheRead)]
    [InlineData(When.RightAfterWindowsAnswered)]
    [InlineData(When.JustBeforePublish)]
    [InlineData(When.AfterPublish)]
    public async Task InvalidationAtEachPoint_NoOldNvmeAfterIt(When when)
    {
        var ct = TestContext.Current.CancellationToken;
        using var r = new Rig();
        Assert.Equal(43.0, await r.Poll());
        while (r.Clock < 59)
        {
            await r.Tick();
        }

        // t=60: the TTL read; C: moves to SATA, Windows reports the move and the cache is invalidated at the chosen point
        r.Time.Advance(1);
        var seqBefore = r.Src.Clock.Sequence;
        using var hold = new ManualResetEventSlim();
        var invalidated = false;
        void Move()
        {
            if (invalidated)
            {
                return;
            }

            invalidated = true;
            r.Win.BusOfC = 11;
            r.Src.InvalidateDiskList("장치 변경");
        }

        switch (when)
        {
            case When.BeforeTheRead:
                Move();
                break;
            case When.DuringTheRead:
                r.Win.Hold = hold;
                r.Win.Entered.Reset();
                break;
            case When.RightAfterWindowsAnswered:
                r.Win.AfterAnswer = Move;
                break;
            case When.JustBeforePublish:
                r.Src.BeforePublish = Move;
                break;
        }

        var poll = Task.Run(() => r.Src.PollOnceAsync(ct), ct);
        if (when == When.DuringTheRead)
        {
            Assert.True(r.Win.Entered.Wait(TimeSpan.FromSeconds(5), ct));
            Move();
            r.Win.Hold = null;
            hold.Set();
        }

        await poll;
        r.Win.AfterAnswer = null;
        r.Src.BeforePublish = null;
        if (when == When.AfterPublish)
        {
            Assert.Equal(43.0, r.Src.Read().Values!.NvmeMaxTempC); // the TTL read still saw NVMe
            Move();
        }

        var (v, st) = r.Src.Read();
        // from the moment the invalidation returned, no frame shows C: as NVMe with the old list
        if (when == When.BeforeTheRead)
        {
            Assert.Equal(38.0, v!.NvmeMaxTempC); // 60 s since the last read: read at once with the new bus
        }
        else
        {
            Assert.Null(v!.NvmeMaxTempC);
            Assert.DoesNotContain(v.Drives!, d => d.Class == "NVME");
        }

        Assert.Equal(SourceState.Live, st.State);
        Assert.Equal((42.9, 30.0), (v.CpuTctlC, v.CpuPackagePowerW)); // CPU values are not cleared
        Assert.Equal(seqBefore + 1, r.Src.Clock.Sequence);           // nor the measurement clock
        for (var i = 0; i < 6; i++)
        {
            var n = await r.Tick();
            Assert.True(n is null or 38.0, $"{when}: {n}"); // never 43 again
        }

        Assert.Equal(38.0, r.Src.Read().Values!.NvmeMaxTempC);
        Assert.Equal("NOT_NVME", r.Src.Drives!.Single(d => d.Sensor == GroupC).Class);
    }

    [Fact]
    public async Task ManyInvalidationsDuringOneRead_OneThrownAwayRead_OneNewRead()
    {
        using var r = new Rig();
        using var hold = new ManualResetEventSlim();
        r.Win.Hold = hold;
        var poll = Task.Run(() => r.Src.PollOnceAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Assert.True(r.Win.Entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        for (var i = 0; i < 50; i++)
        {
            r.Src.InvalidateDiskList("장치 변경");
        }

        r.Win.Hold = null;
        hold.Set();
        await poll;
        for (var t = 0; t < 10; t++)
        {
            await r.Tick();
        }

        Assert.Equal(2, r.Win.Loads);
        Assert.Equal(1, r.Src.DiskCache.Discarded);
        Assert.Equal(50, r.Src.DiskCache.Invalidations);
    }

    // ---------- defect 3: shutdown while a read hangs ----------

    [Fact]
    public async Task DisposeWhileTheReadHangs_ReturnsAtOnce_NothingPublishedLater()
    {
        var ct = TestContext.Current.CancellationToken;
        var r = new Rig();
        Assert.Equal(43.0, await r.Poll());
        while (r.Clock < 60)
        {
            await r.Tick();
        }

        // t=61: the next TTL-free poll; force a read with an event and hold it (Windows not answering)
        using var hold = new ManualResetEventSlim();
        r.Time.Advance(5);
        r.Src.InvalidateDiskList("장치 변경");
        r.Win.Hold = hold;
        r.Win.Entered.Reset();
        var poll = Task.Run(() => r.Src.PollOnceAsync(ct), ct);
        Assert.True(r.Win.Entered.Wait(TimeSpan.FromSeconds(5), ct));
        var before = r.Src.Clock;
        var sw = Stopwatch.StartNew();
        r.Src.Dispose();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Dispose took {sw.ElapsedMilliseconds} ms (run 21: > 3.3 s)");
        Assert.Equal(HwInfoRestSource.PollOutcome.Stopped, await poll.WaitAsync(TimeSpan.FromSeconds(2), ct));
        sw.Restart();
        r.Src.Dispose(); // again
        Assert.True(sw.ElapsedMilliseconds < 100);
        var status = r.Src.DiskCache;
        Assert.Contains("정상 종료", status.Shutdown, StringComparison.Ordinal);
        Assert.Contains("기다리지 않음", status.Shutdown, StringComparison.Ordinal);
        Assert.NotNull(status.InFlightSeconds);

        // Windows answers after the shutdown: the result is not used and nothing is published
        r.Win.BusOfC = 11;
        hold.Set();
        var until = Stopwatch.StartNew();
        while (r.Src.DiskCache.Discarded == 0 && until.ElapsedMilliseconds < 3000)
        {
            await Task.Delay(10, ct);
        }

        Assert.Equal(1, r.Src.DiskCache.Discarded);
        Assert.Equal(before, r.Src.Clock);
        r.Src.InvalidateDiskList("장치 변경");
        r.Src.Start(); // a restart after Dispose does nothing
        Assert.Equal(HwInfoRestSource.PollOutcome.Stopped, await r.Src.PollOnceAsync(ct));
        Assert.Equal(3, r.Win.Loads); // 0, the TTL at 60, the held one — none after the shutdown
        Assert.Equal(before, r.Src.Clock);
        r.Dispose();
    }

    [Fact]
    public async Task ReadOutlastsTheTimeLimit_NoSecondRead_LateResultNotUsed()
    {
        var time = new StepTime();
        var loads = 0;
        using var release = new ManualResetEventSlim();
        var bus = 17;
        var cache = new DiskInventoryCache(() =>
        {
            Interlocked.Increment(ref loads);
            var answer = bus;
            release.Wait(TimeSpan.FromSeconds(10));
            return new DiskInventory([new DiskInfo(0, "A", "A", null, answer, ["C"])]);
        }, time, TimeSpan.FromMilliseconds(200));
        var sw = Stopwatch.StartNew();
        var first = cache.For([GroupA]);
        Assert.InRange(sw.ElapsedMilliseconds, 150, 2000);
        Assert.Contains("끝나지 않음", first!.Error, StringComparison.Ordinal);
        Assert.NotNull(cache.Status.InFlightSeconds);
        time.Advance(30);
        var second = cache.For([GroupA]); // still running: no second read, no wait
        Assert.Contains("아직 끝나지 않음", second!.Error, StringComparison.Ordinal);
        Assert.Equal(1, loads);
        bus = 11;
        release.Set();
        var until = Stopwatch.StartNew();
        while (cache.Status.Discarded == 0 && until.ElapsedMilliseconds < 3000)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Equal(1, cache.Status.Discarded);
        Assert.NotNull(cache.Last!.Error); // the late list (bus 17) never became the list in use
        time.Advance(15);
        Assert.Equal(11, BusOfA(cache.For([GroupA])));
        Assert.Equal(2, loads);
    }

    [Fact]
    public void ShutdownPastTheTimeLimitIsRecordedApart()
    {
        var cache = new DiskInventoryCache(() => new DiskInventory([]), new StepTime());
        cache.RecordShutdown(loopEnded: false, readRunning: true);
        Assert.StartsWith("종료 제한 시간 초과", cache.Status.Shutdown, StringComparison.Ordinal);
        var ok = new DiskInventoryCache(() => new DiskInventory([]), new StepTime());
        ok.RecordShutdown(loopEnded: true, readRunning: false);
        Assert.Equal("정상 종료", ok.Status.Shutdown);
    }

    // ---------- 12 h with event storms, reads in between ----------

    [Fact]
    public void TwelveHours_StormsAndGroupGaps()
    {
        var time = new StepTime();
        var disks = new Disks();
        var cache = new DiskInventoryCache(disks.Read, time);
        var maxAge = 0.0;
        for (var s = 0; s < 12 * 3600; s++)
        {
            if (s % 600 == 300)
            {
                for (var k = 0; k < 20; k++)
                {
                    cache.Invalidate("장치 변경");
                }
            }

            var groups = s % 1800 == 900 ? Array.Empty<string>() : Disks.Groups(1); // every 30 min one poll without drive groups
            var inv = cache.For(groups);
            if (inv is { Error: null } && groups.Length > 0)
            {
                maxAge = Math.Max(maxAge, cache.Status.AgeSeconds!.Value);
            }

            time.Advance(1);
        }

        Assert.InRange(disks.Loads, 720, 720 + 72 + 24); // TTL + at most one per storm + one per group gap
        Assert.True(maxAge < 60, $"{maxAge}");
        Assert.InRange(cache.Status.Invalidations, 72 * 20, 72 * 20 + 24);
    }
}
