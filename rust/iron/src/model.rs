//! What one sample holds, the last minute of history, and the text shown for it. No Windows calls here, so all of it is
//! tested on any platform.

use crate::wddm::{AdapterShare, ProcessRow};
use std::collections::VecDeque;

/// One NVIDIA GPU as NVML reports it. A field is None when NVML did not give it (unsupported or failed), never zero.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct GpuReading {
    pub index: u32,
    pub name: String,
    pub util_pct: Option<u32>,
    pub mem_used: Option<u64>,
    pub mem_total: Option<u64>,
    pub temp_c: Option<u32>,
    pub power_w: Option<f32>,
    /// NVML's enforced power limit: scales the board power meter.
    pub power_limit_w: Option<f32>,
    pub clock_mhz: Option<u32>,
}

/// CPU readings beyond the load: from HWiNFO (REST) or PawnIO. None = that source has no value (N/A).
#[derive(Clone, Debug, Default, PartialEq)]
pub struct CpuSensors {
    pub tctl_c: Option<f64>,
    pub package_power_w: Option<f64>,
    /// Where the values come from, in words ("HWiNFO", "PawnIO").
    pub source: Option<String>,
}

/// One DIMM temperature sweep (PawnIO SPD), indexed by LHM's DIMM identifier: None = no valid value.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct DimmTemps {
    pub values: Vec<Option<f64>>,
    /// Why none has a value (shown in the detail in place of the figures).
    pub reason: Option<String>,
}

impl DimmTemps {
    pub fn max(&self) -> Option<f64> {
        self.values.iter().flatten().copied().reduce(f64::max)
    }

    /// IRON's DimmSample.Summary: "최고 41.25°C", with "(n/N)" while some are missing.
    pub fn summary(&self) -> String {
        let live = self.values.iter().flatten().count();
        match self.max() {
            None => "온도 N/A".into(),
            Some(m) if live == self.values.len() => format!("최고 {}°C", crate::pawnio::two(m)),
            Some(m) => format!("최고 {}°C ({live}/{})", crate::pawnio::two(m), self.values.len()),
        }
    }

    /// IRON's DimmSample.Detail: the RAM tooltip. The port has no tooltips yet (docs/IRON_RUST_PORT.md), so only tests use it.
    #[cfg_attr(not(test), allow(dead_code))]
    pub fn detail(&self) -> String {
        let live: Vec<f64> = self.values.iter().flatten().copied().collect();
        let mut s = format!("RAM  /  DIMM 온도  ·  {}/{}\n", live.len(), self.values.len());
        for (i, v) in self.values.iter().enumerate() {
            s += &format!("DIMM {i:02}     {}\n", v.map_or_else(|| "N/A".into(), |v| format!("{}°C", crate::pawnio::two(v))));
        }
        match (self.max(), live.iter().copied().reduce(f64::min)) {
            (Some(max), Some(min)) => {
                let avg = live.iter().sum::<f64>() / live.len() as f64;
                s += &format!("최고 {}°C   평균 {}°C   차이 {}°C", crate::pawnio::two(max), crate::pawnio::two(avg), crate::pawnio::two(max - min));
            }
            _ => s += self.reason.as_deref().unwrap_or("센서 응답 없음"),
        }
        s
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Storage {
    /// The hottest NVMe disk's temperature.
    pub temp_c: Option<f64>,
    /// Where the temperature came from ("Windows 저장장치 드라이버", "HWiNFO").
    pub temp_source: Option<String>,
    /// How many disks gave a value, or why it is N/A.
    pub temp_detail: Option<String>,
    pub read_mbps: Option<f64>,
}

/// Thermal Grizzly WireView Pro II as HWiNFO shows it (read only). Measures only the 12V-2x6 connector; never added to
/// or substituted for the NVML board power.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct WireView {
    pub power_w: Option<f64>,
    pub voltage_v: Option<f64>,
    pub connector_in_c: Option<f64>,
    pub connector_out_c: Option<f64>,
    pub fan_duty_pct: Option<f64>,
    pub cable_rating_w: Option<i64>,
    /// Currents of the six 12 V pins P1..P6 (empty when not read).
    pub pins_a: Vec<f64>,
    /// HWiNFO's measurement count for these values (continuity of the pin warning).
    pub sample_id: Option<i64>,
    /// The last consecutive measurements' pin sets as HWiNFO gave them, oldest first (at most three).
    pub pin_run: Option<Vec<Vec<f64>>>,
}

/// Antec FLUX PRO side display (one-way USB HID temperature output).
#[derive(Clone, Debug, Default, PartialEq)]
pub struct FluxStatus {
    /// Windows lists the display's USB device; None = not checked.
    pub device_present: Option<bool>,
    pub iunity_running: bool,
    /// What the output is doing now, in words.
    pub state: String,
    /// The last values sent (CPU, GPU 00) and when, in words.
    pub last_sent: Option<String>,
}

/// A source's state (IRON's Stage2 SourceState).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SourceState {
    Off,
    Connecting,
    Live,
    Synthetic,
    Stale,
    Offline,
    Unavailable,
    Partial,
}

