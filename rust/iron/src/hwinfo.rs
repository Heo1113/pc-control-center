//! Read-only HWiNFO REST client (GET /api/sensors/sdb and /api/sensors/read on a loopback address), the port of
//! Iron.Stage2 HwInfoRestSource and MeasurementClock. Freshness is HWiNFO's own measurement time, never the HTTP time:
//! a response whose "Timestamp ms" has not advanced for longer than 6 s (scaled for long poll periods) is stale and its
//! values are hidden; HTTP errors never reset that clock; a step back is a restart only when confirmed. One request at a
//! time, a missed period is skipped, never caught up; failures back off up to 5 s. No redirect, proxy or port 8080.

use crate::hwmodel::{map_frame, parse_read, parse_sdb, DiskInventory, Sdb};
use crate::model::WireView;
use serde_json::Value;
use std::io::{Read, Write};
use std::net::{SocketAddr, TcpStream};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

pub const MAX_FROZEN_MS: f64 = 6000.0;
pub const MAX_RESPONSE_BYTES: usize = 8 * 1024 * 1024;
pub const RESTART_CONFIRMATIONS: usize = 3;

// ---- HWiNFO's measurement clock ----

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Verdict {
    Invalid,
    New,
    Repeat,
    Behind,
    Restarted,
}

#[derive(Default, Debug)]
pub struct MeasurementClock {
    behind: Vec<f64>,
    sensor_list_changed: bool,
    pub last_ms: Option<f64>,
    pub advanced_at: f64,
    pub generation: i64,
    pub sequence: i64,
}

impl MeasurementClock {
    pub fn sensor_list_changed(&mut self) {
        self.sensor_list_changed = true;
    }

    pub fn observe(&mut self, measured: Option<f64>, ordered: bool, now: f64) -> Verdict {
        let Some(ts) = measured.filter(|_| ordered) else { return Verdict::Invalid };
        match self.last_ms {
            None => {}
            Some(last) if ts > last => {}
            Some(last) if ts == last => {
                self.behind.clear();
                return Verdict::Repeat;
            }
            Some(_) => {
                // older than the confirmed time: a glitch, a stale cache or a restarted HWiNFO; only evidence decides
                match self.behind.last() {
                    None => self.behind.push(ts),
                    Some(&b) if ts > b => self.behind.push(ts),
                    Some(&b) if ts < b => {
                        self.behind.clear();
                        self.behind.push(ts);
                    }
                    Some(_) => {}
                }
                if self.behind.len() >= RESTART_CONFIRMATIONS || self.sensor_list_changed {
                    self.behind.clear();
                    self.sensor_list_changed = false;
                    self.generation += 1;
                    self.last_ms = Some(ts);
                    self.advanced_at = now;
                    self.sequence += 1;
                    return Verdict::Restarted;
                }
                return Verdict::Behind;
            }
        }
        self.behind.clear();
        self.sensor_list_changed = false;
        self.last_ms = Some(ts);
        self.advanced_at = now;
        self.sequence += 1;
        Verdict::New
    }
}

/// The WireView pin sets of consecutive HWiNFO measurements (at most three). A measurement joins only when it follows the
/// previous one without a gap: same generation, all six pins, a step no longer than 1.5 × HWiNFO's observed update period.
#[derive(Default, Debug)]
pub struct PinRun {
    run: Vec<Vec<f64>>,
    steps: std::collections::VecDeque<f64>,
    last_ms: Option<f64>,
    generation: Option<i64>,
}

impl PinRun {
    pub fn current(&self) -> Vec<Vec<f64>> {
        self.run.clone()
    }

    fn period(&self) -> Option<f64> {
        (self.steps.len() >= 2).then(|| self.steps.iter().copied().fold(f64::MAX, f64::min))
    }

    pub fn add(&mut self, measured: f64, generation: i64, complete: Option<Vec<f64>>, max_step: f64) {
        let period = self.period();
        let mut contiguous = false;
        if self.generation == Some(generation)
            && let Some(prev) = self.last_ms
        {
            let step = measured - prev;
            contiguous = period.is_some_and(|p| step <= p * 1.5) && step <= max_step;
            if step > 0.0 {
                self.steps.push_back(step);
                if self.steps.len() > 8 {
                    self.steps.pop_front();
                }
            }
        } else if self.generation != Some(generation) {
            self.steps.clear(); // a new HWiNFO may run with another update period
        }
        self.generation = Some(generation);
        self.last_ms = Some(measured);
        let Some(pins) = complete else {
            self.run.clear();
            return;
        };
        if !contiguous {
            self.run.clear();
        }
        self.run.push(pins);
        if self.run.len() > 3 {
            self.run.remove(0);
        }
    }

    pub fn brk(&mut self) {
        self.run.clear();
        self.last_ms = None;
    }
}

// ---- the values IRON shows ----

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum State {
    Off,
    Connecting,
    Live,
    Synthetic,
    Stale,
    Offline,
    Unavailable,
}

impl State {
    pub fn usable(self) -> bool {
        matches!(self, State::Live | State::Synthetic)
    }
}

