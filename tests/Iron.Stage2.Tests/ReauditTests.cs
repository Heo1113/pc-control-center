using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Iron.Stage2;
using Iron.Stage2.HwInfo;
using IronPoc;

namespace Iron.Stage2.Tests;

/// <summary>A hand-set monotonic clock (one poll = one call to <see cref="Advance"/>).</summary>
internal sealed class StepTime : TimeProvider
{
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _now);
    private long _now = 1_000_000;
    public void Advance(double seconds) => Interlocked.Add(ref _now, TimeSpan.FromSeconds(seconds).Ticks);
}

/// <summary>
/// Scripted HWiNFO REST server: <see cref="Next"/> says what the next /api/sensors/read gets; the SDB can be swapped (a new
/// HWiNFO with another sensor list).
/// </summary>
internal sealed class ScriptedHwInfo : HttpMessageHandler
{
    public static readonly string FullSdb = FakeHwInfo.Sdb;

    /// <summary>The SDB without its first CPU sensor (another HWiNFO configuration).</summary>
    public static readonly string OtherSdb = WithoutFirstSensor();

    public Func<HttpResponseMessage> Next { get; set; } = () => Json(ReadAt(10_000));
    public string Sdb { get; set; } = FullSdb;
    public int SdbLoads => Volatile.Read(ref _sdbLoads);
    private int _sdbLoads;

    public static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Status503() => new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("Service Unavailable", Encoding.UTF8, "text/plain") };

    /// <summary>A body cut in half (HWiNFO stopped mid-response).</summary>
    public static HttpResponseMessage Truncated(double ts)
    {
        var body = ReadAt(ts);
        return Json(body[..(body.Length / 2)]);
    }

    /// <summary>The connection is refused or cut before a status line (HWiNFO closed, restarting).</summary>
    public static HttpResponseMessage Cut() => throw new HttpRequestException(HttpRequestError.ConnectionError, "연결 끊김 (시험)");

    /// <summary>The RC3 fixture at HWiNFO measurement time <paramref name="ts"/>; pin 1 current and pin 6 presence can be set.</summary>
    public static string ReadAt(double ts, bool ordered = true, double? p1 = null, bool pin6 = true)
    {
        var n = JsonNode.Parse(FakeHwInfo.Read)!.AsObject();
        n["Timestamp RS ms"] = ts - 110;
        n["Timestamp ms"] = ts;
        n["Timestamp RE ms"] = ordered ? ts + 25 : ts - 50;
        var wv = n["Thermal Grizzly WireView Pro II"]!.AsObject();
        if (p1 is double a)
        {
            wv["Pin 1 Current"] = new JsonObject { ["4"] = new JsonObject { ["Value"] = a.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) } };
        }

        if (!pin6)
        {
            wv.Remove("Pin 6 Current");
        }

        return n.ToJsonString();
    }

    private static string WithoutFirstSensor()
    {
        var n = JsonNode.Parse(FakeHwInfo.Sdb)!.AsObject();
        var first = n.Select(p => p.Key).First(k => k != "Version" && !k.StartsWith('_') && !k.Contains("WireView", StringComparison.Ordinal));
        var group = n[first]!.AsObject();
        group.Remove(group.Select(p => p.Key).First());
        return n.ToJsonString();
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.AbsolutePath == "/api/sensors/sdb")
        {
            Interlocked.Increment(ref _sdbLoads);
            return Task.FromResult(Json(Sdb));
        }

        return Task.FromResult(Next());
    }
}

/// <summary>
/// IRON-01 re-audit: HWiNFO's measurement clock across HTTP errors, broken bodies, cut connections, reconnects, restarts and
/// out-of-order frames — the combinations, not each one alone. One poll per simulated second (interval 1 s).
/// </summary>
public class MeasurementClockCombinationTests
{
    private static readonly Uri Url = new("http://127.0.0.1:8764/");

    private sealed class Rig : IDisposable
    {
        public StepTime Time { get; } = new();
        public ScriptedHwInfo Hw { get; } = new();
        public HwInfoRestSource Src { get; }
        public List<(int Second, HwInfoValues? Values, SourceStatus Status)> Seen { get; } = [];
        public int Second { get; private set; }

        public Rig() => Src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: Time, handler: Hw);

        /// <summary>One poll with the given response, then one second passes; records what the window would read.</summary>
        public async Task Poll(Func<HttpResponseMessage> response)
        {
            Hw.Next = response;
            await Src.PollOnceAsync(TestContext.Current.CancellationToken);
            var (values, status) = Src.Read();
            // the published pair always agrees, also right after a failed or dropped response (values shown ⇔ live state)
            var live = status.State is SourceState.Live or SourceState.Synthetic;
            Assert.True(live == values is not null, $"second {Second}: values {(values is null ? "hidden" : "shown")} with {status.State} ({status.Detail})");
            Seen.Add((Second, values, status));
            Time.Advance(1);
            Second++;
        }

