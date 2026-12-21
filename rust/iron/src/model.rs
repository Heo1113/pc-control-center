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
}

#[derive(Clone, Debug, Default)]
pub struct Snapshot {
    /// CPU busy share of the whole machine since the previous sample; None on the first sample.
    pub cpu_pct: Option<f32>,
    pub ram_used: u64,
    pub ram_total: u64,
    pub commit_used: u64,
    pub commit_limit: u64,
    pub gpus: Vec<GpuReading>,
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
}

pub const HISTORY: usize = 60;

/// The last HISTORY samples of each series, in percent (0–100); None marks a sample without a value.
#[derive(Default)]
pub struct History {
    pub cpu: VecDeque<Option<f32>>,
    pub ram: VecDeque<Option<f32>>,
    pub gpu_util: Vec<VecDeque<Option<f32>>>,
    pub gpu_mem: Vec<VecDeque<Option<f32>>>,
}

fn push(series: &mut VecDeque<Option<f32>>, value: Option<f32>) {
    if series.len() == HISTORY {
        series.pop_front();
    }
    series.push_back(value);
}

pub fn percent(part: u64, whole: u64) -> Option<f32> {
    (whole > 0).then(|| (part as f64 / whole as f64 * 100.0) as f32)
}

impl History {
    pub fn add(&mut self, s: &Snapshot) {
        push(&mut self.cpu, s.cpu_pct);
        push(&mut self.ram, percent(s.ram_used, s.ram_total));
        // a GPU that appears later starts with an empty history; one that disappears keeps its old one until it returns
        while self.gpu_util.len() < s.gpus.len() {
            self.gpu_util.push(VecDeque::new());
            self.gpu_mem.push(VecDeque::new());
        }
        for (i, g) in s.gpus.iter().enumerate() {
            push(&mut self.gpu_util[i], g.util_pct.map(|v| v as f32));
            push(&mut self.gpu_mem[i], match (g.mem_used, g.mem_total) {
                (Some(u), Some(t)) => percent(u, t),
                _ => None,
            });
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

/// A synthetic sample for `--demo` (screens without an NVIDIA GPU): smooth, deterministic waves, never real data.
pub fn demo(tick: u64) -> Snapshot {
    let t = tick as f64;
    let wave = |period: f64, phase: f64| ((t / period + phase) * std::f64::consts::TAU).sin() * 0.5 + 0.5;
    let gib = |v: f64| (v * GIB) as u64;
    let vram0 = 14.0 + 6.0 * wave(40.0, 0.1);
    Snapshot {
        cpu_pct: Some((12.0 + 30.0 * wave(23.0, 0.0)) as f32),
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
                temp_c: Some((55.0 + 15.0 * wave(30.0, 0.0)) as u32),
                power_w: Some((180.0 + 200.0 * wave(17.0, 0.2)) as f32),
            },
            GpuReading {
                index: 1,
                name: "NVIDIA GeForce RTX 3060 (데모)".into(),
                util_pct: Some((5.0 + 10.0 * wave(29.0, 0.5)) as u32),
                mem_used: Some(gib(1.1)),
                mem_total: Some(gib(12.0)),
                temp_c: Some(41),
                power_w: Some(22.5),
            },
        ],
        procs: [
            (18_204, "ollama_llama_server.exe", gib(vram0 - 2.2), gib(0.4), Some(93.0), "Compute"),
            (9_120, "python.exe", gib(1.3), gib(0.2), Some(4.0), "Compute"),
            (4_412, "chrome.exe", gib(0.45), gib(0.3), Some(2.5), "3D"),
            (2_096, "dwm.exe", gib(0.31), gib(0.05), Some(6.0), "3D"),
            (7_788, "Code.exe", 180 << 20, 64 << 20, Some(0.0), ""),
            (11_032, "explorer.exe", 96 << 20, 12 << 20, None, ""),
        ]
        .into_iter()
        .map(|(pid, name, dedicated, shared, util, engine)| ProcessRow {
            pid,
            name: name.into(),
            shown: AdapterShare {
                adapter: "RTX 4090 (데모)".into(),
                luid: 0xC2A1,
                dedicated: Some(dedicated),
                shared: Some(shared),
                util,
                engine,
                software: false,
            },
            others: Vec::new(),
        })
        .collect(),
        nvml_note: None,
        proc_note: None,
        proc_basis: Some("데모 데이터"),
        adapters_note: None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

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
        assert_eq!(h.gpu_util.len(), 2);
        assert_eq!(h.gpu_mem[0].len(), HISTORY);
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
