//! Every screen of the window and the tray popup, drawn with GDI. What is shown follows the WPF IRON's views
//! (Overview, Processes, Trends, Power, Devices, Settings, Tray); the layout is this port's own.

use crate::alerts::{pin_level, PinLevel, Status, StatusKind};
use crate::model::{bytes, engine_text, opt_bytes, opt_pct, percent, used_of, History, Snapshot};
use crate::paint::*;
use crate::procview::{self, Field, DEFAULT_SORT};
use crate::settings::Settings;
use crate::ui::{hourly_cost, tabs, Hit, SettingAction, Tab, Target, Ui};
use windows_sys::Win32::Foundation::{COLORREF, RECT};
use windows_sys::Win32::Graphics::Gdi::HDC;

pub struct View<'a> {
    pub snap: &'a Snapshot,
    pub hist: &'a History,
    pub ui: &'a Ui,
    pub settings: &'a Settings,
    pub status: Status,
    pub gpu_hot: Vec<bool>,
    pub pin_alert: bool,
    pub pin_over: usize,
    /// "1초 갱신" and the like, or "스크린샷".
    pub refresh: String,
    pub settings_path: String,
    pub notes: &'a [String],
}

/// What the window needs back from a paint.
#[derive(Default)]
pub struct Frame {
    pub targets: Vec<Target>,
    /// Where the search box goes (processes tab only).
    pub search: Option<RECT>,
    /// The table's PIDs in order, and how many rows fit.
    pub table_pids: Vec<u32>,
    pub visible_rows: usize,
}

fn gpu_label(i: u32, name: &str) -> String {
    format!("GPU {i:02} · {}", crate::wddm::short_gpu_name(name).unwrap_or_else(|| name.to_string()))
}

fn fmt1(v: Option<f64>, unit: &str) -> String {
    v.map_or_else(|| "N/A".into(), |v| format!("{v:.1}{unit}"))
}

fn fmt0(v: Option<f64>, unit: &str) -> String {
    v.map_or_else(|| "N/A".into(), |v| format!("{v:.0}{unit}"))
}

pub fn draw(hdc: HDC, width: i32, height: i32, fonts: &Fonts, v: &View) -> Frame {
    let mut c = Canvas::new(hdc, fonts);
    c.fill(rect(0, 0, width, height), BG);
    let mut frame = Frame::default();
    let top = header(&mut c, width, v);
    let body = rect(c.px(12.0), top + c.px(12.0), width - c.px(12.0), height - c.px(12.0));
    match v.ui.tab {
        Tab::Overview => overview(&mut c, body, v),
        Tab::Processes => processes(&mut c, body, v, &mut frame),
        Tab::Trends => trends(&mut c, body, v),
        Tab::Power => power(&mut c, body, v),
        Tab::Devices => devices(&mut c, body, v),
        Tab::Settings => settings(&mut c, body, v),
    }
    frame.targets = std::mem::take(&mut c.targets);
    frame
}

fn header(c: &mut Canvas, width: i32, v: &View) -> i32 {
    let h = c.px(46.0);
    c.fill(rect(0, 0, width, h), HEAD);
    let x0 = c.px(16.0);
    c.text(c.fonts.bold, INK, rect(x0, 0, x0 + c.px(60.0), h - c.px(12.0)), "IRON", LEFT);
    // tabs: full labels when they fit beside the buttons and a status dot; else short labels after a
    // narrower brand block, so a narrow window never draws tabs over the buttons
    let tabs = tabs(v.settings.show_external_devices);
    let room = width - c.px(12.0) - 2 * c.px(30.0) - c.px(14.0) - c.px(22.0);
    let fits = |label: fn(Tab) -> &'static str, pad: f32| {
        tabs.iter().map(|&t| c.width(c.fonts.normal, label(t)) + c.px(pad) + c.px(4.0)).sum::<i32>()
    };
    let wide = x0 + c.px(170.0) + fits(Tab::label, 24.0) <= room;
    let brand = if wide { c.px(170.0) } else { c.px(64.0) };
    let (label, pad): (fn(Tab) -> &'static str, f32) = if wide { (Tab::label, 24.0) } else { (Tab::short, 14.0) };
    let sub = if v.snap.mock { "모의 데이터" } else if wide { "HARDWARE INSTRUMENTS" } else { "" };
    c.text(c.fonts.small, SHADE, rect(x0, c.px(22.0), x0 + brand, h), sub, LEFT);
    let mut x = x0 + brand;
    for t in tabs {
        let w = c.width(c.fonts.normal, label(t)) + c.px(pad);
        let r = rect(x, c.px(8.0), x + w, h - c.px(8.0));
        let active = v.ui.tab == t;
        if active {
            c.fill(r, HEAD2);
            c.fill(rect(r.left, r.bottom - c.px(2.0), r.right, r.bottom), ACCENT);
        }
        c.text(c.fonts.normal, if active { INK } else { SHADE }, r, label(t), CENTER);
        c.hit(r, Hit::Tab(t));
        x += w + c.px(4.0);
    }
    // right: hide, layout, status
    let bw = c.px(30.0);
    let mut r = width - c.px(12.0);
    let hide = rect(r - bw, c.px(9.0), r, h - c.px(9.0));
    c.text(c.fonts.bold, SHADE, hide, "—", CENTER);
    c.hit(hide, Hit::HideToTray);
    r -= bw + c.px(4.0);
    let lay = rect(r - bw, c.px(9.0), r, h - c.px(9.0));
    c.text(c.fonts.bold, SHADE, lay, "▭", CENTER);
    c.hit(lay, Hit::LayoutCycle);
    r -= bw + c.px(10.0);
    let mut text = format!("{} · {}", v.status.text, v.refresh);
    if r - c.width(c.fonts.small, &text) - c.px(22.0) < x {
        text = v.status.short.to_string(); // a narrow window: the short form keeps the tabs readable
    }
    let tw = c.width(c.fonts.small, &text);
    let sr = rect((r - tw - c.px(22.0)).max(x), 0, r, h);
    let color = match v.status.kind {
        StatusKind::Online => rgb(0x6f, 0xc2, 0x8b),
        StatusKind::Alert => rgb(0xff, 0x6b, 0x5a),
        StatusKind::Disconnected => RULE,
        StatusKind::Loading => ACCENT,
    };
    c.dot(sr.left + c.px(6.0), h / 2, c.px(4.0), color);
    c.text(c.fonts.small, INK, rect(sr.left + c.px(18.0), 0, r, h), &text, LEFT);
    c.hit(sr, Hit::Status);
    h
}

fn empty(c: &Canvas, r: RECT, text: &str) {
    c.text(c.fonts.normal, MUTED, rect(r.left + c.px(12.0), r.top, r.right, r.top + c.px(28.0)), text, LEFT);
}

// ---- 01 계측 ----

