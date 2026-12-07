using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IronPoc;

public sealed record RawRow(string Sensor, string Path, string Name, string TypeKey, string Raw, double? Num);

public sealed record ReadFrame(double? Rs, double? Ts, double? Re, List<RawRow> Rows);

/// <param name="EType">SDB tReadingType.eType when it is a whole number ≥ 0; null when absent or malformed.</param>
/// <param name="ETypeError">The raw JSON of an eType (or tReadingType) that is present but not such a number; null otherwise (absent ≠ malformed).</param>
public sealed record SdbMeta(string Unit, double? EType, bool Hide, bool Monitoring, string? ETypeError = null);

/// <summary>One Windows physical disk as IRON reads it (number, model, friendly name, serial, STORAGE_BUS_TYPE, drive letters).</summary>
public sealed record DiskInfo(int? Number, string? Model, string? FriendlyName, string? Serial, int? BusType, IReadOnlyList<string> Letters);

/// <summary>
/// The Windows physical disk list given to the mapping (JS opts.drives: { disks: [...], error }). Error = the list could not be read.
/// Supplied from outside the model (Stage 2: Windows; tests and the PoC: fixture files).
/// </summary>
public sealed record DiskInventory(IReadOnlyList<DiskInfo> Disks, string? Error = null)
{
    public static DiskInventory FromJson(JsonElement e)
    {
        string? S(JsonElement o, string k) => Js.Has(o, k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int? I(JsonElement o, string k) => Js.Has(o, k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
        var disks = new List<DiskInfo>();
        if (Js.Has(e, "disks", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in arr.EnumerateArray().Where(Js.IsObj))
            {
                var letters = Js.Has(d, "letters", out var l) && l.ValueKind == JsonValueKind.Array
                    ? l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : [];
                disks.Add(new DiskInfo(I(d, "number"), S(d, "model"), S(d, "friendlyName"), S(d, "serial"), I(d, "busType"), letters));
            }
        }

        var err = Js.Has(e, "error", out var er) && er.ValueKind == JsonValueKind.String && er.GetString()!.Length > 0 ? er.GetString() : null;
        return new DiskInventory(disks, err);
    }
}

/// <summary>config/*.json 세 파일. JS(assets/iron-config.js)와 같은 원본.</summary>
public sealed class IronConfig
{
    public required JsonElement Rules { get; init; }
    public required JsonElement Thresholds { get; init; }
    public required JsonElement Gates { get; init; }

    public static IronConfig Load(string configDir)
    {
        JsonElement L(string n) => JsonDocument.Parse(File.ReadAllText(Path.Combine(configDir, n))).RootElement.Clone();
        return new IronConfig { Rules = L("mapping_rules.json"), Thresholds = L("iron_stage1_thresholds.json"), Gates = L("gates.json") };
    }

    public double Th(string group, string field) => Thresholds.GetProperty(group).GetProperty(field).GetDouble();
}

/// <summary>
/// assets/iron-model.js 의 .NET 이식. 함수 이름·출력 구조·문구가 같아야 하며 tests/fixtures/expected 와 값 단위로 비교된다.
/// </summary>
public static class IronModel
{
    public static readonly string[] Sources = ["LIVE", "LIVE_CAPTURE", "UNVERIFIED_ENDPOINT", "OFFLINE_JSON", "SYNTHETIC"];
    private static readonly HashSet<string> MetaKeys = new(StringComparer.Ordinal) { "tSensorLocation", "tReadingLocation", "tReadingType" };
    private static readonly Regex NumRe = new(@"^[+-]?([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex SettingRe = new(@"^[+-]?([0-9]+(\.[0-9]*)?|\.[0-9]+)$", RegexOptions.CultureInvariant);
    private static readonly Regex TypeKeyRe = new("^[0-9]+$", RegexOptions.CultureInvariant);
    private static readonly Regex DecimalCommaRe = new(",[0-9]{1,2}$", RegexOptions.CultureInvariant);

    /// <summary>설정 파일의 정규식: JS와 같은 뜻이 되도록 ECMAScript 모드(\d = [0-9]).</summary>
    public static Regex Re(string pattern) => new(pattern, RegexOptions.ECMAScript | RegexOptions.CultureInvariant);

    private static void CheckVersion(JsonElement json, string kind)
    {
        if (!Js.IsObj(json)) throw new InvalidDataException(kind + ": JSON 객체가 아닙니다.");
        if (!Js.Has(json, "Version", out var v)) throw new InvalidDataException(kind + ": 'Version' 필드가 없습니다.");
        if (v.ValueKind != JsonValueKind.Number || v.GetDouble() != 1) throw new InvalidDataException(kind + ": 지원하지 않는 Version " + Js.Str(v) + " (지원: 1)");
    }

    public static double? ParseValue(string raw)
    {
        var s = raw.Replace(",", "").Trim();
        if (!NumRe.IsMatch(s)) return null;
        var n = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(n) ? n : null;
    }

    public static ReadFrame ParseRead(JsonElement json)
    {
        CheckVersion(json, "read");
        var rows = new List<RawRow>();
        void Walk(string sensor, JsonElement node, List<string> path)
        {
            foreach (var (k, v) in Js.Keys(node))
            {
                if (!Js.IsObj(v)) continue;
                if (Js.Has(v, "Value", out var value))
                {
                    var isType = TypeKeyRe.IsMatch(k);
                    var rPath = isType ? path : [.. path, k];
                    rows.Add(new RawRow(sensor, string.Join(" / ", rPath), rPath.Count > 0 ? rPath[^1] : "", isType ? k : "", Js.Str(value), ParseValue(Js.Str(value))));
                }
                else
                {
                    Walk(sensor, v, [.. path, k]);
                }
            }
        }

        foreach (var (sensor, v) in Js.Keys(json))
        {
            if (Js.IsObj(v)) Walk(sensor, v, []);
        }

        double? T(string k) => Js.Has(json, k, out var e) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : null;
        return new ReadFrame(T("Timestamp RS ms"), T("Timestamp ms"), T("Timestamp RE ms"), rows);
    }

    public static Dictionary<string, SdbMeta> ParseSdb(JsonElement json)
    {
        CheckVersion(json, "sdb");
        var index = new Dictionary<string, SdbMeta>(StringComparer.Ordinal);
        void Walk(string sensor, JsonElement node, List<string> path)
        {
            foreach (var (k, v) in Js.Keys(node))
            {
                if (!Js.IsObj(v) || MetaKeys.Contains(k)) continue;
                if (Js.Has(v, "hide", out var hide))
                {
                    var isType = TypeKeyRe.IsMatch(k);
                    var rPath = isType ? path : [.. path, k];
                    var key = sensor + "|" + string.Join(" / ", rPath) + "|" + (isType ? k : "");
                    var unit = Js.Has(v, "Unit", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString()! : "";
                    var (eType, eTypeError) = ETypeOf(v);
                    var hidden = (hide.ValueKind == JsonValueKind.Number && hide.GetDouble() == 1) || hide.ValueKind == JsonValueKind.True;
                    var monitoring = !(Js.Has(v, "monitoring", out var mo) && ((mo.ValueKind == JsonValueKind.Number && mo.GetDouble() == 0) || mo.ValueKind == JsonValueKind.False));
                    index[key] = new SdbMeta(unit, eType, hidden, monitoring, eTypeError);
                }
                else
                {
                    Walk(sensor, v, [.. path, k]);
                }
            }
        }

        foreach (var (sensor, v) in Js.Keys(json))
        {
            if (Js.IsObj(v)) Walk(sensor, v, []);
        }

        return index;
    }

    /// <summary>JS eTypeOf와 같다: 0 이상 정수면 값, 없으면 (null, null), 있는데 정수가 아니면 (null, 원문) — 누락과 형식 오류를 구분.</summary>
    private static (double? Value, string? Error) ETypeOf(JsonElement v)
    {
        if (!Js.Has(v, "tReadingType", out var t)) return (null, null);
        if (!Js.IsObj(t)) return (null, "tReadingType=" + t.GetRawText());
        if (!Js.Has(t, "eType", out var e)) return (null, null);
        if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var d) && double.IsFinite(d) && Math.Floor(d) == d && d >= 0) return (d, null);
        return (null, e.GetRawText());
    }

    public static string NormUnit(string? unit, JsonElement rules)
    {
        var u = (unit ?? "").Trim();
        foreach (var (canon, aliases) in Js.Keys(rules.GetProperty("units")))
        {
            if (aliases.EnumerateArray().Any(a => a.GetString() == u)) return canon;
        }

        return u.Length == 0 ? "" : "?" + u;
    }

    private static double? ToBase(double? num, string? unit) => num is not double n ? null : unit switch
    {
        "GB" => n * 1024,
        "°F" => (n - 32) * 5 / 9,
        _ => n,
    };

    public static (double? Value, string? Error) ValidateSetting(string? text, JsonElement spec)
    {
        var t = (text ?? "").Trim();
        var d = spec.GetProperty("decimals").GetInt32();
        var min = spec.GetProperty("min").GetDouble();
        var max = spec.GetProperty("max").GetDouble();
        var range = min.ToString("F" + d, CultureInfo.InvariantCulture) + "~" + max.ToString("F" + d, CultureInfo.InvariantCulture);
        if (t.Length == 0) return (null, "값을 입력하세요 (" + range + ").");
        if (!SettingRe.IsMatch(t)) return (null, "숫자로 입력하세요 (" + range + ").");
        var dot = t.IndexOf('.');
        if (dot >= 0 && t.Length - dot - 1 > d) return (null, d == 0 ? "정수로 입력하세요 (" + range + ")." : "소수 " + d + "자리까지 입력하세요 (" + range + ").");
        var v = double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (v < min || v > max) return (null, range + " 범위로 입력하세요.");
        return (v, null);
    }

    public static (double GpuTempC, double PinA) LimitsOf(IronConfig cfg, double? gpuTempC = null, double? pinA = null)
    {
        var g = gpuTempC ?? cfg.Th("gpuTemperatureC", "default");
        var p = pinA ?? cfg.Th("wireViewPinCurrentA", "default");
        if (ValidateSetting(Js.Num(g), cfg.Thresholds.GetProperty("gpuTemperatureC")).Error is not null) throw new ArgumentOutOfRangeException(nameof(gpuTempC), "GPU 온도 기준이 Stage 1 범위 밖: " + Js.Num(g));
        if (ValidateSetting(Js.Num(p), cfg.Thresholds.GetProperty("wireViewPinCurrentA")).Error is not null) throw new ArgumentOutOfRangeException(nameof(pinA), "핀 전류 기준이 Stage 1 범위 밖: " + Js.Num(p));
        return (g, p);
    }

    private sealed record Row(string Sensor, string Path, string Name, string TypeKey, string Raw, double? Num, string? Unit, string Key, string SdbKey, string? Join,
        double? EType = null, string? ETypeError = null);

    private static readonly Dictionary<string, string> TypeNames = new(StringComparer.Ordinal)
    {
        ["0"] = "NONE", ["1"] = "TEMP", ["2"] = "VOLT", ["3"] = "FAN", ["4"] = "CURRENT", ["5"] = "POWER", ["6"] = "CLOCK", ["7"] = "USAGE", ["8"] = "OTHER",
    };

    private static string TypeName(string k) => k.Length == 0 ? "(없음)" : k + "(" + (TypeNames.TryGetValue(k, out var n) ? n : "?") + ")";

    private static List<string>? Types(JsonElement rule) =>
        Js.Has(rule, "types", out var t) && t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Select(x => x.GetString()!).ToList() : null;

    /// <summary>JS typeProblem과 같다(정확 결합·별칭 결합에 같은 검사).</summary>
    private static string? TypeProblem(Row r, List<string>? types)
    {
        if (types is null) return null;
        var unit = r.Unit is { Length: > 0 } ? " (" + r.Unit + ")" : "";
        if (r.TypeKey.Length == 0) return "type 키 없음: " + r.Key + unit;
        if (!types.Contains(r.TypeKey)) return "type 불일치: " + r.Key + " type " + TypeName(r.TypeKey) + unit + " — 허용 " + string.Join("/", types.Select(TypeName));
        if (r.ETypeError is not null) return "eType 형식 오류: " + r.Key + " eType=" + r.ETypeError;
        if (r.EType is double e && Js.Num(e) != r.TypeKey) return "type 불일치: " + r.Key + " SDB eType " + TypeName(Js.Num(e)) + " ≠ type 키 " + TypeName(r.TypeKey);
        return null;
    }

    private static readonly (string Prefix, string State)[] WhyStates =
        [("단위 불일치", "UNIT_MISMATCH"), ("type 불일치", "TYPE_MISMATCH"), ("eType 형식 오류", "TYPE_INVALID"), ("type 키 없음", "TYPE_MISSING"), ("SDB에 없음", "NOT_IN_SDB")];

    private static string StateOf(List<string> why)
    {
        foreach (var (prefix, state) in WhyStates)
        {
            if (why.Any(w => w.StartsWith(prefix, StringComparison.Ordinal))) return state;
        }

        return "NO_VALUE";
    }

    /// <summary>JS checkRules와 같다: types가 있는 규칙의 단위가 typeCheck.typeUnits를 벗어나면 문제로 보고(빈 목록 = 통과).</summary>
    public static List<string> CheckRules(JsonElement rules)
    {
        var outp = new List<string>();
        var tu = Js.Has(rules, "typeCheck", out var tc) && Js.Has(tc, "typeUnits", out var x) ? x : default;
        foreach (var (g, grp) in Js.Keys(rules.GetProperty("groups")))
        {
            if (!Js.Has(grp, "readings", out var rd)) continue;
            foreach (var (k, r) in Js.Keys(rd))
            {
                var types = Types(r);
                if (types is null) continue;
                foreach (var t in types)
                {
                    if (!TypeNames.ContainsKey(t)) outp.Add(g + "." + k + ": 명세에 없는 type " + t);
                    else if (tu.ValueKind != JsonValueKind.Object || !Js.Has(tu, t, out var us)) outp.Add(g + "." + k + ": type " + t + "의 단위 표 없음");
                    else
                    {
                        var allowed = us.EnumerateArray().Select(u => u.GetString()).ToList();
                        foreach (var u in r.GetProperty("units").EnumerateArray().Select(u => u.GetString()!))
                        {
                            if (!allowed.Contains(u)) outp.Add(g + "." + k + ": type " + TypeName(t) + "에 단위 " + u);
                        }
                    }
                }
            }
        }

        return outp;
    }

    // Windows STORAGE_BUS_TYPE (= MSFT_Disk.BusType). JS BUS_NAMES·NOT_NVME_BUS와 같다.
    private static readonly Dictionary<int, string> BusNames = new()
    {
        [0] = "Unknown", [1] = "SCSI", [2] = "ATAPI", [3] = "ATA", [4] = "1394", [5] = "SSA", [6] = "Fibre Channel", [7] = "USB", [8] = "RAID", [9] = "iSCSI",
        [10] = "SAS", [11] = "SATA", [12] = "SD", [13] = "MMC", [14] = "Virtual", [15] = "File Backed Virtual", [16] = "Storage Spaces", [17] = "NVMe", [18] = "SCM", [19] = "UFS",
    };

    private static readonly HashSet<int> NotNvmeBus = [2, 3, 4, 5, 6, 9, 10, 11, 12, 13, 14, 15, 18, 19];

    public static string BusName(int t) => BusNames.TryGetValue(t, out var n) ? n : "BusType " + t;

    private static string NormModel(string? s) =>
        Re(" (ata|scsi|usb) (disk )?device$").Replace(Re(@"\s+").Replace((s ?? "").ToLowerInvariant(), " ").Trim(), "", 1);

    private static (string Model, string Base, string? Paren, List<string> Letters) DriveName(string sensor)
    {
        var rest = Re(@"^S\.M\.A\.R\.T\.:\s*").Replace(sensor, "", 1);
        var letters = new List<string>();
        var m = Re(@"\[([^\]]*)\]\s*$").Match(rest);
        if (m.Success)
        {
            var toks = Re(@"[\s,;]+").Split(m.Groups[1].Value).Where(x => x.Length > 0).ToList();
            if (toks.Count > 0 && toks.All(x => Re("^[A-Za-z]:$").IsMatch(x)))
            {
                letters = toks.Select(x => x[..1].ToUpperInvariant()).ToList();
                rest = rest[..m.Index];
            }
        }

        rest = rest.Trim();
        var p = Re(@"\(([^()]+)\)$").Match(rest);
        return (rest, p.Success ? rest[..p.Index].Trim() : rest, p.Success ? p.Groups[1].Value.Trim() : null, letters);
    }

    /// <summary>JS classifyDrive와 같다(근거 순서: 일련번호 → 드라이브 문자+모델명 → 모델명; 버스 NVMe(17)만 NVME).</summary>
    public static JsonObject ClassifyDrive(string sensor, DiskInventory? inv)
    {
        var n = DriveName(sensor);
        var o = new JsonObject
        {
            ["sensor"] = sensor, ["class"] = "UNCONFIRMED", ["disk"] = null, ["busType"] = null, ["bus"] = null, ["basis"] = null,
            ["letters"] = Js.Arr(n.Letters.Select(x => (JsonNode?)x)), ["reason"] = null,
        };
        if (inv is null) { o["reason"] = "Windows 장치 목록 없음 — 버스를 확인할 수 없어 NVMe로 세지 않음"; return o; }
        if (inv.Error is not null) { o["reason"] = "Windows 장치 목록을 읽지 못함(" + inv.Error + ") — NVMe로 세지 않음"; return o; }
        var disks = inv.Disks;
        List<string> Names(DiskInfo d) => new[] { d.Model, d.FriendlyName }.Where(x => x is not null && x.Trim().Length > 0).Select(NormModel).ToList();
        bool SameModel(DiskInfo d, string text) => text.Length > 0 && Names(d).Contains(NormModel(text));
        bool ModelOk(DiskInfo d) => SameModel(d, n.Model) || (n.Paren is not null && SameModel(d, n.Base));
        // Windows 장치 이름이 잘린 경우(SCSI 변환 제품명 16자 등): 드라이브 문자로 디스크가 하나로 정해졌을 때만, 12자 이상의 앞부분 일치를 인정
        bool PrefixOk(DiskInfo d)
        {
            var xs = new List<string> { NormModel(n.Model) };
            if (n.Paren is not null) xs.Add(NormModel(n.Base));
            return Names(d).Any(y => y.Length >= 12 && xs.Any(x => x.Length > y.Length && x.StartsWith(y, StringComparison.Ordinal)));
        }
        static string Nums(IEnumerable<DiskInfo> list) => string.Join(", ", list.Select(d => d.Number?.ToString(CultureInfo.InvariantCulture) ?? "null"));
        static string Shown(DiskInfo d) => d.FriendlyName is { Length: > 0 } f ? f : d.Model is { Length: > 0 } m ? m : "?";
        DiskInfo? hit = null;
        string? basis = null;
        if (n.Paren is not null)
        {
            var bySerial = disks.Where(d => d.Serial is not null && d.Serial.Trim().Length > 0 && string.Equals(d.Serial.Trim(), n.Paren, StringComparison.OrdinalIgnoreCase)).ToList();
            if (bySerial.Count == 1) { hit = bySerial[0]; basis = "일련번호"; }
        }

        if (hit is null && n.Letters.Count > 0)
        {
            var l = string.Join(", ", n.Letters.Select(x => x + ":"));
            var byLetters = disks.Where(d => n.Letters.All(x => d.Letters.Select(y => y.ToUpperInvariant()).Contains(x))).ToList();
            if (byLetters.Count == 0) { o["reason"] = "드라이브 문자 " + l + "을(를) 모두 가진 Windows 디스크 없음 — NVMe로 세지 않음"; return o; }
            if (byLetters.Count > 1) { o["reason"] = "드라이브 문자 " + l + "이(가) 디스크 여러 개(" + Nums(byLetters) + ")에 걸침 — 어느 디스크인지 모호, NVMe로 세지 않음"; return o; }
            if (ModelOk(byLetters[0])) { hit = byLetters[0]; basis = "드라이브 문자 " + l + "·모델명"; }
            else if (PrefixOk(byLetters[0])) { hit = byLetters[0]; basis = "드라이브 문자 " + l + "·모델명 앞부분(Windows 이름 잘림)"; }
            else
            {
                o["reason"] = "드라이브 문자 " + l + "은(는) 디스크 " + Nums([byLetters[0]]) + "와 맞지만 모델명이 다름(HWiNFO \"" + n.Model + "\", Windows \"" + Shown(byLetters[0]) + "\") — NVMe로 세지 않음";
                return o;
            }
        }

        if (hit is null)
        {
            var byModel = disks.Where(ModelOk).ToList();
            if (byModel.Count == 0) { o["reason"] = "모델명 \"" + n.Model + "\"인 Windows 디스크 없음" + (n.Letters.Count > 0 ? "" : "(드라이브 문자도 없음)") + " — NVMe로 세지 않음"; return o; }
            if (byModel.Count > 1) { o["reason"] = "같은 모델 디스크 " + byModel.Count + "개(" + Nums(byModel) + ") — 드라이브 문자·일련번호로 구분할 수 없어 모호, NVMe로 세지 않음"; return o; }
            hit = byModel[0];
            basis = "모델명";
        }

        o["disk"] = hit.Number;
        o["busType"] = hit.BusType;
        o["bus"] = hit.BusType is int bt ? BusName(bt) : null;
        o["basis"] = basis;
        var who = "Windows 디스크 " + (hit.Number?.ToString(CultureInfo.InvariantCulture) ?? "null") + "(" + basis + ")";
        if (hit.BusType == 17)
        {
            o["class"] = "NVME";
            o["reason"] = who + " 버스 NVMe";
        }
        else if (hit.BusType is int b2 && NotNvmeBus.Contains(b2))
        {
            o["class"] = "NOT_NVME";
            o["reason"] = who + " 버스 " + BusName(b2) + " — NVMe 최대 기본 온도에 넣지 않음";
        }
        else
        {
            o["reason"] = who + " 버스 " + (hit.BusType is int b3 ? BusName(b3) : "없음") + " — "
                + (hit.BusType == 8 ? "RAID 컨트롤러 뒤의 실제 프로토콜" : hit.BusType == 7 ? "USB 연결 장치 내부의 프로토콜" : "실제 프로토콜") + "을 확인할 수 없어 NVMe로 세지 않음";
        }

        return o;
    }

    /// <summary>
    /// 현지화 이름 → SDB 이름(영어). HWiNFO REST에는 언어와 무관한 식별자가 없어(read는 이름·type 키·Value만) 실측으로 확인한
    /// 별칭(mapping_rules.json readingAliases)만 쓴다. 표에 없는 이름은 그대로 둔다(추정하지 않음). JS aliasIndex와 같다.
    /// </summary>
    private static Dictionary<string, string> AliasIndex(JsonElement rules)
    {
        var idx = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Js.Has(rules, "readingAliases", out var a) || !Js.IsObj(a)) return idx;
        foreach (var (canon, names) in Js.Keys(a))
        {
            if (canon.StartsWith('_') || names.ValueKind != JsonValueKind.Array) continue;
            foreach (var n in names.EnumerateArray()) idx[n.GetString()!] = canon;
        }

        return idx;
    }

    /// <param name="drives">Windows 물리 디스크 목록(JS opts.drives). null = 목록 없음: 드라이브 그룹을 NVMe로 세지 않는다.</param>
    public static JsonObject MapFrame(ReadFrame read, Dictionary<string, SdbMeta> sdb, string source, IronConfig cfg, double? gpuTempC = null, double? pinA = null, DiskInventory? drives = null)
    {
        if (!Sources.Contains(source)) throw new ArgumentException("알 수 없는 데이터 출처: " + source);
        var rules = cfg.Rules;
        var lim = LimitsOf(cfg, gpuTempC, pinA);
        var mapped = 0;
        var unmapped = new List<string>();
        var mismatches = new JsonArray();
        var candidates = new JsonObject();
        var resolved = new JsonObject();
        var commaSuspects = new List<string>();
        var items = new JsonArray();
        var aliasJoins = 0;
        var aliases = AliasIndex(rules);

        var rows = read.Rows.Select(r =>
        {
            var key = r.Sensor + "|" + r.Path + "|" + r.TypeKey;
            var has = sdb.TryGetValue(key, out var meta);
            var (name, sdbKey, join) = (r.Name, key, has ? "exact" : null);
            if (!has && aliases.TryGetValue(r.Name, out var canon))
            {
                // 같은 센서 그룹·같은 type 키의 SDB 리딩에만 결합한다. type 키·eType·단위 검사는 정확 결합과 같이 Pick에서 한다.
                var parts = r.Path.Split(" / ");
                parts[^1] = canon;
                var alt = r.Sensor + "|" + string.Join(" / ", parts) + "|" + r.TypeKey;
                if (sdb.TryGetValue(alt, out var m))
                {
                    (meta, has, name, sdbKey, join) = (m, true, canon, alt, "alias");
                    aliasJoins++;
                }
            }

            if (has) mapped++; else unmapped.Add(key);
            if (DecimalCommaRe.IsMatch(r.Raw.Trim())) commaSuspects.Add(key);
            return new Row(r.Sensor, r.Path, name, r.TypeKey, r.Raw, r.Num, has ? NormUnit(meta!.Unit, rules) : null, key, sdbKey, join, has ? meta!.EType : null, has ? meta!.ETypeError : null);
        }).ToList();

        static List<string> Units(JsonElement rule) => rule.GetProperty("units").EnumerateArray().Select(x => x.GetString()!).ToList();

        // 규칙에 맞는 첫 리딩. 이름이 맞아도 단위가 다르면 거부 사유를 남긴다. 같은 이름의 리딩이 여럿이고 값이 다르면 모호해서
        // 채택하지 않는다(N/A). 항목마다 결과와 사유를 mapping.items에 남긴다(JS pick과 같다).
        Row? Pick(List<Row> list, JsonElement rule, string label, string? sensor = null)
        {
            var re = Re(rule.GetProperty("name").GetString()!);
            var allowed = Units(rule);
            var types = Types(rule);
            Row? found = null;
            Row? ambiguous = null;
            var why = new List<string>();
            foreach (var r in list)
            {
                if (!re.IsMatch(r.Name)) continue;
                if (candidates[label] is not JsonArray c) { c = new JsonArray(); candidates[label] = c; }
                c.Add(r.Key);
                if (r.Unit is null) { why.Add("SDB에 없음: " + r.Key); continue; }
                if (TypeProblem(r, types) is string tp) { why.Add(tp); continue; }
                if (!allowed.Contains(r.Unit))
                {
                    mismatches.Add(new JsonObject { ["item"] = label, ["key"] = r.Key, ["unit"] = r.Unit, ["allowed"] = Js.Arr(allowed.Select(a => (JsonNode?)a)) });
                    why.Add("단위 불일치: " + r.Key + " (" + r.Unit + ")" + (types is not null ? " — type " + TypeName(r.TypeKey) + " 허용 단위 " + string.Join("/", allowed) : ""));
                    continue;
                }

                if (r.Num is null) { why.Add("숫자 아님: " + r.Key); continue; }
                if (found is null) { found = r; continue; }
                if (r.Name == found.Name && Js.Round(r.Num, 6) != Js.Round(found.Num, 6)) ambiguous = r;
            }

            var item = new JsonObject { ["item"] = label, ["sensor"] = sensor, ["state"] = "OK", ["key"] = null, ["join"] = null, ["reason"] = null };
            if (found is not null && ambiguous is not null)
            {
                item["state"] = "AMBIGUOUS";
                item["reason"] = "같은 이름의 리딩이 다른 값: " + found.Key + " = " + found.Raw + ", " + ambiguous.Key + " = " + ambiguous.Raw;
                found = null;
            }
            else if (found is not null)
            {
                item["key"] = found.Key;
                item["join"] = found.Join;
                var notes = new List<string>();
                if (found.Join == "alias") notes.Add("현지화 이름을 SDB 리딩 " + found.SdbKey + "에 결합");
                if (types is not null && found.EType is null) notes.Add("SDB eType 없음 — type 키 " + TypeName(found.TypeKey) + "로 판정(호환)");
                if (notes.Count > 0) item["reason"] = string.Join("; ", notes);
            }
            else
            {
                item["state"] = why.Count == 0 ? "NO_CANDIDATE" : StateOf(why);
                var loose = list.Where(r => r.Unit is null).Select(r => r.Key).ToList();
                item["reason"] = why.Count == 0 ? "이름이 맞는 리딩 없음" + (loose.Count > 0 ? " — SDB와 결합하지 못한 리딩 " + loose.Count + "개: " + string.Join(", ", loose.Take(3)) : "") : string.Join("; ", why);
            }

            items.Add(item);
            resolved[label] = found?.Key;
            return found;
        }

        static double? Val(Row? r, int decimals) => r is null ? null : Js.Round(ToBase(r.Num, r.Unit), decimals);

        List<(string Sensor, Match M, List<Row> Rows)> GroupBy(string sensorRe)
        {
            var re = Re(sensorRe);
            var map = new List<(string Sensor, Match M, List<Row> Rows)>();
            foreach (var r in rows)
            {
                var m = re.Match(r.Sensor);
                if (!m.Success) continue;
                var i = map.FindIndex(x => x.Sensor == r.Sensor);
                if (i < 0) map.Add((r.Sensor, m, [r])); else map[i].Rows.Add(r);
            }

            return map;
        }

        var g = rules.GetProperty("groups");
        JsonElement R(string group, string reading) => g.GetProperty(group).GetProperty("readings").GetProperty(reading);

        // CPU: 같은 물리 CPU([#n] 번호가 같은 그룹: 기본 그룹과 ": Enhanced" 그룹 등)를 합치고, 가장 작은 번호만 쓴다(다른 소켓과 섞지 않음).
        var sockets = new SortedDictionary<int, (List<string> Names, List<Row> Rows)>();
        foreach (var grp in GroupBy(g.GetProperty("cpu").GetProperty("sensor").GetString()!))
        {
            var idx = int.Parse(grp.M.Groups[1].Value, CultureInfo.InvariantCulture);
            if (!sockets.TryGetValue(idx, out var e)) { e = ([], []); sockets[idx] = e; }
            e.Names.Add(grp.Sensor);
            e.Rows.AddRange(grp.Rows);
        }

        int? cpuIndex = sockets.Count > 0 ? sockets.Keys.First() : null;
        var socket = cpuIndex is int ci ? sockets[ci] : (Names: new List<string>(), Rows: new List<Row>());
        var cpuShort = socket.Names.Select(n => Re(@"^CPU \[#\d+\]:\s*").Replace(n, "", 1).Trim()).ToList();
        // 이름: 그 CPU의 다른 그룹 이름 모두의 앞부분인 이름(기본 그룹), 없으면 첫 그룹
        var cpuName = cpuShort.FirstOrDefault(n => cpuShort.All(o => o.StartsWith(n, StringComparison.Ordinal))) ?? cpuShort.FirstOrDefault();
        var cpuLabel = cpuIndex is int li ? "CPU [#" + li + "]" : null;
        var cpu = new JsonObject
        {
            ["name"] = cpuName,
            ["index"] = cpuIndex,
            ["groups"] = Js.Arr(socket.Names.Select(n => (JsonNode?)n)),
            ["tctlC"] = Js.N(Val(Pick(socket.Rows, R("cpu", "tctl"), "cpu.tctl", cpuLabel), 1)),
            ["packagePowerW"] = Js.N(Val(Pick(socket.Rows, R("cpu", "packagePower"), "cpu.packagePower", cpuLabel), 1)),
            ["usagePct"] = Js.N(Val(Pick(socket.Rows, R("cpu", "usage"), "cpu.usage", cpuLabel), 1)),
            ["otherSockets"] = Js.Arr(sockets.Keys.Skip(1).Select(k => (JsonNode?)k)),
        };
        if (sockets.Count > 1)
        {
            var others = string.Join(", ", sockets.Keys.Skip(1).Select(k => "CPU [#" + k + "]"));
            foreach (var it in items)
            {
                if (it!["sensor"]?.GetValue<string>() == cpuLabel && it["state"]!.GetValue<string>() != "OK") it["reason"] = it["reason"]!.GetValue<string>() + " (다른 소켓 " + others + "의 값은 쓰지 않음)";
            }
        }

        // GPUs
        var gpuSensorRe = g.GetProperty("gpu").GetProperty("sensor").GetString()!;
        var byIndex = new Dictionary<int, (List<string> Names, List<Row> Rows)>();
        foreach (var grp in GroupBy(gpuSensorRe))
        {
            var idx = int.Parse(grp.M.Groups[1].Value, CultureInfo.InvariantCulture);
            if (!byIndex.TryGetValue(idx, out var e)) { e = ([], []); byIndex[idx] = e; }
            e.Names.Add(grp.Sensor);
            e.Rows.AddRange(grp.Rows);
        }

        var gre = Re(gpuSensorRe);
        var gpuIdxSet = new HashSet<int>(byIndex.Keys);
        foreach (var k in sdb.Keys)
        {
            var m = gre.Match(k.Split('|')[0]);
            if (m.Success) gpuIdxSet.Add(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        }

        var gpus = new List<JsonObject>();
        foreach (var i in gpuIdxSet.OrderBy(x => x))
        {
            var e = byIndex.TryGetValue(i, out var found) ? found : (Names: new List<string>(), Rows: new List<Row>());
            var L = "gpu[" + i + "].";
            var core = Val(Pick(e.Rows, R("gpu", "coreTemp"), L + "coreTemp"), 1);
            var o = new JsonObject
            {
                ["index"] = i,
                ["name"] = e.Names.Count > 0 ? Re(@"^GPU \[#\d+\]:\s*").Replace(e.Names[0], "", 1).Trim() : null,
                ["coreTempC"] = Js.N(core),
            };
            o["hotspotC"] = Js.N(Val(Pick(e.Rows, R("gpu", "hotspotTemp"), L + "hotspotTemp"), 1));
            o["memJunctionC"] = Js.N(Val(Pick(e.Rows, R("gpu", "memJunctionTemp"), L + "memJunctionTemp"), 1));
            o["powerW"] = Js.N(Val(Pick(e.Rows, R("gpu", "power"), L + "power"), 1));
            o["loadPct"] = Js.N(Val(Pick(e.Rows, R("gpu", "load"), L + "load"), 1));
            o["vramUsedMB"] = Js.N(Val(Pick(e.Rows, R("gpu", "vramUsed"), L + "vramUsed"), 0));
            o["clockMHz"] = Js.N(Val(Pick(e.Rows, R("gpu", "clock"), L + "clock"), 0));
            o["hot"] = core is double c ? c >= lim.GpuTempC : null;
            gpus.Add(o);
        }

        static double? D(JsonNode? n) => n is null ? null : n.GetValue<double>();
        var powers = gpus.Select(x => D(x["powerW"])).ToList();
        var reported = powers.Count(p => p is double v && v >= 0);
        var state = gpus.Count == 0 || reported == 0 ? "UNAVAILABLE" : reported == gpus.Count ? "COMPLETE" : "PARTIAL";
        var gpuPower = new JsonObject { ["state"] = state, ["totalW"] = null, ["reported"] = reported, ["expected"] = gpus.Count };
        if (state == "COMPLETE")
        {
            var sum = 0.0;
            foreach (var p in powers) sum += p!.Value;
            gpuPower["totalW"] = Js.N(Js.Round(sum, 1));
        }

        double? MaxOf(string key)
        {
            var v = gpus.Select(x => D(x[key])).Where(x => x is not null).Select(x => x!.Value).ToList();
            return v.Count > 0 ? v.Max() : null;
        }

        var gpuTemps = new JsonObject { ["coreMaxC"] = Js.N(MaxOf("coreTempC")), ["hotspotMaxC"] = Js.N(MaxOf("hotspotC")), ["memJunctionMaxC"] = Js.N(MaxOf("memJunctionC")) };

        // RAM
        var ramRows = GroupBy(g.GetProperty("ram").GetProperty("sensor").GetString()!).SelectMany(x => x.Rows).ToList();
        var ram = new JsonObject
        {
            ["usedMB"] = Js.N(Val(Pick(ramRows, R("ram", "usedMB"), "ram.usedMB"), 0)),
            ["availableMB"] = Js.N(Val(Pick(ramRows, R("ram", "availableMB"), "ram.availableMB"), 0)),
            ["loadPct"] = Js.N(Val(Pick(ramRows, R("ram", "loadPct"), "ram.loadPct"), 1)),
        };

        JsonArray Many(string group)
        {
            var gr = g.GetProperty(group);
            var arr = new JsonArray();
            foreach (var x in GroupBy(gr.GetProperty("sensor").GetString()!))
            {
                var o = new JsonObject { ["sensor"] = x.Sensor };
                foreach (var (k, rule) in Js.Keys(gr.GetProperty("readings")))
                {
                    o[k] = Js.N(Val(Pick(x.Rows, rule, group + "." + k, x.Sensor), 1));
                }

                arr.Add(o);
            }

            return arr;
        }

        var dimms = Many("dimm");
        // NVMe: S.M.A.R.T. 그룹이라는 이유만으로 세지 않는다. Windows 물리 디스크와 맞고 버스가 NVMe인 그룹만(JS와 같다).
        var nvmeRule = g.GetProperty("nvme");
        var driveList = new JsonArray();
        var nvme = new JsonArray();
        foreach (var x in GroupBy(nvmeRule.GetProperty("sensor").GetString()!))
        {
            var c = ClassifyDrive(x.Sensor, drives);
            driveList.Add(c);
            var cls = c["class"]!.GetValue<string>();
            if (cls != "NVME")
            {
                items.Add(new JsonObject { ["item"] = "nvme.temp", ["sensor"] = x.Sensor, ["state"] = cls == "NOT_NVME" ? "NOT_NVME" : "BUS_UNCONFIRMED", ["key"] = null, ["join"] = null, ["reason"] = c["reason"]!.GetValue<string>() });
                continue;
            }

            var o = new JsonObject { ["sensor"] = x.Sensor, ["disk"] = c["disk"]?.DeepClone() };
            foreach (var (k, rule) in Js.Keys(nvmeRule.GetProperty("readings")))
            {
                o[k] = Js.N(Val(Pick(x.Rows, rule, "nvme." + k, x.Sensor), 1));
                if (k == "temp")
                {
                    var it = items[items.Count - 1]!;
                    var prev = it["reason"]?.GetValue<string>();
                    it["reason"] = (prev is not null ? prev + "; " : "") + c["reason"]!.GetValue<string>();
                }
            }

            nvme.Add(o);
        }

        // WireView
        var wvRule = g.GetProperty("wireview");
        var wvRe = Re(wvRule.GetProperty("sensor").GetString()!);
        var wvRows = rows.Where(r => wvRe.IsMatch(r.Sensor)).ToList();
        var wireview = new JsonObject
        {
            ["present"] = wvRows.Count > 0,
            ["completeness"] = "ABSENT",
            ["presentPins"] = 0,
            ["pins"] = new JsonArray(),
            ["totalW"] = null,
            ["temperaturesC"] = new JsonArray(),
            ["deltaA"] = null,
            ["ownership"] = new JsonObject { ["state"] = "UNCONFIRMED", ["basis"] = "REST 센서 노출만으로는 USB 소유권을 확정하지 않음 — 운영자 확인·프로세스·PnP 증거 필요" },
        };
        if (wvRows.Count > 0)
        {
            var pinRe = Re(wvRule.GetProperty("pinName").GetString()!);
            var pu = wvRule.GetProperty("pinUnits");
            var uA = Units2(pu, "currentA");
            var uV = Units2(pu, "voltageV");
            var uW = Units2(pu, "powerW");
            var cur = new double?[6];
            var volt = new double?[6];
            var pw = new double?[6];
            foreach (var r in wvRows)
            {
                var m = pinRe.Match(r.Path);
                if (!m.Success) continue;
                var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1;
                if (r.Unit is null || r.Num is null) continue;
                if (uA.Contains(r.Unit) && cur[n] is null) { cur[n] = Js.Round(r.Num, 2); resolved["wireview.pin" + m.Groups[1].Value] = r.Key; }
                else if (uV.Contains(r.Unit) && volt[n] is null) volt[n] = Js.Round(r.Num, 2);
                else if (uW.Contains(r.Unit) && pw[n] is null) pw[n] = Js.Round(r.Num, 1);
                else if (!uA.Contains(r.Unit) && !uV.Contains(r.Unit) && !uW.Contains(r.Unit))
                {
                    mismatches.Add(new JsonObject { ["item"] = "wireview.pin" + m.Groups[1].Value, ["key"] = r.Key, ["unit"] = r.Unit, ["allowed"] = new JsonArray("A", "V", "W") });
                }
            }

            var limit = lim.PinA;
            var share = cfg.Thresholds.GetProperty("pinApproachingShare").GetDouble();
            var pins = new JsonArray();
            var levels = new string[6];
            for (var n = 0; n < 6; n++)
            {
                levels[n] = cur[n] is not double a ? "N/A" : a >= limit ? "OVER" : a >= limit * share ? "APPROACHING" : "NORMAL";
                if (cur[n] is null) resolved["wireview.pin" + (n + 1)] = null;
                pins.Add(new JsonObject { ["pin"] = n + 1, ["currentA"] = Js.N(cur[n]), ["voltageV"] = Js.N(volt[n]), ["powerW"] = Js.N(pw[n]), ["level"] = levels[n] });
            }

            var amps = cur.Where(a => a is not null).Select(a => a!.Value).ToList();
            wireview["pins"] = pins;
            wireview["presentPins"] = amps.Count;
            wireview["completeness"] = amps.Count == 6 ? "COMPLETE" : "INCOMPLETE";
            wireview["deltaA"] = amps.Count == 6 ? Js.N(Js.Round(amps.Max() - amps.Min(), 2)) : null;
            var tot = Pick(wvRows.Where(r => !pinRe.IsMatch(r.Path)).ToList(), wvRule.GetProperty("totalPower"), "wireview.totalPower");
            wireview["totalW"] = tot is null ? null : Js.N(Js.Round(tot.Num, 1));
            var tRule = wvRule.GetProperty("temperature");
            var tRe = Re(tRule.GetProperty("name").GetString()!);
            var tUnits = Units(tRule);
            wireview["temperaturesC"] = Js.Arr(wvRows.Where(r => tRe.IsMatch(r.Name) && r.Unit is not null && tUnits.Contains(r.Unit) && r.Num is not null)
                .Select(r => (JsonNode?)new JsonObject { ["name"] = r.Path, ["valueC"] = Js.N(Js.Round(ToBase(r.Num, r.Unit), 1)) }));
            wireview["anyPinOver"] = levels.Contains("OVER");
        }

        var rs = read.Rs;
        var ts = read.Ts;
        var re = read.Re;
        return new JsonObject
        {
            ["source"] = source,
            ["limits"] = new JsonObject { ["gpuTempC"] = lim.GpuTempC, ["pinA"] = lim.PinA },
            ["hwinfo"] = new JsonObject
            {
                ["timestampMs"] = Js.N(ts),
                ["timestampRsMs"] = Js.N(rs),
                ["timestampReMs"] = Js.N(re),
                ["readoutMs"] = ts is not null && rs is not null ? Js.N(Js.Round(ts - rs, 1)) : null,
                ["jsonBuildMs"] = re is not null && ts is not null ? Js.N(Js.Round(re - ts, 1)) : null,
                ["ordered"] = rs is not null && ts is not null && re is not null && rs > 0 && rs <= ts && ts <= re,
            },
            ["cpu"] = cpu,
            ["gpus"] = Js.Arr(gpus),
            ["gpuPower"] = gpuPower,
            ["gpuTemps"] = gpuTemps,
            ["ram"] = ram,
            ["dimms"] = dimms,
            ["nvme"] = nvme,
            ["drives"] = driveList,
            ["wireview"] = wireview,
            ["mapping"] = new JsonObject
            {
                ["readings"] = rows.Count,
                ["mappedToSdb"] = mapped,
                ["mappingPct"] = rows.Count > 0 ? Js.N(Js.Round(mapped * 100.0 / rows.Count, 2)) : 0,
                ["aliasJoins"] = aliasJoins,
                ["items"] = items,
                ["unmappedKeys"] = Js.Arr(unmapped.Take(50).Select(k => (JsonNode?)k)),
                ["unitMismatches"] = mismatches,
                ["candidates"] = candidates,
                ["resolved"] = resolved,
                ["decimalCommaSuspects"] = Js.Arr(commaSuspects.Take(50).Select(k => (JsonNode?)k)),
                ["decimalCommaSuspectCount"] = commaSuspects.Count,
            },
        };

        static List<string> Units2(JsonElement pu, string k) => pu.GetProperty(k).EnumerateArray().Select(x => x.GetString()!).ToList();
    }

    /// <summary>JS summarize 와 같다.</summary>
    public static JsonObject Summarize(JsonObject model, JsonObject tracked)
    {
        var gpuHot = model["gpus"]!.AsArray().Any(x => x!["hot"] is JsonNode h && h.GetValue<bool>());
        var wv = model["wireview"]!;
        var fresh = tracked["freshness"]!.GetValue<string>();
        var pinAlert = tracked["pinAlert"]!.GetValue<bool>();
        var present = wv["present"]!.GetValue<bool>();
        var wvStatus = fresh is "STALE" or "INVALID" ? fresh
            : !present ? "N/A"
            : wv["completeness"]!.GetValue<string>() == "INCOMPLETE" ? "INCOMPLETE (" + wv["presentPins"]!.GetValue<int>() + "/6)"
            : pinAlert ? "핀 불균형 주의" : "OK";
        var status = fresh == "STALE" ? "STALE" : fresh == "INVALID" ? "INVALID"
            : pinAlert && gpuHot ? "핀 불균형 · GPU 온도 주의" : pinAlert ? "핀 불균형 주의" : gpuHot ? "GPU 온도 주의" : "ONLINE";
        var gp = model["gpuPower"]!;
        var gpState = gp["state"]!.GetValue<string>();
        return new JsonObject
        {
            ["source"] = model["source"]!.GetValue<string>(),
            ["status"] = status,
            ["wireViewStatus"] = wvStatus,
            ["gpuPowerText"] = gpState == "COMPLETE" ? Js.Num(gp["totalW"]!.GetValue<double>()) + " W" : gpState == "PARTIAL" ? "일부 미확인" : "N/A",
        };
    }

    /// <summary>JS evaluateG2 와 같다.</summary>
    public static JsonObject EvaluateG2(JsonObject model, IronConfig cfg)
    {
        var G = cfg.Gates.GetProperty("G2");
        var checks = new JsonArray();
        void Add(string name, JsonNode? value, string limit, bool pass) => checks.Add(new JsonObject { ["name"] = name, ["value"] = value, ["limit"] = limit, ["pass"] = pass });
        var mapping = model["mapping"]!;
        var res = mapping["resolved"]!.AsObject();
        var blocking = new JsonArray();
        foreach (var m in mapping["unitMismatches"]!.AsArray())
        {
            var item = m!["item"]!.GetValue<string>();
            if (!res.TryGetPropertyValue(item, out var v) || v is null) blocking.Add(m.DeepClone());
        }

        var pct = mapping["mappingPct"]!.GetValue<double>();
        var pctMin = G.GetProperty("readToSdbMappingPctMin").GetDouble();
        Add("readToSdbMappingPct", pct, ">= " + Js.Num(pctMin), pct >= pctMin);
        var mmMax = G.GetProperty("unitMismatchesMax").GetDouble();
        Add("blockingUnitMismatches", blocking.Count, "<= " + Js.Num(mmMax), blocking.Count <= mmMax);
        var dcCount = mapping["decimalCommaSuspectCount"]!.GetValue<int>();
        var dcMax = G.GetProperty("decimalCommaSuspectsMax").GetDouble();
        Add("decimalCommaSuspects", dcCount, "<= " + Js.Num(dcMax), dcCount <= dcMax);
        var gpus = model["gpus"]!.AsArray();
        var expGpu = G.GetProperty("expectedGpuCount").GetDouble();
        Add("gpuCount", gpus.Count, "== " + Js.Num(expGpu), gpus.Count == expGpu);
        var cpuField = new Dictionary<string, string> { ["tctl"] = "tctlC", ["usage"] = "usagePct", ["packagePower"] = "packagePowerW" };
        var gpuField = new Dictionary<string, string> { ["coreTemp"] = "coreTempC", ["power"] = "powerW", ["load"] = "loadPct", ["hotspotTemp"] = "hotspotC", ["memJunctionTemp"] = "memJunctionC", ["vramUsed"] = "vramUsedMB", ["clock"] = "clockMHz" };
        foreach (var k in G.GetProperty("requiredCpu").EnumerateArray().Select(x => x.GetString()!))
        {
            var v = model["cpu"]![cpuField[k]];
            Add("cpu." + k, v?.DeepClone(), "present", v is not null);
        }

        foreach (var gpu in gpus)
        {
            foreach (var k in G.GetProperty("requiredPerGpu").EnumerateArray().Select(x => x.GetString()!))
            {
                var v = gpu![gpuField[k]];
                Add("gpu[" + gpu["index"]!.GetValue<int>() + "]." + k, v?.DeepClone(), "present", v is not null);
            }
        }

        foreach (var k in G.GetProperty("requiredRam").EnumerateArray().Select(x => x.GetString()!))
        {
            var v = model["ram"]![k];
            Add("ram." + k, v?.DeepClone(), "present", v is not null);
        }

        var info = new JsonObject();
        foreach (var k in G.GetProperty("informational").EnumerateArray().Select(x => x.GetString()!))
        {
            var parts = k.Split('.');
            var (grp, f) = (parts[0], parts[1]);
            if (grp == "cpu") info[k] = model["cpu"]![cpuField[f]] is not null;
            else if (grp == "gpu") info[k] = Js.Arr(gpus.Select(x => (JsonNode?)(x![gpuField[f]] is not null)));
            else if (grp is "dimm" or "nvme") info[k] = Js.Arr(model[grp == "dimm" ? "dimms" : "nvme"]!.AsArray().Select(d => (JsonNode?)(d![f] is not null)));
        }

        var met = checks.All(c => c!["pass"]!.GetValue<bool>());
        var source = model["source"]!.GetValue<string>();
        return new JsonObject
        {
            ["gate"] = "G2",
            ["source"] = source,
            ["criteriaMet"] = met,
            ["verdict"] = source == "LIVE_CAPTURE" ? (met ? "PASS" : "FAIL") : "UNVERIFIED",
            ["checks"] = checks,
            ["blockingUnitMismatches"] = blocking,
            ["informational"] = info,
        };
    }
}

/// <summary>JS createTracker 와 같다: HWiNFO 타임스탬프 기반 신선도와 Stage 1 핀 래치.</summary>
public sealed class Tracker(IronConfig cfg)
{
    private readonly double _maxFrozen = cfg.Gates.GetProperty("freshness").GetProperty("maxFrozenMs").GetDouble();
    private readonly double _maxAge = cfg.Gates.GetProperty("freshness").GetProperty("maxAgeMs").GetDouble();
    private readonly int _latch = cfg.Thresholds.GetProperty("pinLatchReadings").GetInt32();
    private double? _lastTs;
    private double? _lastAdvanceAt;
    private int _pinOver;
    private bool _latched;
    private double? _offset;

    public int Invalid { get; private set; }
    public double? OffsetMs => _offset;

    public void SetClockOffset(double pingT, double t0, double t3) => _offset = pingT - (t0 + t3) / 2;

    public JsonObject Update(JsonObject model, double receivedAt)
    {
        var h = model["hwinfo"]!;
        var ts = h["timestampMs"] is JsonNode t ? t.GetValue<double>() : (double?)null;
        var reasons = new JsonArray();
        var o = new JsonObject { ["freshness"] = "UNKNOWN", ["ageMs"] = null, ["frozenMs"] = null, ["reasons"] = reasons, ["newMeasurement"] = false, ["pinAlert"] = false, ["pinOverCount"] = 0 };
        if (!h["ordered"]!.GetValue<bool>() || ts is null || (_lastTs is not null && ts < _lastTs))
        {
            Invalid++;
            o["freshness"] = "INVALID";
            reasons.Add("타임스탬프 순서 오류(RS<=TS<=RE 위반 또는 역행) — 프레임 폐기");
            return o;
        }

        var isNew = false;
        if (_lastTs is null || ts > _lastTs)
        {
            isNew = true;
            _lastTs = ts;
            _lastAdvanceAt = receivedAt;
        }

        o["newMeasurement"] = isNew;
        var frozen = receivedAt - _lastAdvanceAt!.Value;
        o["frozenMs"] = frozen;
        double? age = _offset is double off ? Js.Round(receivedAt + off - ts.Value, 0) : null;
        o["ageMs"] = Js.N(age);
        var stale = false;
        if (frozen > _maxFrozen) { stale = true; reasons.Add("HWiNFO 타임스탬프가 " + Js.Num(frozen) + " ms 동안 그대로"); }
        if (age is double a && a > _maxAge) { stale = true; reasons.Add("측정 후 " + Js.Num(a) + " ms 경과"); }
        o["freshness"] = stale ? "STALE" : age is null ? "FRESH_BY_PROGRESS" : "FRESH";

        var wv = model["wireview"]!;
        var present = wv["present"]!.GetValue<bool>();
        var presentPins = wv["presentPins"]!.GetValue<int>();
        if (stale || !present || presentPins == 0) { _pinOver = 0; _latched = false; }
        else if (isNew)
        {
            if (wv["anyPinOver"]!.GetValue<bool>()) { _pinOver = Math.Min(_latch, _pinOver + 1); if (_pinOver >= _latch) _latched = true; }
            else { _pinOver = 0; _latched = false; }
        }

        o["pinAlert"] = _latched;
        o["pinOverCount"] = _pinOver;
        return o;
    }
}