        public void Dispose()
        {
            Src.Dispose();
            Hw.Dispose();
        }
    }

    /// <summary>After the 6 s freeze gate plus one poll, a frozen time may never show values or a live state again.</summary>
    private static void AssertFrozenNeverShown(Rig rig, int frozeAtSecond)
    {
        foreach (var (second, values, status) in rig.Seen.Where(s => s.Second >= frozeAtSecond + 7))
        {
            Assert.True(values is null, $"second {second}: frozen values shown ({status.State}: {status.Detail})");
            Assert.NotEqual(SourceState.Live, status.State);
            Assert.NotEqual(SourceState.Synthetic, status.State);
        }
    }

    public static TheoryData<string> FaultMixes() => ["503 every 4th", "truncated JSON every 3rd", "cut connection every 5th", "all three", "503 every 2nd"];

    [Theory]
    [MemberData(nameof(FaultMixes))]
    public async Task FrozenTimeStaysFrozenAcrossErrors(string mix)
    {
        using var rig = new Rig();
        for (var i = 0; i < 4; i++)
        {
            await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(10_000 + i * 1000)));
        }

        var before = rig.Src.Stats.Measurements;
        for (var n = 1; n <= 25; n++)
        {
            var k = n;
            Func<HttpResponseMessage> frozen = () => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(13_000));
            Func<HttpResponseMessage> r = mix switch
            {
                "503 every 4th" when k % 4 == 0 => ScriptedHwInfo.Status503,
                "503 every 2nd" when k % 2 == 0 => ScriptedHwInfo.Status503,
                "truncated JSON every 3rd" when k % 3 == 0 => () => ScriptedHwInfo.Truncated(13_000),
                "cut connection every 5th" when k % 5 == 0 => ScriptedHwInfo.Cut,
                "all three" when k % 4 == 0 => ScriptedHwInfo.Status503,
                "all three" when k % 3 == 0 => () => ScriptedHwInfo.Truncated(13_000),
                "all three" when k % 5 == 0 => ScriptedHwInfo.Cut,
                _ => frozen,
            };
            await rig.Poll(r);
        }

        Assert.Equal(before, rig.Src.Stats.Measurements); // the frozen time was never counted as a new measurement again
        Assert.True(rig.Src.Stats.Failed > 0);
        AssertFrozenNeverShown(rig, frozeAtSecond: 3);
    }

    [Fact]
    public async Task ErrorsWithoutLostConnectionDoNotReloadTheSensorList()
    {
        using var rig = new Rig();
        for (var n = 1; n <= 12; n++)
        {
            var k = n;
            // a failure every other poll, never three in a row
            await rig.Poll(k % 4 == 0 ? ScriptedHwInfo.Status503 : k % 4 == 2 ? () => ScriptedHwInfo.Truncated(10_000 + k * 1000) : () => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(10_000 + k * 1000)));
        }

        Assert.Equal(1, rig.Hw.SdbLoads); // a 503 or a cut-off body is no reason to read the SDB again (re-audit: 7 loads)
        await rig.Poll(ScriptedHwInfo.Cut);
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(40_000)));
        Assert.Equal(2, rig.Hw.SdbLoads); // a lost connection is: HWiNFO may have restarted with other sensors
    }

    [Fact]
    public async Task OneStepBackIsNotARestart()
    {
        using var rig = new Rig();
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(500_000)));
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(502_000)));
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(2_000))); // one glitch back
        Assert.Equal(502_000, rig.Seen[^1].Values!.MeasuredMs); // the confirmed series is kept, still current by its own time
        Assert.Equal(SourceState.Synthetic, rig.Seen[^1].Status.State); // shown ⇔ live; the detail names the dropped frame
        Assert.Contains("앞선 응답을 버렸습니다", rig.Seen[^1].Status.Detail, StringComparison.Ordinal);
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(504_000)));
        var v = rig.Seen[^1].Values!;
        Assert.Equal(504_000, v.MeasuredMs);
        Assert.Equal(0, v.Generation);
        Assert.Equal(3, v.Sequence);
        Assert.Equal(SourceState.Synthetic, rig.Seen[^1].Status.State);
    }

    [Fact]
    public async Task ARestartIsConfirmedByThreeIncreasingTimesOfTheNewSeries()
    {
        using var rig = new Rig();
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(500_000)));
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(502_000)));
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(2_000)));
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(2_000))); // a repeat is not evidence
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(4_000)));
        Assert.Equal(0, rig.Seen[^1].Values?.Generation ?? 0);
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(6_000)));
        var v = rig.Seen[^1].Values!;
        Assert.Equal(1, v.Generation);
        Assert.Equal(6_000, v.MeasuredMs);
        Assert.Contains("재시작", rig.Seen[^1].Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStepBackWithAChangedSensorListAfterAReconnectIsARestartAtOnce()
    {
        using var rig = new Rig();
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(500_000)));
        await rig.Poll(ScriptedHwInfo.Cut); // HWiNFO goes away
        rig.Hw.Sdb = ScriptedHwInfo.OtherSdb; // and comes back with another sensor list
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(1_000)));
        var v = rig.Seen[^1].Values!;
        Assert.Equal(1, v.Generation);
        Assert.Equal(1_000, v.MeasuredMs);
    }

    [Fact]
    public async Task ARestartedSeriesThatFreezesIsNeverConfirmedNorShown()
    {
        using var rig = new Rig();
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(500_000)));
        for (var i = 0; i < 12; i++)
        {
            await rig.Poll(i % 3 == 2 ? ScriptedHwInfo.Status503 : () => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(2_000)));
        }

        Assert.Equal(1, rig.Src.Stats.Measurements);
        AssertFrozenNeverShown(rig, frozeAtSecond: 0);
    }

    [Fact]
    public async Task DisorderedFramesAmongFrozenOnesNeverRefreshTheClock()
    {
        using var rig = new Rig();
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(20_000)));
        for (var i = 0; i < 14; i++)
        {
            var k = i;
            await rig.Poll(() => ScriptedHwInfo.Json(k % 2 == 0 ? ScriptedHwInfo.ReadAt(20_000) : ScriptedHwInfo.ReadAt(30_000 + k, ordered: false)));
        }

        Assert.Equal(1, rig.Src.Stats.Measurements);
        Assert.True(rig.Src.Stats.Invalid >= 7);
        AssertFrozenNeverShown(rig, frozeAtSecond: 0);
    }

    [Fact]
    public async Task SensorsAdvancingAgainAfterTheErrorsAreLiveAtOnce()
    {
        using var rig = new Rig();
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(10_000)));
        for (var i = 0; i < 9; i++)
        {
            await rig.Poll(i % 4 == 3 ? ScriptedHwInfo.Status503 : () => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(10_000)));
        }

        Assert.Null(rig.Seen[^1].Values);
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(12_000)));
        Assert.Equal(SourceState.Synthetic, rig.Seen[^1].Status.State);
        Assert.Equal(2, rig.Seen[^1].Values!.Sequence);
    }

    [Fact]
    public void ValuesStateAndNumberAreReadTogether()
    {
        // a writer publishes advancing and frozen measurements while readers check that values and state always agree
        var time = new StepTime();
        using var src = new HwInfoRestSource(Url, TimeSpan.FromSeconds(1), time: time);
        var sdb = IronModel.ParseSdb(JsonDocument.Parse(FakeHwInfo.Sdb).RootElement.Clone());
        var reads = Enumerable.Range(0, 40).Select(i => JsonDocument.Parse(ScriptedHwInfo.ReadAt(i < 20 ? 10_000 + i * 1000 : 29_000)).RootElement.Clone()).ToArray();
        using var stop = new CancellationTokenSource();
        var bad = 0;
        var checks = 0;
        var readers = Enumerable.Range(0, 3).Select(_ => new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var (values, status) = src.Read();
                if (values is not null && status.State is not (SourceState.Live or SourceState.Synthetic))
                {
                    Interlocked.Increment(ref bad);
                }

                if (values is null && status.State is SourceState.Live or SourceState.Synthetic)
                {
                    Interlocked.Increment(ref bad);
                }

                Interlocked.Increment(ref checks);
            }
        })).ToList();
        readers.ForEach(t => t.Start());
        for (var round = 0; round < 50; round++)
        {
            foreach (var r in reads)
            {
                src.Accept(r, sdb);
                time.Advance(0.5);
            }
        }

        stop.Cancel();
        readers.ForEach(t => t.Join());
        Assert.True(checks > 1000);
        Assert.Equal(0, bad);
    }
}