fn overview(c: &mut Canvas, body: RECT, v: &View) {
    let s = v.snap;
    let gap = c.px(12.0);
    let mut y = body.top;
    if let Some(note) = &s.nvml_note {
        c.text(c.fonts.small, MUTED, rect(body.left, y, body.right, y + c.px(18.0)), &format!("GPU: {note}"), LEFT);
        y += c.px(22.0);
    }
    // GPU cards
    if !s.gpus.is_empty() {
        let n = s.gpus.len() as i32;
        let cols = ((body.right - body.left + gap) / (c.px(300.0) + gap)).clamp(1, n);
        let w = (body.right - body.left - (cols - 1) * gap) / cols;
        let h = c.px(196.0);
        for i in 0..s.gpus.len() {
            let (col, row) = (i as i32 % cols, i as i32 / cols);
            let r = rect(body.left + col * (w + gap), y + row * (h + gap), body.left + col * (w + gap) + w, y + row * (h + gap) + h);
            gpu_card(c, r, v, i);
        }
        y += ((n + cols - 1) / cols) * (h + gap);
    }
    // system tiles
    let th = c.px(124.0);
    let tw = (body.right - body.left - 2 * gap) / 3;
    let ram_pct = percent(s.ram_used, s.ram_total);
    let dimm = s.dimms.as_ref().and_then(|d| d.temps_c.iter().copied().reduce(f64::max));
    let tiles: [(String, String, String, Option<f64>, bool); 3] = [
        (
            format!("CPU{}", s.cpu_name.as_ref().map(|n| format!(" · {n}")).unwrap_or_default()),
            opt_pct(s.cpu_pct),
            format!("Tctl {} · 패키지 {}", fmt1(s.cpu.tctl_c, "°C"), fmt0(s.cpu.package_power_w, " W")),
            s.cpu_pct.map(|v| v as f64 / 100.0),
            s.cpu_pct.is_some_and(|v| v >= 90.0),
        ),
        (
            "RAM".into(),
            if s.ram_total > 0 { bytes(s.ram_used) } else { "N/A".into() },
            format!(
                "/ {} · {}{}",
                if s.ram_total > 0 { bytes(s.ram_total) } else { "N/A".into() },
                opt_pct(ram_pct),
                dimm.map(|t| format!(" · DIMM 최고 {t:.1}°C")).unwrap_or_default()
            ),
            ram_pct.map(|v| v as f64 / 100.0),
            ram_pct.is_some_and(|v| v >= 90.0),
        ),
        (
            "SSD".into(),
            fmt1(s.storage.temp_c, "°C"),
            format!("읽기 {} · {}", fmt1(s.storage.read_mbps, " MB/s"), s.storage.temp_source.clone().unwrap_or_else(|| "온도 출처 없음".into())),
            None,
            false,
        ),
    ];
    for (i, (label, value, detail, bar, hot)) in tiles.iter().enumerate() {
        let l = body.left + i as i32 * (tw + gap);
        let r = rect(l, y, l + tw, y + th);
        c.card(r, *hot);
        let pad = c.px(12.0);
        c.text(c.fonts.small, MUTED, rect(r.left + pad, r.top + c.px(6.0), r.right - pad, r.top + c.px(24.0)), label, LEFT);
        c.text(c.fonts.big, if *hot { HOT } else { FG }, rect(r.left + pad, r.top + c.px(24.0), r.right - pad, r.top + c.px(60.0)), value, LEFT);
        c.text(c.fonts.small, FG, rect(r.left + pad, r.top + c.px(62.0), r.right - pad, r.top + c.px(80.0)), detail, LEFT);
        if bar.is_some() {
            c.bar(rect(r.left + pad, r.top + c.px(86.0), r.right - pad, r.top + c.px(92.0)), *bar, ACCENT);
        }
        let series = match i {
            0 => &v.hist.cpu,
            1 => &v.hist.ram,
            _ => &v.hist.cpu_temp,
        };
        if i < 2 {
            c.line(series, rect(r.left + pad, r.top + c.px(96.0), r.right - pad, r.bottom - c.px(8.0)), 0.0, 100.0, SERIES[2 + i], c.px(1.4).max(1));
        }
    }
    y += th + gap;
    // VRAM processes
    let r = rect(body.left, y, body.right, body.bottom);
    if r.bottom - r.top < c.px(80.0) {
        return;
    }
    c.card(r, false);
    let pad = c.px(12.0);
    c.text(c.fonts.bold, FG, rect(r.left + pad, r.top + c.px(6.0), r.right - pad, r.top + c.px(30.0)), "VRAM 점유 프로세스", LEFT);
    let all = rect(r.right - pad - c.px(90.0), r.top + c.px(6.0), r.right - pad, r.top + c.px(30.0));
    c.text(c.fonts.small, MARKER, all, "전체 보기 →", RIGHT);
    c.hit(all, Hit::OpenProcesses);
    let t = procview::table(&s.procs, None, "", v.settings.show_software_adapter, DEFAULT_SORT);
    let area = rect(r.left + pad, r.top + c.px(34.0), r.right - pad, r.bottom - c.px(6.0));
    if let Some(note) = &s.proc_note {
        empty(c, area, note);
        return;
    }
    if t.rows.is_empty() {
        empty(c, area, if s.procs.is_empty() && !v.ui.detail_open { "측정값 없음" } else { "GPU 메모리를 쓰는 프로세스가 없습니다" });
        return;
    }
    let row_h = c.px(24.0);
    let max = t.rows.iter().filter_map(|x| x.shown.dedicated).max().unwrap_or(1).max(1);
    let mut yy = area.top;
    for p in &t.rows {
        if yy + row_h > area.bottom {
            break;
        }
        let x_eng = area.right;
        let x_sh = x_eng - c.px(110.0);
        let x_ded = x_sh - c.px(80.0);
        let x_gpu = x_ded - c.px(84.0);
        let name_r = x_gpu - c.px(130.0);
        c.text(c.fonts.normal, FG, rect(area.left, yy, name_r - c.px(8.0), yy + row_h - c.px(4.0)), &crate::procview::display_name(p), LEFT);
        let bw = ((name_r - c.px(8.0) - area.left) as f64 * p.shown.dedicated.unwrap_or(0) as f64 / max as f64) as i32;
        c.fill(rect(area.left, yy + row_h - c.px(4.0), area.left + bw, yy + row_h - c.px(2.0)), ACCENT);
        c.text(c.fonts.small, MUTED, rect(name_r, yy, x_gpu, yy + row_h), &p.shown.adapter, LEFT);
        c.text(c.fonts.normal, FG, rect(x_gpu, yy, x_ded, yy + row_h), &opt_bytes(p.shown.dedicated), RIGHT);
        c.text(c.fonts.normal, MUTED, rect(x_ded, yy, x_sh, yy + row_h), &opt_bytes(p.shown.shared), RIGHT);
        c.text(c.fonts.normal, FG, rect(x_sh, yy, x_eng, yy + row_h), &engine_text(p.shown.util, p.shown.engine), RIGHT);
        c.hit(rect(area.left, yy, area.right, yy + row_h), Hit::OpenProcess(p.pid, 0));
        yy += row_h;
    }
}