/// One IRON value's mapping result: (label, state, reason).
pub type Mapping = (&'static str, String, Option<String>);

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Values {
    pub tctl_c: Option<f64>,
    pub package_w: Option<f64>,
    pub nvme_max_c: Option<f64>,
    /// None when HWiNFO shows no WireView sensor.
    pub wireview: Option<WireView>,
    pub completeness: String,
    pub measured_ms: Option<f64>,
    pub sequence: i64,
    pub generation: i64,
    pub synthetic: bool,
    pub mapping: Vec<Mapping>,
    /// Drive groups and how each was classified, as "sensor: class — reason".
    pub drives: Vec<String>,
}

fn d(v: &Value) -> Option<f64> {
    v.as_f64()
}

/// `\b(In|Inlet|Input)\b` / `\b(Out|Outlet|Output)\b`, case-insensitive: which connector side a temperature name says.
fn names_side(name: &str, words: &[&str]) -> bool {
    name.split(|c: char| !c.is_alphanumeric() && c != '_').any(|w| words.iter().any(|x| w.eq_ignore_ascii_case(x)))
}

fn mapping_of(model: &Value) -> Vec<Mapping> {
    let items = model["mapping"]["items"].as_array().cloned().unwrap_or_default();
    let s = |v: &Value, k: &str| v[k].as_str().map(String::from);
    let one = |label: &'static str, item: &str| -> Mapping {
        match items.iter().find(|x| x["item"] == item) {
            None => (label, "NO_CANDIDATE".into(), Some("HWiNFO 응답에 해당 센서 그룹 없음".into())),
            Some(i) => (label, s(i, "state").unwrap_or("?".into()), s(i, "reason")),
        }
    };
    let drives: Vec<&Value> = items.iter().filter(|x| x["item"] == "nvme.temp").collect();
    let nvme = if drives.is_empty() {
        ("NVMe 최대 기본 온도", "NO_CANDIDATE".to_string(), Some("HWiNFO 응답에 S.M.A.R.T. 드라이브 그룹 없음".to_string()))
    } else {
        let excluded = |st: Option<&str>| matches!(st, Some("NOT_NVME" | "BUS_UNCONFIRMED"));
        let confirmed: Vec<&&Value> = drives.iter().filter(|d| !excluded(d["state"].as_str())).collect();
        let ok = confirmed.iter().filter(|d| d["state"] == "OK").count();
        let notes: Vec<String> = drives
            .iter()
            .filter(|d| d["state"] != "OK")
            .map(|d| format!("{}: {} — {}", d["sensor"].as_str().unwrap_or(""), d["state"].as_str().unwrap_or(""), d["reason"].as_str().unwrap_or("")))
            .collect();
        let state = if ok > 0 {
            "OK".to_string()
        } else if let Some(c) = confirmed.first() {
            c["state"].as_str().unwrap_or("?").to_string()
        } else if drives.iter().any(|d| d["state"] == "BUS_UNCONFIRMED") {
            "BUS_UNCONFIRMED".into()
        } else {
            "NOT_NVME".into()
        };
        let head = if ok > 0 {
            format!("기본 온도 {ok}/{}개 NVMe 드라이브", confirmed.len())
        } else if !confirmed.is_empty() {
            "기본 온도를 읽은 NVMe 드라이브 없음".into()
        } else {
            format!("NVMe로 확인된 드라이브 없음(드라이브 그룹 {}개)", drives.len())
        };
        let tail = if notes.is_empty() { String::new() } else { format!(" · {}", notes.join(" · ")) };
        ("NVMe 최대 기본 온도", state, Some(format!("{head}{tail}")))
    };
    vec![one("CPU Tctl", "cpu.tctl"), one("CPU 패키지 전력", "cpu.packagePower"), nvme]
}

/// The values IRON shows from one mapped response (no freshness here).
pub fn extract(model: &Value) -> Values {
    let cpu = &model["cpu"];
    let nvme = model["nvme"].as_array().map(|a| a.iter().filter_map(|n| d(&n["temp"])).reduce(f64::max)).unwrap_or(None);
    let wv = &model["wireview"];
    let completeness = wv["completeness"].as_str().unwrap_or("ABSENT").to_string();
    let wireview = (wv["present"] == true).then(|| {
        let pins = wv["pins"].as_array().cloned().unwrap_or_default();
        let volts: Vec<f64> = pins.iter().filter_map(|p| d(&p["voltageV"])).collect();
        let temps: Vec<(String, Option<f64>)> = wv["temperaturesC"]
            .as_array()
            .map(|a| a.iter().map(|t| (t["name"].as_str().unwrap_or("").to_string(), d(&t["valueC"]))).collect())
            .unwrap_or_default();
        let side = |words: &[&str]| temps.iter().find(|(n, c)| c.is_some() && names_side(n, words)).and_then(|(_, c)| *c);
        WireView {
            power_w: d(&wv["totalW"]),
            voltage_v: (!volts.is_empty()).then(|| ((volts.iter().sum::<f64>() / volts.len() as f64) * 100.0).round() / 100.0),
            connector_in_c: side(&["In", "Inlet", "Input"]),
            connector_out_c: side(&["Out", "Outlet", "Output"]),
            // all six pins or none: a partial set is never shown as pins
            pins_a: if completeness == "COMPLETE" { pins.iter().filter_map(|p| d(&p["currentA"])).collect() } else { Vec::new() },
            ..WireView::default()
        }
    });
    let drives = model["drives"]
        .as_array()
        .map(|a| a.iter().map(|x| format!("{}: {} — {}", x["sensor"].as_str().unwrap_or(""), x["class"].as_str().unwrap_or("?"), x["reason"].as_str().unwrap_or(""))).collect())
        .unwrap_or_default();
    Values {
        tctl_c: d(&cpu["tctlC"]),
        package_w: d(&cpu["packagePowerW"]),
        nvme_max_c: nvme,
        wireview,
        completeness,
        mapping: mapping_of(model),
        drives,
        ..Values::default()
    }
}