/// <summary>IRON-02 re-audit: the provider keeps the run of consecutive HWiNFO measurements; gaps and unknowns end it.</summary>
public class PinRunTests
{
    private static readonly double[] Over = [8, 4, 4, 4, 4, 4];

    [Fact]
    public void ConsecutiveMeasurementsAtHwInfosPeriodFormARun()
    {
        var run = new PinRun();
        for (var i = 0; i < 6; i++)
        {
            run.Add(2_000 * i, 0, Over, 6_000);
        }

        Assert.Equal(2_000, run.PeriodMs);
        Assert.Equal(3, run.Current.Count);
    }

    [Fact]
    public void WhileThePeriodIsUnknownEveryMeasurementStartsANewRun()
    {
        var run = new PinRun();
        run.Add(0, 0, Over, 6_000);
        run.Add(2_000, 0, Over, 6_000);
        run.Add(4_000, 0, Over, 6_000); // one step known: continuity not shown yet
        Assert.Single(run.Current);
        run.Add(6_000, 0, Over, 6_000);
        Assert.Equal(2, run.Current.Count);
    }

    [Theory]
    [InlineData("skipped measurement")]
    [InlineData("incomplete pins")]
    [InlineData("failure")]
    [InlineData("new generation")]
    public void AGapOrUnknownEndsTheRun(string what)
    {
        var run = new PinRun();
        for (var i = 0; i < 5; i++)
        {
            run.Add(2_000 * i, 0, Over, 6_000);
        }

        Assert.Equal(3, run.Current.Count);
        switch (what)
        {
            case "skipped measurement": run.Add(12_000, 0, Over, 6_000); break; // 10 000 was never seen
            case "incomplete pins": run.Add(10_000, 0, null, 6_000); break;
            case "failure": run.Break(); run.Add(10_000, 0, Over, 6_000); break;
            case "new generation": run.Add(1_000, 1, Over, 6_000); break;
        }

        Assert.True(run.Current.Count <= 1, what);
    }