fn gpu_card(c: &mut Canvas, r: RECT, v: &View, i: usize) {
    let g = &v.snap.gpus[i];
    let hot = v.gpu_hot.get(i).copied().unwrap_or(false);
    c.card(r, hot);
    let pad = c.px(12.0);
    let x0 = r.left + pad;
    let x1 = r.right - pad;
    c.text(c.fonts.small, MUTED, rect(x0, r.top + c.px(6.0), x1, r.top + c.px(24.0)), &gpu_label(g.index, &g.name), LEFT);
    c.text(c.fonts.small, MUTED, rect(x0, r.top + c.px(6.0), x1, r.top + c.px(24.0)), &g.clock_mhz.map(|m| format!("{m} MHz")).unwrap_or_default(), RIGHT);
    c.text(c.fonts.huge, FG, rect(x0, r.top + c.px(22.0), x0 + c.px(130.0), r.top + c.px(72.0)), &g.util_pct.map_or("N/A".into(), |u| format!("{u}%")), LEFT);
    c.text(c.fonts.small, MUTED, rect(x0 + c.px(130.0), r.top + c.px(30.0), x1, r.top + c.px(46.0)), "사용률", LEFT);
    let temp = g.temp_c.map_or("N/A".into(), |t| format!("{t}°C"));
    c.text(c.fonts.big, if hot { HOT } else { FG }, rect(x0 + c.px(130.0), r.top + c.px(40.0), x1, r.top + c.px(72.0)), &temp, LEFT);
    // power
    let mut y = r.top + c.px(80.0);
    let lw = c.px(46.0);
    let power = match (g.power_w, g.power_limit_w) {
        (Some(p), Some(l)) => format!("{p:.0} / {l:.0} W"),
        (Some(p), None) => format!("{p:.0} W"),
        _ => "N/A".into(),
    };
    c.text(c.fonts.small, MUTED, rect(x0, y, x0 + lw, y + c.px(18.0)), "전력", LEFT);
    c.text(c.fonts.small, FG, rect(x0, y, x1, y + c.px(18.0)), &power, RIGHT);
    let share = match (g.power_w, g.power_limit_w) {
        (Some(p), Some(l)) if l > 0.0 => Some((p / l) as f64),
        _ => None,
    };
    c.bar(rect(x0, y + c.px(19.0), x1, y + c.px(24.0)), share, MARKER);
    y += c.px(30.0);
    let vram = match (g.mem_used, g.mem_total) {
        (Some(u), Some(t)) => format!("{} · 여유 {}", used_of(u, t), bytes(t.saturating_sub(u))),
        _ => "N/A".into(),
    };
    c.text(c.fonts.small, MUTED, rect(x0, y, x0 + lw, y + c.px(18.0)), "VRAM", LEFT);
    c.text(c.fonts.small, FG, rect(x0, y, x1, y + c.px(18.0)), &vram, RIGHT);
    let vshare = match (g.mem_used, g.mem_total) {
        (Some(u), Some(t)) if t > 0 => Some(u as f64 / t as f64),
        _ => None,
    };
    c.bar(rect(x0, y + c.px(19.0), x1, y + c.px(24.0)), vshare, ACCENT);
    y += c.px(30.0);
    if let Some(h) = v.hist.gpu.get(i) {
        let area = rect(x0, y, x1, r.bottom - c.px(8.0));
        c.fill(rect(area.left, area.bottom, area.right, area.bottom + 1), SHADE);
        c.line(&h.util, area, 0.0, 100.0, MARKER, c.px(1.4).max(1));
        c.line(&h.vram_pct, area, 0.0, 100.0, OK, c.px(1.4).max(1));
    }
}

// ---- 02 프로세스 ----

fn processes(c: &mut Canvas, body: RECT, v: &View, frame: &mut Frame) {
    let s = v.snap;
    let ui = v.ui;
    let pad = c.px(12.0);
    // toolbar: search, filter chips, count
    let bar_h = c.px(30.0);
    let search = rect(body.left, body.top, body.left + c.px(260.0), body.top + bar_h);
    c.fill(search, PAPER);
    c.frame(search, RULE);
    frame.search = Some(rect(search.left + c.px(8.0), search.top + c.px(6.0), search.right - c.px(28.0), search.bottom - c.px(5.0)));
    if !ui.search.is_empty() {
        let x = rect(search.right - c.px(26.0), search.top, search.right, search.bottom);
        c.text(c.fonts.bold, MUTED, x, "×", CENTER);
        c.hit(x, Hit::ClearSearch);
    }
    let slots = procview::slots(&s.procs);
    let mut x = search.right + c.px(12.0);
    if !slots.is_empty() {
        let w = c.width(c.fonts.small, "전체") + c.px(20.0);
        c.button(rect(x, body.top + c.px(3.0), x + w, body.top + bar_h - c.px(3.0)), "전체", Hit::Filter(None), ui.filter.is_none());
        x += w + c.px(6.0);
        for sl in &slots {
            let w = c.width(c.fonts.small, &sl.name) + c.px(20.0);
            c.button(rect(x, body.top + c.px(3.0), x + w, body.top + bar_h - c.px(3.0)), &sl.name, Hit::Filter(Some(sl.luid)), ui.filter == Some(sl.luid));
            x += w + c.px(6.0);
        }
    }
    let t = procview::table(&s.procs, ui.filter, &ui.search, v.settings.show_software_adapter, ui.sort);
    c.text(c.fonts.small, MUTED, rect(x + c.px(6.0), body.top, body.right, body.top + bar_h), &t.count_text(), RIGHT);
    let top = body.top + bar_h + c.px(10.0);
    // the detail beside the table on a wide window, under it on a narrow one
    let wide = body.right - body.left >= c.px(980.0);
    let detail_open = ui.detail_open && ui.selected.is_some();
    let (table_r, detail_r) = if !detail_open {
        (rect(body.left, top, body.right, body.bottom), None)
    } else if wide {
        let dw = c.px(340.0);
        (rect(body.left, top, body.right - dw - c.px(12.0), body.bottom), Some(rect(body.right - dw, top, body.right, body.bottom)))
    } else {
        let dh = c.px(230.0).min((body.bottom - top) / 2);
        (rect(body.left, top, body.right, body.bottom - dh - c.px(12.0)), Some(rect(body.left, body.bottom - dh, body.right, body.bottom)))
    };
    let (pids, visible) = process_table(c, table_r, v, &t.rows);
    frame.table_pids = pids;
    frame.visible_rows = visible;
    if let (Some(r), Some(pid)) = (detail_r, ui.selected) {
        detail(c, r, v, t.rows.iter().find(|p| p.pid == pid).or_else(|| s.procs.iter().find(|p| p.pid == pid)), pid);
    }
    let _ = pad;
}

