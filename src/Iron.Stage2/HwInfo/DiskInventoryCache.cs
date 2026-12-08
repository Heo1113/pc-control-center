using System.Diagnostics;
using IronPoc;

namespace Iron.Stage2.HwInfo;

/// <summary>What the disk list cache holds now (probe.json "diskCache", diagnostics only).</summary>
/// <param name="AgeSeconds">Seconds since the list in use was read (null before the first read).</param>
/// <param name="LastResult">"OK n개" or the error of the last read.</param>
/// <param name="Loads">How many times the list was read.</param>
/// <param name="LastReason">Why the last read happened (첫 조회, TTL, 드라이브 그룹 변경, 장치 변경, 절전 복귀, 실패 재시도).</param>
/// <param name="Invalidations">How many times the list was declared out of date (group change or Windows event).</param>
/// <param name="Pending">Why the list is out of date and waiting for a read (null when current).</param>
/// <param name="LastLoadMs">How long the last read took.</param>
/// <param name="MaxLoadMs">The longest read so far.</param>
public sealed record DiskCacheStatus(double? AgeSeconds, string? LastResult, int Loads, string? LastReason, int Invalidations, string? Pending,
    double? LastLoadMs, double? MaxLoadMs);

/// <summary>
/// The Windows physical disk list for the HWiNFO drive mapping. The HWiNFO client asks for it on every read (about once a second);
/// the list is read again only when:
/// <list type="bullet">
/// <item>it is <see cref="Ttl"/> old, whatever the drive groups (the same group name can sit on a disk that changed: a drive
/// swapped in the same bay, an enclosure switched between NVMe and SATA);</item>
/// <item>the drive groups HWiNFO reports changed, or Windows said devices changed or the PC resumed (<see cref="Invalidate"/>);</item>
/// <item>the last read failed or was incomplete (again after <see cref="RetryAfterFailure"/>).</item>
/// </list>
/// Two reads are at least <see cref="MinGap"/> apart. While a list is out of date and a read has to wait for that gap, the old
/// list is not used: the mapping gets an empty list with the reason, so no drive counts as NVMe until the new list is in. No
/// drive group in the response: nothing is read at all. Reads are serialized (one at a time) and stop once the source is closed.
/// </summary>
public sealed class DiskInventoryCache(Func<DiskInventory> load, TimeProvider? time = null)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(15);

    /// <summary>Kept for callers of RC3.4: the longest a list is used (= <see cref="Ttl"/>).</summary>
    public static readonly TimeSpan MinReload = Ttl;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private DiskInventory? _inv;
    private string? _groups;
    private long _loadedAt;
    private int _loads;
    private int _invalidations;
    private string? _pending;
    private string? _lastReason;
    private double? _lastMs;
    private double? _maxMs;
    private bool _closed;
    private string? _signal; // set by Invalidate without the lock (the UI thread never waits for a read in progress)
    private int _signals;

    /// <summary>How many times the list has been read (a steady number means it is not read per HWiNFO read).</summary>
    public int Loads => Volatile.Read(ref _loads);

    /// <summary>The list last read (null before the first read).</summary>
    public DiskInventory? Last => Volatile.Read(ref _inv);

    /// <summary>Marks the list out of date (Windows device change, resume from sleep): the next read with a drive group reads it
    /// again (or, within <see cref="MinGap"/> of the last read, counts nothing as NVMe until it can).</summary>
    public void Invalidate(string reason)
    {
        Interlocked.CompareExchange(ref _signal, reason, null); // a signal during a read stays for the next call: that read may have missed it
        Interlocked.Increment(ref _signals);
    }

    /// <summary>No more reads (the HWiNFO source is being disposed); later calls get an empty list.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
        }
    }

    public DiskCacheStatus Status
    {
        get
        {
            lock (_gate)
            {
                double? age = _inv is null ? null : Math.Round(_time.GetElapsedTime(_loadedAt).TotalSeconds, 1);
                var result = _inv is null ? null : _inv.Error is { } e ? "오류: " + e : $"OK {_inv.Disks.Count}개";
                return new DiskCacheStatus(age, result, _loads, _lastReason, _invalidations + Volatile.Read(ref _signals), _pending ?? Volatile.Read(ref _signal),
                    _lastMs, _maxMs);
            }
        }
    }

    /// <summary>The list for a read whose drive groups are <paramref name="driveGroups"/> (null when there are none).</summary>
    public DiskInventory? For(IEnumerable<string> driveGroups)
    {
        var key = string.Join("\n", driveGroups.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal));
        if (key.Length == 0)
        {
            return null;
        }

        lock (_gate) // one read at a time; a second caller waits for it and uses its result
        {
            if (_closed)
            {
                return new DiskInventory([], "HWiNFO 수집이 끝나는 중 — 디스크 목록을 읽지 않음");
            }

            var signal = Interlocked.Exchange(ref _signal, null);
            if (_inv is null)
            {
                return Load(key, "첫 조회"); // a signal before the first read: the first read is fresh anyway
            }

            if (signal is not null)
            {
                _pending ??= signal;
            }

            if (key != _groups)
            {
                if (_pending is null)
                {
                    _invalidations++;
                }

                _pending ??= "드라이브 그룹 변경";
            }

            var age = _time.GetElapsedTime(_loadedAt);
            string? why = _pending is { } p ? p
                : _inv.Error is not null ? "실패 재시도"
                : age >= Ttl ? "TTL"
                : null;
            if (why is null)
            {
                return _inv;
            }

            var gap = _inv.Error is not null && _pending is null ? RetryAfterFailure : MinGap;
            if (age >= gap)
            {
                return Load(key, why);
            }

            // out of date but too soon to read again: the old list must not be taken for the current disks
            return _inv.Error is not null
                ? _inv
                : new DiskInventory([], $"디스크 목록 갱신 대기({why}, {Math.Ceiling((gap - age).TotalSeconds):0}초 뒤 다시 읽음) — 이전 목록은 쓰지 않음");
        }
    }

    private DiskInventory Load(string key, string why)
    {
        var sw = Stopwatch.StartNew();
        DiskInventory next;
        try
        {
            next = load();
        }
        catch (Exception e)
        {
            next = new DiskInventory([], e.GetType().Name + ": " + e.Message);
        }

        var ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
        _lastMs = ms;
        _maxMs = _maxMs is { } m && m > ms ? m : ms;
        _groups = key;
        _loadedAt = _time.GetTimestamp();
        _pending = null;
        _lastReason = why;
        Interlocked.Increment(ref _loads);
        Volatile.Write(ref _inv, next);
        return next;
    }
}
