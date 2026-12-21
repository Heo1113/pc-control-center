//! Draws the whole window with GDI into a device context: header, one card per source (CPU, RAM, each NVIDIA GPU) with
//! its last minute, and the processes holding the most GPU memory. Colors are IRON's light theme (Theme/Final.xaml).

use crate::model::{bytes, engine_text, opt_bytes, opt_pct, used_of, History, Snapshot, HISTORY};
use std::collections::VecDeque;
use windows_sys::Win32::Foundation::{COLORREF, POINT, RECT};
use windows_sys::Win32::Graphics::Gdi::*;

const fn rgb(r: u8, g: u8, b: u8) -> COLORREF {
    r as u32 | (g as u32) << 8 | (b as u32) << 16
}

const BG: COLORREF = rgb(0xe4, 0xe3, 0xd9);
const PAPER: COLORREF = rgb(0xf2, 0xf1, 0xe9);
const SHADE: COLORREF = rgb(0xd1, 0xd1, 0xc5);
const FG: COLORREF = rgb(0x20, 0x25, 0x1f);
const INK: COLORREF = rgb(0xff, 0xf9, 0xeb);
const HEAD: COLORREF = rgb(0x23, 0x29, 0x23);
const MUTED: COLORREF = rgb(0x53, 0x59, 0x4f);
const RULE: COLORREF = rgb(0xa7, 0xac, 0x9f);
const ACCENT: COLORREF = rgb(0xef, 0x80, 0x3c);
const MARKER: COLORREF = rgb(0x99, 0x3b, 0x0a);
const HOT: COLORREF = rgb(0x9d, 0x25, 0x1b);
const G0: COLORREF = rgb(0xa4, 0x43, 0x0b);
const G1: COLORREF = rgb(0x31, 0x69, 0x57);
const G2: COLORREF = rgb(0x75, 0x53, 0x9a);

/// Fonts for one DPI; rebuilt when the window moves to a monitor with another DPI.
pub struct Fonts {
    pub dpi: u32,
    small: HFONT,
    normal: HFONT,
    bold: HFONT,
    big: HFONT,
}

impl Fonts {
    pub fn new(dpi: u32) -> Fonts {
        let make = |dip: i32, weight: i32| {
            let face: Vec<u16> = "Segoe UI".encode_utf16().chain(std::iter::once(0)).collect();
            // SAFETY: a NUL-terminated face name; the font is deleted in Drop.
            unsafe { CreateFontW(-(dip * dpi as i32 / 96), 0, 0, 0, weight, 0, 0, 0, DEFAULT_CHARSET as u32, 0, 0, CLEARTYPE_QUALITY as u32, 0, face.as_ptr()) }
        };
        Fonts { dpi, small: make(12, 400), normal: make(14, 400), bold: make(14, 600), big: make(30, 600) }
    }
}

impl Drop for Fonts {
    fn drop(&mut self) {
        for f in [self.small, self.normal, self.bold, self.big] {
            // SAFETY: fonts made in new() and not selected into any DC after a paint ends.
            unsafe { DeleteObject(f as HGDIOBJ) };
        }
    }
}

pub struct View<'a> {
    pub snap: &'a Snapshot,
    pub hist: &'a History,
    /// e.g. "1초 갱신" or "데모 데이터 · 1초 갱신"
    pub status: String,
}

struct Painter {
    hdc: HDC,
    s: f32,
}

impl Painter {
    fn px(&self, dip: f32) -> i32 {
        (dip * self.s).round() as i32
    }

    fn fill(&self, l: i32, t: i32, r: i32, b: i32, color: COLORREF) {
        // SAFETY: a brush made and deleted here, on the DC being painted.
        unsafe {
            let brush = CreateSolidBrush(color);
            FillRect(self.hdc, &RECT { left: l, top: t, right: r, bottom: b }, brush);
            DeleteObject(brush as HGDIOBJ);
        }
    }

    fn frame(&self, l: i32, t: i32, r: i32, b: i32, color: COLORREF) {
        self.fill(l, t, r, t + 1, color);
        self.fill(l, b - 1, r, b, color);
        self.fill(l, t, l + 1, b, color);
        self.fill(r - 1, t, r, b, color);
    }