fn process_table(c: &mut Canvas, r: RECT, v: &View, rows: &[crate::wddm::ProcessRow]) -> (Vec<u32>, usize) {
    let ui = v.ui;
    let s = v.snap;
    c.card(r, false);
    let l = r.left + 1;
    let rr = r.right - 1;
    let head_h = c.px(26.0);
    // columns from the right; a narrow table drops GPU, then PID
    let x_eng = rr - c.px(12.0);
    let x_sh = x_eng - c.px(116.0);
    let x_ded = x_sh - c.px(84.0);
    let x_gpu = x_ded - c.px(90.0);
    let fits = |right: i32| right - (l + c.px(12.0)) >= c.px(150.0);
    let show_gpu = fits(x_gpu - c.px(140.0 + 64.0));
    let x_pid = if show_gpu { x_gpu - c.px(140.0) } else { x_gpu };
    let show_pid = fits(x_pid - c.px(64.0));
    let x_name = if show_pid { x_pid - c.px(64.0) } else { x_pid };
    c.fill(rect(l, r.top + 1, rr, r.top + head_h), SHADE);
    let head = |c: &mut Canvas, left: i32, right: i32, label: &str, f: Field, flags| {
        let arrow = if ui.sort.field == f { if ui.sort.ascending { " ↑" } else { " ↓" } } else { "" };
        let hr = rect(left, r.top + 1, right, r.top + head_h);
        c.text(c.fonts.small, FG, hr, &format!("{label}{arrow}"), flags);
        c.hit(hr, Hit::Header(f));
    };
    head(c, l + c.px(12.0), x_name, "이름", Field::Name, LEFT);
    if show_pid {
        head(c, x_name, x_pid, "PID", Field::Pid, RIGHT);
    }
    if show_gpu {
        head(c, x_pid + c.px(16.0), x_gpu, "GPU", Field::Gpu, LEFT);
    }
    head(c, x_gpu, x_ded, "전용", Field::Dedicated, RIGHT);
    head(c, x_ded, x_sh, "공유", Field::Shared, RIGHT);
    head(c, x_sh, x_eng, "엔진", Field::Engine, RIGHT);
    let mut y = r.top + head_h;
    let row_h = c.px(26.0);
    let visible = ((r.bottom - 1 - y) / row_h).max(1) as usize;
    let pids: Vec<u32> = rows.iter().map(|p| p.pid).collect();
    let area = rect(l, y, rr, r.bottom - 1);
    if let Some(note) = &s.proc_note {
        empty(c, rect(area.left, area.top + c.px(6.0), area.right, area.bottom), note);
        return (pids, visible);
    }
    if rows.is_empty() {
        let text = if !ui.search.trim().is_empty() { "검색과 일치하는 프로세스가 없습니다" } else if s.procs.is_empty() { "측정값 없음" } else { "GPU 메모리를 쓰는 프로세스가 없습니다" };
        empty(c, rect(area.left, area.top + c.px(6.0), area.right, area.bottom), text);
        return (pids, visible);
    }
    let max = rows.iter().filter_map(|x| x.shown.dedicated).max().unwrap_or(1).max(1);
    for (i, p) in rows.iter().enumerate().skip(ui.scroll).take(visible) {
        let sel = ui.selected == Some(p.pid);
        c.fill(rect(l, y, rr, y + row_h), if sel { SELECT } else if i % 2 == 0 { PAPER } else { BG });
        let bar_r = x_name - c.px(8.0);
        let bw = ((bar_r - l - c.px(12.0)) as f64 * p.shown.dedicated.unwrap_or(0) as f64 / max as f64) as i32;
        c.fill(rect(l + c.px(12.0), y + row_h - c.px(5.0), l + c.px(12.0) + bw, y + row_h - c.px(2.0)), ACCENT);
        let cell = |c: &Canvas, left: i32, right: i32, text: &str, flags, color: COLORREF| {
            c.text(c.fonts.normal, color, rect(left, y, right, y + row_h - c.px(3.0)), text, flags);
        };
        // the identified program ("~" when inferred) and, in small muted text, the executable name
        let (name, detail) = match &p.identity {
            Some(i) => (format!("{}{}", i.cell_name(), if i.inferred() { "~" } else { "" }), i.cell_detail()),
            None => (p.name.clone(), None),
        };
        let (mut nl, nr) = (l + c.px(12.0), x_name - c.px(8.0));
        if let Some(i) = &p.identity {
            let size = c.px(16.0);
            let top = y + (row_h - c.px(3.0) - size) / 2;
            c.icon(rect(nl, top, nl + size, top + size), i.icon, &i.monogram());
            nl += size + c.px(6.0);
        }
        let w = c.width(c.fonts.normal, &name);
        match detail {
            Some(d) if nl + w + c.px(60.0) < nr => {
                cell(c, nl, nl + w, &name, LEFT, FG);
                c.text(c.fonts.small, MUTED, rect(nl + w + c.px(6.0), y, nr, y + row_h - c.px(3.0)), &d, LEFT);
            }
            _ => cell(c, nl, nr, &name, LEFT, FG),
        }
        if show_pid {
            cell(c, x_name, x_pid, &p.pid.to_string(), RIGHT, FG);
        }
        if show_gpu {
            let gpu = if p.others.is_empty() { p.shown.adapter.clone() } else { format!("{} +{}", p.shown.adapter, p.others.len()) };
            cell(c, x_pid + c.px(16.0), x_gpu, &gpu, LEFT, if p.shown.software { MUTED } else { FG });
        }
        cell(c, x_gpu, x_ded, &opt_bytes(p.shown.dedicated), RIGHT, FG);
        cell(c, x_ded, x_sh, &opt_bytes(p.shown.shared), RIGHT, MUTED);
        cell(c, x_sh, x_eng, &engine_text(p.shown.util, p.shown.engine), RIGHT, FG);
        c.hit(rect(l, y, rr, y + row_h), Hit::Row(p.pid));
        y += row_h;
    }
    if rows.len() > visible {
        let shown_to = (ui.scroll + visible).min(rows.len());
        c.text(c.fonts.small, MUTED, rect(l, r.bottom - c.px(20.0), rr - c.px(12.0), r.bottom - 1), &format!("{}–{} / {}", ui.scroll + 1, shown_to, rows.len()), RIGHT);
    }
    (pids, visible)
}