/// RC3 synthetic fixtures say so in "_notice" or carry a "System: Synthetic" sensor; real HWiNFO has neither.
pub fn is_synthetic(read: &Value) -> bool {
    read["_notice"].as_str().is_some_and(|n| n.to_uppercase().contains("SYNTHETIC"))
        || read.as_object().is_some_and(|o| o.keys().any(|k| k.to_lowercase().starts_with("system: synthetic")))
}

/// How long HWiNFO's time may stand still before values are hidden: 6 s at foreground periods, 2 × period + 2 s at longer ones.
pub fn frozen_limit_ms(interval_ms: f64) -> f64 {
    MAX_FROZEN_MS.max(2.0 * interval_ms + 2000.0)
}

#[derive(Clone, Debug)]
struct Snap {
    values: Option<Values>,
    state: State,
    detail: String,
    received_ms: f64,
    advanced_ms: f64,
    interval_ms: f64,
}

/// Why a poll failed.
#[derive(Debug)]
pub enum PollError {
    /// No connection, a cut connection or a timeout (HWiNFO may have gone away).
    Connection(String),
    /// HTTP status other than 200, a broken or oversized body, a body that is not JSON.
    Response(String),
    /// The response is not what IRON supports (an SDB version other than 1, oversized).
    Unsupported(String),
}

/// The client's state without I/O: what the poll loop feeds and what the sampler reads. Tested on any platform.
pub struct Core {
    clock: MeasurementClock,
    pins: PinRun,
    sdb: Option<Sdb>,
    sdb_fingerprint: Option<String>,
    failures_in_row: u32,
    snap: Snap,
    base: String,
    pub measurements: u64,
    pub invalid: u64,
}

impl Core {
    pub fn new(base: &str) -> Core {
        Core {
            clock: MeasurementClock::default(),
            pins: PinRun::default(),
            sdb: None,
            sdb_fingerprint: None,
            failures_in_row: 0,
            snap: Snap { values: None, state: State::Off, detail: base.to_string(), received_ms: 0.0, advanced_ms: 0.0, interval_ms: 0.0 },
            base: base.to_string(),
            measurements: 0,
            invalid: 0,
        }
    }

    pub fn needs_sdb(&self) -> bool {
        self.sdb.is_none()
    }

    pub fn connecting(&mut self) {
        self.snap.state = State::Connecting;
    }

    pub fn set_sdb(&mut self, sdb_json: &Value) -> Result<(), PollError> {
        let sdb = parse_sdb(sdb_json).map_err(PollError::Unsupported)?;
        let mut keys: Vec<(&String, &String)> = sdb.iter().map(|(k, v)| (k, &v.unit)).collect();
        keys.sort();
        let fp = keys.iter().map(|(k, u)| format!("{k}\t{u}")).collect::<Vec<_>>().join("\n");
        if self.sdb_fingerprint.as_ref().is_some_and(|f| *f != fp) {
            self.clock.sensor_list_changed(); // corroborates a restart; never resets the clock by itself
        }
        self.sdb_fingerprint = Some(fp);
        self.sdb = Some(sdb);
        Ok(())
    }

    /// True when the read has drive groups (the Windows disk list is then needed).
    pub fn wants_disks(read: &Value) -> bool {
        read.as_object().is_some_and(|o| o.keys().any(|k| k.starts_with("S.M.A.R.T.:")))
    }

    fn end_pin_run(&mut self) -> Option<Values> {
        self.pins.brk();
        let mut v = self.snap.values.clone();
        if let Some(w) = v.as_mut().and_then(|v| v.wireview.as_mut()) {
            w.pin_run = Some(Vec::new());
        }
        v
    }