impl SourceState {
    /// RealTelemetrySource.StateText: the state column of 진단.
    pub fn text(self) -> &'static str {
        match self {
            SourceState::Live => "실측",
            SourceState::Connecting => "연결 중",
            SourceState::Stale => "값 지연(표시 안 함)",
            SourceState::Offline => "미연결",
            SourceState::Unavailable => "사용 불가",
            SourceState::Synthetic => "합성 시험 데이터(실측 아님)",
            SourceState::Partial => "일부 실측(일부 값 N/A)",
            SourceState::Off => "꺼짐",
        }
    }

    /// ShellViewModel.IsDegraded: what makes the header read "일부 N/A". Off and Connecting do not.
    pub fn degraded(self) -> bool {
        matches!(self, SourceState::Offline | SourceState::Unavailable | SourceState::Stale | SourceState::Partial)
    }
}

/// IRON's source names, in the order Stage2Collector lists them (PawnIO's rows follow).
pub const NVML_SOURCE: &str = "NVML (GPU)";
pub const SYSTEM_SOURCE: &str = "Windows CPU·RAM";
pub const WDDM_SOURCE: &str = "WDDM 프로세스 GPU 메모리";
pub const DISK_SOURCE: &str = "디스크 읽기(PDH)";
pub const IDENTITY_SOURCE: &str = "프로세스 식별";
pub const HWINFO_SOURCE: &str = "HWiNFO REST";
pub const STORAGE_SOURCE: &str = "Windows 저장장치 온도(NVMe)";

/// Where a source stands in IRON's list.
pub fn source_order(name: &str) -> usize {
    [NVML_SOURCE, SYSTEM_SOURCE, WDDM_SOURCE, DISK_SOURCE, IDENTITY_SOURCE, HWINFO_SOURCE, STORAGE_SOURCE].iter().position(|n| *n == name).unwrap_or(usize::MAX)
}

/// How a source is doing, for the diagnostics list (IRON's SourceStatus: name, state, detail).
#[derive(Clone, Debug, PartialEq)]
pub struct SourceRow {
    pub name: &'static str,
    pub state: SourceState,
    pub text: String,
}

#[derive(Clone, Debug, Default)]
pub struct Snapshot {
    /// CPU busy share of the whole machine since the previous sample; None on the first sample.
    pub cpu_pct: Option<f32>,
    pub cpu_name: Option<String>,
    pub cpu: CpuSensors,
    pub dimms: Option<DimmTemps>,
    pub ram_used: u64,
    pub ram_total: u64,
    pub commit_used: u64,
    pub commit_limit: u64,
    pub gpus: Vec<GpuReading>,
    pub storage: Storage,
    pub wireview: Option<WireView>,
    pub flux: Option<FluxStatus>,
    /// Windows lists a USB device with the WireView Pro II's VID/PID (STM32 virtual COM port); None = not checked.
    pub wireview_usb: Option<bool>,
    /// Processes holding GPU memory, one row each (the adapter with most dedicated memory shown), largest dedicated
    /// first. Empty when the counters were not read (hidden window) or are missing.
    pub procs: Vec<ProcessRow>,
    /// Why there is no NVML GPU row (no NVIDIA driver, init failed …); None when NVML works.
    pub nvml_note: Option<String>,
    /// Why there is no process table; None when the counters work.
    pub proc_note: Option<String>,
    /// Which counters the process table comes from (Local/Non Local preferred), shown above it.
    pub proc_basis: Option<&'static str>,
    /// Why adapters show by LUID instead of a name (DXGI failed); None when named.
    pub adapters_note: Option<String>,
    /// Every source's state, for the diagnostics section.
    pub sources: Vec<SourceRow>,
    /// Synthetic data (--demo / --source mock): every screen says so.
    pub mock: bool,
}