    [Fact]
    public async Task TheProviderPublishesTheRunWithEveryMeasurementItSaw()
    {
        using var hw = new ScriptedHwInfo();
        var time = new StepTime();
        using var src = new HwInfoRestSource(new Uri("http://127.0.0.1:8764/"), TimeSpan.FromSeconds(1), time: time, handler: hw);
        var ct = TestContext.Current.CancellationToken;
        // HWiNFO every 2 s, IRON every 1 s: each measurement twice
        for (var s = 0; s < 12; s++)
        {
            hw.Next = () => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(10_000 + s / 2 * 2_000, p1: 8));
            await src.PollOnceAsync(ct);
            time.Advance(1);
        }

        var run = src.Latest!.WireView.PinRun!;
        Assert.Equal(3, run.Count);
        Assert.All(run, pins => Assert.Equal(8, pins[0]));

        // one failed request: the run ends, the next measurement starts a new one
        hw.Next = ScriptedHwInfo.Status503;
        await src.PollOnceAsync(ct);
        time.Advance(1);
        hw.Next = () => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(22_000, p1: 8));
        await src.PollOnceAsync(ct);
        Assert.Single(src.Latest!.WireView.PinRun!);

        // a reading with only five pins: no run at all
        time.Advance(1);
        hw.Next = () => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(24_000, p1: 8, pin6: false));
        await src.PollOnceAsync(ct);
        Assert.Empty(src.Latest!.WireView.PinRun ?? []);
    }
}

/// <summary>The race creates hundreds of collectors (on Windows each with an identity resolver): alone, so timing tests elsewhere get the CPU.</summary>
[CollectionDefinition("Lifecycle race", DisableParallelization = true)]
public sealed class LifecycleRaceCollection;

/// <summary>IRON-08 re-audit: Start and Dispose of the collector and of the HWiNFO source exclude each other.</summary>
[Collection("Lifecycle race")]
public class LifecycleRaceTests
{
    [Fact]
    public void StartRacingDisposeNeitherThrowsNorLeavesReadersBehind()
    {
        var field = typeof(Stage2Collector).GetField("_threads", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 300; i++)
        {
            var c = new Stage2Collector(new Stage2Options { HwInfoUrl = null, HardwareInterval = TimeSpan.FromMilliseconds(50), ProcessInterval = TimeSpan.FromMilliseconds(50) });
            using var go = new Barrier(3);
            Exception? failure = null;
            var starter = new Thread(() =>
            {
                go.SignalAndWait(ct);
                try
                {
                    c.Start();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            var disposer = new Thread(() =>
            {
                go.SignalAndWait(ct);
                try
                {
                    c.Dispose();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            starter.Start();
            disposer.Start();
            go.SignalAndWait(ct);
            starter.Join();
            disposer.Join();
            Assert.Null(failure);
            c.Dispose();
            var threads = ((List<Thread>)field.GetValue(c)!).ToArray();
            Assert.All(threads, t => Assert.True(t.Join(TimeSpan.FromSeconds(3)), "a reader outlived Dispose"));
        }
    }

    [Fact]
    public void HwInfoSourceStartAfterDisposeStartsNothing()
    {
        using var hw = new ScriptedHwInfo();
        var src = new HwInfoRestSource(new Uri("http://127.0.0.1:8764/"), TimeSpan.FromMilliseconds(500), handler: hw);
        src.Dispose();
        src.Start();
        Thread.Sleep(700);
        Assert.Equal(0, src.Stats.Requests);
    }
}
