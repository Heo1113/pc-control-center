using System.Diagnostics;
using IronPoc;

namespace Iron.Stage2.HwInfo;

/// <summary>What the disk list cache holds now (probe.json "diskCache", diagnostics only).</summary>
/// <param name="AgeSeconds">Seconds since the list in use was read (null before the first read).</param>
/// <param name="LastResult">"OK n개" or the error of the list in use.</param>
/// <param name="Loads">How many reads were started.</param>
/// <param name="LastReason">Why the last read happened (첫 조회, TTL, 드라이브 그룹 변경, 드라이브 그룹 없음, 장치 변경, 절전 복귀,
/// 실패 재시도), and whether its result was thrown away.</param>
/// <param name="Invalidations">How many times the list was declared out of date (group change, no group, Windows event).</param>
/// <param name="Pending">Why the list is out of date and waiting for a read (null when current).</param>
/// <param name="LastLoadMs">How long the last finished read took.</param>
/// <param name="MaxLoadMs">The longest finished read so far.</param>
/// <param name="Generation">Invalidation generation: a frame mapped with an older one never shows an NVMe drive.</param>
/// <param name="Discarded">Reads whose result was not used (invalidated while running, finished after the time limit or shutdown).</param>
/// <param name="InFlightSeconds">How long the read now running has been running (null when none).</param>
/// <param name="Shutdown">How the source stopped (null while running).</param>
public sealed record DiskCacheStatus(double? AgeSeconds, string? LastResult, int Loads, string? LastReason, int Invalidations, string? Pending,
    double? LastLoadMs, double? MaxLoadMs, long Generation = 0, int Discarded = 0, double? InFlightSeconds = null, string? Shutdown = null);

