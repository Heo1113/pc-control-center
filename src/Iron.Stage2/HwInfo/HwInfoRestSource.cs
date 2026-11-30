using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using IronPoc;

namespace Iron.Stage2.HwInfo;

/// <summary>What IRON shows from HWiNFO (everything else comes from NVML and Windows). Null = not reported.</summary>
/// <param name="At">When the HTTP response arrived (wall clock; for reports only — freshness never uses it).</param>
/// <param name="MeasuredMs">HWiNFO's own measurement time ("Timestamp ms" of the read): the sensors' time, not the HTTP time.</param>
/// <param name="Sequence">Counts distinct HWiNFO measurements (it grows only when <paramref name="MeasuredMs"/> advances); a UI tick or a
/// repeated response never gives a new number. The WireView pin warning counts only new numbers (IRON-02).</param>
/// <param name="Synthetic">The response says it is a synthetic test fixture (RC3 "_notice" / "System: Synthetic Test"), not real sensors.</param>
public sealed record HwInfoValues(DateTimeOffset At, double? CpuTctlC, double? CpuPackagePowerW, double? NvmeMaxTempC, Stage2WireView WireView,
    double? MeasuredMs = null, long Sequence = 0, bool Synthetic = false);

/// <param name="Invalid">Responses dropped by the RC3 rule (RS ≤ TS ≤ RE violated, or the timestamp went back).</param>
/// <param name="Frozen">Responses whose measurement time had not advanced for longer than allowed (shown as stale, never as live).</param>
public sealed record HwInfoStats(long Requests, long Ok, long Failed, long SkippedLate, double LongestFailMs, long SdbLoads, long Invalid = 0, long Frozen = 0,
    long Measurements = 0);

/// <summary>
/// Read-only HWiNFO REST client for the IRON window (GET /api/sensors/sdb and /api/sensors/read on a loopback address).
/// RC3.2 timing: one request at a time; connect limit = interval (0.25–1 s), request limit = 2 × interval (1–5 s); a period
/// that has already passed is skipped, never caught up; after failures the next try waits longer (up to 5 s). Values
/// older than three intervals are not shown (state <see cref="SourceState.Stale"/>). HWiNFO going away never makes IRON
/// open the WireView USB port: WireView simply becomes N/A.
/// <para>
/// Freshness is HWiNFO's, not HTTP's (IRON-01): each response's measurement time ("Timestamp ms") goes through the RC3
/// tracker. A response whose measurement time has not advanced for longer than gates.json freshness.maxFrozenMs (6 s; HWiNFO
/// updates about every 2 s, IRON polls every 1 s, so repeats are normal) is "stale": its values are not shown although the
/// HTTP request succeeded. A frame breaking RS ≤ TS ≤ RE or going back in time is dropped; going back also means HWiNFO
/// restarted, so the tracker starts over.
/// </para>
/// <para>
/// Transport boundary (IRON-03): http on a loopback address only, no user info, never port 8080; no redirect is followed
/// and no proxy is used (a 3xx is an error); a response larger than <see cref="MaxResponseBytes"/> is refused while it is
/// read.
/// </para>
/// </summary>
public sealed class HwInfoRestSource : IDisposable
{
    private static readonly string[] AllowedPaths = ["/api/sensors/sdb", "/api/sensors/read"];
    private readonly Uri _base;
    private readonly TimeSpan _interval;
    private readonly IronConfig _config;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeSpan _requestLimit;
    private Task? _loop;
    private volatile SourceStatus _status;
    private Dictionary<string, SdbMeta>? _sdb;
    private long _requests;
    private long _ok;
    private long _failed;
    private long _skipped;
    private long _sdbLoads;
    private double _longestFail;
    private long _invalid;
    private long _frozen;
    private long _sequence;
    private readonly long _startTs;
    private Tracker _tracker;
    private double? _lastMeasuredMs;
    private double _lastAdvanceMs;
    private readonly double _maxFrozenMs;

    /// <summary>Largest /api/sensors/read or /sdb body accepted (a real HWiNFO read is a few hundred KB at most).</summary>
    public const int MaxResponseBytes = 8 * 1024 * 1024;

    public HwInfoRestSource(Uri baseUrl, TimeSpan interval, IronConfig? config = null, TimeProvider? time = null, HttpMessageHandler? handler = null)
    {
        ValidateBase(baseUrl);
        _base = baseUrl;
        _interval = interval < TimeSpan.FromMilliseconds(500) ? TimeSpan.FromMilliseconds(500) : interval;
        _config = config ?? EmbeddedConfig();
        _time = time ?? TimeProvider.System;
        _startTs = _time.GetTimestamp();
        _tracker = new Tracker(_config);
        _maxFrozenMs = _config.Gates.GetProperty("freshness").GetProperty("maxFrozenMs").GetDouble();
        var (connect, request) = Timeouts(_interval);
        _requestLimit = request;
        _http = new HttpClient(handler ?? CreateHandler(connect)) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = MaxResponseBytes };
        _status = new SourceStatus("HWiNFO REST", SourceState.Off, baseUrl.ToString());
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