impl Snapshot {
    /// GPU board power summed over the GPUs that report it; None when none does.
    pub fn gpu_power_total(&self) -> Option<f64> {
        let v: Vec<f64> = self.gpus.iter().filter_map(|g| g.power_w.map(f64::from)).collect();
        (!v.is_empty()).then(|| v.iter().sum())
    }
}

/// IRON's 61 slots: −60 s to now.
pub const HISTORY: usize = 61;

pub type Series = VecDeque<Option<f32>>;

#[derive(Default)]
pub struct GpuHistory {
    pub util: Series,
    pub vram_pct: Series,
    /// Used memory in GB (the trend analysis' VRAM rows).
    pub vram_gb: Series,
    pub temp: Series,
    pub power: Series,
}

/// The last HISTORY samples of each series, in its own unit; None marks a sample without a value.
#[derive(Default)]
pub struct History {
    pub cpu: Series,
    pub ram: Series,
    pub cpu_temp: Series,
    pub cpu_power: Series,
    pub dimm_max: Series,
    /// Each DIMM's temperature (the trend analysis' CPU · RAM rows).
    pub dimms: Vec<Series>,
    pub wire_power: Series,
    pub gpu_total_power: Series,
    pub gpu: Vec<GpuHistory>,
    /// Dedicated memory (GB, the shown adapter) of the processes in the latest sample, by PID.
    pub procs: std::collections::HashMap<u32, Series>,
    /// Engine load (%, the shown adapter) of the same processes: the inspector's 60-second trace.
    pub proc_util: std::collections::HashMap<u32, Series>,
}

/// The model of a Windows processor name for the CPU tile, as IRON's Composer.ShortCpuName gives it:
/// "AMD Ryzen 7 9800X3D 8-Core Processor" → "9800X3D", "Intel(R) Core(TM) i9-14900K" → "i9-14900K",
/// "Intel(R) Core(TM) Ultra 9 285K" → "Ultra 9 285K"; otherwise the name without its suffix, at most 24 characters.
pub fn short_cpu_name(name: &str) -> Option<String> {
    let mut n = name.to_string();
    for mark in ["(R)", "(r)", "(TM)", "(tm)", "(Tm)", "(tM)"] {
        n = n.replace(mark, "");
    }
    let n = n.trim();
    if n.is_empty() {
        return None;
    }
    let word = |t: &str| -> Option<String> {
        let w: String = t.chars().take_while(|c| c.is_alphanumeric() || *c == '_').collect();
        (!w.is_empty()).then_some(w)
    };
    let digits = |t: &str| !t.is_empty() && t.chars().all(|c| c.is_ascii_digit());
    let tok: Vec<&str> = n.split(' ').collect();
    let at = |i: usize| tok.get(i).copied().unwrap_or("");
    for (i, t) in tok.iter().enumerate() {
        if t.ends_with("Ryzen") {
            let mut j = i + 1;
            if at(j) == "Threadripper" {
                j += 1;
            }
            let k = if at(j) == "PRO" { j + 1 } else { j };
            if digits(at(k)) && let Some(w) = word(at(k + 1)) {
                return Some(w);
            }
            if let Some(w) = word(at(j)).or_else(|| word(at(i + 1))) {
                return Some(w);
            }
        }
        if t.ends_with("Core") {
            if at(i + 1) == "Ultra" && digits(at(i + 2)) && let Some(w) = word(at(i + 3)) {
                return Some(format!("Ultra {} {w}", at(i + 2)));
            }
            let t = at(i + 1).as_bytes();
            if t.len() >= 4 && t[0] == b'i' && t[1].is_ascii_digit() && t[2] == b'-' && let Some(w) = word(&at(i + 1)[3..]) {
                return Some(format!("{}{w}", &at(i + 1)[..3]));
            }
        }
        if t.contains("Xeon") && !at(i + 1).is_empty() {
            return Some(at(i + 1).to_string());
        }
    }
    let mut n = n.to_string();
    if let Some(p) = n.find(" CPU @") {
        n.truncate(p);
    } else if let Some(rest) = n.strip_suffix("-Core Processor")
        && let Some(sp) = rest.rfind(' ')
        && digits(&rest[sp + 1..])
    {
        n.truncate(sp);
    } else if let Some(rest) = n.strip_suffix(" Processor") {
        n = rest.to_string();
    }
    let n = n.trim();
    Some(n.chars().take(24).collect())
}

