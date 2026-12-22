//! IRON's instrument deck (Views/InstrumentPanel.cs, InstrumentDevice.cs, Presentation/InstrumentReading.cs): one
//! graphite slab per GPU with the segmented VRAM gauge, free VRAM, load, temperature and power, and the WDDM strip for
//! the selected process; under it the CPU / RAM / SSD hosts. Sizes follow InstrumentLayout.Fit from the window.

use crate::ink::*;
use crate::model::gb;
use crate::shell::{self, Signal};
use crate::ui::{Hit, Tip};
use windows_sys::Win32::Foundation::COLORREF;

// InstrumentFace's inks
pub const GRAPHITE: COLORREF = hex(0x232923);
pub const BRIGHT: COLORREF = hex(0xf8f5e9);
pub const SECONDARY: COLORREF = hex(0xd6dacd);
pub const QUIET: COLORREF = hex(0xbbc4b8);
pub const RULE: COLORREF = hex(0x535d51);
pub const TRACK: COLORREF = hex(0x485047);
pub const ORANGE: COLORREF = hex(0xf18a46);
pub const ALLOCATION: COLORREF = hex(0xcada9f);
pub const WARM: COLORREF = hex(0xffb279);
pub const TEMPERATURE: COLORREF = hex(0xd1deb5);
pub const CAUTION: COLORREF = hex(0xf4c66a);
pub const FORE: COLORREF = hex(0x20251f);
pub const SHADE: COLORREF = hex(0xd1d1c5);
pub const MUTED: COLORREF = hex(0x42483f);
pub const EDGE: COLORREF = hex(0xa7ac9f);
pub const HOST_TRACK: COLORREF = hex(0xb2b6a8);
pub const HOST_FILL: COLORREF = hex(0x59694b);

/// Used and total memory, kept only when they make sense together (MemoryScale).
#[derive(Clone, Copy, Debug, PartialEq, Default)]
pub struct MemoryScale {
    pub used: Option<f64>,
    pub total: Option<f64>,
}

impl MemoryScale {
    pub fn new(used: Option<f64>, total: Option<f64>) -> MemoryScale {
        let total = total.filter(|t| *t > 0.0 && t.is_finite());
        let used = used.filter(|u| *u >= 0.0 && u.is_finite() && total.is_none_or(|t| *u <= t));
        MemoryScale { used, total }
    }

    pub fn free(&self) -> Option<f64> {
        Some(self.total? - self.used?)
    }

    pub fn ratio(&self) -> Option<f64> {
        Some(self.used? / self.total?)
    }

    /// The scale's label at a quarter (0–4): position 0–1 and text ("8", "16 GB").
    pub fn tick(&self, quarter: u32) -> (f64, String) {
        let Some(total) = self.total else { return (0.0, String::new()) };
        let value = if quarter == 4 {
            total
        } else {
            let digits = if total < 4.0 { 100.0 } else { 1.0 };
            (total * quarter as f64 / 4.0 * digits).round() / digits
        };
        (value / total, format!("{}{}", trim_number(value), if quarter == 4 { " GB" } else { "" }))
    }
}

/// "0.##" formatting.
fn trim_number(v: f64) -> String {
    let s = format!("{v:.2}");
    let s = s.trim_end_matches('0').trim_end_matches('.');
    if s == "-0" { "0".into() } else { s.into() }
}

/// .NET's "0.0": halves go up (Rust's `{:.1}` would send 6.25 to 6.2), judged on the value's 15 digits.
fn tenths(v: f64) -> f64 {
    (v * 10.0 + 1e-9 * v.signum()).round() / 10.0
}

pub fn one(v: Option<f64>) -> String {
    v.map_or_else(|| "N/A".into(), |v| format!("{:.1}", tenths(v)))
}

/// Fmt.IntOr(value, measuring: true): a whole number, or N/A.
pub fn int_or(v: Option<f64>) -> String {
    v.filter(|v| v.is_finite()).map_or_else(|| "N/A".into(), |v| format!("{}", v.round_ties_even() as i64))
}

/// One GPU as the slab shows it (InstrumentReading).
#[derive(Clone, Debug, PartialEq, Default)]
pub struct Reading {
    pub index: u32,
    pub name: String,
    pub memory: MemoryScale,
    pub load: String,
    pub temperature: String,
    pub power: String,
    pub hot: bool,
    pub no_gauge: String,
    pub mapped: bool,
    pub current: bool,
    pub selection: String,
    pub dedicated: String,
    pub allocation_ratio: Option<f64>,
    pub filtered: bool,
    pub can_navigate: bool,
}