    /// One successful /api/sensors/read.
    pub fn accept(&mut self, read: &Value, now: f64, interval_ms: f64, drives: Option<&DiskInventory>) {
        let Some(sdb) = &self.sdb else { return };
        let synthetic = is_synthetic(read);
        let frame = match parse_read(read) {
            Ok(f) => f,
            Err(e) => {
                self.fail(PollError::Unsupported(e), now);
                return;
            }
        };
        let model = map_frame(&frame, sdb, if synthetic { "SYNTHETIC" } else { "LIVE" }, 72.0, 7.0, drives);
        let h = &model["hwinfo"];
        let verdict = self.clock.observe(d(&h["timestampMs"]), h["ordered"] == true, now);
        self.failures_in_row = 0;
        if matches!(verdict, Verdict::Invalid | Verdict::Behind) {
            self.invalid += 1;
            let kept = self.end_pin_run();
            let detail = if verdict == Verdict::Invalid {
                "타임스탬프 순서 오류로 응답을 버렸습니다 (RS ≤ TS ≤ RE 위반).".to_string()
            } else {
                format!("측정 시각이 이전 값보다 앞선 응답을 버렸습니다 (HWiNFO 재시작 여부 확인 중: 연속 {RESTART_CONFIRMATIONS}회 필요).")
            };
            let state = if self.snap.values.is_none() { State::Connecting } else { State::Stale };
            self.snap = Snap { values: kept, state, detail, ..self.snap.clone() };
            return;
        }
        let mut values = extract(&model);
        if matches!(verdict, Verdict::New | Verdict::Restarted) {
            self.measurements += 1;
            let complete = values.wireview.as_ref().filter(|w| values.completeness == "COMPLETE" && w.pins_a.len() == 6).map(|w| w.pins_a.clone());
            self.pins.add(self.clock.last_ms.unwrap_or(0.0), self.clock.generation, complete, MAX_FROZEN_MS);
        }
        let frozen = now - self.clock.advanced_at;
        if frozen > MAX_FROZEN_MS {
            self.pins.brk(); // a frozen stretch: the next measurement cannot be shown to follow the last one
        }
        values.measured_ms = self.clock.last_ms;
        values.sequence = self.clock.sequence;
        values.generation = self.clock.generation;
        values.synthetic = synthetic;
        if let Some(w) = values.wireview.as_mut() {
            w.pin_run = Some(self.pins.current());
            w.sample_id = Some(self.clock.sequence);
        }
        let (state, detail) = if frozen > frozen_limit_ms(interval_ms) {
            (State::Stale, format!("HWiNFO 측정 시각이 {}초째 그대로입니다 (HTTP는 응답) — 값을 표시하지 않음", (frozen / 1000.0).floor()))
        } else {
            let restart = if verdict == Verdict::Restarted { "HWiNFO 재시작 확인 (새 측정 세대) — " } else { "" };
            if synthetic {
                (State::Synthetic, format!("{restart}합성 시험 데이터 (실측 아님) — {}", self.base))
            } else {
                (State::Live, format!("{restart}{}", self.base))
            }
        };
        self.snap = Snap { values: Some(values), state, detail, received_ms: now, advanced_ms: self.clock.advanced_at, interval_ms };
    }

    /// A failed poll: counted and reported; the measurement clock is left alone, only the pin run ends.
    pub fn fail(&mut self, e: PollError, _now: f64) {
        self.failures_in_row += 1;
        let lost = self.end_pin_run();
        let (reason, unsupported, connection) = match e {
            PollError::Connection(r) => (r, false, true),
            PollError::Response(r) => (r, false, false),
            PollError::Unsupported(r) => (r, true, false),
        };
        if connection || unsupported || self.failures_in_row >= 3 {
            self.sdb = None; // HWiNFO may really have gone away: read the sensor list again
        }
        let state = if unsupported {
            State::Unavailable
        } else if self.snap.values.is_none() {
            State::Offline
        } else {
            State::Stale
        };
        let reason: String = if reason.chars().count() > 200 { reason.chars().take(200).collect::<String>() + "…" } else { reason };
        self.snap = Snap { values: lost, state, detail: reason, ..self.snap.clone() };
    }

    /// Values and state of the same moment: values are withheld (and a live state turns stale) when no response came for
    /// three periods or HWiNFO's measurement time has not advanced for longer than the frozen limit.
    pub fn read(&self, now: f64, interval_ms: f64) -> (Option<Values>, State, String) {
        let s = &self.snap;
        let Some(v) = &s.values else { return (None, s.state, s.detail.clone()) };
        let frozen = now - s.advanced_ms;
        let silent = now - s.received_ms;
        let interval = interval_ms.max(s.interval_ms);
        let limit = frozen_limit_ms(interval);
        let live = s.state.usable();
        if silent <= interval * 3.0 && frozen <= limit {
            if live {
                return (Some(v.clone()), s.state, s.detail.clone());
            }
            let state = if v.synthetic { State::Synthetic } else { State::Live };
            return (Some(v.clone()), state, format!("마지막 측정 {}초 전 · 표시 유지 — 직전 응답: {}", (frozen / 1000.0).floor(), s.detail));
        }
        let why = if frozen > limit {
            format!("HWiNFO 측정 시각이 {}초째 그대로입니다 — 값을 표시하지 않음", (frozen / 1000.0).floor())
        } else {
            format!("{}초째 새 측정 없음 — 값을 표시하지 않음", (silent / 1000.0).floor())
        };
        if s.state == State::Unavailable {
            return (None, s.state, s.detail.clone());
        }
        (None, State::Stale, if live { why } else { format!("{why} (직전 응답: {})", s.detail) })
    }
}