pub fn push(series: &mut Series, value: Option<f32>) {
    if series.len() == HISTORY {
        series.pop_front();
    }
    series.push_back(value);
}

pub fn percent(part: u64, whole: u64) -> Option<f32> {
    (whole > 0).then(|| (part as f64 / whole as f64 * 100.0) as f32)
}

/// Most processes kept in the history (largest first), as IRON keeps per point.
const PROC_HISTORY: usize = 64;

impl History {
    pub fn add(&mut self, s: &Snapshot) {
        push(&mut self.cpu, s.cpu_pct);
        push(&mut self.ram, percent(s.ram_used, s.ram_total));
        push(&mut self.cpu_temp, s.cpu.tctl_c.map(|v| v as f32));
        push(&mut self.cpu_power, s.cpu.package_power_w.map(|v| v as f32));
        push(&mut self.dimm_max, s.dimms.as_ref().and_then(DimmTemps::max).map(|v| v as f32));
        let temps = s.dimms.as_ref().map_or(&[][..], |d| &d.values[..]);
        while self.dimms.len() < temps.len() {
            self.dimms.push(Series::new());
        }
        for (i, d) in self.dimms.iter_mut().enumerate() {
            push(d, temps.get(i).copied().flatten().map(|v| v as f32));
        }
        push(&mut self.wire_power, s.wireview.as_ref().and_then(|w| w.power_w).map(|v| v as f32));
        push(&mut self.gpu_total_power, s.gpu_power_total().map(|v| v as f32));
        // a GPU that appears later starts with an empty history; one that disappears keeps its old one until it returns
        while self.gpu.len() < s.gpus.len() {
            self.gpu.push(GpuHistory::default());
        }
        for (i, g) in s.gpus.iter().enumerate() {
            let h = &mut self.gpu[i];
            push(&mut h.util, g.util_pct.map(|v| v as f32));
            push(&mut h.vram_pct, match (g.mem_used, g.mem_total) {
                (Some(u), Some(t)) => percent(u, t),
                _ => None,
            });
            push(&mut h.vram_gb, g.mem_used.map(|b| (b as f64 / GIB) as f32));
            push(&mut h.temp, g.temp_c.map(|v| v as f32));
            push(&mut h.power, g.power_w);
        }
        if !s.procs.is_empty() {
            let keep: Vec<u32> = s.procs.iter().take(PROC_HISTORY).map(|p| p.pid).collect();
            self.procs.retain(|pid, _| keep.contains(pid));
            self.proc_util.retain(|pid, _| keep.contains(pid));
            for p in s.procs.iter().take(PROC_HISTORY) {
                let gb = p.shown.dedicated.map(|b| (b as f64 / GIB) as f32);
                push(self.procs.entry(p.pid).or_default(), gb);
                push(self.proc_util.entry(p.pid).or_default(), p.shown.util.map(|u| u as f32));
            }
        }
    }
}

const GIB: f64 = 1024.0 * 1024.0 * 1024.0;
const MIB: f64 = 1024.0 * 1024.0;

/// 0.9 GB and up in GB with one decimal, below that in whole MB; a few KB read "<1 MB", not "0 MB".
pub fn bytes(b: u64) -> String {
    let f = b as f64;
    if f >= 0.9 * GIB {
        format!("{:.1} GB", f / GIB)
    } else if b > 0 && f < 0.5 * MIB {
        "<1 MB".to_string()
    } else {
        format!("{:.0} MB", f / MIB)
    }
}