impl Reading {
    pub fn pair(&self) -> String {
        format!("{} / {} GB", one(self.memory.used), one(self.memory.total))
    }

    pub fn free(&self) -> String {
        match self.memory.free() {
            Some(f) if f > 0.0 && f < 0.05 => "<0.1".into(),
            f => one(f),
        }
    }

    pub fn free_label(&self) -> String {
        if self.memory.free().is_some() { format!("{} GB", self.free()) } else { self.free() }
    }

    /// From the snapshot: `selected` is the selected process, `filter` the process filter's adapter name.
    pub fn of(s: &crate::model::Snapshot, i: usize, hot: bool, selected: Option<u32>, filter: Option<&str>) -> Reading {
        let g = &s.gpus[i];
        let (nvml, wddm, _) = shell::signals(s);
        let available = |x: Signal| matches!(x, Signal::Live | Signal::Partial);
        let now = available(nvml);
        let to_gb = |b: Option<u64>, digits| b.map(|b| gb(b, digits));
        let memory = MemoryScale::new(if now { to_gb(g.mem_used, 2) } else { None }, if now { to_gb(g.mem_total, 1) } else { None });
        let short = crate::wddm::short_gpu_name(&g.name).unwrap_or_else(|| g.name.clone());
        let slots = crate::procview::slots(&s.procs);
        let named: Vec<_> = slots.iter().filter(|x| x.name.eq_ignore_ascii_case(&short) || x.name.eq_ignore_ascii_case(&g.name)).collect();
        let mapped = named.len() == 1;
        let active = available(wddm) && s.proc_note.is_none();
        let pid = if active { selected } else { None };
        let usage = if mapped {
            pid.and_then(|p| s.procs.iter().find(|r| r.pid == p)).and_then(|r| r.usages().find(|u| u.luid == named[0].luid).cloned())
        } else {
            None
        };
        let dedicated = usage.as_ref().and_then(|u| u.dedicated).map(|b| gb(b, 2));
        let amount = if !active {
            if available(wddm) { "갱신 대기".into() } else { wddm.name().into() }
        } else if !mapped {
            "매핑 미확인".into()
        } else if usage.is_none() {
            "—".into()
        } else {
            dedicated.map_or_else(|| "N/A".into(), |d| format!("{d:.2} GB"))
        };
        let missing = if !available(nvml) {
            nvml.name().to_string()
        } else if !now {
            "응답 없음".into()
        } else {
            "VRAM N/A".into()
        };
        let read = |v: Option<f64>| if now { int_or(v) } else { "N/A".into() };
        Reading {
            index: g.index,
            name: short.clone(),
            memory,
            load: read(g.util_pct.map(f64::from)),
            temperature: read(g.temp_c.map(f64::from)),
            power: read(g.power_w.map(f64::from)),
            hot: now && hot,
            no_gauge: missing,
            mapped,
            current: active,
            selection: pid.map_or_else(|| "선택 없음".into(), |p| format!("PID {p}")),
            dedicated: amount,
            allocation_ratio: dedicated.zip(memory.total).filter(|(d, t)| d <= t).map(|(d, t)| d / t),
            filtered: mapped && filter.is_some_and(|f| f.eq_ignore_ascii_case(&named[0].name)),
            can_navigate: now && mapped,
        }
    }
}

fn with(text: &str, suffix: &str) -> String {
    if text == "N/A" { text.into() } else { format!("{text}{suffix}") }
}

/// InstrumentLayout.Fit.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Layout {
    pub columns: usize,
    pub gap: f64,
    pub slab: f64,
    pub host: f64,
    pub inline: bool,
    pub folded: bool,
    pub single: bool,
    pub short: bool,
}

