//! HWiNFO REST read and SDB responses mapped to IRON's values: the port of stage2-rc3's shared model (assets/iron-model.js,
//! poc/src/IronModel.cs), checked value for value against tests/fixtures/expected/*.model.json. The rules of
//! config/mapping_rules.json are written out as code here (that file's patterns, same meaning); a name only chooses
//! candidates, and a value is taken only when its SDB unit and type key fit. Nothing that does not map is estimated.

use serde_json::{json, Map, Value};

// ---- JSON helpers with the JS model's semantics ----

/// JS Math.round(v·10^d)/10^d: .5 rounds towards +∞.
pub fn round(v: Option<f64>, d: i32) -> Option<f64> {
    let x = v.filter(|x| x.is_finite())?;
    let f = 10f64.powi(d);
    let y = x * f;
    let mut r = y.floor();
    if y - r >= 0.5 {
        r += 1.0;
    }
    Some(r / f)
}

/// JS String(number).
pub fn num(v: f64) -> String {
    if v.is_nan() {
        "NaN".into()
    } else if v.is_infinite() {
        if v > 0.0 { "Infinity".into() } else { "-Infinity".into() }
    } else if v == v.floor() && v.abs() < 1e21 {
        format!("{v:.0}")
    } else {
        format!("{v}")
    }
}

/// JS String(value) of a JSON value.
fn str_of(v: &Value) -> String {
    match v {
        Value::String(s) => s.clone(),
        Value::Number(n) => n.as_f64().map(num).unwrap_or_default(),
        Value::Bool(b) => b.to_string(),
        Value::Null => "null".into(),
        Value::Object(_) => "[object Object]".into(),
        Value::Array(a) => a.iter().map(|x| if x.is_null() { String::new() } else { str_of(x) }).collect::<Vec<_>>().join(","),
    }
}

fn is_array_index(k: &str) -> bool {
    !k.is_empty() && k.len() <= 10 && !(k.len() > 1 && k.starts_with('0')) && k.bytes().all(|c| c.is_ascii_digit()) && k.parse::<u64>().is_ok_and(|n| n < u32::MAX as u64)
}

/// An object's members in JS order: integer-like keys ascending first, then the rest as written.
fn keys(o: &Map<String, Value>) -> Vec<(&String, &Value)> {
    let mut idx: Vec<_> = o.iter().filter(|(k, _)| is_array_index(k)).collect();
    idx.sort_by_key(|(k, _)| k.parse::<u64>().unwrap_or(0));
    idx.extend(o.iter().filter(|(k, _)| !is_array_index(k)));
    idx
}

fn n(v: Option<f64>) -> Value {
    v.map_or(Value::Null, |x| json!(x))
}

fn f(v: &Value) -> Option<f64> {
    v.as_f64()
}

// ---- parsing ----

#[derive(Clone, Debug)]
pub struct RawRow {
    pub sensor: String,
    pub path: String,
    pub name: String,
    pub type_key: String,
    pub raw: String,
    pub num: Option<f64>,
}

#[derive(Clone, Debug, Default)]
pub struct ReadFrame {
    pub rs: Option<f64>,
    pub ts: Option<f64>,
    pub re: Option<f64>,
    pub rows: Vec<RawRow>,
}

#[derive(Clone, Debug, PartialEq)]
pub struct SdbMeta {
    pub unit: String,
    pub etype: Option<f64>,
    pub etype_error: Option<String>,
}

pub type Sdb = std::collections::HashMap<String, SdbMeta>;

fn check_version(json: &Value, kind: &str) -> Result<(), String> {
    let o = json.as_object().ok_or(format!("{kind}: JSON 객체가 아닙니다."))?;
    let v = o.get("Version").ok_or(format!("{kind}: 'Version' 필드가 없습니다."))?;
    if v.as_f64() != Some(1.0) {
        return Err(format!("{kind}: 지원하지 않는 Version {} (지원: 1)", str_of(v)));
    }
    Ok(())
}

/// A reading's text as a number: thousands commas removed, a plain decimal or exponent form only.
pub fn parse_value(raw: &str) -> Option<f64> {
    let s: String = raw.replace(',', "");
    let s = s.trim();
    let b = s.as_bytes();
    let mut i = 0;
    if i < b.len() && (b[i] == b'+' || b[i] == b'-') {
        i += 1;
    }
    let int_start = i;
    while i < b.len() && b[i].is_ascii_digit() {
        i += 1;
    }
    let int_digits = i - int_start;
    let mut frac_digits = 0;
    if i < b.len() && b[i] == b'.' {
        i += 1;
        let fs = i;
        while i < b.len() && b[i].is_ascii_digit() {
            i += 1;
        }
        frac_digits = i - fs;
    }
    if int_digits == 0 && frac_digits == 0 {
        return None;
    }
    if i < b.len() && (b[i] == b'e' || b[i] == b'E') {
        i += 1;
        if i < b.len() && (b[i] == b'+' || b[i] == b'-') {
            i += 1;
        }
        let es = i;
        while i < b.len() && b[i].is_ascii_digit() {
            i += 1;
        }
        if i == es {
            return None;
        }
    }
    if i != b.len() {
        return None;
    }
    s.parse::<f64>().ok().filter(|x| x.is_finite())
}

fn is_type_key(k: &str) -> bool {
    !k.is_empty() && k.bytes().all(|c| c.is_ascii_digit())
}

pub fn parse_read(json: &Value) -> Result<ReadFrame, String> {
    check_version(json, "read")?;
    let o = json.as_object().expect("checked");
    let mut rows = Vec::new();
    fn walk(sensor: &str, node: &Map<String, Value>, path: &[String], rows: &mut Vec<RawRow>) {
        for (k, v) in keys(node) {
            let Some(vo) = v.as_object() else { continue };
            if let Some(value) = vo.get("Value") {
                let is_type = is_type_key(k);
                let mut p = path.to_vec();
                if !is_type {
                    p.push(k.clone());
                }
                let raw = str_of(value);
                rows.push(RawRow {
                    sensor: sensor.to_string(),
                    path: p.join(" / "),
                    name: p.last().cloned().unwrap_or_default(),
                    type_key: if is_type { k.clone() } else { String::new() },
                    num: parse_value(&raw),
                    raw,
                });
            } else {
                let mut p = path.to_vec();
                p.push(k.clone());
                walk(sensor, vo, &p, rows);
            }
        }
    }
    for (sensor, v) in keys(o) {
        if let Some(vo) = v.as_object() {
            walk(sensor, vo, &[], &mut rows);
        }
    }
    let t = |k: &str| o.get(k).and_then(|v| if v.is_number() { v.as_f64() } else { None });
    Ok(ReadFrame { rs: t("Timestamp RS ms"), ts: t("Timestamp ms"), re: t("Timestamp RE ms"), rows })
}