/// A counter value that was not read shows "—", never 0 (IRON-04).
pub fn opt_bytes(b: Option<u64>) -> String {
    b.map_or_else(|| "—".to_string(), bytes)
}

/// Engine load of one process on its adapter: "93% Compute", "0%" when idle, "—" when not read.
pub fn engine_text(util: Option<f64>, engine: &str) -> String {
    match util {
        None => "—".to_string(),
        Some(v) if engine.is_empty() => format!("{v:.0}%"),
        Some(v) => format!("{v:.0}% {engine}"),
    }
}

/// "10.2 / 24.0 GB": both in GB when the total is, so the two numbers compare at a glance.
pub fn used_of(used: u64, total: u64) -> String {
    if total as f64 >= 0.9 * GIB {
        format!("{:.1} / {:.1} GB", used as f64 / GIB, total as f64 / GIB)
    } else {
        format!("{} / {}", bytes(used), bytes(total))
    }
}

pub fn opt_pct(v: Option<f32>) -> String {
    v.map_or_else(|| "N/A".to_string(), |v| format!("{v:.0}%"))
}

/// The notification area tooltip: at most 127 UTF-16 units (NOTIFYICONDATAW.szTip), cut at a line end when longer.
pub fn tooltip(s: &Snapshot) -> String {
    let mut lines = vec![
        "IRON".to_string(),
        format!("CPU {} · RAM {}", opt_pct(s.cpu_pct), used_of(s.ram_used, s.ram_total)),
    ];
    for g in &s.gpus {
        let mut line = format!("GPU{} {}", g.index, g.util_pct.map_or("N/A".into(), |v| format!("{v}%")));
        if let (Some(u), Some(t)) = (g.mem_used, g.mem_total) {
            line += &format!(" · VRAM {}", used_of(u, t));
        }
        if let Some(t) = g.temp_c {
            line += &format!(" · {t}°C");
        }
        lines.push(line);
    }
    let mut out = String::new();
    for line in lines {
        let candidate = if out.is_empty() { line.clone() } else { format!("{out}\n{line}") };
        if candidate.encode_utf16().count() > 127 {
            break;
        }
        out = candidate;
    }
    out
}