impl Layout {
    pub fn fit(width: f64, height: f64, count: usize, processes: bool) -> Layout {
        let columns = if count <= 1 {
            1
        } else if width >= 1520.0 {
            count.min(4)
        } else {
            2
        };
        let rows = count.div_ceil(columns).max(1);
        let small = height < 630.0;
        let folded = processes || (rows > 1 && height < 620.0);
        let single = count == 1 && width >= 865.0;
        let inline = !folded && rows > 1 && (height < 735.0 || width < 910.0);
        let gap = if rows > 1 || small { 5.0 } else { (width * 0.0085).round().clamp(7.0, 16.0) };
        let host = if small { 36.0 } else { (height * 0.057).round().clamp(42.0, 72.0) };
        let normal = ((height + 32.0) * 0.174 + width * 0.060).min(height * 0.27 - 30.0);
        let slab = if folded {
            if width < 960.0 { 54.0 } else { 61.0 }
        } else if inline {
            98.0
        } else if rows > 1 {
            162.0
        } else if single {
            ((height + 32.0) * 0.184).round().clamp(118.0, 185.0)
        } else if small {
            145.0
        } else {
            normal.round().clamp(174.0, 283.0)
        };
        Layout { columns, gap, slab, host, inline, folded, single, short: small }
    }

    /// The deck's height for `count` GPUs: at most two rows show (the rest scroll in IRON), plus the margin under it.
    pub fn deck_height(&self, count: usize) -> f64 {
        let rows = count.div_ceil(self.columns).clamp(1, 2) as f64;
        rows * self.slab + (rows - 1.0) * self.gap
    }

    pub fn deck_margin(&self) -> f64 {
        (self.host * 0.16).round().clamp(5.0, 12.0)
    }
}

/// One GPU slab (InstrumentDevice.Paint, window arrangement).
pub fn device(ink: &mut Ink, x0: f64, y0: f64, w: f64, h: f64, d: &Reading, l: &Layout) {
    ink.round_rect(x0, y0, w, h, 3.0, GRAPHITE);
    if w < 90.0 || d.name.is_empty() {
        return;
    }
    let pad = (w * if l.single { 0.016 } else { 0.032 }).clamp(11.0, 34.0);
    let inner = w - pad * 2.0;
    let signal = if l.folded || l.inline || l.short { 24.0 } else { (h * if l.single { 0.24 } else { 0.16 }).round().clamp(26.0, 46.0) };
    let bottom = h - signal;
    let at = |x: f64| x0 + x;
    let aty = |y: f64| y0 + y;
    allocation_strip(ink, at(pad), inner, aty(bottom), signal, d);
    if l.folded {
        compact(ink, at(pad), inner, aty(bottom / 2.0), true, d);
        return;
    }
    if l.inline {
        header(ink, at(pad), inner, aty(15.0), 16.0, d);
        gauge(ink, at(pad), aty(29.0), inner, 10.0, false, d);
        compact(ink, at(pad), inner, aty(56.0), false, d);
        return;
    }
    let single = l.single;
    let dense = l.short || (!single && h < 170.0);
    let head_width = if single { inner * 0.40 } else { inner };
    let title_size = (head_width * 0.047).clamp(17.0, if dense { 24.0 } else { 32.0 });
    let bar_top = if single {
        bottom * 0.475
    } else if dense {
        35.0
    } else {
        (h * 0.23).clamp(38.0, 66.0)
    };
    let bars = if single {
        (bottom * 0.22).max(15.0)
    } else if dense {
        13.0
    } else {
        (h * 0.112).clamp(18.0, 40.0)
    };
    header(ink, at(pad), head_width, aty(bar_top / 2.0), title_size, d);
    gauge(ink, at(pad), aty(bar_top), head_width, bars, true, d);
    let x = if single { pad + inner * 0.43 } else { pad };
    let top = if single { 0.0 } else { bar_top + bars + if dense { 21.0 } else { 25.0 } };
    let width = w - pad - x;
    let middle = (top + bottom) / 2.0;
    let divider = x + width * 0.38;
    let half = ((bottom - top) * 0.39).max(16.0);
    ink.fill(RULE, at(divider), aty(middle - half), 1.0, 2.0 * half);
    let stacked = width < 455.0 || l.columns >= 3;
    let mut large = (width * 0.112).clamp(if dense { 28.0 } else { 36.0 }, if dense { 43.0 } else { 68.0 });
    large = large.min((bottom - top) * if stacked { 0.67 } else { 0.85 });
    let small = (width * 0.022).clamp(11.5, 15.0);
    let max = divider - x - 6.0;
    let label = "VRAM 여유";
    if stacked {
        ink.value(&d.free(), "GB", large, BRIGHT, at(x), aty(middle - 8.0), max, false, 0.46);
        ink.text(label, UI, small, SECONDARY, at(x), aty(middle + large * 0.45), max, Align::Left);
    } else {
        let len = ink.value(&d.free(), "GB", large, BRIGHT, at(x), aty(middle), max - 73.0, false, 0.46);
        ink.text(label, UI, small, SECONDARY, at(x + len + 10.0), aty(middle), max - len - 10.0, Align::Left);
    }
    let mut metric = (width * 0.054).clamp(17.0, if dense { 25.0 } else { 34.0 });
    metric = metric.min((bottom - top) * 0.49);
    let measure = |ink: &mut Ink, title: &str, number: &str, unit: &str, color: COLORREF, edge: f64, space: f64| {
        let target = x + width * edge;
        let limit = width * space - 3.0;
        ink.text(title, UI, small, SECONDARY, at(target), aty(middle - metric * 0.53), limit, Align::Right);
        ink.value(number, unit, metric, color, at(target), aty(middle + small * 0.76), limit, true, 0.71);
    };
    measure(ink, "사용률", &d.load, "%", BRIGHT, 0.60, 0.22);
    measure(ink, if d.hot { "온도 주의" } else { "온도" }, &d.temperature, "°C", if d.hot { CAUTION } else { TEMPERATURE }, 0.79, 0.19);
    measure(ink, "전력", &d.power, "W", WARM, 1.0, 0.21);
    if d.filtered {
        ink.frame(ORANGE, x0 + 1.0, y0 + 1.0, w - 2.0, h - 2.0, 2.0);
    }
}