fn detail(c: &mut Canvas, r: RECT, v: &View, row: Option<&crate::wddm::ProcessRow>, pid: u32) {
    c.card(r, false);
    let pad = c.px(12.0);
    let x0 = r.left + pad;
    let x1 = r.right - pad;
    let close = rect(x1 - c.px(24.0), r.top + c.px(6.0), x1, r.top + c.px(30.0));
    c.text(c.fonts.bold, MUTED, close, "×", CENTER);
    c.hit(close, Hit::ToggleDetail);
    let Some(p) = row else {
        c.text(c.fonts.normal, MUTED, rect(x0, r.top + c.px(8.0), x1 - c.px(28.0), r.top + c.px(30.0)), &format!("PID {pid}: 지금은 GPU 메모리를 쓰지 않거나 종료되었습니다"), LEFT);
        return;
    };
    let title = p.identity.as_ref().map_or_else(|| p.name.clone(), |i| i.lines().swap_remove(0));
    c.text(c.fonts.bold, FG, rect(x0, r.top + c.px(8.0), x1 - c.px(28.0), r.top + c.px(30.0)), &title, LEFT);
    let mut y = r.top + c.px(32.0);
    match &p.identity {
        // IRON's tooltip: role, what a launcher runs, product, hosted items, basis, executable · PID, what could not be read
        Some(i) => {
            let lines = i.lines();
            let room = ((r.bottom - y - c.px(140.0)) / c.px(18.0)).clamp(2, 12) as usize;
            for line in lines.iter().skip(1).take(room) {
                let muted = line.starts_with("근거: ") || line.contains(" · PID ") || i.notes.contains(line);
                c.text(c.fonts.small, if muted { MUTED } else { FG }, rect(x0, y, x1, y + c.px(18.0)), line, LEFT);
                y += c.px(18.0);
            }
            y += c.px(2.0);
            if let Some(cmd) = i.command_line.as_deref().filter(|c| !c.is_empty()) {
                let h = c.para(c.fonts.small, FG, rect(x0, y, x1, y + c.px(48.0)), cmd);
                y += h.min(c.px(48.0)) + c.px(6.0);
            }
        }
        None => {
            c.text(c.fonts.small, MUTED, rect(x0, y, x1, y + c.px(18.0)), &format!("PID {}", p.pid), LEFT);
            y += c.px(20.0);
        }
    }
    // per adapter
    c.fill(rect(x0, y, x1, y + c.px(22.0)), SHADE);
    let (cg, cd, cs, ce) = (x0 + c.px(6.0), x1 - c.px(170.0), x1 - c.px(100.0), x1 - c.px(4.0));
    c.text(c.fonts.small, FG, rect(cg, y, cd, y + c.px(22.0)), "GPU", LEFT);
    c.text(c.fonts.small, FG, rect(cd - c.px(60.0), y, cd, y + c.px(22.0)), "전용", RIGHT);
    c.text(c.fonts.small, FG, rect(cd, y, cs, y + c.px(22.0)), "공유", RIGHT);
    c.text(c.fonts.small, FG, rect(cs, y, ce, y + c.px(22.0)), "엔진", RIGHT);
    y += c.px(24.0);
    for u in p.usages() {
        c.text(c.fonts.small, if u.software { MUTED } else { FG }, rect(cg, y, cd - c.px(64.0), y + c.px(20.0)), &u.adapter, LEFT);
        c.text(c.fonts.small, FG, rect(cd - c.px(64.0), y, cd, y + c.px(20.0)), &opt_bytes(u.dedicated), RIGHT);
        c.text(c.fonts.small, MUTED, rect(cd, y, cs, y + c.px(20.0)), &opt_bytes(u.shared), RIGHT);
        c.text(c.fonts.small, FG, rect(cs, y, ce, y + c.px(20.0)), &engine_text(u.util, u.engine), RIGHT);
        y += c.px(20.0);
    }
    y += c.px(8.0);
    // the last minute of dedicated memory
    if let Some(series) = v.hist.procs.get(&p.pid) {
        let hi = series.iter().flatten().copied().fold(0.5f32, f32::max) * 1.15;
        let area = rect(x0, y + c.px(18.0), x1, (r.bottom - c.px(34.0)).max(y + c.px(40.0)));
        c.text(c.fonts.small, MUTED, rect(x0, y, x1, y + c.px(16.0)), &format!("전용 GB · 최대 {:.2}", hi / 1.15), LEFT);
        c.fill(rect(area.left, area.bottom, area.right, area.bottom + 1), RULE);
        c.line(series, area, 0.0, hi, ACCENT, c.px(1.6).max(1));
        c.text(c.fonts.small, MUTED, rect(x0, area.bottom + c.px(2.0), x1, area.bottom + c.px(18.0)), "−60 s", LEFT);
        c.text(c.fonts.small, MUTED, rect(x0, area.bottom + c.px(2.0), x1, area.bottom + c.px(18.0)), "현재", RIGHT);
    }
    c.text(c.fonts.small, MUTED, rect(x0, r.bottom - c.px(20.0), x1, r.bottom - c.px(4.0)), "WDDM 공유량 ≠ 물리 RAM 점유량", LEFT);
}

// ---- 03 추세 분석 ----

fn trends(c: &mut Canvas, body: RECT, v: &View) {
    let h = v.hist;
    let s = v.snap;
    let name = |i: usize| s.gpus.get(i).map_or(format!("GPU {i:02}"), |g| format!("GPU {:02}", g.index));
    let gap = c.px(12.0);
    let w = (body.right - body.left - gap) / 2;
    let ht = (body.bottom - body.top - gap) / 2;
    let cell = |col: i32, row: i32| rect(body.left + col * (w + gap), body.top + row * (ht + gap), body.left + col * (w + gap) + w, body.top + row * (ht + gap) + ht);
    let mut load = vec![(&h.cpu, SERIES[2], "CPU".to_string())];
    let mut temp = vec![(&h.cpu_temp, SERIES[2], "CPU Tctl".to_string())];
    let mut vram = Vec::new();
    let mut power = vec![(&h.cpu_power, SERIES[2], "CPU 패키지".to_string())];
    for (i, g) in h.gpu.iter().enumerate() {
        let col = SERIES[if i < 2 { i } else { 3 + (i % 3) }];
        load.insert(i, (&g.util, col, name(i)));
        temp.insert(i, (&g.temp, col, name(i)));
        vram.push((&g.vram_pct, col, name(i)));
        power.insert(i, (&g.power, col, name(i)));
    }
    if s.wireview.is_some() {
        power.push((&h.wire_power, SERIES[4], "WireView".to_string()));
    }
    Chart { title: "부하 · 사용률".into(), unit: "%", lo: 0.0, hi: 100.0, series: load }.draw(c, cell(0, 0));
    Chart { title: "온도".into(), unit: "°", lo: 20.0, hi: 100.0, series: temp }.draw(c, cell(1, 0));
    Chart { title: "VRAM 사용 (NVML)".into(), unit: "%", lo: 0.0, hi: 100.0, series: vram }.draw(c, cell(0, 1));
    Chart { title: "전력".into(), unit: "W", lo: 0.0, hi: 100.0, series: power }.fit(100.0).draw(c, cell(1, 1));
}

// ---- 전력 · WireView ----