fn etype_of(v: &Map<String, Value>) -> (Option<f64>, Option<String>) {
    let Some(t) = v.get("tReadingType") else { return (None, None) };
    let Some(to) = t.as_object() else { return (None, Some(format!("tReadingType={t}"))) };
    let Some(e) = to.get("eType") else { return (None, None) };
    match e.as_f64() {
        Some(d) if e.is_number() && d.is_finite() && d.floor() == d && d >= 0.0 => (Some(d), None),
        _ => (None, Some(e.to_string())),
    }
}

pub fn parse_sdb(json: &Value) -> Result<Sdb, String> {
    check_version(json, "sdb")?;
    let o = json.as_object().expect("checked");
    let mut index = Sdb::new();
    fn walk(sensor: &str, node: &Map<String, Value>, path: &[String], index: &mut Sdb) {
        for (k, v) in keys(node) {
            let Some(vo) = v.as_object() else { continue };
            if matches!(k.as_str(), "tSensorLocation" | "tReadingLocation" | "tReadingType") {
                continue;
            }
            if vo.contains_key("hide") {
                let is_type = is_type_key(k);
                let mut p = path.to_vec();
                if !is_type {
                    p.push(k.clone());
                }
                let key = format!("{sensor}|{}|{}", p.join(" / "), if is_type { k.as_str() } else { "" });
                let unit = vo.get("Unit").and_then(Value::as_str).unwrap_or("").to_string();
                let (etype, etype_error) = etype_of(vo);
                index.insert(key, SdbMeta { unit, etype, etype_error });
            } else {
                let mut p = path.to_vec();
                p.push(k.clone());
                walk(sensor, vo, &p, index);
            }
        }
    }
    for (sensor, v) in keys(o) {
        if let Some(vo) = v.as_object() {
            walk(sensor, vo, &[], &mut index);
        }
    }
    Ok(index)
}

const UNITS: &[(&str, &[&str])] = &[
    ("°C", &["°C", "℃", "C", "degC"]),
    ("°F", &["°F", "F"]),
    ("W", &["W"]),
    ("A", &["A"]),
    ("V", &["V"]),
    ("%", &["%"]),
    ("MHz", &["MHz"]),
    ("MB", &["MB", "MiB"]),
    ("GB", &["GB", "GiB"]),
    ("RPM", &["RPM"]),
];

pub fn norm_unit(unit: &str) -> String {
    let u = unit.trim();
    for (canon, aliases) in UNITS {
        if aliases.contains(&u) {
            return canon.to_string();
        }
    }
    if u.is_empty() { String::new() } else { format!("?{u}") }
}

fn to_base(num: Option<f64>, unit: Option<&str>) -> Option<f64> {
    let n = num?;
    Some(match unit {
        Some("GB") => n * 1024.0,
        Some("°F") => (n - 32.0) * 5.0 / 9.0,
        _ => n,
    })
}

/// Verified localized reading names (HWiNFO 8.61 Korean) → the SDB's English name.
const ALIASES: &[(&str, &str)] = &[
    ("CPU 패키지 전력 소비", "CPU Package Power"),
    ("디스크 온도", "Drive Temperature"),
    ("디스크 온도 2", "Drive Temperature 2"),
    ("디스크 온도 3", "Drive Temperature 3"),
];

// ---- rules (mapping_rules.json) ----

#[derive(Clone, Copy)]
struct Rule {
    name: fn(&str) -> bool,
    types: Option<&'static [&'static str]>,
    units: &'static [&'static str],
}

fn one_of(s: &str, set: &[&str]) -> bool {
    set.contains(&s)
}

const CPU_TCTL: Rule = Rule { name: |s| one_of(s, &["Tctl/Tdie", "CPU (Tctl/Tdie", "Tctl/Tdie)", "CPU (Tctl/Tdie)"]), types: Some(&["1"]), units: &["°C"] };
const CPU_PACKAGE: Rule = Rule { name: |s| one_of(s, &["CPU Package Power", "Package Power"]), types: Some(&["5"]), units: &["W"] };
const CPU_USAGE: Rule = Rule { name: |s| s == "Total CPU Usage", types: None, units: &["%"] };
const GPU_CORE: Rule = Rule { name: |s| s == "GPU Temperature", types: None, units: &["°C"] };
const GPU_HOTSPOT: Rule = Rule {
    name: |s| one_of(s, &["GPU Hot Spot Temperature", "GPU HotSpot Temperature", "GPU Hot Spot", "GPU HotSpot"]),
    types: None,
    units: &["°C"],
};
const GPU_MEMJ: Rule = Rule { name: |s| s == "GPU Memory Junction Temperature", types: None, units: &["°C"] };
const GPU_POWER: Rule = Rule { name: |s| one_of(s, &["GPU Power", "Total Board Power", "GPU Power (Total)"]), types: None, units: &["W"] };
const GPU_LOAD: Rule = Rule { name: |s| one_of(s, &["GPU Core Load", "GPU Utilization"]), types: None, units: &["%"] };
const GPU_VRAM: Rule = Rule { name: |s| one_of(s, &["GPU Memory Allocated", "GPU Memory Used", "GPU D3D Memory Dedicated"]), types: None, units: &["MB", "GB"] };
const GPU_CLOCK: Rule = Rule { name: |s| s == "GPU Clock", types: None, units: &["MHz"] };
const RAM_USED: Rule = Rule { name: |s| s == "Physical Memory Used", types: None, units: &["MB", "GB"] };
const RAM_AVAIL: Rule = Rule { name: |s| s == "Physical Memory Available", types: None, units: &["MB", "GB"] };
const RAM_LOAD: Rule = Rule { name: |s| s == "Physical Memory Load", types: None, units: &["%"] };
const DIMM_TEMP: Rule = Rule { name: |s| s.contains("Temperature") || s.starts_with("DIMM"), types: None, units: &["°C"] };
const NVME_TEMP: Rule = Rule { name: |s| one_of(s, &["Drive Temperature", "Temperature"]), types: Some(&["1"]), units: &["°C"] };
const NVME_LIFE: Rule = Rule { name: |s| s.contains("Remaining Life"), types: None, units: &["%"] };
const WV_TOTAL: Rule = Rule { name: |s| one_of(s, &["Total Power", "Power Total", "Connector Power"]), types: None, units: &["W"] };