fn header(ink: &mut Ink, x: f64, width: f64, y: f64, size: f64, d: &Reading) {
    let small = (width * 0.023).clamp(10.5, 15.0);
    let prefix = ink.text(&format!("GPU {:02}", d.index), MONO, small, QUIET, x, y + 1.0, f64::INFINITY, Align::Left) + if width < 400.0 { 6.0 } else { 10.0 };
    let pair = if width < 380.0 { format!("NVML 사용 {}", d.pair().replace(" / ", "/")) } else { format!("NVML  사용 {}", d.pair()) };
    let taken = ink.text(&pair, MONO, (width * 0.025).clamp(11.0, 16.0), SECONDARY, x + width, y + 1.0, width * if width < 380.0 { 0.54 } else { 0.49 }, Align::Right);
    ink.text(&d.name, DISPLAY, size, BRIGHT, x + prefix, y, width - prefix - taken - 6.0, Align::Left);
}

fn gauge(ink: &mut Ink, x: f64, y: f64, width: f64, height: f64, ticks: bool, d: &Reading) {
    let scale = d.memory;
    if let Some(ratio) = scale.ratio() {
        ink.bar(x, y, width, height, ratio, 32, (width / 190.0).clamp(2.0, 5.0), ORANGE, TRACK);
    } else {
        ink.fill(RULE, x, y, width, height);
        let mut left = x;
        while left + height < x + width {
            ink.line(left, y + height, left + height, y, TRACK, 2.0);
            left += 12.0;
        }
        let note_h = height.max(14.0);
        let note_w = width.min(24.0 + d.no_gauge.chars().count() as f64 * (note_h - 2.0).clamp(11.0, 14.0));
        ink.fill(GRAPHITE, x + (width - note_w) / 2.0, y, note_w, note_h);
        ink.text(&d.no_gauge, UI, (note_h - 2.0).clamp(11.0, 14.0), CAUTION, x + width * 0.5, y + note_h / 2.0, note_w - 6.0, Align::Center);
    }
    if !ticks || scale.total.is_none() {
        return;
    }
    let top = y + height + 2.0;
    let size = (width * 0.022).clamp(10.5, 14.0);
    for i in 0..=16u32 {
        if i % 4 != 0 {
            ink.fill(RULE, x + width * i as f64 / 16.0, top, 1.0, 3.0);
            continue;
        }
        let (position, label) = scale.tick(i / 4);
        let left = x + position * (width - 1.0);
        ink.fill(QUIET, left, top, 1.0, 6.0);
        let lx = if i == 0 || i == 16 { left } else { left - size * label.chars().count() as f64 * 0.29 };
        ink.text(&label, MONO, size, QUIET, lx, top + size + 1.0, width * 0.23, if i == 16 { Align::Right } else { Align::Left });
    }
}

