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
        // HWiNFO restarted: its time starts again near zero
        src.Accept(Read(2_000, synthetic: false), Sdb);
        Assert.Equal(1, src.Stats.Invalid); // the first frame after the jump is dropped
        time.Advance(1);
        src.Accept(Read(4_000, synthetic: false), Sdb);
        Assert.Equal(SourceState.Live, src.Status.State); // then the new series is followed, not refused forever
        Assert.Equal(4_000, src.Latest!.MeasuredMs);

        // RS <= TS <= RE broken: dropped, the previous values stay as they were
        time.Advance(1);
        src.Accept(Read(6_000, synthetic: false, ordered: false), Sdb);
        Assert.Equal(2, src.Stats.Invalid);
        Assert.Equal(4_000, src.Latest!.MeasuredMs);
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
