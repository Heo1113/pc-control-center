using System.Text.Json.Nodes;
using Iron.Stage2.HwInfo;

namespace Iron.Stage2.Tests;

/// <summary>
/// IRON-02 residual (independent check of a103abb): a response IRON drops (timestamps out of order, no timestamp, older than the
/// last confirmed measurement) must end the WireView pin run like a failed request does — otherwise the next measurement is
/// counted as following the last one and over, over, (dropped), over latched the warning (run 2 → 2 → 3). The clock itself
/// (last confirmed time, generation, measurement number) is not reset by it.
/// HWiNFO updates every 2 s and IRON polls every 1 s here, as on a real PC; P1 = 8 A is over the 7 A warning threshold.
/// </summary>
public class DroppedFramePinRunTests
{
    private const double Over = 8;
    private const double Normal = 5;
    private const double Threshold = 7;

    private sealed class Rig : IDisposable
    {
        public StepTime Time { get; } = new();
        public ScriptedHwInfo Hw { get; } = new();
        public HwInfoRestSource Src { get; }

        public Rig() => Src = new HwInfoRestSource(new Uri("http://127.0.0.1:8764/"), TimeSpan.FromSeconds(1), time: Time, handler: Hw);

        public async Task Poll(Func<HttpResponseMessage> response)
        {
            Hw.Next = response;
            await Src.PollOnceAsync(TestContext.Current.CancellationToken);
            Time.Advance(1);
        }