fn allocation_strip(ink: &mut Ink, x: f64, width: f64, top: f64, height: f64, d: &Reading) {
    ink.fill(RULE, x, top, width, 1.0);
    let size = (width * 0.023).clamp(11.0, 15.0);
    let y = top + height / 2.0;
    let mut left = x + ink.text("WDDM", MONO_BOLD, size, ALLOCATION, x, y, f64::INFINITY, Align::Left) + 7.0;
    left += ink.text(&d.selection, MONO, size, SECONDARY, left, y, f64::INFINITY, Align::Left) + 8.0;
    let mut right = x + width;
    let amount = if d.current && d.mapped { format!("전용 {}", d.dedicated) } else { d.dedicated.clone() };
    right -= ink.text(&amount, MONO_BOLD, size * 1.06, if d.current { ALLOCATION } else { QUIET }, right, y, right - left, Align::Right) + 9.0;
    if let Some(ratio) = d.allocation_ratio
        && right > left
    {
        let bh = if width < 385.0 { 4.0 } else { 7.0 };
        ink.bar(left, y - bh / 2.0, right - left, bh, ratio, if width < 385.0 { 1 } else { 16 }, 2.0, ALLOCATION, TRACK);
    }
}

fn compact(ink: &mut Ink, x: f64, width: f64, mid: f64, show_name: bool, d: &Reading) {
    let size = (width * 0.034).clamp(14.0, if show_name { 23.0 } else { 19.0 });
    let first = if show_name { 0.345 } else { 0.0 };
    if show_name {
        ink.text(&format!("{:02} {}", d.index, d.name), DISPLAY, size, BRIGHT, x, mid, width * first - 5.0, Align::Left);
    }
    let room = width * (1.0 - first);
    let x = x + width * first;
    let available = room * 0.36;
    let label_w = ink.text("여유", UI, (size * 0.84).clamp(11.0, 15.0), SECONDARY, x, mid, available * 0.38, Align::Left) + 4.0;
    ink.value(&d.free(), "GB", size * 1.13, BRIGHT, x + label_w, mid, available - label_w, false, 0.71);
    ink.text(&with(&d.load, "%"), DISPLAY, size, BRIGHT, x + room * 0.54, mid, room * 0.17, Align::Right);
    ink.text(&with(&d.temperature, "°C"), DISPLAY, size, if d.hot { CAUTION } else { TEMPERATURE }, x + room * 0.76, mid, room * 0.20, Align::Right);
    ink.text(&with(&d.power, "W"), DISPLAY, size, WARM, x + room, mid, room * 0.22, Align::Right);
}

/// The tray popup's arrangement of a slab (InstrumentDevice.Popup).
pub fn popup_device(ink: &mut Ink, x0: f64, y0: f64, w: f64, h: f64, d: &Reading) {
    ink.round_rect(x0, y0, w, h, 3.0, GRAPHITE);
    if w < 90.0 || d.name.is_empty() {
        return;
    }
    let pad = 13.0;
    let width = w - 2.0 * pad;
    let x = x0 + pad;
    let offset = ink.text(&format!("{:02}", d.index), MONO, 12.0, QUIET, x, y0 + h * 0.25, f64::INFINITY, Align::Left) + 9.0;
    let prefix = format!("여유 {}", d.free_label());
    let reserve = ink.text(&prefix, DISPLAY, 17.0, WARM, x + width, y0 + h * 0.25, width * 0.42, Align::Right);
    ink.text(&d.name, DISPLAY, 18.0, BRIGHT, x + offset, y0 + h * 0.25, width - offset - reserve - 8.0, Align::Left);
    gauge(ink, x, y0 + h * 0.47, width, if h >= 80.0 { 14.0 } else { 10.0 }, false, d);
    let mid = y0 + h * 0.81;
    ink.text(&format!("사용 {}", d.pair()), MONO, 12.0, SECONDARY, x, mid, width * 0.415, Align::Left);
    ink.text(&format!("GPU {}", with(&d.load, "%")), DISPLAY, 14.0, BRIGHT, x + width * 0.62, mid, width * 0.19, Align::Right);
    ink.text(&with(&d.temperature, "°C"), DISPLAY, 14.0, if d.hot { CAUTION } else { BRIGHT }, x + width * 0.8, mid, width * 0.16, Align::Right);
    ink.text(&with(&d.power, " W"), DISPLAY, 14.0, BRIGHT, x + width, mid, width * 0.18, Align::Right);
}