/// A synthetic sample for `--demo` / `--source mock` (screens without the hardware): smooth, deterministic waves, never
/// real data; every screen marks it as such.
pub fn demo(tick: u64) -> Snapshot {
    let t = tick as f64;
    let wave = |period: f64, phase: f64| ((t / period + phase) * std::f64::consts::TAU).sin() * 0.5 + 0.5;
    let gib = |v: f64| (v * GIB) as u64;
    let vram0 = 14.0 + 6.0 * wave(40.0, 0.1);
    let share = |adapter: &str, luid, dedicated, shared, util, engine, software| AdapterShare {
        adapter: String::from(adapter),
        luid,
        dedicated: Some(dedicated),
        shared: Some(shared),
        util,
        engine,
        software,
    };
    // identity of a mock row from its mock name and command line through IRON's rules, with no system call
    let row = |pid, name: &str, shown, others, cmd: &str| ProcessRow {
        pid,
        name: name.into(),
        shown,
        others,
        identity: Some(std::sync::Arc::new(crate::identity::compose_mock(pid, name, (!cmd.is_empty()).then_some(cmd)))),
    };
    let pin = |i: f64| 4.4 + 0.5 * wave(9.0, i / 6.0) + if i == 1.0 { 1.4 * wave(31.0, 0.0) } else { 0.0 };
    Snapshot {
        cpu_pct: Some((12.0 + 30.0 * wave(23.0, 0.0)) as f32),
        cpu_name: Some("Ryzen 7 9800X3D (데모)".into()),
        cpu: CpuSensors {
            tctl_c: Some(58.0 + 12.0 * wave(23.0, 0.0)),
            package_power_w: Some(45.0 + 50.0 * wave(23.0, 0.0)),
            source: Some("데모 데이터".into()),
        },
        dimms: Some(DimmTemps { values: vec![Some(41.0 + 2.0 * wave(60.0, 0.0)), Some(42.5), Some(40.25), Some(43.0)], reason: None }),
        ram_used: gib(28.0 + 6.0 * wave(50.0, 0.3)),
        ram_total: gib(64.0),
        commit_used: gib(41.0 + 6.0 * wave(50.0, 0.3)),
        commit_limit: gib(73.9),
        gpus: vec![
            GpuReading {
                index: 0,
                name: "NVIDIA GeForce RTX 4090 (데모)".into(),
                util_pct: Some((40.0 + 55.0 * wave(17.0, 0.2)) as u32),
                mem_used: Some(gib(vram0)),
                mem_total: Some(gib(24.0)),
                temp_c: Some((55.0 + 20.0 * wave(30.0, 0.0)) as u32),
                power_w: Some((180.0 + 200.0 * wave(17.0, 0.2)) as f32),
                power_limit_w: Some(450.0),
                clock_mhz: Some((2200.0 + 500.0 * wave(17.0, 0.2)) as u32),
            },
            GpuReading {
                index: 1,
                name: "NVIDIA GeForce RTX 3060 (데모)".into(),
                util_pct: Some((5.0 + 10.0 * wave(29.0, 0.5)) as u32),
                mem_used: Some(gib(1.6)),
                mem_total: Some(gib(12.0)),
                temp_c: Some(41),
                power_w: Some(22.5),
                power_limit_w: Some(170.0),
                clock_mhz: Some(1320),
            },
        ],
        storage: Storage {
            temp_c: Some(46.0 + 4.0 * wave(45.0, 0.0)),
            temp_source: Some("데모 데이터".into()),
            temp_detail: Some("NVMe 2개 중 최고".into()),
            read_mbps: Some(120.0 * wave(13.0, 0.0)),
        },
        wireview: Some(WireView {
            power_w: Some(160.0 + 190.0 * wave(17.0, 0.2)),
            voltage_v: Some(12.07),
            connector_in_c: Some(38.0 + 4.0 * wave(30.0, 0.0)),
            connector_out_c: Some(36.5 + 4.0 * wave(30.0, 0.0)),
            fan_duty_pct: Some(35.0),
            cable_rating_w: Some(600),
            pins_a: (0..6).map(|i| pin(i as f64)).collect(),
            sample_id: Some(tick as i64),
            pin_run: None,
        }),
        flux: Some(FluxStatus {
            device_present: Some(true),
            iunity_running: false,
            state: "송신 꺼짐 (데모)".into(),
            last_sent: None,
        }),
        wireview_usb: Some(true),
        procs: vec![
            row(18_204, "ollama_llama_server.exe", share("RTX 4090 (데모)", 0xC2A1, gib(vram0 - 2.2), gib(0.4), Some(93.0), "Compute", false),
                vec![share("RTX 3060 (데모)", 0xC2B7, gib(0.9), gib(0.1), Some(12.0), "Compute", false)],
                "ollama_llama_server.exe runner --model <경로> --port 51234"),
            row(9_120, "python.exe", share("RTX 4090 (데모)", 0xC2A1, gib(1.3), gib(0.2), Some(4.0), "Compute", false), vec![], "python -m vllm.entrypoints.openai.api_server"),
            row(4_412, "chrome.exe", share("RTX 4090 (데모)", 0xC2A1, gib(0.45), gib(0.3), Some(2.5), "3D", false), vec![], ""),
            row(2_096, "dwm.exe", share("RTX 4090 (데모)", 0xC2A1, gib(0.31), gib(0.05), Some(6.0), "3D", false), vec![], ""),
            row(7_788, "Code.exe", share("RTX 3060 (데모)", 0xC2B7, 180 << 20, 64 << 20, Some(0.0), "", false), vec![], ""),
            row(11_032, "explorer.exe", share("RTX 4090 (데모)", 0xC2A1, 96 << 20, 12 << 20, None, "", false), vec![], ""),
            row(1_244, "WmiPrvSE.exe", share("Basic Render Driver", 0x9F00, 0, 40 << 20, Some(0.0), "", true), vec![], ""),
        ],
        nvml_note: None,
        proc_note: None,
        proc_basis: Some("데모 데이터"),
        adapters_note: None,
        sources: vec![
            SourceRow { name: "모의 데이터", state: SourceState::Synthetic, text: "Stage 1 시뮬레이션 (실측 아님)".into() },
        ],
        mock: true,
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn dimm_texts_read_like_iron() {
        let d = DimmTemps { values: vec![Some(41.125), None, Some(43.5), Some(40.0)], reason: None };
        assert_eq!(d.summary(), "최고 43.50°C (3/4)");
        assert_eq!(
            d.detail(),
            "RAM  /  DIMM 온도  ·  3/4\nDIMM 00     41.13°C\nDIMM 01     N/A\nDIMM 02     43.50°C\nDIMM 03     40.00°C\n최고 43.50°C   평균 41.54°C   차이 3.50°C"
        );
        let all = DimmTemps { values: vec![Some(40.0), Some(41.0)], reason: None };
        assert_eq!(all.summary(), "최고 41.00°C");
        let none = DimmTemps { values: vec![None; 2], reason: Some("램 온도에 관리자 권한이 필요합니다.".into()) };
        assert_eq!(none.summary(), "온도 N/A");
        assert!(none.detail().ends_with("DIMM 01     N/A\n램 온도에 관리자 권한이 필요합니다."));
    }

    use super::*;

    #[test]
    fn cpu_names_shorten_like_iron() {
        assert_eq!(short_cpu_name("AMD Ryzen 7 9800X3D 8-Core Processor").as_deref(), Some("9800X3D"));
        assert_eq!(short_cpu_name("Intel(R) Core(TM) i9-14900K").as_deref(), Some("i9-14900K"));
        assert_eq!(short_cpu_name("Intel(R) Core(TM) Ultra 9 285K").as_deref(), Some("Ultra 9 285K"));
        assert_eq!(short_cpu_name("Intel(R) Xeon(R) Gold 6338 CPU @ 2.00GHz").as_deref(), Some("Gold"));
        assert_eq!(short_cpu_name("AMD Ryzen Threadripper PRO 5995WX 64-Cores").as_deref(), Some("PRO"));
        assert_eq!(short_cpu_name("Some Vendor CPU @ 3.0GHz").as_deref(), Some("Some Vendor"));
        assert_eq!(short_cpu_name("Mystery 12-Core Processor").as_deref(), Some("Mystery"));
        assert_eq!(short_cpu_name("  "), None);
    }

    #[test]
    fn sizes_read_in_gb_from_0_9_gb() {
        assert_eq!(bytes(512 << 20), "512 MB");
        assert_eq!(bytes(4096), "<1 MB");
        assert_eq!(bytes(0), "0 MB");
        assert_eq!(bytes(1 << 30), "1.0 GB");
        assert_eq!(used_of(10 << 30, 24 << 30), "10.0 / 24.0 GB");
        assert_eq!(used_of(100 << 20, 512 << 20), "100 MB / 512 MB");
    }

    #[test]
    fn history_keeps_the_last_minute_and_marks_gaps() {
        let mut h = History::default();
        for i in 0..70 {
            let mut s = demo(i);
            if i == 69 {
                s.cpu_pct = None;
            }
            h.add(&s);
        }
        assert_eq!(h.cpu.len(), HISTORY);
        assert_eq!(h.cpu.back(), Some(&None));
        assert_eq!(h.gpu.len(), 2);
        assert_eq!(h.gpu[0].vram_pct.len(), HISTORY);
        assert_eq!(h.procs[&18_204].len(), HISTORY);
    }

    #[test]
    fn tooltip_fits_the_notification_area_limit() {
        let mut s = demo(3);
        for i in 2..8 {
            let mut g = s.gpus[0].clone();
            g.index = i;
            s.gpus.push(g);
        }
        let tip = tooltip(&s);
        assert!(tip.encode_utf16().count() <= 127, "{tip}");
        assert!(tip.starts_with("IRON\nCPU "));
        assert!(!tip.ends_with('\n'));
    }

    #[test]
    fn a_missing_value_reads_na_not_zero() {
        assert_eq!(opt_pct(None), "N/A");
        assert_eq!(opt_bytes(None), "—");
        assert_eq!(engine_text(None, ""), "—");
        assert_eq!(engine_text(Some(0.0), ""), "0%");
        assert_eq!(engine_text(Some(93.04), "Compute"), "93% Compute");
        assert_eq!(percent(1, 0), None);
    }
}