/// `^CPU \[#(\d+)\]` and `^GPU \[#(\d+)\]`: the index.
fn indexed(sensor: &str, prefix: &str) -> Option<u32> {
    let rest = sensor.strip_prefix(prefix)?;
    let end = rest.find(']')?;
    let d = &rest[..end];
    (!d.is_empty() && d.bytes().all(|c| c.is_ascii_digit())).then(|| d.parse().ok())?
}

/// `^(CPU|GPU) \[#\d+\]:\s*` removed.
fn strip_indexed(sensor: &str, prefix: &str) -> String {
    if indexed(sensor, prefix).is_some() {
        let after = &sensor[sensor.find(']').map_or(0, |i| i + 1)..];
        if let Some(r) = after.strip_prefix(':') {
            return r.trim_start().trim().to_string();
        }
    }
    sensor.trim().to_string()
}

fn is_dimm_sensor(s: &str) -> bool {
    s.contains("DIMM") || s.contains("SPD") || s.contains("DDR5")
}

fn is_drive_sensor(s: &str) -> bool {
    s.starts_with("S.M.A.R.T.:")
}

/// `(?:Pin|12V)\s*#?\s*([1-6])(?![0-9])` anywhere in the path: the pin number.
pub fn pin_of(path: &str) -> Option<usize> {
    let b = path.as_bytes();
    let mut start = 0;
    while start < b.len() {
        let rest = &path[start..];
        let hit = [rest.find("Pin"), rest.find("12V")].into_iter().flatten().min()?;
        let mut i = start + hit + 3;
        let skip_ws = |i: &mut usize| {
            while *i < b.len() && (b[*i] as char).is_ascii_whitespace() {
                *i += 1;
            }
        };
        skip_ws(&mut i);
        if i < b.len() && b[i] == b'#' {
            i += 1;
        }
        skip_ws(&mut i);
        if i < b.len() && (b'1'..=b'6').contains(&b[i]) && !(i + 1 < b.len() && b[i + 1].is_ascii_digit()) {
            return Some((b[i] - b'0') as usize);
        }
        start += hit + 1;
    }
    None
}

// ---- drive classification ----

const BUS_NAMES: &[&str] = &[
    "Unknown", "SCSI", "ATAPI", "ATA", "1394", "SSA", "Fibre Channel", "USB", "RAID", "iSCSI", "SAS", "SATA", "SD", "MMC", "Virtual", "File Backed Virtual",
    "Storage Spaces", "NVMe", "SCM", "UFS",
];
const NOT_NVME_BUS: &[i64] = &[2, 3, 4, 5, 6, 9, 10, 11, 12, 13, 14, 15, 18, 19];

pub fn bus_name(t: i64) -> String {
    usize::try_from(t).ok().and_then(|i| BUS_NAMES.get(i)).map_or(format!("BusType {t}"), |s| s.to_string())
}