fn power(c: &mut Canvas, body: RECT, v: &View) {
    let s = v.snap;
    let gap = c.px(12.0);
    let pad = c.px(12.0);
    let left_w = (body.right - body.left - gap) / 2;
    let a = rect(body.left, body.top, body.left + left_w, body.top + c.px(230.0));
    c.card(a, false);
    c.text(c.fonts.bold, FG, rect(a.left + pad, a.top + c.px(6.0), a.right - pad, a.top + c.px(28.0)), "GPU 전력 합계 · 전기요금 (NVML 보드 합계)", LEFT);
    let total = s.gpu_power_total();
    c.text(c.fonts.huge, FG, rect(a.left + pad, a.top + c.px(30.0), a.right - pad, a.top + c.px(84.0)), &fmt0(total, " W"), LEFT);
    let cost = hourly_cost(total, v.settings.tariff_krw_per_kwh).unwrap_or_else(|| "단가 미설정".into());
    c.text(c.fonts.normal, MUTED, rect(a.left + pad, a.top + c.px(30.0), a.right - pad, a.top + c.px(84.0)), &format!("시간당 추정  {cost}"), RIGHT);
    let mut y = a.top + c.px(92.0);
    for g in &s.gpus {
        let share = match (g.power_w, g.power_limit_w) {
            (Some(p), Some(l)) if l > 0.0 => Some((p / l) as f64),
            _ => None,
        };
        let text = match (g.power_w, g.power_limit_w) {
            (Some(p), Some(l)) => format!("{p:.0} / {l:.0} W"),
            (Some(p), None) => format!("{p:.0} W"),
            _ => "N/A".into(),
        };
        c.text(c.fonts.small, FG, rect(a.left + pad, y, a.right - pad, y + c.px(18.0)), &gpu_label(g.index, &g.name), LEFT);
        c.text(c.fonts.small, FG, rect(a.left + pad, y, a.right - pad, y + c.px(18.0)), &text, RIGHT);
        c.bar(rect(a.left + pad, y + c.px(20.0), a.right - pad, y + c.px(26.0)), share, MARKER);
        y += c.px(34.0);
        if y > a.bottom - c.px(30.0) {
            break;
        }
    }
    if s.gpus.is_empty() {
        empty(c, rect(a.left, y, a.right, y + c.px(28.0)), "측정값 없음 — 센서 미연결 또는 초기화 중");
    }
    let h = v.hist;
    let mut series = vec![(&h.gpu_total_power, SERIES[0], "GPU 합계".to_string()), (&h.cpu_power, SERIES[2], "CPU 패키지".to_string())];
    if s.wireview.is_some() {
        series.push((&h.wire_power, SERIES[4], "WireView".to_string()));
    }
    Chart { title: "전력 추세".into(), unit: "W", lo: 0.0, hi: 100.0, series }.fit(100.0).draw(c, rect(body.left, a.bottom + gap, body.left + left_w, body.bottom));
    // WireView
    let b = rect(body.left + left_w + gap, body.top, body.right, body.bottom);
    c.card(b, v.pin_alert);
    c.text(c.fonts.bold, FG, rect(b.left + pad, b.top + c.px(6.0), b.right - pad, b.top + c.px(28.0)), "WireView 12V-2x6", LEFT);
    let Some(w) = &s.wireview else {
        empty(c, rect(b.left, b.top + c.px(36.0), b.right, b.top + c.px(64.0)), "측정값 없음 — HWiNFO에 WireView Pro II가 없습니다");
        c.para(c.fonts.small, MUTED, rect(b.left + pad, b.top + c.px(70.0), b.right - pad, b.bottom), "읽기 전용 / 기존 WireView2 유지 · IRON은 USB 포트를 직접 열지 않습니다.");
        return;
    };
    let x0 = b.left + pad;
    let x1 = b.right - pad;
    c.text(c.fonts.huge, FG, rect(x0, b.top + c.px(30.0), x1, b.top + c.px(84.0)), &fmt1(w.power_w, " W"), LEFT);
    c.text(c.fonts.small, MUTED, rect(x0, b.top + c.px(30.0), x1, b.top + c.px(50.0)), "커넥터 실측 전력", RIGHT);
    let mut y = b.top + c.px(90.0);
    let rows = [
        ("전압", fmt1(w.voltage_v.map(|v| (v * 100.0).round() / 100.0), " V")),
        ("커넥터 IN/OUT", format!("{} / {}", fmt1(w.connector_in_c, "°C"), fmt1(w.connector_out_c, "°C"))),
        ("팬 듀티 · 케이블 정격", format!("{} · {}", fmt0(w.fan_duty_pct, "%"), w.cable_rating_w.map_or("N/A".into(), |r| format!("{r} W")))),
    ];
    for (k, val) in rows {
        c.text(c.fonts.small, MUTED, rect(x0, y, x1, y + c.px(20.0)), k, LEFT);
        c.text(c.fonts.normal, FG, rect(x0, y, x1, y + c.px(20.0)), &val, RIGHT);
        y += c.px(22.0);
    }
    y += c.px(6.0);
    let limit = v.settings.pin_current_limit_a;
    c.text(c.fonts.bold, FG, rect(x0, y, x1, y + c.px(20.0)), "핀 전류 · 12V 6핀 (A)", LEFT);
    let led = if v.pin_alert { "핀 불균형 주의" } else if v.pin_over > 0 { "기준 초과 확인 중" } else { "정상" };
    c.text(c.fonts.small, if v.pin_alert { HOT } else { MUTED }, rect(x0, y, x1, y + c.px(20.0)), &format!("{led} · 기준 {limit:.1} A"), RIGHT);
    y += c.px(26.0);
    let active = w.pins_a.len() == 6;
    let full = (limit * 1.3).max(1.0);
    for i in 0..6 {
        let a = w.pins_a.get(i).copied();
        let level = a.map_or(PinLevel::Inactive, |a| pin_level(a, limit, active));
        let color = match level {
            PinLevel::Over => HOT,
            PinLevel::Approaching => ACCENT,
            PinLevel::Normal => OK,
            PinLevel::Inactive => RULE,
        };
        c.text(c.fonts.small, FG, rect(x0, y, x0 + c.px(30.0), y + c.px(18.0)), &format!("P{}", i + 1), LEFT);
        let br = rect(x0 + c.px(32.0), y + c.px(4.0), x1 - c.px(60.0), y + c.px(14.0));
        c.bar(br, a.map(|a| a / full), color);
        let lx = br.left + ((br.right - br.left) as f64 * (limit / full)) as i32;
        c.fill(rect(lx, br.top - c.px(2.0), lx + 1, br.bottom + c.px(2.0)), HOT);
        c.text(c.fonts.small, FG, rect(x1 - c.px(56.0), y, x1, y + c.px(18.0)), &a.map_or("—".into(), |a| format!("{a:.2}")), RIGHT);
        y += c.px(22.0);
    }
    y += c.px(8.0);
    c.para(c.fonts.small, MUTED, rect(x0, y, x1, b.bottom - c.px(6.0)),
        "기준 이상인 핀 막대는 바로 적색으로, '핀 불균형 주의'는 서로 다른 측정 3회 연속일 때만 켜집니다. 값이 끊기면 즉시 지워집니다. 읽기 전용 / 기존 WireView2 유지 · IRON은 USB 포트를 직접 열지 않습니다.");
}

// ---- 외부 장치 ----