// ---- transport ----

/// "http://127.0.0.1:PORT/" only: loopback, plain http, no user info, never port 8080.
pub fn parse_base(url: &str) -> Result<SocketAddr, String> {
    let rest = url.strip_prefix("http://").ok_or("HWiNFO REST 주소는 http:// 만 허용합니다.")?;
    let rest = rest.strip_suffix('/').unwrap_or(rest);
    if rest.contains('@') {
        return Err("HWiNFO REST 주소에 사용자 정보를 넣을 수 없습니다.".into());
    }
    if rest.contains('/') || rest.contains('?') || rest.contains('#') {
        return Err("HWiNFO REST 주소는 http://127.0.0.1:포트/ 형태만 허용합니다.".into());
    }
    let host_port = if rest.starts_with("localhost") { rest.replacen("localhost", "127.0.0.1", 1) } else { rest.to_string() };
    let addr: SocketAddr = host_port.parse().or_else(|_| format!("{host_port}:80").parse()).map_err(|_| format!("주소를 읽을 수 없습니다: {url}"))?;
    if !addr.ip().is_loopback() {
        return Err("HWiNFO REST는 루프백 주소만 허용합니다(LAN 접근은 별도 승인 전 금지).".into());
    }
    if addr.port() == 8080 {
        return Err("8080은 Basalt 운영 포트입니다. 사용하지 않습니다.".into());
    }
    Ok(addr)
}

/// Connect within the interval (0.25–1 s), the whole request within two intervals (1–5 s).
pub fn timeouts(interval_ms: f64) -> (Duration, Duration) {
    (Duration::from_millis(interval_ms.clamp(250.0, 1000.0) as u64), Duration::from_millis((interval_ms * 2.0).clamp(1000.0, 5000.0) as u64))
}

/// One GET with Connection: close. 200 only (a 3xx is refused, never followed); the body is read up to the limit.
pub fn http_get(addr: SocketAddr, path: &str, connect: Duration, total: Duration) -> Result<Vec<u8>, PollError> {
    if !matches!(path, "/api/sensors/sdb" | "/api/sensors/read") {
        return Err(PollError::Unsupported(format!("허용되지 않은 경로: {path}")));
    }
    let start = Instant::now();
    let mut s = TcpStream::connect_timeout(&addr, connect).map_err(|e| PollError::Connection(format!("연결 실패: {e}")))?;
    let _ = s.set_nodelay(true);
    let left = |start: Instant| total.saturating_sub(start.elapsed()).max(Duration::from_millis(1));
    s.set_write_timeout(Some(left(start))).ok();
    let req = format!("GET {path} HTTP/1.1\r\nHost: {addr}\r\nAccept: application/json\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n");
    s.write_all(req.as_bytes()).map_err(|e| PollError::Connection(format!("요청 실패: {e}")))?;
    let mut buf = Vec::with_capacity(64 * 1024);
    let mut chunk = [0u8; 16 * 1024];
    loop {
        if start.elapsed() >= total {
            return Err(PollError::Connection(format!("{} ms 안에 응답이 끝나지 않음", total.as_millis())));
        }
        s.set_read_timeout(Some(left(start))).ok();
        match s.read(&mut chunk) {
            Ok(0) => break,
            Ok(n) => {
                buf.extend_from_slice(&chunk[..n]);
                if buf.len() > MAX_RESPONSE_BYTES + 64 * 1024 {
                    return Err(PollError::Unsupported(format!("응답이 {MAX_RESPONSE_BYTES} 바이트를 넘어 읽기를 중단했습니다.")));
                }
            }
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => {}
            Err(e) => return Err(PollError::Connection(format!("응답 읽기 실패: {e}"))),
        }
    }
    let head_end = buf.windows(4).position(|w| w == b"\r\n\r\n").ok_or(PollError::Connection("응답 헤더가 끝나기 전에 연결이 끊김".into()))?;
    let head = String::from_utf8_lossy(&buf[..head_end]).to_string();
    let mut lines = head.split("\r\n");
    let status = lines.next().unwrap_or("");
    let code: u16 = status.split_whitespace().nth(1).and_then(|c| c.parse().ok()).ok_or(PollError::Response(format!("HTTP 상태 줄을 읽을 수 없음: {status}")))?;
    if (300..400).contains(&code) {
        return Err(PollError::Response(format!("HTTP {code} 리디렉션 거부 (루프백 읽기 전용 경계)")));
    }
    if code != 200 {
        return Err(PollError::Response(format!("HTTP {code}")));
    }
    let header = |name: &str| {
        head.split("\r\n").skip(1).find_map(|l| l.split_once(':').filter(|(k, _)| k.trim().eq_ignore_ascii_case(name)).map(|(_, v)| v.trim().to_string()))
    };
    let body = &buf[head_end + 4..];
    if header("Transfer-Encoding").is_some_and(|t| t.eq_ignore_ascii_case("chunked")) {
        return dechunk(body);
    }
    if let Some(len) = header("Content-Length").and_then(|l| l.parse::<usize>().ok()) {
        if len > MAX_RESPONSE_BYTES {
            return Err(PollError::Unsupported(format!("응답이 너무 큽니다 ({len} 바이트 > {MAX_RESPONSE_BYTES}).")));
        }
        if body.len() < len {
            return Err(PollError::Response(format!("응답 본문이 잘림 ({} / {len} 바이트)", body.len())));
        }
        return Ok(body[..len].to_vec());
    }
    Ok(body.to_vec())
}

