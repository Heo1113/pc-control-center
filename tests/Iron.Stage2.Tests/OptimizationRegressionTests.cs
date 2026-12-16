using Iron.ProcessIdentity;
using Iron.Stage2.Windows;
using PcControlCenter.GpuMemory;

namespace Iron.Stage2.Tests;

public sealed class OptimizationRegressionTests
{
    [Fact]
    public void BoundedReadReusesSingleWorkerThreadAcrossSequentialCalls()
    {
        var seenThreads = new HashSet<int>();
        var call = 0;
        using var reader = new BoundedRead<string>(() =>
        {
            var tid = Environment.CurrentManagedThreadId;
            lock (seenThreads)
            {
                seenThreads.Add(tid);
            }

            return $"ok-{Interlocked.Increment(ref call)}";
        }, TimeSpan.FromSeconds(2));

        var ct = TestContext.Current.CancellationToken;
        for (var i = 1; i <= 5; i++)
        {
            var (value, error) = reader.Read(ct);
            Assert.Null(error);
            Assert.Equal($"ok-{i}", value);
        }

        Assert.Single(seenThreads);
    }

    [Fact]
    public void BoundedReadTimesOutExcludesConcurrentCallAndRecovers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var mode = 0;
        using var reader = new BoundedRead<string>(() =>
        {
            if (Volatile.Read(ref mode) == 0)
            {
                entered.Set();
                gate.Wait(TimeSpan.FromSeconds(5));
                return "late";
            }

            return "fresh";
        }, TimeSpan.FromMilliseconds(80));

        var (firstVal, firstErr) = reader.Read(ct);
        Assert.Null(firstVal);
        Assert.NotNull(firstErr);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(1), ct));

        // Still running from before: returns immediately without spawning another read.
        var (secondVal, secondErr) = reader.Read(ct);
        Assert.Null(secondVal);
        Assert.Contains("이전 조회", secondErr);

        Volatile.Write(ref mode, 1);
        gate.Set();

        // Wait briefly for the previous call to finish (its completion signal ends the busy state).
        var deadline = DateTime.UtcNow.AddSeconds(2);
        (string? Value, string? Error) recovered = (null, null);
        while (DateTime.UtcNow < deadline)
        {
            recovered = reader.Read(ct);
            if (recovered.Value == "fresh")
            {
                break;
            }

            Thread.Sleep(15);
        }

        Assert.Equal("fresh", recovered.Value);
        Assert.Null(recovered.Error);
    }

    [Fact]
    public void CounterInstancesSpanParsersMatchValidAndInvalidFormats()
    {
        Assert.True(CounterInstances.TryParseProcess("pid_1234_luid_0x00000000_0x0000C8D1_phys_0", out var pid, out var luid));
        Assert.Equal(1234, pid);
        Assert.Equal(GpuLuid.From(0, 0xC8D1), luid);

        Assert.False(CounterInstances.TryParseProcess("pid_1234_luid_0x00000000_0x0000C8D1_phys_0_extra", out _, out _));
        Assert.False(CounterInstances.TryParseProcess("pid_9999999999_luid_0x0_0x1_phys_0", out _, out _));
        Assert.False(CounterInstances.TryParseProcess("pid__luid_0x0_0x1_phys_0", out _, out _));

        Assert.True(CounterInstances.TryParseAdapter("luid_0x00000001_0x0000ABCD_phys_12", out var adapterLuid));
        Assert.Equal(GpuLuid.From(1, 0xABCD), adapterLuid);
        Assert.False(CounterInstances.TryParseAdapter("luid_0x0_0x1_phys_1234", out _));

        Assert.True(CounterInstances.TryParseEngine("pid_42_luid_0x0_0xC8D1_phys_0_eng_3_engtype_Compute_0", out var epid, out var eluid, out var phys, out var eng, out var group));
        Assert.Equal(42, epid);
        Assert.Equal(GpuLuid.From(0, 0xC8D1), eluid);
        Assert.Equal(0, phys);
        Assert.Equal(3, eng);
        Assert.Equal(EngineGroup.Compute, group);

        // Newline inside engtype must be rejected just like single-line regex `.`
        Assert.False(CounterInstances.TryParseEngine("pid_42_luid_0x0_0xC8D1_phys_0_eng_3_engtype_3D\nbad", out _, out _, out _, out _, out _));

        Assert.Equal(EngineGroup.ThreeD, CounterInstances.GroupOf(" 3D "));
        Assert.Equal(EngineGroup.ThreeD, CounterInstances.GroupOf("Graphics_1"));
        Assert.Equal(EngineGroup.Compute, CounterInstances.GroupOf("CUDA_0"));
        Assert.Equal(EngineGroup.Copy, CounterInstances.GroupOf("Copy"));
        Assert.Equal(EngineGroup.Video, CounterInstances.GroupOf("VideoDecode"));
        Assert.Equal(EngineGroup.Other, CounterInstances.GroupOf("VR"));

        var (procs, adapters) = CounterInstances.MergeEngines([
            new("pid_10_luid_0x0_0x100_phys_0_eng_0_engtype_3D", 65.4),
            new("pid_20_luid_0x0_0x100_phys_0_eng_0_engtype_3D", 50.0),
            new("pid_10_luid_0x0_0x100_phys_0_eng_1_engtype_Compute_0", 22.34),
            new("malformed", 10.0),
        ], out var bad);

        Assert.Equal(1, bad);
        var luid100 = GpuLuid.From(0, 0x100);
        Assert.Equal(65.4, procs[(10, luid100)].ThreeD);
        Assert.Equal(22.3, procs[(10, luid100)].Compute);
        Assert.Equal(100.0, adapters[luid100].ThreeD);
    }

    [Fact]
    public void BoundedCacheRefreshesLruInPlaceAndEvictsLeastRecentlyUsed()
    {
        var cache = new BoundedCache<int, string>(capacity: 10);
        for (var i = 1; i <= 10; i++)
        {
            cache.Set(i, $"v{i}", stamp: 1);
        }

        // Refresh keys 1 and 2 via TryGet so keys 3 and 4 become the two least recently used entries.
        Assert.True(cache.TryGet(1, stamp: 1, out var v1));
        Assert.Equal("v1", v1);
        Assert.True(cache.TryGet(2, stamp: 1, out var v2));
        Assert.Equal("v2", v2);

        // Inserting key 11 triggers trim down to 90 % (9 entries), evicting keys 3 and 4.
        cache.Set(11, "v11", stamp: 1);
        Assert.True(cache.TryGet(1, stamp: 1, out _));
        Assert.True(cache.TryGet(2, stamp: 1, out _));
        Assert.False(cache.TryGet(3, stamp: 1, out _));
        Assert.False(cache.TryGet(4, stamp: 1, out _));
        Assert.True(cache.TryGet(11, stamp: 1, out var v11));
        Assert.Equal("v11", v11);
    }
}