fn devices(c: &mut Canvas, body: RECT, v: &View) {
    let s = v.snap;
    let gap = c.px(12.0);
    let pad = c.px(12.0);
    let w = (body.right - body.left - gap) / 2;
    let a = rect(body.left, body.top, body.left + w, body.top + c.px(300.0));
    c.card(a, false);
    c.text(c.fonts.bold, FG, rect(a.left + pad, a.top + c.px(6.0), a.right - pad, a.top + c.px(28.0)), "Antec FLUX PRO", LEFT);
    let mut y = a.top + c.px(36.0);
    let kv = |c: &Canvas, y: &mut i32, k: &str, val: &str, r: RECT| {
        c.text(c.fonts.small, MUTED, rect(r.left + pad, *y, r.right - pad, *y + c.px(20.0)), k, LEFT);
        c.text(c.fonts.normal, FG, rect(r.left + pad + c.px(110.0), *y, r.right - pad, *y + c.px(20.0)), val, RIGHT);
        *y += c.px(24.0);
    };
    match &s.flux {
        Some(f) => {
            kv(c, &mut y, "USB 장치", match f.device_present { Some(true) => "연결됨", Some(false) => "없음", None => "확인 안 함" }, a);
            kv(c, &mut y, "iUnity", if f.iunity_running { "실행 중 (송신 보류)" } else { "실행 안 함" }, a);
            kv(c, &mut y, "현재 상태", &f.state, a);
            kv(c, &mut y, "마지막 송신", f.last_sent.as_deref().unwrap_or("—"), a);
            let preview = format!("CPU {} · GPU 00 {}", fmt0(s.cpu.tctl_c, "°"), s.gpus.first().and_then(|g| g.temp_c).map_or("N/A".into(), |t| format!("{t}°")));
            kv(c, &mut y, "표시 미리보기", &preview, a);
        }
        None => empty(c, rect(a.left, y, a.right, y + c.px(28.0)), "확인하지 않았습니다"),
    }
    c.para(c.fonts.small, MUTED, rect(a.left + pad, a.bottom - c.px(48.0), a.right - pad, a.bottom - c.px(4.0)),
        "설정에서 케이스 온도 표시를 켤 수 있습니다. iUnity 실행 시에는 송신을 보류합니다.");
    let b = rect(body.left + w + gap, body.top, body.right, body.top + c.px(300.0));
    c.card(b, false);
    c.text(c.fonts.bold, FG, rect(b.left + pad, b.top + c.px(6.0), b.right - pad, b.top + c.px(28.0)), "Thermal Grizzly WireView Pro II", LEFT);
    let mut y = b.top + c.px(36.0);
    kv(c, &mut y, "종류", "전력 계측기 · 12V-2x6", b);
    kv(c, &mut y, "현재 상태", if s.wireview.is_some() { "HWiNFO에서 읽는 중" } else { "HWiNFO에 없음" }, b);
    kv(c, &mut y, "USB 연결", match s.wireview_usb { Some(true) => "감지됨", Some(false) => "감지되지 않음", None => "확인하지 않았습니다" }, b);
    kv(c, &mut y, "하드웨어 보호", "장치 펌웨어에서 독립 동작", b);
    c.para(c.fonts.small, MUTED, rect(b.left + pad, y + c.px(6.0), b.right - pad, b.bottom - c.px(4.0)),
        "공식 WireView2가 장치 기록과 보호를 계속 담당합니다. IRON은 HWiNFO에 표시된 값만 읽습니다.");
}

// ---- 설정 ----

fn settings(c: &mut Canvas, body: RECT, v: &View) {
    let st = v.settings;
    let gap = c.px(12.0);
    let pad = c.px(14.0);
    let w = (body.right - body.left - gap) / 2;
    let a = rect(body.left, body.top, body.left + w, body.bottom);
    c.card(a, false);
    let x0 = a.left + pad;
    let x1 = a.right - pad;
    let mut y = a.top + c.px(8.0);
    c.text(c.fonts.bold, FG, rect(x0, y, x1, y + c.px(24.0)), "01   일반", LEFT);
    y += c.px(28.0);
    y += c.checkbox(x0, y, x1, st.close_to_tray, "창 닫기(✕) 시 트레이로 숨기기", Hit::Setting(SettingAction::CloseToTray));
    y += c.checkbox(x0, y, x1, st.show_external_devices, "외부 장치 정보 표시 (전력 · 외부 장치 탭)", Hit::Setting(SettingAction::ShowExternal));
    y += c.checkbox(x0, y, x1, st.flux_enabled, "Antec FLUX PRO: 케이스에 CPU · GPU 00 온도 표시", Hit::Setting(SettingAction::Flux));
    c.text(c.fonts.small, MUTED, rect(x0 + c.px(24.0), y, x1, y + c.px(18.0)), "약 1초 간격 · iUnity 실행 시 송신 보류 · 외부 장치 정보 표시와 독립", LEFT);
    y += c.px(30.0);
    c.text(c.fonts.bold, FG, rect(x0, y, x1, y + c.px(24.0)), "02   표시 · 주의 기준", LEFT);
    y += c.px(30.0);
    let stepper = |c: &mut Canvas, y: &mut i32, label: &str, value: String, minus: SettingAction, plus: SettingAction, extra: Option<(&str, SettingAction)>| {
        c.text(c.fonts.normal, FG, rect(x0, *y, x1, *y + c.px(26.0)), label, LEFT);
        let mut x = x1;
        if let Some((t, act)) = extra {
            let bw = c.width(c.fonts.small, t) + c.px(18.0);
            c.button(rect(x - bw, *y + c.px(2.0), x, *y + c.px(24.0)), t, Hit::Setting(act), false);
            x -= bw + c.px(8.0);
        }
        let bw = c.px(26.0);
        c.button(rect(x - bw, *y + c.px(2.0), x, *y + c.px(24.0)), "+", Hit::Setting(plus), false);
        x -= bw;
        let vw = c.px(96.0);
        c.text(c.fonts.bold, FG, rect(x - vw, *y, x - c.px(6.0), *y + c.px(26.0)), &value, RIGHT);
        x -= vw;
        c.button(rect(x - bw, *y + c.px(2.0), x, *y + c.px(24.0)), "−", Hit::Setting(minus), false);
        *y += c.px(32.0);
    };
    stepper(c, &mut y, "GPU 온도 UI 주의 기준", format!("{:.0} °C", st.gpu_temperature_limit_c), SettingAction::GpuLimit(-1.0), SettingAction::GpuLimit(1.0), Some(("기본값 72°C", SettingAction::GpuLimitDefault)));
    stepper(c, &mut y, "WireView 핀 전류 UI 주의 기준", format!("{:.1} A", st.pin_current_limit_a), SettingAction::PinLimit(-0.1), SettingAction::PinLimit(0.1), Some(("기본값 7.0 A", SettingAction::PinLimitDefault)));
    stepper(c, &mut y, "전기요금 단가", st.tariff_krw_per_kwh.map_or("미설정".into(), |t| format!("{t:.0} ₩/kWh")), SettingAction::Tariff(-10.0), SettingAction::Tariff(10.0), Some(("단가 지우기", SettingAction::TariffClear)));
    stepper(c, &mut y, "화면 갱신 주기", format!("{:.0} ms", st.refresh_interval_ms), SettingAction::Refresh(-250.0), SettingAction::Refresh(250.0), None);
    y += c.checkbox(x0, y, x1, st.show_software_adapter, "소프트웨어 어댑터(Microsoft Basic Render 등) 프로세스도 표시", Hit::Setting(SettingAction::ShowSoftware));
    y += c.px(8.0);
    c.para(c.fonts.small, MUTED, rect(x0, y, x1, a.bottom - c.px(8.0)),
        "온도 기준 이상인 GPU를 화면에 강조합니다. 하드웨어 동작에는 영향을 주지 않습니다. 단가를 입력했을 때만 시간당 요금을 계산합니다(GPU 보드 전력 합계 기준 추정).");
    // diagnostics
    let b = rect(body.left + w + gap, body.top, body.right, body.bottom);
    c.card(b, false);
    let x0 = b.left + pad;
    let x1 = b.right - pad;
    let mut y = b.top + c.px(8.0);
    c.text(c.fonts.bold, FG, rect(x0, y, x1, y + c.px(24.0)), "03   진단 · 데이터 출처", LEFT);
    y += c.px(30.0);
    for src in &v.snap.sources {
        c.dot(x0 + c.px(5.0), y + c.px(10.0), c.px(4.0), if src.ok { OK } else { HOT });
        c.text(c.fonts.small, FG, rect(x0 + c.px(16.0), y, x0 + c.px(130.0), y + c.px(20.0)), src.name, LEFT);
        let h = c.para(c.fonts.small, MUTED, rect(x0 + c.px(130.0), y + c.px(3.0), x1, y + c.px(60.0)), &src.text);
        y += h.max(c.px(16.0)) + c.px(8.0);
    }
    y += c.px(6.0);
    c.text(c.fonts.small, MUTED, rect(x0, y, x1, y + c.px(18.0)), "설정 파일", LEFT);
    y += c.px(18.0);
    y += c.para(c.fonts.small, FG, rect(x0, y, x1, y + c.px(40.0)), &v.settings_path) + c.px(8.0);
    for n in v.notes {
        y += c.para(c.fonts.small, HOT, rect(x0, y, x1, y + c.px(60.0)), n) + c.px(6.0);
    }
    c.para(c.fonts.small, MUTED, rect(x0, (b.bottom - c.px(56.0)).max(y), x1, b.bottom - c.px(6.0)),
        "Ctrl + 숫자  탭 이동  ·  /  검색  ·  G  추세 분석  ·  T  트레이  ·  [ ] 0  GPU 필터  ·  Ctrl+0  기본 크기  ·  Esc  복귀");
}