        /// <summary>One HWiNFO measurement, read twice (IRON polls faster than HWiNFO updates).</summary>
        public async Task Measure(double ts, double p1)
        {
            await Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(ts, p1: p1)));
            await Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(ts, p1: p1)));
        }

        /// <summary>The published run as the window gets it (null when the values are hidden).</summary>
        public IReadOnlyList<IReadOnlyList<double>>? Run => Src.Read().Values?.WireView.PinRun;

        /// <summary>Trailing measurements over the threshold in the published run (what the warning counts).</summary>
        public int OverCount => Trailing(Run);

        public void Dispose()
        {
            Src.Dispose();
            Hw.Dispose();
        }
    }

    private static int Trailing(IReadOnlyList<IReadOnlyList<double>>? run)
    {
        var n = 0;
        for (var i = (run?.Count ?? 0) - 1; i >= 0 && run![i].Count == 6 && run[i].Any(a => a >= Threshold); i--)
        {
            n++;
        }

        return n;
    }

    /// <summary>
    /// Period learned on normal measurements (10..14 s), a failed request, then two over-threshold measurements (16, 18 s):
    /// the run is exactly [over, over] and the warning count 2.
    /// </summary>
    private static async Task<Rig> TwoOverInARow()
    {
        var rig = new Rig();
        foreach (var ts in new[] { 10_000, 12_000, 14_000 })
        {
            await rig.Measure(ts, Normal);
        }

        await rig.Poll(ScriptedHwInfo.Status503);
        await rig.Measure(16_000, Over);
        await rig.Measure(18_000, Over);
        Assert.Equal(2, rig.Run!.Count);
        Assert.Equal(2, rig.OverCount);
        return rig;
    }

    /// <summary>The read at <paramref name="ts"/> with its three timestamps set as given (RS, TS, RE).</summary>
    private static Func<HttpResponseMessage> Frame(double? rs, double? ts, double? re, double p1 = Over) => () =>
    {
        var n = JsonNode.Parse(ScriptedHwInfo.ReadAt(ts ?? 20_000, p1: p1))!.AsObject();
        Set(n, "Timestamp RS ms", rs);
        Set(n, "Timestamp ms", ts);
        Set(n, "Timestamp RE ms", re);
        return ScriptedHwInfo.Json(n.ToJsonString());
    };

    private static void Set(JsonObject n, string key, double? value)
    {
        if (value is double v)
        {
            n[key] = v;
        }
        else
        {
            n.Remove(key);
        }
    }

    /// <summary>Every way a response is dropped or lost, between two over-threshold measurements and the next one.</summary>
    public static TheoryData<string> DroppedOrLost =>
    [
        "RS > TS (independent check)",
        "TS > RE",
        "no measurement time",
        "older than the last measurement (step back)",
        "HTTP 503",
        "cut-off JSON",
        "connection cut",
    ];

    private static Func<HttpResponseMessage> Bad(string kind) => kind switch
    {
        "RS > TS (independent check)" => Frame(20_050, 20_000, 20_075),
        "TS > RE" => Frame(19_890, 20_000, 19_950),
        "no measurement time" => Frame(19_890, null, 20_025),
        "older than the last measurement (step back)" => Frame(13_890, 14_000, 14_025),
        "HTTP 503" => ScriptedHwInfo.Status503,
        "cut-off JSON" => () => ScriptedHwInfo.Truncated(20_000),
        "connection cut" => ScriptedHwInfo.Cut,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(DroppedOrLost))]
    public async Task OverTwiceThenADroppedResponseThenOverCountsTwoZeroOne(string kind)
    {
        using var rig = await TwoOverInARow();
        var counts = new List<int> { rig.OverCount };
        var before = rig.Src.Clock;

        await rig.Poll(Bad(kind));
        counts.Add(rig.OverCount);
        var values = rig.Src.Read().Values;
        var dropped = rig.Src.Clock;

        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(20_000, p1: Over)));
        counts.Add(rig.OverCount);
        var next = rig.Src.Clock;

        Assert.Equal([2, 0, 1], counts); // a103abb: 2 → 2 → 3 (warning latched across the dropped response)
        Assert.NotNull(values); // still current by HWiNFO's clock: shown, only the run ended
        Assert.Empty(values!.WireView.PinRun ?? []);
        Assert.Equal(Over, values.WireView.PinCurrentsA[0], 2); // the last confirmed measurement's own pins
        // the clock is not reset by a dropped or lost response: same time, generation and number
        Assert.Equal((before.MeasuredMs, before.Generation, before.Sequence), (dropped.MeasuredMs, dropped.Generation, dropped.Sequence));
        Assert.Equal((20_000d, 0, before.Sequence + 1), (next.MeasuredMs!.Value, next.Generation, next.Sequence));

        // the count restarts from there: 3 needs three proven consecutive measurements
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(22_000, p1: Over)));
        Assert.Equal(2, rig.OverCount);
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(24_000, p1: Over)));
        Assert.Equal(3, rig.OverCount);
    }

    [Fact]
    public async Task ARepeatedMeasurementNeitherCountsNorEndsTheRun()
    {
        using var rig = await TwoOverInARow();
        for (var i = 0; i < 3; i++)
        {
            await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(18_000, p1: Over))); // the same measurement again
            Assert.Equal(2, rig.OverCount);
        }

        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(20_000, p1: Over))); // really the next one
        Assert.Equal(3, rig.OverCount);
    }

    [Fact]
    public async Task TheLastMeasurementReceivedAgainRightAfterADropDoesNotRestoreTheRun()
    {
        using var rig = await TwoOverInARow();
        await rig.Poll(Frame(20_050, 20_000, 20_075)); // dropped
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(18_000, p1: Over))); // the last confirmed one again
        Assert.Equal(0, rig.OverCount);
        await rig.Poll(Frame(20_050, 20_000, 20_075)); // the dropped frame again
        Assert.Equal(0, rig.OverCount);
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(20_000, p1: Over)));
        Assert.Equal(1, rig.OverCount);
    }

    [Fact]
    public async Task StepsBackThatEndInARestartStartTheNewGenerationAtOne()
    {
        using var rig = await TwoOverInARow();
        foreach (var ts in new[] { 1_000, 3_000 })
        {
            await rig.Poll(Frame(ts - 110, ts, ts + 25)); // older series, not confirmed yet
            Assert.Equal(0, rig.OverCount);
            Assert.Equal(0, rig.Src.Clock.Generation);
            Assert.Equal(18_000, rig.Src.Clock.MeasuredMs);
        }

        await rig.Poll(Frame(4_890, 5_000, 5_025)); // third increasing time: a restarted HWiNFO
        Assert.Equal(1, rig.Src.Clock.Generation);
        Assert.Equal(1, rig.OverCount);
    }

    [Fact]
    public async Task TheOldSeriesResumingAfterStepsBackIsNotConsecutive()
    {
        using var rig = await TwoOverInARow();
        await rig.Poll(Frame(890, 1_000, 1_025));
        await rig.Poll(Frame(2_890, 3_000, 3_025)); // two steps back, then HWiNFO's own clock again
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(20_000, p1: Over)));
        Assert.Equal(0, rig.Src.Clock.Generation);
        Assert.Equal(1, rig.OverCount);
    }

    [Fact]
    public async Task AFrozenStretchEndsTheRunAndHidesTheValues()
    {
        using var rig = await TwoOverInARow();
        for (var i = 0; i < 7; i++)
        {
            await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(18_000, p1: Over)));
        }

        Assert.Null(rig.Run); // hidden as stale (IRON-01 freshness unchanged)
        await rig.Poll(() => ScriptedHwInfo.Json(ScriptedHwInfo.ReadAt(20_000, p1: Over)));
        Assert.Equal(1, rig.OverCount);
    }
}