    fn text(&self, font: HFONT, color: COLORREF, rect: RECT, s: &str, flags: DRAW_TEXT_FORMAT) {
        let mut w: Vec<u16> = s.encode_utf16().collect();
        let mut rc = rect;
        // SAFETY: the font is valid for this paint; the text length is passed explicitly.
        unsafe {
            let old = SelectObject(self.hdc, font as HGDIOBJ);
            SetTextColor(self.hdc, color);
            DrawTextW(self.hdc, w.as_mut_ptr(), w.len() as i32, &mut rc, flags | DT_SINGLELINE | DT_NOPREFIX | DT_END_ELLIPSIS);
            SelectObject(self.hdc, old);
        }
    }

    /// A 0–100 series as a line across the box, oldest at the left; gaps (None) break the line.
    fn line(&self, series: &VecDeque<Option<f32>>, area: RECT, color: COLORREF, width: i32) {
        let RECT { left: l, top: t, right: r, bottom: b } = area;
        if series.is_empty() || r <= l || b <= t {
            return;
        }
        let step = (r - l) as f32 / (HISTORY - 1) as f32;
        let start = HISTORY - series.len();
        // SAFETY: a pen made and deleted here; points are a local buffer.
        unsafe {
            let pen = CreatePen(PS_SOLID, width, color);
            let old = SelectObject(self.hdc, pen as HGDIOBJ);
            let mut run: Vec<POINT> = Vec::with_capacity(HISTORY);
            let flush = |run: &mut Vec<POINT>| {
                if run.len() > 1 {
                    Polyline(self.hdc, run.as_ptr(), run.len() as i32);
                } else if let Some(p) = run.first() {
                    Polyline(self.hdc, [*p, POINT { x: p.x + 1, y: p.y }].as_ptr(), 2);
                }
                run.clear();
            };
            for (i, v) in series.iter().enumerate() {
                match v {
                    Some(v) => run.push(POINT {
                        x: l + ((start + i) as f32 * step).round() as i32,
                        y: b - ((v.clamp(0.0, 100.0) / 100.0) * (b - t) as f32).round() as i32,
                    }),
                    None => flush(&mut run),
                }
            }
            flush(&mut run);
            SelectObject(self.hdc, old);
            DeleteObject(pen as HGDIOBJ);
        }
    }
}

struct Card<'a> {
    label: String,
    value: String,
    detail: String,
    bar: Option<f32>,
    lines: Vec<(&'a VecDeque<Option<f32>>, COLORREF)>,
    hot: bool,
}

const RIGHT: DRAW_TEXT_FORMAT = DT_RIGHT;

