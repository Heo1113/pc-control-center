using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IronPoc;

namespace Iron.Stage2.HwInfo;

/// <summary>What IRON shows from HWiNFO (everything else comes from NVML and Windows). Null = not reported.</summary>
/// <param name="At">When the HTTP response arrived (wall clock; for reports only — freshness never uses it).</param>
/// <param name="MeasuredMs">HWiNFO's own measurement time ("Timestamp ms" of the read): the sensors' time, not the HTTP time.</param>
/// <param name="Sequence">Counts distinct HWiNFO measurements (it grows only when <paramref name="MeasuredMs"/> advances or a restart is
/// confirmed); a UI tick, a repeated response or a reconnect never gives a new number.</param>
/// <param name="Synthetic">The response says it is a synthetic test fixture (RC3 "_notice" / "System: Synthetic Test"), not real sensors.</param>
/// <param name="Generation">HWiNFO sensor generation (+1 on a confirmed restart, see <see cref="MeasurementClock"/>).</param>
/// <param name="Mapping">How each of the three values was found in HWiNFO's response (or why it is N/A): a live REST connection
/// and a mapped sensor are separate questions.</param>
/// <param name="Drives">Each HWiNFO drive group and whether it was confirmed as an NVMe drive against the Windows disk list.</param>
public sealed record HwInfoValues(DateTimeOffset At, double? CpuTctlC, double? CpuPackagePowerW, double? NvmeMaxTempC, Stage2WireView WireView,
    double? MeasuredMs = null, long Sequence = 0, bool Synthetic = false, int Generation = 0, IReadOnlyList<HwInfoSensorMapping>? Mapping = null,
    IReadOnlyList<HwInfoDrive>? Drives = null);

/// <summary>
/// One HWiNFO drive group ("S.M.A.R.T.: …") matched to a Windows physical disk: <paramref name="Class"/> NVME (counted in the highest
/// base NVMe temperature), NOT_NVME (another bus, e.g. SATA) or UNCONFIRMED (no unique disk, no list, or a bus such as USB/RAID that
/// does not show the protocol behind it) — never guessed from the name.
/// </summary>
public sealed record HwInfoDrive(string Sensor, string Class, int? Disk, string? Bus, string? Basis, string? Reason);

/// <summary>
/// One IRON value from HWiNFO and the RC3 mapping result for it: <paramref name="State"/> OK (with the read key and whether
/// it joined the SDB by exact name or by a verified localized alias) or why it is N/A (NO_CANDIDATE, NOT_IN_SDB,
/// UNIT_MISMATCH, AMBIGUOUS, NO_VALUE, TYPE_MISSING, TYPE_INVALID, TYPE_MISMATCH; for the NVMe value also NOT_NVME and BUS_UNCONFIRMED
/// when no drive group is a confirmed NVMe drive). Values that do not map are never estimated.
/// </summary>
public sealed record HwInfoSensorMapping(string Item, string State, string? Key, string? Join, string? Reason);

/// <param name="Invalid">Responses dropped by the RC3 rule (RS ≤ TS ≤ RE violated, or the timestamp went back).</param>
/// <param name="Frozen">Responses whose measurement time had not advanced for longer than allowed (shown as stale, never as live).</param>
/// <summary>The last accepted measurement as the clock knows it, also while its values are hidden (probe and soak diagnostics).</summary>
public sealed record HwInfoClockInfo(double? MeasuredMs, int Generation, long Sequence, int PinRun);

/// <param name="DiskListReads">How many times the Windows disk list was read for the drive mapping (cached; not once per read).</param>
public sealed record HwInfoStats(long Requests, long Ok, long Failed, long SkippedLate, double LongestFailMs, long SdbLoads, long Invalid = 0, long Frozen = 0,
    long Measurements = 0, int DiskListReads = 0);