/// InstrumentFace.OnRender: a 1 DIP outline under the pointer.
pub fn hover(ink: &Ink, x: f64, y: f64, w: f64, h: f64, color: COLORREF) {
    if ink.over(x, y, w, h) {
        ink.frame(color, x + 0.5, y + 0.5, w - 1.0, h - 1.0, 1.0);
    }
}

/// The deck: the slabs in their grid (at most two rows), then the three hosts. Returns the height used.
#[allow(clippy::too_many_arguments)]
pub fn deck(ink: &mut Ink, x: f64, y: f64, width: f64, l: &Layout, readings: &[Reading], hosts: &[Host; 3], show_slabs: bool) -> f64 {
    let mut top = y;
    if show_slabs && !readings.is_empty() {
        let cols = l.columns.max(1);
        for (i, d) in readings.iter().enumerate() {
            let (row, col) = (i / cols, i % cols);
            if row >= 2 {
                break;
            }
            // Grid columns share the width; the gap is split as InstrumentPanel's margins do
            let cw = width / cols as f64;
            let left = x + col as f64 * cw + l.gap * col as f64 / cols as f64;
            let right_margin = l.gap * (cols - col - 1) as f64 / cols as f64;
            let sw = cw - l.gap * col as f64 / cols as f64 - right_margin;
            let sy = y + row as f64 * (l.slab + l.gap);
            device(ink, left, sy, sw, l.slab, d, l);
            if d.can_navigate {
                hover(ink, left, sy, sw, l.slab, ORANGE);
                ink.hit(left, sy, sw, l.slab, Hit::OpenGpu(d.index));
            }
            ink.tip(left, sy, sw, l.slab, Tip::Gpu(i));
        }
        top = y + l.deck_height(readings.len()) + l.deck_margin();
    }
    let hw = width / 3.0;
    for (i, h) in hosts.iter().enumerate() {
        host(ink, x + i as f64 * hw, top, hw, l.host, i, h);
        hover(ink, x + i as f64 * hw, top, hw, l.host, HOST_FILL);
        ink.tip(x + i as f64 * hw, top, hw, l.host, Tip::Host(i));
        ink.hit(x + i as f64 * hw, top, hw, l.host, if i == 1 && h.dimms { Hit::TrendThermal } else { Hit::Status });
    }
    top + l.host - y
}

/// What one host shows (InstrumentHost.Update).
#[derive(Clone, Debug, Default, PartialEq)]
pub struct Host {
    pub value: String,
    pub note: String,
    pub ratio: Option<f64>,
    /// RAM only: DIMM temperatures are there (the host then opens the temperature trend).
    pub dimms: bool,
}

const HOST_ICONS: [&str; 3] = [
    "M3,3H15V15H3Z M6,6H12V12H6Z M6,0V3 M12,0V3 M6,15V18 M12,15V18 M0,6H3 M0,12H3 M15,6H18 M15,12H18",
    "M1,4H17V13H1Z M4,7V10 M7,7V10 M10,7V10 M13,7V10 M5,13V16 M8,13V16 M11,13V16 M14,13V16",
    "M1,11L4,3H14L17,11V15H1Z M1,11H17 M4,13H6 M8,13H9",
];