/// One Windows physical disk (number, model, friendly name, serial, STORAGE_BUS_TYPE, drive letters).
#[derive(Clone, Debug, Default, PartialEq)]
pub struct DiskInfo {
    pub number: Option<i64>,
    pub model: Option<String>,
    pub friendly_name: Option<String>,
    pub serial: Option<String>,
    pub bus_type: Option<i64>,
    pub letters: Vec<String>,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct DiskInventory {
    pub disks: Vec<DiskInfo>,
    pub error: Option<String>,
}

impl DiskInventory {
    /// The fixture form ({ disks: [...], error }) of the RC3 tests.
    #[cfg_attr(not(test), allow(dead_code))]
    pub fn from_json(e: &Value) -> DiskInventory {
        let s = |o: &Value, k: &str| o.get(k).and_then(Value::as_str).map(String::from);
        let i = |o: &Value, k: &str| o.get(k).and_then(|v| v.as_i64().filter(|x| i32::try_from(*x).is_ok()));
        let disks = e
            .get("disks")
            .and_then(Value::as_array)
            .map(|a| {
                a.iter()
                    .filter(|d| d.is_object())
                    .map(|d| DiskInfo {
                        number: i(d, "number"),
                        model: s(d, "model"),
                        friendly_name: s(d, "friendlyName"),
                        serial: s(d, "serial"),
                        bus_type: i(d, "busType"),
                        letters: d.get("letters").and_then(Value::as_array).map(|l| l.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default(),
                    })
                    .collect()
            })
            .unwrap_or_default();
        let error = e.get("error").and_then(Value::as_str).filter(|x| !x.is_empty()).map(String::from);
        DiskInventory { disks, error }
    }
}

fn norm_model(s: Option<&str>) -> String {
    let lower = s.unwrap_or("").to_lowercase();
    let collapsed = lower.split_whitespace().collect::<Vec<_>>().join(" ");
    for bus in ["ata", "scsi", "usb"] {
        for tail in [format!(" {bus} disk device"), format!(" {bus} device")] {
            if let Some(r) = collapsed.strip_suffix(tail.as_str()) {
                return r.to_string();
            }
        }
    }
    collapsed
}

struct DriveName {
    model: String,
    base: String,
    paren: Option<String>,
    letters: Vec<String>,
}

fn drive_name(sensor: &str) -> DriveName {
    let mut rest = sensor.strip_prefix("S.M.A.R.T.:").map_or(sensor, |r| r.trim_start()).to_string();
    let mut letters = Vec::new();
    // `\[([^\]]*)\]\s*$`
    let t = rest.trim_end();
    if t.ends_with(']') {
        let close = t.len() - 1;
        let prev = t[..close].rfind(']').map_or(0, |i| i + 1);
        if let Some(open) = t[prev..close].find('[').map(|i| prev + i) {
            let toks: Vec<&str> = t[open + 1..close].split(|c: char| c.is_whitespace() || c == ',' || c == ';').filter(|x| !x.is_empty()).collect();
            let is_letter = |x: &str| x.len() == 2 && x.as_bytes()[0].is_ascii_alphabetic() && x.as_bytes()[1] == b':';
            if !toks.is_empty() && toks.iter().all(|x| is_letter(x)) {
                letters = toks.iter().map(|x| x[..1].to_uppercase()).collect();
                rest.truncate(open);
            }
        }
    }
    let rest = rest.trim().to_string();
    // `\(([^()]+)\)$`
    if let Some(body) = rest.strip_suffix(')')
        && let Some(open) = body.rfind('(')
    {
        let inner = &body[open + 1..];
        if !inner.is_empty() && !inner.contains(')') {
            return DriveName { base: rest[..open].trim().to_string(), paren: Some(inner.trim().to_string()), model: rest.clone(), letters };
        }
    }
    DriveName { base: rest.clone(), paren: None, model: rest, letters }
}

/// One HWiNFO drive group matched to a Windows disk: NVME only when that disk's bus is NVMe (17); evidence in the order
/// serial number → drive letters and model → model.
pub fn classify_drive(sensor: &str, inv: Option<&DiskInventory>) -> Value {
    let dn = drive_name(sensor);
    let mut o = json!({
        "sensor": sensor, "class": "UNCONFIRMED", "disk": null, "busType": null, "bus": null, "basis": null,
        "letters": dn.letters, "reason": null,
    });
    let Some(inv) = inv else {
        o["reason"] = json!("Windows 장치 목록 없음 — 버스를 확인할 수 없어 NVMe로 세지 않음");
        return o;
    };
    if let Some(e) = &inv.error {
        o["reason"] = json!(format!("Windows 장치 목록을 읽지 못함({e}) — NVMe로 세지 않음"));
        return o;
    }
    let disks = &inv.disks;
    let names = |d: &DiskInfo| -> Vec<String> {
        [&d.model, &d.friendly_name].into_iter().flatten().filter(|x| !x.trim().is_empty()).map(|x| norm_model(Some(x))).collect()
    };
    let same_model = |d: &DiskInfo, text: &str| !text.is_empty() && names(d).contains(&norm_model(Some(text)));
    let model_ok = |d: &DiskInfo| same_model(d, &dn.model) || (dn.paren.is_some() && same_model(d, &dn.base));
    let prefix_ok = |d: &DiskInfo| {
        let mut xs = vec![norm_model(Some(&dn.model))];
        if dn.paren.is_some() {
            xs.push(norm_model(Some(&dn.base)));
        }
        names(d).iter().any(|y| y.chars().count() >= 12 && xs.iter().any(|x| x.len() > y.len() && x.starts_with(y.as_str())))
    };
    let nums = |list: &[&DiskInfo]| list.iter().map(|d| d.number.map_or("null".into(), |n| n.to_string())).collect::<Vec<_>>().join(", ");
    let shown = |d: &DiskInfo| d.friendly_name.clone().filter(|x| !x.is_empty()).or_else(|| d.model.clone().filter(|x| !x.is_empty())).unwrap_or("?".into());
    let mut hit: Option<&DiskInfo> = None;
    let mut basis = String::new();
    if let Some(p) = &dn.paren {
        let by_serial: Vec<_> = disks.iter().filter(|d| d.serial.as_deref().is_some_and(|s| !s.trim().is_empty() && s.trim().eq_ignore_ascii_case(p))).collect();
        if by_serial.len() == 1 {
            hit = Some(by_serial[0]);
            basis = "일련번호".into();
        }
    }
    if hit.is_none() && !dn.letters.is_empty() {
        let l = dn.letters.iter().map(|x| format!("{x}:")).collect::<Vec<_>>().join(", ");
        let by_letters: Vec<_> = disks.iter().filter(|d| dn.letters.iter().all(|x| d.letters.iter().any(|y| y.to_uppercase() == *x))).collect();
        if by_letters.is_empty() {
            o["reason"] = json!(format!("드라이브 문자 {l}을(를) 모두 가진 Windows 디스크 없음 — NVMe로 세지 않음"));
            return o;
        }
        if by_letters.len() > 1 {
            o["reason"] = json!(format!("드라이브 문자 {l}이(가) 디스크 여러 개({})에 걸침 — 어느 디스크인지 모호, NVMe로 세지 않음", nums(&by_letters)));
            return o;
        }
        let d = by_letters[0];
        if model_ok(d) {
            hit = Some(d);
            basis = format!("드라이브 문자 {l}·모델명");
        } else if prefix_ok(d) {
            hit = Some(d);
            basis = format!("드라이브 문자 {l}·모델명 앞부분(Windows 이름 잘림)");
        } else {
            o["reason"] = json!(format!(
                "드라이브 문자 {l}은(는) 디스크 {}와 맞지만 모델명이 다름(HWiNFO \"{}\", Windows \"{}\") — NVMe로 세지 않음",
                nums(&[d]),
                dn.model,
                shown(d)
            ));
            return o;
        }
    }
    let hit = match hit {
        Some(h) => h,
        None => {
            let by_model: Vec<_> = disks.iter().filter(|d| model_ok(d)).collect();
            if by_model.is_empty() {
                o["reason"] = json!(format!(
                    "모델명 \"{}\"인 Windows 디스크 없음{} — NVMe로 세지 않음",
                    dn.model,
                    if dn.letters.is_empty() { "(드라이브 문자도 없음)" } else { "" }
                ));
                return o;
            }
            if by_model.len() > 1 {
                o["reason"] = json!(format!("같은 모델 디스크 {}개({}) — 드라이브 문자·일련번호로 구분할 수 없어 모호, NVMe로 세지 않음", by_model.len(), nums(&by_model)));
                return o;
            }
            basis = "모델명".into();
            by_model[0]
        }
    };
    o["disk"] = json!(hit.number);
    o["busType"] = json!(hit.bus_type);
    o["bus"] = hit.bus_type.map_or(Value::Null, |b| json!(bus_name(b)));
    o["basis"] = json!(basis);
    let who = format!("Windows 디스크 {}({basis})", hit.number.map_or("null".into(), |n| n.to_string()));
    match hit.bus_type {
        Some(17) => {
            o["class"] = json!("NVME");
            o["reason"] = json!(format!("{who} 버스 NVMe"));
        }
        Some(b) if NOT_NVME_BUS.contains(&b) => {
            o["class"] = json!("NOT_NVME");
            o["reason"] = json!(format!("{who} 버스 {} — NVMe 최대 기본 온도에 넣지 않음", bus_name(b)));
        }
        b => {
            let what = match b {
                Some(8) => "RAID 컨트롤러 뒤의 실제 프로토콜",
                Some(7) => "USB 연결 장치 내부의 프로토콜",
                _ => "실제 프로토콜",
            };
            o["reason"] = json!(format!("{who} 버스 {} — {what}을 확인할 수 없어 NVMe로 세지 않음", b.map_or("없음".into(), bus_name)));
        }
    }
    o
}

// ---- the frame ----

#[derive(Clone, Debug)]
struct Row {
    sensor: String,
    path: String,
    name: String,
    type_key: String,
    raw: String,
    num: Option<f64>,
    unit: Option<String>,
    key: String,
    sdb_key: String,
    join: Option<&'static str>,
    etype: Option<f64>,
    etype_error: Option<String>,
}

fn type_name(k: &str) -> String {
    const NAMES: [&str; 9] = ["NONE", "TEMP", "VOLT", "FAN", "CURRENT", "POWER", "CLOCK", "USAGE", "OTHER"];
    if k.is_empty() {
        return "(없음)".into();
    }
    let n = k.parse::<usize>().ok().filter(|_| k.len() == 1).and_then(|i| NAMES.get(i).copied()).unwrap_or("?");
    format!("{k}({n})")
}

fn type_problem(r: &Row, types: Option<&[&str]>) -> Option<String> {
    let types = types?;
    let unit = r.unit.as_deref().filter(|u| !u.is_empty()).map(|u| format!(" ({u})")).unwrap_or_default();
    if r.type_key.is_empty() {
        return Some(format!("type 키 없음: {}{unit}", r.key));
    }
    if !types.contains(&r.type_key.as_str()) {
        let allowed = types.iter().map(|t| type_name(t)).collect::<Vec<_>>().join("/");
        return Some(format!("type 불일치: {} type {}{unit} — 허용 {allowed}", r.key, type_name(&r.type_key)));
    }
    if let Some(e) = &r.etype_error {
        return Some(format!("eType 형식 오류: {} eType={e}", r.key));
    }
    if let Some(e) = r.etype
        && num(e) != r.type_key
    {
        return Some(format!("type 불일치: {} SDB eType {} ≠ type 키 {}", r.key, type_name(&num(e)), type_name(&r.type_key)));
    }
    None
}

fn state_of(why: &[String]) -> &'static str {
    for (prefix, state) in [("단위 불일치", "UNIT_MISMATCH"), ("type 불일치", "TYPE_MISMATCH"), ("eType 형식 오류", "TYPE_INVALID"), ("type 키 없음", "TYPE_MISSING"), ("SDB에 없음", "NOT_IN_SDB")] {
        if why.iter().any(|w| w.starts_with(prefix)) {
            return state;
        }
    }
    "NO_VALUE"
}

#[derive(Default)]
struct Mapper {
    items: Vec<Value>,
    candidates: Map<String, Value>,
    resolved: Map<String, Value>,
    mismatches: Vec<Value>,
}

impl Mapper {
    /// The first reading the rule fits. A name that fits with the wrong unit or type is refused with its reason; readings
    /// of the same name with different values are ambiguous (N/A).
    fn pick<'a>(&mut self, list: &[&'a Row], rule: Rule, label: &str, sensor: Option<&str>) -> Option<&'a Row> {
        let mut found: Option<&Row> = None;
        let mut ambiguous: Option<&Row> = None;
        let mut why = Vec::new();
        for r in list {
            if !(rule.name)(&r.name) {
                continue;
            }
            self.candidates.entry(label.to_string()).or_insert_with(|| json!([])).as_array_mut().expect("array").push(json!(r.key));
            let Some(unit) = &r.unit else {
                why.push(format!("SDB에 없음: {}", r.key));
                continue;
            };
            if let Some(tp) = type_problem(r, rule.types) {
                why.push(tp);
                continue;
            }
            if !rule.units.contains(&unit.as_str()) {
                self.mismatches.push(json!({ "item": label, "key": r.key, "unit": unit, "allowed": rule.units }));
                let tail = if rule.types.is_some() { format!(" — type {} 허용 단위 {}", type_name(&r.type_key), rule.units.join("/")) } else { String::new() };
                why.push(format!("단위 불일치: {} ({unit}){tail}", r.key));
                continue;
            }
            if r.num.is_none() {
                why.push(format!("숫자 아님: {}", r.key));
                continue;
            }
            match found {
                None => found = Some(r),
                Some(fd) => {
                    if r.name == fd.name && round(r.num, 6) != round(fd.num, 6) {
                        ambiguous = Some(r);
                    }
                }
            }
        }
        let mut item = json!({ "item": label, "sensor": sensor, "state": "OK", "key": null, "join": null, "reason": null });
        if let (Some(fd), Some(am)) = (found, ambiguous) {
            item["state"] = json!("AMBIGUOUS");
            item["reason"] = json!(format!("같은 이름의 리딩이 다른 값: {} = {}, {} = {}", fd.key, fd.raw, am.key, am.raw));
            found = None;
        } else if let Some(fd) = found {
            item["key"] = json!(fd.key);
            item["join"] = json!(fd.join);
            let mut notes = Vec::new();
            if fd.join == Some("alias") {
                notes.push(format!("현지화 이름을 SDB 리딩 {}에 결합", fd.sdb_key));
            }
            if rule.types.is_some() && fd.etype.is_none() {
                notes.push(format!("SDB eType 없음 — type 키 {}로 판정(호환)", type_name(&fd.type_key)));
            }
            if !notes.is_empty() {
                item["reason"] = json!(notes.join("; "));
            }
        } else {
            item["state"] = json!(if why.is_empty() { "NO_CANDIDATE" } else { state_of(&why) });
            let loose: Vec<&str> = list.iter().filter(|r| r.unit.is_none()).map(|r| r.key.as_str()).collect();
            item["reason"] = json!(if why.is_empty() {
                format!(
                    "이름이 맞는 리딩 없음{}",
                    if loose.is_empty() { String::new() } else { format!(" — SDB와 결합하지 못한 리딩 {}개: {}", loose.len(), loose.iter().take(3).copied().collect::<Vec<_>>().join(", ")) }
                )
            } else {
                why.join("; ")
            });
        }
        self.items.push(item);
        self.resolved.insert(label.to_string(), found.map_or(Value::Null, |r| json!(r.key)));
        found
    }
}