fn dechunk(mut body: &[u8]) -> Result<Vec<u8>, PollError> {
    let mut out = Vec::new();
    loop {
        let line_end = body.windows(2).position(|w| w == b"\r\n").ok_or(PollError::Response("청크 응답이 잘림".into()))?;
        let size_text = String::from_utf8_lossy(&body[..line_end]);
        let size = usize::from_str_radix(size_text.split(';').next().unwrap_or("").trim(), 16).map_err(|_| PollError::Response("청크 크기를 읽을 수 없음".into()))?;
        body = &body[line_end + 2..];
        if size == 0 {
            return Ok(out);
        }
        if body.len() < size + 2 || out.len() + size > MAX_RESPONSE_BYTES {
            return Err(PollError::Response("청크 응답이 잘림".into()));
        }
        out.extend_from_slice(&body[..size]);
        body = &body[size + 2..];
    }
}

fn get_json(addr: SocketAddr, path: &str, interval_ms: f64) -> Result<Value, PollError> {
    let (connect, total) = timeouts(interval_ms);
    let total = if path.ends_with("/sdb") { Duration::from_secs(5) } else { total };
    let body = http_get(addr, path, connect, total)?;
    serde_json::from_slice(&body).map_err(|e| PollError::Response(format!("JSON 오류: {e}")))
}

// ---- the poll loop ----

/// The disk list for the drive mapping, read at most every 60 s (Windows: storage queries; elsewhere: none).
pub type DiskLister = Box<dyn Fn() -> DiskInventory + Send>;

pub struct HwInfo {
    core: Arc<Mutex<Core>>,
    started: Instant,
    interval_ms: Arc<AtomicU64>,
    stop: Arc<AtomicBool>,
    wake: Arc<(Mutex<bool>, Condvar)>,
    thread: Option<JoinHandle<()>>,
}

impl HwInfo {
    pub fn start(addr: SocketAddr, interval: Duration, disks: DiskLister) -> HwInfo {
        let base = format!("http://{addr}/");
        let core = Arc::new(Mutex::new(Core::new(&base)));
        let started = Instant::now();
        let interval_ms = Arc::new(AtomicU64::new(interval.as_millis().max(500) as u64));
        let stop = Arc::new(AtomicBool::new(false));
        let wake = Arc::new((Mutex::new(false), Condvar::new()));
        let (c, iv, st, wk) = (core.clone(), interval_ms.clone(), stop.clone(), wake.clone());
        let thread = std::thread::Builder::new()
            .name("hwinfo".into())
            .stack_size(256 * 1024)
            .spawn(move || poll_loop(addr, c, started, iv, st, wk, disks))
            .ok();
        HwInfo { core, started, interval_ms, stop, wake, thread }
    }

    /// A shorter period polls at once.
    pub fn set_interval(&self, interval: Duration) {
        let next = interval.as_millis().max(500) as u64;
        let before = self.interval_ms.swap(next, Ordering::Relaxed);
        if next < before {
            let (m, cv) = &*self.wake;
            if let Ok(mut w) = m.lock() {
                *w = true;
                cv.notify_all();
            }
        }
    }

    pub fn read(&self) -> (Option<Values>, State, String) {
        let now = self.started.elapsed().as_secs_f64() * 1000.0;
        let iv = self.interval_ms.load(Ordering::Relaxed) as f64;
        match self.core.lock() {
            Ok(c) => c.read(now, iv),
            Err(_) => (None, State::Unavailable, "HWiNFO 스레드 오류".into()),
        }
    }
}

impl Drop for HwInfo {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        let (m, cv) = &*self.wake;
        if let Ok(mut w) = m.lock() {
            *w = true;
            cv.notify_all();
        }
        if let Some(t) = self.thread.take() {
            // a request ends within its own time limit (at most 5 s); do not hold the exit for it
            let start = Instant::now();
            while !t.is_finished() && start.elapsed() < Duration::from_millis(600) {
                std::thread::sleep(Duration::from_millis(20));
            }
            if t.is_finished() {
                let _ = t.join();
            }
        }
    }
}