/// <summary>
/// The Windows physical disk list for the HWiNFO drive mapping. The HWiNFO client asks for it on every read (about once a second);
/// the list is read again only when:
/// <list type="bullet">
/// <item>it is <see cref="Ttl"/> old, whatever the drive groups;</item>
/// <item>the drive groups changed — including all of them going away and coming back under the same names — or Windows said
/// devices changed or the PC resumed (<see cref="Invalidate"/>);</item>
/// <item>the last read failed, was incomplete or did not finish within the time limit (again after <see cref="RetryAfterFailure"/>).</item>
/// </list>
/// Every invalidation raises <see cref="Generation"/>. A read keeps the generation it started under; if the generation moved
/// while it ran, its result is thrown away (it may describe the disks before the change). A frame mapped under an older generation
/// never shows an NVMe drive (<see cref="HwInfoRestSource"/> checks it when it publishes).
/// <para>Two reads are at least <see cref="MinGap"/> apart; while the list is out of date and a read has to wait, the mapping gets an
/// empty list with the reason. Reads run one at a time on their own task, so neither <see cref="Invalidate"/> nor <see cref="Close"/>
/// ever waits for one; the caller waits at most <see cref="ReadTimeout"/> or until it is cancelled. A read Windows does not return
/// from keeps running (a native call cannot be cancelled): no second read starts meanwhile and its late result is not used.</para>
/// </summary>
public sealed class DiskInventoryCache(Func<DiskInventory> load, TimeProvider? time = null, TimeSpan? readTimeout = null)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Kept for callers of RC3.4: the longest a list is used (= <see cref="Ttl"/>).</summary>
    public static readonly TimeSpan MinReload = Ttl;

    private sealed record Outcome(DiskInventory Inventory, long Generation);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _readTimeout = readTimeout ?? DefaultReadTimeout;
    private readonly object _gate = new(); // held only for bookkeeping, never while Windows is asked
    private DiskInventory? _inv;          // the list in use (null before the first finished read)
    private string? _groups;              // drive groups last seen ("" = none)
    private long _listAt;                 // when the list in use was read (its age; TTL)
    private long _attemptAt;              // when the last read finished or was given up (the gap)
    private bool _attempted;
    private long _gen;
    private int _loads;
    private int _invalidations;
    private int _discarded;
    private string? _pending;
    private string? _lastReason;
    private double? _lastMs;
    private double? _maxMs;
    private volatile Task<Outcome>? _inflight;
    private long _inflightAt;
    private bool _abandoned;              // the running read outlasted the time limit: its result will not be used
    private volatile bool _closed;
    private string? _shutdown;

    /// <summary>How many reads were started (a steady number means it is not read per HWiNFO read).</summary>
    public int Loads => Volatile.Read(ref _loads);

    /// <summary>The list in use (null before the first finished read).</summary>
    public DiskInventory? Last => Volatile.Read(ref _inv);

    /// <summary>Raised on every invalidation; a frame mapped under an older value shows no NVMe drive.</summary>
    public long Generation => Interlocked.Read(ref _gen);

    /// <summary>Marks the list out of date (Windows device change, resume from sleep). Never waits for a read: a read now running
    /// is thrown away when it finishes; the next read with a drive group reads again (within <see cref="MinGap"/> of the last read,
    /// nothing counts as NVMe until it can).</summary>
    public void Invalidate(string reason)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _pending ??= reason;
            _invalidations++;
            Interlocked.Increment(ref _gen);
        }
    }

    /// <summary>No more reads (the HWiNFO source is being disposed). Never waits: a read still running is left to finish on its
    /// own task and its result is not used. Returns whether one was running.</summary>
    public bool Close()
    {
        _closed = true;
        return _inflight is { IsCompleted: false };
    }

    /// <summary>The source says how it stopped: within its time limit or not, with or without a disk read still running.</summary>
    public void RecordShutdown(bool loopEnded, bool readRunning)
    {
        lock (_gate)
        {
            _shutdown = (loopEnded ? "정상 종료" : "종료 제한 시간 초과 — 수집 루프가 제한 시간 안에 끝나지 않음")
                        + (readRunning ? " · 진행 중이던 디스크 조회는 기다리지 않음(결과는 쓰지 않음)" : "");
        }
    }

    public DiskCacheStatus Status
    {
        get
        {
            lock (_gate)
            {
                double? age = _inv is null ? null : Math.Round(_time.GetElapsedTime(_listAt).TotalSeconds, 1);
                var result = _inv is null ? null : _inv.Error is { } e ? "오류: " + e : $"OK {_inv.Disks.Count}개";
                double? running = _inflight is { IsCompleted: false } ? Math.Round(_time.GetElapsedTime(_inflightAt).TotalSeconds, 1) : null;
                return new DiskCacheStatus(age, result, _loads, _lastReason, _invalidations, _pending, _lastMs, _maxMs,
                    Interlocked.Read(ref _gen), _discarded, running, _shutdown);
            }
        }
    }

    /// <summary>The list for a read whose drive groups are <paramref name="driveGroups"/> (null when there are none).</summary>
    public DiskInventory? For(IEnumerable<string> driveGroups) => For(driveGroups, out _, CancellationToken.None);

    /// <summary>
    /// The list for a read whose drive groups are <paramref name="driveGroups"/> (null when there are none), and the generation it
    /// belongs to. Throws <see cref="OperationCanceledException"/> once the cache is closed or <paramref name="ct"/> is cancelled.
    /// </summary>
    public DiskInventory? For(IEnumerable<string> driveGroups, out long generation, CancellationToken ct)
    {
        var key = string.Join("\n", driveGroups.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal));
        Task<Outcome> task;
        lock (_gate)
        {
            ThrowIfClosed();
            if (key.Length == 0)
            {
                // no drive group: nothing is read, but the disks behind the groups may change before they come back
                if (_groups is { Length: > 0 } && _inv is not null)
                {
                    MarkOutOfDate("드라이브 그룹 없음");
                }

                _groups = "";
                generation = Interlocked.Read(ref _gen);
                return null;
            }

            if (_inflight is { } running)
            {
                if (_abandoned)
                {
                    generation = Interlocked.Read(ref _gen);
                    return new DiskInventory([], "이전 디스크 조회가 아직 끝나지 않음 — 새 조회를 시작하지 않고 NVMe를 확정하지 않음");
                }

                task = running; // a second caller waits for the same read
            }
            else if (_inv is null)
            {
                _groups = key;
                var since = _time.GetElapsedTime(_attemptAt);
                if (_attempted && since < MinGap)
                {
                    // the first read was thrown away (invalidated while it ran): the gap holds for it too
                    generation = Interlocked.Read(ref _gen);
                    return new DiskInventory([], $"디스크 목록 갱신 대기({_pending ?? "첫 조회"}, {Math.Ceiling((MinGap - since).TotalSeconds):0}초 뒤 다시 읽음)");
                }

                task = Start(_attempted ? _pending ?? "첫 조회" : "첫 조회");
            }
            else
            {
                if (key != _groups)
                {
                    MarkOutOfDate("드라이브 그룹 변경");
                    _groups = key;
                }

                string? why = _pending is { } p ? p
                    : _inv.Error is not null ? "실패 재시도"
                    : _time.GetElapsedTime(_listAt) >= Ttl ? "TTL"
                    : null;
                if (why is null)
                {
                    generation = Interlocked.Read(ref _gen);
                    return _inv;
                }

                var gap = _inv.Error is not null && _pending is null ? RetryAfterFailure : MinGap;
                var since = _time.GetElapsedTime(_attemptAt);
                if (since < gap)
                {
                    // out of date but too soon to read again: the old list must not be taken for the current disks
                    generation = Interlocked.Read(ref _gen);
                    return _inv.Error is not null && _pending is null
                        ? _inv
                        : new DiskInventory([], $"디스크 목록 갱신 대기({why}, {Math.Ceiling((gap - since).TotalSeconds):0}초 뒤 다시 읽음) — 이전 목록은 쓰지 않음");
                }

                task = Start(why);
            }
        }

        bool done;
        try
        {
            done = task.Wait(_readTimeout, ct);
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException("HWiNFO 수집 종료 중");
        }

        if (!done)
        {
            lock (_gate)
            {
                if (_inflight == task && !_abandoned)
                {
                    _abandoned = true;
                    _inv = new DiskInventory([], $"디스크 조회가 {_readTimeout.TotalSeconds:0}초 안에 끝나지 않음 — 결과를 기다리지 않고 NVMe를 확정하지 않음");
                    _listAt = _attemptAt = _time.GetTimestamp();
                    _attempted = true;
                    _lastReason += " (제한 시간 초과)";
                }

                ThrowIfClosed();
                generation = Interlocked.Read(ref _gen);
                return _inv;
            }
        }

        ThrowIfClosed();
        generation = task.Result.Generation;
        return task.Result.Inventory;
    }

    private void ThrowIfClosed()
    {
        if (_closed)
        {
            throw new OperationCanceledException("HWiNFO 수집 종료 중 — 디스크 목록을 읽지 않음");
        }
    }

    private void MarkOutOfDate(string reason)
    {
        if (_pending is null)
        {
            _invalidations++;
        }

        _pending ??= reason;
        Interlocked.Increment(ref _gen);
    }

    private Task<Outcome> Start(string why)
    {
        var startGen = Interlocked.Read(ref _gen);
        _loads++;
        _abandoned = false;
        _inflightAt = _time.GetTimestamp();
        var task = new Task<Outcome>(() => Run(startGen, why), TaskCreationOptions.LongRunning);
        _inflight = task;
        task.Start(); // after _inflight is set: Run takes the lock to finish, so it cannot finish before this returns
        return task;
    }

    private Outcome Run(long startGen, string why)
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
        lock (_gate)
        {
            _inflight = null;
            _lastMs = ms;
            _maxMs = _maxMs is { } m && m > ms ? m : ms;
            var gen = Interlocked.Read(ref _gen);
            if (_closed || _abandoned)
            {
                // late: the caller stopped waiting (time limit) or the source is shutting down — never used
                _discarded++;
                _abandoned = false;
                _attemptAt = _time.GetTimestamp();
                _attempted = true;
                return new Outcome(new DiskInventory([], "디스크 조회가 늦게 끝나 결과를 쓰지 않음"), gen);
            }

            _attemptAt = _time.GetTimestamp();
            _attempted = true;
            if (gen != startGen)
            {
                // invalidated while Windows was being asked: this list may describe the disks before the change
                _discarded++;
                _lastReason = why + " (조회 중 무효화 — 결과 버림)";
                return new Outcome(new DiskInventory([], $"디스크 목록 갱신 대기({_pending ?? "무효화"}, 조회 중 바뀜 — 결과를 버리고 다시 읽음) — 이전 목록은 쓰지 않음"), gen);
            }

            _inv = next;
            _listAt = _attemptAt;
            _pending = null;
            _lastReason = why;
            return new Outcome(next, gen);
        }
    }
}