/// <summary>
/// Read-only HWiNFO REST client for the IRON window (GET /api/sensors/sdb and /api/sensors/read on a loopback address).
/// RC3.2 timing: one request at a time; connect limit = interval (0.25–1 s), request limit = 2 × interval (1–5 s); a period
/// that has already passed is skipped, never caught up; after failures the next try waits longer (up to 5 s). Values
/// older than three intervals are not shown (state <see cref="SourceState.Stale"/>). HWiNFO going away never makes IRON
/// open the WireView USB port: WireView simply becomes N/A.
/// <para>
/// Freshness is HWiNFO's, not HTTP's (IRON-01): each response's measurement time ("Timestamp ms") goes through one
/// <see cref="MeasurementClock"/> that lives as long as this source. A response whose measurement time has not advanced for
/// longer than gates.json freshness.maxFrozenMs (6 s; HWiNFO updates about every 2 s, IRON polls every 1 s, so repeats are
/// normal) is "stale": its values are not shown although the HTTP request succeeded. HTTP errors, timeouts, reconnects and
/// SDB reloads never reset that clock (re-audit: a 503 used to make the same frozen time count as new again); only a
/// confirmed new HWiNFO generation does (<see cref="MeasurementClock"/>: one step back is not enough).
/// </para>
/// <para>
/// Values, state and measurement number are published together as one immutable snapshot and read together
/// (<see cref="Read"/>), so the window never shows values of one moment with the state of another.
/// </para>
/// <para>
/// Transport boundary (IRON-03): http on a loopback address only, no user info, never port 8080; no redirect is followed
/// and no proxy is used (a 3xx is an error); a response larger than <see cref="MaxResponseBytes"/> is refused while it is
/// read.
/// </para>
/// </summary>
public sealed partial class HwInfoRestSource : IDisposable
{
    [GeneratedRegex(@"\b(In|Inlet|Input)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectorInRegex();

    [GeneratedRegex(@"\b(Out|Outlet|Output)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectorOutRegex();

    private static readonly string[] AllowedPaths = ["/api/sensors/sdb", "/api/sensors/read"];
    private readonly Uri _base;
    private long _intervalTicks; // the poll period now (SetInterval may change it while the loop runs)
    private long _wakeGeneration;
    private CancellationTokenSource _wake = new();
    private readonly IronConfig _config;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private readonly object _lifecycle = new();
    private Dictionary<string, SdbMeta>? _sdb;
    private string? _sdbFingerprint;
    private long _requests;
    private long _ok;
    private long _failed;
    private long _skipped;
    private long _sdbLoads;
    private double _longestFail;
    private long _invalid;
    private long _frozen;
    private readonly long _startTs;
    private readonly MeasurementClock _clock = new();
    private readonly PinRun _pins = new();
    private readonly double _maxFrozenMs;
    private readonly DiskInventoryCache _disks;
    private readonly CancellationToken _stopToken; // kept: the source may be disposed while a poll waits for the disk list
    private readonly System.Text.RegularExpressions.Regex _driveGroup;

    /// <summary>Largest /api/sensors/read or /sdb body accepted (a real HWiNFO read is a few hundred KB at most).</summary>
    public const int MaxResponseBytes = 8 * 1024 * 1024;

    /// <param name="disks">Reads the Windows physical disk list for the drive mapping (default: Windows storage queries, see
    /// <see cref="Windows.DiskInventoryReader"/>; tests pass a fixed list). Cached by <see cref="DiskInventoryCache"/>.</param>
    public HwInfoRestSource(Uri baseUrl, TimeSpan interval, IronConfig? config = null, TimeProvider? time = null, HttpMessageHandler? handler = null,
        Func<DiskInventory>? disks = null)
    {
        ValidateBase(baseUrl);
        _base = baseUrl;
        _intervalTicks = Clamp(interval).Ticks;
        _config = config ?? EmbeddedConfig();
        _time = time ?? TimeProvider.System;
        _startTs = _time.GetTimestamp();
        _maxFrozenMs = _config.Gates.GetProperty("freshness").GetProperty("maxFrozenMs").GetDouble();
        _disks = new DiskInventoryCache(disks ?? DefaultDisks, _time);
        _stopToken = _stop.Token;
        _driveGroup = IronModel.Re(_config.Rules.GetProperty("groups").GetProperty("nvme").GetProperty("sensor").GetString()!);
        var (connect, _) = Timeouts(Interval);
        _http = new HttpClient(handler ?? CreateHandler(connect)) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = MaxResponseBytes };
        _snap = new Snapshot(null, new SourceStatus("HWiNFO REST", SourceState.Off, baseUrl.ToString()), 0, 0);
    }

    private static TimeSpan Clamp(TimeSpan interval) => interval < TimeSpan.FromMilliseconds(500) ? TimeSpan.FromMilliseconds(500) : interval;

    /// <summary>The poll period now (at least 0.5 s).</summary>
    public TimeSpan Interval => TimeSpan.FromTicks(Interlocked.Read(ref _intervalTicks));

    /// <summary>
    /// Changes the poll period while the loop runs (thread-safe): for example 5 s while the window is hidden, 1–2 s while it is
    /// shown. A shorter period polls at once (the newest values are wanted now); a longer one takes effect after the current
    /// wait. Values received under a longer period are judged by that period until the next response (they are not shown as
    /// stale only because the period got shorter), so the freshness bound after a change is that of the longer period.
    /// </summary>
    public void SetInterval(TimeSpan interval)
    {
        var next = Clamp(interval);
        var before = TimeSpan.FromTicks(Interlocked.Exchange(ref _intervalTicks, next.Ticks));
        if (next < before)
        {
            PollNow();
        }
    }

    /// <summary>Ends the current wait so the next poll happens now (never more than one request at a time).</summary>
    public void PollNow()
    {
        Interlocked.Increment(ref _wakeGeneration);
        var old = Interlocked.Exchange(ref _wake, new CancellationTokenSource());
        // asynchronously: the poll loop's continuation must never run on the caller's thread (the window's thread)
        _ = old.CancelAsync();
    }

    /// <summary>
    /// How long HWiNFO's measurement time may stand still before its values are hidden, for a poll period: gates.json
    /// maxFrozenMs (6 s) at the foreground periods (1–2 s), and 2 × period + 2 s at longer periods — an advance is only seen at
    /// the next poll (up to one period late) and a response may take up to its request limit, so a 5 s background poll would
    /// otherwise hide live values between polls. 5 s → 12 s.
    /// </summary>
    internal static double FrozenLimitMs(double maxFrozenMs, double intervalMs) => Math.Max(maxFrozenMs, (2 * intervalMs) + 2000);

    private static DiskInventory DefaultDisks() =>
        OperatingSystem.IsWindows() ? Windows.DiskInventoryReader.Read() : new DiskInventory([], "Windows가 아니어서 디스크 목록을 읽지 않음");

    /// <summary>The Windows disk list last read for the drive mapping (null before a response with a drive group). No serial numbers are shown from it.</summary>
    public DiskInventory? DiskList => _disks.Last;

    /// <summary>Age, last result, reads and invalidations of the disk list cache (diagnostics).</summary>
    public DiskCacheStatus DiskCache => _disks.Status;

    /// <summary>
    /// Windows said devices changed or the PC resumed: the disk list is read again before a drive counts as NVMe. From the moment
    /// this returns, no frame (the current one included) shows a drive classified with the old list; CPU, WireView and the
    /// measurement clock are left as they are. Never waits for a disk read.
    /// </summary>
    public void InvalidateDiskList(string reason)
    {
        lock (_publish)
        {
            _disks.Invalidate(reason);
            var s = _snap;
            if (s.Values is { } v && ShowsNvme(v))
            {
                _snap = s with { Values = WithoutNvme(v, reason) };
            }
        }
    }

    private readonly object _publish = new();

    /// <summary>Tests only: runs after a response was mapped and just before its snapshot is published.</summary>
    internal Action? BeforePublish { get; set; }

    /// <summary>
    /// The only way a snapshot is published (IRON-08: never after Dispose began). A snapshot whose drive classes came from a disk
    /// list that has been invalidated since (<see cref="DiskInventoryCache.Generation"/>) is published without them.
    /// </summary>
    private void Publish(Snapshot next)
    {
        lock (_publish)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (next.Values is { } v && next.DiskGeneration != _disks.Generation && ShowsNvme(v))
            {
                next = next with { Values = WithoutNvme(v, _disks.Status.Pending ?? "디스크 목록 무효화") };
            }

            _snap = next;
        }
    }

    private static bool ShowsNvme(HwInfoValues v) => v.NvmeMaxTempC is not null || v.Drives?.Any(d => d.Class == "NVME") == true;

    /// <summary>The same values without the NVMe classification (the disk list behind it is out of date).</summary>
    internal static HwInfoValues WithoutNvme(HwInfoValues v, string reason)
    {
        var why = $"디스크 목록 무효화({reason}) — 다시 읽을 때까지 NVMe로 세지 않음";
        return v with
        {
            NvmeMaxTempC = null,
            Mapping = v.Mapping?.Select(m => m.Item == NvmeItem ? new HwInfoSensorMapping(m.Item, "BUS_UNCONFIRMED", null, null, why) : m).ToList(),
            Drives = v.Drives?.Select(d => d.Class == "NVME" ? new HwInfoDrive(d.Sensor, "UNCONFIRMED", null, null, null, why) : d).ToList(),
        };
    }

    private const string NvmeItem = "NVMe 최대 기본 온도";

    /// <summary>The drive groups of the last mapped response and how each was classified (NVMe or not, and why).</summary>
    public IReadOnlyList<HwInfoDrive>? Drives => _snap.Values?.Drives;

    /// <summary>The RC3 mapping with the Windows disk list for this read's drive groups (read from the cache).</summary>
    private (JsonObject Model, long DiskGeneration) MapWithDisks(JsonElement read, Dictionary<string, SdbMeta> sdb, string source)
    {
        var frame = IronModel.ParseRead(read);
        var drives = _disks.For(frame.Rows.Select(r => r.Sensor).Where(x => _driveGroup.IsMatch(x)), out var generation, _stopToken);
        return (IronModel.MapFrame(frame, sdb, source, _config, drives: drives), generation);
    }

    /// <summary>The read-only loopback contract as a check on the address (IRON-03).</summary>
    public static void ValidateBase(Uri baseUrl)
    {
        if (!baseUrl.IsAbsoluteUri || baseUrl.Scheme != Uri.UriSchemeHttp)
        {
            throw new ArgumentException("HWiNFO REST 주소는 http:// 만 허용합니다.", nameof(baseUrl));
        }

        if (!baseUrl.IsLoopback)
        {
            throw new ArgumentException("HWiNFO REST는 루프백 주소만 허용합니다(LAN 접근은 별도 승인 전 금지).", nameof(baseUrl));
        }

        if (baseUrl.UserInfo.Length > 0)
        {
            throw new ArgumentException("HWiNFO REST 주소에 사용자 정보를 넣을 수 없습니다.", nameof(baseUrl));
        }

        if (baseUrl.Port == 8080)
        {
            throw new ArgumentException("8080은 Basalt 운영 포트입니다. 사용하지 않습니다.", nameof(baseUrl));
        }

        if (baseUrl.AbsolutePath != "/" || baseUrl.Query.Length > 0 || baseUrl.Fragment.Length > 0)
        {
            throw new ArgumentException("HWiNFO REST 주소는 http://127.0.0.1:포트/ 형태만 허용합니다.", nameof(baseUrl));
        }
    }

    /// <summary>The transport the loopback contract needs: no redirect followed, no proxy, no decompression, small headers (IRON-03).</summary>
    public static SocketsHttpHandler CreateHandler(TimeSpan connect) => new()
    {
        ConnectTimeout = connect,
        AllowAutoRedirect = false,
        UseProxy = false,
        Proxy = null,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
        MaxResponseHeadersLength = 64, // KB
        MaxConnectionsPerServer = 1,
        UseCookies = false,
    };

    /// <summary>Connect: the interval (0.25–1 s). Request: two intervals (1–5 s). Same rule as the RC3.2 PoC and collector.</summary>
    public static (TimeSpan Connect, TimeSpan Request) Timeouts(TimeSpan interval) =>
        (TimeSpan.FromMilliseconds(Math.Clamp(interval.TotalMilliseconds, 250, 1000)), TimeSpan.FromMilliseconds(Math.Clamp(interval.TotalMilliseconds * 2, 1000, 5000)));

    /// <summary>The state as of now (same snapshot and clock as <see cref="Latest"/>; prefer <see cref="Read"/> for both).</summary>
    public SourceStatus Status => Read().Status;

    /// <summary>stage2-rc3/config (mapping rules, Stage 1 thresholds, gates), embedded in this assembly.</summary>
    public static IronConfig EmbeddedConfig()
    {
        static JsonElement L(string name)
        {
            using var s = typeof(HwInfoRestSource).Assembly.GetManifestResourceStream("Iron.Stage2.hwinfo." + name)
                          ?? throw new InvalidOperationException("HWiNFO 매핑 설정 리소스가 없습니다: " + name);
            return JsonDocument.Parse(s).RootElement.Clone();
        }

        return new IronConfig { Rules = L("mapping_rules.json"), Thresholds = L("iron_stage1_thresholds.json"), Gates = L("gates.json") };
    }

    private double NowMs => _time.GetElapsedTime(_startTs).TotalMilliseconds;

    private volatile Snapshot _snap;

    /// <summary>
    /// What one response (or failure) left behind, published as a whole: the values (null before the first measurement), the
    /// state, and when (this source's monotonic clock) the last response arrived and the measurement time last advanced.
    /// </summary>
    /// <param name="IntervalMs">The poll period when <paramref name="ReceivedMs"/> was received (a response is judged by the longer of it and the current period).</param>
    private sealed record Snapshot(HwInfoValues? Values, SourceStatus Status, double ReceivedMs, double AdvancedMs, long DiskGeneration = 0, double IntervalMs = 0);

    /// <summary>
    /// Values and state from the same snapshot at the same moment. Values are withheld — and a live state turns stale — when
    /// no response came for three intervals or HWiNFO's measurement time has not advanced for longer than maxFrozenMs (scaled
    /// for long poll periods, <see cref="FrozenLimitMs"/>). The interval is the longer of the current poll period and the one the
    /// response was received under.
    /// </summary>
    public (HwInfoValues? Values, SourceStatus Status) Read()
    {
        var s = _snap;
        if (s.Values is null)
        {
            return (null, s.Status);
        }

        var now = NowMs;
        var frozen = now - s.AdvancedMs;
        var silent = now - s.ReceivedMs;
        var intervalMs = Math.Max(Interval.TotalMilliseconds, s.IntervalMs);
        var frozenLimit = FrozenLimitMs(_maxFrozenMs, intervalMs);
        var showable = silent <= intervalMs * 3 && frozen <= frozenLimit;
        var live = s.Status.State is SourceState.Live or SourceState.Synthetic;
        if (showable)
        {
            // values shown ⇔ live state (re-audit): one failed or dropped response does not make a measurement that is still
            // current by HWiNFO's clock stale — it stays shown under its live state and the detail says what happened; it
            // turns Stale (and hidden) only by its own times above
            return live
                ? (s.Values, s.Status)
                : (s.Values, new SourceStatus("HWiNFO REST", s.Values.Synthetic ? SourceState.Synthetic : SourceState.Live,
                    $"마지막 측정 {Math.Floor(frozen / 1000):0}초 전 · 표시 유지 — 직전 응답: {s.Status.Detail}"));
        }

        // hidden by its own times: the reason is the frozen or missing measurement, the last response only adds to it
        var why = frozen > frozenLimit
            ? $"HWiNFO 측정 시각이 {Math.Floor(frozen / 1000):0}초째 그대로입니다 — 값을 표시하지 않음"
            : $"{Math.Floor(silent / 1000):0}초째 새 측정 없음 — 값을 표시하지 않음";
        var status = s.Status.State == SourceState.Unavailable
            ? s.Status
            : new SourceStatus("HWiNFO REST", SourceState.Stale, live ? why : $"{why} (직전 응답: {s.Status.Detail})");
        return (null, status);
    }

    /// <summary>The clock of the last accepted measurement (diagnostics; values may be hidden by <see cref="Read"/>).</summary>
    public HwInfoClockInfo Clock => _snap.Values is { } v ? new(v.MeasuredMs, v.Generation, v.Sequence, v.WireView.PinRun?.Count ?? 0) : new(null, 0, 0, 0);

    /// <summary>How the last accepted response mapped to the three values (diagnostics; also while the values are hidden).</summary>
    public IReadOnlyList<HwInfoSensorMapping>? Mapping => _snap.Values?.Mapping;

    /// <summary>The newest values, or null (see <see cref="Read"/>).</summary>
    public HwInfoValues? Latest => Read().Values;

    public HwInfoStats Stats => new(Interlocked.Read(ref _requests), Interlocked.Read(ref _ok), Interlocked.Read(ref _failed), Interlocked.Read(ref _skipped),
        _longestFail, Interlocked.Read(ref _sdbLoads), Interlocked.Read(ref _invalid), Interlocked.Read(ref _frozen), Interlocked.Read(ref _measurements), _disks.Loads);

    private long _measurements;

    /// <summary>Starts the polling loop once; never after <see cref="Dispose"/> (serialised with it, IRON-08).</summary>
    public void Start()
    {
        lock (_lifecycle)
        {
            if (_disposed != 0 || _loop is not null)
            {
                return;
            }

            _loop = Task.Run(() => RunAsync(_stop.Token));
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var due = TimeSpan.Zero;
        var consecutiveFailures = 0;
        var wakeSeen = Interlocked.Read(ref _wakeGeneration);
        Publish(_snap with { Status = _snap.Status with { State = SourceState.Connecting } });
        while (!ct.IsCancellationRequested)
        {
            var interval = Interval;
            // never catch up: a period that has already passed is skipped (counted), the next one is waited for
            var now = clock.Elapsed;
            if (now - due >= interval)
            {
                var missed = (long)((now - due) / interval);
                Interlocked.Add(ref _skipped, missed);
                due += interval * missed;
            }

            // the wake token is taken before the generation is compared: a PollNow in between either changed the generation
            // already (no wait) or cancels this very token (the wait ends)
            var wake = Volatile.Read(ref _wake).Token;
            var gen = Interlocked.Read(ref _wakeGeneration);
            if (gen != wakeSeen)
            {
                wakeSeen = gen;
                due = now; // asked to poll now (shorter period, window shown)
            }
            else if (due > now)
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, wake);
                try
                {
                    await Task.Delay(due - now, _time, both.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    wakeSeen = Interlocked.Read(ref _wakeGeneration);
                    due = clock.Elapsed; // woken: poll now, the next period counts from here
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            var started = clock.Elapsed;
            var outcome = await PollOnceAsync(ct).ConfigureAwait(false);
            if (outcome == PollOutcome.Stopped)
            {
                return; // shutting down: nothing is published after this (IRON-08)
            }

            if (outcome == PollOutcome.Ok)
            {
                consecutiveFailures = 0;
                due += Interval;
                continue;
            }

            var took = (clock.Elapsed - started).TotalMilliseconds;
            if (took > _longestFail)
            {
                _longestFail = took;
            }

            consecutiveFailures++;
            // the periods the failing request held are skipped (counted), never sent later
            var period = Interval;
            Interlocked.Add(ref _skipped, (long)(TimeSpan.FromMilliseconds(took) / period));
            // back off while it is down: 1, 2, 4, (max 5) intervals — one request at a time, nothing queued
            var backoff = TimeSpan.FromMilliseconds(Math.Min(period.TotalMilliseconds * Math.Pow(2, Math.Min(consecutiveFailures - 1, 3)), Math.Max(5000, period.TotalMilliseconds)));
            due = clock.Elapsed + backoff;
        }
    }

    internal enum PollOutcome
    {
        Ok,
        Failed,
        Stopped,
    }

    private int _failuresInRow;

    /// <summary>
    /// One poll: the SDB when needed, one /api/sensors/read, then <see cref="Accept"/>. A failure is counted and reported but
    /// leaves the measurement clock alone (a frozen time stays frozen across 503s, timeouts, cut connections and broken JSON);
    /// it only ends the WireView pin run, since a measurement may have been missed.
    /// </summary>
    internal async Task<PollOutcome> PollOnceAsync(CancellationToken ct)
    {
        try
        {
            if (_sdb is null)
            {
                var (sdb, fingerprint) = await LoadSdbAsync(ct).ConfigureAwait(false);
                if (_sdbFingerprint is not null && fingerprint != _sdbFingerprint)
                {
                    _clock.SensorListChanged(); // corroborates a restart; never resets the clock by itself
                }

                _sdbFingerprint = fingerprint;
                _sdb = sdb;
            }

            Interlocked.Increment(ref _requests);
            using var doc = await GetJsonAsync("/api/sensors/read", Timeouts(Interval).Request, ct).ConfigureAwait(false);
            Interlocked.Increment(ref _ok);
            if (ct.IsCancellationRequested)
            {
                return PollOutcome.Stopped; // not published after shutdown began
            }

            Accept(doc.RootElement, _sdb);
            _failuresInRow = 0;
            return PollOutcome.Ok;
        }
        catch (Exception ex) when ((ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) && ex is OperationCanceledException or ObjectDisposedException or HttpRequestException)
        {
            return PollOutcome.Stopped;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException or KeyNotFoundException
                                       or InvalidOperationException or FormatException)
        {
            Interlocked.Increment(ref _failed);
            _failuresInRow++;
            var lost = EndPinRun(); // something between two measurements is unknown
            // read the SDB again only when HWiNFO may really have gone away (no connection, or several failures in a row) or
            // the read no longer matches it — not for every 503 or cut-off body (re-audit: 7 SDB loads for 6 errors)
            if (ex is HttpRequestException { StatusCode: null, HttpRequestError: not HttpRequestError.Unknown } or KeyNotFoundException || _failuresInRow >= 3)
            {
                _sdb = null;
            }

            var reason = ex is InvalidDataException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
            var s = _snap;
            var state = ex is InvalidDataException ? SourceState.Unavailable : s.Values is null ? SourceState.Offline : SourceState.Stale;
            // the values stay in the snapshot with their own times: Read() keeps hiding them by those times, never by this failure alone
            Publish(s with { Values = lost, Status = new SourceStatus("HWiNFO REST", state, Short(reason, 200)) });
            return PollOutcome.Failed;
        }
    }

    private async Task<(Dictionary<string, SdbMeta> Sdb, string Fingerprint)> LoadSdbAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync("/api/sensors/sdb", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        Interlocked.Increment(ref _sdbLoads);
        var sdb = IronModel.ParseSdb(doc.RootElement.Clone()); // throws InvalidDataException for an SDB version other than 1
        return (sdb, Fingerprint(sdb));
    }

    /// <summary>The sensor list as one string (names and units): a different list after a reconnect is a sign of a new HWiNFO.</summary>
    internal static string Fingerprint(Dictionary<string, SdbMeta> sdb) =>
        string.Join("\n", sdb.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "\t" + kv.Value.Unit));

    private sealed class PooledJsonDocument(JsonDocument document, byte[] buffer) : IDisposable
    {
        public JsonElement RootElement => document.RootElement;

        public void Dispose()
        {
            document.Dispose();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<PooledJsonDocument> GetJsonAsync(string path, TimeSpan limit, CancellationToken ct)
    {
        if (!AllowedPaths.Contains(path))
        {
            throw new InvalidOperationException("허용되지 않은 경로: " + path);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        using var resp = await _http.GetAsync(new Uri(_base, path), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        var code = (int)resp.StatusCode;
        if (code is >= 300 and < 400)
        {
            throw new HttpRequestException($"HTTP {code} 리디렉션 거부 (루프백 읽기 전용 경계)");
        }

        if (code != 200)
        {
            throw new HttpRequestException("HTTP " + code);
        }

        if (resp.Content.Headers.ContentLength is long declared && declared > MaxResponseBytes)
        {
            throw new InvalidDataException($"응답이 너무 큽니다 ({declared} 바이트 > {MaxResponseBytes}).");
        }

        // read with a hard limit (a chunked or lying response cannot grow past it) using pooled buffers to avoid LOH churn
        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        var initialCapacity = resp.Content.Headers.ContentLength is > 0 and <= MaxResponseBytes and long len ? (int)len : 64 * 1024;
        var data = ArrayPool<byte>.Shared.Rent(initialCapacity);
        var total = 0;
        try
        {
            while (true)
            {
                if (total >= MaxResponseBytes)
                {
                    var probe = new byte[1];
                    if (await stream.ReadAsync(probe, cts.Token).ConfigureAwait(false) > 0)
                    {
                        throw new InvalidDataException($"응답이 {MaxResponseBytes} 바이트를 넘어 읽기를 중단했습니다.");
                    }

                    break;
                }

                if (total == data.Length)
                {
                    var nextSize = (int)Math.Min((long)data.Length * 2, MaxResponseBytes);
                    var grown = ArrayPool<byte>.Shared.Rent(nextSize);
                    Buffer.BlockCopy(data, 0, grown, 0, total);
                    ArrayPool<byte>.Shared.Return(data);
                    data = grown;
                }

                var toRead = Math.Min(data.Length - total, MaxResponseBytes - total);
                var n = await stream.ReadAsync(data.AsMemory(total, toRead), cts.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                total += n;
            }

            var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(data, 0, total));
            var owned = data;
            data = null!;
            return new PooledJsonDocument(doc, owned);
        }
        finally
        {
            if (data is not null)
            {
                ArrayPool<byte>.Shared.Return(data);
            }
        }
    }

    /// <summary>
    /// Every path where a response is lost or dropped (HTTP error, timeout, cut-off body, timestamps out of order, no measurement
    /// time, a step back) ends the WireView pin run the same way, and the published run says so at once (count 0): the next
    /// measurement starts a new run. The last confirmed values, their measurement time, generation and number stay as they were.
    /// </summary>
    private HwInfoValues? EndPinRun()
    {
        _pins.Break();
        var v = _snap.Values;
        return v is { WireView.Connected: true } ? v with { WireView = v.WireView with { PinRun = [] } } : v;
    }

    /// <summary>
    /// One successful /api/sensors/read: RC3 mapping, then HWiNFO's measurement clock. Publishes values, state and measurement
    /// number as one snapshot; a frozen, older or out-of-order measurement never becomes "live".
    /// </summary>
    internal void Accept(JsonElement read, Dictionary<string, SdbMeta> sdb)
    {
        var synthetic = IsSynthetic(read);
        var (model, diskGeneration) = MapWithDisks(read, sdb, synthetic ? "SYNTHETIC" : "LIVE");
        var now = NowMs;
        var h = model["hwinfo"]!;
        var ts = h["timestampMs"] is JsonNode t ? t.GetValue<double>() : (double?)null;
        var verdict = _clock.Observe(ts, h["ordered"]!.GetValue<bool>(), now);
        var s = _snap;
        if (verdict is ClockVerdict.Invalid or ClockVerdict.Behind)
        {
            Interlocked.Increment(ref _invalid);
            // a dropped response may hide a measurement between the last confirmed one and the next: the pin run ends here like
            // after a failed request (IRON-02 residual: over, over, dropped, over latched the warning). The clock is untouched.
            var kept = EndPinRun();
            // dropped: the last confirmed values keep their own times (they go stale on schedule); only the reason is new
            var detail = verdict == ClockVerdict.Invalid
                ? "타임스탬프 순서 오류로 응답을 버렸습니다 (RS ≤ TS ≤ RE 위반)."
                : $"측정 시각이 이전 값보다 앞선 응답을 버렸습니다 (HWiNFO 재시작 여부 확인 중: 연속 {MeasurementClock.RestartConfirmations}회 필요).";
            Publish(s with { Values = kept, Status = new SourceStatus("HWiNFO REST", s.Values is null ? SourceState.Connecting : SourceState.Stale, detail) });
            return;
        }

        var extracted = Extract(model, _time.GetUtcNow());
        if (verdict is ClockVerdict.New or ClockVerdict.Restarted)
        {
            Interlocked.Increment(ref _measurements);
            var w = extracted.WireView;
            var complete = w.Connected && w.Completeness == "COMPLETE" && w.PinCurrentsA.Count == 6 ? w.PinCurrentsA : null;
            _pins.Add(_clock.LastMs!.Value, _clock.Generation, complete, _maxFrozenMs);
        }

        var frozenMs = now - _clock.AdvancedAt;
        var intervalMs = Interval.TotalMilliseconds;
        if (frozenMs > _maxFrozenMs)
        {
            _pins.Break(); // a frozen stretch: the next new measurement cannot be shown to follow the last one
        }

        var values = extracted with
        {
            MeasuredMs = _clock.LastMs,
            Sequence = _clock.Sequence,
            Synthetic = synthetic,
            WireView = extracted.WireView.Connected ? extracted.WireView with { PinRun = _pins.Current } : extracted.WireView,
            Generation = _clock.Generation,
        };
        SourceStatus status;
        if (frozenMs > FrozenLimitMs(_maxFrozenMs, intervalMs))
        {
            Interlocked.Increment(ref _frozen);
            status = new SourceStatus("HWiNFO REST", SourceState.Stale,
                $"HWiNFO 측정 시각이 {Math.Floor(frozenMs / 1000):0}초째 그대로입니다 (HTTP는 응답) — 값을 표시하지 않음");
        }
        else
        {
            status = new SourceStatus("HWiNFO REST", synthetic ? SourceState.Synthetic : SourceState.Live,
                (verdict == ClockVerdict.Restarted ? "HWiNFO 재시작 확인 (새 측정 세대) — " : "") + (synthetic ? "합성 시험 데이터 (실측 아님) — " + _base : _base.ToString()));
        }

        BeforePublish?.Invoke();
        Publish(new Snapshot(values, status, now, _clock.AdvancedAt, diskGeneration, intervalMs)); // one write: values, state and number belong together
    }

    /// <summary>RC3 synthetic fixtures say so in "_notice" or carry a "System: Synthetic Test" sensor; real HWiNFO has neither.</summary>
    internal static bool IsSynthetic(JsonElement read) =>
        (read.TryGetProperty("_notice", out var n) && n.ValueKind == JsonValueKind.String && n.GetString()!.Contains("SYNTHETIC", StringComparison.OrdinalIgnoreCase))
        || read.EnumerateObject().Any(p => p.Name.StartsWith("System: Synthetic", StringComparison.OrdinalIgnoreCase));

    /// <summary>One /api/sensors/read through the RC3 mapping (units checked against the SDB) to the values IRON shows (no freshness).</summary>
    internal HwInfoValues Map(JsonElement read, Dictionary<string, SdbMeta> sdb, DateTimeOffset at) => Extract(MapWithDisks(read, sdb, "LIVE").Model, at);

    internal static HwInfoValues Extract(JsonObject model, DateTimeOffset at)
    {
        static double? D(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
        var cpu = model["cpu"];
        var nvme = model["nvme"]?.AsArray().Select(n => D(n?["temp"])).Where(t => t is not null).Select(t => t!.Value).ToList() ?? [];
        var wv = model["wireview"];
        var wire = Stage2WireView.None;
        if (wv?["present"]?.GetValue<bool>() == true)
        {
            var completeness = wv["completeness"]?.GetValue<string>() ?? "ABSENT";
            var pins = wv["pins"]?.AsArray() ?? [];
            var amps = pins.Select(p => D(p?["currentA"])).ToList();
            var volts = pins.Select(p => D(p?["voltageV"])).Where(v => v is not null).Select(v => v!.Value).ToList();
            var temps = wv["temperaturesC"]?.AsArray().Select(t => (Name: t?["name"]?.GetValue<string>() ?? "", C: D(t?["valueC"]))).ToList() ?? [];
            // which connector side a temperature is: only when its name says so (In/Inlet/Input, Out/Outlet/Output); the real
            // names come from the user's SDB inventory (G2) — an unnamed single "Connector Temperature" is not guessed
            double? Temp(Regex regex) => temps.FirstOrDefault(t => regex.IsMatch(t.Name) && t.C is not null).C;
            wire = new Stage2WireView(
                Connected: true,
                PowerW: D(wv["totalW"]),
                VoltageV: volts.Count > 0 ? Math.Round(volts.Average(), 2) : null,
                ConnectorInC: Temp(ConnectorInRegex()),
                ConnectorOutC: Temp(ConnectorOutRegex()),
                // all six pins or none: a partial set is never shown as pins (Stage 1 rule: no deviation from partial data)
                PinCurrentsA: completeness == "COMPLETE" ? amps.Select(a => a!.Value).ToList() : [],
                Completeness: completeness);
        }

        return new HwInfoValues(at, D(cpu?["tctlC"]), D(cpu?["packagePowerW"]), nvme.Count > 0 ? nvme.Max() : null, wire, Mapping: MappingOf(model), Drives: DrivesOf(model));
    }

    internal static IReadOnlyList<HwInfoDrive> DrivesOf(JsonObject model)
    {
        static string? S(JsonNode? n) => n?.GetValue<string>();
        return model["drives"]?.AsArray().Where(d => d is not null).Select(d => new HwInfoDrive(S(d!["sensor"]) ?? "", S(d["class"]) ?? "?",
            d["disk"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null, S(d["bus"]), S(d["basis"]), S(d["reason"]))).ToList() ?? [];
    }

    /// <summary>The RC3 mapping result for CPU Tctl, CPU package power and the highest base NVMe temperature.</summary>
    internal static IReadOnlyList<HwInfoSensorMapping> MappingOf(JsonObject model)
    {
        var items = model["mapping"]?["items"]?.AsArray().Where(i => i is not null).Select(i => i!).ToList() ?? [];
        static string? S(JsonNode? n) => n?.GetValue<string>();
        HwInfoSensorMapping One(string label, string item)
        {
            var i = items.FirstOrDefault(x => S(x["item"]) == item);
            return i is null
                ? new HwInfoSensorMapping(label, "NO_CANDIDATE", null, null, "HWiNFO 응답에 해당 센서 그룹 없음")
                : new HwInfoSensorMapping(label, S(i["state"]) ?? "?", S(i["key"]), S(i["join"]), S(i["reason"]));
        }

        var drives = items.Where(x => S(x["item"]) == "nvme.temp").ToList();
        // drives that are not confirmed NVMe drives (another bus, or no unique disk / unknown bus) are listed but never counted
        static bool Excluded(string? state) => state is "NOT_NVME" or "BUS_UNCONFIRMED";
        HwInfoSensorMapping nvme;
        if (drives.Count == 0)
        {
            nvme = new HwInfoSensorMapping("NVMe 최대 기본 온도", "NO_CANDIDATE", null, null, "HWiNFO 응답에 S.M.A.R.T. 드라이브 그룹 없음");
        }
        else
        {
            var confirmed = drives.Where(d => !Excluded(S(d["state"]))).ToList();
            var ok = confirmed.Where(d => S(d["state"]) == "OK").ToList();
            var notes = drives.Where(d => S(d["state"]) != "OK").Select(d => S(d["sensor"]) + ": " + S(d["state"]) + " — " + S(d["reason"])).ToList();
            var state = ok.Count > 0 ? "OK"
                : confirmed.Count > 0 ? S(confirmed[0]["state"]) ?? "?"
                : drives.Any(d => S(d["state"]) == "BUS_UNCONFIRMED") ? "BUS_UNCONFIRMED" : "NOT_NVME";
            var head = ok.Count > 0 ? $"기본 온도 {ok.Count}/{confirmed.Count}개 NVMe 드라이브"
                : confirmed.Count > 0 ? "기본 온도를 읽은 NVMe 드라이브 없음"
                : $"NVMe로 확인된 드라이브 없음(드라이브 그룹 {drives.Count}개)";
            nvme = new HwInfoSensorMapping("NVMe 최대 기본 온도", state,
                ok.Count > 0 ? string.Join(", ", ok.Select(d => S(d["key"]))) : null,
                ok.Count > 0 ? string.Join(",", ok.Select(d => S(d["join"])).Distinct()) : null,
                head + (notes.Count > 0 ? " · " + string.Join(" · ", notes) : ""));
        }

        return [One("CPU Tctl", "cpu.tctl"), One("CPU 패키지 전력", "cpu.packagePower"), nvme];
    }

    private static string Short(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private int _disposed;

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1; // from here Start does nothing
        }

        // never waits for a disk read: a poll waiting for one is released by the cancellation below, and a Windows call that does
        // not return is left to finish on its own task (its result is not used)
        var reading = _disks.Close();
        _stop.Cancel();
        var ended = true;
        try
        {
            ended = _loop?.Wait(TimeSpan.FromSeconds(3)) ?? true;
        }
        catch (AggregateException)
        {
        }

        _disks.RecordShutdown(ended, reading);

        _http.Dispose(); // cancels a request still in flight
        if (ended)
        {
            _stop.Dispose(); // only when the loop no longer waits on it
        }
    }
}