fn poll_loop(addr: SocketAddr, core: Arc<Mutex<Core>>, started: Instant, iv: Arc<AtomicU64>, stop: Arc<AtomicBool>, wake: Arc<(Mutex<bool>, Condvar)>, disks: DiskLister) {
    let now_ms = || started.elapsed().as_secs_f64() * 1000.0;
    if let Ok(mut c) = core.lock() {
        c.connecting();
    }
    let mut due = Instant::now();
    let mut failures = 0u32;
    let mut disk_list: Option<(Instant, DiskInventory)> = None;
    while !stop.load(Ordering::Relaxed) {
        let interval = Duration::from_millis(iv.load(Ordering::Relaxed));
        let now = Instant::now();
        // never catch up: a period that has passed is skipped
        while now.duration_since(due) >= interval {
            due += interval;
        }
        if due > now {
            let (m, cv) = &*wake;
            let Ok(mut woken) = m.lock() else { return };
            let deadline = due;
            while !*woken && !stop.load(Ordering::Relaxed) && Instant::now() < deadline {
                let wait = deadline.saturating_duration_since(Instant::now());
                woken = match cv.wait_timeout(woken, wait) {
                    Ok((g, _)) => g,
                    Err(_) => return,
                };
            }
            if *woken {
                *woken = false;
                due = Instant::now();
            }
        }
        if stop.load(Ordering::Relaxed) {
            return;
        }
        let interval_ms = iv.load(Ordering::Relaxed) as f64;
        let needs_sdb = core.lock().map(|c| c.needs_sdb()).unwrap_or(false);
        let result = (|| -> Result<(), PollError> {
            if needs_sdb {
                let sdb = get_json(addr, "/api/sensors/sdb", interval_ms)?;
                if let Ok(mut c) = core.lock() {
                    c.set_sdb(&sdb)?;
                }
            }
            let read = get_json(addr, "/api/sensors/read", interval_ms)?;
            let drives = if Core::wants_disks(&read) {
                if disk_list.as_ref().is_none_or(|(t, _)| t.elapsed() >= Duration::from_secs(60)) {
                    disk_list = Some((Instant::now(), disks()));
                }
                disk_list.as_ref().map(|(_, d)| d)
            } else {
                None
            };
            if stop.load(Ordering::Relaxed) {
                return Ok(());
            }
            if let Ok(mut c) = core.lock() {
                c.accept(&read, now_ms(), interval_ms, drives);
            }
            Ok(())
        })();
        match result {
            Ok(()) => {
                failures = 0;
                due += Duration::from_millis(interval_ms as u64);
            }
            Err(e) => {
                if let Ok(mut c) = core.lock() {
                    c.fail(e, now_ms());
                }
                failures += 1;
                // back off while it is down: 1, 2, 4, 8 periods, at most 5 s (or one period when that is longer)
                let backoff = (interval_ms * 2f64.powi(failures.min(4) as i32 - 1)).min(5000f64.max(interval_ms));
                due = Instant::now() + Duration::from_millis(backoff as u64);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn the_clock_needs_three_older_times_for_a_restart() {
        let mut c = MeasurementClock::default();
        assert_eq!(c.observe(Some(1000.0), true, 0.0), Verdict::New);
        assert_eq!(c.observe(Some(1000.0), true, 1.0), Verdict::Repeat);
        assert_eq!(c.observe(Some(3000.0), false, 2.0), Verdict::Invalid);
        assert_eq!(c.observe(Some(10.0), true, 3.0), Verdict::Behind);
        assert_eq!(c.observe(Some(20.0), true, 4.0), Verdict::Behind);
        assert_eq!(c.observe(Some(30.0), true, 5.0), Verdict::Restarted);
        assert_eq!((c.generation, c.sequence, c.last_ms), (1, 2, Some(30.0)));
        // one step back with a changed sensor list is a restart at once
        c.sensor_list_changed();
        assert_eq!(c.observe(Some(5.0), true, 6.0), Verdict::Restarted);
    }

    #[test]
    fn the_pin_run_needs_a_known_period() {
        let mut r = PinRun::default();
        let pins = Some(vec![8.0; 6]);
        r.add(0.0, 0, pins.clone(), 6000.0);
        r.add(2000.0, 0, pins.clone(), 6000.0);
        r.add(4000.0, 0, pins.clone(), 6000.0); // period known only after two steps
        assert_eq!(r.current().len(), 1);
        r.add(6000.0, 0, pins.clone(), 6000.0);
        r.add(8000.0, 0, pins.clone(), 6000.0);
        assert_eq!(r.current().len(), 3);
        r.add(14000.0, 0, pins.clone(), 6000.0); // a gap
        assert_eq!(r.current().len(), 1);
        r.brk();
        assert!(r.current().is_empty());
    }

    fn fixture(name: &str) -> Value {
        let p = std::path::PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../stage2-rc3/tests/fixtures").join(name);
        serde_json::from_str(&std::fs::read_to_string(p).expect(name)).expect(name)
    }

    fn with_ts(mut read: Value, ts: f64) -> Value {
        read["Timestamp RS ms"] = json!(ts - 100.0);
        read["Timestamp ms"] = json!(ts);
        read["Timestamp RE ms"] = json!(ts + 2.0);
        read
    }

    #[test]
    fn values_hide_when_hwinfo_time_freezes() {
        let read = fixture("synthetic_full_read_v1.json");
        let mut core = Core::new("http://127.0.0.1:8764/");
        core.set_sdb(&fixture("synthetic_full_sdb_v1.json")).expect("sdb");
        core.accept(&with_ts(read.clone(), 1_000_000.0), 0.0, 1000.0, None);
        let (v, state, _) = core.read(500.0, 1000.0);
        let v = v.expect("values");
        assert_eq!(state, State::Synthetic);
        assert!(v.synthetic && v.wireview.is_some() && v.tctl_c.is_some());
        // the same measurement again and again: shown until 6 s, then hidden although HTTP answers
        for i in 1..=7 {
            core.accept(&with_ts(read.clone(), 1_000_000.0), i as f64 * 1000.0, 1000.0, None);
        }
        let (v, state, detail) = core.read(7000.0, 1000.0);
        assert!(v.is_none(), "{detail}");
        assert_eq!(state, State::Stale);
        // a failure does not reset the frozen clock
        core.fail(PollError::Response("HTTP 503".into()), 7500.0);
        assert!(core.read(7600.0, 1000.0).0.is_none());
        // a new measurement brings the values back
        core.set_sdb(&fixture("synthetic_full_sdb_v1.json")).expect("sdb");
        core.accept(&with_ts(read, 1_002_000.0), 8000.0, 1000.0, None);
        assert!(core.read(8100.0, 1000.0).0.is_some());
    }

    #[test]
    fn real_korean_values_come_through() {
        let mut core = Core::new("http://127.0.0.1:8764/");
        core.set_sdb(&fixture("real_ko_sdb_v1.json")).expect("sdb");
        let drives = crate::hwmodel::DiskInventory::from_json(&fixture("real_ko_drives_v1.json"));
        let read = fixture("real_ko_read_v1.json");
        core.accept(&read, 0.0, 1000.0, Some(&drives));
        let (v, state, _) = core.read(100.0, 1000.0);
        let v = v.expect("values");
        assert_eq!(state, State::Live);
        assert_eq!((v.tctl_c, v.package_w, v.nvme_max_c), (Some(42.9), Some(30.0), Some(43.0)));
        assert_eq!(v.mapping[2].1, "OK");
        assert!(v.wireview.is_none());
    }

    #[test]
    fn only_loopback_addresses() {
        assert!(parse_base("http://127.0.0.1:8764/").is_ok());
        assert!(parse_base("http://localhost:8764").is_ok());
        assert!(parse_base("https://127.0.0.1:8764/").is_err());
        assert!(parse_base("http://192.168.0.10:8764/").is_err());
        assert!(parse_base("http://127.0.0.1:8080/").is_err());
        assert!(parse_base("http://user@127.0.0.1:8764/").is_err());
        assert!(parse_base("http://127.0.0.1:8764/x").is_err());
    }

    /// Against the RC3 mock server when python3 is there: values arrive, and a frozen HWiNFO time hides them.
    #[test]
    fn against_the_mock_server() {
        if std::process::Command::new("python3").arg("--version").output().is_err() {
            return;
        }
        let root = std::path::PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../stage2-rc3/tests");
        let port = {
            let l = std::net::TcpListener::bind("127.0.0.1:0").expect("port");
            l.local_addr().expect("addr").port()
        };
        let log = std::env::temp_dir().join(format!("iron-mock-{port}.log"));
        let mut child = std::process::Command::new("python3")
            .arg("-I")
            .arg(root.join("mock_hwinfo_server.py"))
            .args(["--port", &port.to_string(), "--fixtures"])
            .arg(root.join("fixtures"))
            .arg("--log")
            .arg(&log)
            .args(["--freeze-after-s", "4", "--fail-every", "5"])
            .spawn()
            .expect("mock server");
        let addr = parse_base(&format!("http://127.0.0.1:{port}/")).expect("addr");
        let start = Instant::now();
        while TcpStream::connect_timeout(&addr, Duration::from_millis(100)).is_err() && start.elapsed() < Duration::from_secs(10) {
            std::thread::sleep(Duration::from_millis(100));
        }
        let hw = HwInfo::start(addr, Duration::from_millis(500), Box::new(DiskInventory::default));
        let mut saw_values = false;
        let mut hidden_after_freeze = false;
        let t0 = Instant::now();
        while t0.elapsed() < Duration::from_secs(13) {
            std::thread::sleep(Duration::from_millis(250));
            let (v, state, detail) = hw.read();
            if t0.elapsed() < Duration::from_secs(4) && v.as_ref().is_some_and(|v| v.wireview.as_ref().is_some_and(|w| w.pins_a.len() == 6)) {
                saw_values = true;
                assert_eq!(state, State::Synthetic, "{detail}");
            }
            if t0.elapsed() > Duration::from_secs(11) && v.is_none() && state == State::Stale {
                hidden_after_freeze = true;
            }
        }
        drop(hw);
        let _ = child.kill();
        let _ = child.wait();
        let requests = std::fs::read_to_string(&log).unwrap_or_default();
        let _ = std::fs::remove_file(&log);
        assert!(saw_values, "no values from the mock server");
        assert!(hidden_after_freeze, "values stayed after the HWiNFO time froze");
        assert!(requests.lines().all(|l| l.contains("GET")), "only GET requests: {requests}");
    }
}