// ---- tray popup ----

pub fn draw_popup(hdc: HDC, width: i32, height: i32, fonts: &Fonts, s: &Snapshot, settings: &Settings) -> Vec<Target> {
    let mut c = Canvas::new(hdc, fonts);
    c.fill(rect(0, 0, width, height), PAPER);
    c.frame(rect(0, 0, width, height), RULE);
    let pad = c.px(12.0);
    let x0 = pad;
    let x1 = width - pad;
    let hh = c.px(36.0);
    c.fill(rect(1, 1, width - 1, hh), HEAD);
    c.text(c.fonts.bold, INK, rect(x0, 0, x1, hh), if s.mock { "IRON · 모의" } else { "IRON" }, LEFT);
    let open = rect(x1 - c.px(70.0), c.px(6.0), x1, hh - c.px(6.0));
    c.text(c.fonts.small, INK, open, "열기  →", RIGHT);
    c.hit(open, Hit::OpenWindow);
    let trend = rect(x1 - c.px(150.0), c.px(6.0), x1 - c.px(80.0), hh - c.px(6.0));
    c.text(c.fonts.small, SHADE, trend, "추세 · G", RIGHT);
    c.hit(trend, Hit::OpenTrends);
    let mut y = hh + c.px(8.0);
    c.text(c.fonts.small, MUTED, rect(x0, y, x1, y + c.px(18.0)), "NVML · VRAM 사용량", LEFT);
    y += c.px(20.0);
    if s.gpus.is_empty() {
        c.text(c.fonts.normal, MUTED, rect(x0, y, x1, y + c.px(22.0)), s.nvml_note.as_deref().unwrap_or("NVIDIA GPU 없음"), LEFT);
        y += c.px(26.0);
    }
    for g in &s.gpus {
        let hot = g.temp_c.is_some_and(|t| f64::from(t) >= settings.gpu_temperature_limit_c);
        c.text(c.fonts.bold, FG, rect(x0, y, x1, y + c.px(20.0)), &gpu_label(g.index, &g.name), LEFT);
        let right = format!("{} · {}", g.util_pct.map_or("N/A".into(), |u| format!("{u}%")), g.temp_c.map_or("N/A".into(), |t| format!("{t}°C")));
        c.text(c.fonts.small, if hot { HOT } else { FG }, rect(x0, y, x1, y + c.px(20.0)), &right, RIGHT);
        y += c.px(22.0);
        let share = match (g.mem_used, g.mem_total) {
            (Some(u), Some(t)) if t > 0 => Some(u as f64 / t as f64),
            _ => None,
        };
        c.bar(rect(x0, y, x1, y + c.px(6.0)), share, ACCENT);
        y += c.px(8.0);
        let vram = match (g.mem_used, g.mem_total) {
            (Some(u), Some(t)) => format!("VRAM {} · 여유 {}", used_of(u, t), bytes(t.saturating_sub(u))),
            _ => "VRAM N/A".into(),
        };
        c.text(c.fonts.small, MUTED, rect(x0, y, x1, y + c.px(18.0)), &vram, LEFT);
        y += c.px(24.0);
    }
    c.fill(rect(x0, y, x1, y + 1), SHADE);
    y += c.px(8.0);
    c.text(c.fonts.small, MUTED, rect(x0, y, x1, y + c.px(18.0)), "WDDM · GPU별 전용 1위", LEFT);
    y += c.px(20.0);
    let slots = procview::slots(&s.procs);
    let filters: Vec<Option<i64>> = if slots.is_empty() { vec![None] } else { slots.iter().map(|sl| Some(sl.luid)).collect() };
    let mut any = false;
    for f in filters {
        let t = procview::table(&s.procs, f, "", settings.show_software_adapter, DEFAULT_SORT);
        if let Some(p) = t.rows.first() {
            any = true;
            let r = rect(x0, y, x1, y + c.px(22.0));
            c.text(c.fonts.small, MUTED, rect(x0, y, x0 + c.px(110.0), y + c.px(22.0)), &p.shown.adapter, LEFT);
            c.text(c.fonts.normal, FG, rect(x0 + c.px(110.0), y, x1 - c.px(70.0), y + c.px(22.0)), &crate::procview::display_name(p), LEFT);
            c.text(c.fonts.normal, FG, rect(x1 - c.px(70.0), y, x1, y + c.px(22.0)), &opt_bytes(p.shown.dedicated), RIGHT);
            c.hit(r, Hit::OpenProcess(p.pid, p.shown.luid));
            y += c.px(24.0);
        }
    }
    if !any {
        c.text(c.fonts.normal, MUTED, rect(x0, y, x1, y + c.px(22.0)), s.proc_note.as_deref().unwrap_or("측정값 없음"), LEFT);
        y += c.px(24.0);
    }
    if let Some(w) = &s.wireview {
        c.fill(rect(x0, y + c.px(4.0), x1, y + c.px(5.0)), SHADE);
        y += c.px(10.0);
        c.text(c.fonts.small, MUTED, rect(x0, y, x1, y + c.px(20.0)), "WireView", LEFT);
        c.text(c.fonts.normal, FG, rect(x0, y, x1, y + c.px(20.0)), &fmt1(w.power_w, " W"), RIGHT);
    }
    c.targets
}

/// The popup's height for this sample (so it fits its content).
pub fn popup_height_dip(s: &Snapshot) -> f32 {
    let gpus = s.gpus.len().max(1) as f32;
    let tops = procview::slots(&s.procs).len().max(1) as f32;
    36.0 + 8.0 + 20.0 + gpus * 54.0 + 8.0 + 20.0 + tops * 24.0 + if s.wireview.is_some() { 32.0 } else { 0.0 } + 16.0
}