    public SourceStatus Status => _status;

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

    private volatile Fresh? _fresh;

    /// <summary>The values and when (monotonic, this source's clock) they were received and last advanced.</summary>
    private sealed record Fresh(HwInfoValues Values, double ReceivedMs, double AdvancedMs);

    /// <summary>
    /// The newest values, or null when the last response is older than three intervals (no HTTP answer) or HWiNFO's measurement
    /// time has not advanced for longer than maxFrozenMs (HTTP answers, sensors frozen).
    /// </summary>
    public HwInfoValues? Latest
    {
        get
        {
            var f = _fresh;
            if (f is null)
            {
                return null;
            }

            var now = NowMs;
            return now - f.ReceivedMs <= (_interval * 3).TotalMilliseconds && now - f.AdvancedMs <= _maxFrozenMs ? f.Values : null;
        }
    }

    public HwInfoStats Stats => new(Interlocked.Read(ref _requests), Interlocked.Read(ref _ok), Interlocked.Read(ref _failed), Interlocked.Read(ref _skipped),
        _longestFail, Interlocked.Read(ref _sdbLoads), Interlocked.Read(ref _invalid), Interlocked.Read(ref _frozen), Interlocked.Read(ref _sequence));

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    private async Task RunAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var due = TimeSpan.Zero;
        var consecutiveFailures = 0;
        _status = _status with { State = SourceState.Connecting };
        while (!ct.IsCancellationRequested)
        {
            // never catch up: a period that has already passed is skipped (counted), the next one is waited for
            var now = clock.Elapsed;
            if (now - due >= _interval)
            {
                var missed = (long)((now - due) / _interval);
                Interlocked.Add(ref _skipped, missed);
                due += _interval * missed;
            }

            if (due > now)
            {
                try
                {
                    await Task.Delay(due - now, _time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            var started = clock.Elapsed;
            try
            {
                _sdb ??= await LoadSdbAsync(ct).ConfigureAwait(false);
                Interlocked.Increment(ref _requests);
                using var doc = await GetJsonAsync("/api/sensors/read", _requestLimit, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _ok);
                consecutiveFailures = 0;
                if (ct.IsCancellationRequested)
                {
                    return; // not published after shutdown began
                }

                Accept(doc.RootElement, _sdb);
                due += _interval;
            }
            catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException or HttpRequestException)
            {
                return; // shutting down: nothing is published after this (IRON-08)
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException or KeyNotFoundException
                                           or InvalidOperationException or FormatException)
            {
                Interlocked.Increment(ref _failed);
                var took = (clock.Elapsed - started).TotalMilliseconds;
                if (took > _longestFail)
                {
                    _longestFail = took;
                }

                consecutiveFailures++;
                // the periods the failing request held are skipped (counted), never sent later
                Interlocked.Add(ref _skipped, (long)(TimeSpan.FromMilliseconds(took) / _interval));
                _sdb = null; // HWiNFO may have restarted with another sensor list: read the SDB again on reconnect
                _tracker = new Tracker(_config); // and its timestamps start over
                var reason = ex is InvalidDataException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
                _status = new SourceStatus("HWiNFO REST", ex is InvalidDataException ? SourceState.Unavailable : Latest is null ? SourceState.Offline : SourceState.Stale,
                    Short(reason, 200));
                // back off while it is down: 1, 2, 4, (max 5) intervals — one request at a time, nothing queued
                var backoff = TimeSpan.FromMilliseconds(Math.Min(_interval.TotalMilliseconds * Math.Pow(2, Math.Min(consecutiveFailures - 1, 3)), 5000));
                due = clock.Elapsed + backoff;
            }
        }
    }

    private async Task<Dictionary<string, SdbMeta>> LoadSdbAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync("/api/sensors/sdb", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        Interlocked.Increment(ref _sdbLoads);
        return IronModel.ParseSdb(doc.RootElement.Clone()); // throws InvalidDataException for an SDB version other than 1
    }

    private async Task<JsonDocument> GetJsonAsync(string path, TimeSpan limit, CancellationToken ct)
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

        // read with a hard limit (a chunked or lying response cannot grow past it)
        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int n;
        while ((n = await stream.ReadAsync(chunk, cts.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + n > MaxResponseBytes)
            {
                throw new InvalidDataException($"응답이 {MaxResponseBytes} 바이트를 넘어 읽기를 중단했습니다.");
            }

            buffer.Write(chunk, 0, n);
        }

        return JsonDocument.Parse(buffer.ToArray());
    }

    /// <summary>
    /// One successful /api/sensors/read: RC3 mapping, then RC3 freshness on HWiNFO's own measurement time. Sets the values and
    /// the state; a frozen or out-of-order measurement never becomes "live".
    /// </summary>
    internal void Accept(JsonElement read, Dictionary<string, SdbMeta> sdb)
    {
        var synthetic = IsSynthetic(read);
        var model = IronModel.MapFrame(IronModel.ParseRead(read), sdb, synthetic ? "SYNTHETIC" : "LIVE", _config);
        var now = NowMs;
        var f = _tracker.Update(model, now);
        var freshness = f["freshness"]!.GetValue<string>();
        if (freshness == "INVALID")
        {
            Interlocked.Increment(ref _invalid);
            var ts = model["hwinfo"]!["timestampMs"] is JsonNode t ? t.GetValue<double>() : (double?)null;
            if (ts is not null && _lastMeasuredMs is not null && ts < _lastMeasuredMs && model["hwinfo"]!["ordered"]!.GetValue<bool>())
            {
                // the measurement time went back: HWiNFO restarted. Start over (this frame is dropped; the next one counts)
                _tracker = new Tracker(_config);
                _lastMeasuredMs = null;
            }

            _status = new SourceStatus("HWiNFO REST", _fresh is null ? SourceState.Connecting : SourceState.Stale,
                "타임스탬프 순서 오류로 응답을 버렸습니다 (RS ≤ TS ≤ RE 위반 또는 역행).");
            return;
        }

        var measured = model["hwinfo"]!["timestampMs"]!.GetValue<double>();
        if (f["newMeasurement"]!.GetValue<bool>())
        {
            Interlocked.Increment(ref _sequence);
            _lastAdvanceMs = now;
        }

        _lastMeasuredMs = measured;
        var values = Extract(model, _time.GetUtcNow()) with { MeasuredMs = measured, Sequence = Interlocked.Read(ref _sequence), Synthetic = synthetic };
        _fresh = new Fresh(values, now, _lastAdvanceMs);
        if (freshness == "STALE")
        {
            Interlocked.Increment(ref _frozen);
            _status = new SourceStatus("HWiNFO REST", SourceState.Stale,
                $"HWiNFO 측정 시각이 {Math.Floor((now - _lastAdvanceMs) / 1000):0}초째 그대로입니다 (HTTP는 응답) — 값을 표시하지 않음");
            return;
        }

        _status = new SourceStatus("HWiNFO REST", synthetic ? SourceState.Synthetic : SourceState.Live,
            synthetic ? "합성 시험 데이터 (실측 아님) — " + _base : _base.ToString());
    }

    /// <summary>RC3 synthetic fixtures say so in "_notice" or carry a "System: Synthetic Test" sensor; real HWiNFO has neither.</summary>
    internal static bool IsSynthetic(JsonElement read) =>
        (read.TryGetProperty("_notice", out var n) && n.ValueKind == JsonValueKind.String && n.GetString()!.Contains("SYNTHETIC", StringComparison.OrdinalIgnoreCase))
        || read.EnumerateObject().Any(p => p.Name.StartsWith("System: Synthetic", StringComparison.OrdinalIgnoreCase));

    /// <summary>One /api/sensors/read through the RC3 mapping (units checked against the SDB) to the values IRON shows (no freshness).</summary>
    internal HwInfoValues Map(JsonElement read, Dictionary<string, SdbMeta> sdb, DateTimeOffset at) => Extract(IronModel.MapFrame(IronModel.ParseRead(read), sdb, "LIVE", _config), at);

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
            double? Temp(string pattern) => temps.FirstOrDefault(t => System.Text.RegularExpressions.Regex.IsMatch(t.Name, pattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant) && t.C is not null).C;
            wire = new Stage2WireView(
                Connected: true,
                PowerW: D(wv["totalW"]),
                VoltageV: volts.Count > 0 ? Math.Round(volts.Average(), 2) : null,
                ConnectorInC: Temp(@"\b(In|Inlet|Input)\b"),
                ConnectorOutC: Temp(@"\b(Out|Outlet|Output)\b"),
                // all six pins or none: a partial set is never shown as pins (Stage 1 rule: no deviation from partial data)
                PinCurrentsA: completeness == "COMPLETE" ? amps.Select(a => a!.Value).ToList() : [],
                Completeness: completeness);
        }

        return new HwInfoValues(at, D(cpu?["tctlC"]), D(cpu?["packagePowerW"]), nvme.Count > 0 ? nvme.Max() : null, wire);
    }

    private static string Short(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        var ended = true;
        try
        {
            ended = _loop?.Wait(TimeSpan.FromSeconds(3)) ?? true;
        }
        catch (AggregateException)
        {
        }

        _http.Dispose(); // cancels a request still in flight
        if (ended)
        {
            _stop.Dispose(); // only when the loop no longer waits on it
        }
    }
}