/// One host (InstrumentHost.Paint).
pub fn host(ink: &mut Ink, x0: f64, y0: f64, w: f64, h: f64, index: usize, r: &Host) {
    let name = ["CPU", "RAM", "SSD"][index];
    let unit = ["%", "GB", "°C"][index];
    ink.fill(SHADE, x0, y0, w, h);
    ink.fill(EDGE, x0, y0, w, 1.0);
    ink.fill(EDGE, x0, y0 + h - 1.0, w, 1.0);
    if index != 0 {
        ink.fill(EDGE, x0, y0 + h * 0.19, 1.0, h * 0.62);
    }
    if r.value.is_empty() || w < 120.0 {
        return;
    }
    let pad = (0.04 * w).clamp(9.0, 20.0);
    let font = (0.032 * w).clamp(12.0, 17.0);
    let mut x = pad;
    let y = y0 + h * 0.5;
    if w >= 282.0 {
        ink.stroke_geometry(&Geometry::parse(HOST_ICONS[index]), x0 + pad, y - 9.0, 1.0, FORE, 1.4);
        x += 28.0;
    }
    x += ink.text(name, MONO_BOLD, font, FORE, x0 + x, y, f64::INFINITY, Align::Left) + 8.0;
    x += ink.value(&r.value, unit, (h * 0.63).min((w * 0.063).clamp(20.0, 34.0)), FORE, x0 + x, y, w * 0.41, false, 0.58) + 8.0;
    let rest = w - pad - x;
    let mut note = r.note.as_str();
    if index == 1
        && rest < 153.0
        && let Some(split) = note.find(" · ")
    {
        note = &note[split + " · ".len()..];
    }
    x += ink.text(note, UI, font * 0.93, MUTED, x0 + x, y, rest, Align::Left) + 12.0;
    if let Some(fraction) = r.ratio.filter(|f| (0.0..=1.0).contains(f))
        && w > 325.0
        && w - x - pad >= 48.0
    {
        let width = (0.24 * w).min(w - x - pad);
        ink.bar(x0 + w - width - pad, y - 4.0, width, 8.0, fraction, 16, 2.0, HOST_FILL, HOST_TRACK);
    }
}

/// The three hosts from the snapshot (InstrumentHost.Update with the Rust snapshot's fields).
pub fn hosts(s: &crate::model::Snapshot) -> [Host; 3] {
    // ShellViewModel.ApplyTiles: "온도 " + Fmt.Celsius + (" · " + Fmt.Int + " W", or " · 전력 N/A" with the PawnIO source)
    let cpu_sub = {
        let temp = s.cpu.tctl_c.map_or_else(|| "N/A".to_string(), |t| format!("{}°C", t.round()));
        let power = match s.cpu.package_power_w {
            Some(p) => format!(" · {} W", p.round()),
            None if s.sources.iter().any(|r| r.name == crate::pawnio::CPU_SOURCE) => " · 전력 N/A".to_string(),
            None => String::new(),
        };
        format!("온도 {temp}{power}")
    };
    let ram = MemoryScale::new(Some(gb(s.ram_used, 1)), Some(gb(s.ram_total, 0)));
    let total = ram.total.map_or_else(|| "N/A".into(), |t| format!("{} GB", t.round()));
    [
        Host { value: int_or(s.cpu_pct.map(f64::from)), note: cpu_sub, ratio: s.cpu_pct.map(|p| p as f64 / 100.0), dimms: false },
        Host {
            value: one(ram.used),
            note: format!("/ {total}{}", s.dimms.as_ref().map_or(String::new(), |d| format!(" · {}", d.summary()))),
            ratio: ram.ratio(),
            dimms: s.dimms.is_some(),
        },
        Host { value: int_or(s.storage.temp_c), note: format!("읽기 {}", s.storage.read_mbps.map_or_else(|| "N/A".into(), |m| format!("{} MB/s", m.round()))), ratio: None, dimms: false },
    ]
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn layout_fits_like_iron() {
        // 1100 × 820 DIP window (IRON's viewer size), body about 1072 × 700, two GPUs, overview
        let l = Layout::fit(1100.0, 820.0, 2, false);
        assert_eq!(l.columns, 2);
        assert!(!l.folded && !l.inline && !l.single && !l.short);
        assert_eq!(l.host, 47.0);
        let p = Layout::fit(1100.0, 820.0, 2, true);
        assert!(p.folded);
        assert_eq!(p.slab, 61.0);
        let one = Layout::fit(1300.0, 820.0, 1, false);
        assert!(one.single);
    }

    #[test]
    fn scale_ticks_and_free() {
        let m = MemoryScale::new(Some(10.8), Some(16.0));
        assert_eq!(m.tick(0), (0.0, "0".into()));
        assert_eq!(m.tick(2), (0.5, "8".into()));
        assert_eq!(m.tick(4), (1.0, "16 GB".into()));
        assert!(MemoryScale::new(Some(17.0), Some(16.0)).used.is_none(), "used over total is dropped");
        let r = Reading { memory: MemoryScale::new(Some(15.98), Some(16.0)), ..Default::default() };
        assert_eq!(r.free(), "<0.1");
        assert_eq!(r.pair(), "16.0 / 16.0 GB");
    }
}