pub fn draw(hdc: HDC, width: i32, height: i32, fonts: &Fonts, view: &View) {
    let p = Painter { hdc, s: fonts.dpi as f32 / 96.0 };
    let snap = view.snap;
    // SAFETY: the DC is valid for this call.
    unsafe { SetBkMode(hdc, TRANSPARENT as i32) };
    p.fill(0, 0, width, height, BG);

    // header
    let head_h = p.px(40.0);
    p.fill(0, 0, width, head_h, HEAD);
    p.text(fonts.bold, INK, RECT { left: p.px(16.0), top: 0, right: width / 2, bottom: head_h }, "IRON", DT_VCENTER | DT_LEFT);
    p.text(fonts.small, SHADE, RECT { left: width / 3, top: 0, right: width - p.px(16.0), bottom: head_h }, &view.status, DT_VCENTER | RIGHT);

    // cards
    let mut cards = vec![
        Card {
            label: "CPU".into(),
            value: opt_pct(snap.cpu_pct),
            detail: if snap.commit_limit > 0 { format!("커밋 {}", used_of(snap.commit_used, snap.commit_limit)) } else { String::new() },
            bar: None,
            lines: vec![(&view.hist.cpu, G0)],
            hot: snap.cpu_pct.is_some_and(|v| v >= 90.0),
        },
        Card {
            label: "RAM".into(),
            value: if snap.ram_total > 0 { bytes(snap.ram_used) } else { "N/A".into() },
            detail: if snap.ram_total > 0 {
                format!("/ {} · {}", bytes(snap.ram_total), opt_pct(crate::model::percent(snap.ram_used, snap.ram_total)))
            } else {
                String::new()
            },
            bar: crate::model::percent(snap.ram_used, snap.ram_total),
            lines: vec![(&view.hist.ram, G2)],
            hot: crate::model::percent(snap.ram_used, snap.ram_total).is_some_and(|v| v >= 90.0),
        },
    ];
    for (i, g) in snap.gpus.iter().enumerate() {
        let mut detail = Vec::new();
        if let (Some(u), Some(t)) = (g.mem_used, g.mem_total) {
            detail.push(format!("VRAM {}", used_of(u, t)));
        }
        if let Some(t) = g.temp_c {
            detail.push(format!("{t}°C"));
        }
        if let Some(w) = g.power_w {
            detail.push(format!("{w:.0} W"));
        }
        let vram = match (g.mem_used, g.mem_total) {
            (Some(u), Some(t)) => crate::model::percent(u, t),
            _ => None,
        };
        let mut lines = Vec::new();
        if let Some(h) = view.hist.gpu_util.get(i) {
            lines.push((h, MARKER));
        }
        if let Some(h) = view.hist.gpu_mem.get(i) {
            lines.push((h, G1));
        }
        cards.push(Card {
            label: format!("GPU {} · {}", g.index, g.name),
            value: g.util_pct.map_or("N/A".into(), |v| format!("{v}%")),
            detail: detail.join(" · "),
            bar: vram,
            lines,
            hot: g.temp_c.is_some_and(|t| t >= 85) || vram.is_some_and(|v| v >= 95.0),
        });
    }

    let m = p.px(12.0);
    let gap = p.px(12.0);
    let card_w_min = p.px(250.0);
    let card_h = p.px(150.0);
    let n = cards.len() as i32;
    let cols = ((width - 2 * m + gap) / (card_w_min + gap)).clamp(1, n);
    let card_w = (width - 2 * m - (cols - 1) * gap) / cols;
    let top0 = head_h + m;
    for (i, c) in cards.iter().enumerate() {
        let (col, row) = (i as i32 % cols, i as i32 / cols);
        let l = m + col * (card_w + gap);
        let t = top0 + row * (card_h + gap);
        let (r, b) = (l + card_w, t + card_h);
        p.fill(l, t, r, b, PAPER);
        p.frame(l, t, r, b, if c.hot { HOT } else { RULE });
        let pad = p.px(12.0);
        p.text(fonts.small, MUTED, RECT { left: l + pad, top: t + p.px(8.0), right: r - pad, bottom: t + p.px(26.0) }, &c.label, DT_LEFT);
        p.text(fonts.big, if c.hot { HOT } else { FG }, RECT { left: l + pad, top: t + p.px(24.0), right: r - pad, bottom: t + p.px(66.0) }, &c.value, DT_LEFT);
        p.text(fonts.normal, FG, RECT { left: l + pad, top: t + p.px(66.0), right: r - pad, bottom: t + p.px(86.0) }, &c.detail, DT_LEFT);
        if let Some(v) = c.bar {
            let (bl, br, bt) = (l + pad, r - pad, t + p.px(90.0));
            p.fill(bl, bt, br, bt + p.px(6.0), SHADE);
            p.fill(bl, bt, bl + ((br - bl) as f32 * v.clamp(0.0, 100.0) / 100.0) as i32, bt + p.px(6.0), ACCENT);
        }
        let (cl, ct, cr, cb) = (l + pad, t + p.px(102.0), r - pad, b - p.px(10.0));
        p.fill(cl, cb, cr, cb + 1, SHADE);
        for (series, color) in &c.lines {
            p.line(series, RECT { left: cl, top: ct, right: cr, bottom: cb }, *color, p.px(1.5).max(1));
        }
    }
    let rows = (n + cols - 1) / cols;
    let mut y = top0 + rows * (card_h + gap) + p.px(4.0);

    // notes for sources that are missing
    if let Some(note) = &snap.nvml_note {
        p.text(fonts.small, MUTED, RECT { left: m, top: y, right: width - m, bottom: y + p.px(18.0) }, &format!("GPU: {note}"), DT_LEFT);
        y += p.px(20.0);
    }

    if let Some(note) = &snap.adapters_note {
        p.text(fonts.small, MUTED, RECT { left: m, top: y, right: width - m, bottom: y + p.px(18.0) }, &format!("GPU 이름: {note}"), DT_LEFT);
        y += p.px(20.0);
    }

    // processes by GPU memory, one row each on the adapter where they hold the most dedicated memory
    let (l, r) = (m, width - m);
    p.text(fonts.bold, FG, RECT { left: l, top: y, right: r, bottom: y + p.px(22.0) }, "GPU 메모리 상위 프로세스", DT_LEFT);
    p.text(fonts.small, MUTED, RECT { left: l + p.px(200.0), top: y, right: r, bottom: y + p.px(22.0) }, snap.proc_basis.unwrap_or(""), RIGHT);
    y += p.px(26.0);
    // columns from the right: engine, shared, dedicated, GPU, PID; the name takes the rest. A narrow window drops the
    // GPU column, then the PID column, so the name keeps at least NAME_MIN.
    const NAME_MIN: f32 = 150.0;
    let x_eng = r - p.px(12.0);
    let x_sh = x_eng - p.px(120.0);
    let x_ded = x_sh - p.px(84.0);
    let x_gpu = x_ded - p.px(84.0);
    let fits = |right: i32| right - (l + p.px(12.0)) >= p.px(NAME_MIN);
    let show_gpu = fits(x_gpu - p.px(150.0 + 64.0));
    let x_pid = if show_gpu { x_gpu - p.px(150.0) } else { x_gpu };
    let show_pid = fits(x_pid - p.px(64.0));
    let x_name = if show_pid { x_pid - p.px(64.0) } else { x_pid };
    p.fill(l, y, r, y + p.px(24.0), SHADE);
    let head = |left: i32, right: i32, s: &str, f: DRAW_TEXT_FORMAT| {
        p.text(fonts.small, FG, RECT { left, top: y, right, bottom: y + p.px(24.0) }, s, f | DT_VCENTER);
    };
    head(l + p.px(12.0), x_name, "프로세스", DT_LEFT);
    if show_pid {
        head(x_name, x_pid, "PID", RIGHT);
    }
    if show_gpu {
        head(x_pid + p.px(16.0), x_gpu, "GPU", DT_LEFT);
    }
    head(x_gpu, x_ded, "전용", RIGHT);
    head(x_ded, x_sh, "공유", RIGHT);
    head(x_sh, x_eng, "엔진", RIGHT);
    y += p.px(24.0);

    if let Some(note) = &snap.proc_note {
        p.text(fonts.normal, MUTED, RECT { left: l + p.px(12.0), top: y + p.px(6.0), right: r, bottom: y + p.px(30.0) }, note, DT_LEFT);
        return;
    }
    if snap.procs.is_empty() {
        p.text(fonts.normal, MUTED, RECT { left: l + p.px(12.0), top: y + p.px(6.0), right: r, bottom: y + p.px(30.0) }, "GPU 메모리를 쓰는 프로세스가 없습니다", DT_LEFT);
        return;
    }
    let row_h = p.px(26.0);
    let max = snap.procs.iter().filter_map(|x| x.shown.dedicated).max().unwrap_or(0).max(1);
    for (i, proc) in snap.procs.iter().enumerate() {
        if y + row_h > height - m {
            break;
        }
        p.fill(l, y, r, y + row_h, if i % 2 == 0 { PAPER } else { BG });
        let bar_r = x_name - p.px(8.0);
        let bar_w = ((bar_r - l - p.px(12.0)) as f64 * proc.shown.dedicated.unwrap_or(0) as f64 / max as f64) as i32;
        p.fill(l + p.px(12.0), y + row_h - p.px(5.0), l + p.px(12.0) + bar_w, y + row_h - p.px(2.0), ACCENT);
        let cell = |left: i32, right: i32, s: &str, f: DRAW_TEXT_FORMAT, color: COLORREF| {
            p.text(fonts.normal, color, RECT { left, top: y, right, bottom: y + row_h - p.px(3.0) }, s, f | DT_VCENTER);
        };
        let gpu = match proc.others.len() {
            0 => proc.shown.adapter.clone(),
            n => format!("{} +{n}", proc.shown.adapter),
        };
        cell(l + p.px(12.0), x_name - p.px(8.0), &proc.name, DT_LEFT, FG);
        if show_pid {
            cell(x_name, x_pid, &proc.pid.to_string(), RIGHT, FG);
        }
        if show_gpu {
            cell(x_pid + p.px(16.0), x_gpu, &gpu, DT_LEFT, if proc.shown.software { MUTED } else { FG });
        }
        cell(x_gpu, x_ded, &opt_bytes(proc.shown.dedicated), RIGHT, FG);
        cell(x_ded, x_sh, &opt_bytes(proc.shown.shared), RIGHT, FG);
        cell(x_sh, x_eng, &engine_text(proc.shown.util, proc.shown.engine), RIGHT, FG);
        y += row_h;
    }
}