fn val(r: Option<&Row>, d: i32) -> Option<f64> {
    let r = r?;
    round(to_base(r.num, r.unit.as_deref()), d)
}

/// Groups of rows whose sensor matches, in the order the sensors first appear.
fn group_by(rows: &[Row], matches: impl Fn(&str) -> bool) -> Vec<(&str, Vec<&Row>)> {
    let mut out: Vec<(&str, Vec<&Row>)> = Vec::new();
    for r in rows {
        if !matches(&r.sensor) {
            continue;
        }
        match out.iter_mut().find(|(s, _)| *s == r.sensor) {
            Some((_, v)) => v.push(r),
            None => out.push((&r.sensor, vec![r])),
        }
    }
    out
}

pub const PIN_APPROACHING_SHARE: f64 = 0.72;

/// The model of one read: the same members, values and texts as the JS model's mapFrame.
pub fn map_frame(read: &ReadFrame, sdb: &Sdb, source: &str, gpu_temp_c: f64, pin_a: f64, drives: Option<&DiskInventory>) -> Value {
    let mut m = Mapper::default();
    let mut mapped = 0usize;
    let mut unmapped = Vec::new();
    let mut comma = Vec::new();
    let mut alias_joins = 0usize;
    let rows: Vec<Row> = read
        .rows
        .iter()
        .map(|r| {
            let key = format!("{}|{}|{}", r.sensor, r.path, r.type_key);
            let mut meta = sdb.get(&key);
            let (mut name, mut sdb_key, mut join) = (r.name.clone(), key.clone(), meta.map(|_| "exact"));
            if meta.is_none()
                && let Some((_, canon)) = ALIASES.iter().find(|(a, _)| *a == r.name)
            {
                let mut parts: Vec<&str> = r.path.split(" / ").collect();
                if let Some(last) = parts.last_mut() {
                    *last = canon;
                }
                let alt = format!("{}|{}|{}", r.sensor, parts.join(" / "), r.type_key);
                if let Some(mm) = sdb.get(&alt) {
                    meta = Some(mm);
                    name = canon.to_string();
                    sdb_key = alt;
                    join = Some("alias");
                    alias_joins += 1;
                }
            }
            if meta.is_some() {
                mapped += 1;
            } else {
                unmapped.push(key.clone());
            }
            let t = r.raw.trim();
            if let Some(c) = t.rfind(',') {
                let tail = &t[c + 1..];
                if (1..=2).contains(&tail.len()) && tail.bytes().all(|b| b.is_ascii_digit()) {
                    comma.push(key.clone());
                }
            }
            Row {
                sensor: r.sensor.clone(),
                path: r.path.clone(),
                name,
                type_key: r.type_key.clone(),
                raw: r.raw.clone(),
                num: r.num,
                unit: meta.map(|x| norm_unit(&x.unit)),
                key,
                sdb_key,
                join,
                etype: meta.and_then(|x| x.etype),
                etype_error: meta.and_then(|x| x.etype_error.clone()),
            }
        })
        .collect();

    // CPU: groups of one physical CPU (same [#n]) together; only the lowest number (sockets never mixed)
    let mut sockets: std::collections::BTreeMap<u32, (Vec<&str>, Vec<&Row>)> = Default::default();
    for (s, rs) in group_by(&rows, |s| indexed(s, "CPU [#").is_some()) {
        let e = sockets.entry(indexed(s, "CPU [#").expect("matched")).or_default();
        e.0.push(s);
        e.1.extend(rs);
    }
    let cpu_index = sockets.keys().next().copied();
    let (cpu_names, cpu_rows) = cpu_index.and_then(|i| sockets.get(&i).cloned()).unwrap_or_default();
    let short: Vec<String> = cpu_names.iter().map(|n| strip_indexed(n, "CPU [#")).collect();
    let cpu_name = short.iter().find(|n| short.iter().all(|o| o.starts_with(n.as_str()))).or(short.first()).cloned();
    let cpu_label = cpu_index.map(|i| format!("CPU [#{i}]"));
    let tctl = val(m.pick(&cpu_rows, CPU_TCTL, "cpu.tctl", cpu_label.as_deref()), 1);
    let package = val(m.pick(&cpu_rows, CPU_PACKAGE, "cpu.packagePower", cpu_label.as_deref()), 1);
    let usage = val(m.pick(&cpu_rows, CPU_USAGE, "cpu.usage", cpu_label.as_deref()), 1);
    let others: Vec<u32> = sockets.keys().skip(1).copied().collect();
    if sockets.len() > 1 {
        let text = others.iter().map(|k| format!("CPU [#{k}]")).collect::<Vec<_>>().join(", ");
        for it in &mut m.items {
            if it["sensor"].as_str() == cpu_label.as_deref() && it["state"] != "OK" {
                let prev = it["reason"].as_str().unwrap_or("").to_string();
                it["reason"] = json!(format!("{prev} (다른 소켓 {text}의 값은 쓰지 않음)"));
            }
        }
    }
    let cpu = json!({
        "name": cpu_name, "index": cpu_index, "groups": cpu_names, "tctlC": n(tctl), "packagePowerW": n(package), "usagePct": n(usage), "otherSockets": others,
    });

    // GPUs: every index in the read or the SDB
    let mut by_index: std::collections::BTreeMap<u32, (Vec<&str>, Vec<&Row>)> = Default::default();
    for (s, rs) in group_by(&rows, |s| indexed(s, "GPU [#").is_some()) {
        let e = by_index.entry(indexed(s, "GPU [#").expect("matched")).or_default();
        e.0.push(s);
        e.1.extend(rs);
    }
    let mut gpu_idx: std::collections::BTreeSet<u32> = by_index.keys().copied().collect();
    for k in sdb.keys() {
        if let Some(i) = indexed(k.split('|').next().unwrap_or(""), "GPU [#") {
            gpu_idx.insert(i);
        }
    }
    let mut gpus = Vec::new();
    for i in gpu_idx {
        let (names, rs) = by_index.get(&i).cloned().unwrap_or_default();
        let l = format!("gpu[{i}].");
        let core = val(m.pick(&rs, GPU_CORE, &format!("{l}coreTemp"), None), 1);
        let hot = val(m.pick(&rs, GPU_HOTSPOT, &format!("{l}hotspotTemp"), None), 1);
        let memj = val(m.pick(&rs, GPU_MEMJ, &format!("{l}memJunctionTemp"), None), 1);
        let power = val(m.pick(&rs, GPU_POWER, &format!("{l}power"), None), 1);
        let load = val(m.pick(&rs, GPU_LOAD, &format!("{l}load"), None), 1);
        let vram = val(m.pick(&rs, GPU_VRAM, &format!("{l}vramUsed"), None), 0);
        let clock = val(m.pick(&rs, GPU_CLOCK, &format!("{l}clock"), None), 0);
        gpus.push(json!({
            "index": i, "name": names.first().map(|x| strip_indexed(x, "GPU [#")), "coreTempC": n(core), "hotspotC": n(hot), "memJunctionC": n(memj),
            "powerW": n(power), "loadPct": n(load), "vramUsedMB": n(vram), "clockMHz": n(clock), "hot": core.map(|c| c >= gpu_temp_c),
        }));
    }
    let powers: Vec<Option<f64>> = gpus.iter().map(|g| f(&g["powerW"])).collect();
    let reported = powers.iter().filter(|p| p.is_some_and(|v| v >= 0.0)).count();
    let state = if gpus.is_empty() || reported == 0 { "UNAVAILABLE" } else if reported == gpus.len() { "COMPLETE" } else { "PARTIAL" };
    let total = (state == "COMPLETE").then(|| round(Some(powers.iter().map(|p| p.unwrap_or(0.0)).sum()), 1)).flatten();
    let gpu_power = json!({ "state": state, "totalW": n(total), "reported": reported, "expected": gpus.len() });
    let max_of = |k: &str| gpus.iter().filter_map(|g| f(&g[k])).reduce(f64::max);
    let gpu_temps = json!({ "coreMaxC": n(max_of("coreTempC")), "hotspotMaxC": n(max_of("hotspotC")), "memJunctionMaxC": n(max_of("memJunctionC")) });

    // RAM
    let ram_rows: Vec<&Row> = group_by(&rows, |s| s.starts_with("System:")).into_iter().flat_map(|(_, r)| r).collect();
    let used = val(m.pick(&ram_rows, RAM_USED, "ram.usedMB", None), 0);
    let avail = val(m.pick(&ram_rows, RAM_AVAIL, "ram.availableMB", None), 0);
    let load = val(m.pick(&ram_rows, RAM_LOAD, "ram.loadPct", None), 1);
    let ram = json!({ "usedMB": n(used), "availableMB": n(avail), "loadPct": n(load) });

    // DIMMs
    let mut dimms = Vec::new();
    for (s, rs) in group_by(&rows, is_dimm_sensor) {
        let t = val(m.pick(&rs, DIMM_TEMP, "dimm.temp", Some(s)), 1);
        dimms.push(json!({ "sensor": s, "temp": n(t) }));
    }

    // NVMe: only drive groups matched to a Windows disk whose bus is NVMe
    let mut drive_list = Vec::new();
    let mut nvme = Vec::new();
    for (s, rs) in group_by(&rows, is_drive_sensor) {
        let c = classify_drive(s, drives);
        let class = c["class"].as_str().unwrap_or("").to_string();
        let reason = c["reason"].as_str().unwrap_or("").to_string();
        let disk = c["disk"].clone();
        drive_list.push(c);
        if class != "NVME" {
            m.items.push(json!({
                "item": "nvme.temp", "sensor": s, "state": if class == "NOT_NVME" { "NOT_NVME" } else { "BUS_UNCONFIRMED" }, "key": null, "join": null, "reason": reason,
            }));
            continue;
        }
        let t = val(m.pick(&rs, NVME_TEMP, "nvme.temp", Some(s)), 1);
        let last = m.items.last_mut().expect("pushed");
        let prev = last["reason"].as_str().map(|p| format!("{p}; ")).unwrap_or_default();
        last["reason"] = json!(format!("{prev}{reason}"));
        let life = val(m.pick(&rs, NVME_LIFE, "nvme.remainingLife", Some(s)), 1);
        nvme.push(json!({ "sensor": s, "disk": disk, "temp": n(t), "remainingLife": n(life) }));
    }

    // WireView
    let wv_rows: Vec<&Row> = rows.iter().filter(|r| r.sensor.contains("WireView")).collect();
    let mut wireview = json!({
        "present": !wv_rows.is_empty(), "completeness": "ABSENT", "presentPins": 0, "pins": [], "totalW": null, "temperaturesC": [], "deltaA": null,
        "ownership": { "state": "UNCONFIRMED", "basis": "REST 센서 노출만으로는 USB 소유권을 확정하지 않음 — 운영자 확인·프로세스·PnP 증거 필요" },
    });
    if !wv_rows.is_empty() {
        let mut cur = [None; 6];
        let mut volt = [None; 6];
        let mut pw = [None; 6];
        for r in &wv_rows {
            let Some(p) = pin_of(&r.path) else { continue };
            let (Some(unit), Some(_)) = (&r.unit, r.num) else { continue };
            let i = p - 1;
            match unit.as_str() {
                "A" if cur[i].is_none() => {
                    cur[i] = round(r.num, 2);
                    m.resolved.insert(format!("wireview.pin{p}"), json!(r.key));
                }
                "V" if volt[i].is_none() => volt[i] = round(r.num, 2),
                "W" if pw[i].is_none() => pw[i] = round(r.num, 1),
                "A" | "V" | "W" => {}
                _ => m.mismatches.push(json!({ "item": format!("wireview.pin{p}"), "key": r.key, "unit": unit, "allowed": ["A", "V", "W"] })),
            }
        }
        let mut pins = Vec::new();
        let mut levels = Vec::new();
        for i in 0..6 {
            let level = match cur[i] {
                None => "N/A",
                Some(a) if a >= pin_a => "OVER",
                Some(a) if a >= pin_a * PIN_APPROACHING_SHARE => "APPROACHING",
                Some(_) => "NORMAL",
            };
            if cur[i].is_none() {
                m.resolved.insert(format!("wireview.pin{}", i + 1), Value::Null);
            }
            levels.push(level);
            pins.push(json!({ "pin": i + 1, "currentA": n(cur[i]), "voltageV": n(volt[i]), "powerW": n(pw[i]), "level": level }));
        }
        let amps: Vec<f64> = cur.iter().flatten().copied().collect();
        wireview["pins"] = json!(pins);
        wireview["presentPins"] = json!(amps.len());
        wireview["completeness"] = json!(if amps.len() == 6 { "COMPLETE" } else { "INCOMPLETE" });
        wireview["deltaA"] = if amps.len() == 6 {
            n(round(Some(amps.iter().copied().fold(f64::MIN, f64::max) - amps.iter().copied().fold(f64::MAX, f64::min)), 2))
        } else {
            Value::Null
        };
        let not_pin: Vec<&Row> = wv_rows.iter().copied().filter(|r| pin_of(&r.path).is_none()).collect();
        let tot = m.pick(&not_pin, WV_TOTAL, "wireview.totalPower", None);
        wireview["totalW"] = tot.map_or(Value::Null, |t| n(round(t.num, 1)));
        let temps: Vec<Value> = wv_rows
            .iter()
            .filter(|r| r.name.contains("Temp") && r.unit.as_deref() == Some("°C") && r.num.is_some())
            .map(|r| json!({ "name": r.path, "valueC": n(round(to_base(r.num, r.unit.as_deref()), 1)) }))
            .collect();
        wireview["temperaturesC"] = json!(temps);
        wireview["anyPinOver"] = json!(levels.contains(&"OVER"));
    }

    let (rs, ts, re) = (read.rs, read.ts, read.re);
    let ordered = matches!((rs, ts, re), (Some(a), Some(b), Some(c)) if a > 0.0 && a <= b && b <= c);
    let diff = |a: Option<f64>, b: Option<f64>| match (a, b) {
        (Some(a), Some(b)) => n(round(Some(a - b), 1)),
        _ => Value::Null,
    };
    json!({
        "source": source,
        "limits": { "gpuTempC": gpu_temp_c, "pinA": pin_a },
        "hwinfo": { "timestampMs": n(ts), "timestampRsMs": n(rs), "timestampReMs": n(re), "readoutMs": diff(ts, rs), "jsonBuildMs": diff(re, ts), "ordered": ordered },
        "cpu": cpu,
        "gpus": gpus,
        "gpuPower": gpu_power,
        "gpuTemps": gpu_temps,
        "ram": ram,
        "dimms": dimms,
        "nvme": nvme,
        "drives": drive_list,
        "wireview": wireview,
        "mapping": {
            "readings": rows.len(),
            "mappedToSdb": mapped,
            "mappingPct": if rows.is_empty() { json!(0) } else { n(round(Some(mapped as f64 * 100.0 / rows.len() as f64), 2)) },
            "aliasJoins": alias_joins,
            "items": m.items,
            "unmappedKeys": unmapped.iter().take(50).collect::<Vec<_>>(),
            "unitMismatches": m.mismatches,
            "candidates": m.candidates,
            "resolved": m.resolved,
            "decimalCommaSuspects": comma.iter().take(50).collect::<Vec<_>>(),
            "decimalCommaSuspectCount": comma.len(),
        },
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    fn root() -> PathBuf {
        PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../stage2-rc3/tests/fixtures")
    }

    fn load(name: &str) -> Value {
        serde_json::from_str(&std::fs::read_to_string(root().join(name)).unwrap_or_else(|e| panic!("{name}: {e}"))).expect(name)
    }

    /// JSON equality with numbers compared as numbers (173 = 173.0); the differences as paths.
    fn diff(a: &Value, b: &Value, path: &str, out: &mut Vec<String>) {
        match (a, b) {
            (Value::Number(x), Value::Number(y)) => {
                if x.as_f64() != y.as_f64() {
                    out.push(format!("{path}: {x} != {y}"));
                }
            }
            (Value::Object(x), Value::Object(y)) => {
                for k in x.keys().chain(y.keys().filter(|k| !x.contains_key(*k))) {
                    diff(x.get(k).unwrap_or(&Value::Null), y.get(k).unwrap_or(&Value::Null), &format!("{path}.{k}"), out);
                    if x.contains_key(k) != y.contains_key(k) {
                        out.push(format!("{path}.{k}: present only on one side"));
                    }
                }
            }
            (Value::Array(x), Value::Array(y)) => {
                if x.len() != y.len() {
                    out.push(format!("{path}: length {} != {}", x.len(), y.len()));
                }
                for (i, (p, q)) in x.iter().zip(y).enumerate() {
                    diff(p, q, &format!("{path}[{i}]"), out);
                }
            }
            _ => {
                if a != b {
                    out.push(format!("{path}: {a} != {b}"));
                }
            }
        }
    }

    #[test]
    fn every_golden_frame_matches_the_js_model() {
        let mut frames: Vec<(String, String, String, &str, Option<String>)> = vec![
            ("synthetic_full".into(), "synthetic_full_read_v1.json".into(), "synthetic_full_sdb_v1.json".into(), "SYNTHETIC", None),
            ("synthetic_mismatch".into(), "synthetic_mismatch_read_v1.json".into(), "synthetic_mismatch_sdb_v1.json".into(), "SYNTHETIC", None),
            ("rc2_synthetic".into(), "synthetic_read_v1.json".into(), "synthetic_sdb_v1.json".into(), "SYNTHETIC", None),
        ];
        let manifest = load("real_manifest_v1.json");
        for f in manifest["frames"].as_array().expect("frames") {
            let s = |k: &str| f[k].as_str().map(String::from);
            frames.push((s("name").expect("name"), s("read").expect("read"), s("sdb").expect("sdb"), "OFFLINE_JSON", s("drives")));
        }
        assert!(frames.len() >= 35, "{} frames", frames.len());
        let mut failures = Vec::new();
        for (name, read, sdb, source, drives) in &frames {
            let r = parse_read(&load(read)).expect("read");
            let s = parse_sdb(&load(sdb)).expect("sdb");
            let d = drives.as_ref().map(|d| DiskInventory::from_json(&load(d)));
            let got = map_frame(&r, &s, source, 72.0, 7.0, d.as_ref());
            let want = load(&format!("expected/{name}.model.json"))["model"].clone();
            let mut out = Vec::new();
            diff(&got, &want, name, &mut out);
            failures.extend(out.into_iter().take(8));
        }
        assert!(failures.is_empty(), "{} differences:\n{}", failures.len(), failures.join("\n"));
    }

    #[test]
    fn the_replay_of_140_real_responses_matches() {
        let rp = load("real_ko_replay_v1.json");
        let want = load("expected/real_ko_replay.replay.json");
        let sdb = parse_sdb(&rp["sdb"]).expect("sdb");
        let drives = DiskInventory::from_json(&rp["drives"]);
        let frames = rp["frames"].as_array().expect("frames");
        let expected = want["frames"].as_array().expect("frames");
        assert_eq!(frames.len(), expected.len());
        for (f, w) in frames.iter().zip(expected) {
            let m = map_frame(&parse_read(&f["read"]).expect("read"), &sdb, "OFFLINE_JSON", 72.0, 7.0, Some(&drives));
            let temps: Vec<f64> = m["nvme"].as_array().expect("nvme").iter().filter_map(|x| x["temp"].as_f64()).collect();
            assert_eq!(m["cpu"]["tctlC"].as_f64(), w["tctlC"].as_f64());
            assert_eq!(m["cpu"]["packagePowerW"].as_f64(), w["packagePowerW"].as_f64());
            assert_eq!(temps.iter().copied().reduce(f64::max), w["nvmeMaxC"].as_f64());
            assert_eq!(m["hwinfo"]["timestampMs"].as_f64(), w["ts"].as_f64());
        }
    }

    #[test]
    fn values_parse_like_the_js_model() {
        assert_eq!(parse_value("5,125.3"), Some(5125.3));
        assert_eq!(parse_value(" -1.5e3 "), Some(-1500.0));
        assert_eq!(parse_value(".5"), Some(0.5));
        assert_eq!(parse_value("1."), Some(1.0));
        assert_eq!(parse_value("abc"), None);
        assert_eq!(parse_value("1e"), None);
        assert_eq!(parse_value(""), None);
        assert_eq!(round(Some(2.675), 2), Some(2.68));
        assert_eq!(round(Some(-0.5), 0), Some(0.0));
        assert_eq!(num(173.0), "173");
        assert_eq!(num(1.7), "1.7");
        assert_eq!(pin_of("Pin 3 Current"), Some(3));
        assert_eq!(pin_of("12V #6"), Some(6));
        assert_eq!(pin_of("Pin 12"), None);
        assert_eq!(pin_of("Total Power"), None);
    }
}
